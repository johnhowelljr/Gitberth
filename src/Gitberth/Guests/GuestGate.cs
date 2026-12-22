using System.Net;
using System.Text;
using Gitberth.Agents;
using Gitberth.Audit;
using Gitberth.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Gitberth.Guests;

/// <summary>
/// A guest pass's address, as Gitberth answers it (its marker host, <see cref="Public.MarkerHosts.Guest"/>, which only
/// the tunnel's rule for it sets). A pass that isn't alive gets a short "this pass doesn't work" page. Otherwise every
/// request is answered under the address the guest uses (https://3fa94c21.example.net), so links, redirects and the
/// page's live connection are right, and:
/// <list type="bullet">
/// <item>a guest signed in with this pass gets Gitberth's UI, all but the sign-in page, the API, the hooks and the status
/// page;</item>
/// <item>anyone else gets the key prompt (a plain page, nothing of the UI), and the key's form: the right key signs them
/// in, a wrong one is counted, and the third ends the pass.</item>
/// </list>
/// The admin's password is never asked for here.
/// </summary>
public static class GuestGate
{
    /// <summary>Where the prompt's form sends the key.</summary>
    public const string KeyPath = "/_guest/key";

    /// <summary>HttpContext.Items: the ID of the pass whose address the request came to.</summary>
    public const string Item = "gitberth.guest";

    /// <summary>
    /// The guest pass's address. Returns true when the request goes on to Gitberth's UI (a guest signed in with this
    /// pass), false when it was answered here.
    /// </summary>
    public static async Task<bool> AnswerAsync(HttpContext context, string label)
    {
        var passes = context.RequestServices.GetRequiredService<GuestPasses>();
        var ct = context.RequestAborted;
        var pass = await passes.LiveAsync(label, ct);
        if (pass is null)
        {
            await PageAsync(context, StatusCodes.Status404NotFound, "This guest pass doesn't work",
                "<p>It was revoked, its time was up, or it had three wrong keys. Ask whoever gave it to you for a new one.</p>");
            return false;
        }
        context.Items[Item] = pass.Id;
        // Under the address the guest uses, not the marker: links, redirects and the Blazor circuit's base.
        context.Request.Host = new HostString(pass.Host);
        context.Request.Scheme = "https";
        var path = context.Request.Path.Value ?? "/";
        if (path.Equals(KeyPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!HttpMethods.IsPost(context.Request.Method)) context.Response.Redirect("/");
            // A key sent from another site's page (one that learned the pass's address) isn't tried: three wrong ones would
            // end the pass and sign its guest out. A browser sends the page's Origin with a POST; the prompt's own is this.
            else if (context.Request.Headers.Origin.Count > 0 && !Workbench.TerminalEndpoint.SameOrigin(context.Request))
                await PageAsync(context, StatusCodes.Status403Forbidden, "This key wasn't tried",
                    "<p>It was sent from another site's page. Type it on this address's own page instead.</p>");
            else await KeyAsync(context, passes, pass);
            return false;
        }
        var signedIn = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (signedIn.Succeeded && GuestPasses.PassIdOf(signedIn.Principal) == pass.Id)
        {
            if (path.Equals("/login", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Redirect("/");
                return false;
            }
            if (!Closed(path)) return true;
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return false;
        }
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) await PromptAsync(context, pass, null);
        else context.Response.StatusCode = StatusCodes.Status404NotFound;
        return false;
    }

    // What a guest doesn't get: the API and the MCP server (a token's), the hooks, the status page, the password's renewal,
    // the people's invitation links, and the users' own ways to sign in (Google, GitHub, passkeys), which a pass's address
    // never offers.
    internal static bool Closed(string path) =>
        path.StartsWith("/signin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/login/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(AgentPaths.ApiV1, StringComparison.OrdinalIgnoreCase) || path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/hooks", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/status", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/account/", StringComparison.OrdinalIgnoreCase) || path.StartsWith(Security.UserAccounts.LinkPath, StringComparison.OrdinalIgnoreCase);

    private static async Task KeyAsync(HttpContext context, GuestPasses passes, GuestPassView pass)
    {
        string? key = null;
        if (context.Request.HasFormContentType && (context.Request.ContentLength ?? 0) <= 16 * 1024)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            key = form["key"].ToString();
        }
        var from = AuditCircuitHandler.ClientIp(context, throughTunnel: true);
        var answer = await passes.TryKeyAsync(pass.Label, key, from, context.RequestAborted);
        switch (answer.Result)
        {
            case GuestKeyResult.SignedIn:
                var auth = context.RequestServices.GetRequiredService<AdminAuthService>();
                var signedIn = answer.Pass!;
                // Not tied to an address, as the admin's sign-in is: its cookie is the pass address's own, which only Gitberth
                // answers, so no app ever gets it; and a guest's phone changes address, which would end a one-time key's sign-in.
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, GuestPasses.Principal(signedIn, await auth.StampAsync(context.RequestAborted)),
                    new AuthenticationProperties { IsPersistent = true, ExpiresUtc = signedIn.ClosesAt ?? DateTime.UtcNow.AddDays(30), AllowRefresh = signedIn.ClosesAt is null });
                context.Response.Redirect("/");
                break;
            case GuestKeyResult.Wrong:
                var left = answer.Pass!.TriesLeft;
                await PromptAsync(context, answer.Pass, $"That isn't this pass's key. {(left == 1 ? "One more wrong key ends the pass." : $"{left} more wrong keys end the pass.")}");
                break;
            case GuestKeyResult.UsedUp:
                await PageAsync(context, StatusCodes.Status403Forbidden, "This key was used already",
                    "<p>It belongs to a one-time pass, which signs a guest in once. Ask whoever gave it to you for a new one.</p>");
                break;
            default:
                await PageAsync(context, StatusCodes.Status404NotFound, "This guest pass doesn't work any more",
                    "<p>It had three wrong keys, so it ended, and so did its address. Ask whoever gave it to you for a new one.</p>");
                break;
        }
    }

    private static Task PromptAsync(HttpContext context, GuestPassView pass, string? problem)
    {
        var said = problem is null ? "" : $"<p class=\"bad\" role=\"alert\">{WebUtility.HtmlEncode(problem)}</p>";
        var open = pass.ClosesAt is { } closes ? $"This address is open until {closes:yyyy-MM-dd HH:mm} UTC." : "This address is open until the pass is revoked.";
        var body = $"""
            <p>Gitberth at <b>{WebUtility.HtmlEncode(pass.Host)}</b>. Enter the key you were given with this address to sign in.</p>
            {said}
            <form method="post" action="{KeyPath}" autocomplete="off">
              <label for="key">Key</label>
              <textarea id="key" name="key" rows="4" spellcheck="false" autocapitalize="off" autofocus required maxlength="1024"></textarea>
              <button type="submit">Sign in</button>
            </form>
            <p class="small">{WebUtility.HtmlEncode(open)} Three wrong keys end the pass.</p>
            """;
        return PageAsync(context, problem is null ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized, "Sign in with a guest pass", body);
    }

    private static async Task PageAsync(HttpContext context, int status, string title, string body)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        response.Headers["Referrer-Policy"] = "same-origin";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        if (HttpMethods.IsHead(context.Request.Method)) return;
        var html = $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="robots" content="noindex"><title>{{WebUtility.HtmlEncode(title)}} · Gitberth</title>
            <style>
            body{margin:0;min-height:100vh;display:grid;place-items:center;background:#0b0f15;color:#e6edf3;font:15px/1.55 system-ui,-apple-system,Segoe UI,Roboto,sans-serif}
            main{width:min(520px,calc(100vw - 32px));padding:28px;border:1px solid #232b36;border-radius:12px;background:#11161e}
            h1{font-size:20px;margin:0 0 10px}p{margin:0 0 14px;color:#b6c2cf}b{color:#e6edf3;font-weight:600}
            label{display:block;font-size:13px;color:#8b98a5;margin-bottom:6px}
            textarea{box-sizing:border-box;width:100%;padding:10px 12px;border:1px solid #2c3644;border-radius:8px;background:#0b0f15;color:#e6edf3;font:13px/1.5 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;resize:vertical;word-break:break-all}
            textarea:focus{outline:none;border-color:#4c8dff;box-shadow:0 0 0 3px rgba(76,141,255,.25)}
            button{margin-top:14px;padding:9px 18px;border:0;border-radius:8px;background:#2f6fe4;color:#fff;font:600 14px system-ui,sans-serif;cursor:pointer}
            button:hover{background:#3b7bf0}.bad{color:#ff8a92}.small{font-size:12.5px;color:#8b98a5;margin:16px 0 0}
            </style></head>
            <body><main><h1>{{WebUtility.HtmlEncode(title)}}</h1>{{body}}</main></body></html>
            """;
        await response.WriteAsync(html, Encoding.UTF8, context.RequestAborted);
    }
}
