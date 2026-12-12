using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Keeper;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's actions where they go wrong or take the long way, on CT 101's containers, with Program.cs's wiring (an audit
/// log, the change engine for ports, the databases): a failed start, stop or restart recorded with what couldn't be done,
/// a recreate with nothing to run again, an image app's ports planned and applied, deletions that fail or take their
/// databases, what's never removed, the keep-running check's put-back and waits, a Compose app's start and down, the
/// container list's refusals and warnings, and a deploy hook whose call or note fails.
/// </summary>
public sealed class AppActionsLeftoversTests
{
    /// <summary>AppActions and ContainerService as Program.cs builds them: an audit log, the ports' change engine, the databases.</summary>
    private sealed class Wired : IDisposable
    {
        public AppsRig Rig { get; } = new();
        public AuditLog Audit { get; } = new();
        public AppActions Actions { get; }
        public ContainerService Containers { get; }

        public Wired()
        {
            var rig = Rig;
            Directory.CreateDirectory(rig.Options.WorkDir);
            ContainerService? containers = null;
            AppSettingsService? settings = null;
            Actions = new AppActions(rig.Db, rig.Queue, rig.Home, rig.AppLocks, rig.Options, rig.RepoVariables, rig.Domains, rig.Restarts, rig.Apps,
                NullLogger<AppActions>.Instance, rig.Catalog, new Lazy<ContainerService>(() => containers!), changer: null,
                settings: new Lazy<AppSettingsService>(() => settings!), rig.Network, rig.Titles, rig.Health, rig.PreviewGate, audit: Audit,
                databases: new Lazy<DatabaseService>(() => throw new InvalidOperationException("The databases can't be read now.")));
            Containers = containers = new ContainerService(rig.Home, rig.Apps, Actions, rig.Titles, rig.Stats, rig.Options, rig.Db, rig.ContainerLocks, changer: null, rig.Network);
            var engine = new DockerEngine(rig.Api);
            var host = new FakeHost(new FakeEngine(new FakeClock()));
            PortChanger? changer = null;
            var updater = new ContainerUpdater(TestEngines.Home(recreate: engine), rig.ContainerLocks, new Lazy<PortChanger>(() => changer!), rig.Activity, NullLogger<ContainerUpdater>.Instance);
            changer = new PortChanger(TestEngines.Home(recreate: engine), rig.Journal, rig.ContainerLocks, host, host, host, host, containers, rig.Options, NullLogger<PortChanger>.Instance, updater: updater);
            settings = new AppSettingsService(rig.Catalog, rig.Apps, new Lazy<AppActions>(() => Actions), changer, updater, TestEngines.Home(recreate: engine), rig.AppLocks, rig.Domains,
                rig.Health, rig.Restarts, rig.Protector, rig.Db, rig.Options, rig.Activity, NullLogger<AppSettingsService>.Instance);
        }

        public void Dispose() => Rig.Dispose();
    }

    [Fact]
    public async Task A_start_stop_or_restart_docker_refuses_is_recorded_with_what_couldnt_be_done()
    {
        using var w = new Wired();
        w.Rig.Engine.Failing["start"] = "Error response from daemon: cannot start";
        w.Rig.Engine.Failing["stop"] = "Error response from daemon: cannot stop";
        w.Rig.Engine.Failing["restart"] = "Error response from daemon: cannot restart";
        Assert.NotNull(await w.Actions.StartAsync(w.Rig.OrbId));
        Assert.NotNull(await w.Actions.StopAsync(w.Rig.OrbId));
        Assert.NotNull(await w.Actions.RestartAsync(w.Rig.OrbId));
        var said = w.Audit.Entries.Select(e => e.Summary).ToList();
        Assert.Contains(said, s => s.StartsWith("Couldn't start orb: ", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith("Couldn't stop orb: ", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith("Couldn't restart orb: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_recreate_with_no_image_to_run_again_deploys_the_app_again()
    {
        using var w = new Wired();
        await using (var db = w.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == w.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, (string?)null));
        var id = await w.Actions.RecreateAsync(w.Rig.OrbId, DeployTrigger.Start);
        await using var check = w.Rig.Db.CreateDbContext();
        Assert.Equal((w.Rig.OrbId, DeployTrigger.Start), await check.Deployments.AsNoTracking().Where(d => d.Id == id).Select(d => ValueTuple.Create(d.AppId, d.Trigger)).SingleAsync());
    }

    [Fact]
    public async Task An_image_apps_ports_are_planned_and_applied_now_and_what_stops_them_is_said()
    {
        using var w = new Wired();
        var postgres = (await w.Rig.Catalog.AdoptAsync("postgres")).Id;
        var loaded = AppSettingsModel.PortsKey((await w.Rig.Apps.GetAsync(postgres))!.Ports);
        PortRow Row(int port, PortAccess access = PortAccess.Internal, int? hostPort = null) => new() { ContainerPort = port, Protocol = "tcp", Access = access, HostPort = hostPort };

        // As they are: nothing to do.
        var same = await w.Actions.ApplyPortsAsync(postgres, [Row(5432)], loaded, applyNow: true);
        Assert.Empty(same.Problems);
        // sample-index's port on another host port: the change engine recreates it, and the tests' Docker refuses that.
        var index = (await w.Rig.Catalog.AdoptAsync("sample-index")).Id;
        var moved = await w.Actions.ApplyPortsAsync(index, [Row(80, PortAccess.Lan, 9200)], AppSettingsModel.PortsKey((await w.Rig.Apps.GetAsync(index))!.Ports), applyNow: true);
        Assert.NotEmpty(moved.Problems);
    }

    [Fact]
    public async Task A_deletion_that_fails_is_recorded_and_a_preview_that_wont_go_leaves_its_parent_as_it_was()
    {
        using var w = new Wired();
        var preview = await w.Rig.AddAsync(new AppDefinition { Name = "orb · PR #1", Slug = "orb-pr-1", Owner = "acme", Repo = "orb", ParentAppId = w.Rig.OrbId, AutoDeploy = false });
        await w.Rig.AddAsync(new PreviewInfo { AppId = preview, ParentAppId = w.Rig.OrbId, Kind = PreviewKind.PullRequest, PullRequest = 1, Branch = "fix" });
        w.Rig.Engine.BeforeCommand = line => line.StartsWith("rm", StringComparison.Ordinal) && line.Contains("orb-pr-1", StringComparison.Ordinal)
            ? Task.FromException(new IOException("Docker hung up.")) : Task.CompletedTask;

        Assert.Equal("Docker hung up.", (await Assert.ThrowsAsync<IOException>(() => w.Actions.DeleteAsync(w.Rig.OrbId, removeImages: false, removeVolumes: false))).Message);
        var orb = await w.Rig.RowAsync(a => a.Id == w.Rig.OrbId);
        Assert.Equal(DesiredState.Running, orb!.DesiredState);
        Assert.Contains(w.Audit.Entries, e => e.Summary == "Couldn't delete orb: Docker hung up." && e.Outcome == AuditOutcome.Failed);

        // Kanban goes; its databases can't be let go of now, which never keeps it.
        w.Rig.Engine.BeforeCommand = null;
        await w.Actions.DeleteAsync(w.Rig.KanbanId, removeImages: false, removeVolumes: false);
        Assert.Null(await w.Rig.RowAsync(a => a.Id == w.Rig.KanbanId));
        // A container Gitberth only keeps a row for is removed as a container is.
        var index = (await w.Rig.Catalog.AdoptAsync("sample-index")).Id;
        await w.Actions.DeleteAsync(index, removeImages: false, removeVolumes: false);
        Assert.Contains("docker rm -f sample-index", w.Rig.Engine.Writes);
    }

    [Fact]
    public async Task Gitberth_itself_and_a_deploys_old_container_are_never_removed_and_dockers_refusal_is_said()
    {
        using var w = new Wired();
        var options = new RemoveOptions(false, false, false);
        Assert.Equal("Gitberth can't stop or remove its own container. Use docker compose on the host for that.", (await w.Actions.RemoveAsync("gitberth", options)).Message);
        w.Rig.Engine.AddLike("gb-kanban", "gb-kanban" + DeployPipeline.PreviousSuffix);
        Assert.Equal("This is a deploy's temporary or previous container, which Gitberth removes itself.", (await w.Actions.RemoveAsync("gb-kanban" + DeployPipeline.PreviousSuffix, options)).Message);
        w.Rig.Engine.Failing["rm"] = "Error response from daemon: removal of container sample-index is already in progress";
        var refused = await w.Actions.RemoveAsync("sample-index", options);
        Assert.Equal((false, "Error response from daemon: removal of container sample-index is already in progress"), (refused.Ok, refused.Message));
    }

    [Fact]
    public async Task The_keep_running_check_puts_a_moved_aside_container_back_and_waits_for_a_running_deploy()
    {
        using var w = new Wired();
        // An adopted container isn't made again by Gitberth.
        var tunnel = (await w.Rig.Catalog.AdoptAsync("cloudflare-tunnel")).Id;
        Assert.Equal("Gitberth doesn't make cloudflare-tunnel by itself.", (await w.Actions.BringBackAsync(new BringBackRequest(tunnel, BringBackKind.Recreate))).Error);
        // A deploy of orb is running: the check waits.
        var building = new Deployment { AppId = w.Rig.OrbId, Status = DeployStatus.Building, Trigger = DeployTrigger.Manual, QueuedAt = DateTime.UtcNow };
        await w.Rig.AddAsync(building);
        Assert.True((await w.Actions.BringBackAsync(new BringBackRequest(w.Rig.OrbId, BringBackKind.Recreate))).Busy);

        // orb's container was moved aside by a deploy cut short: it goes back, as Docker lets it.
        await using (var db = w.Rig.Db.CreateDbContext())
            await db.Deployments.Where(d => d.Id == building.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Failed));
        w.Rig.Engine.Remove("gb-orb");
        w.Rig.Engine.AddLike("gb-kanban", "gb-orb" + DeployPipeline.PreviousSuffix);
        w.Rig.Engine.Failing["rename"] = "Error response from daemon: name in use\n  conflict";
        Assert.Equal(("conflict", KeepHow.PutBack), (await w.Actions.BringBackAsync(new BringBackRequest(w.Rig.OrbId, BringBackKind.Recreate))) is var r ? (r.Error, r.How) : default);
        w.Rig.Engine.Failing.Remove("rename");
        var back = await w.Actions.BringBackAsync(new BringBackRequest(w.Rig.OrbId, BringBackKind.Recreate));
        Assert.Equal(KeepHow.PutBack, back.How);
        Assert.Contains("docker rename gb-orb" + DeployPipeline.PreviousSuffix + " gb-orb", w.Rig.Engine.Writes);
    }

    [Fact]
    public async Task A_compose_app_missing_a_service_starts_with_its_release_and_its_down_takes_its_leftovers()
    {
        await using var page = new PageRig();
        Directory.CreateDirectory(page.Rig.Options.WorkDir);
        var shop = (await ComposeShop.AddAsync(page)).Summary.AppId!.Value;
        int release;
        await using (var db = page.Rig.Db.CreateDbContext())
            release = await db.Deployments.Where(d => d.AppId == shop).Select(d => d.Id).SingleAsync();
        var releases = ComposeReleases.For(page.Rig.Options, "shop");
        Directory.CreateDirectory(releases.Dir("abc1234"));
        await File.WriteAllTextAsync(Path.Combine(releases.Dir("abc1234"), ComposeReleases.ResolvedName(release)), "{}");
        Directory.CreateDirectory(releases.DataDir);

        // cache, which its release names, has no container: Start brings the release up again.
        Assert.Null(await page.Rig.Actions.StartAsync(shop));
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.True(await db.Deployments.AnyAsync(d => d.AppId == shop && d.Trigger == DeployTrigger.Start));
        // Without its release kept, it's deployed again.
        Directory.Delete(releases.Dir("abc1234"), recursive: true);
        Assert.Null(await page.Rig.Actions.StartAsync(shop));

        // Down, its images and data kept: its leftovers go, its releases go, its data folder stays.
        Directory.CreateDirectory(releases.Dir("def5678"));
        await page.Rig.Actions.DeleteAsync(shop, removeImages: false, removeVolumes: false);
        Assert.Contains(page.Rig.Engine.Writes, w => w.StartsWith("docker rm ", StringComparison.Ordinal) && w.Contains("shop", StringComparison.Ordinal));
        Assert.False(Directory.Exists(releases.Dir("def5678")));
        Assert.True(Directory.Exists(releases.DataDir));
    }

    [Fact]
    public async Task A_compose_apps_own_tag_that_wont_go_is_left_for_the_disk_cleanup()
    {
        await using var page = new PageRig();
        Directory.CreateDirectory(page.Rig.Options.WorkDir);
        var shop = (await ComposeShop.AddAsync(page)).Summary.AppId!.Value;
        page.Rig.Engine.Tags.Add("gitberth/shop/web:1");
        page.Rig.Engine.Failing["image rm gitberth/shop/web:1"] = "Error: image is being used by a stopped container";
        await page.Rig.Actions.DeleteAsync(shop, removeImages: true, removeVolumes: true);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.True(await db.Settings.AnyAsync(s => s.Value != null && s.Value.Contains("gitberth/shop/")));
    }

    [Fact]
    public async Task The_container_list_refuses_what_isnt_its_to_do_and_warns_who_relies_on_a_container()
    {
        using var w = new Wired();
        // An app's own container goes through the app.
        var orb = (await w.Containers.FindAsync("gb-orb"))!;
        await w.Containers.RunAsync(orb, ContainerAction.Stop);
        await w.Containers.RunAsync(orb, ContainerAction.Restart);
        Assert.Equal("Delete the app on its page instead: that removes its container too.", ContainerService.Refusal(orb, ContainerAction.Remove));

        // An app's own Redis, and a Compose app's service.
        var redis = orb with { Role = ContainerRole.AppInternal, Container = orb.Container with { Labels = new Dictionary<string, string> { [DatabaseNames.MemberLabel] = "redis", ["gitberth.app"] = "orb" } } };
        Assert.StartsWith("This is an app's own Redis", ContainerService.Refusal(redis, ContainerAction.Stop));
        var service = orb with { Role = ContainerRole.AppInternal, Container = orb.Container with { Labels = new Dictionary<string, string> { [ComposeNames.ServiceLabel] = "worker" } } };
        Assert.StartsWith("This is a service of orb", ContainerService.Refusal(service, ContainerAction.Stop));

        // Gitberth itself, the tunnel, and a database another app names.
        Assert.Contains("Gitberth restarts: this page reconnects in a few seconds, and a deploy that's running is tried again.",
            await w.Containers.WarningsAsync((await w.Containers.FindAsync("gitberth"))!, ContainerAction.Restart));
        Assert.Contains(await w.Containers.WarningsAsync((await w.Containers.FindAsync("cloudflare-tunnel"))!, ContainerAction.Stop), s => s.StartsWith("Every domain it serves stops answering", StringComparison.Ordinal));
        ((JsonArray)w.Rig.Engine.Inspect("gb-orb")["Config"]!["Env"]!).Add("DATABASE_URL=postgres://orb:s3cret@postgres:5432/orb");
        Assert.Contains(await w.Containers.WarningsAsync((await w.Containers.FindAsync("postgres"))!, ContainerAction.Stop), s => s.StartsWith("orb uses it", StringComparison.Ordinal));

        // An old copy of a database doesn't start next to the one running on its data; the running one restarts.
        w.Rig.Engine.AddLike("postgres", "pg-copy");
        w.Rig.Engine.SetRunning("pg-copy", DateTime.UtcNow.AddHours(-1));
        Assert.NotNull(await w.Containers.RunContainerAsync("postgres", database: true, ContainerAction.Start));
        Assert.Null(await w.Containers.RunContainerAsync("pg-copy", database: true, ContainerAction.Restart));
        Assert.True(ContainerService.IsDatabase("acme/store:1", JsonNode.Parse("""{"ExposedPorts":{"5432/tcp":{}}}""")));
    }

    [Fact]
    public async Task A_deploy_hook_whose_call_fails_answers_500_and_one_whose_note_cant_be_written_still_answers()
    {
        using var rig = new AppsRig();
        var hooks = new DeployHooks(rig.Db, rig.Protector, rig.Catalog);
        var endpoint = new DeployHookEndpoint(hooks, rig.Actions, new NoUpdates(), rig.Activity, NullLogger<DeployHookEndpoint>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new BrokenBody();
        await endpoint.HandleAsync(context);
        Assert.Equal(500, context.Response.StatusCode);

        var hook = (await hooks.CreateAsync("gb-orb", "CMS")).Hook!;
        await using (var db = rig.Db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
            var table = db.Model.FindEntityType(typeof(ActivityEntry))!.GetTableName()!;
            await db.Database.ExecuteSqlRawAsync(string.Concat("ALTER TABLE \"", table, "\" RENAME TO ActivityGone"));
        }
        Assert.Equal(409, (await endpoint.CallAsync(hook.Token, "10.1.1.9")).Status);
    }

    private sealed class NoUpdates : IHookUpdates
    {
        public Task<Task?> UpdateFromHookAsync(string key, string hookName, CancellationToken ct = default) => Task.FromResult<Task?>(null);
    }

    /// <summary>A request body the connection loses while it's read.</summary>
    private sealed class BrokenBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The connection was lost.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The connection was lost.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
