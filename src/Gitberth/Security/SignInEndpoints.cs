using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Gitberth.Security;

/// <summary>
/// The sign-in's endpoints besides its page: Google's and GitHub's flows (/signin/github, its callback), a passkey's sign-in
/// (/login/passkey, anonymous, from the sign-in page's own script) and adding one (/account/passkeys, the signed-in person's
/// own, with the sign-in's key as a backup's upload sends it). Each POST answers only Gitberth's own pages (their Origin).
/// </summary>
public static class SignInEndpoints
{
    /// <summary>Where the account page's script asks for a new passkey's options.</summary>
    public const string AddOptionsPath = "/account/passkeys/options";

    /// <summary>Where it sends the new passkey.</summary>
    public const string AddPath = "/account/passkeys";

    /// <summary>Where the sign-in page's script asks for a passkey sign-in's options.</summary>
    public const string SignInOptionsPath = "/login/passkey/options";

    /// <summary>Where it sends the passkey's signature.</summary>
    public const string SignInPath = "/login/passkey";

    /// <summary>The largest body a passkey's answer may have.</summary>
    private const int MaxBody = 64 * 1024;

    public static void Map(WebApplication app)
    {
        // Google's or GitHub's flow, started from the sign-in page (anyone) or the account page (?link=<a one-time ticket from its
        // live connection>, the signed-in person).
        app.MapGet("/signin/{provider}", StartAsync).AllowAnonymous();
        // The provider sends the browser back here, with the code and the state this browser's cookie holds.
        app.MapGet("/signin/{provider}/callback", CallbackAsync).AllowAnonymous();
        // A passkey's sign-in: the options for any passkey of Gitberth's, then the device's signature.
        app.MapPost(SignInOptionsPath, SignInOptionsAsync).AllowAnonymous();
        app.MapPost(SignInPath, SignInAsync).AllowAnonymous();
        // A new passkey for the signed-in person: its options, then the device's new credential.
        app.MapPost(AddOptionsPath, AddOptionsAsync).RequireAuthorization(Rights.Policy(Act.OwnAccount));
        app.MapPost(AddPath, AddAsync).RequireAuthorization(Rights.Policy(Act.OwnAccount));
    }

    private static string Client(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal);

    private static string Root(HttpContext context) => $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";

    // ---- Google and GitHub ----

    internal static async Task<IResult> StartAsync(HttpContext context, string provider, OAuthSignIn oauth, UserAccounts users, Workbench.WorkbenchTickets tickets,
        string? link, string? returnUrl)
    {
        provider = provider.ToLowerInvariant();
        int? linkFor = null;
        string? linkKey = null;
        if (!string.IsNullOrEmpty(link))
        {
            var who = Rights.ActingFor(context.User, users);
            if (who?.UserId is not { } id || !Rights.Allows(who, Act.OwnAccount)) return Results.Redirect("/login?ReturnUrl=%2Faccount");
            // A link starts only with a one-time ticket from the account page's live connection, which needs the sign-in's key,
            // for this sign-in and this provider: a copied cookie alone starts none (the security review of 2026-12-21).
            var key = context.User.FindFirst(AdminAuthService.KeyClaim)?.Value;
            if (tickets.Take(link, Workbench.TicketKind.Link, context.User.Identity?.Name) is not { Details: LinkTicket ticket }
                || ticket.UserId != id || ticket.Provider != provider || key is null || ticket.KeyHash != key)
                return Results.Redirect($"/account?link=ticket&provider={Uri.EscapeDataString(provider)}#linked");
            (linkFor, linkKey) = (id, key);
        }
        var next = linkFor is not null ? "/account" : IsLocalUrl(returnUrl) ? returnUrl! : "/";
        var (url, state, code) = await oauth.StartAsync(provider, Root(context) + OAuthSignIn.CallbackPath(provider), linkFor, next, linkKey, context.RequestAborted);
        if (url is null)
            return Results.Redirect(linkFor is not null ? $"/account?link={code}&provider={provider}#linked" : $"/login?signin={code}&provider={provider}");
        context.Response.Cookies.Append(OAuthSignIn.CookieName, state!, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, Path = "/signin", MaxAge = OAuthSignIn.FlowLifetime, IsEssential = true,
        });
        context.Response.Headers.CacheControl = "no-store";
        return Results.Redirect(url);
    }

    internal static async Task<IResult> CallbackAsync(HttpContext context, string provider, OAuthSignIn oauth, AdminAuthService auth, SignInSteps steps,
        string? code, string? state, string? error)
    {
        provider = provider.ToLowerInvariant();
        context.Response.Headers.CacheControl = "no-store";
        var cookie = context.Request.Cookies[OAuthSignIn.CookieName];
        context.Response.Cookies.Delete(OAuthSignIn.CookieName, new CookieOptions { Path = "/signin", Secure = context.Request.IsHttps, HttpOnly = true, SameSite = SameSiteMode.Lax });
        var client = Client(context);
        // A link's flow finishes only in the sign-in that started it (this browser's, with its key).
        var outcome = await oauth.FinishAsync(provider, code, state, cookie, error, client is "unknown" ? null : client, context.User, context.RequestAborted);
        if (outcome.Link)
            return Results.Redirect($"/account?link={outcome.Code ?? "linked"}&provider={provider}#linked");
        if (outcome.User is not { } user) return Results.Redirect($"/login?signin={outcome.Code}&provider={provider}");
        if (auth.IsLocked(client, user.UserName)) return Results.Redirect("/login?signin=locked&provider=" + provider);
        var next = await auth.NextAsync(user, outcome.Way, context.RequestAborted);
        if (next != NextStep.None)
        {
            var token = steps.Start(user, outcome.Way, outcome.Next, next, next == NextStep.Setup ? TwoStep.NewSetup(user.UserName) : null);
            SignInSteps.Give(context, token);
            return Results.Redirect("/login");
        }
        await auth.CompleteAsync(user, outcome.Way, client, null, context.RequestAborted);
        var (key, id) = await AdminAuthService.SignInAsync(context, user);
        return AdminAuthService.HandOff(context, key, id, outcome.Next);
    }

    // ---- Passkeys: signing in ----

    internal static async Task<IResult> SignInOptionsAsync(HttpContext context, Passkeys passkeys)
    {
        if (!Workbench.TerminalEndpoint.SameOrigin(context.Request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (ceremony, options) = await passkeys.RequestOptionsAsync(context);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text($"{{\"ceremony\":{JsonSerializer.Serialize(ceremony)},\"options\":{options}}}", "application/json");
    }

    internal static async Task<IResult> SignInAsync(HttpContext context, Passkeys passkeys, AdminAuthService auth, LoginThrottle throttle)
    {
        if (!Workbench.TerminalEndpoint.SameOrigin(context.Request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var client = Client(context);
        if (throttle.IsAddressLocked(client)) return Results.Json(new { error = "Too many failed attempts. Try again in a few minutes." }, statusCode: StatusCodes.Status429TooManyRequests);
        if (await ReadAsync(context) is not { } body) return Results.Json(new { error = "The browser's answer couldn't be read: try again." }, statusCode: StatusCodes.Status400BadRequest);
        var (user, problem) = await passkeys.VerifyAsync(body.Ceremony, body.Credential, context);
        if (user is null)
        {
            throttle.Fail(client);
            auth.PasskeyFailed(client, problem ?? "it didn't check out");
            return Results.Json(new { error = problem }, statusCode: StatusCodes.Status400BadRequest);
        }
        await auth.CompleteAsync(user, SignInWay.Passkey, client, null, context.RequestAborted);
        var (key, id) = await AdminAuthService.SignInAsync(context, user);
        return Results.Json(new { key, id, next = IsLocalUrl(body.Next) ? body.Next : "/" });
    }

    // ---- Passkeys: adding one ----

    internal static async Task<IResult> AddOptionsAsync(HttpContext context, Passkeys passkeys, UserAccounts users)
    {
        if (!Workbench.TerminalEndpoint.SameOrigin(context.Request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (Rights.ActingFor(context.User, users) is not { UserId: { } id } || users.Find(id) is not { } user) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (ceremony, options) = await passkeys.CreationOptionsAsync(user, context);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text($"{{\"ceremony\":{JsonSerializer.Serialize(ceremony)},\"options\":{options}}}", "application/json");
    }

    internal static async Task<IResult> AddAsync(HttpContext context, Passkeys passkeys, UserAccounts users)
    {
        if (!Workbench.TerminalEndpoint.SameOrigin(context.Request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (Rights.ActingFor(context.User, users) is not { UserId: { } id } || users.Find(id) is not { } user) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (await ReadAsync(context) is not { } body) return Results.Json(new { error = "The browser's answer couldn't be read: try again." }, statusCode: StatusCodes.Status400BadRequest);
        var (passkey, problem) = await passkeys.AddAsync(user, body.Ceremony, body.Credential, body.Name, context);
        return passkey is null ? Results.Json(new { error = problem }, statusCode: StatusCodes.Status400BadRequest) : Results.Json(new { id = passkey.Id, name = passkey.Name });
    }

    private sealed record Body(string? Ceremony, string Credential, string? Name, string? Next);

    // The script's JSON: { ceremony, credential: <the credential's toJSON()>, name?, next? }.
    private static async Task<Body?> ReadAsync(HttpContext context)
    {
        if (context.Request.ContentLength is > MaxBody || context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true) return null;
        try
        {
            // Read up to the limit, whatever the request says its length is.
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                if (buffer.Length + read > MaxBody) return null;
                buffer.Write(chunk, 0, read);
            }
            using var doc = JsonDocument.Parse(buffer.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("credential", out var credential) || credential.ValueKind != JsonValueKind.Object) return null;
            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new Body(Text("ceremony"), credential.GetRawText(), Text("name"), Text("next"));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
