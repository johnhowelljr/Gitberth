using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The small rules an app on a server goes by: its containers' names and labels, its templates' names, its card address,
/// run.json from its image with the app's own settings over it (as docker run puts them), its environment (the image's,
/// the app's over it, the agent's key last), the size of a container's own disk, and the one platform a server runs.
/// </summary>
public sealed class ServerBitsTests
{
    private static readonly ServerAppRef Shop = new(7, "shop", "4f1c2b3a-0000-4000-8000-00000000abcd");

    private static JsonObject Config() => new()
    {
        ["Entrypoint"] = new JsonArray("docker-entrypoint.sh"),
        ["Cmd"] = new JsonArray("node", "server.js"),
        ["WorkingDir"] = "/app",
        ["User"] = "node",
        ["StopSignal"] = "SIGQUIT",
        ["Healthcheck"] = new JsonObject { ["Test"] = new JsonArray("CMD-SHELL", "curl -f http://localhost/"), ["Interval"] = 30_000_000_000L, ["Retries"] = 3 },
    };

    [Fact]
    public void An_apps_containers_go_by_names_no_other_apps_can_have()
    {
        Assert.Equal(("gb-shop", "gb-shop--next", "gb-shop--prev", "gb-shop--old"),
            (ServerNames.Current("shop"), ServerNames.Next("shop"), ServerNames.Previous("shop"), ServerNames.Old("shop")));
        var labels = ServerNames.LabelsOf(Shop);
        Assert.Equal(new Dictionary<string, string>
        {
            ["gitberth.managed"] = "true", ["gitberth.install"] = "4f1c2b3a-0000-4000-8000-00000000abcd", ["gitberth.app"] = "7", ["gitberth.slug"] = "shop",
        }, labels);
        Assert.True(ServerNames.IsApps(labels, Shop));
        Assert.False(ServerNames.IsApps(labels, Shop with { AppId = 8 }));
        Assert.False(ServerNames.IsApps(labels, Shop with { InstallId = "0000" }));
        Assert.False(ServerNames.IsApps(new Dictionary<string, string> { ["gitberth.app"] = "7" }, Shop with { InstallId = "" }));
    }

    [Fact]
    public void Its_templates_carry_the_install_and_the_shipped_images_id()
    {
        Assert.Equal("gitberth-shop-4f1c2b3a-", ServerNames.TemplatePrefix(Shop));
        Assert.Equal("gitberth-shop-4f1c2b3a-0123456789ab.tar", ServerNames.TemplateFile(Shop, "sha256:0123456789abcdef0123"));
        Assert.Equal("gitberth-shop-4f1c2b3a-0123456789ab.tar", ServerNames.TemplateFile(Shop, "0123456789ABCDEF"));
    }

    [Fact]
    public void Its_card_address_is_drawn_as_proxmox_draws_its_own()
    {
        var macs = Enumerable.Range(0, 20).Select(_ => ServerNames.DrawMac()).ToList();

        Assert.All(macs, m => Assert.Matches("^BC:24:11:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}$", m));
        Assert.All(macs, m => Assert.True(ServerNames.IsMac(m)));
        Assert.True(macs.Distinct().Count() > 1);
        Assert.False(ServerNames.IsMac("bc:24:11:00:00:00"));
        Assert.False(ServerNames.IsMac("BC:24:11:00:00"));
        Assert.False(ServerNames.IsMac(null));
    }

    [Fact]
    public void Run_json_is_the_images_command_folder_user_stop_signal_and_health_check()
    {
        var run = ServerImages.RunSpec(Config(), null, railpack: false);

        Assert.Equal(
            """{"Entrypoint":["docker-entrypoint.sh"],"Cmd":["node","server.js"],"WorkingDir":"/app","User":"node","StopSignal":"SIGQUIT","Healthcheck":{"Test":["CMD-SHELL","curl -f http://localhost/"],"Interval":30000000000,"Retries":3}}""",
            run.ToJsonString());
        Assert.True(ServerImages.HasCommand(run));
        Assert.False(ServerImages.HasCommand(ServerImages.RunSpec(new JsonObject(), null, railpack: false)));
    }

    [Fact]
    public void The_apps_own_settings_go_over_the_images_as_docker_run_puts_them()
    {
        // Its own entrypoint drops the image's command; its own folder, user and stop signal win.
        var own = ServerImages.RunSpec(Config(), new GitExtras { Entrypoint = ["/bin/sh", "-c"], WorkingDir = "/srv", User = "1000:1000", StopSignal = "SIGTERM" }, false);
        Assert.Equal("""{"Entrypoint":["/bin/sh","-c"],"Cmd":null,"WorkingDir":"/srv","User":"1000:1000","StopSignal":"SIGTERM","Healthcheck":{"Test":["CMD-SHELL","curl -f http://localhost/"],"Interval":30000000000,"Retries":3}}""",
            own.ToJsonString());
        // Its own command keeps the image's entrypoint; on a Railpack image it goes as one word through its bash -c.
        Assert.Equal("""["worker","--fast"]""", ServerImages.RunSpec(Config(), new GitExtras { Command = ["worker", "--fast"] }, false)["Cmd"]!.ToJsonString());
        Assert.Equal("""["npm run start"]""", ServerImages.RunSpec(Config(), new GitExtras { Command = ["npm", "run", "start"] }, railpack: true)["Cmd"]!.ToJsonString());
        // An empty entrypoint of its own: none, and the command alone.
        var bare = ServerImages.RunSpec(Config(), new GitExtras { Entrypoint = [], Command = ["/app/run"] }, false);
        Assert.Null(bare["Entrypoint"]);
        Assert.Equal("""["/app/run"]""", bare["Cmd"]!.ToJsonString());
    }

    [Fact]
    public void A_health_check_of_its_own_keeps_what_it_doesnt_set_and_none_turns_the_images_off()
    {
        var custom = ServerImages.RunSpec(Config(), new GitExtras
        {
            Health = new GitHealth(HealthMode.Custom, ["CMD", "/app/check"], Timeout: TimeSpan.FromSeconds(5), StartPeriod: TimeSpan.FromSeconds(10)),
        }, false);
        Assert.Equal("""{"Test":["CMD","/app/check"],"Interval":30000000000,"Retries":3,"Timeout":5000000000,"StartPeriod":10000000000}""", custom["Healthcheck"]!.ToJsonString());
        Assert.Equal("""{"Test":["NONE"]}""", ServerImages.RunSpec(Config(), new GitExtras { Health = new GitHealth(HealthMode.Disabled) }, false)["Healthcheck"]!.ToJsonString());
        Assert.Null(ServerImages.RunSpec(new JsonObject { ["Cmd"] = new JsonArray("x") }, null, false)["Healthcheck"]);
    }

    [Fact]
    public void Its_environment_is_the_images_with_the_apps_over_it_and_the_agents_key_last()
    {
        var env = ServerImages.Env(["PATH=/usr/bin", "GREETING=image", "EMPTY", "GITBERTH_AGENT_KEY=from-the-image"],
            [new EnvValue("GREETING", "app", false), new EnvValue("TOKEN", "t", true), new EnvValue("GITBERTH_AGENT_KEY", "from-the-app", false)], "key");

        Assert.Equal(["PATH=/usr/bin", "GREETING=app", "EMPTY=", "TOKEN=t", "GITBERTH_AGENT_KEY=key"], env);
    }

    [Fact]
    public void Its_own_disk_is_twice_the_image_and_a_gib_more_at_least_two_gib()
    {
        Assert.Equal(2, ServerImages.RootGiB(0));
        Assert.Equal(2, ServerImages.RootGiB(12_000_000));
        Assert.Equal(2, ServerImages.RootGiB(500L << 20));
        Assert.Equal(3, ServerImages.RootGiB(600L << 20));
        Assert.Equal(5, ServerImages.RootGiB(2L << 30));
    }

    [Fact]
    public void A_server_runs_linux_amd64_images_only()
    {
        Assert.Null(ServerImages.Problem("x", new ImageInspect("sha256:1", "linux", "amd64", 1, [])));
        Assert.Equal("x is built for linux/arm64, and a Proxmox server runs linux/amd64 images only.",
            ServerImages.Problem("x", new ImageInspect("sha256:1", "linux", "arm64", 1, [])));
        Assert.Equal("x is built for windows/amd64, and a Proxmox server runs linux/amd64 images only.",
            ServerImages.Problem("x", new ImageInspect("sha256:1", "windows", "amd64", 1, [])));
        Assert.Equal("x is built for ?/?, and a Proxmox server runs linux/amd64 images only.", ServerImages.Problem("x", new ImageInspect("sha256:1", "", "", 1, [])));
    }

    [Fact]
    public void An_image_is_read_from_docker_image_inspect()
    {
        var image = ImageInspect.Parse("""[{"Id":"sha256:abc","Os":"linux","Architecture":"amd64","Size":1234,"Config":{"Env":["A=1","B=2"]}}]""")!;

        Assert.Equal(("sha256:abc", "linux", "amd64", 1234L), (image.Id, image.Os, image.Architecture, image.Size));
        Assert.Equal(["A=1", "B=2"], image.Env);
        Assert.Null(ImageInspect.Parse("[]"));
        Assert.Null(ImageInspect.Parse("not json"));
    }

    [Fact]
    public void The_agents_layer_is_gitberths_own_dockerfile()
    {
        Assert.Equal(
            "FROM ghcr.io/acme/shop:1.4\nCOPY gitberth-agent run.json /.gitberth/\nUSER root\nWORKDIR /\nSTOPSIGNAL SIGPWR\nENTRYPOINT [\"/.gitberth/gitberth-agent\", \"run\"]\nCMD []\n",
            ServerImages.Dockerfile("ghcr.io/acme/shop:1.4"));
        Assert.Equal("/.gitberth/gitberth-agent run", ProxmoxDeploys.AgentEntrypoint);
    }

    [Fact]
    public void Gitberths_notes_are_a_sentence_then_its_block_which_reads_back()
    {
        var notes = ProxmoxNotes.Write(" Shop. ", "gitberth/shop:2", new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" }, [(8080, "tcp"), (53, "udp"), (8080, "tcp")]);

        Assert.Equal("Shop.\n\n```gitberth\n{\"Image\":\"gitberth/shop:2\",\"Labels\":{\"a\":\"1\",\"b\":\"2\"},\"ExposedPorts\":{\"53/udp\":{},\"8080/tcp\":{}}}\n```\n", notes);
        var read = ProxmoxNotes.Read(notes);
        Assert.Equal(("gitberth/shop:2", "1"), (read.Image, read.Labels["a"]));
        Assert.Equal([(53, "udp"), (8080, "tcp")], read.Ports);
    }
}
