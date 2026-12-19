using System.Text.Json.Nodes;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Network;

namespace Gitberth.Tests;

/// <summary>
/// What a pull request from a fork's build may not do, as the verification of the security fixes found (2026-12-18): ADD
/// from the network (Docker's daemon fetches it from the host's own network, where 127.0.0.1 and every Docker network's
/// services answer), build from a remote context, or run an image named by a few characters of its ID.
/// </summary>
public class ForkBuildsTests
{
    [Fact]
    public void An_add_from_the_network_is_found_however_the_dockerfile_writes_it()
    {
        foreach (var dockerfile in new[]
        {
            "FROM alpine\nADD http://127.0.0.1:9000/x /x\n",
            "FROM alpine\nadd https://example.com/a.tgz /a\n",
            "FROM alpine\nADD --checksum=sha256:abc \\\n    https://example.com/a.tgz /a\n",
            "FROM alpine\nADD [\"https://example.com/a\", \"/a\"]\n",
            "FROM alpine\nADD git@github.com:acme/secret.git /src\n",
            "# escape=`\nFROM alpine\nADD `\n  http://10.1.1.80:2375/info /i\n",
        })
            Assert.NotNull(ForkBuilds.Fetch(dockerfile));

        foreach (var dockerfile in new[]
        {
            "FROM alpine\nADD ./app /app\nCOPY . /src\n",
            "FROM alpine\nRUN wget https://example.com/a.tgz\n",
            "FROM alpine\n# ADD https://example.com/a /a\nCOPY x /x\n",
            "FROM alpine\nADDITIONAL=1\n",
            "FROM alpine\nADD <<EOF /a\nhello\nEOF\n",
        })
            Assert.Null(ForkBuilds.Fetch(dockerfile));

        Assert.Equal("ADD --checksum=sha256:abc      https://example.com/a.tgz /a", ForkBuilds.Fetch("FROM alpine\nADD --checksum=sha256:abc \\\n    https://example.com/a.tgz /a\n"));
    }

    private static ComposeTarget Target(bool fork) => new()
    {
        Slug = "shop-pr-12", WebService = "web", DeploymentId = 42, Trigger = DeployTrigger.Poll, ReleaseDir = "/data/compose/shop-pr-12/abc1234",
        ReleaseHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop-pr-12/abc1234", DataDir = "/data/compose/shop-pr-12/data",
        DataHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop-pr-12/data", Preview = true, FromFork = fork, Tag = "abc1234",
        Ports = [new PortMapping { Id = 1, ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true }],
        Kind = _ => PathKind.None, RelativeBinds = new HashSet<(string, string)>(), LinksOut = (_, _) => false,
    };

    [Fact]
    public void A_forks_compose_build_from_the_network_is_refused_and_a_branchs_isnt()
    {
        JsonObject Model(string context, JsonObject? more = null) => new()
        {
            ["name"] = "whatever",
            ["services"] = new JsonObject
            {
                ["web"] = new JsonObject { ["image"] = "nginx:1.27-alpine" },
                ["worker"] = new JsonObject { ["build"] = new JsonObject { ["context"] = context, ["additional_contexts"] = more } },
            },
        };
        const string said = "The service worker builds from a context on the network: a pull request from a fork builds from its own files only.";
        Assert.Contains(said, ComposeTransform.Apply(Model("https://github.com/acme/tools.git#main"), Target(fork: true)).Problems);
        Assert.Contains(said, ComposeTransform.Apply(Model("/data/compose/shop-pr-12/abc1234", new JsonObject { ["x"] = "http://127.0.0.1:9000/ctx.tar" }), Target(fork: true)).Problems);
        Assert.DoesNotContain(said, ComposeTransform.Apply(Model("https://github.com/acme/tools.git#main"), Target(fork: false)).Problems);
    }

    [Fact]
    public void An_image_named_by_a_few_characters_of_its_id_is_never_a_previews()
    {
        var target = Target(fork: true);
        foreach (var image in new[] { "4f2a", "4f2a1c", "sha256:4f2a1c9b" })
            Assert.Equal("an image ID, which a preview never runs: name an image by its repository.", ComposeTransform.OthersImage(image, target));
        Assert.Null(ComposeTransform.OthersImage("abc", target));
        Assert.Null(ComposeTransform.OthersImage("redis:8", target));
    }

    [Fact]
    public void A_builds_log_never_shows_its_apps_cache_namespace()
    {
        var key = new byte[32];
        new Random(7).NextBytes(key);
        var written = CacheMounts.Apply("FROM golang\nRUN --mount=type=cache,id=gomod,target=/go/pkg/mod go build\n", CacheMounts.IdPrefix(key, 3));
        Assert.DoesNotContain(CacheMounts.Scope(key, 3), written, StringComparison.Ordinal);
        Assert.Contains($"id={CacheMounts.IdPrefix(key, 3)}-gomod", written, StringComparison.Ordinal);
        Assert.NotEqual(CacheMounts.Scope(key, 3), CacheMounts.IdPrefix(key, 3));
    }
}
