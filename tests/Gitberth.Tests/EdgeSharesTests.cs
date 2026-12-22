using System.Text;
using System.Text.RegularExpressions;
using Gitberth.Detection;
using Gitberth.Domains;

namespace Gitberth.Tests;

/// <summary>
/// What no one app or visitor can take of Gitberth's edge, and what its log never keeps (the security review of
/// 2026-12-21): its own nginx.conf, each domain's and each visitor's share, the waits for an app, and a visitor's network
/// in the log in place of their address.
/// </summary>
public sealed class EdgeSharesTests
{
    private static readonly EdgeGuard Guard = new("gitberth:8080", "edge-key");

    // An app's server, its gate's and the inner one behind a gate, a redirect, and the sites of files with a guarded one.
    private static string Config() => NginxRouting.EdgeConfig(
    [
        new EdgeSite("inkwell.example.com", null, "http://gb-inkwell:3000", AppId: 1, Logged: true),
        new EdgeSite("www.inkwell.example.com", "inkwell.example.com"),
        new EdgeSite("lanternworks.example.com", null, "http://gb-lanternworks:8080", AppId: 2, Logged: true, Guard: "a2"),
    ], filesDomains: ["example.net"], sitesLogged: true, guard: Guard, guardedFiles: [("harborlab.example.net", "s5")]);

    // Each server block of the configuration, whole.
    private static List<string> Servers(string config)
    {
        var servers = new List<string>();
        foreach (Match m in Regex.Matches(config, @"(?m)^server \{\n.*?^\}\n", RegexOptions.Singleline)) servers.Add(m.Value);
        return servers;
    }

    private static string ServerOf(string config, string listen, string name) =>
        Servers(config).Single(s => s.Contains("    listen " + listen + ";\n", StringComparison.Ordinal) && s.Contains("server_name " + name, StringComparison.Ordinal)
            && !s.Contains("return 308", StringComparison.Ordinal));

    [Fact]
    public void The_edge_runs_an_nginx_conf_of_its_own_with_room_for_every_domain()
    {
        // The image's own nginx.conf: 1,024 connections a worker, no file limit to match, and a default log of every request
        // with the address it came from.
        var main = EdgeService.MainConfig;
        Assert.Contains("events {\n    worker_connections 16384;\n}\n", main, StringComparison.Ordinal);
        Assert.Contains("worker_rlimit_nofile 65536;\n", main, StringComparison.Ordinal);
        Assert.Contains("    access_log off;\n", main, StringComparison.Ordinal);
        Assert.Contains("    client_header_timeout 15s;\n", main, StringComparison.Ordinal);
        Assert.DoesNotContain("$remote_addr", main, StringComparison.Ordinal);
        // As the image's: the user, the pid file a reload reads, and the include the check swaps.
        Assert.Contains("user nginx;\n", main, StringComparison.Ordinal);
        Assert.Contains("pid /run/nginx.pid;\n", main, StringComparison.Ordinal);
        Assert.Contains("    include /etc/nginx/conf.d/*.conf;\n", main, StringComparison.Ordinal);

        // It goes with every configuration pushed, both checked, and both put back when nginx refuses.
        var input = EdgeService.PushInput("server { listen 80; }\n");
        var first = input.IndexOf('\n');
        Assert.Equal(main, Encoding.UTF8.GetString(Convert.FromBase64String(input[..first])));
        Assert.Equal("server { listen 80; }\n", input[(first + 1)..]);
        Assert.Contains("m=/etc/nginx/nginx.conf", EdgeService.Push, StringComparison.Ordinal);
        Assert.Contains("cp /tmp/gitberth-nginx.prev \"$m\"; cp /tmp/gitberth-edge.prev \"$f\"", EdgeService.Push, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_domain_and_each_visitor_has_a_share_of_the_edge()
    {
        // No limit at all: 2,000 slow requests from one client held every connection, and every domain answered 502.
        var config = Config();
        Assert.Contains("limit_conn_zone $gb_lvis zone=gb_person:16m;\n", config, StringComparison.Ordinal);
        Assert.Contains("limit_conn_zone $server_name zone=gb_domain:16m;\n", config, StringComparison.Ordinal);
        Assert.Contains("limit_conn_zone $gb_lfiles zone=gb_files:16m;\n", config, StringComparison.Ordinal);
        Assert.Contains("\nlimit_conn gb_person 512;\n", config, StringComparison.Ordinal);
        Assert.Contains("limit_conn_status 503;\n", config, StringComparison.Ordinal);

        const string Site = "    limit_conn gb_domain 2048;\n    limit_conn gb_person 512;\n";
        // An app's own server, and a guarded app's gate, count both (a server with a limit of its own doesn't take the
        // http level's); the server behind the gate counts neither again.
        Assert.Contains(Site, ServerOf(config, "80", "inkwell.example.com"), StringComparison.Ordinal);
        Assert.Contains(Site, ServerOf(config, "80", "lanternworks.example.com"), StringComparison.Ordinal);
        Assert.Contains(NginxRouting.GateMarker, ServerOf(config, "80", "lanternworks.example.com"), StringComparison.Ordinal);
        Assert.DoesNotContain("limit_conn", ServerOf(config, "127.0.0.1:8190", "lanternworks.example.com"), StringComparison.Ordinal);
        Assert.Contains(Site, ServerOf(config, "80", "harborlab.example.net"), StringComparison.Ordinal);
        // The sites of files: each by the name asked for.
        var files = Servers(config).Single(s => s.Contains("(?<gb_site>", StringComparison.Ordinal));
        Assert.Contains("    limit_conn gb_files 2048;\n    limit_conn gb_person 512;\n", files, StringComparison.Ordinal);
        // Without sites of files, no zone for them.
        Assert.DoesNotContain("gb_files", NginxRouting.EdgeConfig([new EdgeSite("inkwell.example.com", null, "http://gb-inkwell:3000")]), StringComparison.Ordinal);
    }

    [Fact]
    public void A_request_waits_two_minutes_for_the_app_and_a_websocket_or_an_event_stream_an_hour()
    {
        // Every request could hold its connections for an hour, as long as the app sent a byte now and then.
        var app = ServerOf(Config(), "80", "inkwell.example.com");
        Assert.Contains("    proxy_read_timeout 120s;\n    proxy_send_timeout 120s;\n", app, StringComparison.Ordinal);
        Assert.Contains("    location / {\n        try_files /.gitberth-none @gb_pass$gb_long;\n    }\n", app, StringComparison.Ordinal);
        Assert.Contains("    location @gb_pass {\n        proxy_request_buffering off;\n        proxy_pass $gb_up;\n    }\n", app, StringComparison.Ordinal);
        Assert.Contains("    location @gb_pass1 {\n        proxy_request_buffering off;\n        proxy_read_timeout 3600s;\n        proxy_send_timeout 3600s;\n        proxy_pass $gb_up;\n    }\n",
            app, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Matches(app, "3600s").Count / 2);

        var map = Map(NginxRouting.EdgeMaps, "\"$http_upgrade|$http_accept\" $gb_long");
        Assert.Equal("1", map("websocket|*/*"));
        Assert.Equal("1", map("|text/event-stream"));
        Assert.Equal("1", map("|Text/Event-Stream, */*;q=0.1"));
        Assert.Equal("", map("|text/html,application/xhtml+xml"));
        Assert.Equal("", map("|"));
    }

    [Fact]
    public void The_log_has_a_visitors_network_never_their_address_and_a_posted_view_only_its_page()
    {
        // Every request's raw address went to the edge's output, which Docker keeps on the host's disk.
        Assert.Contains("\"ip\":\"$gb_lnet\"", NginxRouting.AppLogFormat, StringComparison.Ordinal);
        foreach (var format in new[] { NginxRouting.AppLogFormat, NginxRouting.SiteLogFormat, NginxRouting.AppViewLogFormat, NginxRouting.SiteViewLogFormat })
        {
            Assert.DoesNotContain("$gb_lip", format, StringComparison.Ordinal);
            Assert.DoesNotContain("$remote_addr", format, StringComparison.Ordinal);
            Assert.DoesNotContain("$request_body", format, StringComparison.Ordinal);
            Assert.DoesNotContain("$http_x_forwarded_for", format, StringComparison.Ordinal);
        }
        Assert.Contains("\"vb\":\"$gb_lvb\"", NginxRouting.AppViewLogFormat, StringComparison.Ordinal);

        var network = Map(NginxRouting.EdgeMaps, "$gb_lip $gb_lnet");
        Assert.Equal("203.0.113.0", network("203.0.113.45"));
        Assert.Equal("198.51.100.0", network("::ffff:198.51.100.7"));
        Assert.Equal("2001:db8:abcd::", network("2001:db8:abcd:12:34:56:78:9a"));
        Assert.Equal("2001:db8:abcd::", network("2001:db8:abcd::1"));
        Assert.Equal("2001:db8::", network("2001:db8::7"));
        Assert.Equal("2001::", network("2001::7"));
        Assert.Equal("", network("not an address"));

        var view = Map(NginxRouting.EdgeMaps, "$request_body $gb_lvb");
        Assert.Equal("{\"o\":\"https://inkwell.example.com/pricing\"}", view("{\"o\":\"https://inkwell.example.com/pricing\",\"ts\":1766275200123}"));
        // Its query, a fragment, and anything else in the body stay out.
        Assert.Equal("{\"o\":\"https://inkwell.example.com/a\"}", view("{\"o\":\"https://inkwell.example.com/a?email=someone@example.com\",\"ts\":1}"));
        Assert.Equal("{\"o\":\"/b\"}", view("{\"o\":\"/b#top\"}"));
        // JSON with spaces, as other clients write it, too.
        Assert.Equal("{\"o\":\"https://inkwell.example.com/spa\"}", view(" { \"o\" : \"https://inkwell.example.com/spa?step=2\", \"r\": \"https://inkwell.example.com/\"}"));
        // A JSON escape ends it there (the script sends a URL's own escaping, %, so a page has none).
        Assert.Equal("{\"o\":\"/caf%C3%A9\"}", view("{\"o\":\"/caf%C3%A9\",\"r\":\"https://elsewhere.example.org/?q=1\"}"));
        Assert.Equal("{\"o\":\"/caf\"}", view("{\"o\":\"/caf\\u00e9\"}"));
        Assert.Equal("", view("{\"r\":\"https://elsewhere.example.org/\",\"o\":\"/c\"}"));
        Assert.Equal("", view("not json"));
        Assert.Equal(2048 + "{\"o\":\"\"}".Length, view("{\"o\":\"/" + new string('x', 5000) + "\"}").Length);
    }

    [Fact]
    public void No_pattern_of_the_edges_maps_repeats_a_group_more_often_than_pcre2_takes()
    {
        // (?:a|b){1,2048} was refused by nginx's PCRE2 ("regular expression is too large": a group is copied once for each
        // repeat), so the whole configuration was refused and the edge kept its old one. A class may repeat as often as it
        // needs ([^"]{1,2048}); a group only a few times.
        foreach (Match m in Regex.Matches(NginxRouting.EdgeMaps + NginxRouting.SitesLimit, @"\)\{(\d+)(?:,(\d+))?\}"))
            Assert.True(int.Parse(m.Groups[m.Groups[2].Success ? 2 : 1].Value, System.Globalization.CultureInfo.InvariantCulture) <= 64, m.Value);
    }

    [Fact]
    public void A_visitor_is_their_address_an_ipv6_one_by_its_64_and_nobody_on_the_edges_inner_ports()
    {
        var visitor = Map(NginxRouting.EdgeMaps, "\"$server_port|$gb_lip\" $gb_lvis");
        Assert.Equal("203.0.113.45", visitor("80|203.0.113.45"));
        Assert.Equal("2001:db8:1:2:", visitor("80|2001:db8:1:2:3:4:5:6"));
        Assert.Equal("2001:db8:1:2:", visitor("80|2001:db8:1:2::9"));
        Assert.Equal("2001:db8::", visitor("80|2001:db8::9"));
        // Behind a gate, and the views' loop: counted at the front already.
        Assert.Equal("", visitor("8190|203.0.113.45"));
        Assert.Equal("", visitor("8189|203.0.113.45"));
        var files = Map(NginxRouting.SitesLimit, "\"$server_port|$host\" $gb_lfiles");
        Assert.Equal("harborlab.example.net", files("80|harborlab.example.net"));
        Assert.Equal("", files("8190|harborlab.example.net"));
    }

    // One of the configuration's maps as nginx runs it: its first pattern that matches gives its value (its named groups
    // filled in), else its default. nginx's quotes are read as nginx reads them (\" a quote, \\ a backslash).
    private static Func<string, string> Map(string config, string head)
    {
        var start = config.IndexOf("map " + head + " {\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "no map " + head);
        var body = config[(config.IndexOf('\n', start) + 1)..config.IndexOf("\n}", start, StringComparison.Ordinal)];
        var entries = new List<(Regex? Pattern, string Value)>();
        var fallback = "";
        foreach (var line in body.Split('\n'))
        {
            var words = Words(line.Trim().TrimEnd(';'));
            if (words.Count != 2) continue;
            if (words[0] == "default") fallback = words[1];
            else if (words[0].StartsWith('~'))
            {
                var insensitive = words[0].StartsWith("~*", StringComparison.Ordinal);
                entries.Add((new Regex(words[0][(insensitive ? 2 : 1)..], insensitive ? RegexOptions.IgnoreCase : RegexOptions.None), words[1]));
            }
        }
        return input =>
        {
            foreach (var (pattern, value) in entries)
                if (pattern!.Match(input) is { Success: true } m)
                    return Regex.Replace(value, @"\$\{?([a-z0-9_]+)\}?", v => m.Groups[v.Groups[1].Value].Value);
            return fallback;
        };
    }

    // A line's words, a quoted one unquoted as nginx does.
    private static List<string> Words(string line)
    {
        var words = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == ' ') { i++; continue; }
            var word = new StringBuilder();
            if (line[i] == '"')
            {
                i++;
                while (i < line.Length && line[i] != '"')
                {
                    if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\' or '\'') { word.Append(line[i + 1]); i += 2; continue; }
                    word.Append(line[i++]);
                }
                i++;
            }
            else while (i < line.Length && line[i] != ' ') word.Append(line[i++]);
            words.Add(word.ToString());
        }
        return words;
    }
}
