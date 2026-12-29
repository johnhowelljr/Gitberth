using System.Text.Json.Nodes;
using Gitberth.Analytics;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Logs;
using Gitberth.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Every domain through Gitberth's edge, and its traffic counted: the edge's configuration for every kind of app, the
/// move onto the edge and its checks, the switches, the access log's lines, and what analytics.db keeps of them.
/// </summary>
public sealed class EdgeAnalyticsTests : IDisposable
{
    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gb-analytics-" + Guid.NewGuid().ToString("N")[..8]);

    public EdgeAnalyticsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- the edge's configuration ----

    [Fact]
    public void An_app_without_rules_gets_a_kept_alive_upstream_the_visitors_headers_and_its_own_access_log()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("inkwell.example.com", null, "http://gb-inkwell:3000", null, 7, Logged: true)]);
        var (name, server) = NginxRouting.UpstreamOf("http://gb-inkwell:3000")!.Value;
        Assert.Equal("gb-inkwell:3000 resolve", server);
        Assert.Contains($"upstream {name} {{\n    zone {name} 64k;\n    server gb-inkwell:3000 resolve;\n    keepalive 16;\n}}\n", conf);
        Assert.Contains($"set $gb_up \"http://{name}\";", conf);
        // As the tunnel sent them, or the edge's own; keep-alive unless it's a WebSocket's upgrade.
        Assert.Contains("proxy_set_header X-Forwarded-For $gb_xff;", conf);
        Assert.Contains("proxy_set_header X-Forwarded-Proto $gb_xfp;", conf);
        Assert.Contains("proxy_set_header X-Forwarded-Host $gb_xfh;", conf);
        Assert.Contains("map $http_upgrade $gb_connection {\n    default upgrade;\n    \"\" \"\";\n}", conf);
        Assert.Contains("proxy_buffering off;", conf);
        Assert.Contains("client_max_body_size 0;", conf);
        Assert.Contains("proxy_read_timeout 3600s;", conf);
        Assert.Contains("large_client_header_buffers 4 32k;", conf);
        // Its lines carry its id, set in its own server block.
        Assert.Contains("server_name inkwell.example.com;\n    access_log /dev/stdout gb_app;\n    set $gb_app \"7\";", conf);
        Assert.Contains(NginxRouting.AppLogFormat, conf);
        Assert.Contains("\"p\":\"$gb_lpath\"", NginxRouting.AppLogFormat);
        Assert.StartsWith("log_format gb_app escape=json '{\"t\":$msec,\"app\":\"$gb_app\",", NginxRouting.AppLogFormat);
        // The default server never logs, and no rule's machinery is there without rules.
        Assert.Contains("server {\n    listen 80 default_server;\n    access_log off;\n    return 404;\n}", conf);
        Assert.DoesNotContain(".gitberth-try", conf);
    }

    [Fact]
    public void An_app_not_counted_logs_nothing_and_an_app_on_a_server_is_reached_at_its_address()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("harbor.example.com", null, "http://10.1.1.50:3000", null, 3, Logged: false)]);
        Assert.Contains("server_name harbor.example.com;\n    access_log off;", conf);
        Assert.DoesNotContain("log_format gb_app", conf);
        // An address is used as it is: nothing to look up again.
        Assert.Contains("    server 10.1.1.50:3000;\n", conf);
        Assert.Null(NginxRouting.UpstreamOf("https://gb-x:443"));
        Assert.Null(NginxRouting.UpstreamOf("http://gb-x:3000/path"));
    }

    [Fact]
    public void An_app_with_rules_keeps_them_at_the_edge_through_its_upstream_and_a_www_redirect_logs_for_its_app()
    {
        var rules = VercelRouting.Parse("""{"redirects":[{"source":"/old","destination":"/new"}],"rewrites":[{"source":"/a","destination":"/b"}]}""");
        var conf = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", rules, 4, Logged: true),
            new EdgeSite("www.shop.example.com", "shop.example.com", AppId: 4, Logged: true)]);
        var (name, _) = NginxRouting.UpstreamOf("http://gb-shop:3000")!.Value;
        Assert.Contains($"set $gb_up \"http://{name}\";", conf);
        Assert.Contains(".gitberth-try", conf);
        Assert.Contains("server_name www.shop.example.com;\n    access_log /dev/stdout gb_app;\n    set $gb_app \"4\";\n    return 308", conf);
    }

    [Fact]
    public void The_sites_of_files_log_their_requests_and_their_404s_when_counted()
    {
        var conf = NginxRouting.EdgeConfig([], filesDomains: ["example.net"], sitesLogged: true);
        Assert.Contains(NginxRouting.SiteLogFormat, conf);
        Assert.Contains("    access_log /srv/sites/.visits/$gb_site gb_visit;\n    access_log /dev/stdout gb_site;\n", conf);
        Assert.Contains("location @gb_sites_404 {\n        access_log /dev/stdout gb_site;", conf);
        Assert.Contains("location @gb_sites_none {\n        access_log /dev/stdout gb_site;", conf);
        var quiet = NginxRouting.EdgeConfig([], filesDomains: ["example.net"]);
        Assert.DoesNotContain("gb_site;", quiet.Replace("gb_visit;", ""));
        Assert.Contains("location @gb_sites_404 {\n        access_log off;", quiet);
    }

    // ---- the tunnel's routes ----

    [Fact]
    public void A_route_that_asks_for_http2_or_its_own_host_header_keeps_the_app_off_the_edge_and_the_down_pages_marker_doesnt()
    {
        JsonArray Ingress(JsonObject? origin) =>
        [
            new JsonObject { ["hostname"] = "app.example.com", ["service"] = "http://localhost:3001", ["originRequest"] = origin },
            new JsonObject { ["service"] = "http_status:404" },
        ];
        Assert.Null(TunnelRoutes.EdgeBlocker(Ingress(null), "app.example.com"));
        Assert.Null(TunnelRoutes.EdgeBlocker(Ingress(new JsonObject { ["noTLSVerify"] = true }), "app.example.com"));
        Assert.Contains("http2Origin", TunnelRoutes.EdgeBlocker(Ingress(new JsonObject { ["http2Origin"] = true }), "app.example.com"));
        Assert.Contains("(internal.example.com)", TunnelRoutes.EdgeBlocker(Ingress(new JsonObject { ["httpHostHeader"] = "internal.example.com" }), "app.example.com"));
        Assert.Null(TunnelRoutes.EdgeBlocker(Ingress(new JsonObject { ["httpHostHeader"] = Public.MarkerHosts.Down(5) }), "app.example.com"));
        Assert.Null(TunnelRoutes.EdgeBlocker(Ingress(new JsonObject { ["http2Origin"] = true }), "other.example.com"));
    }

    [Fact]
    public void Moving_a_domain_onto_the_edge_repoints_its_own_rule_and_leaves_anyone_elses()
    {
        var app = new AppDefinition { Id = 1, Name = "inkwell", Slug = "inkwell", Container = "gb-inkwell", Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true }] };
        JsonArray ingress =
        [
            new JsonObject { ["hostname"] = "inkwell.example.com", ["service"] = "http://localhost:3001" },
            new JsonObject { ["hostname"] = "other.example.com", ["service"] = "http://localhost:9999" },
            new JsonObject { ["service"] = "http_status:404" },
        ];
        var plan = TunnelRoutes.Plan(ingress, [app], [new DomainRoute("inkwell.example.com", 1, "http://127.0.0.1:41234", "http://localhost:3001", false)], []);
        var rules = plan.Ingress.OfType<JsonObject>().ToList();
        Assert.Equal("http://127.0.0.1:41234", rules.Single(r => (string?)r["hostname"] == "inkwell.example.com")["service"]!.GetValue<string>());
        Assert.Equal("http://localhost:9999", rules.Single(r => (string?)r["hostname"] == "other.example.com")["service"]!.GetValue<string>());
        Assert.Equal(3, rules.Count);
    }

    // ---- the plan: who goes through the edge ----

    private sealed class FakeMoves(bool ready = false) : EdgeMoves(null!, null, NullLogger<EdgeMoves>.Instance)
    {
        public List<(int AppId, string Upstream)> Checked { get; } = [];
        public bool Ready { get; set; } = ready;

        public override Task<IReadOnlyList<(string Host, int? Edge, int? Direct)>> ProbeAsync(IReadOnlyList<string> hosts, string upstream, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(string, int?, int?)>>(hosts.Select(h => (h, (int?)200, (int?)200)).ToList());

        public override Task<int?> PublicAsync(string host, CancellationToken ct) => Task.FromResult<int?>(200);
    }

    // A docker whose edge runs on 127.0.0.1:41234 and takes every configuration (the last one kept), and whose apps' images
    // carry vercel.json's routing only where given.
    private static (DomainService Domains, Func<string> Config) EdgeDomains(AppsRig rig, EdgeMoves? moves, Dictionary<string, string>? routes = null)
    {
        var config = "";
        var cli = new Docker.DockerCli(rig.Options)
        {
            Runner = (args, options, _) => Task.FromResult(args switch
            {
                ["container", "inspect", "--format", var format, ..] when format == DomainService.RoutesFormat =>
                    new Docker.ProcessResult(0, string.Concat(args.Skip(4).Where(n => routes?.ContainsKey(n) == true)
                        .Select(n => $"\"/{n}\"\t{System.Text.Json.JsonSerializer.Serialize(routes![n])}\n")), ""),
                ["container", "inspect", "--format", EdgeService.InspectFormat, EdgeService.Container] => new Docker.ProcessResult(0, "e1 true\n", ""),
                ["port", EdgeService.Container, "80/tcp"] => new Docker.ProcessResult(0, "127.0.0.1:41234\n", ""),
                ["exec", _, EdgeService.Container, _, _, var script] when script == EdgeService.Push => Keep(options!.Stdin!),
                _ => new Docker.ProcessResult(1, "", "not expected: " + string.Join(' ', args)),
            }),
        };
        Docker.ProcessResult Keep(string pushed)
        {
            config = pushed;
            return new Docker.ProcessResult(0, "", "");
        }
        var edge = new EdgeService(TestEngines.Home(cli: cli), rig.Settings, rig.Options, NullLogger<EdgeService>.Instance);
        return (new DomainService(rig.Db, rig.Settings, null!, null!, TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance, edge: edge, moves: moves), () => config);
    }

    private static AppDefinition App(int id, string name, string? service = null, bool throughEdge = true, bool analytics = true, string? held = null) => new()
    {
        Id = id, Name = name, Slug = name, Container = $"gb-{name}", Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true }],
        ThroughEdge = throughEdge, Analytics = analytics, EdgeHeld = held,
        Domains = [new CustomDomain { Id = id, AppId = id, Hostname = $"{name}.example.com", Service = service }],
    };

    private static readonly TunnelInfo Tunnel = new("tunnel", AccountId, TunnelId, HostNetwork: true, OnAppNetwork: false);

    private static Dictionary<int, (string, string)> Running(params AppDefinition[] apps) =>
        apps.ToDictionary(a => a.Id, a => ($"http://localhost:{3000 + a.Id}", a.Container!));

    [Fact]
    public async Task An_app_not_on_the_edge_yet_is_put_in_first_and_moves_once_ready_while_one_there_already_stays()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.EdgePort, "41234");
        var moves = new FakeMoves();
        var (domains, config) = EdgeDomains(rig, moves);
        // inkwell's domain still goes straight to it; harbor's went to the edge before.
        var apps = new List<AppDefinition> { App(10, "inkwell", "http://localhost:3010"), App(11, "harbor", "http://127.0.0.1:41234") };
        var notes = new List<DomainNote>();
        var plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        Assert.Equal("http://127.0.0.1:41234", plan.Service);
        Assert.Equal([11], plan.Apps.Order());
        Assert.Equal([10], plan.Staged.Order());
        // Both have their servers at the edge, and both are counted.
        Assert.Contains("server_name inkwell.example.com;\n    access_log /dev/stdout gb_app;\n    set $gb_app \"10\";", config());
        Assert.Contains("server_name harbor.example.com;\n    access_log /dev/stdout gb_app;\n    set $gb_app \"11\";", config());

        // The check passed: the next plan moves it.
        var hosts = new TaskCompletionSource();
        moves.Check(10, "inkwell", ["inkwell.example.com"], "http://gb-inkwell:3000", ready: () => { hosts.TrySetResult(); return Task.CompletedTask; }, hold: _ => Task.CompletedTask);
        await hosts.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(moves.IsReady(10));
        plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        Assert.Equal([10, 11], plan.Apps.Order());
        Assert.Empty(plan.Staged);
    }

    [Fact]
    public async Task The_switch_off_a_check_that_held_it_or_a_tunnel_setting_keeps_an_app_straight_and_counting_off_logs_nothing()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.EdgePort, "41234");
        var (domains, config) = EdgeDomains(rig, new FakeMoves());
        var apps = new List<AppDefinition>
        {
            App(20, "off", "http://127.0.0.1:41234", throughEdge: false),
            App(21, "held", "http://127.0.0.1:41234", held: "held.example.com answered 502 through Gitberth's edge and 200 straight from held."),
            App(22, "grpc", "http://127.0.0.1:41234"),
            App(23, "quiet", "http://127.0.0.1:41234", analytics: false),
        };
        JsonArray ingress =
        [
            new JsonObject { ["hostname"] = "grpc.example.com", ["service"] = "http://127.0.0.1:41234", ["originRequest"] = new JsonObject { ["http2Origin"] = true } },
            new JsonObject { ["service"] = "http_status:404" },
        ];
        var notes = new List<DomainNote>();
        var plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: ingress);
        Assert.Equal([23], plan.Apps.Order());
        Assert.DoesNotContain("off.example.com", config());
        Assert.DoesNotContain("held.example.com", config());
        Assert.DoesNotContain("grpc.example.com", config());
        Assert.Contains("http2Origin", domains.EdgeBlocked(22));
        Assert.Contains(notes, n => n.Text.StartsWith("grpc's domains go straight to it, not through Gitberth's edge: the tunnel's route for grpc.example.com sends HTTP/2", StringComparison.Ordinal));
        Assert.Contains("server_name quiet.example.com;\n    access_log off;", config());
        Assert.DoesNotContain("log_format gb_app", config());

        // Analytics off for the whole Gitberth: nobody's requests are written.
        await rig.Settings.SetAsync(SettingKeys.Analytics, "off");
        apps[3].Analytics = true;
        plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: ingress);
        Assert.Contains("server_name quiet.example.com;\n    access_log off;", config());
    }

    [Fact]
    public async Task Without_a_move_checker_only_an_app_with_rules_goes_through_the_edge_as_before()
    {
        using var rig = new AppsRig();
        var routes = new Dictionary<string, string> { ["gb-shop"] = """{"redirects":[{"source":"/old","destination":"/new"}]}""" };
        var (domains, config) = EdgeDomains(rig, moves: null, routes);
        var apps = new List<AppDefinition> { App(30, "shop", "http://localhost:3030"), App(31, "plain", "http://localhost:3031") };
        var plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, [], CancellationToken.None, ingress: []);
        Assert.Equal([30], plan.Apps.Order());
        Assert.Empty(plan.Staged);
        Assert.DoesNotContain("plain.example.com", config());
    }

    // ---- the move's checks ----

    [Fact]
    public void The_edges_check_passes_when_both_answer_alike_holds_when_they_dont_and_waits_while_the_app_doesnt_answer()
    {
        Assert.Equal((true, (string?)null), EdgeMoves.Verdict("inkwell", [("inkwell.example.com", 200, 200), ("www.inkwell.example.com", 302, 301)]));
        Assert.Equal((false, "inkwell.example.com answered 502 through Gitberth's edge and 200 straight from inkwell."),
            EdgeMoves.Verdict("inkwell", [("inkwell.example.com", 502, 200)]));
        Assert.Equal((false, "inkwell.example.com got no answer through Gitberth's edge, while inkwell answered 200 straight."),
            EdgeMoves.Verdict("inkwell", [("inkwell.example.com", null, 200)]));
        Assert.Equal((false, (string?)null), EdgeMoves.Verdict("inkwell", [("inkwell.example.com", 502, null)]));
        Assert.Equal((false, (string?)null), EdgeMoves.Verdict("inkwell", []));
        Assert.Null(EdgeMoves.MovedWell(200, 204));
        Assert.Equal("answered 200 before its move to Gitberth's edge and 502 after it.", EdgeMoves.MovedWell(200, 502));
        Assert.Equal("answered 200 before its move to Gitberth's edge and nothing after it.", EdgeMoves.MovedWell(200, null));
    }

    [Fact]
    public void The_probes_output_is_read_by_domain_and_a_missing_or_odd_line_is_no_answer()
    {
        var read = EdgeMoves.ParseProbe("a.example.com|HTTP/1.1 200 OK|HTTP/1.1 200 OK\nb.example.com|HTTP/1.1 502 Bad Gateway|\ngarbage\n", ["a.example.com", "b.example.com", "c.example.com"]);
        Assert.Equal([("a.example.com", 200, 200), ("b.example.com", 502, null), ("c.example.com", (int?)null, (int?)null)], read);
        Assert.Null(EdgeMoves.StatusOf("HTTP/1.1 2000 Odd"));
        Assert.Null(EdgeMoves.StatusOf("SSH-2.0-OpenSSH"));
        Assert.Contains("nc -w 10", EdgeMoves.Probe);
        Assert.Contains(EdgeMoves.UserAgent, EdgeMoves.Probe);
        Assert.True(Traffic.IsBot(EdgeMoves.UserAgent));
    }

    [Fact]
    public void The_probe_keeps_its_request_open_until_the_answer_starts()
    {
        // nginx takes a client that has closed its sending side as gone while it waits for the app (499, nothing sent):
        // busybox nc does that as soon as its input ends, so the request's input stays open until the answer's first bytes
        // are in (checked against nginx 1.30: the old pipe got no answer through a proxy, this one the app's 200).
        Assert.DoesNotContain("\" \"$1\" | nc", EdgeMoves.Probe);
        Assert.Contains("while [ $i -lt 150 ] && [ ! -s \"$f\" ]; do sleep 0.1;", EdgeMoves.Probe);
        Assert.Contains("| nc -w 10 \"$2\" \"$3\" > \"$f\"", EdgeMoves.Probe);
    }

    private sealed class PublicMoves(Func<string, int, int?> answer) : EdgeMoves(null!, null, NullLogger<EdgeMoves>.Instance)
    {
        private int _asked;

        public override Task<IReadOnlyList<(string Host, int? Edge, int? Direct)>> ProbeAsync(IReadOnlyList<string> hosts, string upstream, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(string, int?, int?)>>(hosts.Select(h => (h, (int?)200, (int?)200)).ToList());

        public override Task<int?> PublicAsync(string host, CancellationToken ct) => Task.FromResult(answer(host, Interlocked.Increment(ref _asked)));
    }

    [Fact]
    public async Task After_the_move_an_address_that_answers_otherwise_than_before_holds_the_app_back()
    {
        // 200 before the move, 502 after it.
        var moves = new PublicMoves((_, n) => n == 1 ? 200 : 502);
        var ready = new TaskCompletionSource();
        moves.Check(5, "inkwell", ["inkwell.example.com"], "http://gb-inkwell:3000", () => { ready.TrySetResult(); return Task.CompletedTask; }, _ => Task.CompletedTask);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var held = new TaskCompletionSource<string>();
        moves.AfterMove(5, "inkwell", () => Task.FromResult(true), why => { held.TrySetResult(why); return Task.CompletedTask; });
        Assert.Equal("inkwell.example.com answered 200 before its move to Gitberth's edge and 502 after it.", await held.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // An address that didn't answer before isn't held against the edge.
        var quiet = new PublicMoves((_, n) => n == 1 ? null : 502);
        var quietReady = new TaskCompletionSource();
        quiet.Check(6, "harbor", ["harbor.example.com"], "http://gb-harbor:3000", () => { quietReady.TrySetResult(); return Task.CompletedTask; }, _ => Task.CompletedTask);
        await quietReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var heldQuiet = false;
        var done = new TaskCompletionSource();
        quiet.AfterMove(6, "harbor", async () => { await Task.Yield(); return true; }, _ => { heldQuiet = true; return Task.CompletedTask; });
        for (var i = 0; i < 100 && quiet.IsReady(6); i++) await Task.Delay(20);
        Assert.False(heldQuiet);
        Assert.False(quiet.IsReady(6));
    }

    // The edge's answers, one list a try: a fresh edge's old workers may still answer from its first configuration (a 404
    // for every name) for a moment after the reload that brings the app's server.
    private sealed class ReloadingMoves(params int?[] edge) : EdgeMoves(null!, null, NullLogger<EdgeMoves>.Instance)
    {
        private int _tries;

        public int Tries => _tries;

        public override Task<IReadOnlyList<(string Host, int? Edge, int? Direct)>> ProbeAsync(IReadOnlyList<string> hosts, string upstream, CancellationToken ct)
        {
            var n = Math.Min(Interlocked.Increment(ref _tries), edge.Length) - 1;
            return Task.FromResult<IReadOnlyList<(string, int?, int?)>>(hosts.Select(h => (h, edge[n], (int?)200)).ToList());
        }

        public override Task<int?> PublicAsync(string host, CancellationToken ct) => Task.FromResult<int?>(200);
    }

    [Fact]
    public async Task An_edge_still_reloading_its_configuration_is_asked_again_before_the_app_is_held()
    {
        // 404 from the edge's first configuration, then the app's own 200: ready, never held.
        var moves = new ReloadingMoves(404, 200);
        var ready = new TaskCompletionSource();
        string? held = null;
        moves.Check(8, "inkwell", ["inkwell.example.com"], "http://gb-inkwell:3000", () => { ready.TrySetResult(); return Task.CompletedTask; },
            why => { held = why; ready.TrySetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(held);
        Assert.True(moves.IsReady(8));
        Assert.Equal(2, moves.Tries);

        // One that keeps answering otherwise is held, after its tries.
        var wrong = new ReloadingMoves(404);
        var done = new TaskCompletionSource<string?>();
        wrong.Check(9, "harbor", ["harbor.example.com"], "http://gb-harbor:3000", () => { done.TrySetResult(null); return Task.CompletedTask; },
            why => { done.TrySetResult(why); return Task.CompletedTask; });
        Assert.Equal("harbor.example.com answered 404 through Gitberth's edge and 200 straight from harbor.", await done.Task.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.True(wrong.Tries > 1);
    }

    // The app doesn't answer for its first tries (it's starting: Start after Stop, say), then does, as the edge does.
    private sealed class StartingMoves(int silent) : EdgeMoves(null!, null, NullLogger<EdgeMoves>.Instance)
    {
        private int _tries;

        public int Asked => _tries;

        public override Task<IReadOnlyList<(string Host, int? Edge, int? Direct)>> ProbeAsync(IReadOnlyList<string> hosts, string upstream, CancellationToken ct)
        {
            var up = Interlocked.Increment(ref _tries) > silent;
            return Task.FromResult<IReadOnlyList<(string, int?, int?)>>(hosts.Select(h => (h, up ? 200 : (int?)502, up ? 200 : (int?)null)).ToList());
        }

        public override Task<int?> PublicAsync(string host, CancellationToken ct) => Task.FromResult<int?>(200);
    }

    [Fact]
    public async Task An_app_still_starting_is_asked_again_until_it_answers_and_then_moves()
    {
        // Its first two tries find nothing listening yet; the third finds it answering as the edge does: ready, never held.
        var moves = new StartingMoves(2);
        var ready = new TaskCompletionSource();
        string? held = null;
        moves.Check(12, "inkwell", ["inkwell.example.com"], "http://gb-inkwell:3000", () => { ready.TrySetResult(); return Task.CompletedTask; },
            why => { held = why; ready.TrySetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(held);
        Assert.True(moves.IsReady(12));
        Assert.Equal(3, moves.Asked);

        // One that never answers isn't held against the edge: its check ends after a while, and a later sync's starts again.
        var quiet = new StartingMoves(int.MaxValue) { StartingFor = TimeSpan.FromSeconds(1) };
        var called = false;
        quiet.Check(13, "harbor", ["harbor.example.com"], "http://gb-harbor:3000", () => { called = true; return Task.CompletedTask; },
            _ => { called = true; return Task.CompletedTask; });
        for (var i = 0; i < 100 && quiet.Asked < 2; i++) await Task.Delay(50);
        Assert.Equal(2, quiet.Asked);
        await Task.Delay(300);
        quiet.Check(13, "harbor", ["harbor.example.com"], "http://gb-harbor:3000", () => { called = true; return Task.CompletedTask; },
            _ => { called = true; return Task.CompletedTask; });
        for (var i = 0; i < 100 && quiet.Asked < 3; i++) await Task.Delay(50);
        Assert.Equal(3, quiet.Asked);
        Assert.False(called);
        Assert.False(quiet.IsReady(13));
    }

    [Fact]
    public async Task A_hold_is_saved_with_why_and_the_switch_turned_on_again_clears_it()
    {
        using var rig = new AppsRig();
        var (domains, _) = EdgeDomains(rig, new FakeMoves());
        await domains.HoldEdgeAsync(rig.OrbId, "orb.example.com answered 502 through Gitberth's edge and 200 straight from orb.");
        Assert.Equal((true, true, "orb.example.com answered 502 through Gitberth's edge and 200 straight from orb."), await domains.EdgeSettingsAsync(rig.OrbId));

        // Off: straight, held no more; on again: through the edge, tried again.
        Assert.Null((await domains.SetThroughEdgeAsync(rig.OrbId, false)).Error);
        Assert.Equal((false, true, (string?)null), await domains.EdgeSettingsAsync(rig.OrbId));
        await domains.HoldEdgeAsync(rig.OrbId, "ignored: the switch is off");
        Assert.Equal((false, true, (string?)null), await domains.EdgeSettingsAsync(rig.OrbId));
        Assert.Null((await domains.SetThroughEdgeAsync(rig.OrbId, true)).Error);
        Assert.Null((await domains.SetAnalyticsAsync(rig.OrbId, false)).Error);
        Assert.Equal((true, false, (string?)null), await domains.EdgeSettingsAsync(rig.OrbId));
        Assert.Equal("There's no such app.", (await domains.SetAnalyticsAsync(999, false)).Error);

        // The whole Gitberth's switch.
        Assert.True(await domains.AnalyticsOnAsync());
        await domains.SetAnalyticsOnAsync(false);
        Assert.False(await domains.AnalyticsOnAsync());
    }

    [Fact]
    public void Apps_from_before_go_through_the_edge_and_are_counted_with_nothing_held()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate("20261220180000_BaseImageUpdates");
        var before = OldAppRows.Columns(connection);
        OldAppRows.Insert(connection, "inkwell");
        using (var db = new GitberthDb(options))
        {
            db.Database.Migrate();
            Assert.Equal(before.Concat(["ThroughEdge", "Analytics", "EdgeHeld", "PasswordScope", "PasswordHash", "PasswordVersion", "PasswordDays", "BypassSecret", "ChecksGate", "RollingRelease", "Firewall", "PreviewHostAccess", "NotesProtected"]).Order(StringComparer.Ordinal), OldAppRows.Columns(connection).Order(StringComparer.Ordinal));
            var app = db.Apps.Single();
            Assert.Equal((true, true, (string?)null), (app.ThroughEdge, app.Analytics, app.EdgeHeld));
            app.ThroughEdge = false;
            db.SaveChanges();
        }
        using (var db = new GitberthDb(options)) Assert.False(db.Apps.Single().ThroughEdge);
    }

    // ---- the access log's lines ----

    private static string LogLine(string app = "7", int status = 200, string path = "/", string ua = Chrome, string ct = "text/html; charset=utf-8",
        string ip = "203.0.113.9", string cc = "DE", string method = "GET", string referrer = "", string purpose = "", double t = 1766275200.123) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["t"] = t, ["app"] = app, ["host"] = "inkwell.example.com", ["m"] = method, ["p"] = path, ["s"] = status, ["b"] = 512, ["rt"] = 0.042,
            ["ut"] = "0.040", ["ref"] = referrer, ["ua"] = ua, ["cc"] = cc, ["ip"] = ip, ["ct"] = ct, ["pu"] = purpose, ["sp"] = "",
        });

    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
    private const string IPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";

    [Fact]
    public void A_line_is_read_whole_and_anything_else_on_the_edges_output_is_passed_over()
    {
        var line = EdgeLogLine.Parse(LogLine())!;
        Assert.Equal((7, (string?)null, "inkwell.example.com", "GET", "/", 200, 512L), (line.AppId, line.Site, line.Host, line.Method, line.Path, line.Status, line.Bytes));
        Assert.Equal(new DateTime(2025, 12, 21, 0, 0, 0, 123, DateTimeKind.Utc), line.Time);
        Assert.Equal(42, line.RequestMs, 3);
        Assert.Equal(40, line.UpstreamMs!.Value, 3);
        Assert.Equal(("DE", "203.0.113.9"), (line.Country, line.Ip));
        Assert.Equal(14, EdgeLogLine.UpstreamOf("0.004, 0.010")!.Value, 3);
        Assert.Equal(11, EdgeLogLine.UpstreamOf("0.003 : 0.008")!.Value, 3);
        Assert.Null(EdgeLogLine.UpstreamOf("-"));
        Assert.Equal("s1", EdgeLogLine.Parse("""{"t":1766275200.5,"site":"s1","host":"s1.example.net","m":"GET","p":"/","s":200}""")!.Site);
        foreach (var bad in new[]
        {
            "", "nginx: [warn] something", "172.18.0.1 - - [21/Dec/2025] \"GET / HTTP/1.1\" 200", "{not json", "[1,2]",
            """{"app":"7","s":200}""", """{"t":1766275200.1,"app":"7"}""", """{"t":1766275200.1,"s":200}""",
            """{"t":1766275200.1,"app":"7","site":"x","s":200}""", """{"t":1766275200.1,"app":"seven","s":200}""",
            """{"t":"soon","app":"7","s":200}""", """{"t":1766275200.1,"app":"7","s":"200"}""",
        })
            Assert.Null(EdgeLogLine.Parse(bad));
    }

    [Fact]
    public void A_page_view_is_a_browsers_html_get_answered_well_and_nothing_else_is()
    {
        EdgeLogLine L(string raw) => EdgeLogLine.Parse(raw)!;
        Assert.True(Traffic.IsPageView(L(LogLine())));
        Assert.True(Traffic.IsPageView(L(LogLine(status: 304, ct: "", path: "/docs/intro"))));
        Assert.True(Traffic.IsPageView(L(LogLine(status: 304, ct: "", path: "/about.html"))));
        Assert.False(Traffic.IsPageView(L(LogLine(status: 304, ct: "", path: "/app.js"))));
        Assert.False(Traffic.IsPageView(L(LogLine(ct: "image/png", path: "/logo.png"))));
        Assert.False(Traffic.IsPageView(L(LogLine(method: "HEAD"))));
        Assert.False(Traffic.IsPageView(L(LogLine(method: "POST"))));
        Assert.False(Traffic.IsPageView(L(LogLine(status: 302))));
        Assert.False(Traffic.IsPageView(L(LogLine(status: 404))));
        Assert.False(Traffic.IsPageView(L(LogLine(purpose: "prefetch"))));
        Assert.False(Traffic.IsPageView(L(LogLine(ua: "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)"))));
        Assert.False(Traffic.IsPageView(L(LogLine(ua: ""))));
        Assert.True(Traffic.IsBot("curl/8.11.0"));
        Assert.True(Traffic.IsBot("Mozilla/5.0 HeadlessChrome/131.0"));
        Assert.False(Traffic.IsBot(IPhone));
    }

    [Fact]
    public void Browsers_systems_devices_and_referrers_are_told_by_their_own_words()
    {
        Assert.Equal(("Chrome", "Windows", "Desktop"), (Traffic.Browser(Chrome), Traffic.OperatingSystem(Chrome), Traffic.Device(Chrome)));
        Assert.Equal(("Safari", "iOS", "Mobile"), (Traffic.Browser(IPhone), Traffic.OperatingSystem(IPhone), Traffic.Device(IPhone)));
        const string edge = "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_5) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36 Edg/131.0";
        Assert.Equal(("Edge", "macOS", "Desktop"), (Traffic.Browser(edge), Traffic.OperatingSystem(edge), Traffic.Device(edge)));
        const string tablet = "Mozilla/5.0 (Linux; Android 14; SM-X710) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
        Assert.Equal(("Chrome", "Android", "Tablet"), (Traffic.Browser(tablet), Traffic.OperatingSystem(tablet), Traffic.Device(tablet)));
        Assert.Equal(("Firefox", "Linux"), (Traffic.Browser("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0"), Traffic.OperatingSystem("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0")));
        Assert.Equal("news.example.org", Traffic.ReferrerHost("https://www.news.example.org/story/1", "inkwell.example.com"));
        Assert.Null(Traffic.ReferrerHost("https://inkwell.example.com/blog", "inkwell.example.com"));
        Assert.Null(Traffic.ReferrerHost("https://www.inkwell.example.com/", "inkwell.example.com"));
        Assert.Null(Traffic.ReferrerHost("", "inkwell.example.com"));
    }

    [Fact]
    public void Percentiles_come_from_the_buckets_spread_evenly()
    {
        var hist = new long[Traffic.BucketCount];
        Assert.Null(Traffic.Percentile(hist, 0.5));
        hist[Traffic.BucketOf(5)] = 50;    // 0-10 ms
        hist[Traffic.BucketOf(40)] = 50;   // 25-50 ms
        Assert.Equal(10, Traffic.Percentile(hist, 0.5));
        Assert.Equal(47.5, Traffic.Percentile(hist, 0.95));
        hist[Traffic.BucketCount - 1] = 1000;
        Assert.Equal(30000, Traffic.Percentile(hist, 0.95));
    }

    // ---- counting, keeping and reading ----

    private AnalyticsStore Store() => new(Path.Combine(_dir, AnalyticsStore.FileName));

    private static readonly DateTime Noon = new(2025, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static double Unix(DateTime t) => (t - DateTime.UnixEpoch).TotalSeconds;

    [Fact]
    public async Task Requests_are_counted_by_minute_hour_and_day_and_a_visitor_once_a_day_without_their_address()
    {
        var store = Store();
        var counter = new AnalyticsCounter(store);
        var t = Unix(Noon);
        // The same visitor twice, another one, and a bot; a 500 and an image.
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t))!, "a:7", Noon);
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 1, path: "/pricing", referrer: "https://news.example.org/x"))!, "a:7", Noon.AddSeconds(1));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 2, ip: "198.51.100.4", ua: IPhone, cc: "JP"))!, "a:7", Noon.AddSeconds(2));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 3, ua: "curl/8.11.0"))!, "a:7", Noon.AddSeconds(3));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 4, status: 500, path: "/api/save", method: "POST", ct: "application/json"))!, "a:7", Noon.AddSeconds(4));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 5, path: "/logo.png", ct: "image/png"))!, "a:7", Noon.AddSeconds(5));
        await counter.FlushAsync(Noon);
        Assert.Equal(Noon.AddSeconds(5), await store.CursorAsync());

        var day = (await store.TrafficAsync("a:7", AnalyticsStore.Day, 0)).Single().Counts;
        Assert.Equal((6L, 3L, 2L, 5L, 1L, 6L * 512), (day.Requests, day.Views, day.Visitors, day.S2, day.S5, day.Bytes));
        var hour = (await store.TrafficAsync("a:7", AnalyticsStore.Hour, 0)).Single().Counts;
        Assert.Equal((6L, 3L, 2L), (hour.Requests, hour.Views, hour.Visitors));
        Assert.Equal(6, (await store.TrafficAsync("a:7", AnalyticsStore.Minute, 0)).Sum(r => r.Counts.Requests));

        // The same visitor later that day isn't new; the next day, they are.
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 3600))!, "a:7", Noon.AddHours(1));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 86400))!, "a:7", Noon.AddDays(1));
        await counter.FlushAsync(Noon.AddDays(1));
        var days = await store.TrafficAsync("a:7", AnalyticsStore.Day, 0);
        Assert.Equal([2L, 1L], days.Select(d => d.Counts.Visitors));

        // The file holds no address, user agent's address or other: only counts, hashes and salts.
        SqliteConnection.ClearAllPools();
        var bytes = await File.ReadAllBytesAsync(Path.Combine(_dir, AnalyticsStore.FileName));
        Assert.DoesNotContain("203.0.113.9", System.Text.Encoding.Latin1.GetString(bytes));
        Assert.DoesNotContain("198.51.100.4", System.Text.Encoding.Latin1.GetString(bytes));

        // A restart (a new counter on the same file) still knows today's visitor.
        var again = new AnalyticsCounter(store);
        await again.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 86400 + 60))!, "a:7", Noon.AddDays(1).AddMinutes(1));
        await again.FlushAsync(Noon.AddDays(1));
        Assert.Equal(1L, (await store.TrafficAsync("a:7", AnalyticsStore.Day, AnalyticsStore.Unix(Noon.AddDays(1).Date))).Single().Counts.Visitors);
    }

    [Fact]
    public void A_visitors_hash_depends_on_the_days_salt()
    {
        var salt = new byte[32];
        var other = Enumerable.Repeat((byte)7, 32).ToArray();
        Assert.Equal(AnalyticsCounter.Hash(salt, "203.0.113.9", Chrome), AnalyticsCounter.Hash(salt, "203.0.113.9", Chrome));
        Assert.NotEqual(AnalyticsCounter.Hash(salt, "203.0.113.9", Chrome), AnalyticsCounter.Hash(other, "203.0.113.9", Chrome));
        Assert.NotEqual(AnalyticsCounter.Hash(salt, "203.0.113.9", Chrome), AnalyticsCounter.Hash(salt, "203.0.113.9", IPhone));
    }

    [Fact]
    public async Task The_cleanup_drops_old_counts_and_past_salts_trims_finished_top_lists_and_forgets_removed_apps()
    {
        var store = Store();
        var now = Noon.AddDays(3);
        var batch = new AnalyticsBatch();
        batch.Traffic[("a:7", AnalyticsStore.Minute, AnalyticsStore.Unix(now.AddHours(-49)))] = new TrafficCounts { Requests = 1 };
        batch.Traffic[("a:7", AnalyticsStore.Minute, AnalyticsStore.Unix(now.AddHours(-47)))] = new TrafficCounts { Requests = 2 };
        batch.Traffic[("a:7", AnalyticsStore.Hour, AnalyticsStore.Unix(now.AddDays(-91)))] = new TrafficCounts { Requests = 3 };
        batch.Traffic[("a:8", AnalyticsStore.Day, AnalyticsStore.Unix(now.AddDays(-1)))] = new TrafficCounts { Requests = 4 };
        var yesterday = AnalyticsStore.DayOf(now) - 1;
        for (var i = 0; i < AnalyticsStore.KeptTop + 5; i++) batch.Tops[("a:7", yesterday, "page", $"/p{i:D3}")] = new TopCounts { Views = 1000 - i };
        batch.Seen.Add((yesterday, "a:7", 42));
        batch.Salts[yesterday] = new byte[32];
        batch.Salts[AnalyticsStore.DayOf(now)] = new byte[32];
        await store.FlushAsync(batch);

        await store.CleanupAsync(now, live: ["a:7"]);
        Assert.Equal([2L], (await store.TrafficAsync("a:7", AnalyticsStore.Minute, 0)).Select(r => r.Counts.Requests));
        Assert.Empty(await store.TrafficAsync("a:7", AnalyticsStore.Hour, 0));
        Assert.Empty(await store.TrafficAsync("a:8", AnalyticsStore.Day, 0));
        Assert.Equal([AnalyticsStore.DayOf(now)], (await store.SaltsAsync()).Keys);
        Assert.Empty(await store.SeenAsync(yesterday, "a:7"));
        var pages = await store.TopsAsync("a:7", "page", yesterday);
        Assert.Equal(AnalyticsStore.KeptTop + 1, pages.Count);
        Assert.Equal(1000 - 200 + 1000 - 201 + 1000 - 202 + 1000 - 203 + 1000 - 204, pages[AnalyticsStore.Other].Views);
        Assert.Equal(AnalyticsStore.DayOf(now), await store.CleanedAsync());
    }

    [Fact]
    public async Task A_days_list_takes_new_entries_up_to_its_limit_and_adds_the_rest_up_as_other()
    {
        var store = Store();
        var day = AnalyticsStore.DayOf(Noon);
        var batch = new AnalyticsBatch();
        for (var i = 0; i < AnalyticsStore.LiveTop; i++) batch.Tops[("a:7", day, "referrer", $"site{i}.example.org")] = new TopCounts { Views = 1 };
        await store.FlushAsync(batch);
        var more = new AnalyticsBatch();
        more.Tops[("a:7", day, "referrer", "late.example.org")] = new TopCounts { Views = 3 };
        more.Tops[("a:7", day, "referrer", "site1.example.org")] = new TopCounts { Views = 2 };
        await store.FlushAsync(more);
        var list = await store.TopsAsync("a:7", "referrer", day);
        Assert.False(list.ContainsKey("late.example.org"));
        Assert.Equal(3, list[AnalyticsStore.Other].Views);
        Assert.Equal(3, list["site1.example.org"].Views);
    }

    [Fact]
    public async Task A_report_has_a_point_for_every_step_its_totals_top_lists_errors_and_slowest_pages()
    {
        var store = Store();
        var counter = new AnalyticsCounter(store);
        var t = Unix(Noon);
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t, path: "/"))!, "a:7", Noon);
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 60, path: "/slow", ip: "198.51.100.4", ua: IPhone, cc: "JP"))!, "a:7", Noon.AddMinutes(1));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 120, status: 500, path: "/api/save", method: "POST", ct: ""))!, "a:7", Noon.AddMinutes(2));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t: t + 180, status: 404, path: "/missing"))!, "a:7", Noon.AddMinutes(3));
        await counter.FlushAsync(Noon);

        var queries = new AnalyticsQueries(store);
        var hour = await queries.ForAppAsync(7, AnalyticsRange.Hour, now: Noon.AddMinutes(30));
        Assert.Equal((60, AnalyticsStore.Minute), (hour.Series.Count, hour.StepMinutes));
        Assert.Equal(4, hour.Totals.Requests);
        Assert.Equal(2, hour.Totals.PageViews);
        Assert.Equal(2, hour.Totals.Visitors);
        Assert.Equal(0.25, hour.Totals.ErrorRate);
        Assert.Equal(0.25, hour.Totals.ClientErrorRate);
        Assert.NotNull(hour.Totals.P95Ms);

        var day = await queries.ForAppAsync(7, AnalyticsRange.Day, now: Noon.AddMinutes(30));
        Assert.Equal(24, day.Series.Count);
        Assert.Equal(4, day.Series[^1].Requests);
        Assert.Equal(new DateTime(2025, 12, 21, 12, 0, 0, DateTimeKind.Utc), day.Series[^1].At);
        Assert.Equal(["/", "/slow"], day.Pages.Select(p => p.Key).Order());
        Assert.Equal(["DE", "JP"], day.Countries.Select(c => c.Key).Order());
        Assert.Equal(["/api/save"], day.Errors.Select(e => e.Path));
        Assert.Equal(2, day.SlowestPages.Count);
        Assert.Equal(90, (await queries.ForAppAsync(7, AnalyticsRange.Quarter, now: Noon)).Series.Count);
        Assert.True(AnalyticsQueries.TryRange("7d", out var week) && week == AnalyticsRange.Week);
        Assert.False(AnalyticsQueries.TryRange("2y", out _));
        Assert.Equal("30d", AnalyticsQueries.NameOf(AnalyticsRange.Month));
    }

    [Fact]
    public async Task The_follower_counts_the_edges_stdout_for_apps_there_with_counting_on_and_passes_over_the_rest()
    {
        using var rig = new AppsRig();
        var store = Store();
        var counter = new AnalyticsCounter(store);
        var follower = new EdgeLogFollower(TestEngines.Home(), null!, rig.Domains, store, counter, rig.Db, NullLogger<EdgeLogFollower>.Instance);
        await using (var db = await rig.Db.CreateDbContextAsync())
        {
            db.Apps.Single(a => a.Id == rig.KanbanId).Analytics = false;
            await db.SaveChangesAsync();
        }
        var since = Noon.AddSeconds(-1);
        var t = Unix(Noon);
        // Orb's line counts; kanban's (counting off), a removed app's, nginx's own message on stderr, a line before the
        // cursor and one that isn't the access log's don't.
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, Noon, LogLine(app: rig.OrbId.ToString(System.Globalization.CultureInfo.InvariantCulture), t: t)), since, CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, Noon.AddSeconds(1), LogLine(app: rig.KanbanId.ToString(System.Globalization.CultureInfo.InvariantCulture), t: t)), since, CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, Noon.AddSeconds(2), LogLine(app: "999", t: t)), since, CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stderr, Noon.AddSeconds(3), LogLine(app: rig.OrbId.ToString(System.Globalization.CultureInfo.InvariantCulture), t: t)), since, CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, since, LogLine(app: rig.OrbId.ToString(System.Globalization.CultureInfo.InvariantCulture), t: t)), since, CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, Noon.AddSeconds(4), "2025/12/21 12:00:04 [notice] 1#1: signal process started"), since, CancellationToken.None);
        await counter.FlushAsync(Noon);
        Assert.Equal(1, (await store.TrafficAsync($"a:{rig.OrbId}", AnalyticsStore.Day, 0)).Single().Counts.Requests);
        Assert.Empty(await store.TrafficAsync($"a:{rig.KanbanId}", AnalyticsStore.Day, 0));
        Assert.Empty(await store.TrafficAsync("a:999", AnalyticsStore.Day, 0));
        // How far it read is the last stdout line's stamp, counted or not.
        Assert.Equal(Noon.AddSeconds(4), await store.CursorAsync());
    }

    [Fact]
    public void The_backups_hold_analytics_db()
    {
        Assert.Contains(AnalyticsStore.FileName, Backup.BackupPaths.DataFiles);
        Assert.Equal("analytics.db", AnalyticsStore.FileName);
    }
}
