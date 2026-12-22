using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Public;
using Gitberth.Services;

namespace Gitberth.Domains;

/// <summary>The cloudflared tunnel on this host.</summary>
/// <param name="ContainerName">The cloudflared container.</param>
/// <param name="HostNetwork">It uses the host's network, so routes go to localhost and the app's host port.</param>
/// <param name="OnAppNetwork">It's on Gitberth's network, so routes go to the app's name and container port.</param>
public sealed record TunnelInfo(string ContainerName, string AccountId, string TunnelId, bool HostNetwork, bool OnAppNetwork)
{
    /// <summary>What a domain's DNS record points at to reach this tunnel.</summary>
    public string DnsTarget => $"{TunnelId}.cfargotunnel.com";
}

/// <param name="Unreadable">cloudflared containers whose tunnel token Gitberth couldn't read (a credentials file, say).</param>
public sealed record TunnelScan(IReadOnlyList<TunnelInfo> Tunnels, IReadOnlyList<string> Unreadable);

/// <summary>Something Gitberth did or found while routing domains, for the UI and the deploy log.</summary>
public sealed record DomainNote(string? Hostname, string Text, bool Problem = false);

/// <summary>A domain Gitberth routes to its app's service, or to its down page.</summary>
/// <param name="Previous">Where Gitberth sent it before (the remembered service), so its rules are recognized after a port change.</param>
/// <param name="KeepPaths">Its rules keep their path filters: they're only re-pointed, never widened.</param>
/// <param name="HostHeader">
/// The marker host its rules carry as <c>originRequest.httpHostHeader</c> (<see cref="MarkerHosts.Down"/>): the domain
/// shows Gitberth's down page, and <paramref name="Service"/> is Gitberth's own. Null: it goes to the app, and its rules
/// carry no marker (one left from the down page is taken off; a host header of anyone else's stays).
/// </param>
/// <param name="Bare">
/// Its rules carry no Cloudflare Access check either: a protected domain held back because its protection can't be applied
/// right now, which is only ever served the down page.
/// </param>
public sealed record DomainRoute(string Hostname, int AppId, string Service, string? Previous = null, bool KeepPaths = false, string? HostHeader = null, bool Bare = false);

/// <summary>A domain whose rules to <paramref name="Service"/> (where Gitberth sent it) are to go. Rules to anything else stay.</summary>
public sealed record DomainDrop(string Hostname, string Service);

public sealed record IngressPlan(JsonArray Ingress, bool Changed, List<DomainNote> Notes);

/// <summary>
/// Finds the cloudflared containers on this host and the tunnels they run. A tunnel started with a token knows its
/// account and tunnel IDs from that token, so nothing has to be typed in. Looking never changes anything.
/// </summary>
/// <param name="home">This host's engine: cloudflared runs beside Gitberth.</param>
public sealed partial class TunnelLocator(Engines.HomeEngine home)
{
    private readonly IDockerCli _docker = home.Cli;

    public async Task<TunnelScan> FindAllAsync(CancellationToken ct = default)
    {
        var (containers, _) = await _docker.ListContainersAsync(managedOnly: false, ct);
        var tunnels = new List<TunnelInfo>();
        var unreadable = new List<string>();
        foreach (var c in containers.Where(c => c.State == "running"
                     && (c.Image.Contains("cloudflared", StringComparison.OrdinalIgnoreCase) || c.Command.EndsWith("cloudflared", StringComparison.Ordinal))))
        {
            var r = await _docker.ContainerInspectAsync([c.Name], ct: ct);
            if (!r.Ok || Parse(r.StdOut, _docker.Network) is not { } found) continue;
            var token = found.Token ?? (found.TokenFile is { } file ? await _docker.ReadContainerFileAsync(found.Name, file, ct) : null);
            if (token is not null && DecodeToken(token) is var (accountId, tunnelId))
                tunnels.Add(new TunnelInfo(found.Name, accountId, tunnelId, found.HostNetwork, found.OnAppNetwork));
            else
                unreadable.Add(found.Name);
        }
        return new TunnelScan(tunnels.OrderBy(t => t.ContainerName, StringComparer.Ordinal).ToList(), unreadable);
    }

    internal sealed record CloudflaredContainer(string Name, string? Token, string? TokenFile, bool HostNetwork, bool OnAppNetwork);

    /// <summary>A cloudflared container's token (or token file) and networks, from `docker container inspect` output.</summary>
    internal static CloudflaredContainer? Parse(string inspectJson, string network)
    {
        try
        {
            using var doc = JsonDocument.Parse(inspectJson);
            var c = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
            var args = new List<string>();
            var env = new List<string>();
            Collect(c, "Args", args);
            if (c.TryGetProperty("Config", out var config))
            {
                Collect(config, "Entrypoint", args);
                Collect(config, "Cmd", args);
                Collect(config, "Env", env);
            }
            var token = Option(args, "--token") ?? Variable(env, "TUNNEL_TOKEN");
            var tokenFile = Option(args, "--token-file") ?? Variable(env, "TUNNEL_TOKEN_FILE");
            var name = c.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!.TrimStart('/') : "";
            var hostNetwork = c.TryGetProperty("HostConfig", out var host) && host.TryGetProperty("NetworkMode", out var mode) && mode.GetString() == "host";
            var onAppNetwork = c.TryGetProperty("NetworkSettings", out var settings) && settings.TryGetProperty("Networks", out var networks)
                && networks.ValueKind == JsonValueKind.Object && networks.TryGetProperty(network, out _);
            return new CloudflaredContainer(name, token, tokenFile, hostNetwork, onAppNetwork);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>A tunnel token is base64 JSON: {"a": account ID, "t": tunnel ID, "s": secret}. Only the two IDs are kept.</summary>
    internal static (string AccountId, string TunnelId)? DecodeToken(string token)
    {
        var s = token.Trim().Replace('-', '+').Replace('_', '/');
        s += new string('=', (4 - s.Length % 4) % 4);
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(s));
            var account = doc.RootElement.TryGetProperty("a", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var tunnel = doc.RootElement.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            // Both go into API paths, so only well-formed IDs are accepted.
            return account is not null && AccountId().IsMatch(account) && Guid.TryParse(tunnel, out var id)
                ? (account, id.ToString("D"))
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Option(List<string> args, string name)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == name && i + 1 < args.Count) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal)) return args[i][(name.Length + 1)..];
        }
        return null;
    }

    private static string? Variable(List<string> env, string name) =>
        env.FirstOrDefault(e => e.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    private static void Collect(JsonElement parent, string name, List<string> into)
    {
        if (parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array)
            into.AddRange(list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex AccountId();
}

/// <summary>
/// The tunnel's ingress rules, as Gitberth manages them. A domain's rules are Gitberth's when they go where Gitberth sends it
/// now or sent it before (the remembered service); everyone else's rules keep their place and their settings. A domain
/// gets one rule for every path, written where its rules were (a new domain goes right after the rules that apply to every
/// host), unless it keeps its path filters, in which case its rules are only re-pointed. The catch-all Cloudflare requires
/// stays last.
/// </summary>
public static class TunnelRoutes
{
    /// <summary>
    /// Where the tunnel sends an app's domains: its web port on the running container, as cloudflared reaches it. On the
    /// host's network that's the container's binding of the web port (http://localhost:3001, or http://127.0.0.1:3002 for a
    /// host-only one); on the shared network it's the app's network name and the web port, published or not
    /// (http://kanban:3000). Null when the app has no web port or isn't running, when its container doesn't have the web
    /// port that way yet (a saved change not applied), or when cloudflared can't reach it: nothing moves before the
    /// container does.
    /// </summary>
    /// <param name="ports">What docker ps shows in the running container's Ports column ("0.0.0.0:3001->3000/tcp, 9229/tcp"); null when it isn't running.</param>
    public static string? ServiceFor(AppDefinition app, string? ports, TunnelInfo tunnel)
    {
        if (ports is null || PortRules.WebOf(app.Ports) is not { } web) return null;
        // An app on a server answers at its own address on the LAN (its ports listed as published there), which cloudflared
        // reaches from either network: http://10.1.1.50:3000.
        if (app.OnServer)
            return DockerCli.ParsePortBindings(ports).FirstOrDefault(p => p.Protocol == "tcp" && p.ContainerPort == web.ContainerPort && p.HostPort == web.ContainerPort
                    && !ProcNet.IsAnyAddress(p.HostIp) && !ProcNet.IsLoopback(p.HostIp)) is { HostIp: { } own } binding
                ? $"http://{Address(own)}:{binding.HostPort}"
                : null;
        if (tunnel.HostNetwork)
            return DockerCli.ParsePortBindings(ports).FirstOrDefault(p => p.Protocol == "tcp" && p.ContainerPort == web.ContainerPort) is { } binding
                ? $"http://{Address(binding.HostIp)}:{binding.HostPort}"
                : null;
        // By the name it answers to on the shared network: an app's slug, an Existing app's container name.
        return tunnel.OnAppNetwork && DockerCli.ParseContainerPorts(ports).Contains(new ExposedPort(web.ContainerPort, "tcp"))
            ? $"http://{app.NetworkName}:{web.ContainerPort}"
            : null;
    }

    /// <summary>
    /// Where a working route goes, in the Domains card's words: "Port 3000, through host port 3001", "(host only)" after a
    /// host-only binding, "Port 3000, by name (kanban:3000)" when cloudflared is on the shared network, and "Port 3000 on the
    /// new version, through host port 8100" while a deploy runs the new version next to the old one.
    /// </summary>
    /// <param name="service">Where the route goes, as <see cref="ServiceFor"/> gave it.</param>
    /// <param name="newVersion">It goes to a deploy's new version rather than to the app's own container.</param>
    public static string Describe(AppDefinition app, string service, bool newVersion = false)
    {
        if (!Uri.TryCreate(service, UriKind.Absolute, out var uri)) return $"Routed to {service}";
        if (app.OnServer) return $"Port {uri.Port}, at its own address on the LAN ({uri.Host}:{uri.Port})";
        var on = newVersion ? " on the new version" : "";
        if (HostPortOf(service) is not int hostPort) return $"Port {uri.Port}{on}, by name ({uri.Host}:{uri.Port})";
        // ServiceFor writes a binding on every address as localhost, and a host-only one as its loopback address.
        var hostOnly = !newVersion && uri.Host.Trim('[', ']') is "127.0.0.1" or "::1";
        return PortRules.WebOf(app.Ports) is { } web
            ? $"Port {web.ContainerPort}{on}, through host port {hostPort}{(hostOnly ? " (host only)" : "")}"
            : $"Host port {hostPort}";
    }

    /// <summary>
    /// Whether a rule's service goes to the same place as <paramref name="target"/>: the same scheme, port and host, counting
    /// localhost, 127.0.0.1 and ::1 as one, and an app's name and container name as one.
    /// </summary>
    public static bool SameService(string? service, string? target, AppDefinition? app = null)
    {
        if (!Uri.TryCreate(service, UriKind.Absolute, out var a) || !Uri.TryCreate(target, UriKind.Absolute, out var b)) return false;
        if (a.Scheme != b.Scheme || a.Port != b.Port) return false;
        var (x, y) = (a.Host.Trim('[', ']'), b.Host.Trim('[', ']'));
        if (x == y || (IsLoopback(x) && IsLoopback(y))) return true;
        return app is not null && (x == app.NetworkName || x == app.ContainerName) && (y == app.NetworkName || y == app.ContainerName);
    }

    /// <summary>
    /// Domains made in Cloudflare's dashboard that Gitberth takes over: every rule for the host already goes exactly where
    /// Gitberth would send it (<paramref name="services"/>, by app; plain http). One whose rules all carry path filters is
    /// taken over as it is (KeepPaths) and never widened until someone chooses to serve every path. A host behind a
    /// wildcard rule, split between services, or sent to another port or over https stays as it was made.
    /// </summary>
    public static List<(string Hostname, int AppId, bool KeepPaths, string Service)> FindAdoptable(
        JsonArray ingress, IReadOnlyCollection<AppDefinition> apps, IReadOnlyDictionary<int, string> services, IReadOnlySet<string> skip)
    {
        var rules = Rules(ingress).ToList();
        var found = new List<(string, int, bool, string)>();
        foreach (var group in rules.Where(r => Host(r) is not null).GroupBy(r => Host(r)!.ToLowerInvariant()))
        {
            if (skip.Contains(group.Key) || DomainNames.Problem(group.Key) is not null || ShadowedByWildcard(rules, group.Key)) continue;
            var owners = services
                .Where(s => apps.FirstOrDefault(a => a.Id == s.Key) is { } app && group.All(r => SameService(Service(r), s.Value, app)))
                .Select(s => s.Key)
                .ToList();
            if (owners is [var appId]) found.Add((group.Key, appId, !group.Any(r => Path(r) is null), Service(group.First())!));
        }
        return found;
    }

    /// <summary>
    /// The ingress with Gitberth's domains routed and its removed ones gone. Rules that are already right are left exactly as
    /// they are, so a sync with nothing to do changes nothing. A dropped domain loses only its rules to where Gitberth sent it.
    /// </summary>
    public static IngressPlan Plan(JsonArray current, IReadOnlyCollection<AppDefinition> apps, IReadOnlyList<DomainRoute> routes, IReadOnlyList<DomainDrop> drops)
    {
        var rules = Rules(current).ToList();
        var catchAll = rules.Count > 0 && IsCatchAll(rules[^1]) ? rules[^1] : null;
        var body = rules.Where(r => r != catchAll).ToList();
        var byHost = routes.ToDictionary(r => r.Hostname, StringComparer.OrdinalIgnoreCase);
        var dropped = drops.GroupBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Service).ToList(), StringComparer.OrdinalIgnoreCase);
        var notes = new List<DomainNote>();

        AppDefinition? AppOf(DomainRoute route) => apps.FirstOrDefault(a => a.Id == route.AppId);
        // Gitberth's rules for the domain: they go where it sends the domain now or sent it before (the app, or Gitberth's
        // own service while it shows the down page).
        bool Mine(JsonObject rule, DomainRoute route) =>
            SameService(Service(rule), route.Service, AppOf(route)) || SameService(Service(rule), route.Previous, AppOf(route));
        // Whether the rule's down page marker is as the route wants it.
        bool Flips(DomainRoute route, JsonObject rule) => (route.HostHeader is not null) != IsPublicPage(rule);
        var flipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void FlipNote(DomainRoute route)
        {
            if (!flipped.Add(route.Hostname)) return;
            notes.Add(new DomainNote(route.Hostname, route.HostHeader is not null
                ? $"{route.Hostname} shows Gitberth's down page now"
                : $"{route.Hostname} goes to {AppOf(route)?.Name ?? "the app"} again"));
        }

        var output = new List<JsonNode?>();
        // Rules for every host at the top apply first, to every host; they stay first.
        var leading = body.TakeWhile(r => Host(r) is null).ToList();
        output.AddRange(leading.Select(r => r.DeepClone()));
        // New domains, and ones a wildcard above would catch first, go right after them.
        var placedFirst = routes
            .Where(r => !r.KeepPaths && (!body.Any(x => SameHost(x, r.Hostname)) || ShadowedByWildcard(body, r.Hostname)))
            .OrderBy(r => r.Hostname, StringComparer.Ordinal)
            .ToList();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in placedFirst)
        {
            if (body.Any(x => SameHost(x, route.Hostname)))
                notes.Add(new DomainNote(route.Hostname, $"Moved {route.Hostname} above the wildcard rule that was catching its traffic first"));
            output.AddRange(Write(route));
        }

        foreach (var rule in body.Skip(leading.Count))
        {
            var host = Host(rule);
            if (host is not null && byHost.TryGetValue(host, out var route))
            {
                if (route.KeepPaths)
                {
                    // Re-pointed in place, path, settings and all; never widened.
                    output.Add(Mine(rule, route) ? Repoint(rule, route) : rule.DeepClone());
                    continue;
                }
                if (written.Contains(route.Hostname)) continue;
                output.AddRange(Write(route));
                continue;
            }
            if (host is not null && dropped.TryGetValue(host, out var services) && services.Any(s => SameService(Service(rule), s)))
            {
                notes.Add(new DomainNote(host.ToLowerInvariant(), $"Removed the tunnel's route for {host}{(Path(rule) is { } p ? $" (path \"{p}\")" : "")}"));
                continue;
            }
            output.Add(rule.DeepClone());
        }
        output.Add(catchAll?.DeepClone() ?? new JsonObject { ["service"] = "http_status:404" });
        var ingress = new JsonArray([.. output]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);

        // The domain's rules to anything else, then one rule for every path, unless its own rules already send every path there.
        IEnumerable<JsonNode> Write(DomainRoute route)
        {
            written.Add(route.Hostname);
            var old = body.Where(x => SameHost(x, route.Hostname)).ToList();
            var mine = old.Where(x => Mine(x, route)).ToList();
            var app = AppOf(route);
            // Already right: the service, and the down page's marker (and a held-back one's missing Access check) as wanted.
            if (mine.Count > 0 && mine.All(x => SameService(Service(x), route.Service, app) && Fits(x, route)) && mine.Any(x => Path(x) is null))
                return old.Select(x => x.DeepClone()).ToList();
            // It serves every path already: its own rules are only re-pointed, path, settings and all (a path rule's Access
            // included), so a domain that moves to a deploy's temporary container and back comes back the same. Other
            // services' path rules still go ahead of its every-path rule. Only a domain with no every-path rule of its own
            // is written as one, when it's widened or taken over.
            if (mine.FirstOrDefault(x => Path(x) is null) is { } every)
            {
                var at = old.IndexOf(every);
                var ahead = old.Take(at).Where(x => Mine(x, route) || Path(x) is not null)
                    .Concat(old.Skip(at + 1).Where(x => !Mine(x, route) && Path(x) is not null));
                return [.. ahead.Select(x => Mine(x, route) ? Repoint(x, route) : x.DeepClone()), .. old.Skip(at).Where(x => Mine(x, route)).Select(x => Repoint(x, route))];
            }
            var foreign = old.Where(x => !Mine(x, route) && Path(x) is not null).ToList();
            var rule = new JsonObject { ["hostname"] = route.Hostname, ["service"] = route.Service };
            // Settings carry over, from its every-path rule or else from the filtered one being widened (Access included).
            var source = mine.FirstOrDefault(x => Path(x) is null) ?? mine.FirstOrDefault();
            if (source?["originRequest"] is JsonObject origin) rule["originRequest"] = origin.DeepClone();
            Shape(rule, route);
            // To the down page, or back from it: said as that, not as the service it goes to.
            if (route.HostHeader is not null ? mine.All(x => Flips(route, x)) : mine.Any(x => Flips(route, x))) FlipNote(route);
            else if (mine.Count == 0 && old.Count == 0) notes.Add(new DomainNote(route.Hostname, $"Routed {route.Hostname} to {route.Service}"));
            else if (mine.Count == 0) notes.Add(new DomainNote(route.Hostname, $"Pointed {route.Hostname} at {route.Service}, instead of {Service(old.FirstOrDefault(x => Path(x) is null) ?? old[0])}"));
            else if (mine.FirstOrDefault(x => Path(x) is not null) is { } filtered && !mine.Any(x => Path(x) is null))
                notes.Add(new DomainNote(route.Hostname, $"{route.Hostname} now sends every path to the app. Its path filter \"{Path(filtered)}\" let only matching addresses through, so Cloudflare answered 404 for the app's other pages, scripts and sign-in."));
            else notes.Add(new DomainNote(route.Hostname, $"Pointed {route.Hostname} at {route.Service}, instead of {Service(mine[0])}"));
            return [.. foreign.Select(f => f.DeepClone()), rule];
        }

        JsonNode Repoint(JsonObject rule, DomainRoute route)
        {
            var copy = (JsonObject)rule.DeepClone();
            var flips = Flips(route, rule);
            if (!SameService(Service(rule), route.Service, AppOf(route)))
            {
                copy["service"] = route.Service;
                if (!flips) notes.Add(new DomainNote(route.Hostname, $"Pointed {route.Hostname}{(Path(rule) is { } p ? $" (path \"{p}\")" : "")} at {route.Service}, instead of {Service(rule)}"));
            }
            Shape(copy, route);
            if (flips) FlipNote(route);
            return copy;
        }
    }

    /// <summary>
    /// Whether a rule of a domain is as its route wants it, besides its service: the down page's marker when the domain shows
    /// the down page and no marker when it goes to the app (a host header of anyone else's is fine), and no Access check
    /// on one held back (<see cref="DomainRoute.Bare"/>).
    /// </summary>
    private static bool Fits(JsonObject rule, DomainRoute route) =>
        (route.HostHeader is { } wanted ? HostHeaderOf(rule) == wanted : !IsPublicPage(rule))
        && (!route.Bare || (rule["originRequest"] as JsonObject)?["access"] is null);

    /// <summary>
    /// Gives a rule the route's marker, or takes a marker off it, and takes the Access check off one held back; every other
    /// setting of its originRequest stays. A rule that's already right is left exactly as it is. A marker takes the place of
    /// any other host header, so <see cref="DomainService"/> never sends a domain whose rules to its app set one of the
    /// owner's (<see cref="OwnersHostHeader"/>) to the down page, except one held back on it, which loses that rule either way.
    /// </summary>
    private static void Shape(JsonObject rule, DomainRoute route)
    {
        var origin = rule["originRequest"] as JsonObject;
        var removed = false;
        if (route.HostHeader is { } marker)
        {
            if (HostHeaderOf(rule) != marker)
            {
                if (origin is null) rule["originRequest"] = origin = [];
                origin["httpHostHeader"] = marker;
            }
        }
        else if (origin is not null && IsPublicPage(rule))
        {
            origin.Remove("httpHostHeader");
            removed = true;
        }
        if (route.Bare && origin is not null && origin.ContainsKey("access"))
        {
            origin.Remove("access");
            removed = true;
        }
        if (removed && origin is { Count: 0 }) rule.Remove("originRequest");
    }

    // ---- Gitberth's public pages: the down page and the status page ----

    /// <summary>The host header a rule makes cloudflared send (<c>originRequest.httpHostHeader</c>), or null.</summary>
    public static string? HostHeaderOf(JsonObject rule) => rule["originRequest"] is JsonObject origin ? Text(origin, "httpHostHeader") : null;

    /// <summary>
    /// Why a domain's routes can't go through Gitberth's edge, or null when they can: one of its rules asks cloudflared for
    /// what the edge can't carry on to the app. HTTP/2 to it (originRequest.http2Origin, as gRPC needs), or a Host header of
    /// the owner's (the edge would find no server for that name and answer 404). The down page's marker isn't the owner's.
    /// </summary>
    public static string? EdgeBlocker(JsonArray ingress, string hostname)
    {
        foreach (var rule in Rules(ingress).Where(r => SameHost(r, hostname)))
        {
            if (rule["originRequest"] is not JsonObject origin) continue;
            if (origin["http2Origin"] is JsonValue h2 && h2.TryGetValue<bool>(out var on) && on)
                return $"the tunnel's route for {hostname} sends HTTP/2 to the app (http2Origin), which the edge doesn't carry.";
            if (HostHeaderOf(rule) is { Length: > 0 } header && !MarkerHosts.IsMarker(header))
                return $"the tunnel's route for {hostname} sets a Host header of its own ({header}), which the edge can't pass on.";
        }
        return null;
    }

    /// <summary>
    /// Whether a rule sends its visitors to one of Gitberth's public pages: it carries a marker host
    /// (<see cref="MarkerHosts"/>), so whatever it goes to only ever answers with that page. Such a rule serves
    /// nothing of an app, so it never counts as an app's domain served without Cloudflare Access.
    /// </summary>
    public static bool IsPublicPage(JsonObject rule) => MarkerHosts.IsMarker(HostHeaderOf(rule));

    /// <summary>Whether the host has rules that serve something other than Gitberth's public pages.</summary>
    public static bool HasAppRules(JsonArray ingress, string hostname) => Rules(ingress).Any(r => SameHost(r, hostname) && !IsPublicPage(r));

    /// <summary>Whether the tunnel sends the domain to its down page now: it has rules, and its every-path rule carries the down page's marker.</summary>
    public static bool ShowsDownPage(JsonArray ingress, string hostname) =>
        Rules(ingress).Where(r => SameHost(r, hostname)).FirstOrDefault(r => Path(r) is null) is { } decider && IsPublicPage(decider);

    /// <summary>
    /// Where a stopped app's domains would go once it runs again, from its saved web port: its host binding on the host's
    /// network, its name and container port on the shared one. Null when it has no web port the tunnel could reach. Used to
    /// take a domain off the down page while its app doesn't run (its down page was turned off, say), so no marker stays.
    /// </summary>
    public static string? ExpectedService(AppDefinition app, TunnelInfo tunnel)
    {
        if (PortRules.WebOf(app.Ports) is not { } web) return null;
        if (tunnel.HostNetwork)
            return web.Access == Network.PortAccess.Internal || web.HostPort is not int port ? null
                : $"http://{(web.Access == Network.PortAccess.HostOnly ? "127.0.0.1" : Address(web.HostIp))}:{port}";
        return tunnel.OnAppNetwork ? $"http://{app.NetworkName}:{web.ContainerPort}" : null;
    }

    /// <summary>
    /// The Host header someone set on a domain's rules to its app (the ones going to one of <paramref name="services"/>), in
    /// Cloudflare: Gitberth's down page would have to put its marker there instead, and couldn't give it back when the domain
    /// goes back to the app, so such a domain doesn't show the down page. Null when those rules set none, or only carry a
    /// marker.
    /// </summary>
    public static string? OwnersHostHeader(JsonArray ingress, string hostname, AppDefinition app, params string?[] services) =>
        Rules(ingress).Where(r => SameHost(r, hostname) && services.Any(s => SameService(Service(r), s, app)))
            .Select(HostHeaderOf)
            .FirstOrDefault(h => h is not null && !MarkerHosts.IsMarker(h));

    /// <summary>
    /// The ingress with the status page's host name routed: the whole host goes to Gitberth (<paramref name="service"/>)
    /// carrying the status page's marker, so it only ever answers with the status page; never behind Access. Rules of a host
    /// in <paramref name="drop"/> (the status page's host names before) that carry that marker go. With no host or no
    /// service (Gitberth can't be reached from the tunnel), the host's rules stay as they are.
    /// </summary>
    public static IngressPlan PlanStatus(JsonArray current, string? host, string? service, IReadOnlyCollection<string> drop)
    {
        var rules = Rules(current).ToList();
        var notes = new List<DomainNote>();
        bool StatusRule(JsonObject r) => HostHeaderOf(r) == MarkerHosts.Status;
        var output = new List<JsonObject>();
        foreach (var rule in rules)
        {
            if (Host(rule) is { } h && !string.Equals(h, host, StringComparison.OrdinalIgnoreCase) && drop.Contains(h, StringComparer.OrdinalIgnoreCase) && StatusRule(rule))
            {
                notes.Add(new DomainNote(h.ToLowerInvariant(), $"Removed the route the status page took through {h}"));
                continue;
            }
            output.Add(rule);
        }
        if (host is not null && service is not null)
        {
            var wanted = new JsonObject
            {
                ["hostname"] = host, ["service"] = service,
                ["originRequest"] = new JsonObject { ["httpHostHeader"] = MarkerHosts.Status },
            };
            var own = output.Where(r => SameHost(r, host)).ToList();
            var right = own is [var only] && JsonNode.DeepEquals(only, wanted) && !ShadowedByWildcard(output, host)
                && output.TakeWhile(r => Host(r) is null && !IsCatchAll(r)).Count() <= output.IndexOf(only);
            if (!right)
            {
                // Gitberth's own rules for it go; the status page's rule goes right after the rules for every host, ahead of
                // any wildcard and of anything someone else put on the host since (the whole host is the status page's).
                output.RemoveAll(r => SameHost(r, host) && (StatusRule(r) || SameService(Service(r), service)));
                var at = output.TakeWhile(r => Host(r) is null && !IsCatchAll(r)).Count();
                output.Insert(at, wanted);
                notes.Add(new DomainNote(host, $"Routed https://{host} to Gitberth's status page"));
            }
        }
        if (output.Count == 0 || !IsCatchAll(output[^1])) output.Add(new JsonObject { ["service"] = NotFoundService });
        var ingress = new JsonArray([.. output.Select(r => (JsonNode?)r.DeepClone())]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    /// <summary>
    /// The guest passes' routes: for each pass alive, one rule for its address (3fa94c21.example.net) to Gitberth, with the
    /// pass's marker host (<see cref="MarkerHosts.Guest"/>), so Gitberth knows which pass it is and a visitor can't choose
    /// it. They go right after the rules without a host name, ahead of every other host's and of every wildcard, so the
    /// sites' catch-all never takes one. Gitberth's rules for passes that ended (a guest marker for another pass) go; with no
    /// <paramref name="service"/> (cloudflared can't reach Gitberth), every guest rule goes, as none would work.
    /// </summary>
    public static IngressPlan PlanGuests(JsonArray current, IReadOnlyList<(string Host, string Marker)> guests, string? service)
    {
        var rules = Rules(current).ToList();
        var notes = new List<DomainNote>();
        var wanted = service is null ? [] : guests.Select(g => new JsonObject
        {
            ["hostname"] = g.Host, ["service"] = service, ["originRequest"] = new JsonObject { ["httpHostHeader"] = g.Marker },
        }).ToList();
        var output = new List<JsonObject>();
        foreach (var rule in rules)
        {
            if (MarkerHosts.Parse(HostHeaderOf(rule)) is { Kind: MarkerKind.Guest } && !wanted.Any(w => JsonNode.DeepEquals(w, rule)))
            {
                if (Host(rule) is { } gone && !guests.Any(g => SameHost(rule, g.Host)))
                    notes.Add(new DomainNote(gone.ToLowerInvariant(), $"Removed the route of the guest pass at {gone}: it ended"));
                continue;
            }
            output.Add(rule);
        }
        var at = output.TakeWhile(r => Host(r) is null && !IsCatchAll(r)).Count();
        foreach (var rule in wanted.Where(w => !output.Any(r => JsonNode.DeepEquals(r, w))))
        {
            output.Insert(at, rule);
            notes.Add(new DomainNote((string)rule["hostname"]!, $"Routed https://{rule["hostname"]} to Gitberth, for a guest pass"));
        }
        if (output.Count == 0 || !IsCatchAll(output[^1])) output.Add(new JsonObject { ["service"] = NotFoundService });
        var ingress = new JsonArray([.. output.Select(r => (JsonNode?)r.DeepClone())]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    /// <summary>The sites' catch-all route for one domain's wildcard, as <see cref="PlanSites(JsonArray, IReadOnlyList{string}, string?, IReadOnlyCollection{string?})"/>.</summary>
    public static IngressPlan PlanSites(JsonArray current, string? wildcard, string? service, IReadOnlyCollection<string?> earlier) =>
        PlanSites(current, wildcard is null ? [] : [wildcard], service, earlier);

    /// <summary>
    /// The sites' catch-all routes: one rule for each of <paramref name="wildcards"/> (*.example.net), in their order, to
    /// Gitberth's edge, after every other rule but the last catch-all, so a name with a rule of its own (an app's domain,
    /// the status page) still goes there. Gitberth's earlier rules for them (to the edge somewhere else, in
    /// <paramref name="earlier"/>) are re-pointed; a rule of anyone else's for one stays as it is, and the sites' route goes
    /// after it, with a note. With no wildcard or no service (the edge doesn't run), the rules stay as they are.
    /// </summary>
    public static IngressPlan PlanSites(JsonArray current, IReadOnlyList<string> wildcards, string? service, IReadOnlyCollection<string?> earlier)
    {
        var rules = Rules(current).ToList();
        var notes = new List<DomainNote>();
        if (wildcards.Count == 0 || service is null)
        {
            var same = new JsonArray([.. rules.Select(r => (JsonNode?)r.DeepClone())]);
            return new IngressPlan(same, false, notes);
        }
        var catchAll = rules.Count > 0 && IsCatchAll(rules[^1]) ? rules[^1] : null;
        var body = rules.Where(r => r != catchAll).ToList();
        bool OursFor(JsonObject r, string wildcard) => SameHost(r, wildcard) && Path(r) is null
            && (SameService(Service(r), service) || earlier.Any(e => SameService(Service(r), e)));
        bool Ours(JsonObject r) => wildcards.Any(w => OursFor(r, w));
        var wanted = wildcards.Select(w => new JsonObject { ["hostname"] = w, ["service"] = service }).ToList();
        foreach (var wildcard in wildcards)
            if (body.FirstOrDefault(r => SameHost(r, wildcard) && !OursFor(r, wildcard)) is { } foreign)
                notes.Add(new DomainNote(wildcard, $"The tunnel has a rule of its own for {wildcard} (to {Service(foreign)}), which comes first: remove it in Cloudflare so the sites get their visitors.", Problem: true));
        var right = body.Count >= wanted.Count && body.Count(Ours) == wanted.Count
            && wanted.Select((w, n) => JsonNode.DeepEquals(body[body.Count - wanted.Count + n], w)).All(same => same);
        if (!right)
        {
            foreach (var (wildcard, rule) in wildcards.Zip(wanted))
            {
                // Said of a domain whose own rule changes; one that only moves along for another's says nothing.
                if (body.Any(r => JsonNode.DeepEquals(r, rule))) continue;
                var had = body.Any(r => OursFor(r, wildcard));
                notes.Add(new DomainNote(wildcard, had ? $"Pointed {wildcard} at Gitberth's edge ({service}) again" : $"Routed {wildcard} to Gitberth's edge, for the sites"));
            }
            body.RemoveAll(Ours);
            body.AddRange(wanted);
        }
        var output = new List<JsonNode?>(body.Select(r => (JsonNode?)r.DeepClone()));
        output.Add(catchAll?.DeepClone() ?? new JsonObject { ["service"] = NotFoundService });
        var ingress = new JsonArray([.. output]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    /// <summary>
    /// An earlier sites domain's catch-all routes gone: the rules for each of <paramref name="wildcards"/> that go to
    /// Gitberth's edge (anyone else's stay).
    /// </summary>
    public static IngressPlan DropSites(JsonArray current, IReadOnlyCollection<string> wildcards, IReadOnlyCollection<string?> edge)
    {
        var notes = new List<DomainNote>();
        var output = new List<JsonNode?>();
        foreach (var rule in Rules(current))
        {
            if (Host(rule) is { } host && wildcards.Contains(host, StringComparer.OrdinalIgnoreCase) && edge.Any(e => SameService(Service(rule), e)))
            {
                notes.Add(new DomainNote(host.ToLowerInvariant(), $"Removed the tunnel's route for {host}: the sites aren't under it any more"));
                continue;
            }
            output.Add(rule.DeepClone());
        }
        var ingress = new JsonArray([.. output]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    /// <summary>Whether the tunnel has a rule for the wildcard that isn't Gitberth's (to somewhere other than its edge).</summary>
    public static string? ForeignWildcard(JsonArray ingress, string wildcard, IReadOnlyCollection<string?> edge) =>
        Rules(ingress).FirstOrDefault(r => SameHost(r, wildcard) && !edge.Any(e => SameService(Service(r), e))) is { } rule
            ? Service(rule) ?? "somewhere else"
            : null;

    /// <summary>
    /// Whether a domain's rules send it to the app, and what would fix it when they don't. Rules are read in the tunnel's
    /// order: the first one with no path decides where everything outside the path rules above it goes.
    /// </summary>
    /// <param name="newVersion">The app's domains go to a deploy's new version for now (see <see cref="Describe"/>).</param>
    public static (bool Ok, string Summary, DomainFix Fix) RouteState(JsonArray ingress, string hostname, AppDefinition app, string service, string? previous, bool keepPaths,
        bool newVersion = false)
    {
        var all = Rules(ingress).ToList();
        if (ShadowedByWildcard(all, hostname))
            return (false, "A wildcard rule above it in the tunnel catches its traffic first.", keepPaths ? DomainFix.None : DomainFix.Sync);
        var rules = all.Where(r => SameHost(r, hostname)).ToList();
        // One kept on its path filters whose rules were deleted in Cloudflare only comes back for every path, when asked.
        if (rules.Count == 0) return (false, "The tunnel has no route for it yet.", keepPaths ? DomainFix.ServeAllPaths : DomainFix.Sync);
        bool Current(JsonObject r) => SameService(Service(r), service, app);
        bool Before(JsonObject r) => SameService(Service(r), previous, app);
        if (rules.Any(r => !Current(r) && Before(r)))
            return (false, $"The tunnel still sends it to {previous}, where the app was before.", DomainFix.Sync);
        var decider = rules.FirstOrDefault(r => Path(r) is null);
        if (decider is not null && Current(decider)) return (true, Describe(app, service, newVersion), DomainFix.None);
        // Widening always takes a click, whether Gitberth took it over that way or someone narrowed it in Cloudflare since.
        if (decider is null && rules.FirstOrDefault(r => Current(r)) is { } filtered)
            return (false, $"Only addresses matching \"{Path(filtered)}\" reach the app, so Cloudflare answers 404 for its other pages, scripts and sign-in.", DomainFix.ServeAllPaths);
        var other = decider ?? rules[0];
        return (false, $"The tunnel sends it to {Service(other)}, not to this app at {service}.", keepPaths ? DomainFix.None : DomainFix.Sync);
    }

    /// <summary>
    /// Whether a domain Gitberth routes for every path has been narrowed in Cloudflare's dashboard: its rules to the app all
    /// carry path filters now. Gitberth keeps it that way rather than widening it again without asking.
    /// </summary>
    public static bool Narrowed(JsonArray ingress, string hostname, AppDefinition app, string service, string? previous)
    {
        var mine = Rules(ingress).Where(r => SameHost(r, hostname) && (SameService(Service(r), service, app) || SameService(Service(r), previous, app))).ToList();
        return mine.Count > 0 && mine.All(r => Path(r) is not null);
    }

    /// <summary>Whether the tunnel still has any rule for the host name.</summary>
    public static bool HasRules(JsonArray ingress, string hostname) => Rules(ingress).Any(r => SameHost(r, hostname));

    /// <summary>The host ports on this machine that any rule goes to.</summary>
    public static HashSet<int> HostPorts(JsonArray ingress) => Rules(ingress).Select(r => HostPortOf(Service(r))).OfType<int>().ToHashSet();

    /// <summary>
    /// The service text the tunnel actually has for the domain's rule to the app (it may name the container where Gitberth
    /// would use the app's name). Remembering that exact text lets a later removal find the rule after the app is gone.
    /// </summary>
    public static string? ServiceOf(JsonArray ingress, string hostname, string service, AppDefinition app) =>
        Rules(ingress).Where(r => SameHost(r, hostname)).Select(Service).FirstOrDefault(s => SameService(s, service, app));

    /// <summary>The host port a service on this machine uses (http://localhost:3001 gives 3001); null for one that names an app.</summary>
    public static int? HostPortOf(string? service) =>
        Uri.TryCreate(service, UriKind.Absolute, out var uri) && uri.Port > 0
        && (IsLoopback(uri.Host.Trim('[', ']')) || uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            ? uri.Port
            : null;

    // ---- GitHub's and GitLab's webhooks and deploy hooks: three paths of one host name go to Gitberth itself ----

    /// <summary>
    /// The path rule the Git hosts' webhook deliveries and deploy hooks' calls take to Gitberth: exactly /hooks/github,
    /// /hooks/gitlab or /hooks/bitbucket, /hooks/gitea/ and a Forgejo or Gitea host's own short name, /hooks/git/, a plain Git
    /// server's own short name and its key, or /hooks/deploy/ and a token, nothing else.
    /// </summary>
    public const string WebhookPath = "^/hooks/(github|gitlab|bitbucket|gitea/[a-z0-9]{6,32}|git/[a-z0-9]{6,32}/[A-Za-z0-9_-]{20,100}|deploy/[A-Za-z0-9_-]{20,100})$";

    /// <summary>
    /// The rule Gitberth wrote before plain Git servers' webhooks (1.11): GitHub's, GitLab's, Bitbucket's, Forgejo's and
    /// Gitea's, and deploy hooks'. Gitberth's own too, and rewritten to <see cref="WebhookPath"/> where it stands.
    /// </summary>
    public const string GiteaWebhookPath = "^/hooks/(github|gitlab|bitbucket|gitea/[a-z0-9]{6,32}|deploy/[A-Za-z0-9_-]{20,100})$";

    /// <summary>
    /// The rule Gitberth wrote before Forgejo, Gitea and Bitbucket (1.4 to 1.10): GitHub's, GitLab's and deploy hooks'.
    /// Gitberth's own too, and rewritten to <see cref="WebhookPath"/> where it stands.
    /// </summary>
    public const string GitLabWebhookPath = "^/hooks/(github|gitlab|deploy/[A-Za-z0-9_-]{20,100})$";

    /// <summary>
    /// The rule Gitberth wrote before deploy hooks (1.1): /hooks/github alone. It's still Gitberth's own wherever the webhook's
    /// rules are, and is rewritten to <see cref="WebhookPath"/> where it stands.
    /// </summary>
    public const string OldWebhookPath = "^/hooks/github$";

    /// <summary>
    /// The rule Gitberth wrote before GitLab (1.2 and 1.3): /hooks/github and deploy hooks. Gitberth's own too, and rewritten
    /// to <see cref="WebhookPath"/> where it stands, so /hooks/gitlab gets through as well.
    /// </summary>
    public const string DeployHooksWebhookPath = "^/hooks/(github|deploy/[A-Za-z0-9_-]{20,100})$";

    /// <summary>The webhook's rules Gitberth wrote before this one: each is its own, and is brought up to <see cref="WebhookPath"/> where it stands.</summary>
    private static readonly string[] EarlierWebhookPaths = [OldWebhookPath, DeployHooksWebhookPath, GitLabWebhookPath, GiteaWebhookPath];

    /// <summary>What the tunnel answers for every other address of the webhook's host name.</summary>
    public const string NotFoundService = "http_status:404";

    /// <summary>
    /// The ingress with GitHub's and GitLab's webhooks and deploy hooks routed: on <paramref name="host"/> only the paths
    /// /hooks/github, /hooks/gitlab and /hooks/deploy/&lt;token&gt; go to Gitberth (<paramref name="service"/>), and every other
    /// path gets a 404 of its own (unless someone else has rules on that host, which then stay theirs). Never behind Access:
    /// the rule has no originRequest. The rules from before deploy hooks (<see cref="OldWebhookPath"/>) and before GitLab
    /// (<see cref="DeployHooksWebhookPath"/>) are Gitberth's: each gets the new path where it stands, and is never left
    /// behind or written twice. On the hosts in <paramref name="drop"/> (being removed)
    /// only the webhook's own rules go: its path rule when it goes to Gitberth, and on a host that was the webhook's
    /// (<paramref name="earlier"/>, or with that path rule) its path rule and the 404 for the rest. Anyone else's rules there
    /// stay, on the same path or not. With no service (Gitberth can't be reached from the tunnel) the host's rules stay as
    /// they are.
    /// </summary>
    /// <param name="earlier">The host names the webhook had before (<see cref="SettingKeys.GitHubWebhookHostsBefore"/>).</param>
    public static IngressPlan PlanWebhook(JsonArray current, string? host, string? service, IReadOnlyCollection<string> drop, IReadOnlyCollection<string>? earlier = null)
    {
        var rules = Rules(current).ToList();
        var notes = new List<DomainNote>();
        var output = new List<JsonObject>();
        var leaving = drop.Where(d => !string.Equals(d, host, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hooks = new HashSet<string>(earlier ?? [], StringComparer.OrdinalIgnoreCase);
        bool ToGitberth(JsonObject rule, string h) => IsWebhookRule(rule, h) && SameService(Service(rule), service);
        bool WasWebhooks(string h) => hooks.Contains(h) || rules.Any(r => ToGitberth(r, h));
        bool Webhooks(JsonObject rule, string h) =>
            (IsWebhookRule(rule, h) && (hooks.Contains(h) || ToGitberth(rule, h))) || (IsNotFoundRule(rule, h) && WasWebhooks(h));
        var gone = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (Host(rule) is { } h && leaving.Contains(h) && Webhooks(rule, h))
            {
                gone.Add(h.ToLowerInvariant());
                continue;
            }
            output.Add(rule);
        }
        foreach (var h in gone) notes.Add(new DomainNote(h, $"Removed the route GitHub's webhook and deploy hooks took through {h}"));

        if (host is not null && service is not null)
        {
            var own = output.Where(r => SameHost(r, host)).ToList();
            var foreign = own.Where(r => !IsWebhookRule(r, host) && !IsNotFoundRule(r, host)).ToList();
            var wanted = new List<JsonObject> { new() { ["hostname"] = host, ["path"] = WebhookPath, ["service"] = service } };
            if (foreign.Count == 0) wanted.Add(new JsonObject { ["hostname"] = host, ["service"] = NotFoundService });
            var mine = own.Except(foreign).ToList();
            // A rule from before deploy hooks or before GitLab, with today's path: when that's all that differs, it's rewritten
            // where it stands, and the note says which paths it takes now.
            var earlierPath = mine.Select(Path).FirstOrDefault(p => p is not null && EarlierWebhookPaths.Contains(p));
            var upgraded = mine.Select(r => Path(r) is { } p && EarlierWebhookPaths.Contains(p) ? WithPath(r, WebhookPath) : r).ToList();
            var inPlace = upgraded.Count == wanted.Count && upgraded.Zip(wanted).All(p => JsonNode.DeepEquals(Bare(p.First), p.Second))
                && output.IndexOf(mine[0]) + mine.Count - 1 == output.IndexOf(mine[^1]) && !ShadowedByWildcard(output, host);
            if (inPlace)
            {
                var rewritten = false;
                for (var i = 0; i < mine.Count; i++)
                {
                    if (ReferenceEquals(mine[i], upgraded[i])) continue;
                    output[output.IndexOf(mine[i])] = upgraded[i];
                    rewritten = true;
                }
                if (rewritten)
                    notes.Add(new DomainNote(host, earlierPath switch
                    {
                        OldWebhookPath => $"https://{host}{DeployHookPathText}, {GitLabWebhookPathText}, {GiteaWebhookPathText}, {BitbucketWebhookPathText} and {PlainWebhookPathText} go to Gitberth now too, for deploy hooks and the other Git hosts' webhooks",
                        DeployHooksWebhookPath => $"https://{host}{GitLabWebhookPathText}, {GiteaWebhookPathText}, {BitbucketWebhookPathText} and {PlainWebhookPathText} go to Gitberth now too, for the other Git hosts' webhooks",
                        GitLabWebhookPath => $"https://{host}{GiteaWebhookPathText}, {BitbucketWebhookPathText} and {PlainWebhookPathText} go to Gitberth now too, for Forgejo's, Gitea's, Bitbucket's and Git servers' webhooks",
                        _ => $"https://{host}{PlainWebhookPathText} goes to Gitberth now too, for Git servers' webhooks",
                    }));
            }
            else
            {
                output.RemoveAll(mine.Contains);
                // Right after the rules for every host, like a new domain: ahead of any wildcard that would catch it.
                var at = output.TakeWhile(r => Host(r) is null && !IsCatchAll(r)).Count();
                output.InsertRange(at, wanted);
                notes.Add(new DomainNote(host,
                    $"Routed https://{host}{GitHubWebhookPathText}, {GitLabWebhookPathText}, {GiteaWebhookPathText}, {BitbucketWebhookPathText}, {PlainWebhookPathText} and {DeployHookPathText} to Gitberth, for the Git hosts' webhooks and deploy hooks"));
            }
        }
        if (output.Count == 0 || !IsCatchAll(output[^1])) output.Add(new JsonObject { ["service"] = NotFoundService });
        var ingress = new JsonArray([.. output.Select(r => (JsonNode?)r.DeepClone())]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    private const string GitHubWebhookPathText = "/hooks/github";

    private const string GitLabWebhookPathText = "/hooks/gitlab";

    private const string GiteaWebhookPathText = "/hooks/gitea/…";

    private const string BitbucketWebhookPathText = "/hooks/bitbucket";

    private const string PlainWebhookPathText = "/hooks/git/…";

    private const string DeployHookPathText = "/hooks/deploy/…";

    // The webhook's path rule on the host, as Gitberth writes it now or wrote it before deploy hooks, GitLab, the other Git
    // hosts or Git servers' webhooks.
    private static bool IsWebhookRule(JsonObject rule, string host) =>
        SameHost(rule, host) && Path(rule) is WebhookPath or OldWebhookPath or DeployHooksWebhookPath or GitLabWebhookPath or GiteaWebhookPath;

    private static bool IsNotFoundRule(JsonObject rule, string host) => SameHost(rule, host) && Path(rule) is null && Service(rule) == NotFoundService;

    private static JsonObject WithPath(JsonObject rule, string path)
    {
        var copy = (JsonObject)rule.DeepClone();
        copy["path"] = path;
        return copy;
    }

    // A rule as Gitberth writes it: Cloudflare may give one back with an empty originRequest, which says nothing more.
    private static JsonObject Bare(JsonObject rule)
    {
        if (rule["originRequest"] is not JsonObject { Count: 0 }) return rule;
        var copy = (JsonObject)rule.DeepClone();
        copy.Remove("originRequest");
        return copy;
    }

    /// <summary>Whether the host has rules that aren't the webhook's: then it's someone else's, and can't be the webhook's host.</summary>
    public static bool UsedByOthers(JsonArray ingress, string host) =>
        Rules(ingress).Any(r => SameHost(r, host) && !IsWebhookRule(r, host) && !IsNotFoundRule(r, host));

    // ---- Cloudflare Access on a domain's rules ----

    /// <summary>What a rule's originRequest.access holds for cloudflared to check the visitor's Access sign-in.</summary>
    public static JsonObject AccessBlock(string teamName, string aud) => new()
    {
        ["required"] = true,
        ["teamName"] = teamName,
        ["audTag"] = new JsonArray(aud),
    };

    /// <summary>A protected domain: the access block its rules get, and the services that make a rule for it Gitberth's.</summary>
    public sealed record Protection(JsonObject Access, IReadOnlyList<string> Services);

    /// <summary>
    /// The ingress with every protected domain's own rules (the ones going to the app's service, now or before) carrying
    /// its access block, and the access blocks of Gitberth's removed Access applications (by audience tag) taken off any
    /// rule. Everything else about each rule stays.
    /// </summary>
    public static IngressPlan ApplyAccess(JsonArray current, IReadOnlyDictionary<string, Protection> protect, IReadOnlySet<string> stripAuds, IReadOnlyCollection<AppDefinition> apps)
    {
        var notes = new List<DomainNote>();
        var output = new List<JsonNode?>();
        foreach (var rule in Rules(current))
        {
            var copy = (JsonObject)rule.DeepClone();
            var host = Host(rule);
            if (host is not null && protect.TryGetValue(host, out var p) && p.Services.Any(s => apps.Any(a => SameService(Service(rule), s, a)) || SameService(Service(rule), s)))
            {
                var origin = copy["originRequest"] as JsonObject ?? [];
                if (!JsonNode.DeepEquals(origin["access"], p.Access))
                {
                    origin["access"] = p.Access.DeepClone();
                    copy["originRequest"] = origin.DeepClone();
                    if (!notes.Any(n => n.Hostname == host.ToLowerInvariant()))
                        notes.Add(new DomainNote(host.ToLowerInvariant(), $"{host} is behind Cloudflare Access now: visitors sign in first"));
                }
            }
            else if (copy["originRequest"] is JsonObject origin && origin["access"] is JsonObject access && AudsOf(access).Any(stripAuds.Contains))
            {
                origin.Remove("access");
                if (origin.Count == 0) copy.Remove("originRequest");
                if (host is not null && !notes.Any(n => n.Hostname == host.ToLowerInvariant()))
                    notes.Add(new DomainNote(host.ToLowerInvariant(), $"{host} isn't behind Cloudflare Access any more"));
            }
            output.Add(copy);
        }
        var ingress = new JsonArray([.. output]);
        return new IngressPlan(ingress, !JsonNode.DeepEquals(current, ingress), notes);
    }

    /// <summary>Whether every rule for the host makes cloudflared check an Access sign-in.</summary>
    public static bool BehindAccess(JsonArray ingress, string hostname)
    {
        var rules = Rules(ingress).Where(r => SameHost(r, hostname)).ToList();
        return rules.Count > 0 && rules.All(ChecksSignIn);
    }

    /// <summary>
    /// Whether the tunnel serves the host to anyone without a Cloudflare Access sign-in: a rule for it that skips Access and
    /// isn't one of Gitberth's public pages (<see cref="IsPublicPage"/>), which reveal nothing of the app.
    /// </summary>
    public static bool ServesWithoutAccess(JsonArray ingress, string hostname) =>
        Rules(ingress).Any(r => SameHost(r, hostname) && !IsPublicPage(r) && !ChecksSignIn(r));

    /// <summary>
    /// Whether a rule for the host that skips Cloudflare Access goes to one of these services: the app's, where Gitberth
    /// sends the domain now or sent it before. Such a rule is Gitberth's, so a sync puts it behind Access; one going
    /// anywhere else is someone else's, and no sync changes it. A rule to one of Gitberth's public pages doesn't count.
    /// </summary>
    public static bool OpenTo(JsonArray ingress, string hostname, AppDefinition app, params string?[] services) =>
        Rules(ingress).Any(r => SameHost(r, hostname) && !IsPublicPage(r) && !ChecksSignIn(r) && services.Any(s => SameService(Service(r), s, app)));

    // Whether the rule makes cloudflared check an Access sign-in.
    private static bool ChecksSignIn(JsonObject rule) =>
        rule["originRequest"] is JsonObject o && o["access"] is JsonObject a && a["required"] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    /// <summary>The audience tags an access block checks for.</summary>
    public static IEnumerable<string> AudsOf(JsonObject access) =>
        (access["audTag"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var aud) ? aud : null).OfType<string>();

    /// <summary>The audience tags of the Access checks on each host's rules, by host name.</summary>
    public static Dictionary<string, HashSet<string>> AccessChecks(JsonArray ingress)
    {
        var found = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Rules(ingress))
        {
            if (Host(rule) is not { } host || rule["originRequest"] is not JsonObject origin || origin["access"] is not JsonObject access) continue;
            if (!found.TryGetValue(host, out var auds)) found[host] = auds = new HashSet<string>(StringComparer.Ordinal);
            auds.UnionWith(AudsOf(access));
        }
        return found;
    }

    /// <summary>Whether a wildcard rule (*.example.com) covering the host comes before the host's own first rule.</summary>
    private static bool ShadowedByWildcard(List<JsonObject> rules, string hostname)
    {
        foreach (var rule in rules)
        {
            if (SameHost(rule, hostname)) return false;
            if (Text(rule, "hostname") is { } h && h.StartsWith("*.", StringComparison.Ordinal)
                && hostname.EndsWith(h[1..], StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsCatchAll(JsonObject rule) => Host(rule) is null && Path(rule) is null;

    private static bool IsLoopback(string host) => host is "localhost" or "127.0.0.1" or "::1";

    private static string Address(string? hostIp) =>
        string.IsNullOrWhiteSpace(hostIp) || hostIp is "0.0.0.0" or "::" ? "localhost" : hostIp.Contains(':') ? $"[{hostIp}]" : hostIp;

    private static IEnumerable<JsonObject> Rules(JsonArray ingress) => ingress.OfType<JsonObject>();

    private static bool SameHost(JsonObject rule, string hostname) => string.Equals(Host(rule), hostname, StringComparison.OrdinalIgnoreCase);

    // "*" alone matches every host, so it counts as no host name.
    private static string? Host(JsonObject rule) => Text(rule, "hostname") is { Length: > 0 } h && h != "*" ? h : null;

    private static string? Path(JsonObject rule) => Text(rule, "path") is { Length: > 0 } p ? p : null;

    private static string? Service(JsonObject rule) => Text(rule, "service");

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>Domain names as people type them: a URL or a bare name, any case.</summary>
public static partial class DomainNames
{
    /// <summary>The lowercase host name in what was typed (https://App.Example.com/path works too), or null.</summary>
    public static string? Normalize(string? input)
    {
        var s = input?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns
            ? uri.IdnHost.TrimEnd('.').ToLowerInvariant()
            : null;
    }

    /// <summary>Why a host name can't be routed, or null when it can.</summary>
    public static string? Problem(string? hostname) =>
        hostname is null ? "Enter a domain, like app.example.com."
        : !HostName().IsMatch(hostname) ? $"\"{hostname}\" isn't a domain Gitberth can route. Use a name like app.example.com."
        : null;

    /// <summary>
    /// Cloudflare's free certificate covers a zone and one level below it (example.com, *.example.com). A name further
    /// down, like a.b.example.com, needs Total TLS or an advanced certificate before browsers accept it.
    /// </summary>
    public static string? CertificateWarning(string hostname, string zone) =>
        hostname.EndsWith("." + zone, StringComparison.Ordinal) && hostname[..^(zone.Length + 1)].Contains('.')
            ? $"Cloudflare's free certificate covers {zone} and *.{zone} only, so {hostname} needs Total TLS or an advanced certificate in Cloudflare."
            : null;

    [GeneratedRegex(@"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex HostName();
}
