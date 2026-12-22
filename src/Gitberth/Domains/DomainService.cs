using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Domains;

public enum DomainFix { None, Sync, PointDnsHere, ServeAllPaths }

/// <param name="Warning">Something to know about a domain that works, such as a name the free certificate doesn't cover.</param>
/// <param name="Main">The app's main domain: the address Gitberth tells the app it has (see <see cref="DomainService.MainOf"/>).</param>
/// <param name="Protected">Visitors sign in through Cloudflare Access before they reach the app (<see cref="CustomDomain.Protected"/>).</param>
/// <param name="DownPage">The tunnel sends it to Gitberth's down page now; <paramref name="Summary"/> says why.</param>
/// <param name="Twin">Its other name for the www redirect (www.example.com for example.com), when it's offered or on; null otherwise.</param>
/// <param name="TwinOn">Its other name redirects here (<see cref="CustomDomain.RedirectTwin"/>).</param>
/// <param name="TwinWorking">The other name's route and DNS record lead to Gitberth's edge.</param>
/// <param name="TwinSummary">How the redirect is doing, when it's on.</param>
public sealed record DomainState(string Hostname, bool Working, string Summary, DomainFix Fix, string? Warning = null, bool Main = false, bool Protected = false,
    bool DownPage = false, string? Twin = null, bool TwinOn = false, bool TwinWorking = false, string? TwinSummary = null);

/// <param name="Problem">Why none of the app's domains can be checked or routed right now.</param>
/// <param name="Enabled">Whether domains are turned on in Settings. Off, nothing was checked.</param>
/// <param name="ProtectionProblem">Why a domain can't be put behind Cloudflare Access now (Settings › Domains › Protection); null when it can, or wasn't checked.</param>
/// <param name="EdgeRules">The app's image carries vercel.json's routing: it applies on these domains, through Gitberth's edge.</param>
/// <param name="EdgeRefused">nginx refused those rules at the last sync, in its own words: the domains go straight to the app, without them.</param>
/// <param name="ViaEdge">The app's domains go through Gitberth's edge, which counts their traffic.</param>
/// <param name="Straight">Why they go straight to the app although its switch says through the edge (a check held them, or a tunnel setting); null otherwise.</param>
public sealed record DomainsOverview(bool TokenSaved, TunnelInfo? Tunnel, string? Problem, IReadOnlyList<DomainState> Domains, bool Enabled = true, string? ProtectionProblem = null,
    bool EdgeRules = false, string? EdgeRefused = null, bool ViaEdge = false, string? Straight = null);

public sealed record SyncReport(IReadOnlyList<DomainNote> Notes)
{
    public static SyncReport Nothing { get; } = new([]);

    /// <summary>The tunnel configuration's version after Gitberth changed it, which cloudflared logs once it runs it; null when nothing changed.</summary>
    public long? TunnelVersion { get; init; }

    /// <summary>Where Gitberth sends each running app's domains, by app, whether or not the tunnel could be changed.</summary>
    public IReadOnlyDictionary<int, string>? Targets { get; init; }

    /// <summary>The container each app's domains go to, by app: its own, or a deploy's new version next to it.</summary>
    public IReadOnlyDictionary<int, string>? Containers { get; init; }

    /// <summary>
    /// Protected domains the tunnel still serves without Cloudflare Access after this sync; null when the sync didn't get as
    /// far as the tunnel, so any protected domain may still be served without it.
    /// </summary>
    public IReadOnlySet<string>? Exposed { get; init; }

    public static SyncReport Failed(string why) => new([new DomainNote(null, why, Problem: true)]);

    /// <summary>The notes about these domains, plus the ones about routing in general.</summary>
    public SyncReport For(IEnumerable<string> hostnames)
    {
        var set = hostnames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new SyncReport(Notes.Where(n => n.Hostname is null || set.Contains(n.Hostname)).ToList())
            { TunnelVersion = TunnelVersion, Targets = Targets, Containers = Containers, Exposed = Exposed };
    }
}

/// <summary>A tunnel configuration Gitberth wrote: its version, and when.</summary>
public sealed record TunnelChange(long Version, DateTime At);

/// <param name="Moved">Every one of the app's domains now goes to the container asked for.</param>
/// <param name="Version">The tunnel configuration that does it, for <see cref="DomainService.WaitForTunnelAsync"/>; null when nothing had to change.</param>
public sealed record RouteSwitch(bool Moved, long? Version, SyncReport Report);

/// <summary>What adding a domain did.</summary>
/// <param name="Error">Why it wasn't added; null when it was.</param>
/// <param name="NeedsHostBinding">
/// It wasn't added: cloudflared runs on the host's network, which reaches apps only through a host port, and the app's web
/// port is Internal. <see cref="DomainService.AddAndPublishAsync"/> publishes the web port on the host only and adds it.
/// </param>
/// <param name="HostPort">The host port the web port was published on (host only) to carry the domain; null when nothing was published.</param>
/// <param name="DeploymentId">The deploy without a build that publishes it now; null when none started (nothing was published, or the app is stopped and takes it when it starts).</param>
/// <param name="Plan">
/// An app that isn't deployed from a repo: the change to its container that publishes the web port on <paramref name="HostPort"/>,
/// for the change dialog. Nothing was added or changed yet: once that change is made, <see cref="DomainService.AddWhenPublishedAsync"/>
/// adds the domain.
/// </param>
public sealed record DomainAdd(string? Error, SyncReport Report, bool NeedsHostBinding = false, int? HostPort = null, int? DeploymentId = null, SettingsPlan? Plan = null)
{
    public void Deconstruct(out string? error, out SyncReport report) => (error, report) = (Error, Report);
}

/// <summary>
/// An app's domains, served through the Cloudflare Tunnel on this host the way Vercel serves a project's domains: Gitberth
/// keeps one tunnel route per domain, for every path, to the web port of the app's running container, and a DNS
/// record that sends the domain to the tunnel. Each domain remembers where Gitberth sent it, which tells its rules from
/// anyone else's. Every change goes through one lock, so two never race on the tunnel.
/// It's optional: until domains are turned on in Settings, Gitberth never contacts Cloudflare or reads the tunnel container's settings.
/// </summary>
/// <param name="hostPorts">Picks the host port when adding a domain publishes the web port. Lazy: the map reads the tunnel's routes from here.</param>
/// <param name="actions">Recreates an app to publish its web port. Lazy: deploys route domains through here.</param>
/// <param name="appSettings">Plans publishing the web port of an app that isn't deployed from a repo. Lazy: it depends on this class.</param>
/// <param name="options">Gitberth's own container, which GitHub's webhook route goes to; without it Gitberth counts as running on the host.</param>
/// <param name="down">Which apps' domains show the down page (<see cref="DownWatcher"/>, and a deploy's swap); without it only a held-back protected domain does.</param>
/// <param name="edge">Gitberth's edge, for vercel.json's routing on apps' domains and www redirects; without it neither is routed.</param>
/// <param name="home">
/// This host's engine: cloudflared, Gitberth and its edge run there, and so do the apps of this host's; an app on a server
/// is routed to its own address there (<paramref name="servers"/>).
/// </param>
public sealed partial class DomainService(IDbContextFactory<GitberthDb> dbFactory, SettingsService settings, CloudflareApi cloudflare, TunnelLocator tunnels, Engines.HomeEngine home,
    ILogger<DomainService> logger, Lazy<HostPortMap>? hostPorts = null, Lazy<AppActions>? actions = null, Lazy<AppSettingsService>? appSettings = null,
    GitberthOptions? options = null, DownStates? down = null, Audit.AuditLog? audit = null, Backup.RestoreGate? restoreGate = null, EdgeService? edge = null,
    Deploy.ServerApps? servers = null, RewriteTargets? rewrites = null, EdgeMoves? moves = null, Protection.ProtectionKeys? protectionKeys = null)
{
    public const string TurnedOff = "Domains are turned off in Settings, so Gitberth leaves Cloudflare alone.";

    private readonly IDockerCli _docker = home.Cli;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Cancelled when domains are turned off: a check that runs without the lock stops talking to Cloudflare and cloudflared.
    private CancellationTokenSource _whileOn = new();
    // While a deploy runs an app's new version next to the old one: the container its domains go to instead of its own.
    private readonly ConcurrentDictionary<int, string> _routeTo = new();
    // The last sync got as far as the tunnel, so every protected domain is behind Access or out of the tunnel and no other
    // domain carries Gitberth's check any more, and Cloudflare Access didn't fail only for a moment there (which leaves
    // something a later try can finish). False until such a sync since Gitberth started: RetryRemovalsAsync syncs while
    // it's false and Access has something to do.
    private volatile bool _accessSettled;
    // The last sync didn't get as far as the tunnel (Cloudflare or cloudflared failed, say), so the tunnel may not have
    // what it was to change yet: RetryRemovalsAsync syncs again while it's true. True until a sync gets that far after
    // Gitberth starts: whether the last one before it stopped did isn't known.
    private volatile bool _tunnelBehind = true;
    // Check again in Settings › Domains › Protection found Cloudflare Access working while an application Gitberth made is
    // still to be removed (ProtectionAsync): the token may have its permission back, so RetryRemovalsAsync syncs once more
    // even after a lasting problem. Cleared as a sync starts, so one already under way, which may have asked Access before
    // the permission came back, doesn't count; one that stops before Access leaves Access unsettled anyway.
    private volatile bool _accessRecheck;

    /// <summary>How often <see cref="WaitForTunnelAsync"/> reads cloudflared's log.</summary>
    internal TimeSpan TunnelPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The newest tunnel configuration Gitberth wrote since it started: what cloudflared should be running now.</summary>
    public TunnelChange? LastTunnelChange { get; private set; }

    public async Task<bool> EnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.DomainsEnabled, ct) == "true";

    /// <summary>
    /// Turns domains on or off. Turning them off changes nothing in Cloudflare: the tunnel, DNS, token and domains stay as
    /// they are, and a check still running stops. Turned back on with a token saved, Gitberth picks up where it left off: it
    /// syncs, which also finishes the removals saved while domains were off.
    /// </summary>
    public async Task<SyncReport> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        // Under the lock: once this returns, no sync is still running against the old setting.
        await _gate.WaitAsync(ct);
        try
        {
            await settings.SetAsync(SettingKeys.DomainsEnabled, enabled ? "true" : null, ct);
            AuditSetting(enabled ? "domains.enabled" : "domains.disabled", enabled ? "Turned domains on: Gitberth manages apps' domains through Cloudflare."
                : "Turned domains off: Gitberth leaves Cloudflare alone, and the tunnel and DNS stay as they are.", "domains", [new("Domains", null, enabled ? "on" : "off")]);
            if (!enabled)
            {
                // After the setting is saved, so a check that reads it after this sees it off, and one that read it before is stopped.
                Interlocked.Exchange(ref _whileOn, new CancellationTokenSource()).Cancel();
                return SyncReport.Nothing;
            }
            return await TokenSavedAsync(ct) ? await SyncCoreAsync(widen: null, ct) : SyncReport.Nothing;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The tunnel Gitberth manages, for display. Looking never changes anything.</summary>
    public async Task<(TunnelInfo? Tunnel, string? Problem)> FindTunnelAsync(CancellationToken ct = default)
    {
        // Taken before the setting is read: see SetEnabledAsync.
        using var whileOn = CancellationTokenSource.CreateLinkedTokenSource(ct, _whileOn.Token);
        try
        {
            return await EnabledAsync(ct) ? await ResolveTunnelAsync(connect: false, whileOn.Token) : (null, TurnedOff);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, TurnedOff);
        }
    }

    public async Task<bool> TokenSavedAsync(CancellationToken ct = default) => await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not null;

    /// <summary>
    /// What Cloudflare says of the saved token now (taken, its status and its expiry), for the token watch and Settings'
    /// Check the token. Null while domains are off (Gitberth never contacts Cloudflare then), once they're turned off while
    /// it asks, or when no token is saved. An account-owned token is verified under the tunnel's account, as saving it is;
    /// without the tunnel it can't be checked.
    /// </summary>
    public async Task<CloudflareTokenCheck?> CheckTokenAsync(CancellationToken ct = default)
    {
        // Taken before the setting is read (see SetEnabledAsync): domains turned off meanwhile stop the verify calls too, so
        // once the switch is off nothing more of this reaches Cloudflare.
        using var whileOn = CancellationTokenSource.CreateLinkedTokenSource(ct, _whileOn.Token);
        try
        {
            if (!await EnabledAsync(ct) || await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token) return null;
            var (tunnel, problem) = await FindTunnelAsync(whileOn.Token);
            whileOn.Token.ThrowIfCancellationRequested();
            if (tunnel is null) return new CloudflareTokenCheck(false, null, null, problem ?? "Gitberth can't find the tunnel on this host.");
            return await cloudflare.CheckTokenAsync(token, tunnel.AccountId, whileOn.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<List<string>> HostnamesAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Domains.AsNoTracking().Where(d => d.AppId == appId).OrderBy(d => d.Id).Select(d => d.Hostname).ToListAsync(ct);
    }

    /// <summary>
    /// The app's main domain: the one chosen as main, else the shortest, the way Vercel picks a project's production URL
    /// (of two the same length, the one added first). Null when it has none.
    /// </summary>
    public static string? MainOf(IEnumerable<CustomDomain> domains)
    {
        // One being added has no ID yet, and comes last, as it will once it's saved.
        var list = domains.OrderBy(d => d.Id == 0 ? int.MaxValue : d.Id).ToList();
        return (list.FirstOrDefault(d => d.Main) ?? list.OrderBy(d => d.Hostname.Length).FirstOrDefault())?.Hostname;
    }

    /// <summary>
    /// The app's main domain (see <see cref="MainOf"/>), or null when it has none. Only reads Gitberth's own records, and
    /// counts while domains are turned off too: their routes stay in the tunnel, so the app is still reached there.
    /// </summary>
    public async Task<string?> MainHostnameAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return MainOf(await db.Domains.AsNoTracking().Where(d => d.AppId == appId).ToListAsync(ct));
    }

    /// <summary>
    /// Makes a domain the app's main one. The app is told its address at build time too (NEXT_PUBLIC_VERCEL_URL, say), so
    /// a running app is marked as needing a new build. Returns why it couldn't, or null.
    /// </summary>
    public async Task<string?> SetMainAsync(int appId, string hostname, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return TurnedOff;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var app = await db.Apps.Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app?.Domains.FirstOrDefault(d => d.Hostname == hostname) is not { } chosen) return $"{hostname} isn't one of this app's domains.";
            var before = MainOf(app.Domains);
            foreach (var d in app.Domains) d.Main = d == chosen;
            MarkIfAddressChanged(app, before, app.Domains);
            await db.SaveChangesAsync(ct);
            await AuditAppAsync(appId, "app.domain.main", hostname, name => $"Made {hostname} {name}'s main domain.", changes: [new("Main domain", before, hostname)]);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // A running app built with its old address needs a new build to get the new one. An app installed from a template is told
    // its address (APP_URL…) by every deploy, so one without a build applies it (Apply now).
    private static void MarkIfAddressChanged(AppDefinition app, string? before, IEnumerable<CustomDomain> now)
    {
        if (app.CurrentImage is null || MainOf(now) == before) return;
        if (app.TemplateId is not null) app.ConfigChangePending = true;
        else app.RebuildPending = true;
    }

    /// <summary>Checks the token against the tunnel on this host, saves both, and routes every app's domains.</summary>
    public async Task<(string? Error, SyncReport Report, TunnelInfo? Tunnel)> SaveTokenAsync(string token, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        var saved = await SaveTokenCoreAsync(token, ct);
        // The token itself never goes in the log: only that one was saved, for which tunnel.
        AuditSetting("domains.token.saved", saved.Tunnel is { } t && saved.Error is null
                ? $"Saved a Cloudflare API token for the tunnel {t.TunnelId[..Math.Min(8, t.TunnelId.Length)]} ({t.ContainerName})."
                : "Saving a Cloudflare API token", "Cloudflare token", error: saved.Error);
        return saved;
    }

    private async Task<(string? Error, SyncReport Report, TunnelInfo? Tunnel)> SaveTokenCoreAsync(string token, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return (TurnedOff, SyncReport.Nothing, null);
            var scan = await tunnels.FindAllAsync(ct);
            var savedId = await settings.GetAsync(SettingKeys.CloudflareTunnelId, ct);
            var ids = scan.Tunnels.Select(t => t.TunnelId).Distinct().ToList();
            var chosen = ids.Count == 1 ? ids[0] : ids.FirstOrDefault(id => id == savedId);
            if (chosen is null)
            {
                return (ids.Count > 1
                    ? $"More than one Cloudflare tunnel runs on this host ({string.Join(", ", scan.Tunnels.Select(t => t.ContainerName))}). Stop the ones Gitberth shouldn't manage, then save the token again."
                    : NoTunnel(scan), SyncReport.Nothing, null);
            }
            var found = scan.Tunnels.First(t => t.TunnelId == chosen);
            // The token is checked before anything about cloudflared changes.
            DateTimeOffset? expires;
            try
            {
                expires = await cloudflare.VerifyTokenAsync(token, found.AccountId, ct);
                await cloudflare.GetTunnelConfigAsync(token, found.AccountId, found.TunnelId, ct);
            }
            catch (CloudflareApiException ex)
            {
                return (ex.Message, SyncReport.Nothing, found);
            }
            var (tunnel, problem) = await ReachableAsync(found, connect: true, ct);
            if (tunnel is null) return (problem, SyncReport.Nothing, found);
            await settings.SetSecretAsync(SettingKeys.CloudflareToken, token, ct);
            await settings.SetAsync(SettingKeys.CloudflareTunnelId, tunnel.TunnelId, ct);
            // When it expires, as Cloudflare's verify said: Settings shows it, and the token watch warns ahead of it.
            await settings.SetAsync(Credentials.CredentialKeys.CloudflareTokenExpires, expires?.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ct);
            // A new token may see Access where the old one couldn't, and may change the zones' rules.
            _team = null;
            _firewallApplied = null;
            return (null, await SyncCoreAsync(widen: null, ct), tunnel);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveTokenAsync(CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        await _gate.WaitAsync(ct);
        try
        {
            await settings.SetSecretAsync(SettingKeys.CloudflareToken, null, ct);
            await settings.SetAsync(SettingKeys.CloudflareTunnelId, null, ct);
            await settings.SetAsync(Credentials.CredentialKeys.CloudflareTokenExpires, null, ct);
            AuditSetting("domains.token.removed", "Removed the Cloudflare API token: routes already in the tunnel stay as they are.", "Cloudflare token");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Adds a domain to the app and routes it. When cloudflared runs on the host's network and the app's web port is
    /// Internal, the tunnel couldn't reach the app, so nothing is added and the result says NeedsHostBinding: that's
    /// <see cref="AddAndPublishAsync"/>'s to do.
    /// </summary>
    public async Task<DomainAdd> AddAsync(int appId, string input, CancellationToken ct = default) => await AuditAddAsync(appId, input, await AddCoreAsync(appId, input, ct));

    // An added domain in the audit log, or why it wasn't added; nothing while it waits for its web port to be published.
    private async Task<DomainAdd> AuditAddAsync(int appId, string input, DomainAdd added)
    {
        if (added.NeedsHostBinding || added.Plan is not null) return added;
        var hostname = DomainNames.Normalize(input) ?? input.Trim();
        await AuditAppAsync(appId, "app.domain.added", hostname,
            name => added.HostPort is int port
                ? $"Added the domain {hostname} to {name}: its web port is published on the host only (port {port}) so the tunnel reaches it."
                : $"Added the domain {hostname} to {name}.",
            name => $"Couldn't add the domain {hostname} to {name}", added.Error);
        return added;
    }

    private async Task<DomainAdd> AddCoreAsync(int appId, string input, CancellationToken ct)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        var hostname = DomainNames.Normalize(input);
        if (DomainNames.Problem(hostname) is { } problem) return new(problem, SyncReport.Nothing);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return new(TurnedOff, SyncReport.Nothing);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                if (await TakenAsync(db, appId, hostname!, ct) is { } taken) return new(taken, SyncReport.Nothing);
                var app = await db.Apps.Include(a => a.Domains).Include(a => a.Ports).AsSplitQuery().FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app is null) return new("This app doesn't exist any more.", SyncReport.Nothing);
                if (!app.OnServer && PortRules.WebOf(app.Ports) is { Access: PortAccess.Internal } && await TunnelOnHostAsync(ct))
                    return new(PortRules.NeedsHostPort(hostname!), SyncReport.Nothing, NeedsHostBinding: true);
                await AddDomainAsync(db, app, hostname!, ct);
                await db.SaveChangesAsync(ct);
            }
            return new(null, await SyncCoreAsync(widen: null, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Adds a domain to an app whose web port is Internal while cloudflared runs on the host's network, which reaches apps
    /// only through a host port (6d): the web port is published on the host only (the LAN still can't reach it), on the
    /// port the host-port map suggests, the domain is saved, and the app is recreated once to take the port when it runs;
    /// a stopped app takes it when it starts. The deploy's domain sync then writes the route. When the tunnel can reach
    /// the web port as it is, the domain is just added (<see cref="AddAsync"/>).
    /// Any other app's ports are its container's, so nothing is saved here: the result carries the change engine's plan
    /// for publishing the web port (<see cref="DomainAdd.Plan"/>), the owner confirms it in the change dialog, and
    /// <see cref="AddWhenPublishedAsync"/> adds the domain once the port is published.
    /// </summary>
    public async Task<DomainAdd> AddAndPublishAsync(int appId, string input, CancellationToken ct = default) =>
        await AuditAddAsync(appId, input, await AddAndPublishCoreAsync(appId, input, ct));

    private async Task<DomainAdd> AddAndPublishCoreAsync(int appId, string input, CancellationToken ct)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        var hostname = DomainNames.Normalize(input);
        if (DomainNames.Problem(hostname) is { } problem) return new(problem, SyncReport.Nothing);
        var map = hostPorts?.Value ?? throw new InvalidOperationException("Publishing a web port needs the host-port map.");
        int port;
        // An app that isn't deployed from a repo: its container, its ports as Gitberth has them, and its web port.
        (string Container, string Loaded, int WebPort)? other = null;
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return new(TurnedOff, SyncReport.Nothing);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                if (await TakenAsync(db, appId, hostname!, ct) is { } taken) return new(taken, SyncReport.Nothing);
                var app = await db.Apps.Include(a => a.Domains).Include(a => a.Ports).AsSplitQuery().FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app is null) return new("This app doesn't exist any more.", SyncReport.Nothing);
                if (PortRules.WebOf(app.Ports) is not { } web) return new("Add a web port in Ports first: domains go to the web port.", SyncReport.Nothing);
                if (app.OnServer || web.Access != PortAccess.Internal || !await TunnelOnHostAsync(ct))
                {
                    await AddDomainAsync(db, app, hostname!, ct);
                    await db.SaveChangesAsync(ct);
                    return new(null, await SyncCoreAsync(widen: null, ct));
                }
                try
                {
                    // The app's other host ports are its own, so the map doesn't count them: they're left out here.
                    port = await map.SuggestAsync(web.ContainerPort, "tcp", new HostPortOwner(app.ContainerName, app.Id),
                        app.Ports.Where(p => p != web && p.HostPort is not null).Select(p => p.HostPort!.Value), ct);
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or System.Text.Json.JsonException)
                {
                    return new($"Docker didn't say which host ports are in use ({ex.Message}). Try again in a moment.", SyncReport.Nothing);
                }
                if (!app.Deployed) other = (app.ContainerName, AppSettingsModel.PortsKey(app.Ports), web.ContainerPort);
                else
                {
                    (web.Access, web.HostPort, web.HostIp) = (PortAccess.HostOnly, port, null);
                    if (app.CurrentImage is not null) app.ConfigChangePending = true;
                    app.UpdatedAt = DateTime.UtcNow;
                    await AddDomainAsync(db, app, hostname!, ct);
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
        // Planned without the lock: the plan reads the app as the catalog has it, domains included.
        if (other is { } container) return await PlanPublishAsync(container.Container, container.Loaded, container.WebPort, port, ct);
        map.ForgetSaved();
        // Its route can only be written once the container publishes the port: the deploy's domain sync does that.
        var deploymentId = actions is null ? null : await actions.Value.ApplyIfRunningAsync(appId, ct);
        return new(null, SyncReport.Nothing, HostPort: port, DeploymentId: deploymentId);
    }

    // Any other app's web port is published by a change to its container: the change engine's plan for it, from the
    // container's ports as they are, with the web port on the host only. Nothing is saved.
    private async Task<DomainAdd> PlanPublishAsync(string container, string loaded, int webPort, int port, CancellationToken ct)
    {
        var service = appSettings?.Value ?? throw new InvalidOperationException("Publishing an app's web port needs the settings service.");
        if (await service.LoadAsync(container, ct) is not { } view) return new($"There's no app called {container} any more.", SyncReport.Nothing);
        var rows = view.Container.Ports
            .Select(r => new PortRow { ContainerPort = r.ContainerPort, Protocol = r.Protocol, Access = r.Access, HostPort = r.HostPort, HostIp = r.HostIp })
            .ToList();
        if (rows.FirstOrDefault(r => r.ContainerPort == webPort && PortRules.ProtocolOf(r.Protocol) == "tcp") is not { } web) rows.Add(web = new PortRow { ContainerPort = webPort });
        (web.Access, web.HostPort, web.HostIp, web.IsWeb) = (PortAccess.HostOnly, port, null, true);
        var plan = await service.PlanPortsAsync(container, view.ContainerId, rows, loaded, ct);
        return new(null, SyncReport.Nothing, HostPort: port, Plan: plan);
    }

    /// <summary>
    /// Adds a domain once the change that publishes the app's web port (<see cref="DomainAdd.Plan"/>) is over. When it
    /// published the port, the domain is saved and routed (the tunnel goes to the port as the container publishes it);
    /// when it didn't (it failed, or was rolled back), nothing is added and the result says why.
    /// </summary>
    /// <param name="publishing">The change's completion (<see cref="PortChangeJob.Completion"/>).</param>
    public async Task<DomainAdd> AddWhenPublishedAsync(int appId, string input, Task<PortChangeResult> publishing, CancellationToken ct = default) =>
        await AuditAddAsync(appId, input, await AddWhenPublishedCoreAsync(appId, input, publishing, ct));

    private async Task<DomainAdd> AddWhenPublishedCoreAsync(int appId, string input, Task<PortChangeResult> publishing, CancellationToken ct)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        var hostname = DomainNames.Normalize(input);
        if (DomainNames.Problem(hostname) is { } problem) return new(problem, SyncReport.Nothing);
        var published = await publishing.WaitAsync(ct);
        if (!published.Ok) return new($"{hostname} wasn't added: its web port wasn't published. {published.Message}", SyncReport.Nothing);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return new(TurnedOff, SyncReport.Nothing);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                if (await TakenAsync(db, appId, hostname!, ct) is { } taken) return new(taken, SyncReport.Nothing);
                var app = await db.Apps.Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app is null) return new("This app doesn't exist any more.", SyncReport.Nothing);
                await AddDomainAsync(db, app, hostname!, ct);
                await db.SaveChangesAsync(ct);
            }
            return new(null, await SyncCoreAsync(widen: null, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Why a domain can't be added to an app, as Add would say it: it's already the app's, another app's, GitHub's webhook
    /// host or the status page's. Null when it's free. <paramref name="appId"/> is null for an app that's still to be made.
    /// </summary>
    public async Task<string?> UnavailableAsync(int? appId, string hostname, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await TakenAsync(db, appId ?? 0, hostname, ct);
    }

    // Why the domain can't be added to the app: it's already this app's, or another's.
    private static async Task<string?> TakenAsync(GitberthDb db, int appId, string hostname, CancellationToken ct)
    {
        if (await db.Settings.AsNoTracking().AnyAsync(s => s.Key == SettingKeys.GitHubWebhookHost && s.Value == hostname, ct))
            return $"{hostname} is where GitHub's webhooks reach Gitberth (Settings › GitHub integration), so it can't be an app's domain.";
        if (await db.Settings.AsNoTracking().AnyAsync(s => s.Key == SettingKeys.StatusHost && s.Value == hostname, ct))
            return $"{hostname} is the status page's (Settings › Uptime and status page), so it can't be an app's domain.";
        if (await RedirectingAsync(db, hostname, ct) is { } redirecting) return redirecting;
        // A site's name under a sites' domain is that site's: a domain of its own would take its visitors.
        var sitesSettings = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKeys.SitesDomain || s.Key == SettingKeys.SitesDomains).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        foreach (var sites in Sites.SiteDomains.Parse(sitesSettings.GetValueOrDefault(SettingKeys.SitesDomains), sitesSettings.GetValueOrDefault(SettingKeys.SitesDomain)))
            if (hostname.EndsWith("." + sites, StringComparison.Ordinal) && hostname[..^(sites.Length + 1)] is var label && !label.Contains('.')
                && await db.Sites.AsNoTracking().AnyAsync(s => s.Name == label, ct))
                return $"{hostname} is the address of the site {label} (Sites), so it can't be an app's domain too.";
        if (await db.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Hostname == hostname, ct) is not { } owner) return null;
        var name = await db.Apps.AsNoTracking().Where(a => a.Id == owner.AppId).Select(a => a.Name).FirstOrDefaultAsync(ct);
        return owner.AppId == appId ? $"{hostname} is already one of this app's domains." : $"{hostname} already belongs to {name ?? "another app"}.";
    }

    private static async Task AddDomainAsync(GitberthDb db, AppDefinition app, string hostname, CancellationToken ct)
    {
        var before = MainOf(app.Domains);
        var domain = new CustomDomain { AppId = app.Id, Hostname = hostname };
        // Still on its way out from another app: its old route is this domain's to replace.
        if (await db.DomainRemovals.FindAsync([hostname], ct) is { } removal)
        {
            domain.Service = removal.Service;
            db.DomainRemovals.Remove(removal);
        }
        // Once GitHub's webhook host, it's the app's now: what's on it was never Gitberth's webhook's to move or remove.
        await ForgetEarlierHostsAsync(db, [hostname], ct);
        app.Domains.Add(domain);
        MarkIfAddressChanged(app, before, app.Domains);
    }

    // cloudflared on the host's network reaches apps only through a host port; on the shared network, by name.
    private async Task<bool> TunnelOnHostAsync(CancellationToken ct) => (await ResolveTunnelAsync(connect: false, ct)).Tunnel?.HostNetwork == true;

    /// <summary>
    /// Takes a domain off the app. The removal is saved with it, so its route and the DNS record Gitberth added come out
    /// even when Cloudflare can't be reached right now: every sync tries again (and <see cref="RemovalRetry"/> every 15
    /// minutes while one is pending), and nothing takes the route over meanwhile.
    /// </summary>
    public async Task<SyncReport> RemoveAsync(int appId, string hostname, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return SyncReport.Failed(TurnedOff);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var app = await db.Apps.Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app?.Domains.FirstOrDefault(d => d.Hostname == hostname) is not { } row) return SyncReport.Nothing;
                var before = MainOf(app.Domains);
                db.Domains.Remove(row);
                await AddRemovalAsync(db, row, ct);
                MarkIfAddressChanged(app, before, app.Domains.Where(d => d != row));
                await db.SaveChangesAsync(ct);
            }
            await AuditAppAsync(appId, "app.domain.removed", hostname, name => $"Took the domain {hostname} off {name}: its route and the DNS record Gitberth added go.");
            return await SyncCoreAsync(widen: null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes the app's row, saving the removal of its domains in the same transaction, so their routes can't stay on a
    /// port the next new app may be given. Then takes the domains out of the tunnel, or, while domains are turned off,
    /// leaves that for when they're turned back on.
    /// </summary>
    public async Task<SyncReport> DeleteAppAsync(int appId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            List<string> hostnames;
            bool named;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var app = await db.Apps.Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app is null) return SyncReport.Nothing;
                hostnames = app.Domains.Select(d => d.Hostname).ToList();
                // A site name goes with the app (its row's foreign key): the edge stops sending it there at the sync below.
                named = await db.Sites.AnyAsync(s => s.AppId == appId, ct);
                foreach (var domain in app.Domains) await AddRemovalAsync(db, domain, ct);
                db.Apps.Remove(app);
                await db.SaveChangesAsync(ct);
            }
            return (hostnames.Count == 0 && !named) || !await EnabledAsync(ct) ? SyncReport.Nothing : (await SyncCoreAsync(widen: null, ct)).For(hostnames);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task AddRemovalAsync(GitberthDb db, CustomDomain domain, CancellationToken ct)
    {
        if (await db.DomainRemovals.FindAsync([domain.Hostname], ct) is { } existing) existing.Service = domain.Service ?? existing.Service;
        else db.DomainRemovals.Add(new DomainRemoval { Hostname = domain.Hostname, Service = domain.Service });
        // Its www redirect's other name goes with it.
        await AddTwinRemovalAsync(db, domain, ct);
        // Its Access application goes too, and is remembered until it's gone: the removal may be done long before.
        if (domain.AccessAppId is { } appId)
        {
            var leftovers = await LeftoversAsync(db, ct);
            leftovers[domain.Hostname] = appId;
            await SetLeftoversAsync(db, leftovers, ct);
        }
    }

    /// <summary>Opens a domain kept on its path filters to every path of the app, when someone chooses to.</summary>
    public async Task<SyncReport> ServeAllPathsAsync(int appId, string hostname, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return SyncReport.Failed(TurnedOff);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var row = await db.Domains.FirstOrDefaultAsync(d => d.AppId == appId && d.Hostname == hostname, ct);
                if (row is null) return SyncReport.Nothing;
                row.KeepPaths = false;
                await db.SaveChangesAsync(ct);
            }
            await AuditAppAsync(appId, "app.domain.allpaths", hostname, name => $"{hostname} serves every path of {name} now, not only the ones kept in Cloudflare.",
                changes: [new("Paths", "some", "all")]);
            return await SyncCoreAsync(widen: hostname, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Tries again what a sync couldn't finish, for <see cref="RemovalRetry"/>: a sync like any other, under the same lock,
    /// when domains are on, a token is saved, and the last sync didn't get as far as the tunnel (or none has since Gitberth
    /// started, so the first try after a restart syncs once), a domain taken off an app still has its route or DNS record
    /// to remove, or Cloudflare Access isn't settled (it failed only for a moment, say). Then a protected domain may still
    /// be served without Access or be out of the tunnel for now, one no longer protected may still be behind it, or a
    /// domain that's gone may still have its Access application. A lasting problem with Access (Zero Trust not set up,
    /// nobody allowed in, a token without the permission) isn't tried again, for a domain the app still has or one that's
    /// gone: it waits for the next sync (a change, or Fix), or, for an application Gitberth made that's still to be removed,
    /// for Check again in Settings › Domains › Protection to find Access working (<see cref="ProtectionAsync"/>), after
    /// which it's tried once more. Otherwise it asks nothing of Cloudflare or the tunnel's container. Null when there was
    /// nothing to try.
    /// </summary>
    public async Task<SyncReport?> RetryRemovalsAsync(CancellationToken ct = default)
    {
        // Not while a restore runs: it syncs once every app is back.
        if (restoreGate?.Holding == true) return null;
        // Gitberth's own records first, without the lock: nearly always there's nothing pending.
        if (!await PendingAsync(ct)) return null;
        await _gate.WaitAsync(ct);
        try
        {
            // Again under the lock: a sync may have finished them meanwhile, or domains been turned off.
            if (!await EnabledAsync(ct) || !await TokenSavedAsync(ct) || !await PendingAsync(ct)) return null;
            return await SyncCoreAsync(widen: null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // A sync to finish (none has got as far as the tunnel since Gitberth started, or the last one didn't), a removal to
    // finish, or (until a sync settles it) Access with something left to do: a protected domain, an application Gitberth
    // made for a domain no longer protected, or gone, or a check it put in the tunnel for one. A lasting problem with
    // Access settles it too: that waits for the next sync rather than the retry every 15 minutes, or for Check again to
    // find Access working (_accessRecheck), which has it tried once more.
    private async Task<bool> PendingAsync(CancellationToken ct)
    {
        // Or Gitberth's edge couldn't be got running.
        // An app still waiting to move onto the edge (its check couldn't run, or it didn't answer yet) is checked again too.
        // Or an app's firewall couldn't be put at Cloudflare because Cloudflare failed for a moment.
        if (_tunnelBehind || _edgeBehind || _edgeStaged || _firewallBehind) return true;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.DomainRemovals.AnyAsync(ct)) return true;
        if (_accessSettled && !_accessRecheck) return false;
        if ((await LeftoversAsync(db, ct)).Count > 0 || await db.Domains.AnyAsync(d => d.Protected || d.AccessAppId != null, ct)) return true;
        // No domain is protected, so every check Gitberth remembers putting in the tunnel is one to take off.
        return (await ChecksAsync(ct)).Count > 0;
    }

    /// <summary>
    /// Makes the tunnel and DNS match Gitberth. See <see cref="SyncCoreAsync"/>. Nothing while a restore runs (each app's
    /// deploy asks): the restore syncs once, when every app is back.
    /// </summary>
    public async Task<SyncReport> SyncAsync(CancellationToken ct = default)
    {
        if (restoreGate?.Holding == true) return new SyncReport([]);
        await _gate.WaitAsync(ct);
        try
        {
            return await SyncCoreAsync(widen: null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// With the lock held:
    /// <list type="bullet">
    /// <item>takes over dashboard routes that already go exactly where Gitberth would send them;</item>
    /// <item>keeps a domain someone narrowed in the dashboard narrowed, except the one being widened on request (<paramref name="widen"/>);</item>
    /// <item>sends every domain of a running app to its web port on its container: one rule for every path, or its own
    /// path rules re-pointed when it keeps them;</item>
    /// <item>adds missing DNS records, and finishes pending removals.</item>
    /// </list>
    /// A stopped app's routes stay as they are. DNS records that point somewhere else are only reported;
    /// <see cref="PointDnsHereAsync"/> replaces them when asked.
    /// </summary>
    private async Task<SyncReport> SyncCoreAsync(string? widen, CancellationToken ct)
    {
        var notes = new List<DomainNote>();
        long? version = null;
        IReadOnlyDictionary<int, string>? targets = null;
        IReadOnlyDictionary<int, string>? containers = null;
        IReadOnlySet<string>? exposed = null;
        // Until this sync has written the tunnel, a protected domain may still be served without Access, and what this sync
        // was to change isn't there yet.
        _accessSettled = false;
        _tunnelBehind = true;
        _accessRecheck = false;
        try
        {
            if (!await EnabledAsync(ct)) return SyncReport.Failed(TurnedOff);
            if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token)
                return SyncReport.Failed("Domains aren't routed: Gitberth has no Cloudflare token. Add one in Settings.");
            var (tunnel, problem) = await ResolveTunnelAsync(connect: true, ct);
            if (tunnel is null) return SyncReport.Failed("Domains aren't routed: " + problem);
            var config = await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct);
            var ingress = config["ingress"] as JsonArray ?? [];

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var apps = await db.Apps.Include(a => a.Ports).Include(a => a.Domains).AsSplitQuery().ToListAsync(ct);
            var removals = await db.DomainRemovals.ToListAsync(ct);
            var picked = await ServicesAsync(apps, tunnel, ct);
            var services = picked.ToDictionary(p => p.Key, p => p.Value.Service);
            containers = picked.ToDictionary(p => p.Key, p => p.Value.Container);
            // The sites: every name under each of their domains goes to the edge through one catch-all route per domain
            // (*.example.net), and the edge serves each (its files, or the app that has the name).
            var sitesDomains = await SitesDomainsAsync(ct);
            var wildcards = sitesDomains.Select(d => "*." + d).ToList();
            var sitesPlan = sitesDomains.Count == 0 ? null
                : new SitesPlan(sitesDomains, (await db.Sites.AsNoTracking().Where(s => s.AppId != null).Select(s => new { s.AppId, s.Name, s.Domain }).ToListAsync(ct))
                    .Select(s => (s.AppId!.Value, s.Name, Sites.SiteDomains.Of(s.Domain, sitesDomains)!)).ToList())
                {
                    // The sites of files with a password: the edge puts its gate in front of each.
                    Guarded = (await db.Sites.AsNoTracking().Where(s => s.AppId == null && s.PasswordHash != null).Select(s => new { s.Id, s.Name, s.Domain }).ToListAsync(ct))
                        .Select(s => ($"{s.Name}.{Sites.SiteDomains.Of(s.Domain, sitesDomains)}", Protection.ProtectionCookie.SiteGuard(s.Id))).ToList(),
                };
            // Gitberth's edge, made ready before the tunnel sends anyone there: every app's domains go through it (its
            // vercel.json rules apply there, and its traffic is counted), and each www redirect's other name goes there.
            var edgePlan = await PlanEdgeAsync(apps, picked, tunnel, notes, ct, sitesPlan, ingress);
            // From now on, one waiting to remove the edge leaves it, however this sync ends.
            _edgeWanted = edgePlan.Wanted;
            _edgeApps = edgePlan.Service is null ? new HashSet<int>() : edgePlan.Apps;
            _edgeStaged = edgePlan.Service is not null && edgePlan.Staged.Count > 0;
            // An app whose server is in the edge now while its domains still go straight: checked, then moved by a sync.
            if (edgePlan.Service is not null) CheckStaged(apps, picked, edgePlan.Staged);
            string Effective(int appId, string service) => edgePlan.Service is { } through && edgePlan.Apps.Contains(appId) ? through : service;
            targets = services.ToDictionary(s => s.Key, s => Effective(s.Key, s.Value));

            // GitHub's webhook host, which goes to Gitberth itself (paths /hooks/github and /hooks/deploy/<token> only), and where that is.
            var webhookHost = await WebhookHostAsync(ct);
            // The status page's host, which goes to Gitberth's public status page as a whole.
            var statusHost = await StatusHostAsync(ct);
            // The guest passes alive: each one's address goes to Gitberth, with its marker host.
            var now = DateTime.UtcNow;
            var guests = (await db.GuestPasses.AsNoTracking().Where(g => g.EndedAt == null).ToListAsync(ct))
                .Where(g => g.ClosesAt is null || g.ClosesAt > now)
                .Select(g => ($"{g.Label}.{g.Domain}", Public.MarkerHosts.Guest(g.Label))).ToList();
            var known = apps.SelectMany(a => a.Domains).Select(d => d.Hostname).Concat(removals.Select(r => r.Hostname)).ToHashSet();
            // A www redirect's other name is never taken over as a domain.
            known.UnionWith(apps.SelectMany(a => a.Domains).Where(d => d.RedirectTwin).Select(d => TwinOf(d.Hostname)));
            if (webhookHost is not null) known.Add(webhookHost);
            if (statusHost is not null) known.Add(statusHost);
            // Never through a deploy's temporary container: whatever else the tunnel sends to its spare port isn't the app's.
            var adoptable = services.Where(s => !_routeTo.ContainsKey(s.Key)).ToDictionary(s => s.Key, s => s.Value);
            var mainBefore = apps.ToDictionary(a => a.Id, a => MainOf(a.Domains));
            foreach (var (hostname, appId, keepPaths, service) in TunnelRoutes.FindAdoptable(ingress, apps, adoptable, known))
            {
                var app = apps.First(a => a.Id == appId);
                app.Domains.Add(new CustomDomain { AppId = appId, Hostname = hostname, KeepPaths = keepPaths, Service = service });
                MarkIfAddressChanged(app, mainBefore[app.Id], app.Domains);
                notes.Add(new DomainNote(hostname, keepPaths
                    ? $"Took over {hostname}. The tunnel sends only some of its addresses to {app.Name}, and it stays that way until you choose to serve every path on {app.Name}'s Network tab."
                    : $"Took over {hostname}: the tunnel already sent it to {app.Name}."));
            }

            // Gitberth's own service (where cloudflared reaches Gitberth), worked out once, and only when something needs it:
            // GitHub's webhook host, the status page's host, a guest pass, or a domain that may show the down page.
            var ownService = webhookHost is not null || statusHost is not null || guests.Count > 0 || edgePlan.Withheld.Count > 0 || apps.Any(a => a.DownPage && a.Domains.Count > 0
                    && (!services.ContainsKey(a.Id) || down?.For(a.Id) is not null || a.Domains.Any(d => d.Protected)))
                ? await OwnServiceAsync(tunnel, ct)
                : null;
            if (ownService is not null) await RememberOwnServiceAsync(ownService, ct);

            var routes = new List<DomainRoute>();
            var drops = removals.Where(r => r.Service is not null).Select(r => new DomainDrop(r.Hostname, r.Service!)).ToList();
            foreach (var app in apps.Where(a => a.Domains.Count > 0))
            {
                if (PortRules.WebOf(app.Ports) is null)
                {
                    // Without a web port its routes go, so they can't follow a port to whichever app gets it next.
                    foreach (var d in app.Domains)
                    {
                        if (d.Service is not null) drops.Add(new DomainDrop(d.Hostname, d.Service));
                        notes.Add(new DomainNote(d.Hostname, $"{d.Hostname} isn't routed: {app.Name} has no web port.", Problem: true));
                    }
                    continue;
                }
                var running = services.TryGetValue(app.Id, out var service);
                // Its down page: while a deploy replaces its container, once it's stopped, or when its container hasn't run
                // for a while (DownWatcher). A domain that can't show it is routed as it would be without one: cloudflared
                // can't reach Gitberth, or the domain's rules to the app set a Host header of the owner's, which the down
                // page's marker would replace for good.
                var showing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var cantShow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (app.DownPage && down?.For(app.Id) is { } reason && (reason is DownReason.Updating or DownReason.Stopped || !running))
                {
                    foreach (var d in app.Domains)
                    {
                        if (ownService is null)
                        {
                            notes.Add(new DomainNote(d.Hostname, $"{d.Hostname} can't show Gitberth's down page: cloudflared ({tunnel.ContainerName}) can't reach Gitberth's own container. Visitors get Cloudflare's error page instead.", Problem: true));
                            cantShow.Add(d.Hostname);
                        }
                        else if (OwnersHostHeader(ingress, tunnel, app, d, service, ownService) is { } header)
                        {
                            notes.Add(new DomainNote(d.Hostname, HostHeaderNote(app, d.Hostname, header), Problem: true));
                            cantShow.Add(d.Hostname);
                        }
                        else
                        {
                            routes.Add(new DomainRoute(d.Hostname, app.Id, ownService, d.Service, d.KeepPaths, Public.MarkerHosts.Down(d.Id)));
                            showing.Add(d.Hostname);
                        }
                    }
                    if (showing.Count == app.Domains.Count) continue;
                }
                var rest = app.Domains.Where(d => !showing.Contains(d.Hostname)).ToList();
                // Not running: its routes stay as they are until it is, and move with it once it runs. One left on the down
                // page that shouldn't show it (its down page was turned off, or it can't show it now) goes back to where the
                // app will be. With its down page on, one whose app isn't known to be down yet (its container stopped less
                // than DownWatcher.Grace ago, or Gitberth has just started) stays where it is, rather than leaving the down
                // page only to come back to it moments later.
                if (!running || service is null)
                {
                    foreach (var d in rest.Where(d => (!app.DownPage || ownService is null || cantShow.Contains(d.Hostname)) && TunnelRoutes.ShowsDownPage(ingress, d.Hostname)))
                        if (TunnelRoutes.ExpectedService(app, tunnel) is { } expected)
                            routes.Add(new DomainRoute(d.Hostname, app.Id, expected, d.Service, d.KeepPaths));
                    continue;
                }
                // Through the edge when the app's rules apply there.
                var to = Effective(app.Id, service);
                foreach (var d in rest)
                {
                    if (!d.KeepPaths && !string.Equals(d.Hostname, widen, StringComparison.OrdinalIgnoreCase)
                        && TunnelRoutes.Narrowed(ingress, d.Hostname, app, to, d.Service))
                    {
                        d.KeepPaths = true;
                        notes.Add(new DomainNote(d.Hostname, $"{d.Hostname} sends only some addresses to {app.Name} now, as it was changed in Cloudflare. Gitberth keeps it that way until you choose to serve every path."));
                    }
                    routes.Add(new DomainRoute(d.Hostname, app.Id, to, d.Service, d.KeepPaths));
                }
            }

            // Protected domains get their Access application first (a domain on the down page has its Access too); one that
            // can't be protected is held back: only its down page is served, without Access (it reveals nothing of the app),
            // or, without one, nothing at all. The Access check goes wherever this sync sends each domain: the app, its down
            // page, or where the app will be once it runs (a domain taken off the down page while the app is stopped).
            var checks = await ChecksAsync(ct);
            var leftovers = await LeftoversAsync(db, ct);
            var routed = routes.ToDictionary(r => r.Hostname, r => r.Service, StringComparer.OrdinalIgnoreCase);
            bool HeldShowsDownPage(AppDefinition app) => app.DownPage && ownService is not null;
            var access = await PlanAccessAsync(token, tunnel, apps, removals, services, checks, leftovers, notes, ct, routed, HeldShowsDownPage);
            // A password-protected domain the edge can't guard now is held back the same way.
            access.Withheld.UnionWith(edgePlan.Withheld);
            var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var route in routes.Where(r => access.Withheld.Contains(r.Hostname)).ToList())
            {
                routes.Remove(route);
                var app = apps.First(a => a.Id == route.AppId);
                if (HeldShowsDownPage(app))
                {
                    var d = app.Domains.First(x => x.Hostname == route.Hostname);
                    routes.Add(new DomainRoute(d.Hostname, app.Id, ownService!, d.Service, d.KeepPaths, Public.MarkerHosts.Down(d.Id), Bare: true));
                    held.Add(d.Hostname);
                    continue;
                }
                drops.Add(new DomainDrop(route.Hostname, route.Service));
                if (route.Previous is { } previous) drops.Add(new DomainDrop(route.Hostname, previous));
            }
            foreach (var app in apps.Where(a => !services.ContainsKey(a.Id)))
            {
                foreach (var d in app.Domains.Where(d => access.Withheld.Contains(d.Hostname) && !held.Contains(d.Hostname)))
                {
                    if (HeldShowsDownPage(app) && PortRules.WebOf(app.Ports) is not null)
                    {
                        routes.Add(new DomainRoute(d.Hostname, app.Id, ownService!, d.Service, d.KeepPaths, Public.MarkerHosts.Down(d.Id), Bare: true));
                        held.Add(d.Hostname);
                    }
                    else if (d.Service is not null)
                    {
                        drops.Add(new DomainDrop(d.Hostname, d.Service));
                    }
                }
            }
            _held = held;

            // Each www redirect's other name goes to the edge, which answers it with a redirect to the domain. A name that's
            // somehow a domain too (a restore, say) stays the domain's.
            var domainNames = apps.SelectMany(a => a.Domains).Select(d => d.Hostname).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var twinRoutes = edgePlan.Service is { } edgeService
                ? edgePlan.Twins.Where(d => !domainNames.Contains(TwinOf(d.Hostname)))
                    .Select(d => new DomainRoute(TwinOf(d.Hostname), d.AppId, edgeService, d.TwinService)).ToList()
                : [];
            var plan = TunnelRoutes.Plan(ingress, apps, [.. routes, .. twinRoutes], drops);
            var twinTargets = twinRoutes.ToDictionary(r => r.Hostname, r => TwinOf(r.Hostname), StringComparer.OrdinalIgnoreCase);
            plan = plan with
            {
                Notes = plan.Notes.Select(n => n.Hostname is { } h && twinTargets.TryGetValue(h, out var target)
                    ? n with { Text = $"{h} redirects to {target} now (308, through Gitberth's edge)" } : n).ToList(),
            };
            var guarded = TunnelRoutes.ApplyAccess(plan.Ingress, access.Protect, access.StripAuds, apps);
            if (webhookHost is not null && ownService is null)
                notes.Add(new DomainNote(webhookHost, $"GitHub's webhooks can't reach Gitberth through {webhookHost}: cloudflared ({tunnel.ContainerName}) can't reach Gitberth's own container.", Problem: true));
            if (statusHost is not null && ownService is null)
                notes.Add(new DomainNote(statusHost, $"The status page can't be reached through {statusHost}: cloudflared ({tunnel.ContainerName}) can't reach Gitberth's own container.", Problem: true));
            // An app's domain (one taken over just now too) is never an earlier webhook host any more.
            var earlierHooks = await ForgetEarlierHostsAsync(db, apps.SelectMany(a => a.Domains).Select(d => d.Hostname), ct);
            var hooked = TunnelRoutes.PlanWebhook(guarded.Ingress, webhookHost, ownService, removals.Select(r => r.Hostname).ToList(), earlierHooks);
            var statused = TunnelRoutes.PlanStatus(hooked.Ingress, statusHost, ownService, removals.Select(r => r.Hostname).ToList());
            if (guests.Count > 0 && ownService is null)
                notes.Add(new DomainNote(guests[0].Item1, $"The guest passes' addresses can't be reached: cloudflared ({tunnel.ContainerName}) can't reach Gitberth's own container.", Problem: true));
            var guested = TunnelRoutes.PlanGuests(statused.Ingress, guests, ownService);
            // The sites' catch-all goes last, so every name with a rule of its own still goes there; an earlier sites domain's
            // catch-all goes (its removal takes its DNS record too, below).
            var edgeServices = await EdgeServicesAsync(edgePlan.Service, ct);
            var oldWildcards = removals.Select(r => r.Hostname).Where(h => h.StartsWith("*.", StringComparison.Ordinal) && !wildcards.Contains(h)).ToList();
            var unsited = TunnelRoutes.DropSites(guested.Ingress, oldWildcards, edgeServices);
            var sited = TunnelRoutes.PlanSites(unsited.Ingress, wildcards, edgePlan.Service, edgeServices);
            notes.AddRange(unsited.Notes);
            notes.AddRange(sited.Notes);
            var final = sited.Ingress;
            var planned = WithPlanned(checks, access);
            if (!JsonNode.DeepEquals(ingress, final))
            {
                // Remembered before the tunnel has them, so it never carries a check of Gitberth's that Gitberth doesn't know of.
                await SaveChecksAsync(checks, planned, ct);
                checks = planned;
                config["ingress"] = final;
                version = await cloudflare.PutTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, config, ct);
                if (version is long written) LastTunnelChange = new TunnelChange(written, DateTime.UtcNow);
                notes.AddRange(plan.Notes);
                notes.AddRange(guarded.Notes);
                notes.AddRange(hooked.Notes);
                notes.AddRange(statused.Notes);
                notes.AddRange(guested.Notes);
                AuditTunnel(tunnel, version, plan.Notes.Concat(guarded.Notes).Concat(hooked.Notes).Concat(statused.Notes).Concat(guested.Notes));
            }
            // Every protected domain is behind Access now, or out of the tunnel, or held back on its down page. One still
            // served without it has rules Gitberth didn't make: a sync can't change those, so it's said rather than tried again.
            exposed = apps.SelectMany(a => a.Domains)
                .Where(d => d.Protected && TunnelRoutes.ServesWithoutAccess(final, d.Hostname))
                .Select(d => d.Hostname)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The tunnel has what this sync was to change.
            _tunnelBehind = false;
            foreach (var hostname in exposed.Order(StringComparer.Ordinal))
                notes.Add(new DomainNote(hostname, $"{hostname} is protected, but the tunnel also has rules for it that Gitberth didn't make, and they skip Cloudflare Access. Remove them in Cloudflare.", Problem: true));
            // Only the checks still in the tunnel need remembering.
            await SaveChecksAsync(checks, StillThere(planned, final), ct);
            // Its rules now go there, so that's where Gitberth sent it: remembered as the tunnel writes it, so a later removal finds it.
            foreach (var route in routes)
            {
                var app = apps.First(a => a.Id == route.AppId);
                app.Domains.First(d => d.Hostname == route.Hostname).Service = TunnelRoutes.ServiceOf(final, route.Hostname, route.Service, app) ?? route.Service;
            }
            foreach (var route in twinRoutes)
            {
                var app = apps.First(a => a.Id == route.AppId);
                app.Domains.First(d => TwinOf(d.Hostname) == route.Hostname).TwinService = TunnelRoutes.ServiceOf(final, route.Hostname, route.Service, app) ?? route.Service;
            }
            // The tunnel doesn't send anyone through them any more: the Access applications that aren't wanted go. The ones
            // of domains that are gone are remembered until they do, with what this sync changed on the domains.
            var zones = new List<CloudflareZone>();
            await RemoveAccessAppsAsync(token, tunnel, access, leftovers, services, zones, notes, ct);
            await SetLeftoversAsync(db, leftovers, ct);
            await db.SaveChangesAsync(ct);
            // Settled, unless Cloudflare Access failed only for a moment: then the retry tries again.
            _accessSettled = !access.Retry;

            // Each domain's DNS on its own: one Cloudflare refuses doesn't stop the rest.
            var served = apps.Where(a => PortRules.WebOf(a.Ports) is not null).SelectMany(a => a.Domains).Select(d => d.Hostname).ToHashSet();
            served.UnionWith(twinRoutes.Select(r => r.Hostname));
            // Each sites' domain's catch-all record (*.example.net, proxied, to the tunnel), once its route is there.
            if (edgePlan.Service is not null) served.UnionWith(wildcards);
            if (webhookHost is not null && ownService is not null) served.Add(webhookHost);
            if (statusHost is not null && ownService is not null) served.Add(statusHost);
            foreach (var hostname in served.Order(StringComparer.Ordinal))
            {
                try
                {
                    var dns = await CheckDnsAsync(token, tunnel, hostname, zones, notes, ct);
                    if (!dns.Ok) notes.Add(new DomainNote(hostname, $"{hostname}: {dns.Summary}", Problem: true));
                    // GitHub checks the webhook host's certificate (Gitberth's webhooks never skip that): a name Cloudflare's
                    // free certificate doesn't cover gets none of their deliveries.
                    // Unless a signed delivery came in there already: then the zone has a certificate for it (Total TLS, say).
                    if (hostname == webhookHost && dns.Zone is { } zone && DomainNames.CertificateWarning(hostname, zone.Name) is { } warning
                        && await settings.GetAsync(SettingKeys.GitHubWebhookDelivered, ct) != hostname)
                        notes.Add(new DomainNote(hostname, $"GitHub's webhooks can't reach Gitberth at {hostname} yet: {warning} Once a delivery from GitHub gets through, this goes.", Problem: true));
                }
                catch (CloudflareApiException ex)
                {
                    notes.Add(new DomainNote(hostname, $"{hostname}: {ex.Message}", Problem: true));
                }
            }

            // A removal is done once Gitberth's route is gone (the PUT above) and, when nothing in the tunnel uses the
            // name any more, the DNS record Gitberth added for it.
            foreach (var removal in removals)
            {
                if (served.Contains(removal.Hostname))
                {
                    db.DomainRemovals.Remove(removal);
                    continue;
                }
                try
                {
                    if (!TunnelRoutes.HasRules(final, removal.Hostname) && await ZoneAsync(token, tunnel, removal.Hostname, zones, ct) is { } zone)
                    {
                        var ours = (await cloudflare.GetDnsRecordsAsync(token, zone.Id, removal.Hostname, ct))
                            .Where(r => PointsAtTunnel(r, tunnel) && CloudflareApi.AddedByUs(r.Comment));
                        foreach (var record in ours)
                        {
                            await cloudflare.DeleteDnsRecordAsync(token, zone.Id, record.Id, removal.Hostname, ct);
                            notes.Add(new DomainNote(removal.Hostname, $"Removed the DNS record Gitberth added for {removal.Hostname}"));
                        }
                    }
                    db.DomainRemovals.Remove(removal);
                }
                catch (CloudflareApiException ex)
                {
                    notes.Add(new DomainNote(removal.Hostname, $"{removal.Hostname}: {ex.Message} Gitberth tries again every {RemovalRetry.Every.TotalMinutes:0} minutes until it's done.", Problem: true));
                }
            }
            await db.SaveChangesAsync(ct);
            // Apps' firewalls at Cloudflare: when their rules or names changed since the last time (a domain added or
            // removed, an app deleted), after Gitberth starts, or when Cloudflare failed for a moment the last time.
            notes.AddRange(await SyncFirewallCoreAsync(token, tunnel, zones, force: false, ct));
            // The apps this sync moved onto the edge: their public addresses are checked once cloudflared runs it.
            if (edgePlan.Service is not null && moves is not null)
            {
                var since = LastTunnelChange?.At ?? DateTime.UtcNow;
                foreach (var app in apps.Where(a => edgePlan.Apps.Contains(a.Id) && services.ContainsKey(a.Id) && moves.IsReady(a.Id)))
                    moves.AfterMove(app.Id, app.Name, version is long v ? () => WaitForTunnelAsync(v, since, TimeSpan.FromSeconds(60)) : () => Task.FromResult(true),
                        why => HoldEdgeAsync(app.Id, why));
            }
            // Nothing needs the edge any more: it goes once the tunnel sends nobody there.
            await TidyEdgeAsync(edgePlan, final, version, ct);
            return new SyncReport(notes) { TunnelVersion = version, Targets = targets, Containers = containers, Exposed = exposed };
        }
        catch (CloudflareApiException ex)
        {
            // What was done before the failure still happened, so it's reported along with it.
            notes.Add(new DomainNote(null, ex.Message, Problem: true));
            return new SyncReport(notes) { TunnelVersion = version, Targets = targets, Containers = containers, Exposed = exposed };
        }
        catch (DbUpdateException)
        {
            notes.Add(new DomainNote(null, "Another change to the domains was saved at the same moment. Check again in a few seconds.", Problem: true));
            return new SyncReport(notes) { TunnelVersion = version, Targets = targets, Containers = containers, Exposed = exposed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A bug here must not stop routing and removals for every app; it's reported and logged instead.
            logger.LogError(ex, "Routing domains failed");
            notes.Add(new DomainNote(null, $"Gitberth couldn't work out the tunnel's routes ({ex.Message}). Nothing was changed.", Problem: true));
            return new SyncReport(notes) { TunnelVersion = version, Targets = targets, Containers = containers, Exposed = exposed };
        }
    }

    // The staged apps that run: each checked on the edge in the background (EdgeMoves), then moved by the sync that follows.
    private void CheckStaged(List<AppDefinition> apps, IReadOnlyDictionary<int, (string Service, string Container)> picked, IReadOnlySet<int> staged)
    {
        if (moves is null) return;
        foreach (var app in apps.Where(a => staged.Contains(a.Id)))
        {
            if (!picked.TryGetValue(app.Id, out var there) || PortRules.WebOf(app.Ports) is not { } web) continue;
            var upstream = app.OnServer ? there.Service : $"http://{there.Container}:{web.ContainerPort}";
            moves.Check(app.Id, app.Name, app.Domains.Select(d => d.Hostname).ToList(), upstream,
                ready: async () =>
                {
                    logger.LogInformation("Gitberth's edge answers for {App} as the app does: its domains move there", app.Name);
                    await SyncAsync();
                },
                hold: why => HoldEdgeAsync(app.Id, why));
        }
    }

    /// <summary>
    /// Holds an app's domains straight to it after a check found them answering differently through the edge: saved with
    /// why (its Domains card says it), and a sync sends them straight again. Its next deploy, or the switch turned off and on,
    /// tries the edge again.
    /// </summary>
    internal async Task HoldEdgeAsync(int appId, string why)
    {
        string? name;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId);
            if (app is null || !app.ThroughEdge) return;
            app.EdgeHeld = why;
            name = app.Name;
            await db.SaveChangesAsync();
        }
        moves?.Forget(appId);
        logger.LogWarning("{App}'s domains go straight to it, not through Gitberth's edge: {Why}", name, why);
        await AuditAppAsync(appId, "app.edge.held", "", n => $"{n}'s domains go straight to it, not through Gitberth's edge: {why}");
        await SyncAsync();
    }

    /// <summary>
    /// Sends the app's domains to another of its containers (a deploy's new version, running next to the old one on a spare
    /// port) and keeps them there through every other sync, until <see cref="RouteHomeAsync"/>.
    /// </summary>
    public Task<RouteSwitch> RouteToAsync(int appId, string container, CancellationToken ct = default) => SwitchAsync(appId, container, ct);

    /// <summary>Sends the app's domains back to its own container.</summary>
    public Task<RouteSwitch> RouteHomeAsync(int appId, CancellationToken ct = default) => SwitchAsync(appId, null, ct);

    private async Task<RouteSwitch> SwitchAsync(int appId, string? container, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (container is null) _routeTo.TryRemove(appId, out _);
            else _routeTo[appId] = container;
            var report = await SyncCoreAsync(widen: null, ct);
            // Only what the tunnel was changed to counts: each domain remembers where Gitberth sent it once Cloudflare took
            // it. And only to the container asked for: when it isn't running, the domains stay on the app's own.
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var app = await db.Apps.AsNoTracking().Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
            var moved = report.Targets?.GetValueOrDefault(appId) is { } target && app is { Domains.Count: > 0 }
                && report.Containers?.GetValueOrDefault(appId) == (container ?? app.ContainerName)
                && app.Domains.All(d => TunnelRoutes.SameService(d.Service, target, app));
            return new RouteSwitch(moved, report.TunnelVersion, report);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Waits until cloudflared runs the tunnel configuration with this version or a later one: it logs "Updated to new
    /// configuration … version=N" when it takes one. A deploy waits for that before it stops the container visitors were
    /// sent away from. False when cloudflared didn't say so in time, or its log can't be read.
    /// </summary>
    public async Task<bool> WaitForTunnelAsync(long version, DateTime since, TimeSpan timeout, CancellationToken ct = default)
    {
        var (tunnel, _) = await ResolveTunnelAsync(connect: false, ct);
        if (tunnel is null) return false;
        var until = DateTime.UtcNow + timeout;
        // A little early, in case the two clocks differ; an older version in the log never counts.
        var from = new DateTimeOffset(since.AddSeconds(-10), TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        while (true)
        {
            var r = await _docker.LogsAsync(tunnel.ContainerName, new LogsQuery(Since: from), new ProcessOptions { MaxCapture = 512 * 1024 }, ct);
            if (r.Ok && RunsVersion(r.StdOut + "\n" + r.StdErr, version)) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TunnelPoll, ct);
        }
    }

    /// <summary>
    /// Whether cloudflared's log says it took the tunnel configuration with this version, or a later one. Its console
    /// log may be coloured (when it runs with a terminal) or JSON (--output json).
    /// </summary>
    internal static bool RunsVersion(string log, long version) =>
        AnsiEscape().Replace(log, "").Split('\n').Any(line =>
            line.Contains("Updated to new configuration", StringComparison.Ordinal)
            && LoggedVersion().Match(line) is { Success: true } m
            && long.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            && v >= version);

    // The console form ends with version=N (the config before it is quoted); the JSON form has "version":N anywhere.
    [GeneratedRegex(@"\bversion=(\d+)\s*$|""version"":\s*(\d+)")]
    private static partial Regex LoggedVersion();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiEscape();

    /// <summary>
    /// The host ports that any of the tunnel's rules goes to now, Gitberth's or not: a deploy's temporary container must
    /// not take one, or it would get those visitors. Empty when the tunnel can't be read.
    /// </summary>
    public async Task<HashSet<int>> TunnelHostPortsAsync(CancellationToken ct = default)
    {
        try
        {
            if (!await EnabledAsync(ct) || await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token) return [];
            var (tunnel, _) = await ResolveTunnelAsync(connect: false, ct);
            if (tunnel is null) return [];
            var config = await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct);
            return TunnelRoutes.HostPorts(config["ingress"] as JsonArray ?? []);
        }
        catch (CloudflareApiException)
        {
            return [];
        }
    }

    /// <summary>
    /// Whether any app has a domain, or a removed one is still on its way out (its route, DNS record or Access application):
    /// then deploys sync the domains.
    /// </summary>
    public async Task<bool> AnyAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Domains.AnyAsync(ct) || await db.DomainRemovals.AnyAsync(ct) || (await LeftoversAsync(db, ct)).Count > 0;
    }

    /// <summary>
    /// Host ports that Gitberth's tunnel routes go to, with the domain each serves: they stay taken while a route might
    /// still point at them, so a new app is never given a port that sends someone else's domain to it. That holds while
    /// domains are turned off too, since the routes stay in the tunnel. It only reads Gitberth's own records.
    /// </summary>
    public async Task<List<(int Port, int? AppId, string Hostname)>> RoutedHostPortsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var domains = await db.Domains.AsNoTracking().Select(d => new { d.AppId, d.Hostname, d.Service }).ToListAsync(ct);
        var removals = await db.DomainRemovals.AsNoTracking().Select(r => new { r.Hostname, r.Service }).ToListAsync(ct);
        // A domain on the down page goes to Gitberth itself: that port isn't the app's.
        var own = (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == SettingKeys.OwnService, ct))?.Value;
        bool Routed(string? service) => TunnelRoutes.HostPortOf(service) is not null && (own is null || !TunnelRoutes.SameService(service, own));
        return
        [
            .. domains.Where(d => Routed(d.Service)).Select(d => (TunnelRoutes.HostPortOf(d.Service)!.Value, (int?)d.AppId, d.Hostname)),
            .. removals.Where(r => Routed(r.Service)).Select(r => (TunnelRoutes.HostPortOf(r.Service)!.Value, (int?)null, r.Hostname)),
        ];
    }

    /// <summary>
    /// The container names that routes of removed domains still go to (web in http://web:3000). A new app mustn't take
    /// one: it would get that domain's visitors. Routes to a port are covered by <see cref="RoutedHostPortsAsync"/>. That
    /// holds while domains are turned off too, and it only reads Gitberth's own records.
    /// </summary>
    public async Task<HashSet<string>> RoutedNamesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var services = await db.DomainRemovals.AsNoTracking().Select(r => r.Service).ToListAsync(ct);
        return services
            .Select(s => TunnelRoutes.HostPortOf(s) is null && Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns ? uri.Host : null)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replaces a domain's DNS records (say, ones still pointing at Vercel) with one that sends it to the tunnel. When the
    /// new record can't be added, the old ones are put back rather than leaving the name with no record at all.
    /// </summary>
    public async Task<SyncReport> PointDnsHereAsync(int appId, string hostname, CancellationToken ct = default)
    {
        var report = await PointDnsHereCoreAsync(appId, hostname, ct);
        var problem = report.Notes.FirstOrDefault(n => n.Problem)?.Text;
        await AuditAppAsync(appId, "app.domain.dns", hostname, name => $"Pointed {hostname}'s DNS at this tunnel, for {name}.",
            name => $"Couldn't point {hostname}'s DNS at this tunnel, for {name}", problem);
        return report;
    }

    private async Task<SyncReport> PointDnsHereCoreAsync(int appId, string hostname, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        var notes = new List<DomainNote>();
        try
        {
            if (!await EnabledAsync(ct)) return SyncReport.Failed(TurnedOff);
            if (!(await HostnamesAsync(appId, ct)).Contains(hostname)) return SyncReport.Nothing;
            if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token) return SyncReport.Failed("Gitberth has no Cloudflare token. Add one in Settings.");
            var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
            if (tunnel is null) return SyncReport.Failed(problem!);
            if (await ZoneAsync(token, tunnel, hostname, [], ct) is not { } zone)
                return SyncReport.Failed($"Gitberth's token can't see a Cloudflare zone for {hostname} in the tunnel's account.");
            var removed = new List<DnsRecord>();
            try
            {
                foreach (var record in (await cloudflare.GetDnsRecordsAsync(token, zone.Id, hostname, ct)).Where(r => !PointsAtTunnel(r, tunnel)))
                {
                    await cloudflare.DeleteDnsRecordAsync(token, zone.Id, record.Id, hostname, ct);
                    removed.Add(record);
                    notes.Add(new DomainNote(hostname, $"Removed {hostname}'s {record.Type} record to {record.Content}"));
                }
                await CheckDnsAsync(token, tunnel, hostname, [zone], notes, ct);
            }
            catch (CloudflareApiException ex)
            {
                foreach (var record in removed)
                {
                    try
                    {
                        await cloudflare.CreateRecordAsync(token, zone.Id, record, ct);
                        notes.Add(new DomainNote(hostname, $"Put back {hostname}'s {record.Type} record to {record.Content}"));
                    }
                    catch (CloudflareApiException)
                    {
                        notes.Add(new DomainNote(hostname, $"Couldn't put back {hostname}'s {record.Type} record to {record.Content} (TTL {record.Ttl}). Add it again in Cloudflare.", Problem: true));
                    }
                }
                notes.Add(new DomainNote(hostname, ex.Message, Problem: true));
            }
            return new SyncReport(notes);
        }
        catch (CloudflareApiException ex)
        {
            notes.Add(new DomainNote(hostname, ex.Message, Problem: true));
            return new SyncReport(notes);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether each of the app's domains reaches it, and what to do when one doesn't. Read-only.</summary>
    public async Task<DomainsOverview> GetOverviewAsync(int appId, CancellationToken ct = default)
    {
        // Taken before the setting is read: see SetEnabledAsync.
        using var whileOn = CancellationTokenSource.CreateLinkedTokenSource(ct, _whileOn.Token);
        try
        {
            return await OverviewAsync(appId, whileOn.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DomainsOverview(false, null, null, [], Enabled: false);
        }
    }

    private async Task<DomainsOverview> OverviewAsync(int appId, CancellationToken ct)
    {
        AppDefinition? app;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            app = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Domains).AsSplitQuery().FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return new DomainsOverview(false, null, "This app doesn't exist any more.", []);
        var domains = app.Domains.OrderBy(d => d.Id).ToList();
        var main = MainOf(domains);
        List<DomainState> Unchecked(string why, DomainFix fix = DomainFix.None) => domains.Select(d => new DomainState(d.Hostname, false, why, fix, Main: d.Hostname == main, Protected: d.Protected,
            Twin: d.RedirectTwin ? TwinOf(d.Hostname) : null, TwinOn: d.RedirectTwin)).ToList();

        if (!await EnabledAsync(ct)) return new DomainsOverview(false, null, null, Unchecked("Not managed: domains are turned off."), Enabled: false);
        if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token)
            return new DomainsOverview(false, null, null, Unchecked("Not routed yet: Gitberth has no Cloudflare token."));
        var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
        if (tunnel is null) return new DomainsOverview(true, null, problem, Unchecked("Not routed: there's no tunnel Gitberth can use."));
        if (domains.Count == 0) return new DomainsOverview(true, tunnel, null, []);
        if (!tunnel.HostNetwork && !tunnel.OnAppNetwork)
            return new DomainsOverview(true, tunnel, $"cloudflared ({tunnel.ContainerName}) is on neither the host's network nor the shared network {_docker.Network}, so it can't reach the app. Fix joins it to {_docker.Network}.", Unchecked("Not routed.", DomainFix.Sync));
        if (PortRules.WebOf(app.Ports) is not { } web)
            return await UnservedAsync(token, tunnel, app, domains, Unchecked($"Not routed: {app.Name} has no web port."), ct);
        if (!(await ServicesAsync([app], tunnel, ct)).TryGetValue(app.Id, out var picked) || picked.Service is not { } service)
        {
            // cloudflared on the host's network reaches an app only through a host port, which an Internal web port hasn't.
            if (web.Access == PortAccess.Internal && tunnel.HostNetwork && !app.OnServer)
                return await UnservedAsync(token, tunnel, app, domains,
                    domains.Select(d => new DomainState(d.Hostname, false, PortRules.NeedsHostPort(d.Hostname), DomainFix.None, Main: d.Hostname == main, Protected: d.Protected)).ToList(), ct);
            return await UnservedAsync(token, tunnel, app, domains, Unchecked($"Not serving: {app.Name} isn't running, or its saved ports aren't live yet."), ct, downPage: app.DownPage);
        }
        try
        {
            var ingress = (await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct))["ingress"] as JsonArray ?? [];
            var zones = new List<CloudflareZone>();
            var states = new List<DomainState>();
            // Only asked when it matters: a protected domain, or the switch to protect one. When Cloudflare only failed for
            // a moment, Fix tries again.
            var (protection, transient) = await ProtectionProblemAsync(token, tunnel, ct);
            // The Access checks Gitberth put in the tunnel that are still there, by host.
            var checks = StillThere(await ChecksAsync(ct), ingress);
            // An app whose image carries vercel.json's routing has its domains go through Gitberth's edge, unless nginx
            // refused its rules at the last sync: then they go straight to the app, without them.
            var (edgeRules, edgeService) = await EdgeOfAsync(picked.Container, tunnel, ct, redirects: true);
            var refused = edgeRules ? EdgeRefused(app.Id) : null;
            // Through the edge as the last sync sent it (or, before any since Gitberth started, as its routes say), unless
            // it's turned off, held back by a check, or a tunnel setting keeps it straight.
            var edgeAddresses = await EdgeServicesAsync(edgeService, ct);
            var straight = app.EdgeHeld ?? EdgeBlocked(app.Id);
            var viaEdge = edge is not null && app.ThroughEdge && straight is null && refused is null
                && (ThroughEdgeNow(app.Id) || edgeRules || domains.Any(d => edgeAddresses.Any(s => s is not null && TunnelRoutes.SameService(d.Service, s))));
            var newVersion = picked.Container != app.ContainerName;
            foreach (var domain in domains)
            {
                var route = TunnelRoutes.RouteState(ingress, domain.Hostname, app, viaEdge && edgeService is { } through ? through : service, domain.Service,
                    domain.KeepPaths, newVersion);
                if (viaEdge && edgeService is null)
                    route = (false, edgeRules ? "vercel.json's rules don't apply yet: Gitberth's edge doesn't run. Fix starts it." : "Gitberth's edge doesn't run yet. Fix starts it.", DomainFix.Sync);
                else if (viaEdge && route.Ok)
                    route = (true, $"Port {web.ContainerPort}{(newVersion ? " on the new version" : "")}, through Gitberth's edge{(edgeRules ? " with vercel.json's rules" : "")}", DomainFix.None);
                else if (refused is not null && route.Ok)
                    route = (true, $"Port {web.ContainerPort}{(newVersion ? " on the new version" : "")}, straight to the app: nginx refused its vercel.json rules", DomainFix.None);
                var dns = await CheckDnsAsync(token, tunnel, domain.Hostname, zones, notes: null, ct);
                var warning = dns.Zone is { } zone ? DomainNames.CertificateWarning(domain.Hostname, zone.Name) : null;
                var isMain = domain.Hostname == main;
                // The www redirect: offered on the zone's apex and its www name, and how it's doing when it's on.
                var twin = domain.RedirectTwin || OffersTwin(domain.Hostname, dns.Zone?.Name) ? TwinOf(domain.Hostname) : null;
                (bool Ok, string Summary)? twinState = null;
                if (domain.RedirectTwin && twin is not null)
                {
                    var twinDns = await CheckDnsAsync(token, tunnel, twin, zones, notes: null, ct);
                    twinState = TwinState(ingress, twin, domain.Hostname, edgeService, (twinDns.Ok, twinDns.Summary));
                }
                DomainState WithTwin(DomainState s) => s with { Twin = twin, TwinOn = domain.RedirectTwin, TwinWorking = twinState?.Ok == true, TwinSummary = twinState?.Summary };
                // On the down page while the app runs: a deploy replacing its container, or held back on its protection.
                if (TunnelRoutes.ShowsDownPage(ingress, domain.Hostname))
                {
                    var held = _held.Contains(domain.Hostname) || (domain.Protected && down?.For(app.Id) is null);
                    var (why, fix) = DownSummary(app, domain, down?.For(app.Id), held, running: true, protection);
                    // Held back, Fix tries again whenever nothing is wrong with how protection is set up (as when it's out of the tunnel).
                    if (held) fix = protection is null || transient ? DomainFix.Sync : DomainFix.None;
                    states.Add(WithTwin(new DomainState(domain.Hostname, false, dns.Ok ? why : dns.Summary, dns.Ok ? fix : dns.Fix, warning, isMain, domain.Protected, DownPage: dns.Ok)));
                    continue;
                }
                // A protected domain is only served behind Access: until then the tunnel has no route for it, on purpose. One
                // it still serves without is open to anyone: through Gitberth's rules (a sync that couldn't finish), which
                // Fix protects or takes out, or through rules someone else made, which no sync changes.
                if (domain.Protected && !TunnelRoutes.BehindAccess(ingress, domain.Hostname))
                    route = Unguarded(ingress, domain, app, service)
                        ?? (false, protection is null ? "Protected: Gitberth puts it behind Cloudflare Access before it's served." : $"Not served until it's behind Cloudflare Access. {protection}",
                            protection is null || transient ? DomainFix.Sync : DomainFix.None);
                // One no longer protected keeps the check Gitberth put on its rules until a sync takes it off, and visitors
                // sign in there until the Access application Gitberth made for it is gone.
                else if (!domain.Protected && route.Ok && (checks.ContainsKey(domain.Hostname) || domain.AccessAppId is not null))
                    route = (false, "Still behind Cloudflare Access, though it isn't protected any more. Fix takes it out.", DomainFix.Sync);
                states.Add(WithTwin(route.Ok && dns.Ok ? new DomainState(domain.Hostname, true, route.Summary + (domain.Protected ? " · behind Cloudflare Access" : ""), DomainFix.None, warning, isMain, domain.Protected)
                    : !route.Ok ? new DomainState(domain.Hostname, false, route.Summary, route.Fix, warning, isMain, domain.Protected)
                    : new DomainState(domain.Hostname, false, dns.Summary, dns.Fix, warning, isMain, domain.Protected)));
            }
            return new DomainsOverview(true, tunnel, null, states, ProtectionProblem: protection, EdgeRules: edgeRules && viaEdge, EdgeRefused: refused, ViaEdge: viaEdge,
                Straight: app.ThroughEdge ? straight : null);
        }
        catch (CloudflareApiException ex)
        {
            return new DomainsOverview(true, tunnel, ex.Message, Unchecked("Couldn't be checked."));
        }
    }

    /// <summary>
    /// The overview of an app whose domains Gitberth can't route right now (no web port, or nothing live on it), with what
    /// that says. A protected domain the tunnel still serves without Cloudflare Access says that instead: it's the one
    /// thing that can't wait. The tunnel is only read for that, and when it can't be, a protected domain says it couldn't
    /// be checked, as when the app is live.
    /// </summary>
    /// <param name="downPage">
    /// The app may be showing its down page: the tunnel is read for that too, and a domain on it says so and why; one kept off
    /// it while the app is down (its route sets a Host header of the owner's) says that.
    /// </param>
    private async Task<DomainsOverview> UnservedAsync(string token, TunnelInfo tunnel, AppDefinition app, List<CustomDomain> domains, List<DomainState> states, CancellationToken ct,
        bool downPage = false)
    {
        if (!domains.Any(d => d.Protected) && !downPage) return new DomainsOverview(true, tunnel, null, states);
        try
        {
            var ingress = (await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct))["ingress"] as JsonArray ?? [];
            var reason = down?.For(app.Id);
            states = [.. states.Select(s => domains.FirstOrDefault(d => d.Hostname == s.Hostname) is not { } d ? s
                : d.Protected && Unguarded(ingress, d, app, null) is { } open ? s with { Summary = open.Summary, Fix = open.Fix }
                : TunnelRoutes.ShowsDownPage(ingress, d.Hostname) && DownSummary(app, d, reason, _held.Contains(d.Hostname), running: false, null) is var (why, fix)
                    ? s with { Summary = why, Fix = fix, DownPage = true }
                // Down, but kept off its down page: its route sets a Host header of the owner's, which the down page would replace.
                : downPage && reason is not null && OwnersHostHeader(ingress, tunnel, app, d, null, null) is { } header
                    ? s with { Summary = $"{s.Summary} It doesn't show the down page: its route in the tunnel sets the Host header \"{header}\", which the down page would replace." }
                : s)];
        }
        catch (CloudflareApiException ex)
        {
            // Unread, a protected domain may still be served open: that's said, as when the app is live.
            return new DomainsOverview(true, tunnel, ex.Message, [.. states.Select(s => domains.FirstOrDefault(d => d.Hostname == s.Hostname) is { Protected: true }
                ? s with { Summary = "Couldn't be checked.", Fix = DomainFix.None }
                : s)]);
        }
        return new DomainsOverview(true, tunnel, null, states);
    }

    /// <summary>
    /// A protected domain the tunnel serves without Cloudflare Access: through Gitberth's own rules (they go to the app's
    /// service, now or before), which Fix puts behind Access or takes out; or only through rules someone else made, which
    /// no sync changes. Null when the tunnel has no rules for it, or each one checks the sign-in (Gitberth's down page,
    /// which reveals nothing of the app, never counts).
    /// </summary>
    /// <param name="service">Where Gitberth sends the app's domains now; null when nothing of the app is live.</param>
    private static (bool Ok, string Summary, DomainFix Fix)? Unguarded(JsonArray ingress, CustomDomain domain, AppDefinition app, string? service) =>
        !TunnelRoutes.ServesWithoutAccess(ingress, domain.Hostname) ? null
        : TunnelRoutes.OpenTo(ingress, domain.Hostname, app, service, domain.Service)
            ? (false, "Served without Cloudflare Access, so anyone can open it. Fix puts it behind Access, or stops serving it until it can be.", DomainFix.Sync)
            : (false, "Some of its rules in the tunnel aren't Gitberth's and skip Cloudflare Access: remove them in Cloudflare.", DomainFix.None);

    /// <summary>
    /// Where each running app's domains go now, by app: its web port on its container, from one `docker ps`. During a
    /// deploy that runs the new version next to the old one, that's the new version's container, as long as it runs.
    /// </summary>
    private async Task<Dictionary<int, (string Service, string Container)>> ServicesAsync(IEnumerable<AppDefinition> apps, TunnelInfo tunnel, CancellationToken ct)
    {
        var (containers, _) = await _docker.ListContainersAsync(managedOnly: true, ct);
        var running = containers.Where(c => c.State == "running").ToDictionary(c => c.Name, c => c.Ports);
        var services = new Dictionary<int, (string, string)>();
        foreach (var app in apps)
        {
            if (app.OnServer)
            {
                // On a server: its own address there, while its container runs.
                if (await ServerPortsAsync(app, ct) is { } own && TunnelRoutes.ServiceFor(app, own, tunnel) is { } there) services[app.Id] = (there, app.ContainerName);
                continue;
            }
            var name = _routeTo.TryGetValue(app.Id, out var other) && running.ContainsKey(other) ? other : app.ContainerName;
            if (running.TryGetValue(name, out var ports) && TunnelRoutes.ServiceFor(app, ports, tunnel) is { } service)
                services[app.Id] = (service, name);
        }
        return services;
    }

    /// <summary>
    /// An app on a server's ports as docker ps would show them while its container runs there (10.1.1.50:3000->3000/tcp,
    /// each on its own address); null while it doesn't run, or its server can't be read.
    /// </summary>
    internal async Task<string?> ServerPortsAsync(AppDefinition app, CancellationToken ct)
    {
        if (servers is null) return null;
        try
        {
            return await servers.ContainerAsync(app, ct) is { Running: true } c
                ? string.Join(", ", c.Ports.Where(p => p.PublicPort is not null)
                    .Select(p => $"{(p.Ip is { } ip && ip.Contains(':') ? $"[{ip}]" : p.Ip)}:{p.PublicPort}->{p.PrivatePort}/{p.Type}"))
                : null;
        }
        catch (Exception ex) when (ex is EngineException or DockerApiException or HttpRequestException or TimeoutException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The server of {App} can't be read for its routes", app.Name);
            return null;
        }
    }

    /// <summary>The tunnel Gitberth manages: the one its token was saved for, or the only one running here.</summary>
    private async Task<(TunnelInfo? Tunnel, string? Problem)> ResolveTunnelAsync(bool connect, CancellationToken ct)
    {
        var scan = await tunnels.FindAllAsync(ct);
        var savedId = await settings.GetAsync(SettingKeys.CloudflareTunnelId, ct);
        var candidates = savedId is null ? scan.Tunnels : scan.Tunnels.Where(t => t.TunnelId == savedId).ToList();
        if (candidates.Count == 0)
            return (null, savedId is not null && scan.Tunnels.Count > 0 ? "The tunnel Gitberth's Cloudflare token was saved for isn't running on this host." : NoTunnel(scan));
        if (candidates.Select(t => t.TunnelId).Distinct().Count() > 1)
            return (null, $"More than one Cloudflare tunnel runs on this host ({string.Join(", ", candidates.Select(t => t.ContainerName))}). Stop the ones Gitberth shouldn't manage, then save the token again.");
        return await ReachableAsync(candidates[0], connect, ct);
    }

    // On neither the host's network nor Gitberth's, cloudflared joins Gitberth's when Gitberth is about to route through it.
    private async Task<(TunnelInfo? Tunnel, string? Problem)> ReachableAsync(TunnelInfo tunnel, bool connect, CancellationToken ct)
    {
        if (tunnel.HostNetwork || tunnel.OnAppNetwork || !connect) return (tunnel, null);
        if (await _docker.ConnectToNetworkAsync(tunnel.ContainerName, ct) is { } error)
            return (null, $"cloudflared ({tunnel.ContainerName}) can't reach Gitberth's apps: it's on neither the host's network nor the shared network {_docker.Network}, and joining {_docker.Network} failed ({error}).");
        return (tunnel with { OnAppNetwork = true }, null);
    }

    private static string NoTunnel(TunnelScan scan) =>
        scan.Unreadable.Count > 0
            ? $"The cloudflared container {scan.Unreadable[0]} doesn't run its tunnel from a token Gitberth can read (a credentials file, say), so Gitberth can't tell which tunnel it is."
            : "No cloudflared container is running on this host. Gitberth reads which tunnel to use from it, so start the tunnel first.";

    /// <summary>
    /// Whether the domain's DNS sends it to the tunnel, directly or through another of the owner's names (www.example.com →
    /// example.com → the tunnel). With <paramref name="notes"/>, also fixes what's safe to fix: a missing record is added and
    /// an unproxied record is proxied. Records pointing elsewhere are never touched here.
    /// </summary>
    private async Task<(bool Ok, string Summary, DomainFix Fix, CloudflareZone? Zone)> CheckDnsAsync(
        string token, TunnelInfo tunnel, string hostname, List<CloudflareZone> zones, List<DomainNote>? notes, CancellationToken ct)
    {
        if (await ZoneAsync(token, tunnel, hostname, zones, ct) is not { } zone)
            return (false, "Gitberth's token can't see a Cloudflare zone for it in the tunnel's account. Add the domain there, or give the token access to its zone.", DomainFix.None, null);
        var records = await cloudflare.GetDnsRecordsAsync(token, zone.Id, hostname, ct);
        if (records.Count == 0)
        {
            if (notes is null) return (false, "It has no DNS record yet.", DomainFix.Sync, zone);
            await cloudflare.CreateCnameAsync(token, zone.Id, hostname, tunnel.DnsTarget, ct);
            notes.Add(new DomainNote(hostname, $"Added a DNS record sending {hostname} to the tunnel"));
            return (true, "", DomainFix.None, zone);
        }
        if (records is [var only] && (PointsAtTunnel(only, tunnel) || await ReachesTunnelAsync(token, tunnel, only, zones, ct)))
        {
            // Gitberth's own record from before it was renamed: its note says so in today's name. Only a note, so a refusal
            // (an older token) leaves it as it is, and tries again next time.
            if (notes is not null && only.Comment == CloudflareApi.AddedByGitDock && PointsAtTunnel(only, tunnel))
            {
                try
                {
                    await cloudflare.SetCommentAsync(token, zone.Id, only.Id, hostname, CloudflareApi.AddedByGitberth, ct);
                    notes.Add(new DomainNote(hostname, $"Changed the note on {hostname}'s DNS record from \"{CloudflareApi.AddedByGitDock}\" to \"{CloudflareApi.AddedByGitberth}\""));
                }
                catch (CloudflareApiException ex)
                {
                    logger.LogInformation("Couldn't update the note on {Host}'s DNS record: {Problem}", hostname, ex.Message);
                }
            }
            if (only.Proxied) return (true, "", DomainFix.None, zone);
            if (notes is null) return (false, "Its DNS record leads to the tunnel, but Cloudflare's proxy is off for it.", DomainFix.Sync, zone);
            await cloudflare.SetProxiedAsync(token, zone.Id, only.Id, hostname, ct);
            notes.Add(new DomainNote(hostname, $"Turned on Cloudflare's proxy for {hostname}"));
            return (true, "", DomainFix.None, zone);
        }
        var where = string.Join(", ", records.Where(r => !PointsAtTunnel(r, tunnel)).Select(r => $"{r.Type} {r.Content}"));
        return (false, $"Its DNS points somewhere else ({where}), so visitors don't reach the tunnel on the host.", DomainFix.PointDnsHere, zone);
    }

    /// <summary>
    /// Whether a CNAME to another name ends at the tunnel, the way www.example.com → example.com → the tunnel does: Cloudflare
    /// follows the chain, so the name gets there as surely as one pointing straight at the tunnel. Only through names in
    /// zones the token can see, a few steps at most, and never round in a circle.
    /// </summary>
    private async Task<bool> ReachesTunnelAsync(string token, TunnelInfo tunnel, DnsRecord record, List<CloudflareZone> zones, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { record.Name };
        for (var step = 0; step < 4 && record.Type == "CNAME"; step++)
        {
            var target = record.Content.TrimEnd('.');
            if (!seen.Add(target) || await ZoneAsync(token, tunnel, target, zones, ct) is not { } zone) return false;
            if (await cloudflare.GetDnsRecordsAsync(token, zone.Id, target, ct) is not [var next]) return false;
            if (PointsAtTunnel(next, tunnel)) return true;
            record = next;
        }
        return false;
    }

    // The most specific zone already found that contains the name, else the one Cloudflare finds for it in the tunnel's account.
    // A wildcard (*.example.net) is in the zone of the name under it.
    private async Task<CloudflareZone?> ZoneAsync(string token, TunnelInfo tunnel, string hostname, List<CloudflareZone> zones, CancellationToken ct)
    {
        var known = zones.Where(z => hostname == z.Name || hostname.EndsWith("." + z.Name, StringComparison.Ordinal)).MaxBy(z => z.Name.Length);
        if (known is not null) return known;
        var zone = await cloudflare.FindZoneAsync(token, tunnel.AccountId, hostname.StartsWith("*.", StringComparison.Ordinal) ? hostname[2..] : hostname, ct);
        if (zone is not null) zones.Add(zone);
        return zone;
    }

    private static bool PointsAtTunnel(DnsRecord record, TunnelInfo tunnel) =>
        record.Type == "CNAME" && record.Content.TrimEnd('.').Equals(tunnel.DnsTarget, StringComparison.OrdinalIgnoreCase);
}
