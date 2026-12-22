using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Domains;

/// <summary>
/// Gitberth's edge (<see cref="EdgeService"/>) in the domains' routes: the domains of an app that serves itself and whose
/// image carries vercel.json's routing (<see cref="ImageLabels.Routes"/>) go through it, so the rules apply there; and a
/// domain whose www redirect is on (example.com, or www.example.com) has its other name routed to it, which answers 308 to
/// the domain with the path and query kept.
/// </summary>
public sealed partial class DomainService
{
    // A sync wanted the edge (it has sites): one waiting to remove it leaves it.
    private volatile bool _edgeWanted;
    // The last sync couldn't get the edge running (its image couldn't be pulled, say): the retry every 15 minutes syncs
    // again (RetryRemovalsAsync). An app's rules nginx refuses aren't tried again: they wait for a new deploy.
    private volatile bool _edgeBehind;
    // The apps whose vercel.json rules nginx refused at the last sync, with nginx's words: their domains go straight to
    // them, without the rules, while every other app keeps its own. The Domains card says so.
    private volatile IReadOnlyDictionary<int, string> _edgeRefused = new Dictionary<int, string>();

    /// <summary>Why nginx refused the app's vercel.json rules at the last sync (so its domains go straight to it), or null.</summary>
    public string? EdgeRefused(int appId) => _edgeRefused.GetValueOrDefault(appId);

    /// <summary>The other name of a domain for its www redirect: example.com for www.example.com, www.example.com for example.com.</summary>
    public static string TwinOf(string hostname) => hostname.StartsWith("www.", StringComparison.Ordinal) ? hostname[4..] : "www." + hostname;

    /// <summary>Whether a domain is its zone's apex or the zone's www name: the ones that offer the www redirect.</summary>
    public static bool OffersTwin(string hostname, string? zone) =>
        zone is { Length: > 0 } z && (hostname == z || hostname == "www." + z);

    /// <summary>What a sync does with the edge.</summary>
    /// <param name="Service">Where cloudflared reaches the edge; null when it doesn't run (nothing needs it, or it failed).</param>
    /// <param name="Apps">The apps whose domains go through it: their rules apply there, and their traffic is counted.</param>
    /// <param name="Twins">The domains whose other name it answers with a redirect.</param>
    /// <param name="Staged">
    /// The apps whose server is in the edge already while their domains still go straight to them: they move once the edge
    /// answers for them as the app does (<see cref="EdgeMoves"/>).
    /// </param>
    internal sealed record EdgePlan(string? Service, IReadOnlySet<int> Apps, IReadOnlyList<CustomDomain> Twins, bool Wanted)
    {
        public static EdgePlan None { get; } = new(null, new HashSet<int>(), [], false);

        public IReadOnlySet<int> Staged { get; init; } = new HashSet<int>();

        /// <summary>
        /// The password-protected domains the edge can't guard now (it doesn't run, can't reach Gitberth, or a route of the
        /// app's sets what the edge can't carry): never served open, they're held back as a domain Access can't protect is.
        /// </summary>
        public IReadOnlySet<string> Withheld { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The words every note about a password-protected domain the edge can't guard has: the Network tab's card looks for them.</summary>
    public const string PasswordWords = "password protected";

    // Gitberth's container's name, as the edge reaches it on Gitberth's network: read once.
    private string? _ownName;

    /// <summary>
    /// Password protection at the edge for this sync: where the edge reaches Gitberth (its container's name and port on
    /// Gitberth's network, which it joins as it starts) and the key its checks carry; or why it can't.
    /// </summary>
    internal async Task<(EdgeGuard? Guard, string? Why)> GateAsync(CancellationToken ct)
    {
        if (protectionKeys is null) return (null, "this Gitberth can't check passwords.");
        if (options is not { RunningInContainer: true, OwnContainer: { } self }) return (null, "Gitberth doesn't run in a container here, so its edge can't reach it to check passwords.");
        if (_ownName is null)
        {
            var r = await _docker.ContainerInspectAsync([self], "{{.Name}}", ct: ct);
            var name = r.Ok ? r.StdOut.Trim().TrimStart('/') : "";
            if (name.Length == 0 || Uri.CheckHostName(name) != UriHostNameType.Dns) return (null, "Gitberth couldn't read its own container's name, so its edge can't reach it to check passwords.");
            _ownName = name;
        }
        var port = OwnPort(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS"), Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
        return (new EdgeGuard($"{_ownName}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}", await protectionKeys.EdgeKeyAsync(ct)), null);
    }

    /// <summary>
    /// The addresses cloudflared reaches the edge from (<see cref="Protection.TunnelPeers"/>): on the host's network, the
    /// gateways of Gitberth's network (the edge is published on 127.0.0.1, and those connections come from there); on
    /// Gitberth's network, its own addresses there. None when there's no tunnel, or the engine can't say.
    /// </summary>
    public async Task<IReadOnlySet<string>> TunnelPeersAsync(CancellationToken ct = default)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((await FindTunnelAsync(ct)).Tunnel is not { } tunnel) return found;
        if (tunnel.HostNetwork)
        {
            var r = await _docker.NetworkInspectAsync(_docker.Network, "{{range .IPAM.Config}}{{.Gateway}} {{end}}", ct);
            if (r.Ok)
                foreach (var gateway in r.StdOut.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    if (System.Net.IPAddress.TryParse(gateway, out _)) found.Add(gateway);
            return found;
        }
        if (!tunnel.OnAppNetwork) return found;
        var inspect = await _docker.ContainerInspectAsync([tunnel.ContainerName], "{{json .NetworkSettings.Networks}}", ct: ct);
        return inspect.Ok ? AddressesOn(inspect.StdOut, _docker.Network) : found;
    }

    /// <summary>A container's addresses on one network (IPv4 and IPv6), from its networks as docker inspect prints them in JSON.</summary>
    internal static IReadOnlySet<string> AddressesOn(string networksJson, string network)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(networksJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(network, out var on) && on.ValueKind == JsonValueKind.Object)
                foreach (var name in (string[])["IPAddress", "GlobalIPv6Address"])
                    if (on.TryGetProperty(name, out var ip) && ip.ValueKind == JsonValueKind.String && System.Net.IPAddress.TryParse(ip.GetString(), out _))
                        found.Add(ip.GetString()!);
        }
        catch (JsonException)
        {
        }
        return found;
    }

    // The note for a password-protected domain the edge can't guard now: it isn't served open.
    private static DomainNote GuardNote(AppDefinition app, string hostname, string why) =>
        new(hostname, $"{hostname} isn't served: it's {PasswordWords} ({app.Name}), and Gitberth's edge can't ask for the password now: {why}"
            + $" Gitberth tries again every {RemovalRetry.Every.TotalMinutes:0} minutes, and Fix tries at once.", Problem: true);

    // The last sync left an app staged (its server in the edge, its domains still straight): the retry syncs again.
    private volatile bool _edgeStaged;

    // The apps the last sync sent through the edge (their domains' routes go there): the Domains card says so.
    private volatile IReadOnlySet<int> _edgeApps = new HashSet<int>();

    // Why each app's domains go straight although it goes through the edge otherwise (a tunnel setting the edge can't
    // carry), as the last sync found it: the Domains card says it.
    private volatile IReadOnlyDictionary<int, string> _edgeBlocked = new Dictionary<int, string>();

    /// <summary>Whether the last sync sent the app's domains through Gitberth's edge.</summary>
    public bool ThroughEdgeNow(int appId) => _edgeApps.Contains(appId);

    /// <summary>Why the last sync kept the app's domains straight to it because of their tunnel settings, or null.</summary>
    public string? EdgeBlocked(int appId) => _edgeBlocked.GetValueOrDefault(appId);

    /// <summary>Whether the edge should run now: the last sync wanted it, so one that's gone or stopped is made again.</summary>
    public bool EdgeWanted => _edgeWanted;

    /// <summary>Analytics for the whole Gitberth (Settings › Domains): on unless turned off.</summary>
    public async Task<bool> AnalyticsOnAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.Analytics, ct) != "off";

    /// <summary>The sites, for a sync: their domains, and the apps that have a name under one (each a server of its own at the edge).</summary>
    internal sealed record SitesPlan(IReadOnlyList<string> Domains, IReadOnlyList<(int AppId, string Name, string Domain)> Apps)
    {
        /// <summary>The sites of files with a password: their host name (my-site.example.net) and guard (s5).</summary>
        public IReadOnlyList<(string Host, string Guard)> Guarded { get; init; } = [];
    }

    /// <summary>
    /// The edge for this sync: each app whose container's image carries vercel.json's routing gets its domains there with
    /// its rules, and each domain whose www redirect is on gets its other name there. The edge is made and given its
    /// configuration now, before the tunnel sends anyone to it. When it can't run, the apps' domains go straight to them
    /// (without their rules) and the other names aren't routed; a note says so.
    /// </summary>
    internal async Task<EdgePlan> PlanEdgeAsync(List<AppDefinition> apps, IReadOnlyDictionary<int, (string Service, string Container)> picked, TunnelInfo tunnel,
        List<DomainNote> notes, CancellationToken ct, SitesPlan? sitesPlan = null, JsonArray? ingress = null)
    {
        _edgeBehind = false;
        var refusedBefore = _edgeRefused;
        _edgeRefused = new Dictionary<int, string>();
        _edgeBlocked = new Dictionary<int, string>();
        if (edge is null) return EdgePlan.None;
        var filesDomains = sitesPlan?.Domains is { Count: > 0 } listed ? listed : null;
        var served = apps.Where(a => a.Domains.Count > 0 && PortRules.WebOf(a.Ports) is not null).ToList();
        if (served.Count == 0 && filesDomains is null) return EdgePlan.None;
        // Password protection: each guarded app's domains go through the edge, whatever its switch says, with the gate in
        // front; one the edge can't guard is never served open.
        // A pull request from a fork's preview has a guard of its own under its app's password.
        HashSet<int> forks;
        Dictionary<int, (int Deployment, Deploy.RolloutState State)> rolling;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            forks = (await db.Previews.AsNoTracking().Where(p => p.FromFork).Select(p => p.AppId).ToListAsync(ct)).ToHashSet();
            rolling = await RollingAsync(db, ct);
        }
        // A rolling release under way: the app's visitors split between its running container and the new one, at the stage's share.
        EdgeRollout? RolloutOf(AppDefinition app) =>
            rolling.TryGetValue(app.Id, out var r) && r.State.Percent < 100 && PortRules.WebOf(app.Ports) is { } webPort && !app.OnServer
                ? new EdgeRollout($"http://{r.State.Candidate}:{webPort.ContainerPort}", r.State.Percent, r.Deployment)
                : null;
        string? GuardOf(AppDefinition app) =>
            Protection.ProtectionService.GuardOf(app, app.ParentAppId is int parent ? apps.FirstOrDefault(a => a.Id == parent) : null, forks.Contains(app.Id));
        var needsGate = served.Any(a => GuardOf(a) is not null) || sitesPlan?.Guarded.Count > 0
            || (sitesPlan?.Apps ?? []).Any(n => apps.FirstOrDefault(a => a.Id == n.AppId) is { } named && GuardOf(named) is not null);
        var (gate, gateWhy) = needsGate ? await GateAsync(ct) : (null, null);
        var withheld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var guardedApps = new HashSet<int>();
        var counting = await AnalyticsOnAsync(ct);
        // Where the edge is, now or before: a domain whose route went there is through it already.
        var edgeServices = await EdgeServicesAsync(null, ct);
        bool OnEdge(AppDefinition app) => app.Domains.Any(d => edgeServices.Any(s => s is not null && TunnelRoutes.SameService(d.Service, s)));
        var staged = new HashSet<int>();
        var blocked = new Dictionary<int, string>();
        string ContainerOf(AppDefinition app) => picked.TryGetValue(app.Id, out var p) ? p.Container : app.ContainerName;
        // The apps with a site's name: their own server at the edge, to the app as its domains go (rules and all).
        var named = (sitesPlan?.Apps ?? []).Select(n => (App: apps.FirstOrDefault(a => a.Id == n.AppId), n.Name, n.Domain))
            .Where(n => n.App is not null && PortRules.WebOf(n.App.Ports) is not null).Select(n => (App: n.App!, n.Name, n.Domain)).ToList();
        var labels = await RoutesLabelsAsync(served.Concat(named.Select(n => n.App)).Where(a => !a.OnServer).Select(ContainerOf).Distinct(StringComparer.Ordinal).ToList(), ct);
        var appSites = new Dictionary<int, List<EdgeSite>>();
        foreach (var app in served)
        {
            string? json = null;
            string upstream;
            if (app.OnServer)
            {
                // On a server: the rules its image carries (the image is still on this host), to its own address there, while
                // its container runs.
                if (!picked.TryGetValue(app.Id, out var there)) continue;
                if (app.CurrentImage is { } image) json = await _docker.ImageLabelAsync(image, ImageLabels.Routes, ct);
                upstream = there.Service;
            }
            else
            {
                labels.TryGetValue(ContainerOf(app), out json);
                upstream = $"http://{ContainerOf(app)}:{PortRules.WebOf(app.Ports)!.ContainerPort}";
            }
            var rules = json is not null && VercelRouting.Parse(json) is { Any: true } parsed ? parsed : null;
            var guard = GuardOf(app);
            if (guard is not null && gate is null)
            {
                foreach (var d in app.Domains) { withheld.Add(d.Hostname); notes.Add(GuardNote(app, d.Hostname, gateWhy!)); }
                continue;
            }
            if (guard is null)
            {
                // Every app goes through the edge, which counts its traffic, unless it's turned off for it; without a move
                // checker (EdgeMoves) only an app with rules does, as before this version.
                if (rules is null && moves is null) continue;
                if (!app.ThroughEdge) continue;
                // Held back: a domain answered differently through the edge when it moved there. Its rules can't apply then.
                if (app.EdgeHeld is not null) continue;
            }
            // A route of the app's sets what the edge can't carry: straight, as it was; behind a password, not at all.
            if (ingress is not null && app.Domains.Select(d => TunnelRoutes.EdgeBlocker(ingress, d.Hostname)).FirstOrDefault(b => b is not null) is { } why)
            {
                if (guard is not null)
                {
                    foreach (var d in app.Domains) { withheld.Add(d.Hostname); notes.Add(GuardNote(app, d.Hostname, why)); }
                    continue;
                }
                blocked[app.Id] = why;
                continue;
            }
            var logged = counting && app.Analytics;
            appSites[app.Id] = app.Domains.Select(d => new EdgeSite(d.Hostname, null, upstream, rules, app.Id, logged, guard, RolloutOf(app))).ToList();
            if (guard is not null) guardedApps.Add(app.Id);
            // An app without rules that isn't through the edge yet: its server goes in now, and its domains follow once the
            // edge answers for them as the app does. Behind a password it goes there at once: only the edge asks for it.
            if (guard is null && rules is null && !OnEdge(app) && moves?.IsReady(app.Id) != true) staged.Add(app.Id);
        }
        _edgeBlocked = blocked;
        foreach (var (id, why) in blocked)
            notes.Add(new DomainNote(MainOf(apps.First(a => a.Id == id).Domains), $"{apps.First(a => a.Id == id).Name}'s domains go straight to it, not through Gitberth's edge: {why} Its visits aren't counted."));
        var edgeApps = appSites.Keys.Where(id => !staged.Contains(id)).ToHashSet();
        var twins = served.SelectMany(a => a.Domains).Where(d => d.RedirectTwin).ToList();
        var twinSites = twins.Select(d => new EdgeSite(TwinOf(d.Hostname), d.Hostname, AppId: d.AppId,
            Logged: counting && served.First(a => a.Id == d.AppId).Analytics)).ToList();
        // An app's site name: its web port by its container's name (or at its own address on a server, while it runs there),
        // with the rules its image carries. One that isn't running is a 502 until it is.
        var siteApps = new List<EdgeSite>();
        foreach (var (app, name, under) in named)
        {
            string? json = null;
            string upstream;
            if (app.OnServer)
            {
                if (!picked.TryGetValue(app.Id, out var there)) continue;
                upstream = there.Service;
                if (app.CurrentImage is { } image) json = await _docker.ImageLabelAsync(image, ImageLabels.Routes, ct);
            }
            else
            {
                labels.TryGetValue(ContainerOf(app), out json);
                upstream = $"http://{ContainerOf(app)}:{PortRules.WebOf(app.Ports)!.ContainerPort}";
            }
            var rules = json is null ? null : VercelRouting.Parse(json) is { Any: true } parsed ? parsed : null;
            // Behind the app's password too; without a gate its name isn't served (the sites' server finds no site there).
            var guard = GuardOf(app);
            if (guard is not null && gate is null) continue;
            siteApps.Add(new EdgeSite($"{name}.{under}", null, upstream, rules, app.Id, counting && app.Analytics, guard, RolloutOf(app)));
        }
        var sites = appSites.Values.SelectMany(s => s).Concat(twinSites).Concat(siteApps).ToList();
        var guardedFiles = sitesPlan?.Guarded ?? [];
        // A guarded app the edge doesn't take after all (nginx refused its rules, or the edge isn't working) isn't served
        // open: its domains are held back with the ones it couldn't guard from the start.
        EdgePlan Done(EdgePlan plan)
        {
            var held = new HashSet<string>(withheld, StringComparer.OrdinalIgnoreCase);
            foreach (var id in guardedApps.Where(id => plan.Service is null || !plan.Apps.Contains(id)))
            {
                var app = apps.First(a => a.Id == id);
                foreach (var d in app.Domains.Where(d => held.Add(d.Hostname))) notes.Add(GuardNote(app, d.Hostname, "Gitberth's edge isn't working for it."));
            }
            return plan with { Withheld = held };
        }
        if (sites.Count == 0 && filesDomains is null) return Done(EdgePlan.None);
        var sitesOn = filesDomains is not null;
        // When nginx refuses rules, the site names keep going to their apps, without them.
        var siteAppsBare = siteApps.Select(s => s with { Rules = null }).ToList();

        // Where the edge looks the apps up: Docker's own DNS, or Gitberth's network's where the engine has none.
        var dns = await edge.DnsAsync(ct);
        // The other sites rewrites proxy to, looked up and checked here: the edge connects to their public addresses alone.
        var hosts = sites.SelectMany(s => s.Rules?.Rewrites ?? []).Where(r => r.External).Select(r => NginxRouting.TargetOf(r.Destination)?.Host).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>>? proxies = hosts.Count == 0 ? null : rewrites is null ? null : await rewrites.AddressesAsync(hosts, ct);
        foreach (var host in hosts.Where(h => proxies?.GetValueOrDefault(h) is not { Count: > 0 }))
            notes.Add(new DomainNote(null, $"Rewrites to {host} aren't proxied: Gitberth finds no public address for it, and the edge reaches no other.", Problem: true));
        var (port, error) = await edge.ApplyAsync(NginxRouting.EdgeConfig(sites, dns, filesDomains, proxies, counting, gate, guardedFiles), ct, sitesOn);
        if (error is not null && error.StartsWith(EdgeService.Refused, StringComparison.Ordinal) && appSites.Count > 0 && port is not null)
        {
            // nginx refused the file: each app's rules are checked on their own, and only the ones nginx refuses are left
            // out. Every other app keeps its rules, and the www redirects stay.
            var ids = appSites.Keys.Order().ToList();
            var verdicts = await edge.CheckAsync(ids.Select(id => NginxRouting.EdgeConfig(appSites[id], dns, filesDomains, proxies, counting, gate, guardedFiles)).ToList(), ct);
            var refused = new Dictionary<int, string>();
            for (var n = 0; verdicts is not null && n < ids.Count; n++)
                if (verdicts[n] is { } why) refused[ids[n]] = why;
            if (refused.Count > 0)
            {
                var kept = appSites.Where(s => !refused.ContainsKey(s.Key)).SelectMany(s => s.Value).Concat(twinSites).Concat(siteAppsBare).ToList();
                var (_, again) = kept.Count == 0 && !sitesOn ? (port, (string?)null) : await edge.ApplyAsync(NginxRouting.EdgeConfig(kept, dns, filesDomains, proxies, counting, gate, guardedFiles), ct, sitesOn);
                if (again is null)
                {
                    edgeApps.ExceptWith(refused.Keys);
                    staged.ExceptWith(refused.Keys);
                    _edgeRefused = refused;
                    foreach (var (id, why) in refused)
                    {
                        var app = apps.First(a => a.Id == id);
                        // The app's own note: its deploy log, its Domains card and Gitberth's log say it, the other apps' don't.
                        notes.Add(new DomainNote(MainOf(app.Domains), RefusedNote(app, why), Problem: true));
                        if (refusedBefore.GetValueOrDefault(id) != why)
                            logger.LogWarning("nginx refused the vercel.json rules of {App}: {Why} Its domains go straight to it, without them; the other apps keep theirs", app.Name, why);
                    }
                    // Nothing else needs the edge: it goes, as when no app has rules.
                    if (kept.Count == 0 && !sitesOn) return Done(EdgePlan.None);
                    return Done(Wanted(EdgeService.ServiceFor(tunnel, port), edgeApps, twins, tunnel, notes, staged));
                }
            }
            // Each app's rules on their own are fine, or the check couldn't run: the redirects still work without them.
            if (twinSites.Count > 0 || sitesOn)
            {
                var (_, again) = await edge.ApplyAsync(NginxRouting.EdgeConfig([.. twinSites, .. siteAppsBare], dns, filesDomains, sitesLogged: counting, guard: gate, guardedFiles: guardedFiles), ct, sitesOn);
                if (again is null)
                {
                    notes.Add(new DomainNote(null, EdgeRulesNote(apps, edgeApps.Where(id => appSites[id].Any(x => x.Rules is not null)).ToHashSet(), error)
                        + (edgeApps.Any(id => appSites[id].All(x => x.Rules is null)) ? " Every app's domains go straight to it meanwhile, so their visits aren't counted." : ""), Problem: true));
                    return Done(Wanted(EdgeService.ServiceFor(tunnel, port), new HashSet<int>(), twins, tunnel, notes));
                }
            }
        }
        if (error is not null)
        {
            var refused = error.StartsWith(EdgeService.Refused, StringComparison.Ordinal);
            _edgeBehind = !refused;
            notes.Add(new DomainNote(null, $"Gitberth's edge isn't working: {error} "
                + (edgeApps.Any(id => appSites[id].Any(x => x.Rules is not null)) ? "vercel.json's rules don't apply on the domains of " + string.Join(", ", apps.Where(a => edgeApps.Contains(a.Id) && appSites[a.Id].Any(x => x.Rules is not null)).Select(a => a.Name)) + " for now. " : "")
                + (appSites.Values.Any(x => x.All(y => y.Rules is null)) ? "The apps' domains go straight to them meanwhile, and their visits aren't counted. " : "")
                + (twins.Count > 0 ? "The www redirects aren't routed. " : "")
                + (refused ? "Fix tries again." : $"Gitberth tries again every {RemovalRetry.Every.TotalMinutes:0} minutes, and Fix tries at once."), Problem: true));
            return Done(EdgePlan.None with { Wanted = true });
        }
        return Done(Wanted(EdgeService.ServiceFor(tunnel, port), edgeApps, twins, tunnel, notes, staged));
    }

    /// <summary>The rolling releases under way (a deploy RollingOut with its state), by app: the deploy and where its release is.</summary>
    internal static async Task<Dictionary<int, (int Deployment, Deploy.RolloutState State)>> RollingAsync(GitberthDb db, CancellationToken ct)
    {
        // A release that goes on after a restart is queued again first (then Starting): the split stays meanwhile.
        var rows = await db.Deployments.AsNoTracking()
            .Where(d => (d.Status == DeployStatus.RollingOut || d.Status == DeployStatus.Queued || d.Status == DeployStatus.Starting) && d.Rollout != null)
            .Select(d => new { d.Id, d.AppId, d.Rollout }).ToListAsync(ct);
        var found = new Dictionary<int, (int Deployment, Deploy.RolloutState State)>();
        foreach (var row in rows.OrderBy(r => r.Id))
            if (Deploy.RolloutState.FromJson(row.Rollout) is { Running: true } state) found[row.AppId] = (row.Id, state);
        return found;
    }

    private static EdgePlan Wanted(string? service, HashSet<int> edgeApps, List<CustomDomain> twins, TunnelInfo tunnel, List<DomainNote> notes, HashSet<int>? staged = null)
    {
        if (service is not null) return new EdgePlan(service, edgeApps, twins, true) { Staged = staged ?? [] };
        notes.Add(new DomainNote(null, $"cloudflared ({tunnel.ContainerName}) can't reach Gitberth's edge, so vercel.json's rules don't apply on domains and the www redirects aren't routed.", Problem: true));
        return EdgePlan.None with { Wanted = true };
    }

    private static string EdgeRulesNote(List<AppDefinition> apps, HashSet<int> edgeApps, string error) =>
        $"vercel.json's rules don't apply on the domains of {string.Join(", ", apps.Where(a => edgeApps.Contains(a.Id)).Select(a => a.Name))}: {error} Their domains go straight to the apps meanwhile.";

    /// <summary>What an app's deploy log and Domains card say when nginx refuses its rules: nginx's words, and what happens now.</summary>
    internal static string RefusedNote(AppDefinition app, string why) =>
        $"nginx refused the routing rules in {app.Name}'s vercel.json: {why} Gitberth's edge leaves them out, so its domains go straight to the app, "
        + "without them, until a deploy brings rules nginx takes. The other apps keep theirs.";

    /// <summary>
    /// The routing label of each container's image (vercel.json's routing, as JSON), by container name, from one docker
    /// inspect: an image without one isn't there.
    /// </summary>
    internal async Task<Dictionary<string, string>> RoutesLabelsAsync(IReadOnlyList<string> containers, CancellationToken ct)
    {
        if (containers.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        // A container that's gone makes inspect fail, but it still prints the others.
        var r = await _docker.ContainerInspectAsync(containers, RoutesFormat, new ProcessOptions { MaxCapture = 8 * 1024 * 1024 }, ct);
        return ParseRoutesLabels(r.StdOut);
    }

    /// <summary>
    /// What <see cref="RoutesLabelsAsync"/> asks docker inspect for: each container's name and routing label, both as JSON.
    /// Docker prints a label as it is otherwise, so a label with a line break in it would add a line of its own, read as
    /// another container's routes. As JSON, a line break is \n and a tab \t: each container is one line.
    /// </summary>
    internal const string RoutesFormat = "{{json .Name}}\t{{json (index .Config.Labels \"" + ImageLabels.Routes + "\")}}";

    /// <summary>
    /// <see cref="RoutesFormat"/>'s output, by container name. A line that isn't two JSON strings (cut short, say) is passed
    /// over, and so is an empty label: a container without one prints "".
    /// </summary>
    internal static Dictionary<string, string> ParseRoutesLabels(string output)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            // JSON keeps a tab inside a string as \t: the line's only tab is the one between the two.
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            try
            {
                var name = JsonSerializer.Deserialize<string>(line[..tab])?.TrimStart('/');
                var json = JsonSerializer.Deserialize<string>(line[(tab + 1)..]);
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrWhiteSpace(json)) found[name] = json;
            }
            catch (JsonException)
            {
            }
        }
        return found;
    }

    /// <summary>
    /// After a sync wrote the tunnel: when nothing needs the edge any more, it goes, once the tunnel sends nobody there (once
    /// cloudflared runs the configuration that took its routes away, when that's what this sync did).
    /// </summary>
    private async Task TidyEdgeAsync(EdgePlan plan, JsonArray final, long? version, CancellationToken ct)
    {
        if (edge is null || plan.Wanted) return;
        var (exists, port) = await edge.FindAsync(ct);
        if (!exists) return;
        // Someone's rule still goes there (a route Gitberth is still to remove): it stays until that's gone.
        var services = new[] { port is int p ? $"http://127.0.0.1:{p}" : null, $"http://{EdgeService.Container}:80" };
        if (final.OfType<JsonObject>().Any(r => services.Any(s => TunnelRoutes.SameService(Text(r, "service"), s)))) return;
        if (version is not long written)
        {
            await edge.RemoveAsync(ct);
            return;
        }
        var since = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                await WaitForTunnelAsync(written, since, TimeSpan.FromSeconds(30));
                await _gate.WaitAsync();
                try
                {
                    if (!_edgeWanted) await edge.RemoveAsync(CancellationToken.None);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Removing Gitberth's edge failed");
            }
        }, CancellationToken.None);
    }

    /// <summary>An app's edge switches as saved: through the edge, counted, and why a check holds its domains straight (null: none).</summary>
    public async Task<(bool ThroughEdge, bool Analytics, string? Held)?> EdgeSettingsAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Apps.AsNoTracking().Where(a => a.Id == appId).Select(a => new { a.ThroughEdge, a.Analytics, a.EdgeHeld }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.ThroughEdge, row.Analytics, row.EdgeHeld);
    }

    /// <summary>
    /// "Through Gitberth's edge" on an app's Network tab: on, its domains go through the edge, which counts their traffic
    /// (a check's hold is cleared, so the edge is tried again); off, the tunnel sends them straight to the app, as for one
    /// that needs what the edge can't carry. A sync applies it.
    /// </summary>
    public async Task<(string? Error, SyncReport Report)> SetThroughEdgeAsync(int appId, bool on, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var row = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (row is null) return ("There's no such app.", SyncReport.Nothing);
                if (row.ThroughEdge == on && (!on || row.EdgeHeld is null)) return (null, SyncReport.Nothing);
                var was = row.ThroughEdge;
                row.ThroughEdge = on;
                row.EdgeHeld = null;
                await db.SaveChangesAsync(ct);
                moves?.Forget(appId);
                await AuditAppAsync(appId, on ? "app.edge.on" : "app.edge.off", "",
                    name => on ? $"{name}'s domains go through Gitberth's edge, which counts their visits." : $"{name}'s domains go straight to it, not through Gitberth's edge: its visits aren't counted.",
                    changes: [new("Through Gitberth's edge", was ? "on" : "off", on ? "on" : "off")]);
            }
            return (null, await EnabledAsync(ct) && await TokenSavedAsync(ct) ? await SyncCoreAsync(widen: null, ct) : SyncReport.Nothing);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>"Count visits" on an app's Network tab: off, the edge writes nothing of its requests and nothing is counted for it.</summary>
    public async Task<(string? Error, SyncReport Report)> SetAnalyticsAsync(int appId, bool on, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var row = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (row is null) return ("There's no such app.", SyncReport.Nothing);
                if (row.Analytics == on) return (null, SyncReport.Nothing);
                row.Analytics = on;
                await db.SaveChangesAsync(ct);
                await AuditAppAsync(appId, on ? "app.analytics.on" : "app.analytics.off", "",
                    name => on ? $"Gitberth's edge counts {name}'s visits." : $"Gitberth's edge doesn't count {name}'s visits any more.",
                    changes: [new("Count visits", on ? "off" : "on", on ? "on" : "off")]);
            }
            return (null, await EnabledAsync(ct) && await TokenSavedAsync(ct) ? await SyncCoreAsync(widen: null, ct) : SyncReport.Nothing);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Analytics for the whole Gitberth (Settings › Domains): off, the edge writes no access log for any app or site.</summary>
    public async Task<SyncReport> SetAnalyticsOnAsync(bool on, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await AnalyticsOnAsync(ct) == on) return SyncReport.Nothing;
            await settings.SetAsync(SettingKeys.Analytics, on ? "on" : "off", ct);
            AuditSetting(on ? "settings.analytics.on" : "settings.analytics.off",
                on ? "Gitberth's edge counts the apps' and sites' visits." : "Gitberth's edge doesn't count any visits any more.",
                changes: [new("Analytics", on ? "off" : "on", on ? "on" : "off")]);
            return await EnabledAsync(ct) && await TokenSavedAsync(ct) ? await SyncCoreAsync(widen: null, ct) : SyncReport.Nothing;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Turns a domain's www redirect on or off: its other name (www.example.com for example.com, or example.com for
    /// www.example.com) gets a DNS record and a tunnel route to Gitberth's edge, which answers 308 to the domain with the path
    /// and query kept. Offered on a zone's apex and its www name. The other name must be free: no app's domain, nor the
    /// webhooks' or the status page's host. Off, its route and the DNS record Gitberth added go, as a removed domain's do.
    /// </summary>
    public async Task<(string? Error, SyncReport Report)> SetRedirectAsync(int appId, string hostname, bool on, CancellationToken ct = default)
    {
        var twin = TwinOf(hostname);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await EnabledAsync(ct)) return (TurnedOff, SyncReport.Nothing);
            if (edge is null) return ("This Gitberth can't run its edge, which the redirect needs.", SyncReport.Nothing);
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var row = await db.Domains.FirstOrDefaultAsync(d => d.AppId == appId && d.Hostname == hostname, ct);
                if (row is null) return ($"{hostname} isn't one of this app's domains.", SyncReport.Nothing);
                if (row.RedirectTwin == on) return (null, SyncReport.Nothing);
                if (on)
                {
                    if (await TwinTakenAsync(db, twin, hostname, ct) is { } taken) return (taken, SyncReport.Nothing);
                    // Offered on a zone's apex and its www name, as the Domains card offers it.
                    if (await NoTwinAsync(hostname, ct) is { } none) return (none, SyncReport.Nothing);
                    // Still on its way out from before: its old route is this redirect's to replace.
                    if (await db.DomainRemovals.FindAsync([twin], ct) is { } removal)
                    {
                        row.TwinService = removal.Service;
                        db.DomainRemovals.Remove(removal);
                    }
                }
                else
                {
                    await AddTwinRemovalAsync(db, row, ct);
                    row.TwinService = null;
                }
                row.RedirectTwin = on;
                await db.SaveChangesAsync(ct);
            }
            await AuditAppAsync(appId, on ? "app.domain.redirect.on" : "app.domain.redirect.off", hostname,
                name => on ? $"{twin} redirects to {hostname} ({name}) now." : $"{twin} doesn't redirect to {hostname} ({name}) any more: its route and the DNS record Gitberth added go.",
                changes: [new($"Redirect from {twin}", on ? "off" : "on", on ? "on" : "off")]);
            return (null, await SyncCoreAsync(widen: null, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    // Why a domain has no other name to redirect: it isn't its zone's apex or www name (or the zone can't be read). Null
    // when it has one.
    private async Task<string?> NoTwinAsync(string hostname, CancellationToken ct)
    {
        if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token) return "Gitberth has no Cloudflare token. Add one in Settings.";
        var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
        if (tunnel is null) return problem ?? "Gitberth can't find the tunnel on this host.";
        try
        {
            var zone = await ZoneAsync(token, tunnel, hostname, [], ct);
            if (zone is null) return $"Gitberth's token can't see a Cloudflare zone for {hostname} in the tunnel's account.";
            return OffersTwin(hostname, zone.Name) ? null
                : $"{hostname} isn't {zone.Name} or www.{zone.Name}, so it has no other name to redirect: the redirect is for a zone's apex and its www name.";
        }
        catch (CloudflareApiException ex)
        {
            return ex.Message;
        }
    }

    // Why a domain's other name can't redirect to it: it's an app's domain, another domain's redirect, or Gitberth's own host.
    private static async Task<string?> TwinTakenAsync(GitberthDb db, string twin, string hostname, CancellationToken ct)
    {
        if (await db.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Hostname == twin, ct) is { } owner)
        {
            var name = await db.Apps.AsNoTracking().Where(a => a.Id == owner.AppId).Select(a => a.Name).FirstOrDefaultAsync(ct);
            return $"{twin} is a domain of {name ?? "an app"} already. Remove it there first, then {twin} can redirect to {hostname}.";
        }
        if (await db.Settings.AsNoTracking().AnyAsync(s => (s.Key == SettingKeys.GitHubWebhookHost || s.Key == SettingKeys.StatusHost) && s.Value == twin, ct))
            return $"{twin} is where Gitberth's webhooks or its status page are reached, so it can't redirect to {hostname}.";
        return null;
    }

    /// <summary>Why a host name can't be added anywhere: it's the other name of a domain whose www redirect is on. Null when it isn't.</summary>
    private static async Task<string?> RedirectingAsync(GitberthDb db, string hostname, CancellationToken ct)
    {
        var target = TwinOf(hostname);
        if (await db.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Hostname == target && d.RedirectTwin, ct) is not { } domain) return null;
        var name = await db.Apps.AsNoTracking().Where(a => a.Id == domain.AppId).Select(a => a.Name).FirstOrDefaultAsync(ct);
        return $"{hostname} redirects to {target} ({name ?? "another app"}'s domain). Turn that redirect off first.";
    }

    // The other name's route and DNS record go the way a removed domain's do.
    private static async Task AddTwinRemovalAsync(GitberthDb db, CustomDomain domain, CancellationToken ct)
    {
        if (!domain.RedirectTwin) return;
        var twin = TwinOf(domain.Hostname);
        if (await db.DomainRemovals.FindAsync([twin], ct) is { } existing) existing.Service = domain.TwinService ?? existing.Service;
        else db.DomainRemovals.Add(new DomainRemoval { Hostname = twin, Service = domain.TwinService });
    }

    /// <summary>Whether a domain's other name reaches the edge: its route goes there, and its DNS record to the tunnel.</summary>
    private static (bool Ok, string Summary) TwinState(JsonArray ingress, string twin, string hostname, string? edgeService, (bool Ok, string Summary) dns)
    {
        var rules = ingress.OfType<JsonObject>().Where(r => string.Equals(Text(r, "hostname"), twin, StringComparison.OrdinalIgnoreCase)).ToList();
        if (edgeService is null) return (false, $"{twin} isn't routed yet: Gitberth's edge doesn't run. Fix starts it.");
        if (rules.Count == 0) return (false, $"{twin} has no route in the tunnel yet. Fix adds it.");
        if (!rules.Any(r => string.IsNullOrEmpty(Text(r, "path")) && TunnelRoutes.SameService(Text(r, "service"), edgeService)))
            return (false, $"The tunnel sends {twin} somewhere else, not to Gitberth's edge. Fix points it there.");
        return dns.Ok ? (true, $"{twin} redirects to {hostname} (308).") : (false, $"{twin}: {dns.Summary}");
    }

    /// <summary>
    /// For the Domains card: whether the app's container's image carries vercel.json's routing, and where cloudflared reaches
    /// the edge (null when it doesn't run). Only asked of Docker when it matters: the routing, or a www redirect that's on.
    /// </summary>
    private async Task<(bool Rules, string? Service)> EdgeOfAsync(string container, TunnelInfo tunnel, CancellationToken ct, bool redirects = true)
    {
        if (edge is null) return (false, null);
        var labels = await RoutesLabelsAsync([container], ct);
        var rules = labels.TryGetValue(container, out var json) && VercelRouting.Parse(json).Any;
        if (!rules && !redirects) return (false, null);
        var (exists, port) = await edge.FindAsync(ct);
        return (rules, exists ? EdgeService.ServiceFor(tunnel, port) : null);
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The domains the sites live under, the default for new sites first; none when sites are off.</summary>
    public async Task<IReadOnlyList<string>> SitesDomainsAsync(CancellationToken ct = default) =>
        Sites.SiteDomains.Parse(await settings.GetAsync(SettingKeys.SitesDomains, ct), await settings.GetAsync(SettingKeys.SitesDomain, ct));

    /// <summary>The default domain the sites live under (example.net), where new ones go; null when sites are off.</summary>
    public async Task<string?> SitesDomainAsync(CancellationToken ct = default) => (await SitesDomainsAsync(ct)) is [var first, ..] ? first : null;

    /// <summary>
    /// Everywhere cloudflared may reach the edge, now or before: the service this sync found, its saved port on 127.0.0.1,
    /// and its name on Gitberth's network. A rule to any of them is Gitberth's.
    /// </summary>
    private async Task<IReadOnlyCollection<string?>> EdgeServicesAsync(string? current, CancellationToken ct)
    {
        var port = int.TryParse(await settings.GetAsync(SettingKeys.EdgePort, ct), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p)
            && p is > 0 and < 65536 ? p : (int?)null;
        return [current, port is int saved ? $"http://127.0.0.1:{saved}" : null, $"http://{EdgeService.Container}:80"];
    }

    /// <summary>
    /// How the sites' catch-all stands in Cloudflare, for the Sites page: whether the tunnel's route and the DNS record send
    /// every name under the domain to the edge, and what's wrong when they don't. Only reads.
    /// </summary>
    public async Task<SitesRouteState> SitesRouteAsync(string domain, CancellationToken ct = default)
    {
        var wildcard = "*." + domain;
        try
        {
            if (!await EnabledAsync(ct)) return new SitesRouteState(false, "Domains are turned off in Settings › Domains (Cloudflare). Turn them on, with a token, and the sites are routed.");
            if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token)
                return new SitesRouteState(false, "Gitberth has no Cloudflare token: add one in Settings › Domains (Cloudflare).");
            var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
            if (tunnel is null) return new SitesRouteState(false, problem ?? "Gitberth can't find the tunnel on this host.");
            var config = await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct);
            var ingress = config["ingress"] as JsonArray ?? [];
            var (exists, port) = edge is null ? (false, null) : await edge.FindAsync(ct);
            var service = exists ? EdgeService.ServiceFor(tunnel, port) : null;
            var services = await EdgeServicesAsync(service, ct);
            var problems = new List<string>();
            if (edge is null || !exists) problems.Add("Gitberth's edge doesn't run yet. Check again makes it.");
            else if (service is null) problems.Add($"cloudflared ({tunnel.ContainerName}) can't reach Gitberth's edge.");
            if (TunnelRoutes.ForeignWildcard(ingress, wildcard, services) is { } foreign)
                problems.Add($"The tunnel sends {wildcard} to {foreign}, which isn't Gitberth's: remove that rule in Cloudflare.");
            else if (!ingress.OfType<JsonObject>().Any(r => string.Equals(Text(r, "hostname"), wildcard, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"The tunnel has no route for {wildcard} yet. Check again adds it.");
            var zones = new List<CloudflareZone>();
            var dns = await CheckDnsAsync(token, tunnel, wildcard, zones, null, ct);
            if (!dns.Ok) problems.Add(dns.Fix == DomainFix.Sync ? $"{wildcard} has no DNS record yet. Check again adds it." : $"{wildcard}: {dns.Summary}");
            if (dns.Zone is { } zone && DomainNames.CertificateWarning(wildcard, zone.Name) is { } warning) problems.Add(warning);
            return problems.Count == 0 ? new SitesRouteState(true, $"Every name under {domain} goes to Gitberth's edge.") : new SitesRouteState(false, string.Join(" ", problems));
        }
        catch (CloudflareApiException ex)
        {
            return new SitesRouteState(false, ex.Message);
        }
    }

    /// <summary>
    /// Why the sites can't live under this domain, or null when they can: domains are on with a token and a tunnel, the
    /// token sees its zone, and neither the tunnel nor the DNS sends *.domain anywhere else.
    /// </summary>
    public async Task<string?> SitesDomainProblemAsync(string domain, CancellationToken ct = default)
    {
        var wildcard = "*." + domain;
        if (!await EnabledAsync(ct)) return "Sites need Gitberth's domains: turn them on in Settings › Domains (Cloudflare), with a token, first.";
        if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token) return "Gitberth has no Cloudflare token: add one in Settings › Domains (Cloudflare) first.";
        var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
        if (tunnel is null) return problem ?? "Gitberth can't find the tunnel on this host.";
        try
        {
            var zones = new List<CloudflareZone>();
            if (await ZoneAsync(token, tunnel, wildcard, zones, ct) is not { } zone)
                return $"Gitberth's token can't see a Cloudflare zone for {domain} in the tunnel's account. Add the domain there, or give the token access to its zone.";
            var config = await cloudflare.GetTunnelConfigAsync(token, tunnel.AccountId, tunnel.TunnelId, ct);
            var ingress = config["ingress"] as JsonArray ?? [];
            var (exists, port) = edge is null ? (false, null) : await edge.FindAsync(ct);
            var services = await EdgeServicesAsync(exists ? EdgeService.ServiceFor(tunnel, port) : null, ct);
            if (TunnelRoutes.ForeignWildcard(ingress, wildcard, services) is { } foreign)
                return $"The tunnel already sends {wildcard} to {foreign}. Remove that rule in Cloudflare first, or choose another domain.";
            var records = await cloudflare.GetDnsRecordsAsync(token, zone.Id, wildcard, ct);
            if (records.FirstOrDefault(r => !PointsAtTunnel(r, tunnel)) is { } other)
                return $"{wildcard} already has a DNS record ({other.Type} {other.Content}). Remove it in Cloudflare first, or choose another domain.";
            return null;
        }
        catch (CloudflareApiException ex)
        {
            return ex.Message;
        }
    }
}

/// <summary>How the sites' catch-all stands in Cloudflare.</summary>
/// <param name="Working">The tunnel's route and the DNS record send every name under the domain to the edge.</param>
public sealed record SitesRouteState(bool Working, string Summary);
