using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Protection;

/// <summary>An app's password protection as its Network tab shows it: never the password, and the secret only when asked.</summary>
/// <param name="Hosts">The addresses it protects now (its domains and site name, its previews' domains), for share links.</param>
/// <param name="AccessProduction">Some of its own domains are behind Cloudflare Access (the Domains card's Protected switch).</param>
/// <param name="AccessPreviews">Its previews' domains are put behind Cloudflare Access (an app deployed from a repo only).</param>
public sealed record ProtectionView(int AppId, string Name, PasswordScope Scope, bool HasPassword, int Days, bool HasBypass,
    IReadOnlyList<ShareLinkView> Links, IReadOnlyList<string> Hosts, bool HasPreviews, bool AccessProduction = false, bool AccessPreviews = false)
{
    /// <summary>What the card's Protection shows: the password, else Cloudflare Access when any of it is on, else off.</summary>
    public ProtectionMode Mode => Scope != PasswordScope.Off ? ProtectionMode.Password : AccessProduction || AccessPreviews ? ProtectionMode.Access : ProtectionMode.Off;

    /// <summary>Where the mode applies: the password's scope, or where Cloudflare Access is on.</summary>
    public PasswordScope Applies => Scope != PasswordScope.Off ? Scope
        : AccessProduction && AccessPreviews ? PasswordScope.All : AccessPreviews ? PasswordScope.Previews : AccessProduction ? PasswordScope.Production : PasswordScope.Off;
}

/// <summary>An app's protection, as its Network tab offers it: none, Gitberth's password, or Cloudflare Access (an email code).</summary>
public enum ProtectionMode { Off, Password, Access }

/// <summary>A share link as the list shows it; its address only for those who may see secrets (<see cref="ProtectionService.ShareUrlAsync"/>).</summary>
public sealed record ShareLinkView(int Id, string Host, DateTime CreatedAt, string? CreatedBy, DateTime? ExpiresAt, DateTime? RevokedAt, DateTime? LastUsedAt, int Uses)
{
    public bool AliveAt(DateTime now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>What the edge's check is answered: let the request through (and set this cookie with it), or not.</summary>
public sealed record CheckAnswer(bool Pass, string? SetCookie = null);

/// <summary>What a password given on the page did.</summary>
public enum PasswordResult { SignedIn, Wrong, Throttled, Gone, Busy }

public sealed record PasswordAnswer(PasswordResult Result, string? SetCookie = null, TimeSpan? Wait = null, string? Name = null);

/// <summary>
/// Password protection without anything outside Gitberth: per app, a password for its production domains, its previews'
/// domains or both (as Vercel offers), and for a site of files its own password. Gitberth's edge asks Gitberth before a
/// request reaches the app (<see cref="ProtectionGate"/>): a valid cookie (<see cref="ProtectionCookie"/>) passes, else
/// the password page. A share link lets one person in without the password, and a bypass secret lets scripts and test
/// runs through (x-vercel-protection-bypass, Vercel's header, or x-gitberth-protection-bypass). Changing the password
/// signs every visitor out; revoking a share link ends what it gave. Wrong passwords are throttled per address
/// (<see cref="ProtectionThrottle"/>). Every change is in the audit log.
/// </summary>
public sealed class ProtectionService(IDbContextFactory<GitberthDb> dbFactory, ProtectionKeys keys, SecretProtector secrets, ProtectionThrottle throttle,
    DomainService domains, ILogger<ProtectionService> logger, AuditLog? audit = null, TimeProvider? time = null, Lazy<Previews.PreviewService>? previews = null,
    TunnelPeers? peers = null)
{
    /// <summary>How long a visitor stays signed in unless the app says otherwise.</summary>
    public const int DefaultDays = 30;

    /// <summary>The shortest password Gitberth takes.</summary>
    public const int MinLength = 8;

    /// <summary>The query parameters a share link's token comes in: Vercel's name, so links made from Vercel habits work, and Gitberth's own.</summary>
    public static readonly string[] ShareParameters = ["_vercel_share", "_gitberth_share"];

    /// <summary>The headers a bypass secret comes in: Vercel's, and Gitberth's own.</summary>
    public static readonly string[] BypassHeaders = ["x-vercel-protection-bypass", "x-gitberth-protection-bypass"];

    /// <summary>The header that asks for the cookie too (true, or samesitenone for a page in another site's frame), as on Vercel.</summary>
    public const string SetCookieHeader = "x-vercel-set-bypass-cookie";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // What each guard needs at the edge's checks, read again a few seconds after a change (every visit asks).
    private readonly ConcurrentDictionary<string, (DateTime At, GuardState? State)> _states = new(StringComparer.Ordinal);
    private static readonly TimeSpan KeepState = TimeSpan.FromSeconds(3);
    // A password's check is slow on purpose (PBKDF2): only a few at once, whoever sends them; so many more waiting, for a
    // while; and one guard's share of them (the security review of 2026-12-21: one app's attacker held up every app's
    // password page).
    internal readonly SemaphoreSlim Verifying = new(4, 4);
    private int _waiting;
    internal const int MaxWaiting = 16;
    private static readonly TimeSpan VerifyWait = TimeSpan.FromSeconds(10);
    private readonly KeyedGate _guardTurns = new(atOnce: 2, waiting: 4, VerifyWait);
    private readonly TunnelPeers _peers = peers ?? new TunnelPeers(domains.TunnelPeersAsync, time);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// What a guard needs at the edge: its name, password, version, how long a cookie lasts, the bypass secret, the live
    /// share links and the app they're of (<paramref name="LinksOf"/>: none for a site of files).
    /// </summary>
    internal sealed record GuardState(string Guard, string Name, bool On, string? PasswordHash, int Version, int Days, string? Bypass, IReadOnlySet<int> Links,
        int? LinksOf = null);

    /// <summary>
    /// The guard on an app's domains: a12 for app 12's password, when it covers them (a preview's parent's covering
    /// previews, a production app's covering production); null when nothing guards them. A pull request from a fork's
    /// preview (<paramref name="fork"/>) has a guard of its own under its parent's password (f17,
    /// <see cref="ProtectionCookie.ForkGuard"/>): what its code sees can't open the app's other addresses.
    /// </summary>
    public static string? GuardOf(AppDefinition app, AppDefinition? parent, bool fork = false) =>
        app.IsPreview
            ? parent is { PasswordScope: PasswordScope.All or PasswordScope.Previews } ? fork ? ProtectionCookie.ForkGuard(app.Id) : ProtectionCookie.AppGuard(parent.Id) : null
            : app.PasswordScope is PasswordScope.All or PasswordScope.Production ? ProtectionCookie.AppGuard(app.Id) : null;

    /// <summary>How a scope reads: "production and previews", "previews only", "production only", "off".</summary>
    public static string Words(PasswordScope scope) => scope switch
    {
        PasswordScope.All => "production and previews",
        PasswordScope.Previews => "previews only",
        PasswordScope.Production => "production only",
        _ => "off",
    };

    private static int DaysOf(int? days) => days is int d and >= 1 and <= 365 ? d : DefaultDays;

    internal void Forget(string? guard = null)
    {
        if (guard is null)
        {
            _states.Clear();
            return;
        }
        _states.TryRemove(guard, out _);
        // A fork's preview's guard follows its app's: an app's change reaches theirs at once too.
        if (ProtectionCookie.ParseGuard(guard) is { Kind: GuardKind.App })
            foreach (var fork in _states.Keys.Where(k => k.StartsWith('f')).ToList()) _states.TryRemove(fork, out _);
    }

    internal async Task<GuardState?> StateAsync(string guard, CancellationToken ct)
    {
        var now = Now;
        if (_states.TryGetValue(guard, out var kept) && now - kept.At < KeepState) return kept.State;
        GuardState? state = null;
        if (ProtectionCookie.ParseGuard(guard) is { } parsed)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (parsed.Kind == GuardKind.Site)
            {
                var site = await db.Sites.AsNoTracking().Where(s => s.Id == parsed.Id).Select(s => new { s.Name, s.PasswordHash, s.PasswordVersion }).FirstOrDefaultAsync(ct);
                if (site is not null) state = new GuardState(guard, site.Name, site.PasswordHash is not null, site.PasswordHash, site.PasswordVersion, DefaultDays, null, new HashSet<int>());
            }
            else
            {
                // A fork's preview's guard: its app's password, version and share links, on while that covers previews;
                // never the app's bypass secret.
                var fork = parsed.Kind == GuardKind.Fork;
                var appId = parsed.Id;
                if (fork)
                {
                    var preview = await db.Previews.AsNoTracking().Where(p => p.AppId == parsed.Id && p.FromFork).Select(p => (int?)p.ParentAppId).FirstOrDefaultAsync(ct);
                    appId = preview ?? 0;
                }
                var app = appId <= 0 ? null : await db.Apps.AsNoTracking().Where(a => a.Id == appId)
                    .Select(a => new { a.Name, a.PasswordScope, a.PasswordHash, a.PasswordVersion, a.PasswordDays, a.BypassSecret }).FirstOrDefaultAsync(ct);
                if (app is not null)
                {
                    var links = await db.ShareLinks.AsNoTracking().Where(l => l.AppId == appId && l.RevokedAt == null && (l.ExpiresAt == null || l.ExpiresAt > now))
                        .Select(l => l.Id).ToListAsync(ct);
                    var on = fork ? app.PasswordScope is PasswordScope.All or PasswordScope.Previews : app.PasswordScope != PasswordScope.Off;
                    state = new GuardState(guard, app.Name, on, app.PasswordHash, app.PasswordVersion, DaysOf(app.PasswordDays),
                        fork || app.BypassSecret is null ? null : secrets.TryUnprotect(app.BypassSecret) is { Length: > 0 } s ? s : null, links.ToHashSet(), appId);
                }
            }
        }
        if (_states.Count > 2000) _states.Clear();
        _states[guard] = (now, state);
        return state;
    }

    // ---- The edge's questions ----

    /// <summary>
    /// The edge's check before a request reaches the app at <paramref name="host"/>: a valid cookie passes (one given on
    /// that host; one a share link gave, while the link is alive); so does the bypass secret, compared in constant time,
    /// which also sets the cookie when asked (true, or samesitenone). A guard that's off passes everything; one Gitberth
    /// doesn't know lets nothing through.
    /// </summary>
    public async Task<CheckAnswer> CheckAsync(string guard, string host, string? cookie, string? bypass, string? setCookie, bool secure, CancellationToken ct = default)
    {
        if (await StateAsync(guard, ct) is not { } state) return new(false);
        if (!state.On) return new(true);
        var now = _time.GetUtcNow();
        var key = await keys.CookieKeyAsync(guard, ct);
        if (ProtectionCookie.Verify(key, cookie, guard, state.Version, now, host, out var link) && (link is null || state.Links.Contains(link.Value))) return new(true);
        // Gitberth's own uptime check: it reaches the app, never sets a cookie.
        if (bypass is { Length: > 0 } && SameSecret(bypass, UptimeSecret(key, guard))) return new(true);
        if (bypass is { Length: > 0 } && state.Bypass is { Length: > 0 } secret && SameSecret(bypass, secret))
        {
            var mode = setCookie?.Trim().ToLowerInvariant();
            if (mode is not ("true" or "samesitenone")) return new(true);
            var expires = now.AddDays(state.Days);
            return new(true, ProtectionCookie.Header(ProtectionCookie.Make(key, guard, state.Version, expires, host), expires, now, secure, sameSiteNone: mode == "samesitenone"));
        }
        return new(false);
    }

    /// <summary>
    /// What Gitberth's uptime check of a password-protected app sends in x-gitberth-protection-bypass, so it checks the app
    /// itself and not only the password page: a secret of Gitberth's own for the app's guard, never shown. Null when no
    /// password guards the app's domains.
    /// </summary>
    public async Task<string?> UptimeSecretAsync(int appId, CancellationToken ct = default)
    {
        AppDefinition? app, parent = null;
        var fork = false;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app?.ParentAppId is int parentId)
            {
                parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == parentId, ct);
                fork = await db.Previews.AsNoTracking().AnyAsync(p => p.AppId == appId && p.FromFork, ct);
            }
        }
        return app is not null && GuardOf(app, parent, fork) is { } guard ? UptimeSecret(await keys.CookieKeyAsync(guard, ct), guard) : null;
    }

    internal static string UptimeSecret(byte[] key, string guard) => Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("uptime|" + guard)));

    /// <summary>Two secrets compared in constant time, whatever their lengths (their SHA-256s are compared).</summary>
    internal static bool SameSecret(string given, string secret) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>
    /// The address a password try is counted against: the visitor's as cloudflared passed it on (<paramref name="claimed"/>,
    /// Cloudflare's CF-Connecting-IP) when the request came from cloudflared, else the sender's own (<paramref name="peer"/>):
    /// anyone else could claim a new address every few tries. An edge that doesn't say who sent it (its configuration from
    /// before this version, until the next sync) is believed as before.
    /// </summary>
    public async Task<string> VisitorAsync(string? claimed, string? peer, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(peer)) return string.IsNullOrWhiteSpace(claimed) ? "unknown" : claimed.Trim();
        return !string.IsNullOrWhiteSpace(claimed) && await _peers.TrustsAsync(peer.Trim(), ct) ? claimed.Trim() : peer.Trim();
    }

    /// <summary>
    /// A password given on the page, from this address: the right one gets the cookie. Every try is counted as it's taken,
    /// before the password is checked, and an address with 10 in 15 minutes isn't tried until they're over
    /// (<see cref="ProtectionThrottle"/>); the right one takes its try back. One guard takes so many tries a minute and a
    /// share of the checks at once, with a few more waiting: past those, Busy (429), and the try isn't counted.
    /// </summary>
    public async Task<PasswordAnswer> TryPasswordAsync(string guard, string host, string? password, string address, bool secure, CancellationToken ct = default)
    {
        if (await StateAsync(guard, ct) is not { } state) return new(PasswordResult.Gone);
        if (throttle.Take(address) is { } wait) return new(PasswordResult.Throttled, Wait: wait, Name: state.Name);
        var right = false;
        if (state.PasswordHash is { } hash && !string.IsNullOrEmpty(password) && password.Length <= 256)
        {
            if (throttle.TakeGuard(guard) is { } full)
            {
                throttle.Undo(address);
                return new(PasswordResult.Busy, Wait: full, Name: state.Name);
            }
            using var turn = await _guardTurns.EnterAsync(guard, ct);
            if (turn is null || !await EnterVerifyingAsync(ct))
            {
                throttle.Undo(address);
                return new(PasswordResult.Busy, Wait: VerifyWait, Name: state.Name);
            }
            try
            {
                right = AdminPassword.Verify(password, hash);
            }
            finally
            {
                Verifying.Release();
            }
        }
        if (!right)
            return throttle.Wait(address) is { } now ? new(PasswordResult.Throttled, Wait: now, Name: state.Name) : new(PasswordResult.Wrong, Name: state.Name);
        throttle.Undo(address);
        var at = _time.GetUtcNow();
        var expires = at.AddDays(state.Days);
        return new(PasswordResult.SignedIn, ProtectionCookie.Header(ProtectionCookie.Make(await keys.CookieKeyAsync(guard, ct), guard, state.Version, expires, host), expires, at, secure), Name: state.Name);
    }

    /// <summary>
    /// A share link opened at <paramref name="host"/>: while it's alive (not revoked, its time not up) and that's the
    /// address it was made for, the visitor gets a cookie for that address that lasts as long as a signed-in visitor's, or
    /// until the link's end when that's sooner, and ends when the link is revoked. Its use is counted. Null when it doesn't
    /// let anyone in.
    /// </summary>
    public async Task<string?> UseShareAsync(string guard, string host, string? token, bool secure, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128 || ProtectionCookie.ParseGuard(guard) is not { Kind: GuardKind.App or GuardKind.Fork }) return null;
        if (await StateAsync(guard, ct) is not { On: true, LinksOf: int appId } state) return null;
        var hash = Hash(token);
        var now = Now;
        int linkId;
        DateTime? linkEnds;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var link = await db.ShareLinks.FirstOrDefaultAsync(l => l.TokenHash == hash && l.AppId == appId, ct);
            if (link is null || link.RevokedAt is not null || link.ExpiresAt <= now) return null;
            // A link made for one address opens that one only (one made for a fork's preview never opens production).
            if (ProtectionCookie.HostOf(link.Host) != ProtectionCookie.HostOf(host) || ProtectionCookie.HostOf(host).Length == 0) return null;
            link.LastUsedAt = now;
            link.Uses++;
            await db.SaveChangesAsync(ct);
            (linkId, linkEnds) = (link.Id, link.ExpiresAt);
        }
        var at = _time.GetUtcNow();
        var expires = at.AddDays(state.Days);
        if (linkEnds is { } ends && new DateTimeOffset(DateTime.SpecifyKind(ends, DateTimeKind.Utc)) < expires) expires = new DateTimeOffset(DateTime.SpecifyKind(ends, DateTimeKind.Utc));
        // The link's own cookie: it ends when the link is revoked, so the state must know the link is alive.
        if (!state.Links.Contains(linkId)) Forget(guard);
        return ProtectionCookie.Header(ProtectionCookie.Make(await keys.CookieKeyAsync(guard, ct), guard, state.Version, expires, host, linkId), expires, at, secure);
    }

    // A turn at the checks, waiting with no more than so many others, for a while: false when there's none.
    private async Task<bool> EnterVerifyingAsync(CancellationToken ct)
    {
        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref _waiting);
            return false;
        }
        try
        {
            return await Verifying.WaitAsync(VerifyWait, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>The name a guard's page shows: the app's or the site's; null for one Gitberth doesn't know.</summary>
    public async Task<string?> NameAsync(string guard, CancellationToken ct = default) => (await StateAsync(guard, ct))?.Name;

    // ---- Settings ----

    /// <summary>An app's protection, for its Network tab, the API and the agent tools; null when there's no such app.</summary>
    public async Task<ProtectionView?> GetAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = await db.Apps.AsNoTracking().Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return null;
        var links = await db.ShareLinks.AsNoTracking().Where(l => l.AppId == appId).OrderByDescending(l => l.Id).ToListAsync(ct);
        var previews = await db.Apps.AsNoTracking().Where(a => a.ParentAppId == appId).Include(a => a.Domains).ToListAsync(ct);
        var hosts = new List<string>();
        if (app.PasswordScope is PasswordScope.All or PasswordScope.Production)
        {
            hosts.AddRange(app.Domains.OrderByDescending(d => d.Main).ThenBy(d => d.Hostname.Length).Select(d => d.Hostname));
            if (await SiteHostAsync(db, appId, ct) is { } siteHost) hosts.Add(siteHost);
        }
        if (app.PasswordScope is PasswordScope.All or PasswordScope.Previews) hosts.AddRange(previews.SelectMany(p => p.Domains).Select(d => d.Hostname).Order(StringComparer.Ordinal));
        return new ProtectionView(app.Id, app.Name, app.PasswordScope, app.PasswordHash is not null, DaysOf(app.PasswordDays), app.BypassSecret is not null,
            links.Select(View).ToList(), hosts, app.FromRepo && !app.IsPreview, app.Domains.Any(d => d.Protected), app.FromRepo && !app.IsPreview && app.ProtectPreviews);
    }

    // An app's site name (inkwell.example.net), when sites are on and it has one.
    private async Task<string?> SiteHostAsync(GitberthDb db, int appId, CancellationToken ct)
    {
        var site = await db.Sites.AsNoTracking().Where(s => s.AppId == appId).Select(s => new { s.Name, s.Domain }).FirstOrDefaultAsync(ct);
        if (site is null) return null;
        var under = Sites.SiteDomains.Of(site.Domain, await domains.SitesDomainsAsync(ct));
        return under is null ? null : $"{site.Name}.{under}";
    }

    private static ShareLinkView View(ShareLink l) => new(l.Id, l.Host, l.CreatedAt, l.CreatedBy, l.ExpiresAt, l.RevokedAt, l.LastUsedAt, l.Uses);

    /// <summary>
    /// Saves an app's password protection: where it applies, a new password (null keeps the one it has; a new one signs
    /// every visitor out) and how long a visitor stays signed in. Turning it on needs a password. A preview follows its
    /// parent, so it has none of its own. The edge and the tunnel follow at once (a protected domain always goes through
    /// the edge); the error says what's wrong, or what Cloudflare didn't take yet.
    /// </summary>
    public async Task<string?> SaveAsync(int appId, PasswordScope scope, string? password, int? days, CancellationToken ct = default)
    {
        if (password is not null && (password.Length < MinLength || password.Length > 256))
            return $"A password needs at least {MinLength} characters (and at most 256).";
        if (days is int d && d is < 1 or > 365) return "Visitors stay signed in for 1 to 365 days.";
        PasswordScope before;
        string name;
        bool changedPassword;
        int? daysBefore;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app is null) return "That app doesn't exist any more.";
            if (app.IsPreview) return "A preview follows its app's protection: change it on the app's Network tab.";
            if (scope != PasswordScope.Off && password is null && app.PasswordHash is null) return "Choose a password first.";
            if (scope is PasswordScope.Previews && !app.FromRepo) return $"{app.Name} has no previews: only an app deployed from a repo has them.";
            (before, name, daysBefore) = (app.PasswordScope, app.Name, app.PasswordDays);
            changedPassword = password is not null;
            app.PasswordScope = scope;
            if (password is not null)
            {
                app.PasswordHash = AdminPassword.Hash(password);
                app.PasswordVersion++;
            }
            if (days is not null) app.PasswordDays = days == DefaultDays ? null : days;
            app.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        Forget(ProtectionCookie.AppGuard(appId));
        List<AuditChange> changes = [];
        if (before != scope) changes.Add(new("Password protection", Words(before), Words(scope)));
        if (changedPassword) changes.Add(new("Password", null, "changed"));
        if (days is not null && DaysOf(daysBefore) != DaysOf(days)) changes.Add(new("Signed in for", $"{DaysOf(daysBefore)} days", $"{DaysOf(days)} days"));
        if (changes.Count > 0)
            audit?.Record(new AuditEntry("app.protection.changed", before != scope
                    ? scope == PasswordScope.Off ? $"Took the password protection off {name}: anyone can open it again." : $"Password protection on {name}: {Words(scope)}."
                    : changedPassword ? $"Changed {name}'s password: every visitor signed in before has to enter the new one." : $"Changed how long visitors stay signed in to {name}.")
            { AppId = appId, AppName = name, Changes = changes });
        if (before == scope) return null;
        return await SyncAsync(ct);
    }

    /// <summary>
    /// The card's whole choice at once: off, the password (where, a new one or the one it has, how long visitors stay
    /// signed in), or Cloudflare Access (where: its own domains' Protected switches, and its previews' protection). Choosing
    /// one turns the other off. Null when done, else what's wrong or what didn't take yet.
    /// </summary>
    public async Task<string?> ChooseAsync(int appId, ProtectionMode mode, PasswordScope scope, string? password, int? days, CancellationToken ct = default)
    {
        if (await GetAsync(appId, ct) is not { } view) return "That app doesn't exist any more.";
        if (mode != ProtectionMode.Off && scope == PasswordScope.Off) return "Choose where it applies.";
        string? said = null;
        if (mode == ProtectionMode.Password)
        {
            if (await SaveAsync(appId, scope, password, days, ct) is { } error)
            {
                if (!error.StartsWith("Saved", StringComparison.Ordinal) && !error.Contains(DomainService.PasswordWords, StringComparison.Ordinal)) return error;
                said = error;
            }
        }
        else if (view.Scope != PasswordScope.Off)
        {
            said = await SaveAsync(appId, PasswordScope.Off, null, null, ct);
        }
        var access = mode == ProtectionMode.Access ? scope : PasswordScope.Off;
        return await SetAccessAsync(appId, access, ct) ?? said;
    }

    /// <summary>
    /// Cloudflare Access where <paramref name="scope"/> says, and off elsewhere: each of the app's own domains' Protected
    /// switch, and its previews' protection. Turning it on needs Access to be set up (Settings › Domains › Protection).
    /// </summary>
    public async Task<string?> SetAccessAsync(int appId, PasswordScope scope, CancellationToken ct = default)
    {
        var production = scope is PasswordScope.All or PasswordScope.Production;
        var previewsOn = scope is PasswordScope.All or PasswordScope.Previews;
        AppDefinition? app;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            app = await db.Apps.AsNoTracking().Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return "That app doesn't exist any more.";
        List<string> said = [];
        foreach (var d in app.Domains.Where(d => d.Protected != production).OrderBy(d => d.Hostname, StringComparer.Ordinal))
            if ((await domains.SetProtectedAsync(appId, d.Hostname, production, ct)).Error is { } error) said.Add(error);
        if (app.FromRepo && !app.IsPreview && app.ProtectPreviews != previewsOn && previews is not null)
        {
            var saved = await previews.Value.SaveSettingsAsync(appId, Previews.PreviewSettings.Of(app) with { Protect = previewsOn }, ct);
            if ((saved.Problem ?? saved.Warning) is { } problem) said.Add(problem);
        }
        return said.Count == 0 ? null : string.Join(" ", said);
    }

    // The edge and the tunnel follow a change of where protection applies; what didn't is said.
    private async Task<string?> SyncAsync(CancellationToken ct)
    {
        try
        {
            if (!await domains.EnabledAsync(ct)) return null;
            var report = await domains.SyncAsync(ct);
            // The tunnel wasn't reached, or a protected address can't be guarded (it isn't served meanwhile).
            if (report.Exposed is null && report.Notes.FirstOrDefault(n => n.Problem) is { } failed) return $"Saved, but the domains couldn't be updated yet: {failed.Text}";
            return report.Notes.FirstOrDefault(n => n.Problem && n.Text.Contains(DomainService.PasswordWords, StringComparison.Ordinal))?.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The domains couldn't be synced after password protection changed");
            return $"Saved, but the domains couldn't be updated yet ({ex.Message.TrimEnd('.')}). Gitberth tries again with its next sync.";
        }
    }

    /// <summary>
    /// A new share link for one of the app's protected addresses (its main one when none is given), that lets anyone who
    /// opens it in for <paramref name="lasts"/> (null: until it's revoked). Returns its address, or why not.
    /// </summary>
    public async Task<(string? Url, string? Error)> MakeShareLinkAsync(int appId, string? host, TimeSpan? lasts, CancellationToken ct = default)
    {
        if (await GetAsync(appId, ct) is not { } view) return (null, "That app doesn't exist any more.");
        if (view.Scope == PasswordScope.Off) return (null, $"{view.Name} has no password protection, so it needs no share link.");
        if (view.Hosts.Count == 0) return (null, $"{view.Name} has no protected address to share yet: give it a domain first.");
        var to = host is null ? view.Hosts[0] : view.Hosts.FirstOrDefault(h => string.Equals(h, host.Trim(), StringComparison.OrdinalIgnoreCase));
        if (to is null) return (null, $"{host} isn't one of {view.Name}'s protected addresses.");
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = Now;
        var link = new ShareLink
        {
            AppId = appId, TokenHash = Hash(token), TokenProtected = secrets.Protect(token), Host = to, CreatedAt = now,
            CreatedBy = Sources.UploadApps.Who(), ExpiresAt = lasts is { } l ? now + l : null,
        };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.ShareLinks.Add(link);
            await db.SaveChangesAsync(ct);
        }
        Forget(ProtectionCookie.AppGuard(appId));
        audit?.Record(new AuditEntry("app.protection.share.made",
            $"Made a share link for {to} ({view.Name}): it lets whoever opens it in without the password {(link.ExpiresAt is { } e ? $"until {e:yyyy-MM-dd HH:mm} UTC" : "until it's revoked")}.")
        { AppId = appId, AppName = view.Name, Target = to });
        return (Url(to, token), null);
    }

    /// <summary>A share link's address, to copy again (only for those who may see secrets); null when there's no such link.</summary>
    public async Task<string?> ShareUrlAsync(int appId, int linkId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var link = await db.ShareLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == linkId && l.AppId == appId, ct);
        return link is null || secrets.TryUnprotect(link.TokenProtected) is not { Length: > 0 } token ? null : Url(link.Host, token);
    }

    /// <summary>Revokes a share link: it lets nobody in any more, and whoever came in with it is signed out. Null when done, else why not.</summary>
    public async Task<string?> RevokeShareLinkAsync(int appId, int linkId, CancellationToken ct = default)
    {
        string host;
        string name;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var link = await db.ShareLinks.FirstOrDefaultAsync(l => l.Id == linkId && l.AppId == appId, ct);
            if (link is null) return "There's no such share link.";
            if (link.RevokedAt is not null) return null;
            link.RevokedAt = Now;
            await db.SaveChangesAsync(ct);
            host = link.Host;
            name = await db.Apps.AsNoTracking().Where(a => a.Id == appId).Select(a => a.Name).FirstOrDefaultAsync(ct) ?? "the app";
        }
        Forget(ProtectionCookie.AppGuard(appId));
        audit?.Record(new AuditEntry("app.protection.share.revoked", $"Revoked a share link for {host} ({name}): it lets nobody in any more, and whoever came in with it is signed out.")
        { AppId = appId, AppName = name, Target = host });
        return null;
    }

    /// <summary>
    /// Makes the app's bypass secret (again): scripts and test runs send it in x-vercel-protection-bypass. One made again
    /// replaces the old one at once. Returns the new secret, or why not.
    /// </summary>
    public async Task<(string? Secret, string? Error)> MakeBypassAsync(int appId, CancellationToken ct = default)
    {
        var secret = Base64Url(RandomNumberGenerator.GetBytes(24));
        string name;
        bool again;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app is null) return (null, "That app doesn't exist any more.");
            if (app.IsPreview) return (null, "A preview follows its app's protection: make the secret on the app's Network tab.");
            again = app.BypassSecret is not null;
            app.BypassSecret = secrets.Protect(secret);
            await db.SaveChangesAsync(ct);
            name = app.Name;
        }
        Forget(ProtectionCookie.AppGuard(appId));
        audit?.Record(new AuditEntry("app.protection.bypass.made", again
                ? $"Made {name}'s bypass secret again: the old one no longer gets past its password."
                : $"Made a bypass secret for {name}: scripts that send it get past its password.")
        { AppId = appId, AppName = name, Changes = [new("Bypass secret", again ? "set" : null, "new")] });
        return (secret, null);
    }

    /// <summary>The app's bypass secret, to show and copy (only for those who may see secrets); null when it has none.</summary>
    public async Task<string?> BypassAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var saved = await db.Apps.AsNoTracking().Where(a => a.Id == appId).Select(a => a.BypassSecret).FirstOrDefaultAsync(ct);
        return saved is null ? null : secrets.TryUnprotect(saved) is { Length: > 0 } s ? s : null;
    }

    /// <summary>Whether a site of files has a password.</summary>
    public async Task<bool> SiteHasPasswordAsync(int siteId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Sites.AsNoTracking().AnyAsync(s => s.Id == siteId && s.PasswordHash != null, ct);
    }

    /// <summary>
    /// A site of files' password: a new one (which signs every visitor out), or null to take it off. An app's site name
    /// follows its app's protection. The edge follows at once. Null when done, else why not.
    /// </summary>
    public async Task<string?> SetSitePasswordAsync(int siteId, string? password, CancellationToken ct = default)
    {
        if (password is not null && (password.Length < MinLength || password.Length > 256))
            return $"A password needs at least {MinLength} characters (and at most 256).";
        string name;
        bool before;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var site = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct);
            if (site is null) return "That site doesn't exist any more.";
            if (site.AppId is not null) return "This name is an app's: it follows the app's password protection, on its Network tab.";
            before = site.PasswordHash is not null;
            if (password is null && !before) return null;
            site.PasswordHash = password is null ? null : AdminPassword.Hash(password);
            site.PasswordVersion++;
            await db.SaveChangesAsync(ct);
            name = site.Name;
        }
        Forget(ProtectionCookie.SiteGuard(siteId));
        audit?.Record(new AuditEntry("site.password.changed", password is null ? $"Took the password off the site {name}: anyone can open it again."
                : before ? $"Changed the site {name}'s password: every visitor signed in before has to enter the new one." : $"Put the site {name} behind a password.")
        { Target = name, Changes = [new("Password", before ? "set" : "none", password is null ? "none" : before ? "changed" : "set")] });
        return before == (password is not null) ? null : await SyncAsync(ct);
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A share link's address: the host's home page with the token in Vercel's parameter.</summary>
    internal static string Url(string host, string token) => $"https://{host}/?{ShareParameters[0]}={token}";
}
