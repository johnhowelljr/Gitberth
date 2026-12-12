using System.Text.Json.Nodes;
using Gitberth.Audit;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Compose apps where b7's tests didn't go: every service on the shared network from the start and switched later, a web
/// service or a Compose file changed by a save, a port that's taken, Docker unable to suggest a free one, a service name
/// Compose doesn't take; docker compose's own answers that can't be read, a preview's file read without its data folder,
/// a folder that can't be made; and the rarer bits of a preview's file and of the .env Gitberth writes.
/// </summary>
public sealed class ComposeMoreLeftoversTests
{
    private const string TwoServices = """
        services:
          site:
            image: nginx:1.27
            ports: ["8080:80"]
          api:
            image: acme/api:1
            ports: ["9000"]
        """;

    private static ComposeApps Apps(AppsRig rig, AuditLog? audit = null) =>
        new(rig.Db, rig.Apps, rig.Actions, rig.Protector, rig.Home, rig.Health, rig.Stats, rig.Options, NullLogger<ComposeApps>.Instance, audit: audit);

    [Fact]
    public async Task An_inline_app_with_every_service_shared_changes_its_web_service_and_switch_by_saves()
    {
        using var rig = new AppsRig();
        var compose = Apps(rig);
        var created = await compose.CreateInlineAsync(new InlineComposeApp("Shop", TwoServices, "site", 80, []) { EveryServiceOnSharedNetwork = true }, deploy: false);
        Assert.True(await compose.EveryServiceSharedAsync(created.AppId));

        // The web service changes (the same file): its container is the api's now.
        Assert.Null((await compose.SaveInlineAsync(created.AppId, TwoServices, "api")).Problem);
        Assert.Equal("gb-shop_api", (await rig.RowAsync(a => a.Id == created.AppId))!.Container);
        // The switch alone, off and on again.
        Assert.Null((await compose.SaveInlineAsync(created.AppId, TwoServices, "api", everyServiceShared: false)).Problem);
        Assert.False(await compose.EveryServiceSharedAsync(created.AppId));
        Assert.Null((await compose.SaveInlineAsync(created.AppId, TwoServices, "api", everyServiceShared: true)).Problem);
        Assert.True(await compose.EveryServiceSharedAsync(created.AppId));
    }

    [Fact]
    public async Task A_git_compose_app_saves_its_file_and_web_service_and_deploys_with_them()
    {
        using var rig = new AppsRig();
        var audit = new AuditLog();
        var compose = Apps(rig, audit);
        var shop = await rig.AddAsync(new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", ComposeFile = "compose.yaml", WebService = "web", Container = "gb-shop_web",
        });

        var (problem, deployment) = await compose.SaveGitAsync(shop, "deploy/compose.yaml", "web");

        Assert.Null(problem);
        Assert.NotNull(deployment);
        Assert.Equal("deploy/compose.yaml", (await rig.RowAsync(a => a.Id == shop))!.ComposeFile);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("app.settings.changed", "Changed how Shop is deployed with Compose."), (entry.Action, entry.Summary));
    }

    [Fact]
    public async Task A_port_docker_cant_check_is_tried_as_asked_and_refused_with_why_and_a_name_compose_doesnt_take_is_refused()
    {
        Assert.Contains("characters Compose doesn't take", Assert.Single(ComposeApps.Problems("services:\n  \"web app\":\n    image: nginx:1.27\n", "web app")));

        // The app service as Program.cs builds it (with its host-port map), while Docker can't say which host ports are in
        // use: the file's own port is tried, and the check after it says why it can't be used yet.
        await using var page = new PageRig();
        page.Services.AddSingleton<Gitberth.Services.AppService>();
        var compose = page.Services.GetRequiredService<ComposeApps>();
        // Docker answers the list once (the names the slug is chosen against), then stops answering.
        var lists = 0;
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/containers/json", StringComparison.Ordinal) && Interlocked.Increment(ref lists) > 1
            ? throw new HttpRequestException("Docker isn't answering.") : Task.CompletedTask;

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => compose.CreateInlineAsync(new InlineComposeApp("Shop", TwoServices, "site", 80, []), deploy: false));

        Assert.StartsWith("Docker didn't say which host ports are in use", refused.Message);
    }

    [Fact]
    public async Task Docker_composes_answers_that_cant_be_read_and_a_preview_without_its_data_folder_say_why()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-compose-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var answer = new ProcessResult(0, "not json", "");
            var options = new GitberthOptions { DataDir = dir, RunningInContainer = true, OwnContainer = "gitberth" };
            var cli = new DockerCli(options)
            {
                Runner = (args, _, _) => Task.FromResult(args switch
                {
                    ["container", "inspect", "--format", "{{.Image}}", "gitberth"] => new ProcessResult(0, "sha256:abc\n", ""),
                    ["container", "inspect", "--format", "{{json .Mounts}}", "gitberth"] => new ProcessResult(0, "[]\n", ""),
                    _ => answer,
                }),
            };
            var runner = new ComposeRunner(TestEngines.Home(cli: cli), options, NullLogger<ComposeRunner>.Instance);
            var release = Path.Combine(dir, "compose", "shop", "abc1234");

            Assert.StartsWith("docker compose config gave something that isn't JSON:", (await runner.ConfigAsync("gb-shop", "compose.yaml", release, release, sandbox: false, default)).Error);
            answer = new ProcessResult(1, "", "validating /x/compose.yaml: services.web Additional property foo is not allowed\n");
            Assert.Equal("validating /x/compose.yaml: services.web Additional property foo is not allowed",
                (await runner.ConfigAsync("gb-shop", "compose.yaml", release, release, sandbox: false, default)).Error);
            answer = new ProcessResult(1, "", "");
            Assert.Equal("docker compose config failed.", (await runner.ConfigAsync("gb-shop", "compose.yaml", release, release, sandbox: false, default)).Error);
            Assert.Equal("Gitberth couldn't find where its data folder is on the Docker host.",
                (await runner.ConfigAsync("gb-shop", "compose.yaml", release, release, sandbox: true, default)).Error);

            // A resolved file that isn't there to read: nothing is announced from it, and the command runs all the same.
            answer = new ProcessResult(0, "", "");
            Assert.True((await runner.RunAsync("gb-shop", Path.Combine(dir, "gone.json"), release, ["up", "-d"])).Ok);

            // The data folder is a file: compose runs from the data folder itself.
            var file = Path.Combine(dir, "a-file");
            await File.WriteAllTextAsync(file, "x");
            Assert.Equal(file, new ComposeRunner(TestEngines.Home(cli: cli), new GitberthOptions { DataDir = file }, NullLogger<ComposeRunner>.Instance).WorkDir());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_rarer_bits_of_a_previews_file_and_the_env_file_are_written_as_compose_reads_them()
    {
        Assert.Same(ComposeImages.None, ComposeImages.Parse("{not json"));
        Assert.Equal("\"it's \\\"x\\\"\\r\"", ComposeEnvFile.Quote("it's \"x\"\r"));
        ComposeReleases.OwnerOnly(Path.Combine(Path.GetTempPath(), "gitberth-not-there-" + Guid.NewGuid().ToString("N"), "x"));
        // A service that only exposes a port that's neither a web one nor a database's: that's its web port.
        var api = ComposeFiles.Read("services:\n  api:\n    image: acme/api:1\n    ports: [\"4567\"]\n").Service("api")!;
        Assert.Equal(4567, ComposeFiles.WebPortOf(api));
        // An empty verbatim tag (!<>): YamlDotNet refuses it with an ArgumentException, said as YAML that can't be read.
        Assert.StartsWith("The YAML can't be read: Tag value must", ComposeFiles.Read("services:\n  web: !<> x\n").Error);

        var plan = ComposeTransform.Apply((JsonObject)JsonNode.Parse("""
            {"name":"whatever","services":{
              "web":{"image":"acme/web:1","ports":[{"target":80,"published":"8080"}]},
              "worker":{"build":{"context":"/data/compose/shop/abc1234","foo":"bar"}}},
             "secrets":{"key":{"environment":"APP_KEY","template_driver":"golang"}}}
            """)!, new ComposeTarget
        {
            Slug = "shop", WebService = "web", DeploymentId = 42, Trigger = DeployTrigger.Poll, ReleaseDir = "/data/compose/shop/abc1234",
            ReleaseHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop/abc1234", DataDir = "/data/compose/shop/data",
            DataHostDir = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop/data", Preview = true, Tag = "abc1234",
            Ports = [new PortMapping { Id = 1, ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true }],
            Kind = _ => PathKind.None, RelativeBinds = new HashSet<(string, string)>(), LinksOut = (_, _) => false, Variables = new HashSet<string> { "APP_KEY" },
        });

        var notes = string.Join("\n", plan.Notes);
        Assert.Null(plan.Model["services"]!["web"]!["ports"]);
        Assert.Contains("its build's foo", notes);
        Assert.Contains("The secret key is the preview's own (template_driver taken out).", notes);
    }
}
