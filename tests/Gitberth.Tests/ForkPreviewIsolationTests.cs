using System.Text.Json.Nodes;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Previews;

namespace Gitberth.Tests;

/// <summary>
/// A pull request from a fork is someone else's code: its preview's builds start from registries' images only and stay off
/// the host's network, it never mounts or runs another app's build, and it joins none of its parent's networks (the
/// security review, 2026-12-17).
/// </summary>
public class ForkPreviewIsolationTests
{
    private static ComposeTarget Target(bool fork) => new()
    {
        Slug = "shop-pr-12", WebService = "web", DeploymentId = 42, Trigger = DeployTrigger.Poll, ReleaseDir = "/data/compose/shop-pr-12/abc1234",
        ReleaseHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop-pr-12/abc1234", DataDir = "/data/compose/shop-pr-12/data",
        DataHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop-pr-12/data", Preview = true, FromFork = fork, Tag = "abc1234",
        Ports = [new PortMapping { Id = 1, ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true }],
        Kind = _ => PathKind.None, RelativeBinds = new HashSet<(string, string)>(), LinksOut = (_, _) => false,
    };

    [Fact]
    public void Another_apps_build_is_never_a_previews_by_any_of_its_names()
    {
        var target = Target(fork: true);
        // Docker Hub's own hosts, library/ and Podman's localhost/ name the same images: none of them gets past.
        foreach (var image in new[] { "gitberth/shop:abc1234", "docker.io/gitberth/shop:abc1234", "index.docker.io/gitberth/shop:abc1234",
                     "registry-1.docker.io/gitberth/shop:abc1234", "localhost/gitberth/shop:abc1234", "INDEX.DOCKER.IO/gitberth/shop:abc1234" })
            Assert.Equal("an image Gitberth built for another app, which a preview never runs.", ComposeTransform.OthersImage(image, target));
        // Its own builds, and images from a registry, are its to run.
        Assert.Null(ComposeTransform.OthersImage("gitberth/shop-pr-12/web:abc1234", target));
        Assert.Null(ComposeTransform.OthersImage("docker.io/library/nginx:1.27-alpine", target));
        Assert.Equal("nginx:1.27-alpine", ComposeTransform.Normalized("docker.io/library/nginx:1.27-alpine"));
    }

    [Fact]
    public void A_preview_can_mount_no_other_apps_build_and_a_forks_build_doesnt_get_the_hosts_network()
    {
        JsonObject Model() => (JsonObject)JsonNode.Parse("""
            {"name":"whatever","services":{
              "web":{"image":"nginx:1.27-alpine","volumes":[{"type":"image","source":"index.docker.io/gitberth/shop:abc1234","target":"/usr/share/nginx/html/p"}]},
              "worker":{"build":{"context":"/data/compose/shop-pr-12/abc1234","network":"host"}}}}
            """)!;

        // Production's image mounted to be served: refused, for any preview.
        var fork = ComposeTransform.Apply(Model(), Target(fork: true));
        Assert.Contains("The service web mounts the image index.docker.io/gitberth/shop:abc1234, an image Gitberth built for another app, which a preview never runs.",
            fork.Problems);
        // A fork's build loses the host's network; a branch's preview (the repo's own people) keeps what it asked for.
        Assert.Null(fork.Model["services"]!["worker"]!["build"]!["network"]);
        Assert.Contains("its build's network host", string.Join("\n", fork.Notes));
        var branch = ComposeTransform.Apply(Model(), Target(fork: false));
        Assert.Equal("host", branch.Model["services"]!["worker"]!["build"]!["network"]!.GetValue<string>());
    }

    [Fact]
    public void A_forks_preview_joins_none_of_its_parents_networks()
    {
        var parent = new AppDefinition
        {
            Id = 1, Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", Branch = "main",
            Networks = [new AppNetwork { Id = 1, Network = "backend", Alias = "api" }],
        };
        var preview = new AppDefinition { Slug = "orb-pr-12", ParentAppId = 1 };
        PreviewCopy.Sync(preview, parent, new PreviewInfo { Kind = PreviewKind.PullRequest, Branch = "patch-1", PullRequest = 12, Ref = "refs/pull/12/head", FromFork = true });
        Assert.Empty(preview.Networks);

        // The repo's own pull request still joins them, under no name of production's.
        var own = new AppDefinition { Slug = "orb-pr-13", ParentAppId = 1 };
        PreviewCopy.Sync(own, parent, new PreviewInfo { Kind = PreviewKind.PullRequest, Branch = "feature", PullRequest = 13, Ref = "refs/pull/13/head" });
        Assert.Equal(("backend", null), (Assert.Single(own.Networks).Network, own.Networks[0].Alias));
    }
}
