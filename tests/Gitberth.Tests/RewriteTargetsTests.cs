using System.Net;
using System.Net.Sockets;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A rewrite to another site, at the edge: Gitberth looks the site up and keeps its public addresses alone, the edge
/// connects to those (its own Host and TLS name kept) and looks nothing up itself, and each is looked up again every few
/// minutes, so a public name that leads (or later switches) to a private address reaches nothing (the security review of
/// 2026-12-17).
/// </summary>
public class RewriteTargetsTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-18T12:00:00Z", global::System.Globalization.CultureInfo.InvariantCulture);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("93.184.215.14", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("100.63.255.255", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("172.15.255.255", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("223.255.255.255", true)]
    [InlineData("::ffff:93.184.215.14", true)]
    [InlineData("10.1.1.80", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("192.0.0.8", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.88.99.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.19.255.255", false)]
    [InlineData("198.51.100.7", false)]
    [InlineData("203.0.113.40", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::ffff:10.1.1.80", false)]
    [InlineData("2606:4700::6810:84e5", false)]
    [InlineData("::1", false)]
    public void Only_a_public_ipv4_address_is_proxied_to(string address, bool proxied) => Assert.Equal(proxied, RewriteTargets.Public(IPAddress.Parse(address)));

    [Fact]
    public async Task A_site_is_looked_up_and_kept_five_minutes_with_its_public_addresses_alone()
    {
        var answers = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["api.example.com"] = ["93.184.215.15", "10.1.1.80", "93.184.215.14", "93.184.215.14"],
            ["rebind.example.net"] = ["10.1.1.80"],
            ["gitberth.gitberth"] = ["172.21.0.2"],
        };
        var asked = new List<string>();
        var clock = new Clock();
        var targets = new RewriteTargets(NullLogger<RewriteTargets>.Instance)
        {
            Time = clock,
            Lookup = (host, _) =>
            {
                asked.Add(host);
                return answers.TryGetValue(host, out var a) ? Task.FromResult(a.Select(IPAddress.Parse).ToArray()) : throw new SocketException(11001);
            },
        };

        var found = await targets.AddressesAsync(["api.example.com", "rebind.example.net", "gitberth.gitberth", "nowhere.example", "API.example.com"], default);
        Assert.Equal(["93.184.215.14", "93.184.215.15"], found["api.example.com"].Select(a => a.ToString()));
        Assert.Empty(found["rebind.example.net"]);
        Assert.Empty(found["gitberth.gitberth"]);
        Assert.Empty(found["nowhere.example"]);
        // Kept for five minutes; looked up again after.
        await targets.AddressesAsync(["api.example.com"], default);
        Assert.Single(asked, "api.example.com");
        clock.Now += RewriteTargets.Kept;
        await targets.AddressesAsync(["api.example.com"], default);
        Assert.Equal(2, asked.Count(a => a == "api.example.com"));
    }

    [Fact]
    public async Task A_name_switched_to_a_private_address_is_dropped_at_the_next_check()
    {
        var answer = "93.184.215.14";
        var fails = false;
        var lookups = 0;
        var clock = new Clock();
        var targets = new RewriteTargets(NullLogger<RewriteTargets>.Instance)
        {
            Time = clock,
            Lookup = (_, _) =>
            {
                lookups++;
                return fails ? throw new SocketException(11002) : Task.FromResult(new[] { IPAddress.Parse(answer) });
            },
        };
        Assert.Single((await targets.AddressesAsync(["api.example.com"], default))["api.example.com"]);
        Assert.False(await targets.RecheckAsync(default));

        // Switched to a LAN address: changed, and kept no more (the edge's configuration is written again).
        answer = "10.1.1.80";
        Assert.True(await targets.RecheckAsync(default));
        Assert.Empty((await targets.AddressesAsync(["api.example.com"], default))["api.example.com"]);
        // Back to a public one: proxied again. A look-up that fails keeps what the last one found.
        answer = "93.184.215.15";
        Assert.True(await targets.RecheckAsync(default));
        fails = true;
        Assert.False(await targets.RecheckAsync(default));
        clock.Now += RewriteTargets.Kept;
        Assert.Equal("93.184.215.15", Assert.Single((await targets.AddressesAsync(["api.example.com"], default))["api.example.com"]).ToString());

        // A site no rewrite has asked for in a day is forgotten, not looked up for ever.
        fails = false;
        clock.Now += RewriteTargets.Forgotten + TimeSpan.FromMinutes(1);
        var before = lookups;
        Assert.False(await targets.RecheckAsync(default));
        Assert.Equal(before, lookups);
    }

    private sealed class Db(DbContextOptions<Gitberth.Data.GitberthDb> options) : IDbContextFactory<Gitberth.Data.GitberthDb>
    {
        public Gitberth.Data.GitberthDb CreateDbContext() => new(options);
    }

    private static readonly RoutingRules Rewrites = VercelRouting.Parse("""
        {"rewrites":[
          {"source":"/api/:path*","destination":"https://api.example.com/v1/:path*"},
          {"source":"/old/:p","destination":"http://legacy.example.org:8080/:p"},
          {"source":"/x","destination":"https://rebind.example.net/x"}]}
        """);

    [Fact]
    public void The_edge_proxies_a_rewrite_to_the_addresses_gitberth_checked_with_the_sites_own_host_and_tls_name()
    {
        var proxies = new Dictionary<string, IReadOnlyList<IPAddress>>
        {
            ["api.example.com"] = [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("93.184.215.15")],
            ["legacy.example.org"] = [IPAddress.Parse("198.41.0.4")],
            ["rebind.example.net"] = [],
        };
        var edge = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", Rewrites)], proxies: proxies);

        // An upstream for each other site, at its checked addresses and port; one with none is down (a 502).
        var api = new ProxyTarget("https", "api.example.com", 443);
        var legacy = new ProxyTarget("http", "legacy.example.org", 8080);
        var rebind = new ProxyTarget("https", "rebind.example.net", 443);
        Assert.Matches("^gbpx-[0-9a-f]{12}$", api.Upstream);
        Assert.Contains($"upstream {api.Upstream} {{\n    server 93.184.215.14:443;\n    server 93.184.215.15:443;\n}}\n", edge, StringComparison.Ordinal);
        Assert.Contains($"upstream {legacy.Upstream} {{\n    server 198.41.0.4:8080;\n}}\n", edge, StringComparison.Ordinal);
        Assert.Contains($"upstream {rebind.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", edge, StringComparison.Ordinal);
        // Each rewrite goes to its upstream, with its site's own Host (its port, when not the scheme's own) and TLS name.
        Assert.Contains($" set $gb_px \"https://{api.Upstream}/v1/", edge, StringComparison.Ordinal);
        Assert.Contains("set $gb_pxh \"api.example.com\"; set $gb_pxs \"api.example.com\";", edge, StringComparison.Ordinal);
        Assert.Contains($" set $gb_px \"http://{legacy.Upstream}/", edge, StringComparison.Ordinal);
        Assert.Contains("set $gb_pxh \"legacy.example.org:8080\"; set $gb_pxs \"legacy.example.org\";", edge, StringComparison.Ordinal);
        var proxy = edge[edge.IndexOf("location = /.gitberth-proxy {", StringComparison.Ordinal)..];
        proxy = proxy[..proxy.IndexOf('}')];
        Assert.Contains("proxy_pass $gb_px;", proxy, StringComparison.Ordinal);
        Assert.Contains("proxy_set_header Host $gb_pxh;", proxy, StringComparison.Ordinal);
        Assert.Contains("proxy_ssl_server_name on;\n        proxy_ssl_name $gb_pxs;", proxy, StringComparison.Ordinal);
        Assert.DoesNotContain("resolver", proxy, StringComparison.Ordinal);
        // Without the checked addresses, every other site is down: nothing is ever looked up by the edge itself.
        var bare = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", Rewrites)]);
        Assert.Equal(3, bare.Split("    server 127.0.0.1:9 down;\n").Length - 1);
        // The site a destination names: lower case, IDNA's, without a trailing dot; none that the request picks, or that isn't http(s).
        Assert.Equal(api, NginxRouting.TargetOf([new RoutePart("https://API.Example.com./v1/"), RoutePart.Of("gb_r1_path")]));
        Assert.Null(NginxRouting.TargetOf([RoutePart.Of("host")]));
        Assert.Null(NginxRouting.TargetOf([new RoutePart("ftp://files.example.com/")]));
    }

    [Fact]
    public async Task The_edge_plan_proxies_to_the_checked_addresses_and_says_which_sites_get_none()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        var db = new Db(new DbContextOptionsBuilder<Gitberth.Data.GitberthDb>().UseSqlite(connection).Options);
        using (var created = db.CreateDbContext()) created.Database.EnsureCreated();
        var settings = new Gitberth.Services.SettingsService(db, new Gitberth.Security.SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var label = System.Text.Json.JsonSerializer.Serialize("""
            {"rewrites":[{"source":"/api/:path*","destination":"https://api.example.com/v1/:path*"},{"source":"/x","destination":"https://rebind.example.net/x"}]}
            """);
        var running = "";
        Task<ProcessResult> Answer(int code, string stdout = "", string stderr = "") => Task.FromResult(new ProcessResult(code, stdout, stderr));
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = (args, options, _) =>
            {
                if (args.Count > 4 && args[0] == "container" && args[1] == "inspect" && args[3] == DomainService.RoutesFormat)
                    return Answer(0, $"\"/gb-a\"\t{label}\n");
                if (args is ["container", "inspect", "--format", EdgeService.InspectFormat, EdgeService.Container]) return Answer(0, "e1 true\n");
                if (args is ["port", EdgeService.Container, "80/tcp"]) return Answer(0, "127.0.0.1:41234\n");
                if (args.Count == 6 && args[0] == "exec" && args[2] == EdgeService.Container && args[5] == EdgeService.Push)
                {
                    running = options!.Stdin!;
                    return Answer(0);
                }
                return Answer(1, "", "not expected: " + string.Join(' ', args));
            },
        };
        var edge = new EdgeService(TestEngines.Home(cli: cli), settings, new GitberthOptions { DataDir = Path.GetTempPath() }, NullLogger<EdgeService>.Instance);
        var rewrites = new RewriteTargets(NullLogger<RewriteTargets>.Instance)
        {
            Lookup = (host, _) => Task.FromResult(new[] { IPAddress.Parse(host == "api.example.com" ? "93.184.215.14" : "10.1.1.80") }),
        };
        var domains = new DomainService(db, settings, null!, null!, TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance, edge: edge, rewrites: rewrites);
        var app = new Gitberth.Data.AppDefinition
        {
            Id = 1, Name = "a", Slug = "a", Container = "gb-a",
            Ports = [new Gitberth.Data.PortMapping { ContainerPort = 3000, IsWeb = true }],
            Domains = [new Gitberth.Data.CustomDomain { Id = 1, AppId = 1, Hostname = "a.example.com" }],
        };
        var notes = new List<DomainNote>();

        var plan = await domains.PlanEdgeAsync([app], new Dictionary<int, (string, string)>(), new TunnelInfo("tunnel", "account", "tunnel-id", HostNetwork: true, OnAppNetwork: false),
            notes, CancellationToken.None);

        Assert.Equal([1], plan.Apps);
        Assert.Contains($"upstream {new ProxyTarget("https", "api.example.com", 443).Upstream} {{\n    server 93.184.215.14:443;\n}}\n", running, StringComparison.Ordinal);
        Assert.Contains($"upstream {new ProxyTarget("https", "rebind.example.net", 443).Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", running, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.1.80", running, StringComparison.Ordinal);
        var note = Assert.Single(notes);
        Assert.Equal((null, true), (note.Hostname, note.Problem));
        Assert.Equal("Rewrites to rebind.example.net aren't proxied: Gitberth finds no public address for it, and the edge reaches no other.", note.Text);
    }
}
