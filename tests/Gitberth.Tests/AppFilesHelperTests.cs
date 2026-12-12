using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Services;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// The Files tab's helpers: one for each mount of an app's container, made by the first look and used by every listing,
/// read and change after it (looks at once wait for its one start), never another container's or another mount's; kept
/// while a tab holds it, gone when the last tab that held it lets go (once what runs in it is done) or when nobody used it
/// for its idle time; one that died or was removed meanwhile replaced, the script run in the new one; the ones a stopped
/// Gitberth left behind swept at the start (never this run's own), and every one removed at the stop.
/// </summary>
public sealed class AppFilesHelperTests
{
    private static readonly FileMount Data = new("gb-orb-data", "/var/lib/docker/volumes/gb-orb-data/_data", "/data", ReadOnly: false);
    private static readonly FileMount Config = new(null, "/srv/gb-orb/config", "/config", ReadOnly: true);

    private static FilesOf Of(FileMount? mount = null) => new("orb", 1, "gb-orb", mount ?? Data);

    // Gitberth in its own container (its image read by the docker CLI), over the Docker kept here. The idle helpers are
    // looked at only when a test says so.
    private static AppFiles Files(FilesDocker docker, TimeProvider? clock = null)
    {
        var options = new GitberthOptions { DataDir = Path.GetTempPath(), RunningInContainer = true, OwnContainer = "gitberth" };
        var cli = new DockerCli(options) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(0, "sha256:own\n", "")) };
        return new AppFiles(TestEngines.Of(api: docker.Api), new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), options, NullLogger<AppFiles>.Instance, clock: clock)
        {
            ReapEvery = TimeSpan.FromHours(1),
        };
    }

    private static List<string> Binds(JsonObject body) => body["HostConfig"]!["Binds"]!.AsArray().Select(b => (string)b!).ToList();

    [Fact]
    public async Task One_helper_serves_every_listing_read_and_change_of_a_mount_and_looks_at_once_wait_for_its_one_start()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);

        // Three looks while the helper starts: one helper, one start, three listings.
        var starting = docker.HoldStarts();
        var looks = Enumerable.Range(0, 3).Select(_ => files.ListAsync("gb-orb", Data, "")).ToList();
        await docker.StartAsked.Task.WaitAsync(Wait);
        starting.SetResult();
        foreach (var listing in await Task.WhenAll(looks)) Assert.Equal(["a.txt"], listing.Entries.Select(e => e.Name));
        var (helper, body) = Assert.Single(docker.Made);

        // Everything after it runs in it too: nothing more is made or removed.
        Assert.Equal(("hello", (string?)null), await files.ReadTextAsync("gb-orb", Data, "a.txt"));
        Assert.True((await files.WriteAsync(Of(), "", "b.txt", new MemoryStream("new"u8.ToArray()))).Ok);
        Assert.True((await files.MakeFolderAsync(Of(), "", "logs")).Ok);
        Assert.True((await files.RenameAsync(Of(), "", "b.txt", "c.txt")).Ok);
        Assert.True((await files.DeleteAsync(Of(), "", "c.txt")).Ok);
        var into = new MemoryStream();
        Assert.Null(await files.DownloadAsync(Of(), "logs", folder: true, into));
        Assert.Equal("tar", Encoding.UTF8.GetString(into.ToArray()));
        Assert.Single(docker.Made);
        Assert.Empty(docker.Removed);
        Assert.Equal(1, docker.Starts);
        Assert.All(docker.Ran, r => Assert.Equal(helper, r.Container));
        Assert.Equal(9, docker.Ran.Count);
        Assert.Equal(("b.txt", "new"), (docker.Ran.Single(r => r.Script == AppFiles.WriteScript).Args[1], docker.Ran.Single(r => r.Script == AppFiles.WriteScript).Input));
        // The volume and nothing else: read-only at /mnt, where the listings, reads and downloads went; read-write at /w,
        // where the changes went.
        Assert.Equal(["gb-orb-data:/mnt:ro,nocopy", "gb-orb-data:/w:rw,nocopy"], Binds(body));
    }

    [Fact]
    public async Task Each_app_container_and_each_mount_has_a_helper_of_its_own_and_one_the_app_reads_only_is_never_writable()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);

        await files.ListAsync("gb-orb", Data, "");
        await files.ListAsync("gb-orb", Data, "logs");
        // Another app's container with the same volume, and the app's read-only folder: a helper each.
        await files.ListAsync("gb-web", Data, "");
        await files.ListAsync("gb-orb", Config, "");

        Assert.Equal(3, docker.Made.Count);
        var (orb, web, config) = (docker.Made[0], docker.Made[1], docker.Made[2]);
        Assert.Equal([orb.Name, orb.Name, web.Name, config.Name], docker.Ran.Select(r => r.Container));
        Assert.Equal(["gb-orb-data:/mnt:ro,nocopy", "gb-orb-data:/w:rw,nocopy"], Binds(orb.Body));
        Assert.Equal(["gb-orb-data:/mnt:ro,nocopy", "gb-orb-data:/w:rw,nocopy"], Binds(web.Body));
        // The folder the app reads only: read-only at /mnt, writable nowhere, and a change refused before Docker hears of it.
        Assert.Equal(["/srv/gb-orb/config:/mnt:ro"], Binds(config.Body));
        Assert.Equal("/config is mounted read-only in the app, so Gitberth doesn't change it here.",
            (await files.WriteAsync(Of(Config), "", "x.txt", new MemoryStream("x"u8.ToArray()))).Message);
        Assert.False((await files.RenameAsync(Of(Config), "", "a.txt", "b.txt")).Ok);
        Assert.Equal(4, docker.Ran.Count);
    }

    [Fact]
    public async Task A_helper_goes_when_the_last_tab_that_held_it_lets_go_but_never_under_a_script_still_running()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        var one = files.Hold();
        var two = files.Hold();
        await files.ListAsync("gb-orb", Data, "", one);
        await files.ListAsync("gb-orb", Data, "", two);
        var helper = Assert.Single(docker.Made).Name;

        // One tab closes: the other still has it.
        await one.DisposeAsync();
        Assert.Empty(docker.Removed);

        // The other closes while its download runs: the helper goes once the download is done, never under it.
        var held = docker.HoldExecs();
        var into = new MemoryStream();
        var download = files.DownloadAsync(Of(), "a.txt", folder: false, into, two);
        await docker.ExecHeld.Task.WaitAsync(Wait);
        await two.DisposeAsync();
        Assert.Empty(docker.Removed);
        held.SetResult();
        Assert.Null(await download.WaitAsync(Wait));
        Assert.Equal("hello", Encoding.UTF8.GetString(into.ToArray()));
        await docker.RemovedAsync(helper);

        // A tab that let go already holds nothing: the helper its late look starts stays for its idle time, then goes.
        await files.ListAsync("gb-orb", Data, "", two);
        Assert.Equal(2, docker.Made.Count);
        await two.DisposeAsync();
        await one.DisposeAsync();
        Assert.Equal([helper], docker.Removed);
        await files.DisposeAsync();
        Assert.Equal([helper, docker.Made[1].Name], docker.Removed);
    }

    [Fact]
    public async Task Before_an_apps_volumes_are_removed_its_helpers_go_held_or_not_and_one_already_going_is_waited_for()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        var tab = files.Hold();
        await files.ListAsync("gb-orb", Data, "", tab);
        await files.ListAsync("gb-orb", Config, "", tab);
        await files.ListAsync("gb-web", Data, "", tab);
        var (data, config, web) = (docker.Made[0].Name, docker.Made[1].Name, docker.Made[2].Name);

        // The tab still holds all three: the app's two go anyway, before its volumes do; the other app's stays.
        await files.LetGoOfContainersAsync(["gb-orb", "gb-orb-previous"]);
        Assert.Equal(new[] { data, config }.Order(), docker.Removed.Order());

        // The tab looks again: a new helper (the app's container is still there in this test).
        await files.ListAsync("gb-orb", Data, "", tab);
        Assert.Equal(4, docker.Made.Count);

        // On a busy engine, slow to remove: the other app's helper is going already when another removal of that app asks,
        // and that one waits for it too, never past it.
        var slow = docker.HoldRemoves();
        var first = files.LetGoOfContainersAsync(["gb-web"]);
        var second = files.LetGoOfContainersAsync(["gb-web"]);
        await docker.RemoveAsked.Task.WaitAsync(Wait);
        await Task.Delay(50);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.DoesNotContain(web, docker.Removed);
        slow.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Wait);
        Assert.Contains(web, docker.Removed);

        // A container with no helper: at once. The tab closes: its last helper goes.
        await files.LetGoOfContainersAsync(["gb-other"]).WaitAsync(Wait);
        await tab.DisposeAsync();
        Assert.Contains(docker.Made[3].Name, docker.Removed);
    }

    // An upload that fails after some of its bytes: a browser gone, a request cut off.
    private sealed class CutShort(byte[] first) : Stream
    {
        private bool _gave;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_gave) throw new IOException("The client went away.");
            _gave = true;
            first.CopyTo(buffer, offset);
            return first.Length;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_upload_cut_short_leaves_the_file_it_was_to_replace_and_a_whole_one_is_written_without_its_marker()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);

        // Cut short: what came reached the script with no marker after it, so nothing was written, and the page says so.
        var cut = await files.WriteAsync(Of(), "", "data.db", new CutShort("half of it"u8.ToArray()));
        Assert.Equal((false, "The upload of data.db didn't arrive whole, so the file there wasn't changed."), (cut.Ok, cut.Message));
        var first = Assert.Single(docker.Ran, r => r.Script == AppFiles.WriteScript);
        Assert.Matches("^[0-9a-f]{32}$", first.Args[2]);

        // Whole: written, the marker off; each call has a marker of its own.
        Assert.True((await files.WriteAsync(Of(), "", "data.db", new MemoryStream("all of it"u8.ToArray()))).Ok);
        var second = docker.Ran.Last(r => r.Script == AppFiles.WriteScript);
        Assert.Equal("all of it", second.Input);
        Assert.NotEqual(first.Args[2], second.Args[2]);
    }

    [Fact]
    public async Task The_write_scripts_check_keeps_only_an_upload_that_ends_with_its_marker_and_takes_the_marker_off()
    {
        // The helper's own shell and tools, as the Linux runner has them (Gitberth's image is Debian's).
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("gitberth-whole-").FullName;
        try
        {
            const string Marker = "0123456789abcdef0123456789abcdef";
            async Task<(int Exit, string? Left)> CheckAsync(string came)
            {
                var tmp = Path.Combine(dir, "upload");
                await File.WriteAllTextAsync(tmp, came);
                var r = await ProcessRunner.RunAsync("sh", ["-c", "tmp=\"$1\"; " + AppFiles.ArrivedWhole + "exit 0", "sh", tmp, "name", Marker]);
                return (r.ExitCode, File.Exists(tmp) ? await File.ReadAllTextAsync(tmp) : null);
            }

            Assert.Equal((0, "hello\n"), await CheckAsync("hello\n" + Marker));
            Assert.Equal((0, ""), await CheckAsync(Marker));
            // Without its marker, or with part of it, or empty: cut short, and the temp file goes.
            Assert.Equal((9, null), await CheckAsync("hello\n"));
            Assert.Equal((9, null), await CheckAsync("hello" + Marker[..^1]));
            Assert.Equal((9, null), await CheckAsync(""));
            Assert.Equal((9, null), await CheckAsync(Marker + "hello"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task An_apps_removal_with_its_data_takes_its_files_helpers_first_and_leaves_another_apps()
    {
        using var rig = new AppsRig();
        await using (var db = rig.Db.CreateDbContext())
        {
            var orb = await db.Apps.Include(a => a.Volumes).SingleAsync(a => a.Id == rig.OrbId);
            orb.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
            await db.SaveChangesAsync();
        }
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        var actions = new AppActions(rig.Db, rig.Queue, rig.Home, rig.AppLocks, rig.Options, rig.RepoVariables, rig.Domains, rig.Restarts, rig.Apps,
            NullLogger<AppActions>.Instance, rig.Catalog, new Lazy<ContainerService>(() => rig.Containers), changer: null, settings: null, rig.Network,
            rig.Titles, rig.Health, rig.PreviewGate, appFiles: files);
        // A Files tab open on the app's volume, and on another app's.
        var tab = files.Hold();
        await files.ListAsync("gb-orb", Data, "", tab);
        await files.ListAsync("gb-kanban", Data with { Volume = "gb-kanban-data", Source = "/var/lib/docker/volumes/gb-kanban-data/_data" }, "", tab);
        var (orbHelper, kanbanHelper) = (docker.Made[0].Name, docker.Made[1].Name);
        bool? goneFirst = null;
        rig.Engine.BeforeCommand = line =>
        {
            if (line == "volume rm gb-orb-data") goneFirst = docker.Removed.Contains(orbHelper);
            return Task.CompletedTask;
        };

        await actions.DeleteAsync(rig.OrbId, removeImages: false, removeVolumes: true);

        // The helper went before the volume, though the tab still held it; the other app's stays the tab's.
        Assert.True(goneFirst, "the volume was removed while the Files tab's helper still held it");
        Assert.DoesNotContain(kanbanHelper, docker.Removed);
    }

    [Fact]
    public async Task A_helper_nobody_used_for_its_idle_time_goes_held_or_not_and_one_that_old_is_never_used_again()
    {
        var clock = new FakeClock();
        await using var docker = new FilesDocker();
        await using var files = Files(docker, clock);
        var tab = files.Hold();
        await files.ListAsync("gb-orb", Data, "", tab);
        var first = Assert.Single(docker.Made).Name;

        // Used again within its idle time: kept, and used.
        clock.Advance(TimeSpan.FromSeconds(90));
        await files.ReapIdleAsync();
        await files.ListAsync("gb-orb", Data, "logs", tab);
        Assert.Single(docker.Made);
        Assert.Empty(docker.Removed);

        // Unused for its idle time, though a tab still holds it: gone.
        clock.Advance(AppFiles.DefaultIdleAfter);
        await files.ReapIdleAsync();
        Assert.Equal([first], docker.Removed);

        // One that old the reaper hasn't come to yet is never used: another takes its place, and it goes.
        await files.ListAsync("gb-orb", Data, "", tab);
        var second = docker.Made[^1].Name;
        clock.Advance(AppFiles.DefaultIdleAfter);
        await files.ListAsync("gb-orb", Data, "", tab);
        Assert.Equal(3, docker.Made.Count);
        Assert.Equal(docker.Made[^1].Name, docker.Ran[^1].Container);
        await docker.RemovedAsync(second);
    }

    [Fact]
    public async Task A_helper_that_died_or_was_removed_under_the_tab_is_replaced_and_the_script_runs_in_the_new_one()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        await files.ListAsync("gb-orb", Data, "");
        await files.ListAsync("gb-orb", Data, "logs");
        var first = Assert.Single(docker.Made).Name;

        // It ended (its own end, say) as the tab looks again: Docker refuses the exec, another starts, the listing is there.
        docker.Stop(first);
        var listing = await files.ListAsync("gb-orb", Data, "");
        Assert.Null(listing.Problem);
        Assert.Equal(["a.txt"], listing.Entries.Select(e => e.Name));
        var second = docker.Made[^1].Name;
        Assert.NotEqual(first, second);
        await docker.RemovedAsync(first);

        // Removed by someone (no such container): the upload goes into the new one, whole.
        docker.Forget(second);
        var upload = await files.WriteAsync(Of(), "", "up.txt", new MemoryStream("every byte"u8.ToArray()));
        Assert.True(upload.Ok, upload.Message);
        var third = docker.Made[^1].Name;
        Assert.Equal((third, "every byte"), (docker.Ran[^1].Container, docker.Ran[^1].Input));

        // Stopped between the exec's making and its start: the new one makes the folder.
        docker.StopAtExecStart(third);
        Assert.True((await files.MakeFolderAsync(Of(), "", "logs")).Ok);
        Assert.Equal(4, docker.Made.Count);
        Assert.Equal(docker.Made[^1].Name, docker.Ran[^1].Container);

        // The new one refuses too: said, and not tried again and again.
        docker.Refuse = call => call.EndsWith("/exec", StringComparison.Ordinal) ? EngineAnswers.Error(HttpStatusCode.Conflict, "Container is not running") : null;
        var refused = await files.DeleteAsync(Of(), "", "up.txt");
        Assert.Equal((false, "Docker couldn't read or change /data: Container is not running."), (refused.Ok, refused.Message));
        Assert.Equal(5, docker.Made.Count);
        docker.Refuse = null;

        // Docker loses an exec after the download's first bytes went: never run again (the browser has part of the file).
        docker.LoseExecs = true;
        var ran = docker.Ran.Count;
        var lost = await files.DownloadAsync(Of(), "a.txt", folder: false, new MemoryStream());
        Assert.StartsWith("Docker couldn't read or change /data:", lost);
        Assert.Equal(ran + 1, docker.Ran.Count);
        docker.LoseExecs = false;
    }

    [Fact]
    public async Task Docker_refusing_an_exec_once_as_a_helper_ends_is_no_error_to_the_tab()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        // The helper ends just as the exec is asked for: once.
        var refusals = 0;
        docker.Refuse = call => call.EndsWith("/exec", StringComparison.Ordinal) && Interlocked.Increment(ref refusals) == 1
            ? EngineAnswers.Error(HttpStatusCode.Conflict, "Container is not running") : null;

        var listing = await files.ListAsync("gb-orb", Data, "");

        Assert.Null(listing.Problem);
        Assert.Equal(["a.txt"], listing.Entries.Select(e => e.Name));
    }

    [Fact]
    public async Task Gitberths_start_sweeps_the_helpers_a_stopped_one_left_never_its_own_and_its_stop_removes_them_all()
    {
        await using var docker = new FilesDocker();
        docker.LeftBehind("gitberth-helper-files-0d0d0d0d0d0d", "files");
        docker.LeftBehind("gitberth-helper-backup-1a2b3c4d5e6f", "backup");
        docker.LeftBehind("gb-orb", null);
        await using var files = Files(docker);

        // At the start, before anyone looks: the files helper left behind, nothing else.
        await files.StartAsync(CancellationToken.None);
        await docker.RemovedAsync("gitberth-helper-files-0d0d0d0d0d0d");
        Assert.Equal(["gitberth-helper-files-0d0d0d0d0d0d"], docker.Removed);
        await files.ListAsync("gb-orb", Data, "");
        await files.ListAsync("gb-orb", Config, "");
        Assert.Single(docker.Removed);

        // At the stop: every one of them, and a look after it is told why it can't be.
        await files.StopAsync(CancellationToken.None);
        Assert.Equal(["gitberth-helper-files-0d0d0d0d0d0d", .. docker.Made.Select(m => m.Name).Order(StringComparer.Ordinal)], [docker.Removed[0], .. docker.Removed.Skip(1).Order(StringComparer.Ordinal)]);
        Assert.Equal("Gitberth couldn't open /data: Gitberth is stopping.", (await files.ListAsync("gb-orb", Data, "")).Problem);
        Assert.Equal(2, docker.Made.Count);
    }

    [Fact]
    public async Task A_sweep_that_could_only_run_after_this_run_made_helpers_leaves_them_be()
    {
        await using var docker = new FilesDocker();
        docker.LeftBehind("gitberth-helper-files-0d0d0d0d0d0d", "files");
        // Docker is too busy to list its containers twice: at the start, and before the first helper.
        var lists = 0;
        docker.Refuse = call => call == "GET /containers/json" && Interlocked.Increment(ref lists) <= 2 ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy") : null;
        await using var files = Files(docker);
        await files.StartAsync(CancellationToken.None);
        await docker.Listed.Task.WaitAsync(Wait);

        await files.ListAsync("gb-orb", Data, "");
        var mine = docker.Made[^1].Name;
        Assert.Empty(docker.Removed);
        // The next helper's sweep lists them all: the one left behind goes, this run's own stays and is used.
        await files.ListAsync("gb-orb", Config, "");
        Assert.Equal(["gitberth-helper-files-0d0d0d0d0d0d"], docker.Removed);
        await files.ListAsync("gb-orb", Data, "logs");
        Assert.Equal(mine, docker.Ran[^1].Container);
        Assert.Equal(3, lists);
    }

    [Fact]
    public async Task The_reaper_takes_helpers_unused_for_their_idle_time_on_its_own()
    {
        await using var docker = new FilesDocker();
        var options = new GitberthOptions { DataDir = Path.GetTempPath(), RunningInContainer = true, OwnContainer = "gitberth" };
        var cli = new DockerCli(options) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(0, "sha256:own\n", "")) };
        await using var files = new AppFiles(TestEngines.Of(api: docker.Api), new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), options, NullLogger<AppFiles>.Instance)
        {
            IdleAfter = TimeSpan.FromMilliseconds(200),
            ReapEvery = TimeSpan.FromMilliseconds(50),
        };

        await files.ListAsync("gb-orb", Data, "", files.Hold());

        await docker.RemovedAsync(docker.Made[0].Name);
    }

    [Fact]
    public async Task Nothing_a_removal_meets_reaches_the_tab_that_let_go_and_a_stop_cuts_the_starts_sweep_short()
    {
        await using var docker = new FilesDocker();
        await using (var files = Files(docker))
        {
            var tab = files.Hold();
            await files.ListAsync("gb-orb", Data, "", tab);
            // The removal meets something nobody foresaw as the tab closes: the tab closes all the same.
            docker.Refuse = call => call.StartsWith("DELETE ", StringComparison.Ordinal) ? throw new System.Text.Json.JsonException("Docker's answer was cut short.") : null;
            await tab.DisposeAsync();
            Assert.Empty(docker.Removed);
            docker.Refuse = null;
        }

        // Gitberth stops while its start's sweep waits for Docker's list: the sweep gives up, and nothing is removed.
        await using var other = new FilesDocker();
        other.LeftBehind("gitberth-helper-files-0d0d0d0d0d0d", "files");
        var listing = other.HoldLists();
        await using var stopping = Files(other);
        await stopping.StartAsync(CancellationToken.None);
        await other.Listed.Task.WaitAsync(Wait);
        await stopping.StopAsync(CancellationToken.None);
        listing.SetResult();
        Assert.Empty(other.Removed);
    }

    [Fact]
    public async Task An_upload_and_a_download_by_ticket_go_through_the_tabs_helper_and_it_goes_with_the_tab()
    {
        await using var docker = new FilesDocker();
        var tickets = new WorkbenchTickets();
        await using var files = Files(docker);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(tickets);
        builder.Services.AddSingleton(files);
        await using var app = builder.Build();
        FileEndpoints.Map(app);
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var tab = files.Hold();
        await files.ListAsync("gb-orb", Data, "", tab);
        var helper = Assert.Single(docker.Made).Name;

        async Task<(int Status, string Body)> CallAsync(string path, TicketKind kind, FileTicket ticket, HttpContent? content = null)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
            context.Request.QueryString = new QueryString("?ticket=" + Uri.EscapeDataString(tickets.Issue(kind, "admin", "gb-orb", "gb-orb", ticket)));
            if (content is not null)
            {
                context.Request.ContentType = content.Headers.ContentType!.ToString();
                context.Request.Body = new MemoryStream(await content.ReadAsByteArrayAsync());
            }
            var body = new MemoryStream();
            context.Response.Body = body;
            await endpoints.Single(e => e.RoutePattern.RawText == path).RequestDelegate!(context);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }

        // Two files and a field: the file goes in, the name Gitberth keeps for itself is refused and read past.
        using var form = new MultipartFormDataContent("gb-boundary")
        {
            { new StringContent("a note"), "note" },
            { new ByteArrayContent("aaa"u8.ToArray()), "files", "up.txt" },
            { new ByteArrayContent("bbb"u8.ToArray()), "files", ".gitberth-upload-7" },
        };
        var (status, said) = await CallAsync(FileEndpoints.UploadPath, TicketKind.Upload, new FileTicket(Of(), "", true, tab), form);
        Assert.Equal(200, status);
        var answer = JsonNode.Parse(said)!;
        Assert.Equal(["Uploaded up.txt (3 B)."], answer["uploaded"]!.AsArray().Select(n => (string)n!));
        Assert.Equal([".gitberth-upload-7: That name is Gitberth's own, for an upload on its way."], answer["refused"]!.AsArray().Select(n => (string)n!));
        Assert.Equal((helper, "aaa"), (docker.Ran[^1].Container, docker.Ran[^1].Input));

        Assert.Equal((200, "hello"), await CallAsync(FileEndpoints.DownloadPath, TicketKind.Download, new FileTicket(Of(), "a.txt", false, tab)));
        Assert.Equal(helper, docker.Ran[^1].Container);
        Assert.Single(docker.Made);

        // The tab closes: its helper goes.
        await tab.DisposeAsync();
        Assert.Equal([helper], docker.Removed);
    }

    [Fact]
    public async Task A_helper_docker_wont_make_or_start_is_said_and_the_next_look_tries_again()
    {
        await using var docker = new FilesDocker();
        await using var files = Files(docker);
        var starts = 0;
        docker.Refuse = call => call.EndsWith("/start", StringComparison.Ordinal) && call.Contains("/containers/", StringComparison.Ordinal) && Interlocked.Increment(ref starts) == 1
            ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "no space left on device") : null;

        Assert.Equal("Gitberth couldn't open /data: no space left on device.", (await files.ListAsync("gb-orb", Data, "")).Problem);
        // The one Docker made but wouldn't start is removed at once; the next look starts another, and the one after uses it.
        Assert.Equal([docker.Made[0].Name], docker.Removed);
        Assert.Null((await files.ListAsync("gb-orb", Data, "")).Problem);
        Assert.Null((await files.ListAsync("gb-orb", Data, "logs")).Problem);
        Assert.Equal(2, docker.Made.Count);
        Assert.Equal([docker.Made[1].Name, docker.Made[1].Name], docker.Ran.Select(r => r.Container));
    }
}

/// <summary>
/// Docker as the files helpers meet it, kept in memory: containers made, started, stopped and removed by name (each
/// written down), every container listed (and any a test says was left behind), execs in a running one with their output
/// served over a connection of their own (a loopback listener DockerApi dials, as Docker hands an exec's over), answered
/// from a small volume. A test can refuse any call, hold the helpers' starts or the execs, stop a container as an exec is
/// started, and lose an exec once its output went.
/// </summary>
internal sealed class FilesDocker : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private readonly object _gate = new();
    // The containers there now (running or not) and their helper kind; the execs made, and their exit codes.
    private readonly Dictionary<string, bool> _there = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _kinds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Container, string Script, string[] Args, bool Stdin)> _execs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _exits = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopAtStart = new(StringComparer.Ordinal);
    private TaskCompletionSource? _startGate, _execGate, _listGate, _removeGate;
    private int _next;

    public FilesDocker()
    {
        _listener.Start();
        _accepting = AcceptAsync();
        Engine = new EngineAnswers(AnswerAsync);
        Api = new DockerApi($"tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}", Engine);
    }

    public EngineAnswers Engine { get; }

    public DockerApi Api { get; }

    /// <summary>Every container made, in order: its name and its create body.</summary>
    public List<(string Name, JsonObject Body)> Made { get; } = [];

    /// <summary>Every container removed, in order.</summary>
    public List<string> Removed { get; } = [];

    /// <summary>Every script run: in which container, the script, its arguments, and the input it was given.</summary>
    public List<(string Container, string Script, string[] Args, string Input)> Ran { get; } = [];

    /// <summary>How many starts were asked for.</summary>
    public int Starts { get; private set; }

    /// <summary>A start was asked for (with <see cref="HoldStarts"/>: it waits).</summary>
    public TaskCompletionSource StartAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>An exec is waiting (<see cref="HoldExecs"/>).</summary>
    public TaskCompletionSource ExecHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The containers were listed (refused or not).</summary>
    public TaskCompletionSource Listed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>"METHOD /path" (no API version, no query): an answer in place of Docker's own, or null for it.</summary>
    public Func<string, HttpResponseMessage?>? Refuse { get; set; }

    /// <summary>Each exec is lost once its output went (its inspect: no such exec).</summary>
    public bool LoseExecs { get; set; }

    /// <summary>A container a Gitberth that stopped left behind, running, with its helper kind (null: none).</summary>
    public void LeftBehind(string name, string? kind)
    {
        lock (_gate) (_there[name], _kinds[name]) = (true, kind);
    }

    /// <summary>The container ends (its own end, say): there, but not running.</summary>
    public void Stop(string name)
    {
        lock (_gate) _there[name] = false;
    }

    /// <summary>The container is removed by someone else.</summary>
    public void Forget(string name)
    {
        lock (_gate) _there.Remove(name);
    }

    /// <summary>The container stops as its next exec is started: Docker refuses the start (409).</summary>
    public void StopAtExecStart(string name)
    {
        lock (_gate) _stopAtStart.Add(name);
    }

    /// <summary>The helpers' starts wait until the result is set.</summary>
    public TaskCompletionSource HoldStarts() => _startGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The execs wait, once their input is in, until the result is set.</summary>
    public TaskCompletionSource HoldExecs() => _execGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Listing the containers waits until the result is set (or the caller gives up).</summary>
    public TaskCompletionSource HoldLists() => _listGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Removals wait until the result is set (a busy engine, slow to remove one).</summary>
    public TaskCompletionSource HoldRemoves() => _removeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A removal was asked for (with <see cref="HoldRemoves"/>: it waits).</summary>
    public TaskCompletionSource RemoveAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits for the container's removal (some are removed in the background).</summary>
    public async Task RemovedAsync(string name)
    {
        var until = DateTime.UtcNow + PageSteps.Wait;
        while (!Has(name))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"{name} wasn't removed; removed: {string.Join(", ", Removed)}");
            await Task.Delay(10);
        }

        bool Has(string n)
        {
            lock (_gate) return Removed.Contains(n);
        }
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        var call = $"{request.Method.Method} {path}";
        if (call == "GET /containers/json")
        {
            Listed.TrySetResult();
            if (_listGate is { } gate) await gate.Task.WaitAsync(ct);
        }
        if (Refuse?.Invoke(call) is { } refused) return refused;
        if (call == "GET /containers/json")
            lock (_gate)
                return EngineAnswers.Json(new JsonArray([.. _there.Select(c => (JsonNode?)new JsonObject
                {
                    ["Id"] = "id-" + c.Key, ["Names"] = new JsonArray("/" + c.Key), ["Image"] = "sha256:own", ["State"] = c.Value ? "running" : "exited",
                    ["Status"] = "", ["Labels"] = _kinds[c.Key] is { } kind ? new JsonObject { [HostScanHelper.Label] = kind } : new JsonObject(),
                })]).ToJsonString());
        if (call.StartsWith("GET /images/", StringComparison.Ordinal)) return EngineAnswers.Json("""{"Id":"sha256:own","Config":{"Volumes":{"/data":{}}}}""");
        if (call == "POST /containers/create")
        {
            var name = Uri.UnescapeDataString(Regex.Match(request.RequestUri!.Query, "name=([^&]+)").Groups[1].Value);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (_gate)
            {
                if (_there.ContainsKey(name)) return EngineAnswers.Error(HttpStatusCode.Conflict, $"Conflict. The container name \"/{name}\" is already in use");
                Made.Add((name, body));
                (_there[name], _kinds[name]) = (false, (string?)body["Labels"]?[HostScanHelper.Label]);
            }
            return EngineAnswers.Json($$"""{"Id":"id-{{name}}","Warnings":[]}""", HttpStatusCode.Created);
        }
        if (Regex.Match(path, "^/containers/([^/]+)(/start|/exec|/json)?$") is { Success: true } m)
        {
            var name = Uri.UnescapeDataString(m.Groups[1].Value);
            switch (request.Method.Method, m.Groups[2].Value)
            {
                case ("POST", "/start"):
                    lock (_gate) Starts++;
                    StartAsked.TrySetResult();
                    if (_startGate is { } gate) await gate.Task.WaitAsync(ct);
                    lock (_gate)
                    {
                        if (!_there.ContainsKey(name)) return EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}");
                        _there[name] = true;
                    }
                    return EngineAnswers.NoContent();
                case ("POST", "/exec"):
                    var cmd = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                    lock (_gate)
                    {
                        if (!_there.TryGetValue(name, out var running)) return EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}");
                        if (!running) return EngineAnswers.Error(HttpStatusCode.Conflict, $"Container {name} is not running");
                    }
                    var parts = cmd["Cmd"]!.AsArray().Select(c => (string)c!).ToArray();
                    var id = $"exec-{Interlocked.Increment(ref _next)}";
                    _execs[id] = (name, parts[2], parts[4..], cmd["AttachStdin"]?.GetValue<bool>() == true);
                    return EngineAnswers.Json($$"""{"Id":"{{id}}"}""", HttpStatusCode.Created);
                case ("DELETE", ""):
                    RemoveAsked.TrySetResult();
                    if (_removeGate is { } held) await held.Task.WaitAsync(ct);
                    lock (_gate)
                    {
                        if (!_there.Remove(name)) return EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}");
                        Removed.Add(name);
                    }
                    return EngineAnswers.NoContent();
                case ("GET", "/json"):
                    lock (_gate)
                        return _there.TryGetValue(name, out var up)
                            ? EngineAnswers.Json(new JsonObject { ["Id"] = "id-" + name, ["Name"] = "/" + name, ["State"] = new JsonObject { ["Running"] = up } }.ToJsonString())
                            : EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}");
            }
        }
        if (Regex.Match(path, "^/exec/([^/]+)/json$") is { Success: true } e)
            return LoseExecs
                ? EngineAnswers.Error(HttpStatusCode.NotFound, $"No such exec instance: {e.Groups[1].Value}")
                : EngineAnswers.Json($$"""{"Running":false,"ExitCode":{{_exits.GetValueOrDefault(e.Groups[1].Value)}}}""");
        return EngineAnswers.Error(HttpStatusCode.NotFound, $"page not found: {call}");
    }

    // The volume's answers to the helper's scripts.
    private (int Exit, byte[] Out, string Err) Run(string script, string[] args)
    {
        static byte[] Records(params string[] records) => Encoding.UTF8.GetBytes(string.Concat(records.Select(r => r + "\0")));
        if (script == AppFiles.ListScript)
            return args[0] switch
            {
                "" => (0, Records("f\t5\t1733300000.5\t644\t0\t0\t\ta.txt"), ""),
                "logs" => (0, Records("f\t12\t1733300000.5\t644\t0\t0\t\tapp.log"), ""),
                _ => (4, [], "missing"),
            };
        if (script == AppFiles.ReadScript) return args[0] == "a.txt" ? (0, "hello"u8.ToArray(), "") : (4, [], "not a file");
        if (script == AppFiles.ArchiveScript) return (0, "tar"u8.ToArray(), "");
        return (0, [], "");
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // POST /v1.xx/exec/{id}/start, hijacked: 101, then the input (until the client closes its side), then the frames; or
    // 409 when its container stopped meanwhile.
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
            var lines = head.ToString().Split("\r\n");
            var id = lines[0].Split(' ')[1].Split('/')[^2];
            var length = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(l => int.Parse(l[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
            await stream.ReadExactlyAsync(new byte[length]);
            var (container, script, args, stdin) = _execs[id];
            bool stopped;
            lock (_gate)
            {
                if (_stopAtStart.Remove(container)) _there[container] = false;
                stopped = !_there.TryGetValue(container, out var running) || !running;
            }
            if (stopped)
            {
                var said = Encoding.UTF8.GetBytes($$"""{"message":"container {{container}} is not running"}""");
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 409 Conflict\r\nContent-Type: application/json\r\nContent-Length: {said.Length}\r\n\r\n"));
                await stream.WriteAsync(said);
                return;
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"));
            var input = new MemoryStream();
            if (stdin) await stream.CopyToAsync(input);
            if (_execGate is { } gate)
            {
                ExecHeld.TrySetResult();
                await gate.Task;
            }
            var bytes = input.ToArray();
            var (exit, output, error) = Run(script, args);
            // A write keeps its input only when it ends with the call's marker ($3), which it takes off, as the script
            // does; without it, the upload was cut short: nothing is written.
            if (script == AppFiles.WriteScript)
            {
                var marker = Encoding.ASCII.GetBytes(args[2]);
                if (bytes.AsSpan().EndsWith(marker)) bytes = bytes[..^marker.Length];
                else (exit, output, error) = (9, [], "cut short");
            }
            lock (_gate) Ran.Add((container, script, args, Encoding.UTF8.GetString(bytes)));
            _exits[id] = exit;
            await FrameAsync(stream, 1, output);
            await FrameAsync(stream, 2, Encoding.UTF8.GetBytes(error));
            client.Client.Shutdown(SocketShutdown.Send);
            try
            {
                await stream.CopyToAsync(Stream.Null);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task FrameAsync(Stream stream, byte kind, byte[] payload)
    {
        if (payload.Length == 0) return;
        var header = new byte[8];
        header[0] = kind;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)payload.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
        Api.Dispose();
    }
}
