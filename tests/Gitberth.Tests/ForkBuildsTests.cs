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

        // Lines joined as BuildKit joins them: the next line's text right after the one before, without the escape.
        Assert.Equal("ADD --checksum=sha256:abc     https://example.com/a.tgz /a", ForkBuilds.Fetch("FROM alpine\nADD --checksum=sha256:abc \\\n    https://example.com/a.tgz /a\n"));
    }

    [Fact]
    public void An_add_whose_source_buildkit_makes_into_an_address_is_found_too()
    {
        // The security review of 2026-12-21: BuildKit expands ARG and ENV values (a Compose service's build.args among
        // them) in ADD's sources before it decides a source is a URL, and its shell words drop quotes and escapes first; it
        // joins a line's continuation without a space, passes over comment and empty lines inside one, and reads the escape
        // directive only among the first lines. Each of these got past a check of the text as written.
        foreach (var dockerfile in new[]
        {
            "FROM nginx:alpine\nARG U=http://127.0.0.1:2375/containers/json?all=1\nADD $U /usr/share/nginx/html/leak.json\n",
            "FROM alpine\nENV U=http://127.0.0.1:2375/info\nADD ${U} /i\n",
            "FROM alpine\nARG U\nADD --chmod=644 $U /i\n",
            "FROM alpine\nARG U\nADD [\"$U\", \"/i\"]\n",
            "FROM alpine\nARG U\nADD [\"\\u0024U\", \"/i\"]\n",
            "FROM alpine\nADD [\"http:\\/\\/127.0.0.1:2375/info\", \"/i\"]\n",
            "FROM alpine\nADD http:\\/\\/127.0.0.1:2375/info /i\n",
            "FROM alpine\nADD http:'//'127.0.0.1:2375/info /i\n",
            "FROM alpine\nADD deploy@git.example.com:acme/secret.git /src\n",
            "FROM alpine\nADD http:/\\\n/127.0.0.1:2375/info /i\n",
            "FROM alpine\nADD \\\n\n    http://127.0.0.1:2375/info /i\n",
            "FROM alpine\nARG U\nADD \\\n  # the file\n    $U /i\n",
            "# see https://example.com/?a=b\n# escape=`\nFROM alpine\nADD \\\n    http://127.0.0.1:2375/info /i\n",
            "FROM alpine\nRUN echo \\\f\nADD http://127.0.0.1:2375/info /i\n",
            "FROM alpine AS base\nONBUILD ADD http://127.0.0.1:2375/info /i\nFROM base\n",
            "FROM alpine\nADD [\"\\ud800\", \"http:\\/\\/127.0.0.1:2375/info\", \"/i\"]\n",
        })
            Assert.True(ForkBuilds.Fetch(dockerfile) is not null, dockerfile);

        // Its own files, wherever they go, stay fine: a variable in the destination or a flag, a name with an @ in it.
        foreach (var dockerfile in new[]
        {
            "FROM alpine\nADD ./app $APP_HOME/\n",
            "FROM alpine\nADD --chown=${UID}:${GID} ./app /app\n",
            "FROM alpine\nADD [\"./a b\", \"/x\"]\n",
            "FROM alpine\nADD icons/logo@2x.png /app/\n",
            "FROM alpine\nCOPY $SRC /x\n",
            "FROM alpine\nADD --chown=app:app \\\n    ./src /app/src\n",
        })
            Assert.True(ForkBuilds.Fetch(dockerfile) is null, dockerfile);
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
