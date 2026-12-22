using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Security;

/// <summary>A provider's settings as Settings › Sign-in shows them: never the secret, only whether there is one.</summary>
public sealed record SignInProviderView(string Key, string Name, string? ClientId, bool HasSecret)
{
    /// <summary>Both the client ID and secret are saved: its button shows on the sign-in page.</summary>
    public bool On => ClientId is { Length: > 0 } && HasSecret;
}

/// <summary>A user's linked account at a provider, as their page lists it.</summary>
public sealed record LinkedAccount(int Id, string Provider, string ProviderName, string? Name, DateTime CreatedAt, DateTime? LastUsedAt);

/// <summary>What came back from a provider: a user to sign in, an account linked, or why neither.</summary>
/// <param name="Link">The flow was a link from the account page (else a sign-in).</param>
/// <param name="User">The user to sign in (a sign-in), or whose account was linked.</param>
/// <param name="Code">Why not, as a short code the pages turn into words (<see cref="OAuthSignIn.Words"/>); null when it worked.</param>
public sealed record OAuthOutcome(bool Link, UserView? User, string? Code, string Next = "/", SignInWay Way = SignInWay.GitHub);

/// <summary>
/// A one-time ticket (Workbench.TicketKind.Link) the account page's live connection gives for linking an account: whose, their
/// sign-in's key (its SHA-256, as the cookie carries it), and at which provider. The live connection needs the key, so a copied
/// cookie gets no ticket, and starts no link (the security review of 2026-12-21).
/// </summary>
public sealed record LinkTicket(int UserId, string KeyHash, string Provider);

/// <summary>
/// Signing in with Google or GitHub: an Owner saves each provider's OAuth client (its ID and secret, the secret encrypted) in
/// Settings › Sign-in, with the callback address shown there to register; a user links their account on their own page, and
/// signs in with it after. Accounts are matched by the provider's own ID for them (GitHub's user ID, Google's sub), never by
/// an email address, and a sign-in never makes a user: an account nobody linked is refused (Gitberth is invite-only).
/// <para>
/// Each flow is the authorization code flow with PKCE (S256) and a random state, held in memory for ten minutes and bound to
/// its browser by a cookie of its own; Google's also carries a nonce, checked in its ID token. Google takes callback
/// addresses on https or localhost only; GitHub takes any. A user with two-step sign-in still gives a code after either.
/// </para>
/// </summary>
public sealed class OAuthSignIn(SettingsService settings, IHttpClientFactory http, IDbContextFactory<GitberthDb> dbFactory, UserAccounts users, AuditLog? audit = null)
{
    /// <summary>The HTTP client the token exchanges and user reads go through.</summary>
    public const string ClientName = "oauth-signin";

    /// <summary>The cookie a flow's state is kept in, for its callback.</summary>
    public const string CookieName = "gitberth.oauth";

    /// <summary>How long a flow may take at the provider.</summary>
    public static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The providers, by key.</summary>
    public static readonly IReadOnlyList<string> Providers = ["github", "google"];

    // GitHub's and Google's addresses (tests point them at stand-ins).
    internal string GitHubAuthorize { get; init; } = "https://github.com/login/oauth/authorize";
    internal string GitHubToken { get; init; } = "https://github.com/login/oauth/access_token";
    internal string GitHubUser { get; init; } = "https://api.github.com/user";
    internal string GoogleAuthorize { get; init; } = "https://accounts.google.com/o/oauth2/v2/auth";
    internal string GoogleToken { get; init; } = "https://oauth2.googleapis.com/token";

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    // KeyHash: a link's sign-in (its key's SHA-256): only that sign-in finishes it.
    private sealed record Flow(string Provider, string Verifier, string Nonce, bool Link, int? UserId, string Next, string RedirectUri, DateTime Until, string? KeyHash = null);

    private readonly ConcurrentDictionary<string, Flow> _flows = new(StringComparer.Ordinal);

    /// <summary>"GitHub" or "Google".</summary>
    public static string NameOf(string provider) => provider == "google" ? "Google" : "GitHub";

    /// <summary>Where a provider sends the browser back: /signin/github/callback.</summary>
    public static string CallbackPath(string provider) => $"/signin/{provider}/callback";

    /// <summary>The callback address to register, for Gitberth as it's reached at <paramref name="root"/> (its address, with a slash at the end or not).</summary>
    public static string CallbackAddress(string root, string provider) => root.TrimEnd('/') + CallbackPath(provider);

    /// <summary>Whether a provider takes callbacks at an address: GitHub any, Google only https or localhost.</summary>
    public static bool Takes(string provider, Uri root) =>
        provider != "google" || root.Scheme == "https" || root.IsLoopback || root.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static string IdKey(string provider) => provider == "google" ? SettingKeys.GoogleSignInClientId : SettingKeys.GitHubSignInClientId;

    private static string SecretKey(string provider) => provider == "google" ? SettingKeys.GoogleSignInClientSecret : SettingKeys.GitHubSignInClientSecret;

    // ---- Settings › Sign-in ----

    /// <summary>A provider's settings.</summary>
    public async Task<SignInProviderView> GetAsync(string provider, CancellationToken ct = default) =>
        new(provider, NameOf(provider), await settings.GetAsync(IdKey(provider), ct), await settings.GetAsync(SecretKey(provider), ct) is { Length: > 0 });

    /// <summary>The providers whose buttons show: both their client ID and secret saved.</summary>
    public async Task<IReadOnlyList<SignInProviderView>> OnAsync(CancellationToken ct = default)
    {
        var list = new List<SignInProviderView>();
        foreach (var p in Providers)
            if (await GetAsync(p, ct) is { On: true } view) list.Add(view);
        return list;
    }

    /// <summary>
    /// Saves a provider's OAuth client: its ID, and its secret when one is given (an empty one keeps the saved secret). An
    /// Owner's alone. Null when it's saved, else why not. The audit log says what changed, never the secret.
    /// </summary>
    public async Task<string?> SaveAsync(string provider, string? clientId, string? secret, Who? by, CancellationToken ct = default)
    {
        if (!Providers.Contains(provider)) return "Gitberth signs in with GitHub or Google only.";
        if (!Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        var id = clientId?.Trim() ?? "";
        if (id.Length is 0 or > 200 || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return $"Paste the client ID of the OAuth {(provider == "google" ? "client" : "app")} you made at {NameOf(provider)}.";
        var was = await GetAsync(provider, ct);
        var newSecret = secret?.Trim();
        if (string.IsNullOrEmpty(newSecret) && !was.HasSecret) return $"Paste its client secret too: {NameOf(provider)} shows it when you make one.";
        if (newSecret is { Length: > 500 } || newSecret?.Any(char.IsControl) == true) return "That doesn't look like a client secret.";
        await settings.SetAsync(IdKey(provider), id, ct);
        if (!string.IsNullOrEmpty(newSecret)) await settings.SetSecretAsync(SecretKey(provider), newSecret, ct);
        var changes = new List<AuditChange>();
        if (was.ClientId != id) changes.Add(new AuditChange("Client ID", was.ClientId, id));
        if (!string.IsNullOrEmpty(newSecret)) changes.Add(new AuditChange("Client secret", was.HasSecret ? "saved" : null, was.HasSecret ? "replaced" : "saved"));
        if (changes.Count > 0)
            audit?.Record(new AuditEntry("auth.provider.changed", $"Saved sign-in with {NameOf(provider)}: {string.Join(" and ", changes.Select(c => c.Field.ToLowerInvariant()))}.")
            {
                Target = NameOf(provider), Changes = changes,
            });
        return null;
    }

    /// <summary>Removes a provider's OAuth client: its button goes, and its linked accounts sign no one in until it's saved again.</summary>
    public async Task<string?> RemoveAsync(string provider, Who? by, CancellationToken ct = default)
    {
        if (!Providers.Contains(provider)) return "Gitberth signs in with GitHub or Google only.";
        if (!Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        var was = await GetAsync(provider, ct);
        if (was.ClientId is null && !was.HasSecret) return null;
        await settings.SetAsync(IdKey(provider), null, ct);
        await settings.SetAsync(SecretKey(provider), null, ct);
        audit?.Record(new AuditEntry("auth.provider.removed", $"Removed sign-in with {NameOf(provider)}: its button is gone, and linked accounts stay linked for when it's back.")
        {
            Target = NameOf(provider), Changes = [new AuditChange("Client ID", was.ClientId, null), new AuditChange("Client secret", was.HasSecret ? "saved" : null, null)],
        });
        return null;
    }

    // ---- Linked accounts (the account page) ----

    /// <summary>A user's linked accounts.</summary>
    public async Task<IReadOnlyList<LinkedAccount>> LinkedAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.UserLogins.AsNoTracking().Where(l => l.UserId == userId).OrderBy(l => l.Id).ToListAsync(ct);
        return rows.Select(l => new LinkedAccount(l.Id, l.Provider, NameOf(l.Provider), l.Name, l.CreatedAt, l.LastUsedAt)).ToList();
    }

    /// <summary>Unlinks one of the signed-in person's own accounts: it signs them in no more. Null when it's done, else why not.</summary>
    public async Task<string?> UnlinkAsync(int userId, int loginId, Who? by, CancellationToken ct = default)
    {
        if (by?.UserId != userId || !Rights.Allows(by, Act.OwnAccount)) return Rights.Allows(by, Act.OwnAccount) ? "That account isn't linked to you." : Rights.Refusal(by, Act.OwnAccount);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserLogins.FirstOrDefaultAsync(l => l.Id == loginId && l.UserId == userId, ct);
        if (row is null) return "That account isn't linked any more.";
        db.UserLogins.Remove(row);
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.account.unlinked", $"Unlinked {by.Name}'s {NameOf(row.Provider)} account {row.Name}: it signs them in no more.")
        {
            Target = by.Name, Changes = [new AuditChange(NameOf(row.Provider), row.Name, null)],
        });
        return null;
    }

    // ---- The flow ----

    /// <summary>
    /// The provider's address to send the browser to, for a sign-in (no one signed in) or a link (the signed-in user's), with
    /// the state for this browser's cookie; or why not. <paramref name="redirectUri"/> is the callback address as this
    /// request reached Gitberth.
    /// </summary>
    public async Task<(string? Url, string? State, string? Code)> StartAsync(string provider, string redirectUri, int? linkFor, string next, string? linkKey = null,
        CancellationToken ct = default)
    {
        if (!Providers.Contains(provider)) return (null, null, "unknown");
        var view = await GetAsync(provider, ct);
        if (!view.On) return (null, null, "off");
        if (!Takes(provider, new Uri(redirectUri))) return (null, null, "https");
        var now = Now();
        foreach (var (k, f) in _flows)
            if (f.Until <= now) _flows.TryRemove(k, out _);
        var state = Random(32);
        var verifier = Random(32);
        var nonce = Random(16);
        _flows[Hash(state)] = new Flow(provider, verifier, nonce, linkFor is not null, linkFor, next, redirectUri, now + FlowLifetime, linkKey);
        var challenge = Passkeys.WebEncoders(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new List<(string, string)>
        {
            ("client_id", view.ClientId!), ("redirect_uri", redirectUri), ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256"),
        };
        if (provider == "google")
        {
            query.Add(("response_type", "code"));
            query.Add(("scope", "openid email"));
            query.Add(("nonce", nonce));
            query.Add(("prompt", "select_account"));
        }
        else query.Add(("allow_signup", "false"));
        var root = provider == "google" ? GoogleAuthorize : GitHubAuthorize;
        return (root + "?" + string.Join('&', query.Select(q => q.Item1 + "=" + Uri.EscapeDataString(q.Item2))), state, null);
    }

    /// <summary>
    /// The provider's answer at the callback: the state must be this browser's (its cookie) and the flow's, once; the code is
    /// exchanged with the PKCE verifier; the account's ID read (GitHub's user, Google's ID token, its nonce checked). A link
    /// keeps the account for the user who started it (one account is one user's); a sign-in finds the user it's linked to.
    /// </summary>
    public async Task<OAuthOutcome> FinishAsync(string provider, string? code, string? state, string? cookieState, string? error, string? client,
        System.Security.Claims.ClaimsPrincipal? caller = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(cookieState) || state.Length > 100
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(state), Encoding.ASCII.GetBytes(cookieState))
            || !_flows.TryRemove(Hash(state), out var flow) || flow.Until <= Now() || flow.Provider != provider)
            return new OAuthOutcome(false, null, "state");
        var way = provider == "google" ? SignInWay.Google : SignInWay.GitHub;
        // A link comes back to the sign-in that started it, or links nothing: the same user, with the same key.
        if (flow.Link && !SameSignIn(flow, caller)) return new OAuthOutcome(true, null, "session", flow.Next, way);
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code)) return new OAuthOutcome(flow.Link, null, "cancelled", flow.Next, way);
        var view = await GetAsync(provider, ct);
        var secret = await settings.GetSecretAsync(SecretKey(provider), ct);
        if (!view.On || secret is null) return new OAuthOutcome(flow.Link, null, "off", flow.Next, way);
        (string Subject, string? Name)? account;
        try
        {
            account = provider == "google"
                ? await GoogleAccountAsync(view.ClientId!, secret, code, flow, ct)
                : await GitHubAccountAsync(view.ClientId!, secret, code, flow, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or InvalidOperationException)
        {
            account = null;
        }
        if (account is not { } found) return new OAuthOutcome(flow.Link, null, "failed", flow.Next, way);
        var name = found.Name ?? found.Subject;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var linked = await db.UserLogins.FirstOrDefaultAsync(l => l.Provider == provider && l.Subject == found.Subject, ct);
        if (flow.Link)
        {
            var user = flow.UserId is { } uid ? users.Find(uid) : null;
            if (user is null) return new OAuthOutcome(true, null, "failed", flow.Next, way);
            if (linked is not null && linked.UserId != user.Id) return new OAuthOutcome(true, user, "taken", flow.Next, way);
            if (linked is null && await db.UserLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == provider, ct)) return new OAuthOutcome(true, user, "one", flow.Next, way);
            if (linked is null)
            {
                db.UserLogins.Add(new UserLogin { UserId = user.Id, Provider = provider, Subject = found.Subject, Name = name, CreatedAt = Now() });
                await db.SaveChangesAsync(ct);
                audit?.Record(new AuditEntry("auth.account.linked", $"Linked {user.UserName}'s {NameOf(provider)} account {name}: it signs them in from now on.")
                {
                    Actor = AuditActor.User(user.UserName, client), Target = user.UserName, Changes = [new AuditChange(NameOf(provider), null, name)],
                });
            }
            return new OAuthOutcome(true, user, null, flow.Next, way);
        }
        var signedIn = linked is null ? null : users.Find(linked.UserId);
        if (signedIn is null)
        {
            audit?.Record(new AuditEntry("auth.signin.failed", $"A sign-in with {NameOf(provider)} from {client ?? "an unknown address"} failed: the account {name} isn't linked to anyone here.")
            {
                Actor = AuditActor.User("unknown user", client), Outcome = AuditOutcome.Failed,
            });
            return new OAuthOutcome(false, null, "unlinked", flow.Next, way);
        }
        linked!.LastUsedAt = Now();
        if (linked.Name != name) linked.Name = name;
        await db.SaveChangesAsync(ct);
        return new OAuthOutcome(false, signedIn, null, flow.Next, way);
    }

    // Whether the sign-in at a link's callback is the one that started it: its user, and its key (the cookie's hash of it).
    private static bool SameSignIn(Flow flow, System.Security.Claims.ClaimsPrincipal? signedIn) =>
        flow.UserId is { } id && flow.KeyHash is { Length: > 0 } key && signedIn?.Identity?.IsAuthenticated == true && !Guests.GuestPasses.IsGuest(signedIn)
        && int.TryParse(signedIn.FindFirst(Rights.UserIdClaim)?.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var uid) && uid == id
        && signedIn.FindFirst(AdminAuthService.KeyClaim)?.Value is { } held
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(held), Encoding.ASCII.GetBytes(key));

    private async Task<(string Subject, string? Name)?> GitHubAccountAsync(string clientId, string secret, string code, Flow flow, CancellationToken ct)
    {
        var client = http.CreateClient(ClientName);
        using var exchange = new HttpRequestMessage(HttpMethod.Post, GitHubToken)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId, ["client_secret"] = secret, ["code"] = code, ["redirect_uri"] = flow.RedirectUri, ["code_verifier"] = flow.Verifier,
            }),
        };
        exchange.Headers.Accept.ParseAdd("application/json");
        exchange.Headers.UserAgent.ParseAdd("Gitberth");
        using var tokenResponse = await client.SendAsync(exchange, ct);
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
        if (!tokenResponse.IsSuccessStatusCode || !tokenJson.RootElement.TryGetProperty("access_token", out var accessToken) || accessToken.GetString() is not { Length: > 0 } token)
            return null;
        using var read = new HttpRequestMessage(HttpMethod.Get, GitHubUser);
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        read.Headers.UserAgent.ParseAdd("Gitberth");
        read.Headers.Accept.ParseAdd("application/vnd.github+json");
        read.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var userResponse = await client.SendAsync(read, ct);
        if (!userResponse.IsSuccessStatusCode) return null;
        using var userJson = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync(ct));
        var root = userJson.RootElement;
        if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) return null;
        return (id.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture), root.TryGetProperty("login", out var login) ? login.GetString() : null);
    }

    private async Task<(string Subject, string? Name)?> GoogleAccountAsync(string clientId, string secret, string code, Flow flow, CancellationToken ct)
    {
        var client = http.CreateClient(ClientName);
        using var exchange = new HttpRequestMessage(HttpMethod.Post, GoogleToken)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId, ["client_secret"] = secret, ["code"] = code, ["redirect_uri"] = flow.RedirectUri, ["code_verifier"] = flow.Verifier,
                ["grant_type"] = "authorization_code",
            }),
        };
        exchange.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(exchange, ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!response.IsSuccessStatusCode || !json.RootElement.TryGetProperty("id_token", out var idToken) || idToken.GetString() is not { Length: > 0 } jwt) return null;
        return GoogleIdentity(jwt, clientId, flow.Nonce, Now());
    }

    /// <summary>
    /// The account an ID token from Google's token endpoint names: its sub and email, when it's Google's (iss), for this client
    /// (aud), not expired, and carries this flow's nonce. It came straight from Google over TLS in exchange for the code, so its
    /// signature needn't be checked as well (OpenID Connect Core 3.1.3.7).
    /// </summary>
    internal static (string Subject, string? Name)? GoogleIdentity(string jwt, string clientId, string nonce, DateTime now)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;
        using var doc = JsonDocument.Parse(Passkeys.FromWeb(parts[1]));
        var c = doc.RootElement;
        string? Text(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Text("iss") is not ("https://accounts.google.com" or "accounts.google.com")) return null;
        var audience = c.TryGetProperty("aud", out var aud) ? aud : default;
        var forUs = audience.ValueKind == JsonValueKind.String ? audience.GetString() == clientId
            : audience.ValueKind == JsonValueKind.Array && audience.EnumerateArray().Any(a => a.GetString() == clientId);
        if (!forUs) return null;
        if (!c.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()).UtcDateTime <= now) return null;
        if (Text("nonce") is not { } said || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(said), Encoding.UTF8.GetBytes(nonce))) return null;
        return Text("sub") is { Length: > 0 } sub ? (sub, Text("email")) : null;
    }

    /// <summary>What a code from <see cref="FinishAsync"/> or <see cref="StartAsync"/> says, for the sign-in and account pages.</summary>
    public static string Words(string? code, string provider) => code switch
    {
        "off" => $"Signing in with {NameOf(provider)} isn't set up here: an Owner sets it up in Settings › Sign-in.",
        "https" => $"{NameOf(provider)} takes only https addresses (or localhost): open Gitberth over https to use it.",
        "state" => $"That sign-in with {NameOf(provider)} took too long or came from another browser: try again.",
        "cancelled" => $"{NameOf(provider)} didn't sign you in: it was cancelled there.",
        "unlinked" => $"That {NameOf(provider)} account isn't linked to anyone here. Sign in with your password, then link it on your account page.",
        "taken" => $"That {NameOf(provider)} account is linked to someone else here.",
        "one" => $"You have a {NameOf(provider)} account linked already: unlink it first.",
        "linked" => $"Your {NameOf(provider)} account is linked: you can sign in with it now.",
        "ticket" => $"Linking {NameOf(provider)} starts with the Link button on this page, within 30 seconds: press it again.",
        "session" => $"That link to {NameOf(provider)} came back to another sign-in than the one that started it, so nothing was linked: press Link again.",
        _ => $"{NameOf(provider)} couldn't be reached, or its answer didn't check out: try again.",
    };

    private static string Random(int bytes) => Passkeys.WebEncoders(RandomNumberGenerator.GetBytes(bytes));

    private static string Hash(string state) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)));
}
