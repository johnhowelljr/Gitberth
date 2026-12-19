using System.Globalization;
using System.Text;

namespace Gitberth.Detection;

/// <summary>A site Gitberth's edge serves: a host name, and either a redirect of the whole host or an app with its rules.</summary>
/// <param name="RedirectTo">The host this one answers 308 to, on https with the path and query kept; null for an app.</param>
/// <param name="Upstream">Where the app is, as the edge reaches it: http://name:port.</param>
public sealed record EdgeSite(string Host, string? RedirectTo, string? Upstream = null, RoutingRules? Rules = null);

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
    public static string StaticConfig(RoutingRules rules, bool spaFallback)
    {
        // Its rewrites' upstreams are in their own file (ProxiesFile), which Gitberth writes again in its container.
        var w = new Writer { UpstreamsApart = true };
        var body = new StringBuilder();
        const string i = "    ";
        body.Append(i).Append("listen 80;\n");
        body.Append(i).Append("root ").Append(Root).Append(";\n");
        body.Append(i).Append("index index.html;\n");
        Common(body, i);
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
        return w.Http() + "server {\n" + body + "}\n";
    }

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
    /// served from the edge's own copy of them (<see cref="SitesServer(IReadOnlyList{string})"/>).
    /// </param>
    /// <param name="proxies">
    /// The public addresses Gitberth checked of each host a rewrite proxies to (<see cref="Domains.RewriteTargets"/>): a
    /// host with none, or none here, reaches nothing.
    /// </param>
    public static string EdgeConfig(IReadOnlyList<EdgeSite> sites, string dns = DockerDns, IReadOnlyList<string>? filesDomains = null,
        IReadOnlyDictionary<string, IReadOnlyList<System.Net.IPAddress>>? proxies = null)
    {
        var w = new Writer { Dns = dns, Proxies = proxies ?? new Dictionary<string, IReadOnlyList<System.Net.IPAddress>>() };
        var servers = new StringBuilder();
        if (filesDomains is { Count: > 0 }) servers.Append(SitesServer(filesDomains));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var s = 0;
        foreach (var site in sites.OrderBy(x => x.Host, StringComparer.Ordinal))
        {
            if (!seen.Add(site.Host)) continue;
            s++;
            const string i = "    ";
            servers.Append("server {\n");
            servers.Append(i).Append("listen 80;\n");
            servers.Append(i).Append("server_name ").Append(site.Host).Append(";\n");
            servers.Append(i).Append("access_log off;\n");
            if (site.RedirectTo is { } target)
            {
                servers.Append(i).Append("return 308 ").Append(w.Value([new RoutePart($"https://{target}"), RoutePart.Of("request_uri")])).Append(";\n");
                servers.Append("}\n");
                continue;
            }
            Common(servers, i);
            servers.Append(i).Append("client_max_body_size 0;\n");
            servers.Append(i).Append("proxy_http_version 1.1;\n");
            servers.Append(i).Append("proxy_set_header Host $host;\n");
            servers.Append(i).Append("proxy_set_header Upgrade $http_upgrade;\n");
            servers.Append(i).Append("proxy_set_header Connection $gb_connection;\n");
            servers.Append(i).Append("proxy_buffering off;\n");
            servers.Append(i).Append("proxy_read_timeout 3600s;\n");
            servers.Append(i).Append("proxy_send_timeout 3600s;\n");
            servers.Append(i).Append("proxy_redirect off;\n");
            servers.Append(i).Append("set $gb_up ").Append(w.Literal(site.Upstream ?? "http://127.0.0.1:9")).Append(";\n");
            var rules = site.Rules ?? RoutingRules.None;
            var plan = w.Rules(servers, i, rules, s, edge: true);
            Edge(servers, i, w, rules, plan);
            servers.Append("}\n");
        }
        var longest = seen.Count == 0 ? 0 : seen.Max(h => h.Length);
        var http = new StringBuilder();
        http.Append("# Gitberth's edge: written by Gitberth, and reloaded on every change. Don't edit it here.\n");
        http.Append(Resolver(dns)).Append('\n');
        if (longest > 40) http.Append("server_names_hash_bucket_size ").Append(longest > 200 ? 512 : longest > 100 ? 256 : 128).Append(";\n");
        http.Append("map $http_upgrade $gb_connection {\n    default upgrade;\n    \"\" close;\n}\n");
        http.Append(w.Http());
        http.Append("server {\n    listen 80 default_server;\n    access_log off;\n    return 404;\n}\n");
        return http.ToString() + servers;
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
    public static string SitesServer(IReadOnlyList<string> domains)
    {
        const string i = "    ";
        var names = domains.Select(d => System.Text.RegularExpressions.Regex.Escape(d.ToLowerInvariant()).Replace("\"", "")).Distinct(StringComparer.Ordinal).ToList();
        var marked = names.Count > 1;
        var sb = new StringBuilder();
        sb.Append("log_format gb_visit '';\n");
        sb.Append("server {\n");
        sb.Append(i).Append("listen 80;\n");
        sb.Append(i).Append("server_name \"~^(?<gb_site>[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)\\.")
            .Append(marked ? "(?<gb_dom>" + string.Join('|', names) + ")" : names[0]).Append("$\";\n");
        sb.Append(i).Append("access_log ").Append(SitesVisits).Append("/$gb_site gb_visit;\n");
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
        sb.Append(i).Append("location ~ \"(^|/)\\.(?!well-known(/|$))\" {\n").Append(i).Append(i).Append("return 404;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location / {\n").Append(i).Append(i).Append("try_files $uri $uri.html $uri/ =404;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_sites_404 {\n").Append(i).Append(i).Append("access_log off;\n")
            .Append(i).Append(i).Append("try_files /404.html @gb_sites_none;\n").Append(i).Append("}\n");
        sb.Append(i).Append("location @gb_sites_none {\n");
        sb.Append(i).Append(i).Append("access_log off;\n");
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
        sb.Append(i).Append("location / {\n").Append(i).Append(i).Append("proxy_request_buffering off;\n")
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
    private sealed record SitePlan(bool AfterFiles, IReadOnlyList<int> ErrorStatuses, IReadOnlyList<(int Status, int Code)> Inner, IReadOnlyList<string> ContentTypes,
        string TryVariables)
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
            return new SitePlan(rules.Rewrites.Count > 0, errorStatuses, inner, contentTypes, tries);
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
