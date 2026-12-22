using System.Globalization;
using System.Text;

namespace Gitberth.Detection;

/// <summary>A site Gitberth's edge serves: a host name, and either a redirect of the whole host or an app with its rules.</summary>
/// <param name="RedirectTo">The host this one answers 308 to, on https with the path and query kept; null for an app.</param>
/// <param name="Upstream">Where the app is, as the edge reaches it: http://name:port.</param>
/// <param name="AppId">
/// The app it's for, written into its access log lines (set in its server block, never taken from the request); with
/// <paramref name="Logged"/> off, or none, the site logs nothing.
/// </param>
/// <param name="Logged">Its requests are written to the edge's access log (stdout), for the app's analytics.</param>
/// <param name="Guard">
/// The password that guards it (a12 for app 12's, <see cref="Protection.ProtectionCookie.AppGuard"/>): a visitor gets past
/// Gitberth's check first (<see cref="NginxRouting.GateServer"/>); null for none.
/// </param>
/// <param name="Rollout">
/// A rolling release under way for the app: its visitors are split between <paramref name="Upstream"/> (the running version)
/// and the new one (<see cref="EdgeRollout"/>); null for none.
/// </param>
public sealed record EdgeSite(string Host, string? RedirectTo, string? Upstream = null, RoutingRules? Rules = null, int? AppId = null, bool Logged = false,
    string? Guard = null, EdgeRollout? Rollout = null);

/// <summary>
/// A rolling release at the edge (<see cref="Deploy.RolloutState"/>): the new version, where the edge reaches it
/// (http://name:port), the share of visitors it gets (1 to 99), and the deploy it's for, which each request's log line names
/// with the version that answered it ("n:57", "o:57"), so each version's answers are counted apart.
/// </summary>
public sealed record EdgeRollout(string Candidate, int Percent, int DeploymentId);

/// <summary>Password protection at the edge: where it reaches Gitberth (its container's name and port on Gitberth's network), and the key its checks carry.</summary>
public sealed record EdgeGuard(string Gitberth, string Key);

/// <summary>
/// The other site a rewrite proxies to, as nginx reaches it (the edge, and a static site's own): its scheme, host (lower
/// case, IDNA's) and port, at the addresses Gitberth checked (<see cref="Domains.RewriteTargets"/>) through an upstream of
/// its own (<see cref="Upstream"/>), with its own Host and TLS name.
/// </summary>
public sealed record ProxyTarget(string Scheme, string Host, int Port)
{
    /// <summary>Its upstream: a name no DNS answers, so nginx looks nothing up.</summary>
    public string Upstream => "gbpx-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Url)))[..12];

    /// <summary>It as one word, https://api.example.com:443: in the image's label and the site's upstreams file.</summary>
    public string Url => $"{Scheme}://{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>One from its <see cref="Url"/>; null when the text isn't one (another scheme, no port, a path, a user).</summary>
    public static ProxyTarget? Parse(string? text)
    {
        if (text is null) return null;
        var scheme = text.StartsWith("https://", StringComparison.Ordinal) ? "https" : text.StartsWith("http://", StringComparison.Ordinal) ? "http" : null;
        if (scheme is null) return null;
        var rest = text[(scheme.Length + 3)..];
        var colon = rest.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(rest[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) return null;
        var host = rest[..colon];
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || host != host.ToLowerInvariant() || host.EndsWith('.')) return null;
        var target = new ProxyTarget(scheme, host, port);
        return target.Url == text ? target : null;
    }

    /// <summary>Its Host header: the host, with the port when it isn't the scheme's own.</summary>
    public string HostHeader => Port == (Scheme == "https" ? 443 : 80) ? Host : $"{Host}:{Port}";
}

/// <summary>
/// vercel.json's routing (<see cref="RoutingRules"/>) as nginx configuration: a static site's own default.conf, written into
/// its image at build time, and the configuration of Gitberth's edge, which applies an app's rules on its domains. Every
/// condition is a server-level if/set chain matched against the request's own path (from $request_uri, which an internal
/// redirect never changes, so the chain gives the same answer however often nginx runs it), and every group is named after
/// a variable of its own (no regex location, no $1), so a later match can't change an earlier one's. The order is Vercel's:
/// cleanUrls and trailingSlash redirects, then header values, then redirects (the first match answers), then the files (or,
/// at the edge, the app), then what applies once they have nothing at the address (the first match), then error pages.
/// </summary>
public static class NginxRouting
{
    /// <summary>The first line of the routing Gitberth writes into a site's nginx: a custom Dockerfile with it applies vercel.json itself.</summary>
    public const string Marker = "# Routing from vercel.json, written by Gitberth.";

    /// <summary>Where the site's own files are, in the official nginx image.</summary>
    private const string Root = "/usr/share/nginx/html";

    /// <summary>
    /// Docker's DNS on a user-defined network (its embedded DNS, in every container): how proxied rewrites and the edge find
    /// their hosts, at request time. Where the engine has none (Podman), the edge is given its network's own DNS instead.
    /// </summary>
    public const string DockerDns = "127.0.0.11";

    /// <summary>nginx's resolver line for a DNS server's address (an IPv6 one in brackets).</summary>
    private static string Resolver(string dns) => $"resolver {(dns.Contains(':') && !dns.StartsWith('[') ? $"[{dns}]" : dns)} ipv6=off valid=5s;";

    /// <summary>
    /// A static site's upstreams for the other sites its rewrites proxy to (<see cref="ProxiesConfig"/>), at the addresses
    /// Gitberth checked: the ones its deploy found, built into the image (<see cref="WithProxies"/>; each one down in a
    /// Dockerfile as Gitberth writes it), and on this host written again in its container as it starts and when they change
    /// (<see cref="Domains.StaticProxies"/>).
    /// </summary>
    public const string ProxiesFile = "/etc/nginx/conf.d/gitberth-proxies.conf";

    /// <summary>
    /// How the paths cleanUrls and trailingSlash redirect start, in nginx's quotes (\\ is one \): a / that isn't followed by
    /// another / or a \. To a browser, //evil.example/ and /\evil.example/ are another site, so a redirect to what follows the
    /// first / would send the visitor there. Vercel's own (?:[^/]+/)*[^/]+ never starts with a / either.
    /// </summary>
    private const string PathStart = "^/(?![/\\\\\\\\])";

    /// <summary>
    /// The codes nginx returns to itself to answer with a rule's own status (error_page code =status), from 599 down: the
    /// edge's 404 page, then one for each status rewrites answer with. A visitor never gets one.
    /// </summary>
    private const int InnerCode = 599;

    /// <summary>A static or single-page site's whole default.conf, with its routing.</summary>
    /// <param name="spaFallback">Addresses that are neither files nor rewritten get index.html (client-side routing), as without routing.</param>
    /// <param name="functions">
    /// The site's api/ functions: their addresses go to the functions server in its container, as files do, so the redirects
    /// and header values come first and the rewrites after, as on Vercel (<see cref="FunctionsLocation"/>).
    /// </param>
    public static string StaticConfig(RoutingRules rules, bool spaFallback, FunctionSet? functions = null)
    {
        // Its rewrites' upstreams are in their own file (ProxiesFile), which Gitberth writes again in its container.
        var w = new Writer { UpstreamsApart = true };
        var body = new StringBuilder();
        const string i = "    ";
        body.Append(i).Append("listen 80;\n");
        body.Append(i).Append("root ").Append(Root).Append(";\n");
        body.Append(i).Append("index index.html;\n");
        Common(body, i);
        if (rules.Images is { } images) ImageLocation(body, i, images, edge: false);
        var site = w.Rules(body, i, rules, site: 0, edge: false);
        var fallback = spaFallback ? "rewrite ^ /index.html last;" : "return 404;";
        if (rules.TrailingSlash == true)
        {
            // /about/ finds about.html too.
            body.Append(i).Append("set $gb_trim $uri;\n");
            body.Append(i).Append("if ($uri ~ \"^(?<gb_t>.+)/$\") { set $gb_trim $gb_t; }\n");
        }
        var tries = new List<string> { "$uri" };
        if (!spaFallback || rules.CleanUrls) tries.Add("$uri.html");
        // A folder's index.html is served at its address as it is, with or without the slash: nginx's own redirect to the
        // slash would loop with trailingSlash false.
        tries.Add("$uri/index.html");
        tries.Add("$uri/");
        if (rules.TrailingSlash == true) tries.Add("${gb_trim}.html");
        tries.Add(site.AfterFiles ? "@gb_rw" : spaFallback ? "/index.html" : "=404");
        var tryFiles = "try_files " + string.Join(' ', tries) + ";";

        // An error page, and a rule's own status: the answer goes on to the location that serves it.
        foreach (var status in site.ErrorStatuses) body.Append(i).Append("error_page ").Append(status).Append(" @gb_e").Append(status).Append(";\n");
        foreach (var (status, code) in site.Inner) body.Append(i).Append("error_page ").Append(code).Append(" =").Append(status).Append(" @gb_go;\n");
        if (functions is { Any: true }) FunctionsLocation(body, i, w, site, functions);

        if (site.ContentTypes.Count == 0)
        {
            body.Append(i).Append("location / {\n").Append(i).Append(i).Append(tryFiles).Append('\n').Append(i).Append("}\n");
        }
        else
        {
            // A rule's Content-Type: the file is served from a location whose only type is it (nginx sets a file's type
            // itself, from its extension). The address picks the location, through a file that's never there.
            body.Append(i).Append("location / {\n").Append(i).Append(i).Append("try_files /.gitberth-ct-none @gb_f$gb_ct;\n").Append(i).Append("}\n");
            body.Append(i).Append("location @gb_f {\n").Append(i).Append(i).Append(tryFiles).Append('\n').Append(i).Append("}\n");
            for (var n = 0; n < site.ContentTypes.Count; n++)
            {
                body.Append(i).Append("location @gb_f").Append(n + 1).Append(" {\n");
                body.Append(i).Append(i).Append("types { }\n");
                body.Append(i).Append(i).Append("default_type ").Append(Quoted(site.ContentTypes[n])).Append(";\n");
                body.Append(i).Append(i).Append(tryFiles).Append('\n');
                body.Append(i).Append("}\n");
            }
        }
        if (site.AfterFiles)
        {
            // What applies once the files have nothing at the address, as on Vercel; a rewritten address that's no file gets
            // the fallback, once.
            body.Append(i).Append("location @gb_rw {\n");
            body.Append(i).Append(i).Append("if ($gb_done) { ").Append(fallback).Append(" }\n");
            body.Append(i).Append(i).Append("set $gb_done \"1\";\n");
            for (var n = 0; n < rules.Rewrites.Count; n++)
            {
                var r = rules.Rewrites[n];
                body.Append(i).Append(i).Append("if ($gb_rw = \"").Append(n + 1).Append("\") { ").Append(r switch
                {
                    { StatusOnly: true } => $"return {r.Status};",
                    { Redirect: true } => $"return {r.Status} {w.WithArgs(r.Destination)};",
                    { Status: int status } => $"return {site.CodeFor(status)};",
                    { External: true } => "rewrite ^ /.gitberth-proxy last;",
                    _ => $"rewrite ^ {w.Value(r.Destination)} last;",
                }).Append(" }\n");
            }
            body.Append(i).Append(i).Append(fallback).Append('\n');
            body.Append(i).Append("}\n");
            if (site.Inner.Count > 0)
            {
                // A rewrite with its own status: its error_page gave the answer the status, and here it's rewritten.
                body.Append(i).Append("location @gb_go {\n");
                for (var n = 0; n < rules.Rewrites.Count; n++)
                {
                    if (rules.Rewrites[n] is not { Status: not null, Redirect: false, StatusOnly: false } r) continue;
                    body.Append(i).Append(i).Append("if ($gb_rw = \"").Append(n + 1).Append("\") { ")
                        .Append(r.External ? "rewrite ^ /.gitberth-proxy last;" : $"rewrite ^ {w.Value(r.Destination)} last;").Append(" }\n");
                }
                body.Append(i).Append(i).Append("return 404;\n");
                body.Append(i).Append("}\n");
            }
            if (rules.Rewrites.Any(r => r.External)) ProxyLocation(body, i);
        }
        foreach (var status in site.ErrorStatuses)
        {
            body.Append(i).Append("location @gb_e").Append(status).Append(" {\n");
            for (var n = 0; n < rules.ErrorPages.Count; n++)
            {
                if (!rules.ErrorPages[n].Statuses.Contains(status)) continue;
                body.Append(i).Append(i).Append("if ($gb_e").Append(status).Append(" = \"").Append(n + 1).Append("\") { rewrite ^ ")
                    .Append(w.Value(rules.ErrorPages[n].Destination)).Append(" last; }\n");
            }
            body.Append(i).Append(i).Append("return ").Append(status).Append(";\n");
            body.Append(i).Append("}\n");
        }
        return w.Http() + (functions is { Any: true } ? FunctionMaps : "") + "server {\n" + body + "}\n";
    }

    /// <summary>
    /// What a function is told of its visitor, as Vercel tells it: the address (Cloudflare's CF-Connecting-IP when the
    /// request came through Cloudflare, else the connection's), the scheme and the host the visitor used.
    /// </summary>
    private const string FunctionMaps = """
        map $http_cf_connecting_ip $gb_fn_ip {
            "" $remote_addr;
            default $http_cf_connecting_ip;
        }
        map $http_x_forwarded_proto $gb_fn_proto {
            "" $scheme;
            default $http_x_forwarded_proto;
        }
        map $http_x_forwarded_host $gb_fn_host {
            "" $host;
            default $http_x_forwarded_host;
        }

        """;

    /// <summary>
    /// The site's functions: every address one of them answers (<see cref="FunctionSet.NginxPattern"/>) goes to the functions
    /// server in the container. A location of its own, which nginx picks before the files' and which a rewrite to a
    /// function's address reaches too. Bodies up to 4.5 MB (else 413), and up to an hour for an answer (the functions server
    /// stops a function at its maxDuration). A header vercel.json sets takes the place of the function's own, which comes
    /// through when no rule sets it, as at the edge; Cloudflare's visitor location goes on in Vercel's headers.
    /// </summary>
    private static void FunctionsLocation(StringBuilder sb, string i, Writer w, SitePlan site, FunctionSet functions)
    {
        var ii = i + i;
        sb.Append(i).Append("location ~ \"").Append((RegexLimits + functions.NginxPattern).Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\" {\n");
        sb.Append(ii).Append("proxy_pass http://127.0.0.1:").Append(ApiFunctions.ServerPort.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        sb.Append(ii).Append("proxy_http_version 1.1;\n");
        sb.Append(ii).Append("proxy_set_header Connection \"\";\n");
        sb.Append(ii).Append("proxy_set_header Host $host;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-Host $gb_fn_host;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-Proto $gb_fn_proto;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-For $gb_fn_ip;\n");
        sb.Append(ii).Append("proxy_set_header X-Real-IP $gb_fn_ip;\n");
        foreach (var (vercel, cloudflare) in VisitorHeaders)
            sb.Append(ii).Append("proxy_set_header ").Append(vercel).Append(" $http_").Append(cloudflare).Append(";\n");
        sb.Append(ii).Append("proxy_buffering off;\n");
        sb.Append(ii).Append("proxy_read_timeout ").Append(ApiFunctions.MaxMaxDuration + 30).Append("s;\n");
        sb.Append(ii).Append("proxy_send_timeout ").Append(ApiFunctions.MaxMaxDuration + 30).Append("s;\n");
        sb.Append(ii).Append("client_max_body_size ").Append(ApiFunctions.BodyLimitKb).Append("k;\n");
        foreach (var (key, shown) in site.HeaderVars)
        {
            if (Additive.Contains(key))
            {
                sb.Append(ii).Append("add_header ").Append(key).Append(" $").Append(shown).Append(" always;\n");
                continue;
            }
            sb.Append(ii).Append("proxy_hide_header ").Append(key).Append(";\n");
            sb.Append(ii).Append("add_header ").Append(key).Append(" $").Append(w.FunctionHeader(key, shown)).Append(" always;\n");
        }
        sb.Append(i).Append("}\n");
    }

    /// <summary>Cloudflare's visitor location headers (its managed transform adds them), under Vercel's names.</summary>
    private static readonly (string Vercel, string Cloudflare)[] VisitorHeaders =
    [
        ("X-Vercel-IP-Country", "cf_ipcountry"), ("X-Vercel-IP-Country-Region", "cf_region_code"), ("X-Vercel-IP-City", "cf_ipcity"),
        ("X-Vercel-IP-Latitude", "cf_iplatitude"), ("X-Vercel-IP-Longitude", "cf_iplongitude"), ("X-Vercel-IP-Postal-Code", "cf_postal_code"),
        ("X-Vercel-IP-Timezone", "cf_timezone"),
    ];

    /// <summary>
    /// The edge's whole configuration: each site's server, by host name (the first of two with one name wins), and a
    /// default server that answers 404 to any other host, so the edge never serves anything else.
    /// </summary>
    /// <param name="dns">
    /// Where the edge looks the apps' names (and a rewrite's other site) up: Docker's own DNS (<see cref="DockerDns"/>), or,
    /// on an engine without it, the DNS of Gitberth's network (Podman's aardvark-dns, at the network's gateway).
    /// </param>
    /// <param name="filesDomains">
    /// The sites' domains (example.net), when sites are on: any name under one that no site above has is a site of files,
    /// served from the edge's own copy of them (<see cref="SitesServer(IReadOnlyList{string}, bool)"/>).
    /// </param>
    /// <param name="proxies">
    /// The public addresses Gitberth checked of each host a rewrite proxies to (<see cref="Domains.RewriteTargets"/>): a
    /// host with none, or none here, reaches nothing.
    /// </param>
    /// <param name="guard">
    /// Password protection's settings: with them, each site with a <see cref="EdgeSite.Guard"/> (and each of
    /// <paramref name="guardedFiles"/>) gets the gate in front of it (<see cref="GateServer"/>). Without them a guard isn't
    /// written, so a guarded site must not be given then (DomainService keeps such a domain out of the tunnel).
    /// </param>
    /// <param name="guardedFiles">Sites of files with a password: their host name (my-site.example.net) and guard (s5).</param>
    public static string EdgeConfig(IReadOnlyList<EdgeSite> sites, string dns = DockerDns, IReadOnlyList<string>? filesDomains = null,
        IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>>? proxies = null, bool sitesLogged = false, EdgeGuard? guard = null,
        IReadOnlyList<(string Host, string Guard)>? guardedFiles = null)
    {
        var w = new Writer { Dns = dns, Proxies = proxies ?? new Dictionary<string, IReadOnlyList<System.Net.IPAddress>>() };
        var servers = new StringBuilder();
        var gates = 0;
        var files = filesDomains is { Count: > 0 } && guard is not null ? (guardedFiles ?? []) : [];
        if (filesDomains is { Count: > 0 }) servers.Append(SitesServer(filesDomains, sitesLogged, inner: files.Count > 0));
        // Without the gate's settings a site with a password is never served open: it answers 503 until it can be guarded.
        if (filesDomains is { Count: > 0 } && guard is null)
            foreach (var (host, _) in (guardedFiles ?? []).DistinctBy(f => f.Host, StringComparer.OrdinalIgnoreCase).OrderBy(f => f.Host, StringComparer.Ordinal))
                servers.Append(ClosedServer(host));
        foreach (var (host, fileGuard) in files.DistinctBy(f => f.Host, StringComparer.OrdinalIgnoreCase).OrderBy(f => f.Host, StringComparer.Ordinal))
        {
            servers.Append(GateServer(host, fileGuard, guard!));
            gates++;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Each app's upstream, by where it is: one group with keep-alive connections, shared by its domains.
        var upstreams = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // The apps whose visitors are split between two versions (a rolling release): both upstreams, the share and the deploy.
        var rollouts = new SortedDictionary<int, (string Old, string New, int Percent, int Deployment)>();
        var s = 0;
        foreach (var site in sites.OrderBy(x => x.Host, StringComparer.Ordinal))
        {
            if (!seen.Add(site.Host)) continue;
            s++;
            const string i = "    ";
            // A rolling release only where both versions have an upstream: else the site goes to the running one, as before.
            var rolling = site is { Rollout: { Percent: >= 1 and <= 99 } r, AppId: int, RedirectTo: null, Upstream: { } current }
                && UpstreamOf(current) is not null && UpstreamOf(r.Candidate) is not null ? site.Rollout : null;
            // Behind a password: the gate answers on port 80, and this server, as it would be without one, behind it. Without
            // the gate's settings it's never served open.
            if (site is { Guard: not null, RedirectTo: null } && guard is null)
            {
                servers.Append(ClosedServer(site.Host));
                continue;
            }
            var gated = site is { Guard: not null, RedirectTo: null };
            if (gated)
            {
                servers.Append(GateServer(site.Host, site.Guard!, guard!));
                gates++;
            }
            servers.Append("server {\n");
            servers.Append(i).Append(gated ? "listen 127.0.0.1:" + GateInnerPort.ToString(CultureInfo.InvariantCulture) + ";\n" : "listen 80;\n");
            servers.Append(i).Append("server_name ").Append(site.Host).Append(";\n");
            AccessLog(servers, i, site, rolling is not null);
            if (site.RedirectTo is { } target)
            {
                servers.Append(i).Append("return 308 ").Append(w.Value([new RoutePart($"https://{target}"), RoutePart.Of("request_uri")])).Append(";\n");
                servers.Append("}\n");
                continue;
            }
            Common(servers, i);
            // Its share of the edge: behind a password, its gate counts it.
            if (!gated) Shares(servers, i, "gb_domain");
            servers.Append(i).Append("client_max_body_size 0;\n");
            servers.Append(i).Append("proxy_http_version 1.1;\n");
            servers.Append(i).Append("proxy_set_header Host $host;\n");
            servers.Append(i).Append("proxy_set_header Upgrade $http_upgrade;\n");
            servers.Append(i).Append("proxy_set_header Connection $gb_connection;\n");
            // What cloudflared said of the visitor goes on as it came (Cloudflare's own CF-* headers too, as nginx passes
            // every header it isn't told to change); a request that came without them gets the edge's own view.
            servers.Append(i).Append("proxy_set_header X-Forwarded-For $gb_xff;\n");
            servers.Append(i).Append("proxy_set_header X-Forwarded-Proto $gb_xfp;\n");
            servers.Append(i).Append("proxy_set_header X-Forwarded-Host $gb_xfh;\n");
            servers.Append(i).Append("proxy_buffering off;\n");
            // An app's big headers (long cookies) fit, as they did straight from the tunnel.
            servers.Append(i).Append("proxy_buffer_size 64k;\n");
            servers.Append(i).Append("proxy_buffers 8 64k;\n");
            servers.Append(i).Append("proxy_busy_buffers_size 128k;\n");
            // How long the app may be silent: a WebSocket and an event stream may be for an hour (LongWait), every other
            // request for ShortWait (the security review of 2026-12-21).
            servers.Append(i).Append("proxy_read_timeout ").Append(ShortWait.ToString(CultureInfo.InvariantCulture)).Append("s;\n");
            servers.Append(i).Append("proxy_send_timeout ").Append(ShortWait.ToString(CultureInfo.InvariantCulture)).Append("s;\n");
            servers.Append(i).Append("proxy_redirect off;\n");
            Insights(servers, i, site is { Logged: true, AppId: not null } ? "gb_app_view" : null);
            if (site.Rules?.Images is { } images) ImageLocation(servers, i, images, edge: true);
            var up = site.Upstream is { } upstream ? UpstreamOf(upstream) : null;
            if (up is not null) upstreams[up.Value.Name] = up.Value.Server;
            if (rolling is not null && up is { } old && UpstreamOf(rolling.Candidate) is { } next)
            {
                // A rolling release: the visitor's bucket picks the version ($gb_rup<app>), and one who had no bucket of the
                // edge's yet gets its cookie, so they stay on the same version for the release (RolloutHttp).
                upstreams[next.Name] = next.Server;
                rollouts[site.AppId!.Value] = (old.Name, next.Name, rolling.Percent, rolling.DeploymentId);
                servers.Append(i).Append("set $gb_up $gb_rup").Append(site.AppId.Value.ToString(CultureInfo.InvariantCulture)).Append(";\n");
                servers.Append(i).Append("add_header Set-Cookie $gb_rrset always;\n");
            }
            else
            {
                servers.Append(i).Append("set $gb_up ").Append(w.Literal(up is { } u ? "http://" + u.Name : site.Upstream ?? "http://127.0.0.1:9")).Append(";\n");
            }
            var rules = site.Rules ?? RoutingRules.None;
            var plan = w.Rules(servers, i, rules, s, edge: true);
            Edge(servers, i, w, rules, plan);
            servers.Append("}\n");
        }
        // The sites of files with a password have names of their own too (their gates, or their closed servers).
        var named = seen.Concat((guardedFiles ?? []).Select(f => f.Host)).ToList();
        var longest = named.Count == 0 ? 0 : named.Max(h => h.Length);
        var http = new StringBuilder();
        http.Append("# Gitberth's edge: written by Gitberth, and reloaded on every change. Don't edit it here.\n");
        http.Append(Resolver(dns)).Append('\n');
        if (longest > 40) http.Append("server_names_hash_bucket_size ").Append(longest > 200 ? 512 : longest > 100 ? 256 : 128).Append(";\n");
        // Headers as big as Cloudflare lets through, so the edge adds no limit of its own.
        http.Append("large_client_header_buffers 4 32k;\n");
        // A WebSocket's upgrade goes on; any other request keeps its connection to the app open for the next.
        http.Append("map $http_upgrade $gb_connection {\n    default upgrade;\n    \"\" \"\";\n}\n");
        http.Append(EdgeMaps);
        http.Append(Limits);
        if (filesDomains is { Count: > 0 }) http.Append(SitesLimit);
        var appsLogged = sites.Any(x => x.Logged && x.AppId is not null && x.RedirectTo is null);
        var filesLogged = sitesLogged && filesDomains is { Count: > 0 };
        // With a rolling release under way, an app's lines say which version answered ("rv").
        if (sites.Any(x => x.Logged && x.AppId is not null)) http.Append(rollouts.Count > 0 ? RollingAppLogFormat : AppLogFormat);
        if (rollouts.Count > 0) http.Append(RolloutHttp(rollouts));
        if (appsLogged) http.Append(AppViewLogFormat);
        if (filesLogged) http.Append(SiteLogFormat).Append(SiteViewLogFormat);
        if (appsLogged || filesLogged) http.Append(InsightsLoop);
        foreach (var (name, server) in upstreams)
            http.Append("upstream ").Append(name).Append(" {\n    zone ").Append(name).Append(" 64k;\n    server ").Append(server).Append(";\n    keepalive 16;\n}\n");
        if (gates > 0) http.Append(GateHttp(guard!));
        http.Append(w.Http());
        http.Append("server {\n    listen 80 default_server;\n    access_log off;\n    return 404;\n}\n");
        return http.ToString() + servers;
    }

    /// <summary>
    /// An app's upstream group at the edge, for where it is (http://name:port): its name (gbup- and a hash of the address, a
    /// name no DNS answers) and its server line. A name is looked up again as Docker's DNS changes (resolve), so a container
    /// made again, or one that isn't there yet, is found once it is; an address is used as it is. Null for anything else.
    /// </summary>
    internal static (string Name, string Server)? UpstreamOf(string upstream)
    {
        if (!Uri.TryCreate(upstream, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.PathAndQuery != "/" || uri.UserInfo.Length > 0) return null;
        var name = "gbup-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(upstream)))[..12];
        var port = uri.Port.ToString(CultureInfo.InvariantCulture);
        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 => (name, $"{uri.Host}:{port}"),
            UriHostNameType.IPv6 => (name, $"{uri.Host}:{port}"),
            UriHostNameType.Dns when Uri.CheckHostName(uri.Host) == UriHostNameType.Dns => (name, $"{uri.Host}:{port} resolve"),
            _ => null,
        };
    }

    /// <summary>
    /// What every app's server at the edge reads of the request: the path without its query (for the access log), the
    /// referrer's address without its query or fragment, the visitor's address (Cloudflare's CF-Connecting-IP when the
    /// tunnel sent it, else the connection's) and, for the log, only its network ($gb_lnet: an IPv4 address's first three
    /// parts, an IPv6 address's first three groups, its /48), a posted view's body as only the page it names ($gb_lvb:
    /// without its query, up to a backslash, 2,048 characters at most; Gitberth's script sends a URL's own escaping, %, so
    /// a page never has a backslash, and a group repeated as often would be too big for PCRE2), who the visitor is for
    /// <see cref="Limits"/> ($gb_lvis: the address, an IPv6 one's /64, of a request that came to port 80; nobody on the
    /// edge's own inner ports, where the gate and the views' loop send what was counted already), whether the request is a
    /// WebSocket or an event stream ($gb_long), and the X-Forwarded headers as the tunnel sent them, or the edge's own.
    /// </summary>
    internal const string EdgeMaps = """
        map $request_uri $gb_lpath {
            "~^(?<gb_lp>[^?]*)" $gb_lp;
            default "";
        }
        map $http_referer $gb_lref {
            "~^(?<gb_lr>[A-Za-z][A-Za-z0-9+.-]*://[^?#]*)" $gb_lr;
            default "";
        }
        map $http_cf_connecting_ip $gb_lip {
            "" $remote_addr;
            default $http_cf_connecting_ip;
        }
        map $gb_lip $gb_lnet {
            "~^(?<gb_n4>[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3})\.[0-9]{1,3}$" "${gb_n4}.0";
            "~*^::ffff:(?<gb_m4>[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3})\.[0-9]{1,3}$" "${gb_m4}.0";
            "~^(?<gb_n6>[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}):" "${gb_n6}::";
            "~^(?<gb_n6s>(?:[0-9A-Fa-f]{1,4}:){0,2}[0-9A-Fa-f]{0,4})::" "${gb_n6s}::";
            default "";
        }
        map $request_body $gb_lvb {
            "~^\\s*\\{\\s*\"o\"\\s*:\\s*\"(?<gb_vo>[^\"\\\\?#]{1,2048})" "{\"o\":\"$gb_vo\"}";
            default "";
        }
        map "$server_port|$gb_lip" $gb_lvis {
            "~^80\\|(?<gb_v4>[0-9]{1,3}(?:\\.[0-9]{1,3}){3})$" $gb_v4;
            "~^80\\|(?<gb_v6>(?:[0-9A-Fa-f]{1,4}:){4})" $gb_v6;
            "~^80\\|(?<gb_v6c>(?:[0-9A-Fa-f]{1,4}:){0,3}[0-9A-Fa-f]{0,4}::)" $gb_v6c;
            "~^80\\|(?<gb_vx>.+)$" $gb_vx;
            default "";
        }
        map "$http_upgrade|$http_accept" $gb_long {
            "~^[^|]+\\|" 1;
            "~*\\|.*text/event-stream" 1;
            default "";
        }
        map $http_x_forwarded_for $gb_xff {
            "" $remote_addr;
            default $http_x_forwarded_for;
        }
        map $http_x_forwarded_proto $gb_xfp {
            "" $scheme;
            default $http_x_forwarded_proto;
        }
        map $http_x_forwarded_host $gb_xfh {
            "" $host;
            default $http_x_forwarded_host;
        }

        """;

    // One JSON line a request (Analytics.EdgeLogLine reads it): its time, the app (or the site) it's for, the request as
    // the access log keeps it, the answer, and what the visitor sent of themselves: never their address, only its network
    // (the security review of 2026-12-21).
    private const string LogFields =
        "\"host\":\"$host\",\"m\":\"$request_method\",\"p\":\"$gb_lpath\",\"s\":$status,\"b\":$bytes_sent,\"rt\":$request_time,"
        + "\"ut\":\"$upstream_response_time\",\"ref\":\"$gb_lref\",\"ua\":\"$http_user_agent\",\"cc\":\"$http_cf_ipcountry\",\"ip\":\"$gb_lnet\","
        + "\"ct\":\"$sent_http_content_type\",\"pu\":\"$http_purpose\",\"sp\":\"$http_sec_purpose\"}';\n";

    /// <summary>The access log's format for an app's servers: its id is the server block's own ($gb_app).</summary>
    internal const string AppLogFormat = "log_format gb_app escape=json '{\"t\":$msec,\"app\":\"$gb_app\"," + LogFields;

    /// <summary>The access log's format for the sites of files: the site is the name the server matched ($gb_site).</summary>
    internal const string SiteLogFormat = "log_format gb_site escape=json '{\"t\":$msec,\"site\":\"$gb_site\"," + LogFields;

    /// <summary>
    /// The access log's format for a page view posted to an app's /_vercel/insights/view: an app's line, and the view's body
    /// ("vb") as only the page it names, {"o": its address without the query, 2,048 characters at most}
    /// (Analytics.Traffic.PostedView); anything else the body holds isn't logged. Only that address logs a body.
    /// </summary>
    internal const string AppViewLogFormat = "log_format gb_app_view escape=json '{\"t\":$msec,\"app\":\"$gb_app\",\"vb\":\"$gb_lvb\"," + LogFields;

    /// <summary>A page view posted to a site of files' /_vercel/insights/view, as <see cref="AppViewLogFormat"/>.</summary>
    internal const string SiteViewLogFormat = "log_format gb_site_view escape=json '{\"t\":$msec,\"site\":\"$gb_site\",\"vb\":\"$gb_lvb\"," + LogFields;

    /// <summary>How many requests one of an app's domains (or one site of files) has at the edge at once: past it, 503.</summary>
    public const int PerSiteAtOnce = 2048;

    /// <summary>How many requests one visitor (an address, an IPv6 /64) has at the edge at once, over every domain: past it, 503.</summary>
    public const int PerVisitorAtOnce = 512;

    /// <summary>How long, in seconds, the edge waits for an app between two reads of its answer (or two writes of a request to it).</summary>
    public const int ShortWait = 120;

    /// <summary>The same for a WebSocket and an event stream (a request with Upgrade, or one that accepts text/event-stream).</summary>
    public const int LongWait = 3600;

    /// <summary>
    /// The edge's shares (the security review of 2026-12-21): so many requests at once for one of an app's domains
    /// (<see cref="PerSiteAtOnce"/>, by the server's name: each app's server and gate say limit_conn gb_domain) and for one
    /// visitor over every domain (<see cref="PerVisitorAtOnce"/>, every server: who it is is $gb_lvis), so no one app's
    /// slow answers, and no one visitor, holds every connection the edge has. Past either, 503; each one refused is a
    /// warning in the edge's error log.
    /// </summary>
    internal static readonly string Limits =
        "limit_conn_zone $gb_lvis zone=gb_person:16m;\n"
        + "limit_conn_zone $server_name zone=gb_domain:16m;\n"
        + "limit_conn_status 503;\n"
        + "limit_conn_log_level warn;\n"
        + "limit_conn gb_person " + PerVisitorAtOnce.ToString(CultureInfo.InvariantCulture) + ";\n";

    /// <summary>
    /// A server's shares of the edge: its own (<paramref name="zone"/>, <see cref="PerSiteAtOnce"/>) and the visitor's again,
    /// since a server with a limit_conn of its own doesn't take the http level's.
    /// </summary>
    private static void Shares(StringBuilder sb, string i, string zone)
    {
        sb.Append(i).Append("limit_conn ").Append(zone).Append(' ').Append(PerSiteAtOnce.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        sb.Append(i).Append("limit_conn gb_person ").Append(PerVisitorAtOnce.ToString(CultureInfo.InvariantCulture)).Append(";\n");
    }

    /// <summary>
    /// The sites of files' share, each site by the name asked for (their one server has a pattern for a name): counted on
    /// port 80 alone, so never again behind a gate.
    /// </summary>
    internal const string SitesLimit = """
        map "$server_port|$host" $gb_lfiles {
            "~^80\\|(?<gb_lfk>.+)$" $gb_lfk;
            default "";
        }
        limit_conn_zone $gb_lfiles zone=gb_files:16m;

        """;

    /// <summary>The edge's own port (in its container) that takes a posted view's body, so nginx reads it for the log.</summary>
    internal const int InsightsLoopPort = 8189;

    /// <summary>
    /// The server a posted view goes on to: nginx reads a request's body (for <c>$request_body</c>) only to pass it on, so a
    /// view goes on to this server inside the edge, which answers 204 and keeps nothing.
    /// </summary>
    internal static readonly string InsightsLoop =
        "server {\n    listen 127.0.0.1:" + InsightsLoopPort.ToString(CultureInfo.InvariantCulture) + ";\n    access_log off;\n    return 204;\n}\n";

    /// <summary>The first line of the analytics addresses Gitberth's edge answers for every app and site (/_vercel/insights).</summary>
    public const string InsightsMarker = "# Vercel's analytics addresses (/_vercel/insights, /_vercel/speed-insights), answered by Gitberth's edge.";

    /// <summary>
    /// The script the edge serves at /_vercel/insights/script.js, in place of Vercel's: what @vercel/analytics loads. It takes
    /// the package's calls (window.va: page views, beforeSend; custom events are left out) and, unless it's told not to
    /// (data-disable-auto-track), follows the page's own navigations (history.pushState, replaceState and the back button).
    /// Each page after the first is posted to /_vercel/insights/view (or data-view-endpoint, or data-endpoint's /view) as
    /// {"o": the page's address without its query, "ts"}; the first isn't, as its own request was counted already. No
    /// referrer (a navigation's is the app's own page, which isn't one), no cookie, no storage. Written for nginx's return:
    /// no $ and no single quote in it.
    /// </summary>
    internal const string InsightsScript =
        "(function(){var w=window,d=document,s=d.currentScript,o=(s&&s.dataset)||{};if(w.vaGitberth)return;w.vaGitberth=1;"
        + "var ep=o.viewEndpoint||((o.endpoint||\"/_vercel/insights\")+\"/view\"),bs=null,first=location.pathname,seen=0,last=null;"
        + "function send(path){if(!seen){seen=1;if(path===first){last=path;return;}}if(path===last)return;last=path;"
        + "var e={type:\"pageview\",url:location.origin+path};if(bs){try{e=bs(e);}catch(x){}if(!e)return;}"
        + "var u;try{u=new URL(e.url,location.href);}catch(x){return;}"
        + "var b=JSON.stringify({o:u.origin+u.pathname,ts:Date.now()});"
        + "try{fetch(ep,{method:\"POST\",body:b,keepalive:true,headers:{\"Content-Type\":\"application/json\"}}).catch(function(){});}catch(x){}}"
        + "function run(a){var n=a[0],p=a[1]||{};if(n===\"beforeSend\"&&typeof p===\"function\")bs=p;else if(n===\"pageview\")send(p.path||location.pathname);}"
        + "var q=w.vaq||[];w.va=function(){run(arguments);};for(var i=0;i<q.length;i++)run(q[i]);w.vaq=[];"
        + "if(o.disableAutoTrack!==\"1\"){var h=history,wrap=function(f){return function(){var r=f.apply(this,arguments);send(location.pathname);return r;};};"
        + "h.pushState=wrap(h.pushState);h.replaceState=wrap(h.replaceState);w.addEventListener(\"popstate\",function(){send(location.pathname);});"
        + "send(location.pathname);}})();";

    /// <summary>
    /// What the edge serves at /_vercel/speed-insights/script.js, for @vercel/speed-insights: nothing to run, so its Web
    /// Vitals are never sent (they're not recorded).
    /// </summary>
    internal const string SpeedInsightsScript = "/* Speed Insights: Web Vitals are not recorded by Gitberth. */";

    /// <summary>
    /// Vercel's analytics addresses, in an app's or a site's server at the edge, before anything else of the server's (as
    /// Vercel answers them before the app; the first rewrites, like /_vercel/image's, so none of vercel.json's rules takes
    /// them): /_vercel/insights/script.js is Gitberth's own script (<see cref="InsightsScript"/>); a view posted to
    /// /_vercel/insights/view is logged with its body (<paramref name="viewFormat"/>, null when the app or site isn't
    /// counted: then it's only answered) and answered 204; /_vercel/speed-insights/script.js is a script that does nothing;
    /// anything else under them (custom events, Web Vitals) is answered 204 and kept nowhere. None of it is in the access
    /// log but the views, so none counts as the app's own requests.
    /// </summary>
    internal static void Insights(StringBuilder sb, string i, string? viewFormat)
    {
        var ii = i + i;
        sb.Append(i).Append(InsightsMarker).Append('\n');
        sb.Append(i).Append("if ($request_uri ~ \"^/_vercel/insights/script\\.js(?:\\\\?|$)\") { rewrite ^ /.gitberth-va-script last; }\n");
        sb.Append(i).Append("if ($request_uri ~ \"^/_vercel/insights/view(?:\\\\?|$)\") { rewrite ^ /.gitberth-va-view last; }\n");
        sb.Append(i).Append("if ($request_uri ~ \"^/_vercel/speed-insights/script\\.js(?:\\\\?|$)\") { rewrite ^ /.gitberth-si-script last; }\n");
        sb.Append(i).Append("if ($request_uri ~ \"^/_vercel/(?:speed-)?insights/\") { rewrite ^ /.gitberth-va-drop last; }\n");
        void Script(string location, string body)
        {
            sb.Append(i).Append("location = ").Append(location).Append(" {\n");
            sb.Append(ii).Append("internal;\n");
            sb.Append(ii).Append("access_log off;\n");
            sb.Append(ii).Append("default_type application/javascript;\n");
            sb.Append(ii).Append("add_header Cache-Control \"public, max-age=3600\" always;\n");
            sb.Append(ii).Append("add_header X-Content-Type-Options nosniff always;\n");
            sb.Append(ii).Append("return 200 '").Append(body).Append("';\n");
            sb.Append(i).Append("}\n");
        }
        Script("/.gitberth-va-script", InsightsScript);
        Script("/.gitberth-si-script", SpeedInsightsScript);
        sb.Append(i).Append("location = /.gitberth-va-view {\n");
        sb.Append(ii).Append("internal;\n");
        if (viewFormat is null)
        {
            sb.Append(ii).Append("access_log off;\n");
            sb.Append(ii).Append("return 204;\n");
        }
        else
        {
            sb.Append(ii).Append("access_log ").Append(AccessLogTarget).Append(' ').Append(viewFormat).Append(";\n");
            // Small, and kept in memory: nginx only logs a body it holds there.
            sb.Append(ii).Append("client_max_body_size 16k;\n");
            sb.Append(ii).Append("client_body_buffer_size 16k;\n");
            sb.Append(ii).Append("proxy_request_buffering on;\n");
            sb.Append(ii).Append("proxy_set_header Cookie \"\";\n");
            sb.Append(ii).Append("proxy_set_header Authorization \"\";\n");
            sb.Append(ii).Append("proxy_pass http://127.0.0.1:").Append(InsightsLoopPort.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        }
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location = /.gitberth-va-drop {\n").Append(ii).Append("internal;\n").Append(ii).Append("access_log off;\n").Append(ii).Append("return 204;\n").Append(i).Append("}\n");
    }

    // ---- Password protection: the gate in front of a protected address ----

    /// <summary>A protected address the edge can't guard: 503 and nothing else, so it's never served open.</summary>
    internal static string ClosedServer(string host) =>
        "server {\n    listen 80;\n    server_name " + host + ";\n    access_log off;\n    add_header Cache-Control \"no-store\" always;\n    return 503;\n}\n";

    /// <summary>The edge's own port (in its container) where a protected address's own server answers, behind its gate.</summary>
    public const int GateInnerPort = 8190;

    /// <summary>The first line of a gate's server: password protection, by Gitberth.</summary>
    public const string GateMarker = "# Password protection, by Gitberth: a visitor without its cookie gets the password page.";

    /// <summary>Where the gate keeps Gitberth's answers to its checks, for a few seconds.</summary>
    internal const string GateCache = "/var/cache/nginx/gitberth-protection";

    /// <summary>
    /// The http-level pieces the gates need: Gitberth, as the edge reaches it on Gitberth's network (its name looked up again
    /// as Docker's DNS changes, so a Gitberth made again is found), the servers behind the gates, and the cache of
    /// Gitberth's answers.
    /// </summary>
    internal static string GateHttp(EdgeGuard guard)
    {
        var sb = new StringBuilder();
        var resolve = Uri.CheckHostName(guard.Gitberth.Split(':')[0]) == UriHostNameType.Dns ? " resolve" : "";
        sb.Append("upstream gb_gitberth {\n    zone gb_gitberth 64k;\n    server ").Append(guard.Gitberth).Append(resolve).Append(";\n    keepalive 8;\n}\n");
        sb.Append("upstream gb_gated {\n    server 127.0.0.1:").Append(GateInnerPort.ToString(CultureInfo.InvariantCulture)).Append(";\n    keepalive 32;\n}\n");
        sb.Append("proxy_cache_path ").Append(GateCache).Append(" levels=1:2 keys_zone=gb_protect:4m max_size=32m inactive=10m use_temp_path=off;\n");
        sb.Append(GateCookieMaps);
        return sb.ToString();
    }

    /// <summary>The visitor's Cookie header without the password's cookie: what the gate sends on to the app.</summary>
    internal const string GateCookieVariable = "gb_app_cookie";

    /// <summary>
    /// The visitor's cookies without <see cref="Protection.ProtectionCookie.Name"/>, wherever it is among them: three passes
    /// take it out (a browser sends one, or one more per Domain or Path another site set); past those, the app gets no
    /// cookies at all rather than that one.
    /// </summary>
    internal static string GateCookieMaps
    {
        get
        {
            var name = Protection.ProtectionCookie.Name;
            var sb = new StringBuilder();
            var from = "http_cookie";
            for (var n = 1; n <= 3; n++)
            {
                var to = $"gb_ck{n.ToString(CultureInfo.InvariantCulture)}";
                sb.Append("map $").Append(from).Append(" $").Append(to).Append(" {\n");
                sb.Append("    \"~^\\s*").Append(name).Append("=[^;]*;?\\s*(?<").Append(to).Append("b>.*)\" $").Append(to).Append("b;\n");
                sb.Append("    \"~^(?<").Append(to).Append("a>.*?)\\s*;\\s*").Append(name).Append("=[^;]*(?<").Append(to).Append("c>.*)\" \"${").Append(to).Append("a}${").Append(to).Append("c}\";\n");
                sb.Append("    default $").Append(from).Append(";\n}\n");
                from = to;
            }
            sb.Append("map $").Append(from).Append(" $").Append(GateCookieVariable).Append(" {\n");
            sb.Append("    \"~(?:^|;)\\s*").Append(name).Append("=\" \"\";\n");
            sb.Append("    default $").Append(from).Append(";\n}\n");
            return sb.ToString();
        }
    }

    /// <summary>
    /// The gate in front of a protected address, on port 80: every request is checked with Gitberth first (nginx's
    /// auth_request, its answer kept 10 seconds when it lets the visitor through and 5 when it doesn't, and used while
    /// Gitberth can't be reached, as when it restarts). Let through, the request goes on, as it came but for the password's
    /// cookie and the bypass headers (<see cref="GateCookieMaps"/>), to the address's own server on
    /// <see cref="GateInnerPort"/> (the one it would have without a password: its rules, its count, its app);
    /// otherwise the visitor gets the password page (401), at this address. The page's form
    /// (<see cref="Protection.ProtectionPage.FormPath"/>) and a share link (?_vercel_share= or ?_gitberth_share=) go to
    /// Gitberth, which sets the cookie. The bypass headers go along with every check. Nothing else of the address is open
    /// without the password: the page needs nothing more. When Gitberth can't be reached and has no answer kept, a short
    /// "one moment" page (503).
    /// </summary>
    public static string GateServer(string host, string guardName, EdgeGuard guard)
    {
        const string i = "    ";
        const string ii = i + i;
        var sb = new StringBuilder();
        void Gitberth(string path, bool body)
        {
            sb.Append(ii).Append("proxy_pass http://gb_gitberth").Append(path).Append(";\n");
            sb.Append(ii).Append("proxy_http_version 1.1;\n");
            sb.Append(ii).Append("proxy_set_header Connection \"\";\n");
            sb.Append(ii).Append("proxy_set_header Host ").Append(Public.MarkerHosts.Protect).Append(";\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.EdgeHeader).Append(" \"").Append(guard.Key).Append("\";\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.GuardHeader).Append(" $gb_guard;\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.HostHeader).Append(" $host;\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.ProtoHeader).Append(" $gb_xfp;\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.IpHeader).Append(" $gb_lip;\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.PeerHeader).Append(" $remote_addr;\n");
            sb.Append(ii).Append("proxy_set_header ").Append(Protection.ProtectionGate.UriHeader).Append(" $request_uri;\n");
            if (!body)
            {
                sb.Append(ii).Append("proxy_pass_request_body off;\n");
                sb.Append(ii).Append("proxy_set_header Content-Length \"\";\n");
            }
        }
        sb.Append("server {\n");
        sb.Append(i).Append(GateMarker).Append('\n');
        sb.Append(i).Append("listen 80;\n");
        sb.Append(i).Append("server_name ").Append(host).Append(";\n");
        // The address's own server logs the request, as it would without a password.
        sb.Append(i).Append("access_log off;\n");
        sb.Append(i).Append("server_tokens off;\n");
        sb.Append(i).Append("absolute_redirect off;\n");
        sb.Append(i).Append("client_max_body_size 0;\n");
        sb.Append(i).Append("set $gb_guard \"").Append(guardName).Append("\";\n");
        // The address's share of the edge is counted here, at its front (a site of files' too, by its name).
        Shares(sb, i, "gb_domain");
        foreach (var name in Protection.ProtectionService.ShareParameters)
            sb.Append(i).Append("if ($arg_").Append(name).Append(" != \"\") { rewrite ^ /.gitberth-share last; }\n");
        sb.Append(i).Append("location = ").Append(Protection.ProtectionPage.FormPath).Append(" {\n");
        sb.Append(ii).Append("client_max_body_size 16k;\n");
        Gitberth("/form", body: true);
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location = /.gitberth-share {\n").Append(ii).Append("internal;\n");
        Gitberth("/share", body: false);
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location = /.gitberth-check {\n").Append(ii).Append("internal;\n");
        Gitberth("/check", body: false);
        sb.Append(ii).Append("proxy_cache gb_protect;\n");
        sb.Append(ii).Append("proxy_cache_key \"$gb_guard|$host|$cookie_").Append(Protection.ProtectionCookie.Name)
            .Append("|$http_x_vercel_protection_bypass|$http_x_gitberth_protection_bypass|$http_x_vercel_set_bypass_cookie\";\n");
        sb.Append(ii).Append("proxy_cache_valid 200 10s;\n");
        sb.Append(ii).Append("proxy_cache_valid 401 5s;\n");
        sb.Append(ii).Append("proxy_cache_lock on;\n");
        sb.Append(ii).Append("proxy_cache_use_stale error timeout updating http_500 http_502 http_503 http_504;\n");
        // Gitberth's own headers say nothing about keeping its answer; a cookie it sets (the bypass's) is never kept.
        sb.Append(ii).Append("proxy_ignore_headers Cache-Control Expires;\n");
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location = /.gitberth-locked {\n").Append(ii).Append("internal;\n");
        Gitberth("/page", body: false);
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location = /.gitberth-wait {\n").Append(ii).Append("internal;\n");
        sb.Append(ii).Append("default_type text/html;\n");
        sb.Append(ii).Append("add_header Cache-Control \"no-store\" always;\n");
        sb.Append(ii).Append("add_header Retry-After \"5\" always;\n");
        sb.Append(ii).Append("return 503 '").Append(Protection.ProtectionPage.WaitHtml).Append("';\n");
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location / {\n");
        sb.Append(ii).Append("auth_request /.gitberth-check;\n");
        sb.Append(ii).Append("auth_request_set $gb_cookie $upstream_http_set_cookie;\n");
        sb.Append(ii).Append("add_header Set-Cookie $gb_cookie always;\n");
        sb.Append(ii).Append("error_page 401 /.gitberth-locked;\n");
        sb.Append(ii).Append("error_page 500 /.gitberth-wait;\n");
        sb.Append(ii).Append("proxy_pass http://gb_gated;\n");
        sb.Append(ii).Append("proxy_http_version 1.1;\n");
        sb.Append(ii).Append("proxy_set_header Host $host;\n");
        // What lets a visitor past the password stays here: the app's code never sees the cookie or a bypass secret, so it
        // can't send them on (the security review of 2026-12-21).
        sb.Append(ii).Append("proxy_set_header Cookie $").Append(GateCookieVariable).Append(";\n");
        foreach (var header in Protection.ProtectionService.BypassHeaders) sb.Append(ii).Append("proxy_set_header ").Append(header).Append(" \"\";\n");
        sb.Append(ii).Append("proxy_set_header Upgrade $http_upgrade;\n");
        sb.Append(ii).Append("proxy_set_header Connection $gb_connection;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-For $gb_xff;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-Proto $gb_xfp;\n");
        sb.Append(ii).Append("proxy_set_header X-Forwarded-Host $gb_xfh;\n");
        sb.Append(ii).Append("proxy_buffering off;\n");
        sb.Append(ii).Append("proxy_request_buffering off;\n");
        sb.Append(ii).Append("proxy_buffer_size 64k;\n");
        sb.Append(ii).Append("proxy_buffers 8 64k;\n");
        sb.Append(ii).Append("proxy_busy_buffers_size 128k;\n");
        sb.Append(ii).Append("proxy_read_timeout 3600s;\n");
        sb.Append(ii).Append("proxy_send_timeout 3600s;\n");
        sb.Append(ii).Append("proxy_redirect off;\n");
        sb.Append(i).Append("}\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Where the edge writes its access log: its own output, which Gitberth follows (Analytics.EdgeLogFollower).</summary>
    public const string AccessLogTarget = "/dev/stdout";

    // A server's access log: the app's lines, with its id, or none. During a rolling release an app whose analytics are off
    // still logs each request's version and status (gb_roll), for the release's own counts.
    private static void AccessLog(StringBuilder sb, string i, EdgeSite site, bool rolling = false)
    {
        if (site is { Logged: true, AppId: int id })
        {
            sb.Append(i).Append("access_log ").Append(AccessLogTarget).Append(" gb_app;\n");
            sb.Append(i).Append("set $gb_app \"").Append(id.ToString(CultureInfo.InvariantCulture)).Append("\";\n");
        }
        else if (rolling && site.AppId is int rid)
        {
            sb.Append(i).Append("access_log ").Append(AccessLogTarget).Append(" gb_roll;\n");
            sb.Append(i).Append("set $gb_app \"").Append(rid.ToString(CultureInfo.InvariantCulture)).Append("\";\n");
        }
        else
        {
            sb.Append(i).Append("access_log off;\n");
        }
    }

    /// <summary>The edge's own cookie during a rolling release: the visitor's bucket (0 to 99), so they stay on one version.</summary>
    public const string RolloutCookie = "gb_rollout";

    /// <summary>How long the rolling release's cookie lasts, in seconds: a day.</summary>
    public const int RolloutCookieSeconds = 86400;

    /// <summary>
    /// An app's line while a rolling release is under way: <see cref="AppLogFormat"/> with the version that answered
    /// ("rv": "n:57" for the new one of deploy 57, "o:57" for the running one; empty for an app without a release).
    /// </summary>
    internal const string RollingAppLogFormat = "log_format gb_app escape=json '{\"t\":$msec,\"app\":\"$gb_app\",\"rv\":\"$gb_rv\"," + LogFields;

    /// <summary>
    /// The line of a request to an app whose analytics are off, during its rolling release: only its time, the app, the
    /// version that answered and the status, which the release counts (Analytics.EdgeLogLine.RolloutOnly).
    /// </summary>
    internal const string RollLogFormat = "log_format gb_roll escape=json '{\"t\":$msec,\"app\":\"$gb_app\",\"rv\":\"$gb_rv\",\"s\":$status}';\n";

    /// <summary>
    /// The rolling releases at the edge: each visitor's bucket, 0 to 99 ($gb_rrb): the edge's cookie when they came with one
    /// (<see cref="RolloutCookie"/>), else a hash of their address and browser (split_clients), which the cookie then keeps
    /// ($gb_rrset, sent once). A visitor whose bucket is below the release's share goes to the new version: as the share
    /// grows, the ones on the new version stay there, and only some of the others move. Each app in a release has its
    /// upstream by bucket ($gb_rup&lt;app&gt;) and its version for the log ($gb_rv&lt;app&gt;, read by $gb_app).
    /// </summary>
    internal static string RolloutHttp(IReadOnlyDictionary<int, (string Old, string New, int Percent, int Deployment)> rollouts)
    {
        var sb = new StringBuilder();
        sb.Append("map $cookie_").Append(RolloutCookie).Append(" $gb_rrc {\n    \"~^(?<gb_rrv>[0-9]{1,2})$\" $gb_rrv;\n    default \"\";\n}\n");
        sb.Append("split_clients \"${gb_lip}${http_user_agent}\" $gb_rrh {\n");
        for (var b = 0; b < 99; b++) sb.Append("    1% ").Append(b.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        sb.Append("    * 99;\n}\n");
        sb.Append("map $gb_rrc $gb_rrb {\n    \"\" $gb_rrh;\n    default $gb_rrc;\n}\n");
        sb.Append("map $gb_rrc $gb_rrset {\n    \"\" \"").Append(RolloutCookie).Append("=$gb_rrh; Path=/; Max-Age=")
            .Append(RolloutCookieSeconds.ToString(CultureInfo.InvariantCulture)).Append("; SameSite=Lax; HttpOnly\";\n    default \"\";\n}\n");
        foreach (var (app, r) in rollouts)
        {
            var id = app.ToString(CultureInfo.InvariantCulture);
            var dep = r.Deployment.ToString(CultureInfo.InvariantCulture);
            var buckets = Deploy.Rollouts.Buckets(r.Percent).Select(b => b.ToString(CultureInfo.InvariantCulture)).ToList();
            sb.Append("map $gb_rrb $gb_rup").Append(id).Append(" {\n");
            foreach (var b in buckets) sb.Append("    ").Append(b).Append(" \"http://").Append(r.New).Append("\";\n");
            sb.Append("    default \"http://").Append(r.Old).Append("\";\n}\n");
            sb.Append("map $gb_rrb $gb_rv").Append(id).Append(" {\n");
            foreach (var b in buckets) sb.Append("    ").Append(b).Append(" \"n:").Append(dep).Append("\";\n");
            sb.Append("    default \"o:").Append(dep).Append("\";\n}\n");
        }
        sb.Append("map $gb_app $gb_rv {\n");
        foreach (var app in rollouts.Keys)
        {
            var id = app.ToString(CultureInfo.InvariantCulture);
            sb.Append("    \"").Append(id).Append("\" $gb_rv").Append(id).Append(";\n");
        }
        sb.Append("    default \"\";\n}\n");
        sb.Append(RollLogFormat);
        return sb.ToString();
    }

    /// <summary>Where the edge keeps the sites' files: a folder per site, its "current" link naming the version it serves.</summary>
    public const string SitesRoot = "/srv/sites";

    /// <summary>
    /// Where the edge notes the sites' visits: a file per site, a byte a request (an empty log line), whose time is the
    /// site's last visit. nginx's workers (the user nginx) write them; a name with no site writes none, as nginx logs only
    /// where the request's root is there.
    /// </summary>
    public const string SitesVisits = SitesRoot + "/.visits";

    /// <summary>
    /// The mark in a site's folder (outside what it serves) of the domain it's under: .on-example.net. With more than one
    /// sites' domain, the edge serves a site only under the domain its mark names.
    /// </summary>
    public const string SitesMark = ".on-";

    /// <summary>A root that's never there: where a name under a domain its site isn't under looks, so it finds nothing.</summary>
    public const string SitesNone = SitesRoot + "/.none";

    /// <summary>
    /// The sites of files, at the edge: one server for every name under the domain (a regular expression, so an app's site
    /// or a domain of its own, which have their names written out, come first), serving the site's current version from
    /// <see cref="SitesRoot"/>. A file is served at its own address, or without .html; a folder by its index.html, after a
    /// redirect that adds the slash. Names that start with a dot aren't served (.well-known is). A missing address gets the
    /// site's own 404.html, else a short page; a name with no site gets that page too. Every answer says to check back
    /// (max-age=0, must-revalidate), so a new version shows at once behind Cloudflare. Links inside a site aren't followed.
    /// Each request a site answers with its own files is noted in the site's file under <see cref="SitesVisits"/> (an empty
    /// line), for its time to live. Its 404s and "Nothing here" aren't: there nginx would test the root again with the
    /// symlink rule (a "current" link fails it) or find none (a name with no site), and log an error for each request.
    /// </summary>
    public static string SitesServer(string domain) => SitesServer([domain]);

    /// <summary>
    /// The sites of files under several domains: one server for every name under any of them, as <see cref="SitesServer(string)"/>.
    /// With more than one, a site is served only under the domain its folder's mark names (<see cref="SitesMark"/>); under
    /// another, its name finds nothing ("Nothing here"), and no visit is noted. With one, there's no mark to look for.
    /// </summary>
    /// <param name="logged">Each request is also written to the edge's access log (<see cref="SiteLogFormat"/>), its 404s too.</param>
    /// <param name="inner">
    /// Some sites have a password: the server also answers behind their gates (<see cref="GateServer"/>), on
    /// <see cref="GateInnerPort"/>, where the gate sends a visitor it let through.
    /// </param>
    public static string SitesServer(IReadOnlyList<string> domains, bool logged = false, bool inner = false)
    {
        const string i = "    ";
        var names = domains.Select(d => System.Text.RegularExpressions.Regex.Escape(d.ToLowerInvariant()).Replace("\"", "")).Distinct(StringComparer.Ordinal).ToList();
        var marked = names.Count > 1;
        var sb = new StringBuilder();
        sb.Append("log_format gb_visit '';\n");
        sb.Append("server {\n");
        sb.Append(i).Append("listen 80;\n");
        if (inner) sb.Append(i).Append("listen 127.0.0.1:").Append(GateInnerPort.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        sb.Append(i).Append("server_name \"~^(?<gb_site>[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)\\.")
            .Append(marked ? "(?<gb_dom>" + string.Join('|', names) + ")" : names[0]).Append("$\";\n");
        sb.Append(i).Append("access_log ").Append(SitesVisits).Append("/$gb_site gb_visit;\n");
        if (logged) sb.Append(i).Append("access_log ").Append(AccessLogTarget).Append(" gb_site;\n");
        // Each site's share of the edge, by the name asked for (SitesLimit).
        Shares(sb, i, "gb_files");
        sb.Append(i).Append("absolute_redirect off;\n");
        sb.Append(i).Append("server_tokens off;\n");
        if (marked)
        {
            sb.Append(i).Append("set $gb_root ").Append(SitesRoot).Append("/$gb_site/current;\n");
            sb.Append(i).Append("if (!-e ").Append(SitesRoot).Append("/$gb_site/").Append(SitesMark).Append("$gb_dom) {\n")
                .Append(i).Append(i).Append("set $gb_root ").Append(SitesNone).Append(";\n").Append(i).Append("}\n");
            sb.Append(i).Append("root $gb_root;\n");
        }
        else
        {
            sb.Append(i).Append("root ").Append(SitesRoot).Append("/$gb_site/current;\n");
        }
        sb.Append(i).Append("index index.html;\n");
        sb.Append(i).Append("disable_symlinks on from=$document_root;\n");
        sb.Append(i).Append("add_header Cache-Control \"public, max-age=0, must-revalidate\" always;\n");
        sb.Append(i).Append("add_header X-Content-Type-Options nosniff always;\n");
        sb.Append(i).Append("error_page 404 @gb_sites_404;\n");
        Insights(sb, i, logged ? "gb_site_view" : null);
        sb.Append(i).Append("location ~ \"(^|/)\\.(?!well-known(/|$))\" {\n").Append(i).Append(i).Append("return 404;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location / {\n").Append(i).Append(i).Append("try_files $uri $uri.html $uri/ =404;\n").Append(i).Append("}\n");
        var quiet = logged ? "access_log " + AccessLogTarget + " gb_site;\n" : "access_log off;\n";
        sb.Append(i).Append("location @gb_sites_404 {\n").Append(i).Append(i).Append(quiet)
            .Append(i).Append(i).Append("try_files /404.html @gb_sites_none;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_sites_none {\n");
        sb.Append(i).Append(i).Append(quiet);
        sb.Append(i).Append(i).Append("default_type text/html;\n");
        sb.Append(i).Append(i).Append("add_header Cache-Control \"no-store\" always;\n");
        sb.Append(i).Append(i).Append("return 404 '").Append(NothingHere).Append("';\n");
        sb.Append(i).Append("}\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>The page a name with no site (or an address a site doesn't have, without a 404.html of its own) gets.</summary>
    internal const string NothingHere =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        + "<title>Nothing here</title><style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#0f141b;color:#e6edf3;"
        + "font:16px/1.5 system-ui,-apple-system,Segoe UI,Roboto,sans-serif}main{text-align:center;padding:24px}h1{font-size:22px;margin:0 0 8px}"
        + "p{margin:0;color:#8b98a5}</style></head><body><main><h1>Nothing here</h1><p>There is no page at this address.</p></main></body></html>";

    /// <summary>
    /// An app's site at the edge: every request goes to the app, as it is. One that something applies to once the app has
    /// nothing at its address (a rewrite, cleanUrls' page.html, an error page) goes to the app first through
    /// /.gitberth-try, which hands the app's 404 (and, where an error page applies, its other errors) on to @gb_miss, as
    /// Vercel checks the app's own files first: with nothing applying there, the app's own answer comes through untouched.
    /// </summary>
    private static void Edge(StringBuilder sb, string i, Writer w, RoutingRules rules, SitePlan plan)
    {
        var pages = plan.ErrorStatuses.Count > 0;
        var others = plan.ErrorStatuses.Where(x => x != 404).ToList();
        var clean = rules.CleanUrls;
        if (plan.Tries)
        {
            // One error_page hands an answer on to the next (the app's 404, then a rule's own status or an error page).
            sb.Append(i).Append("recursive_error_pages on;\n");
            // What the request needs: the app's 404 intercepted ("-i" also its other errors, where a page applies to them).
            sb.Append(i).Append("set $gb_try \"").Append(plan.TryVariables).Append("\";\n");
            if (pages)
            {
                sb.Append(i).Append("set $gb_pages \"").Append(string.Concat(plan.ErrorStatuses.Select(x => $"${{gb_e{x}}}"))).Append("\";\n");
                sb.Append(i).Append("set $gb_ei \"\";\n");
                sb.Append(i).Append("if ($gb_pages != \"\") { set $gb_ei \"-i\"; }\n");
            }
            if (clean && (plan.AfterFiles || pages))
            {
                // cleanUrls' page.html: when anything follows it, its 404 is intercepted too.
                sb.Append(i).Append("set $gb_after \"").Append(plan.AfterFiles ? "${gb_rw}" : "").Append(pages ? "${gb_pages}" : "").Append("\";\n");
                sb.Append(i).Append("set $gb_ci \"\";\n");
                sb.Append(i).Append("if ($gb_after != \"\") { set $gb_ci \"-i\"; }\n");
            }
            sb.Append(i).Append("if ($gb_try != \"\") { rewrite ^ /.gitberth-try").Append(pages ? "$gb_ei" : "").Append(" last; }\n");
        }
        // An upload goes on to the app as it comes, as it does without the edge: the app can turn a big one away early,
        // and the edge never keeps it on disk. (A try keeps nginx's buffer: on a 404 the body goes on to what applies.)
        // A WebSocket or an event stream goes on from a location of its own, where the app may be silent for LongWait
        // ($gb_long picks it; the file looked for is never there); any other request waits ShortWait.
        sb.Append(i).Append("location / {\n").Append(i).Append(i).Append("try_files /.gitberth-none @gb_pass$gb_long;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_pass {\n").Append(i).Append(i).Append("proxy_request_buffering off;\n")
            .Append(i).Append(i).Append("proxy_pass $gb_up;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_pass1 {\n").Append(i).Append(i).Append("proxy_request_buffering off;\n")
            .Append(i).Append(i).Append("proxy_read_timeout ").Append(LongWait.ToString(CultureInfo.InvariantCulture)).Append("s;\n")
            .Append(i).Append(i).Append("proxy_send_timeout ").Append(LongWait.ToString(CultureInfo.InvariantCulture)).Append("s;\n")
            .Append(i).Append(i).Append("proxy_pass $gb_up;\n").Append(i).Append("}\n");
        if (!plan.Tries) return;

        void Intercepting(string location, string pass, bool errorPages)
        {
            sb.Append(i).Append("location = ").Append(location).Append(" {\n");
            sb.Append(i).Append(i).Append("internal;\n");
            sb.Append(i).Append(i).Append("proxy_pass ").Append(pass).Append(";\n");
            sb.Append(i).Append(i).Append("proxy_intercept_errors on;\n");
            sb.Append(i).Append(i).Append("error_page 404 = @gb_miss;\n");
            if (errorPages) foreach (var x in others) sb.Append(i).Append(i).Append("error_page ").Append(x).Append(" @gb_e").Append(x).Append(";\n");
            sb.Append(i).Append("}\n");
        }

        Intercepting("/.gitberth-try", "$gb_up$request_uri", errorPages: false);
        if (pages) Intercepting("/.gitberth-try-i", "$gb_up$request_uri", errorPages: true);

        sb.Append(i).Append("location @gb_miss {\n");
        if (clean)
            sb.Append(i).Append(i).Append("if ($gb_cl != \"\") { set $gb_cp $gb_cl; set $gb_cl \"\"; rewrite ^ /.gitberth-clean")
                .Append(plan.AfterFiles || pages ? "$gb_ci" : "").Append(" last; }\n");
        for (var n = 0; n < rules.Rewrites.Count; n++)
        {
            var r = rules.Rewrites[n];
            sb.Append(i).Append(i).Append("if ($gb_rw = \"").Append(n + 1).Append("\") { ").Append(r switch
            {
                { StatusOnly: true } => $"return {r.Status};",
                { Redirect: true } => $"return {r.Status} {w.WithArgs(r.Destination)};",
                { Status: int status } => $"set $gb_rw \"\"; return {plan.CodeFor(status)};",
                { External: true } => "set $gb_rw \"\"; rewrite ^ /.gitberth-proxy last;",
                _ => $"set $gb_rw \"\"; rewrite ^ /.gitberth-to{(pages ? "$gb_ei" : "")} last;",
            }).Append(" }\n");
        }
        if (plan.ErrorStatuses.Contains(404)) sb.Append(i).Append(i).Append("if ($gb_e404 != \"\") { return ").Append(plan.PageCode).Append("; }\n");
        sb.Append(i).Append(i).Append("return 404;\n");
        foreach (var (status, code) in plan.Inner) sb.Append(i).Append(i).Append("error_page ").Append(code).Append(" =").Append(status).Append(" @gb_go;\n");
        if (plan.ErrorStatuses.Contains(404)) sb.Append(i).Append(i).Append("error_page ").Append(plan.PageCode).Append(" =404 @gb_e404;\n");
        sb.Append(i).Append("}\n");

        if (plan.Inner.Count > 0)
        {
            // A rewrite with its own status: its error_page gave the answer the status; the destination gives the rest.
            sb.Append(i).Append("location @gb_go {\n");
            if (rules.Rewrites.Any(r => r.External)) sb.Append(i).Append(i).Append("if ($gb_px != \"\") { rewrite ^ /.gitberth-proxy last; }\n");
            sb.Append(i).Append(i).Append("proxy_pass $gb_up$gb_to;\n");
            sb.Append(i).Append("}\n");
        }
        if (clean)
        {
            // cleanUrls: /about is the app's about.html.
            sb.Append(i).Append("location = /.gitberth-clean {\n").Append(i).Append(i).Append("internal;\n")
                .Append(i).Append(i).Append("proxy_pass $gb_up$gb_cp$is_args$args;\n").Append(i).Append("}\n");
            if (plan.AfterFiles || pages) Intercepting("/.gitberth-clean-i", "$gb_up$gb_cp$is_args$args", errorPages: true);
        }
        if (rules.Rewrites.Any(r => !r.External && !r.Redirect && !r.StatusOnly && r.Status is null))
        {
            sb.Append(i).Append("location = /.gitberth-to {\n").Append(i).Append(i).Append("internal;\n")
                .Append(i).Append(i).Append("proxy_pass $gb_up$gb_to;\n").Append(i).Append("}\n");
            if (pages) Intercepting("/.gitberth-to-i", "$gb_up$gb_to", errorPages: true);
        }
        if (rules.Rewrites.Any(r => r.External)) ProxyLocation(sb, i);
        foreach (var status in plan.ErrorStatuses)
        {
            // The page for this error, a path of the app's, with the error's status.
            sb.Append(i).Append("location @gb_e").Append(status).Append(" {\n");
            sb.Append(i).Append(i).Append("set $gb_eto \"\";\n");
            for (var n = 0; n < rules.ErrorPages.Count; n++)
            {
                if (!rules.ErrorPages[n].Statuses.Contains(status)) continue;
                sb.Append(i).Append(i).Append("if ($gb_e").Append(status).Append(" = \"").Append(n + 1).Append("\") { set $gb_eto ")
                    .Append(w.WithArgs(rules.ErrorPages[n].Destination)).Append("; }\n");
            }
            sb.Append(i).Append(i).Append("if ($gb_eto = \"\") { return ").Append(status).Append("; }\n");
            sb.Append(i).Append(i).Append("proxy_pass $gb_up$gb_eto;\n");
            sb.Append(i).Append("}\n");
        }
    }

    /// <summary>Text in quotes for a directive that takes no variables (default_type): only \ and " are escaped.</summary>
    private static string Quoted(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The lowest of the codes nginx returns to itself: a rule can't answer with one of them.</summary>
    public const int FirstInnerCode = InnerCode - VercelRouting.MaxStatuses;

    /// <summary>
    /// What one of a rule's regexes may take in one request, set at its start for nginx's PCRE2 (whose own limit is 10,000,000
    /// steps): 100,000 steps and 10 MB. Gitberth's own patterns need at most about 30,000 steps and 300 KB on the longest
    /// address or header nginx takes (8 KB), measured with nginx 1.30 and PCRE2 10.49. A pattern that would backtrack on and
    /// on stops at the limit within about 4 ms (280 ms at PCRE2's own), and nginx answers that request with a 500 at once,
    /// so no single pattern can tie up the edge every app's domains go through. nginx has no limit for a request's patterns
    /// all together: each that stays under the limit costs up to about 3 ms.
    /// </summary>
    internal const string RegexLimits = "(*LIMIT_HEAP=10000)(*LIMIT_MATCH=100000)";

    // What every server with rules has: redirects stay relative (the visitor's https://), and the chains' variables may be
    // empty.
    private static void Common(StringBuilder sb, string i)
    {
        sb.Append(i).Append(Marker).Append('\n');
        sb.Append(i).Append("absolute_redirect off;\n");
        sb.Append(i).Append("uninitialized_variable_warn off;\n");
    }

    /// <summary>The first line of the image resizing Gitberth writes into a site's nginx: a Dockerfile with it serves /_vercel/image.</summary>
    public const string ImagesMarker = "# Image resizing at /_vercel/image (vercel.json's images), written by Gitberth.";

    /// <summary>
    /// The resolver line of a static site's nginx for Gitberth's image front: the container's own DNS, which nginx's entrypoint
    /// (or the functions' start script) writes from /etc/resolv.conf as the container starts; Docker's until then.
    /// </summary>
    public const string ResolverFile = "/etc/nginx/conf.d/gitberth-resolver.inc";

    /// <summary>What a site's nginx answers at /_vercel/image while Gitberth's image front can't be reached.</summary>
    internal const string ImagesDown = "Image resizing isn't running yet. Gitberth starts it with the deploy of an app whose vercel.json has images, on its own host.";

    /// <summary>
    /// /_vercel/image (vercel.json's images): the request goes to Gitberth's image front (<see cref="ImageResizing.ImageResizer"/>)
    /// before any of vercel.json's rules apply (the first of the server's rewrite directives sends it to a location of its
    /// own, so no redirect, rewrite or try of the app's takes it), with the checked config in a header and the port it came
    /// to, so the front fetches the site's own images back from whoever called it (this nginx, or at the edge the edge,
    /// which hands them on to the app). The visitor's cookies and Authorization don't go. The front's name is looked up at
    /// request time: while it isn't running the site answers 503, and nginx starts whatever.
    /// </summary>
    private static void ImageLocation(StringBuilder sb, string i, ImageResizing.ImageConfig images, bool edge)
    {
        var ii = i + i;
        sb.Append(i).Append(ImagesMarker).Append('\n');
        sb.Append(i).Append("if ($request_uri ~ \"^/_vercel/image(?:\\\\?|$)\") { rewrite ^ /.gitberth-image last; }\n");
        sb.Append(i).Append("location = /.gitberth-image {\n");
        sb.Append(ii).Append("internal;\n");
        if (!edge) sb.Append(ii).Append("include ").Append(ResolverFile).Append(";\n");
        sb.Append(ii).Append("set $gb_img \"").Append(ImageResizing.ImageResizer.FrontUrl).Append("\";\n");
        sb.Append(ii).Append("proxy_pass $gb_img/_vercel/image$is_args$args;\n");
        sb.Append(ii).Append("proxy_http_version 1.1;\n");
        sb.Append(ii).Append("proxy_set_header Connection \"\";\n");
        sb.Append(ii).Append("proxy_set_header Host $host;\n");
        var parts = images.HeaderParts;
        for (var n = 0; n < parts.Count; n++)
            sb.Append(ii).Append("proxy_set_header ").Append(ImageResizing.ImageFrontServer.ConfigHeader).Append(n == 0 ? "" : "-" + (n + 1).ToString(CultureInfo.InvariantCulture))
                .Append(" \"").Append(parts[n]).Append("\";\n");
        sb.Append(ii).Append("proxy_set_header ").Append(ImageResizing.ImageFrontServer.PortHeader).Append(" $server_port;\n");
        sb.Append(ii).Append("proxy_set_header Cookie \"\";\n");
        sb.Append(ii).Append("proxy_set_header Authorization \"\";\n");
        sb.Append(ii).Append("proxy_pass_request_body off;\n");
        sb.Append(ii).Append("proxy_set_header Content-Length \"\";\n");
        sb.Append(ii).Append("proxy_buffering on;\n");
        sb.Append(ii).Append("proxy_connect_timeout 5s;\n");
        sb.Append(ii).Append("proxy_read_timeout 60s;\n");
        sb.Append(ii).Append("proxy_intercept_errors off;\n");
        sb.Append(ii).Append("error_page 502 504 = @gb_img_down;\n");
        sb.Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_img_down {\n");
        sb.Append(ii).Append("default_type text/plain;\n");
        sb.Append(ii).Append("add_header Cache-Control \"no-store\" always;\n");
        sb.Append(ii).Append("return 503 \"").Append(ImagesDown).Append("\\n\";\n");
        sb.Append(i).Append("}\n");
    }

    private static void ProxyLocation(StringBuilder sb, string i)
    {
        // A rewrite to another site goes to the upstream of its own (ProxyTarget.Upstream), at the addresses Gitberth looked
        // up and checked are public, again every few minutes (RewriteTargets), never a name looked up here: there's no
        // resolver, so a public name that leads to a private address reaches nothing (the security review of 2026-12-17).
        // At the edge they're in its configuration; in a static site's own nginx, which its domains reach straight, in its
        // upstreams file (ProxiesFile). Its own Host and TLS name go with it.
        sb.Append(i).Append("location = /.gitberth-proxy {\n");
        sb.Append(i).Append(i).Append("internal;\n");
        sb.Append(i).Append(i).Append("proxy_pass $gb_px;\n");
        sb.Append(i).Append(i).Append("proxy_http_version 1.1;\n");
        sb.Append(i).Append(i).Append("proxy_set_header Host $gb_pxh;\n");
        sb.Append(i).Append(i).Append("proxy_ssl_server_name on;\n");
        sb.Append(i).Append(i).Append("proxy_ssl_name $gb_pxs;\n");
        sb.Append(i).Append("}\n");
    }

    /// <summary>The other sites a site's rewrites proxy to, one each, by their upstream's name.</summary>
    public static IReadOnlyList<ProxyTarget> ProxyTargets(RoutingRules rules) =>
        rules.Rewrites.Where(r => r.External).Select(r => TargetOf(r.Destination)).OfType<ProxyTarget>()
            .DistinctBy(t => t.Upstream).OrderBy(t => t.Upstream, StringComparer.Ordinal).ToList();

    /// <summary>
    /// A static site's upstreams file (<see cref="ProxiesFile"/>): each other site its rewrites proxy to, under a line that
    /// says it (<see cref="ProxiesIn"/>), at its checked addresses; one with none (a private address, a name that doesn't
    /// resolve, or none given: the image's own) is down, and answers 502.
    /// </summary>
    public static string ProxiesConfig(IReadOnlyList<ProxyTarget> targets, IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>>? addresses = null)
    {
        var sb = new StringBuilder();
        sb.Append("# The other sites this site's rewrites proxy to, at the addresses Gitberth checked: written by Gitberth. Don't edit it here.\n");
        foreach (var target in targets.DistinctBy(t => t.Upstream).OrderBy(t => t.Upstream, StringComparer.Ordinal))
        {
            sb.Append("# ").Append(target.Upstream).Append(' ').Append(target.Url).Append('\n');
            Upstream(sb, target, addresses?.GetValueOrDefault(target.Host) ?? []);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The other sites an upstreams file (or a Dockerfile that writes one) says it has (<see cref="ProxiesConfig"/>'s lines);
    /// a line whose upstream isn't its site's is left out.
    /// </summary>
    public static IReadOnlyList<ProxyTarget> ProxiesIn(string? text) =>
        (text ?? "").Split('\n').Select(l => l.TrimEnd('\r').Split(' ')).Where(w => w is ["#", _, _] && w[1].StartsWith("gbpx-", StringComparison.Ordinal))
            .Select(w => ProxyTarget.Parse(w[2]) is { } t && t.Upstream == w[1] ? t : null).OfType<ProxyTarget>()
            .DistinctBy(t => t.Upstream).OrderBy(t => t.Upstream, StringComparer.Ordinal).ToList();

    /// <summary>
    /// A Dockerfile whose upstreams file (the heredoc that writes <see cref="ProxiesFile"/>, as
    /// <see cref="DockerfileTemplates"/> writes it) gives the other sites their checked addresses: what a deploy builds in,
    /// so a static site's rewrites go somewhere from its first request, and on a server, where nothing writes them again,
    /// until its next deploy. A Dockerfile without one is as it was.
    /// </summary>
    public static string WithProxies(string dockerfile, IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>> addresses)
    {
        var start = "COPY <<'EOF' " + ProxiesFile + "\n";
        var at = dockerfile.IndexOf(start, StringComparison.Ordinal);
        if (at < 0) return dockerfile;
        var body = at + start.Length;
        var end = dockerfile.IndexOf("\nEOF\n", body - 1, StringComparison.Ordinal);
        if (end < 0) return dockerfile;
        var targets = ProxiesIn(dockerfile[body..(end + 1)]);
        return targets.Count == 0 ? dockerfile : dockerfile[..body] + ProxiesConfig(targets, addresses) + dockerfile[(end + 1)..];
    }

    /// <summary>The image's label for its upstreams (<see cref="Docker.ImageLabels.Proxies"/>): each site's URL, a space between.</summary>
    public static string ProxiesLabel(IReadOnlyList<ProxyTarget> targets) => string.Join(' ', targets.Select(t => t.Url));

    /// <summary>The other sites an image's label names; none for none, and a word that isn't one left out.</summary>
    public static IReadOnlyList<ProxyTarget> ProxiesOfLabel(string? label) =>
        (label ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ProxyTarget.Parse).OfType<ProxyTarget>()
            .DistinctBy(t => t.Upstream).OrderBy(t => t.Upstream, StringComparer.Ordinal).ToList();

    // An upstream for another site, at the addresses Gitberth checked (four at most); with none, one server that's down.
    private static void Upstream(StringBuilder sb, ProxyTarget target, IReadOnlyList<System.Net.IPAddress> addresses)
    {
        sb.Append("upstream ").Append(target.Upstream).Append(" {\n");
        foreach (var address in addresses.Take(4))
            sb.Append("    server ").Append(address.ToString()).Append(':').Append(target.Port.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        if (addresses.Count == 0) sb.Append("    server 127.0.0.1:9 down;\n");
        sb.Append("}\n");
    }

    /// <summary>
    /// The other site a rewrite's destination names in its first part (<see cref="VercelRouting.AuthorityFixed"/>), or null
    /// when it names none that can be read.
    /// </summary>
    public static ProxyTarget? TargetOf(IReadOnlyList<RoutePart> destination)
    {
        if (destination.Count == 0 || destination[0].Var is not null) return null;
        var text = destination[0].Text;
        var start = text.IndexOf("://", StringComparison.Ordinal);
        if (start <= 0) return null;
        var end = text.IndexOfAny(['/', '?', '#'], start + 3);
        try
        {
            var uri = new Uri((end < 0 ? text : text[..end]) + "/", UriKind.Absolute);
            if (uri.Scheme is not ("http" or "https") || uri.HostNameType != UriHostNameType.Dns) return null;
            return new ProxyTarget(uri.Scheme, uri.IdnHost.TrimEnd('.').ToLowerInvariant(), uri.Port);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>Headers an app sends more than once: Gitberth's are added to the app's, not put in their place.</summary>
    private static readonly HashSet<string> Additive = new(StringComparer.OrdinalIgnoreCase) { "Set-Cookie", "Link", "Vary" };

    /// <summary>What a site's locations need to know of its rules, from the server-level chains.</summary>
    /// <param name="AfterFiles">Something applies once the files (the app) have nothing at the address.</param>
    /// <param name="ErrorStatuses">The statuses with error pages.</param>
    /// <param name="Inner">The statuses rewrites answer with, each with the code nginx returns to itself for it.</param>
    /// <param name="ContentTypes">A static site's Content-Type values ($gb_ct is the number of the one that applies).</param>
    /// <param name="TryVariables">At the edge: what's set when the app's answer is to be intercepted.</param>
    /// <param name="HeaderVars">Each header a rule sets, with the variable add_header gives it (a static site's functions set them again).</param>
    private sealed record SitePlan(bool AfterFiles, IReadOnlyList<int> ErrorStatuses, IReadOnlyList<(int Status, int Code)> Inner, IReadOnlyList<string> ContentTypes,
        string TryVariables, IReadOnlyList<(string Key, string Var)> HeaderVars)
    {
        public bool Tries => TryVariables.Length > 0;

        /// <summary>The code the edge's @gb_miss returns to itself for its 404 page.</summary>
        public int PageCode => InnerCode;

        public int CodeFor(int status) => Inner.First(x => x.Status == status).Code;
    }

    /// <summary>The http-level pieces a configuration needs (maps), and its quoting: literal text, regexes and values.</summary>
    private sealed class Writer
    {
        /// <summary>The DNS server the configuration's resolver lines name.</summary>
        public string Dns { get; init; } = DockerDns;

        /// <summary>The checked public addresses of the hosts rewrites proxy to, at the edge (EdgeConfig's proxies).</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>> Proxies { get; init; } = new Dictionary<string, IReadOnlyList<System.Net.IPAddress>>();

        /// <summary>A static site's: the rewrites' upstreams are in a file of their own (<see cref="ProxiesFile"/>), not here.</summary>
        public bool UpstreamsApart { get; init; }

        // The other sites the rewrites proxy to, by their upstream's name.
        private readonly SortedDictionary<string, ProxyTarget> _targets = new(StringComparer.Ordinal);

        /// <summary>
        /// A rewrite to another site: the address to its upstream (the destination with that in place of its host), and the
        /// Host and TLS name it goes with. One whose site can't be read goes nowhere.
        /// </summary>
        public string Pinned(IReadOnlyList<RoutePart> destination)
        {
            if (TargetOf(destination) is not { } target) return " set $gb_px \"http://gbpx-none\"; set $gb_pxh \"\"; set $gb_pxs \"\";";
            _targets[target.Upstream] = target;
            var text = destination[0].Text;
            var start = text.IndexOf("://", StringComparison.Ordinal) + 3;
            var end = text.IndexOfAny(['/', '?', '#'], start);
            var parts = new List<RoutePart>(destination) { [0] = new RoutePart(target.Scheme + "://" + target.Upstream + (end < 0 ? "" : text[end..])) };
            return " set $gb_px " + WithArgs(parts) + "; set $gb_pxh " + Literal(target.HostHeader) + "; set $gb_pxs " + Literal(target.Host) + ";";
        }

        private readonly StringBuilder _maps = new();
        private bool _dollar;
        private bool _andArgs;

        public string Http()
        {
            var sb = new StringBuilder();
            // A literal $ in a value: nginx has no escape for it, so a variable holds one.
            if (_dollar) sb.Append("geo $gb_dollar {\n    default \"$\";\n}\n");
            if (_andArgs) sb.Append("map $args $gb_and_args {\n    \"\" \"\";\n    default \"&$args\";\n}\n");
            sb.Append(_maps);
            // Each other site the edge proxies to, at the addresses Gitberth checked; one with none (a private address, a name
            // that doesn't resolve) has a server that's down, and answers 502.
            if (!UpstreamsApart)
                foreach (var target in _targets.Values) Upstream(sb, target, Proxies.GetValueOrDefault(target.Host) ?? []);
            return sb.ToString();
        }

        /// <summary>
        /// The server-level chains of one site: the normalizing redirects, the header values, the redirects, the choice of
        /// what applies once the files (the app) have nothing at the address, the error pages, and cleanUrls' page.html.
        /// </summary>
        public SitePlan Rules(StringBuilder sb, string i, RoutingRules rules, int site, bool edge)
        {
            // The request's own path, as it came: raw, without the query.
            sb.Append(i).Append("set $gb_p $request_uri;\n");
            sb.Append(i).Append("if ($request_uri ~ \"^(?<gb_path>[^?]*)\\\\?\") { set $gb_p $gb_path; }\n");
            var slash = rules.TrailingSlash == true ? "/" : "";
            if (rules.CleanUrls)
            {
                sb.Append(i).Append("if ($gb_p ~ \"^/index(?:\\\\.html)?/?$\") { return 308 \"/${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_cu1>.+)/index(?:\\\\.html)?/?$\") { return 308 \"/${gb_cu1}").Append(slash).Append("${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_cu2>.*)\\\\.html/?$\") { return 308 \"/${gb_cu2}").Append(slash).Append("${is_args}${args}\"; }\n");
            }
            if (rules.TrailingSlash == true)
            {
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?!\\\\.well-known(?:/|$))(?<gb_ts1>(?:[^/]+/)*[^/.]+)$\") { return 308 \"/${gb_ts1}/${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?!\\\\.well-known(?:/|$))(?<gb_ts2>(?:[^/]+/)*[^/]+\\\\.\\\\w+)/$\") { return 308 \"/${gb_ts2}${is_args}${args}\"; }\n");
            }
            else if (rules.TrailingSlash == false)
            {
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_ts3>.*)/$\") { return 308 \"/${gb_ts3}${is_args}${args}\"; }\n");
            }

            // Every header any rule sets has a variable (and one for hits, one for errors, when the older routes' phases
            // set it there); the last rule that matches and sets it wins, as on Vercel. A static site's Content-Type is the
            // number of its value: the file is served from that value's location.
            var contentTypes = new List<string>();
            bool Typed(string key) => !edge && VercelRouting.IsContentType(key);
            var keys = rules.Headers.SelectMany(h => h.Headers).Select(h => h.Key).Where(k => !Typed(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // gb_hd (not gb_h, which a header rule's groups start with: gb_h1_1).
            string Var(string key) => $"gb_hd{site}_{keys.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) + 1}";
            static string Suffix(HeaderWhen when) => when switch { HeaderWhen.Hit => "_h", HeaderWhen.Error => "_e", _ => "" };
            bool Phased(string key, HeaderWhen when) =>
                rules.Headers.Any(r => r.When == when && r.Headers.Any(h => string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase)));
            foreach (var key in keys)
            {
                sb.Append(i).Append("set $").Append(Var(key)).Append(" \"\";\n");
                foreach (var when in new[] { HeaderWhen.Hit, HeaderWhen.Error })
                    if (Phased(key, when)) sb.Append(i).Append("set $").Append(Var(key)).Append(Suffix(when)).Append(" \"\";\n");
            }
            if (rules.Headers.Any(r => r.Headers.Any(h => Typed(h.Key)))) sb.Append(i).Append("set $gb_ct \"\";\n");
            foreach (var rule in rules.Headers)
            {
                var expected = Match(sb, i, rule.Match);
                sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") {");
                foreach (var h in rule.Headers)
                {
                    if (Typed(h.Key))
                    {
                        var text = string.Concat(h.Value.Select(p => p.Text));
                        if (!contentTypes.Contains(text, StringComparer.Ordinal)) contentTypes.Add(text);
                        sb.Append(" set $gb_ct \"").Append(contentTypes.IndexOf(text) + 1).Append("\";");
                        continue;
                    }
                    sb.Append(" set $").Append(Var(h.Key)).Append(Suffix(rule.When)).Append(' ').Append(Value(h.Value)).Append(';');
                }
                sb.Append(" }\n");
            }

            foreach (var rule in rules.Redirects)
            {
                var expected = Match(sb, i, rule.Match);
                sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") { return ").Append(rule.Status)
                    .Append(rule.StatusOnly ? "" : " " + WithArgs(rule.Destination)).Append("; }\n");
            }

            if (rules.Rewrites.Count > 0)
            {
                sb.Append(i).Append("set $gb_rw \"\";\n");
                sb.Append(i).Append("set $gb_px \"\";\n");
                if (edge) sb.Append(i).Append("set $gb_to \"\";\n");
                for (var n = 0; n < rules.Rewrites.Count; n++)
                {
                    var rule = rules.Rewrites[n];
                    var expected = Match(sb, i, rule.Match);
                    // Only the first that matches.
                    sb.Append(i).Append("set $gb_m \"${gb_m}${gb_rw}\";\n");
                    sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") { set $gb_rw \"").Append(n + 1).Append("\";");
                    if (rule.External) sb.Append(Pinned(rule.Destination));
                    else if (edge && !rule.Redirect && !rule.StatusOnly) sb.Append(" set $gb_to ").Append(WithArgs(rule.Destination)).Append(';');
                    sb.Append(" }\n");
                }
            }

            // An error page per status: the first page for it whose address matches.
            var errorStatuses = rules.ErrorPages.SelectMany(e => e.Statuses).Distinct().Order().ToList();
            foreach (var status in errorStatuses)
            {
                sb.Append(i).Append("set $gb_e").Append(status).Append(" \"\";\n");
                for (var n = 0; n < rules.ErrorPages.Count; n++)
                {
                    if (!rules.ErrorPages[n].Statuses.Contains(status)) continue;
                    var expected = Match(sb, i, rules.ErrorPages[n].Match);
                    sb.Append(i).Append("set $gb_m \"${gb_m}${gb_e").Append(status).Append("}\";\n");
                    sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") { set $gb_e").Append(status).Append(" \"").Append(n + 1).Append("\"; }\n");
                }
            }

            // cleanUrls at the edge: an address without an extension may be the app's page.html, tried on the app's 404. A
            // page answers GET and HEAD only, so anything else (an upload, say) goes straight to the app, streamed as it comes.
            if (edge && rules.CleanUrls)
            {
                sb.Append(i).Append("set $gb_cl \"\";\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_cl1>(?:[^/]+/)*[^/.]+)").Append(rules.TrailingSlash == true ? "/" : "")
                    .Append("$\") { set $gb_cl \"/${gb_cl1}.html\"; }\n");
                sb.Append(i).Append("if ($request_method !~ \"^(?:GET|HEAD)$\") { set $gb_cl \"\"; }\n");
            }

            var headerVars = new List<(string Key, string Var)>();
            foreach (var key in keys)
            {
                var hit = Phased(key, HeaderWhen.Hit);
                var error = Phased(key, HeaderWhen.Error);
                var shown = Var(key);
                if (hit || error)
                {
                    // Hits and errors are told apart by the answer's status, once nginx sends it.
                    var chosen = Var(key).Replace("gb_hd", "gb_hx", StringComparison.Ordinal);
                    var hitValue = hit ? Fallback(chosen + "h", Var(key) + "_h", Var(key)) : Var(key);
                    var errorValue = error ? Fallback(chosen + "e", Var(key) + "_e", Var(key)) : Var(key);
                    _maps.Append("map $status $").Append(chosen).Append(" {\n    volatile;\n    ~^[45] $").Append(errorValue).Append(";\n    default $")
                        .Append(hitValue).Append(";\n}\n");
                    shown = chosen;
                }
                headerVars.Add((key, shown));
                if (!edge || Additive.Contains(key))
                {
                    // In a static site, and for a header an app sends more than once, Gitberth's is added.
                    sb.Append(i).Append("add_header ").Append(key).Append(" $").Append(shown).Append(" always;\n");
                    continue;
                }
                // At the edge, a rule's header takes the place of the app's own, which comes through when no rule sets it.
                var replaced = Var(key).Replace("gb_hd", "gb_hv", StringComparison.Ordinal);
                _maps.Append("map $").Append(shown).Append(" $").Append(replaced).Append(" {\n").Append(hit || error ? "    volatile;\n" : "")
                    .Append("    \"\" $upstream_http_").Append(key.ToLowerInvariant().Replace('-', '_')).Append(";\n    default $").Append(shown).Append(";\n}\n");
                sb.Append(i).Append("proxy_hide_header ").Append(key).Append(";\n");
                sb.Append(i).Append("add_header ").Append(key).Append(" $").Append(replaced).Append(" always;\n");
            }

            // The codes nginx returns to itself: the edge's 404 page first, then each status a rewrite answers with.
            var statuses = rules.Rewrites.Where(r => r is { Status: not null, Redirect: false, StatusOnly: false }).Select(r => r.Status!.Value).Distinct().ToList();
            var first = edge && errorStatuses.Contains(404) ? InnerCode - 1 : InnerCode;
            var inner = statuses.Select((status, n) => (status, first - n)).ToList();
            var tries = !edge ? "" : (rules.Rewrites.Count > 0 ? "${gb_rw}" : "") + (rules.CleanUrls ? "${gb_cl}" : "")
                + string.Concat(errorStatuses.Select(x => $"${{gb_e{x}}}"));
            return new SitePlan(rules.Rewrites.Count > 0, errorStatuses, inner, contentTypes, tries, headerVars);
        }

        private int _functionHeaders;

        /// <summary>
        /// A header a rule sets, for a function's answer: the rule's value when it applies, else the function's own (a map
        /// from <paramref name="shown"/>, the rule's variable, to the upstream's header). Returns the map's variable.
        /// </summary>
        public string FunctionHeader(string key, string shown)
        {
            var name = "gb_fnh" + (++_functionHeaders).ToString(CultureInfo.InvariantCulture);
            _maps.Append("map $").Append(shown).Append(" $").Append(name).Append(" {\n    volatile;\n    \"\" $upstream_http_")
                .Append(key.ToLowerInvariant().Replace('-', '_')).Append(";\n    default $").Append(shown).Append(";\n}\n");
            return name;
        }

        // A value that's another's when it's empty: map from to fallback.
        private string Fallback(string name, string from, string fallback)
        {
            _maps.Append("map $").Append(from).Append(" $").Append(name).Append(" {\n    volatile;\n    \"\" $").Append(fallback).Append(";\n    default $")
                .Append(from).Append(";\n}\n");
            return name;
        }

        /// <summary>
        /// A rule's chain: $gb_m gets "p" when the path matches, a letter for each has item that's there, and an "x" for each
        /// missing item that's there. Returns what $gb_m is when the rule applies.
        /// </summary>
        private string Match(StringBuilder sb, string i, RouteMatch match)
        {
            sb.Append(i).Append("# ").Append(Comment(match.Source)).Append('\n');
            sb.Append(i).Append("set $gb_m \"\";\n");
            sb.Append(i).Append("if ($gb_p ~ ").Append(Regex(match.Regex)).Append(") { set $gb_m \"p\"; }\n");
            var expected = new StringBuilder("p");
            var letter = 'a';
            foreach (var c in match.Has)
            {
                Condition(sb, i, c, letter.ToString());
                expected.Append(letter++);
            }
            foreach (var c in match.Missing) Condition(sb, i, c, "x");
            return expected.ToString();
        }

        // $gb_v is the item's value and $gb_x "1" when it's there; the item's test adds its mark when it's there and its
        // value matches. (A regex's own ^ is the value's start.)
        private void Condition(StringBuilder sb, string i, RouteCondition c, string mark)
        {
            if (c.Field == RouteField.Method)
            {
                sb.Append(i).Append("if ($request_method ~ ").Append(Regex("^(?:" + c.Regex + ")$")).Append(") { set $gb_m \"${gb_m}").Append(mark).Append("\"; }\n");
                return;
            }
            sb.Append(i).Append("set $gb_v \"\";\n");
            sb.Append(i).Append("set $gb_x \"\";\n");
            switch (c.Field)
            {
                case RouteField.Host:
                    sb.Append(i).Append("set $gb_v $host;\n");
                    sb.Append(i).Append("set $gb_x \"1\";\n");
                    break;
                case RouteField.Header:
                    var header = "$http_" + c.Key!.Replace('-', '_');
                    sb.Append(i).Append("if (").Append(header).Append(" != \"\") { set $gb_v ").Append(header).Append("; set $gb_x \"1\"; }\n");
                    break;
                case RouteField.Query:
                    sb.Append(i).Append("if ($args ~ ").Append(Regex($"(?:^|&){VercelRouting.EscapeString(c.Key!)}(?:=(?<{c.Capture}>[^&]*))?(?:&|$)"))
                        .Append(") { set $gb_v $").Append(c.Capture).Append("; set $gb_x \"1\"; }\n");
                    break;
                case RouteField.Cookie:
                    sb.Append(i).Append("if ($http_cookie ~ ").Append(Regex($"(?:^|;\\s*){VercelRouting.EscapeString(c.Key!)}=(?<{c.Capture}>[^;]*)"))
                        .Append(") { set $gb_v $").Append(c.Capture).Append("; set $gb_x \"1\"; }\n");
                    break;
            }
            if (c.Regex is null)
            {
                sb.Append(i).Append("if ($gb_x) { set $gb_m \"${gb_m}").Append(mark).Append("\"; }\n");
                return;
            }
            sb.Append(i).Append("set $gb_t \"\";\n");
            sb.Append(i).Append("if ($gb_v ~ ").Append(Regex("^(?:" + c.Regex + ")$")).Append(") { set $gb_t $gb_x; }\n");
            sb.Append(i).Append("if ($gb_t) { set $gb_m \"${gb_m}").Append(mark).Append("\"; }\n");
        }

        /// <summary>A destination with the request's query kept: after the destination's own, before its fragment.</summary>
        public string WithArgs(IReadOnlyList<RoutePart> parts)
        {
            var before = new List<RoutePart>();
            var after = new List<RoutePart>();
            foreach (var part in parts)
            {
                if (after.Count > 0 || (part.Var is null && part.Text.Contains('#')))
                {
                    if (after.Count == 0)
                    {
                        var at = part.Text.IndexOf('#');
                        before.Add(new RoutePart(part.Text[..at]));
                        after.Add(new RoutePart(part.Text[at..]));
                    }
                    else after.Add(part);
                    continue;
                }
                before.Add(part);
            }
            var hasQuery = before.Any(p => p.Var is null && p.Text.Contains('?'));
            if (hasQuery) _andArgs = true;
            var value = Value(before);
            return value[..^1] + (hasQuery ? "${gb_and_args}" : "${is_args}${args}") + Value(after)[1..];
        }

        /// <summary>A complex value in quotes: text as it is, variables as ${name}.</summary>
        public string Value(IEnumerable<RoutePart> parts)
        {
            var sb = new StringBuilder("\"");
            foreach (var part in parts)
            {
                if (part.Var is { } v) sb.Append("${").Append(v).Append('}');
                else sb.Append(Text(part.Text));
            }
            return sb.Append('"').ToString();
        }

        /// <summary>Plain text as a quoted complex value.</summary>
        public string Literal(string text) => "\"" + Text(text) + "\"";

        private string Text(string text)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (c == '$')
                {
                    _dollar = true;
                    sb.Append("${gb_dollar}");
                }
                else if (c is '\\' or '"') sb.Append('\\').Append(c);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>A rule's regex in quotes, for nginx's parser to give back exactly, with PCRE2's limits first (<see cref="RegexLimits"/>).</summary>
        private static string Regex(string regex) => "\"" + (RegexLimits + regex).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // A source in a comment line: one line, printable.
        private static string Comment(string source)
        {
            var clean = new string(source.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            return clean.Length > 120 ? clean[..120] + "…" : clean;
        }
    }
}
