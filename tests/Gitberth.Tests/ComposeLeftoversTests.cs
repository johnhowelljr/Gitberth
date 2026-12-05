using System.Text.Json.Nodes;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Network;

namespace Gitberth.Tests;

/// <summary>
/// Compose where the other tests don't go: a file with no services or a service with nothing to run, builds from outside
/// the repo, a secret that's a link out of it, what a preview takes out of a file (drivers, secrets of no kind, host names
/// that lead to the host, other containers' volumes, mounts of no known type, build entitlements and networks, the rarer
/// keys), and the variables' rarer forms, the long volume syntax, a Windows path and an IPv6 port.
/// </summary>
public sealed class ComposeLeftoversTests
{
    private const string Release = "/data/compose/shop/abc1234";
    private const string ReleaseHost = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop/abc1234";
    private const string Kept = "/data/compose/shop/data";
    private const string KeptHost = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop/data";

    private static JsonObject Resolved(string services, string? top = null) =>
        (JsonObject)JsonNode.Parse("{\"name\":\"whatever\",\"services\":{" + services + "}" + (top is null ? "" : "," + top) + "}")!;

    private static ComposeTarget Target(bool preview = false, Func<string, string, bool>? linksOut = null) => new()
    {
        Slug = "shop", WebService = "web", DeploymentId = 42, Trigger = DeployTrigger.Poll, ReleaseDir = Release, ReleaseHostDir = ReleaseHost,
        DataDir = Kept, DataHostDir = KeptHost, Preview = preview, Tag = "abc1234",
        Ports = [new PortMapping { Id = 1, ContainerPort = 8080, HostPort = 3100, Access = PortAccess.Lan, IsWeb = true }],
        Kind = _ => PathKind.None, RelativeBinds = new HashSet<(string, string)>(), LinksOut = linksOut ?? ((_, _) => false),
    };

    [Fact]
    public void A_file_with_nothing_to_run_or_builds_from_outside_the_repo_is_refused_with_why()
    {
        Assert.Equal(["The Compose file has no services, so there's nothing to deploy."],
            ComposeTransform.Apply((JsonObject)JsonNode.Parse("""{"name":"x","services":{}}""")!, Target()).Problems);
        Assert.Contains("The service worker has neither an image nor a build section.",
            ComposeTransform.Apply(Resolved("\"web\":{\"image\":\"acme/web:1\"},\"worker\":{\"command\":\"run\"}"), Target()).Problems);
        Assert.Contains(ComposeTransform.Apply(Resolved("\"web\":{\"build\":{\"context\":\"" + Release + "\",\"additional_contexts\":{\"shared\":\"/etc/elsewhere\"}}}"), Target()).Problems, p => p.Contains("build context shared (/etc/elsewhere) is outside the repo", StringComparison.Ordinal));
        // A secret that's a file of the release, through a link out of it.
        Assert.Contains(ComposeTransform.Apply(Resolved("\"web\":{\"image\":\"acme/web:1\",\"secrets\":[\"key\"]}",
            "\"secrets\":{\"key\":{\"file\":\"" + Release + "/secrets/key.txt\"}}"), Target(linksOut: (_, _) => true)).Problems, p => p.Contains("which is a link out of the repo", StringComparison.Ordinal));

    }

    [Fact]
    public void A_preview_takes_out_what_reaches_past_its_own_containers_and_says_so()
    {
        var plan = ComposeTransform.Apply(Resolved("""
            "web":{"image":"acme/web:1",
              "extra_hosts":{"host.docker.internal":"host-gateway","db":"10.0.0.5"},
              "volumes_from":["container:other","worker"],
              "volumes":[{"type":"npipe","source":"x","target":"/y"},"just-a-string"],
              "external_links":["redis"],"userns_mode":"host"},
            "worker":{"build":{"context":"/data/compose/shop/abc1234","entitlements":["network.host"],"privileged":true,"ssh":["default"],"network":"backend"}}
            """, """
            "volumes":{"data":{"driver":"rexray","driver_opts":{"a":"b"}}},
            "secrets":{"plain":"just text","fromenv":{"environment":"NOT_THE_APPS"},"empty":{"name":"x"},"inline":{"content":"x","x-extra":1}},
            "configs":{"none":{}}
            """), Target(preview: true));

        var notes = string.Join("\n", plan.Notes);
        Assert.Contains("host names that lead to the host (host.docker.internal)", notes);
        Assert.Contains("volumes of containers outside its project", notes);
        Assert.Contains("a npipe mount", notes);
        Assert.Contains("a mount of no known type", notes);
        Assert.Contains("links outside its project", notes);
        Assert.Contains("the host's user namespace", notes);
        Assert.Contains("build entitlements", notes);
        Assert.Contains("a privileged build", notes);
        Assert.Contains("SSH for its build", notes);
        Assert.Contains("its build's network backend", notes);
        Assert.Contains("(driver_opts and driver taken out)", notes);
        Assert.Contains("No secret fromenv: it comes from NOT_THE_APPS", notes);
        Assert.Contains("No secret empty: a preview's comes from its file", notes);
        Assert.Null(plan.Model["secrets"]!["plain"]);
    }

    [Fact]
    public void Variables_rarer_forms_fill_as_compose_fills_them()
    {
        var values = new Dictionary<string, string> { ["SET"] = "yes", ["EMPTY"] = "" };
        Assert.Equal("on", ComposeVariables.Fill("${SET+on}", values));
        Assert.Equal("", ComposeVariables.Fill("${UNSET+on}", values));
        Assert.Equal("", ComposeVariables.Fill("${EMPTY}", values));
        Assert.Equal("yes", ComposeVariables.Fill("${SET^^}", values));
        Assert.Equal("cost $5 and ${OPEN", ComposeVariables.Fill("cost $5 and ${OPEN", values));
        Assert.Contains(ComposeVariables.Used("${SET+x} ${OTHER^^}"), v => v.Name == "OTHER");
    }

    [Fact]
    public void A_files_long_volume_syntax_a_windows_path_and_ipv6_ports_are_read()
    {
        var info = ComposeFiles.Read("""
            services:
              web:
                image: acme/web:1
                ports: ["[::1]:8080:80", "[::1:9090:90", "9000"]
                volumes:
                  - type: bind
                    source: ./data
                    target: /data
                    read_only: true
                  - type: volume
                    source: cache
                    target: /cache
                  - C:\data:/winpath
            """);
        Assert.Null(info.Error);
        var web = Assert.Single(info.Services);
        Assert.Contains(web.Ports, p => p.Target == 80);
        Assert.Contains(web.Binds, b => b.Target == "/data" && b.ReadOnly);
        Assert.Equal(["C:\\data", "/winpath"], ComposeFiles.SplitVolume("C:\\data:/winpath"));
        Assert.Equal(9000, ComposeFiles.WebPortOf(web with { Ports = web.Ports.Where(p => p.Target == 9000).ToList() }));
    }
}
