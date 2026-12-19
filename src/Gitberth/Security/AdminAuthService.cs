using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Gitberth.Security;

/// <summary>
/// Single admin account. The first password comes from GITBERTH_ADMIN_PASSWORD, or is made and written to the data
/// folder's initial-admin-password (<see cref="InitialPasswordFile"/>), never to the log.
/// <para>
/// Each sign-in's cookie carries the password's stamp, which changes with the password: a cookie with an older stamp is
/// refused on its next request (<see cref="ValidateCookieAsync"/>), so a password change signs every other browser out.
/// The browser that changed it gets a new cookie through a one-time renewal (<see cref="RedeemRenewal"/>). The stamp is
/// read from the database once and then kept, so checking a request never touches SQLite.
/// </para>
/// </summary>
/// <param name="audit">Where sign-ins (good, failed and refused) and password changes are recorded; none in older tests.</param>
public sealed class AdminAuthService(SettingsService settings, GitberthOptions options, LoginThrottle throttle, ILogger<AdminAuthService> logger,
    Audit.AuditLog? audit = null)
{
    public const string UserName = "admin";

    /// <summary>The claim a sign-in's cookie carries the password's stamp in.</summary>
    public const string StampClaim = "gitberth.stamp";

    /// <summary>The claim a sign-in's cookie carries the address it was made from in (<see cref="AddressOf"/>).</summary>
    public const string AddressClaim = "gitberth.address";

    /// <summary>The claim a sign-in's cookie carries its key's SHA-256 in (<see cref="Keyed"/>).</summary>
    public const string KeyClaim = "gitberth.key";

    /// <summary>The claim with the key's name, which its pages say (not a secret): the browser's storage is checked against it.</summary>
    public const string KeyIdClaim = "gitberth.key-id";

    /// <summary>How long the browser that changed the password has to pick up its new cookie.</summary>
    internal static readonly TimeSpan RenewalLifetime = TimeSpan.FromMinutes(2);

    // The current stamp, once read: "" until the password is first changed, which every sign-in from before stamps had has too.
    private volatile string? _stamp;
    // One-time renewals after a password change: the stamp each is for, and until when it counts.
    private readonly ConcurrentDictionary<string, (string Stamp, DateTime Until)> _renewals = new(StringComparer.Ordinal);

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>The file in the data folder a password Gitberth made is written to, its owner's alone, until it's changed.</summary>
    public const string InitialPasswordFile = "initial-admin-password";

    public async Task EnsureAdminPasswordAsync()
    {
        if (await settings.GetAsync(SettingKeys.AdminPasswordHash) is not null) return;
        var password = options.InitialAdminPassword;
        if (password is null)
        {
            password = AdminPassword.Generate();
            // Never in the log: an API token with Read access reads Gitberth's own log as any app's. In a file of the data
            // folder that only its owner reads, which goes once the password is changed.
            var file = Path.Combine(options.DataDir, InitialPasswordFile);
            Directory.CreateDirectory(options.DataDir);
            var write = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) write.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(file, write))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteLineAsync(password);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            logger.LogWarning("No GITBERTH_ADMIN_PASSWORD was set. Gitberth made one and wrote it to {File} (`docker exec gitberth cat {Again}`): sign in as '{User}' with it, and change it under Settings.",
                file, file, UserName);
        }
        await settings.SetAsync(SettingKeys.AdminPasswordHash, AdminPassword.Hash(password));
    }

    // The file of a password Gitberth made goes once the password is changed: it no longer says the password.
    private void ForgetInitialPassword()
    {
        try
        {
            File.Delete(Path.Combine(options.DataDir, InitialPasswordFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't remove {File}: {Why}", InitialPasswordFile, ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> ValidateAsync(string? user, string? password, string client)
    {
        // Who tried: the admin, or someone with a name that isn't one (never the name itself: it may be a password typed in
        // the wrong field).
        var known = string.Equals(user?.Trim(), UserName, StringComparison.OrdinalIgnoreCase);
        var actor = Audit.AuditActor.User(known ? UserName : "unknown user", client is "" or "unknown" ? null : client);
        if (throttle.IsLocked(client))
        {
            audit?.Record(new Audit.AuditEntry("auth.signin.refused", $"Refused a sign-in from {client}: too many failed attempts in a row.")
            {
                Actor = actor, Outcome = Audit.AuditOutcome.Denied, Target = UserName,
            });
            return (false, "Too many failed attempts. Try again in a few minutes.");
        }
        var hash = await settings.GetAsync(SettingKeys.AdminPasswordHash);
        var ok = hash is not null
            && known
            && !string.IsNullOrEmpty(password)
            && AdminPassword.Verify(password, hash);
        if (!ok)
        {
            throttle.Fail(client);
            audit?.Record(new Audit.AuditEntry("auth.signin.failed",
                $"A sign-in from {client} failed: {(known ? "wrong password" : "unknown username")}.")
            {
                Actor = actor, Outcome = Audit.AuditOutcome.Failed, Target = UserName,
            });
            return (false, "Wrong username or password.");
        }
        throttle.Succeed(client);
        audit?.Record(new Audit.AuditEntry("auth.signin.succeeded", $"{UserName} signed in from {client}.") { Actor = actor, Target = UserName });
        return (true, null);
    }

    /// <summary>
    /// Changes the password and its stamp, which signs every browser out on its next request. The result's renewal signs
    /// the browser that changed it back in (<see cref="RedeemRenewal"/>), once and within <see cref="RenewalLifetime"/>.
    /// </summary>
    public async Task<PasswordChange> ChangePasswordAsync(string current, string next)
    {
        var hash = await settings.GetAsync(SettingKeys.AdminPasswordHash);
        if (hash is null || !AdminPassword.Verify(current, hash))
        {
            audit?.Record(new Audit.AuditEntry("auth.password.changed", "Didn't change the admin password: the current password was wrong.")
            {
                Outcome = Audit.AuditOutcome.Failed, Target = UserName,
            });
            return new PasswordChange("The current password is wrong.", null);
        }
        if (next.Length < 10) return new PasswordChange("Use at least 10 characters.", null);
        await settings.SetAsync(SettingKeys.AdminPasswordHash, AdminPassword.Hash(next));
        var stamp = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await settings.SetAsync(SettingKeys.AdminStamp, stamp);
        _stamp = stamp;
        var now = Now();
        foreach (var (key, (_, until)) in _renewals)
            if (until <= now) _renewals.TryRemove(key, out _);
        var renewal = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _renewals[renewal] = (stamp, now + RenewalLifetime);
        ForgetInitialPassword();
        logger.LogInformation("The admin password was changed: every other signed-in browser is signed out.");
        audit?.Record(new Audit.AuditEntry("auth.password.changed", "Changed the admin password: every other browser is signed out.") { Target = UserName });
        return new PasswordChange(null, renewal);
    }

    /// <summary>The password's current stamp: read once, then kept. "" until the password is first changed.</summary>
    public async ValueTask<string> StampAsync(CancellationToken ct = default) =>
        _stamp ??= await settings.GetAsync(SettingKeys.AdminStamp, ct) ?? "";

    /// <summary>A sign-in as the cookie keeps it: the admin, with the password's stamp it was made under.</summary>
    public static ClaimsPrincipal Principal(string stamp) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserName), new Claim(StampClaim, stamp)], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>A new sign-in under the current stamp, as the sign-in page makes it.</summary>
    public async Task<ClaimsPrincipal> PrincipalAsync(CancellationToken ct = default) => Principal(await StampAsync(ct));

    /// <summary>Whether a sign-in was made under the password as it is now. One from before stamps counts until the first change.</summary>
    public async ValueTask<bool> IsCurrentAsync(ClaimsPrincipal user, CancellationToken ct = default) =>
        user.Identity?.IsAuthenticated == true && (user.FindFirst(StampClaim)?.Value ?? "") == await StampAsync(ct);

    /// <summary>
    /// The sign-in a renewal from <see cref="ChangePasswordAsync"/> stands for, once: null when it's unknown, used or too
    /// old. It carries the stamp of the change that made it, so a later change still signs it out.
    /// </summary>
    public ClaimsPrincipal? RedeemRenewal(string? renewal) =>
        renewal is not null && _renewals.TryRemove(renewal, out var held) && held.Until > Now() ? Principal(held.Stamp) : null;

    /// <summary>
    /// The address a sign-in is tied to: the browser's, as <see cref="Audit.AuditCircuitHandler.ClientIp"/> reads it (the
    /// connection's on the LAN, where no header can say otherwise; Cloudflare's CF-Connecting-IP at a guest pass's address).
    /// An IPv6 address by its /64, which a device keeps while its privacy addresses change. "" when the request has none.
    /// </summary>
    public static string AddressOf(HttpContext context)
    {
        if (Audit.AuditCircuitHandler.ClientIp(context) is not { } ip || !System.Net.IPAddress.TryParse(ip, out var address)) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// A sign-in tied to the address it's made from (<see cref="AddressClaim"/>): its cookie counts from there only. The
    /// browser sends Gitberth's cookie to every port of Gitberth's host, so an app published there gets it when it's
    /// opened; replayed from anywhere else (the app's container), it's refused.
    /// </summary>
    public static ClaimsPrincipal Tie(ClaimsPrincipal user, HttpContext context)
    {
        if (user.Identity is ClaimsIdentity identity)
        {
            foreach (var old in identity.FindAll(AddressClaim).ToList()) identity.RemoveClaim(old);
            identity.AddClaim(new Claim(AddressClaim, AddressOf(context)));
        }
        return user;
    }

    /// <summary>
    /// A sign-in with a key of its own: its cookie holds the key's SHA-256, the storage of Gitberth's own address in the
    /// browser the key itself (the hand-off page puts it there, <see cref="HandOff"/>), and the UI's live connection and a
    /// backup's upload send it (<see cref="LiveKey"/>). The browser sends Gitberth's cookie to every port of its host, never
    /// that storage: an app published on another port that copies the cookie lacks the key, even when its copy comes from the
    /// browser's own address, as it does through a forwarder on the same machine (Docker Desktop, WSL's port forwarding, a
    /// local proxy), where the address tie alone doesn't stop it (the security review of 2026-12-17). Its name
    /// (<see cref="KeyIdClaim"/>) is no secret: a page says it, so a browser without that key signs in again.
    /// </summary>
    public static (ClaimsPrincipal User, string Key, string Id) Keyed(ClaimsPrincipal user)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        if (user.Identity is ClaimsIdentity identity)
        {
            foreach (var old in identity.Claims.Where(c => c.Type is KeyClaim or KeyIdClaim).ToList()) identity.RemoveClaim(old);
            identity.AddClaim(new Claim(KeyClaim, KeyHash(key)));
            identity.AddClaim(new Claim(KeyIdClaim, id));
        }
        return (user, key, id);
    }

    /// <summary>Whether a key a request came with is its sign-in's own (compared in fixed time).</summary>
    public static bool KeyMatches(ClaimsPrincipal user, string? presented) =>
        presented is { Length: > 0 and <= 200 } && user.FindFirst(KeyClaim)?.Value is { Length: 64 } hash
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(KeyHash(presented)), Encoding.ASCII.GetBytes(hash));

    private static string KeyHash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>What a browser that keeps no data for Gitberth's address is told: its sign-in can't keep its key.</summary>
    public static string StorageBlocked(string host) =>
        $"This browser keeps no site data for {host}, and signing in to Gitberth needs it: allow cookies and site data for {host} in its settings, then sign in again.";

    /// <summary>
    /// The page a sign-in's key reaches the browser on, never cached: key.js puts it in the storage of Gitberth's address,
    /// then goes on to <paramref name="next"/> (a local address); a browser that keeps nothing there is told so instead.
    /// </summary>
    internal static IResult HandOff(HttpContext context, string key, string id, string next)
    {
        context.Response.Headers.CacheControl = "no-store";
        var e = System.Text.Encodings.Web.HtmlEncoder.Default;
        return Results.Content("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><base href=\"/\"><title>Signing in · Gitberth</title></head><body>"
            + $"<div id=\"gb-signed-in\" data-key=\"{e.Encode(key)}\" data-id=\"{e.Encode(id)}\" data-next=\"{e.Encode(next)}\" hidden></div>"
            + $"<p id=\"gb-storage-blocked\" hidden>{e.Encode(StorageBlocked(context.Request.Host.Host))}</p>"
            + "<script src=\"js/key.js\"></script></body></html>", "text/html; charset=utf-8");
    }

    /// <summary>
    /// Whether a sign-in is used from the address it was made from; one made before sign-ins were tied isn't. A guest's isn't
    /// tied (its cookie is the pass address's own, which no app gets; and a phone changes address, which would end a
    /// one-time key's sign-in).
    /// </summary>
    internal static bool FromItsAddress(ClaimsPrincipal user, HttpContext context) =>
        Guests.GuestPasses.IsGuest(user) || user.FindFirst(AddressClaim)?.Value is { } made && made == AddressOf(context);

    /// <summary>
    /// The sign-in cookie: HTTP-only, 14 days from the last visit. Each request checks it (<see cref="ValidateCookieAsync"/>):
    /// a sign-in made before the admin password last changed is refused, so changing it signs every other browser out. A
    /// sign-in on the sign-in page isn't followed by the cookie's own redirect to its ReturnUrl: the page hands the browser
    /// the sign-in's key first (<see cref="Keyed"/>), then goes on there itself.
    /// </summary>
    public static void ConfigureCookie(CookieAuthenticationOptions o)
    {
        o.LoginPath = "/login";
        o.Cookie.Name = "gitberth.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = ValidateCookieAsync;
        o.Events.OnRedirectToReturnUrl = _ => Task.CompletedTask;
    }

    /// <summary>
    /// The cookie's check on every request: a sign-in made under an older password, or the admin's used from another
    /// address than the one it was made from, or made before sign-ins had keys (<see cref="Keyed"/>), is refused, and its
    /// cookie removed, so that browser lands on the sign-in page.
    /// </summary>
    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        var auth = context.HttpContext.RequestServices.GetRequiredService<AdminAuthService>();
        var guests = context.HttpContext.RequestServices.GetService<Guests.GuestPasses>();
        // A guest's sign-in also needs its pass alive (and, with no guest passes here at all, isn't taken).
        if (context.Principal is { } user && FromItsAddress(user, context.HttpContext) && (Guests.GuestPasses.IsGuest(user) || user.FindFirst(KeyClaim) is not null)
            && await auth.IsCurrentAsync(user, context.HttpContext.RequestAborted)
            && (!Guests.GuestPasses.IsGuest(user) || (guests is not null && await guests.AllowsAsync(user, context.HttpContext.RequestAborted)))) return;
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// /account/renew: the browser that just changed the password swaps its sign-in for one under the new password, with
    /// the renewal it was given (<see cref="RedeemRenewal"/>), and goes back to Settings › Password. A used, late or
    /// unknown renewal leads back to the sign-in page.
    /// </summary>
    public static async Task<IResult> RenewAsync(HttpContext context, AdminAuthService auth, Audit.AuditLog audit, string? renewal)
    {
        if (auth.RedeemRenewal(renewal) is not { } user) return Results.Redirect("/login");
        var (keyed, key, id) = Keyed(Tie(user, context));
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, keyed, new AuthenticationProperties { IsPersistent = true });
        Audit.AuditEndpoints.Renewed(audit, user.Identity?.Name ?? UserName, context);
        return HandOff(context, key, id, "/settings?password=changed#password");
    }
}

/// <param name="Error">Why the password wasn't changed; null when it was.</param>
/// <param name="Renewal">Signs the browser that changed it back in (<see cref="AdminAuthService.RedeemRenewal"/>); null when it wasn't changed.</param>
public sealed record PasswordChange(string? Error, string? Renewal);
