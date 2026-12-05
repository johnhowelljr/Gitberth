using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Creating an app when what's around it fails: Docker not answering while it's planned, an image that's only an ID and
/// isn't here, a create of the same name under way, a row, a network, a sync or an Activity line that can't be written, a
/// first start that fails with its container left or its row stuck, and an image Docker can't read after its pull. And a
/// web port published for the host only or on one address, as the plan says it.
/// </summary>
public sealed class AppCreatorLeftoversTests : IDisposable
{
    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.CreateSteps _steps = new();
    private readonly AuditLog _audit = new();
    private readonly LogLines<AppCreator> _log = new();

    public void Dispose()
    {
        _audit.Dispose();
        _db.Dispose();
    }

    private AppCreator Creator(HeldImages? held = null)
    {
        IImageEngine engine = held ?? (IImageEngine)_engine;
        var images = new ImageService(engine, new RegistryService(_db, ImageKit.Protector(), engine), new GitberthOptions { DataDir = Path.GetTempPath() }, new ImageKit.NoHttp(),
            NullLogger<ImageService>.Instance, _db) { ReadDisk = () => ImageKit.Plenty };
        return new AppCreator(_steps, images, new GitberthOptions { DataDir = Path.GetTempPath(), Network = "gitberth" }, _log, _audit);
    }

    private void Nginx() => _engine.Add(ImageKit.Image(ImageKit.Id('6'), ["nginx:1.27"], ["nginx@" + ImageKit.Digest('6')], exposed: ["80/tcp"]));

    [Fact]
    public async Task The_live_steps_remember_a_network_say_whats_left_and_discard_a_row_as_the_catalog_does()
    {
        await using var page = new PageRig();
        var creator = page.Services.GetRequiredService<AppCreator>();
        var steps = (ICreateSteps)typeof(AppCreator).GetField("_steps", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(creator)!;
        int appId;
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
        {
            var row = new AppDefinition { Name = "left", Slug = "left", Source = AppSource.Registry, ImageRef = "nginx:1.27" };
            db.Apps.Add(row);
            await db.SaveChangesAsync();
            appId = row.Id;
        }

        await steps.RememberAsync("gb-left", "media", "left", null, default);
        Assert.False(await steps.ExistsAsync("gb-nothing-here", default));
        await steps.DiscardAsync(appId, default);

        await using var after = await page.Rig.Db.CreateDbContextAsync();
        Assert.False(await after.Apps.AnyAsync(a => a.Id == appId));
    }

    [Fact]
    public async Task Docker_not_answering_while_its_drafted_and_planned_says_so_and_takes_defaults()
    {
        Nginx();
        var held = new HeldImages(_engine) { InfoFails = true };
        _steps.Fails["slug"] = new InvalidOperationException("Docker didn't list its containers.");
        _steps.Fails["policy"] = new InvalidOperationException("The settings couldn't be read.");
        _steps.Fails["lan"] = new HttpRequestException("No route to host.");
        _steps.Fails["ports"] = new HttpRequestException("Docker isn't answering.");
        var creator = Creator(held);

        var draft = await creator.DraftFromImageAsync("nginx:1.27", AppSource.Registry);
        Assert.Equal(("nginx", UpdatePolicy.Notify), (draft.Slug, draft.Options.Updates));
        var plan = await creator.PlanAsync(draft);

        var problems = plan.Problems.Select(p => p.Message).ToList();
        Assert.Contains("Docker didn't list its containers.", problems);
        Assert.Contains(problems, p => p.StartsWith("Docker couldn't be read to check the settings: ", StringComparison.Ordinal));
        Assert.Contains("this host", plan.Consequence);
    }

    [Fact]
    public async Task An_image_thats_only_an_id_and_isnt_here_cant_be_planned_and_a_paste_publishing_all_waits_for_the_pull()
    {
        var creator = Creator();
        var id = "sha256:" + new string('a', 64);

        var byId = await creator.PlanAsync(await creator.DraftFromParsedAsync(DockerRunParser.Parse($"docker run --name thing {id}")));
        Assert.Contains($"The image {ImageService.Short(id)} isn't on this host.", byId.Problems.Select(p => p.Message));

        var all = await creator.DraftFromParsedAsync(DockerRunParser.Parse("docker run -P nginx:9.9"));
        Assert.Contains(all.Issues, i => i.Text == "-P publishes every port the image exposes: they're listed once it's pulled.");
    }

    [Fact]
    public async Task A_second_plan_while_its_create_runs_says_so_and_a_web_port_for_the_host_or_one_address_is_said_as_it_is()
    {
        Nginx();
        var creator = Creator();
        var hostOnly = await creator.PlanAsync(await creator.DraftFromParsedAsync(DockerRunParser.Parse("docker run -p 127.0.0.1:8080:80 nginx:1.27")));
        Assert.EndsWith("Reached from the host at 127.0.0.1:8080.", hostOnly.Consequence);
        var custom = await creator.PlanAsync(await creator.DraftFromParsedAsync(DockerRunParser.Parse("docker run -p 10.1.1.5:8081:80 nginx:1.27")));
        Assert.EndsWith("Reached at 10.1.1.5:8081.", custom.Consequence);

        _steps.Held = new TaskCompletionSource<PortChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = creator.Start(hostOnly);
        Assert.Equal(hostOnly.Slug, job.Slug);
        await Eventually.UntilAsync(() => _steps.Timeline.Any(t => t.StartsWith("engine ", StringComparison.Ordinal)), "the create to reach the engine");
        var again = await creator.PlanAsync(hostOnly.Draft);
        Assert.Contains($"{hostOnly.Container} is being created already.", again.Problems.Select(p => p.Message));
        _steps.Held.SetResult(new PortChangeResult(PortChangeOutcome.Done, "It runs."));
        Assert.True((await job.Completion).Ok);
    }

    [Fact]
    public async Task A_create_whose_row_cant_be_written_fails_with_why_and_is_audited_as_a_local_image()
    {
        _engine.Add(ImageKit.Image(ImageKit.Id('7'), ["tool:dev"], [], exposed: []));
        var creator = Creator();
        var plan = await creator.PlanAsync(await creator.DraftFromImageAsync("tool:dev", AppSource.Local));
        _steps.Fails["add"] = new InvalidOperationException("database is locked");

        var result = await creator.Start(plan).Completion;

        Assert.Equal((false, $"Creating {plan.Container} failed: database is locked"), (result.Ok, result.Message));
        var entry = Assert.Single(_audit.Entries, e => e.Action == "app.created");
        Assert.Contains("the local image tool:dev", entry.Summary);
    }

    [Fact]
    public async Task A_create_that_works_though_its_networks_sync_and_activity_cant_be_written_is_done_and_audited_as_set_up_by_hand()
    {
        Nginx();
        var creator = Creator();
        var draft = await creator.DraftFromParsedAsync(DockerRunParser.Parse("docker run --network media -p 8090:80 nginx:1.27"));
        var plan = await creator.PlanAsync(draft with { Source = AppSource.Manual });
        _steps.Fails["remember"] = new InvalidOperationException("database is locked");
        _steps.Fails["sync"] = new InvalidOperationException("database is locked");
        _steps.Fails["activity"] = new InvalidOperationException("database is locked");

        var result = await creator.Start(plan).Completion;

        Assert.True(result.Ok, result.Message);
        Assert.True(_log.Has("Couldn't remember"));
        Assert.True(_log.Has("Couldn't bring"));
        Assert.True(_log.Has("Activity"));
        Assert.Contains("set up by hand", Assert.Single(_audit.Entries, e => e.Action == "app.created").Summary);
    }

    [Fact]
    public async Task A_first_start_that_fails_keeps_the_row_when_docker_cant_say_whats_left_and_logs_a_row_that_wont_go()
    {
        Nginx();
        _steps.Result = new PortChangeResult(PortChangeOutcome.RolledBack, "It stopped right after it started.");
        var creator = Creator();
        var plan = await creator.PlanAsync(await creator.DraftFromImageAsync("nginx:1.27", AppSource.Registry));

        _steps.Fails["exists"] = new HttpRequestException("Docker isn't answering.");
        var kept = await creator.Start(plan).Completion;
        Assert.Equal((false, (int?)1), (kept.Ok, kept.AppId));

        _steps.Fails.Clear();
        _steps.Fails["discard"] = new InvalidOperationException("database is locked");
        var other = await creator.PlanAsync(await creator.DraftFromImageAsync("nginx:1.27", AppSource.Registry) with { Name = "web2" });
        var lost = await creator.Start(other).Completion;
        Assert.False(lost.Ok);
        Assert.True(_log.Has("Couldn't remove the record of"));
    }

    [Fact]
    public async Task An_image_docker_cant_read_after_its_pull_keeps_the_drafts_ports_and_one_with_no_free_host_port_takes_its_own()
    {
        var pulled = false;
        _engine.Pulls["docker.io/library/nginx:1.27"] = (["{\"status\":\"Status: Downloaded newer image for nginx:1.27\"}"], () =>
        {
            Nginx();
            pulled = true;
        });
        var looks = 0;
        // The pull's own look at the image works; the next (what the image says, for the app) doesn't.
        var held = new HeldImages(_engine) { InspectFails = name => pulled && Interlocked.Increment(ref looks) == 2 ? new DockerApiException(500, "layer store is broken") : null };
        var creator = Creator(held);
        var plan = await creator.PlanAsync(await creator.DraftFromImageAsync("nginx:1.27", AppSource.Registry));
        Assert.True(plan.NeedsPull);

        var result = await creator.Start(plan).Completion;
        Assert.True(result.Ok, result.Message);
        Assert.True(_log.Has("Couldn't read nginx:1.27 after its pull"));

        // A port the image exposes, and no host port can be suggested: it's published on its own number.
        _steps.Fails["suggest"] = new InvalidOperationException("Docker didn't list its ports.");
        var fresh = new HeldImages(_engine);
        var draft = await Creator(fresh).DraftFromImageAsync("nginx:1.27", AppSource.Registry);
        Assert.Equal(80, Assert.Single(draft.Settings.Ports).HostPort);
    }
}
