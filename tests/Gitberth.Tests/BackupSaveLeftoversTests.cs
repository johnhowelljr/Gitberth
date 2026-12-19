using System.Formats.Tar;
using Gitberth.Backup;
using Gitberth.Docker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Saving when things go wrong around it: Docker not saying the host's name, a ticket nobody downloaded, volumes chosen on
/// a Gitberth that isn't in a container, a dump that fails, a helper or a list that won't go, and the start that tidies up
/// after a save Gitberth stopped in the middle of. And a link in Gitberth's data, saved as a link.
/// </summary>
public sealed class BackupSaveLeftoversTests
{
    private static BackupService Service(BackupHost host, TimeProvider? time = null, GitberthOptions? options = null, LogLines<BackupService>? log = null) =>
        new(TestEngines.Home(backup: host.Engine), host.Db, options ?? host.Options, (Microsoft.Extensions.Logging.ILogger<BackupService>?)log ?? NullLogger<BackupService>.Instance)
        {
            Iterations = 1000, ChunkSize = 4096, Time = time ?? TimeProvider.System,
        };

    private static async Task<(SaveProgress Progress, byte[] File, Exception? Failed)> SaveAsync(BackupService service, Func<BackupItem, bool>? pick = null, bool stopAll = false)
    {
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Where(i => pick?.Invoke(i) ?? true).Select(i => i.Id).ToHashSet(), stopAll), BackupHost.Passphrase);
        var job = service.Claim(ticket.Id)!;
        var file = new MemoryStream();
        Exception? failed = null;
        try
        {
            await service.WriteAsync(job, file, default);
        }
        catch (Exception ex)
        {
            failed = ex;
        }
        return (service.Progress(ticket.Id)!, file.ToArray(), failed);
    }

    [Fact]
    public async Task A_save_is_named_without_the_host_when_docker_wont_say_it_and_a_ticket_nobody_takes_goes_with_its_key()
    {
        using var host = new BackupHost();
        var clock = new ImageKit.Clock(new DateTimeOffset(2026, 11, 27, 3, 0, 0, TimeSpan.Zero));
        var service = Service(host, clock);
        host.Engine.InfoFails = new HttpRequestException("Cannot connect to the Docker daemon.");

        var ticket = await service.StartSaveAsync(new BackupChoice(new HashSet<string> { "gitberth" }, false), BackupHost.Passphrase);

        Assert.Equal("gitberth-backup-2026-11-27-0300.gbak", ticket.FileName);
        Assert.NotNull(service.Progress(ticket.Id));
        clock.Now += BackupService.TicketLife + TimeSpan.FromMinutes(1);
        Assert.Null(service.Progress(ticket.Id));
        Assert.Null(service.Claim(ticket.Id));
    }

    [Fact]
    public async Task Volumes_cant_be_saved_by_a_gitberth_that_isnt_running_in_a_container()
    {
        using var host = new BackupHost();
        host.Engine.AddImage("sha256:web", "nginx:1.29", "nginx@sha256:" + new string('b', 64));
        host.Engine.Registry["nginx:1.29"] = "sha256:" + new string('b', 64);
        host.Engine.AddContainer("web", "nginx:1.29", "sha256:web", volumes: ["web-data:/usr/share/nginx/html"]);
        var service = Service(host, options: new GitberthOptions { DataDir = host.Options.DataDir });

        var (progress, _, failed) = await SaveAsync(service);

        Assert.IsType<BackupSaveException>(failed);
        Assert.Equal("Volumes are copied by a helper of Gitberth's own image, and Gitberth isn't running in a container here.", progress.Problem);
        Assert.DoesNotContain(host.Engine.Calls, c => c.StartsWith("pause ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_link_in_gitberths_data_is_saved_as_the_link_it_is()
    {
        if (OperatingSystem.IsWindows()) return;
        using var host = new BackupHost();
        host.Files("old-machine");
        File.CreateSymbolicLink(Path.Combine(host.Options.KeysDir, "current.xml"), "key-1.xml");

        var (progress, file, failed) = await SaveAsync(Service(host), i => i.Id == "gitberth");

        Assert.Null(failed);
        Assert.Null(progress.Problem);
        using var reader = await BackupReader.OpenAsync(new MemoryStream(file), BackupHost.Passphrase);
        TarEntry? link = null;
        while (await reader.NextPartAsync() is { } part)
        {
            if (part.Name != "data/keys") continue;
            using var tar = new TarReader(part.Content);
            while (await tar.GetNextEntryAsync() is { } entry)
                if (entry.Name == "keys/current.xml") link = entry;
        }
        Assert.Equal((TarEntryType.SymbolicLink, "key-1.xml"), (link!.EntryType, link.LinkName));
    }

    [Fact]
    public async Task A_dump_that_fails_ends_the_save_with_what_the_database_said()
    {
        using var host = new BackupHost();
        host.Engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + new string('a', 64));
        host.Engine.Registry["postgres:18"] = "sha256:" + new string('a', 64);
        host.Engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=pw"], volumes: ["db-data:/var/lib/postgresql"]);
        host.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_dumpall" ? new ExecResult(2, "\npg_dumpall: error: connection to server failed\nretrying") : null);

        var (progress, _, failed) = await SaveAsync(Service(host));

        Assert.IsType<BackupSaveException>(failed);
        Assert.Equal("The dump of db's roles failed (exit code 2): pg_dumpall: error: connection to server failed", progress.Problem);
    }

    [Fact]
    public async Task A_database_whose_dump_fails_ends_the_save_with_what_pg_dump_said()
    {
        using var host = new BackupHost();
        host.Engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + new string('a', 64));
        host.Engine.Registry["postgres:18"] = "sha256:" + new string('a', 64);
        host.Engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=pw"], volumes: ["db-data:/var/lib/postgresql"]);
        // Its owner's dump stops, and so does the superuser's after it (a disk that's full, say).
        host.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_dump" && command.Contains("dbname='shop'")
            ? new ExecResult(1, "pg_dump: error: could not write to output file: No space left on device") : null);

        var (progress, _, failed) = await SaveAsync(Service(host));

        Assert.IsType<BackupSaveException>(failed);
        Assert.Equal("The dump of shop on db failed (exit code 1): pg_dump: error: could not write to output file: No space left on device", progress.Problem);
    }

    [Fact]
    public async Task A_volume_user_that_isnt_paused_any_more_counts_as_back_and_a_helper_that_wont_go_is_left_for_the_next_start()
    {
        using var host = new BackupHost();
        host.Engine.AddImage("sha256:web", "nginx:1.29", "nginx@sha256:" + new string('b', 64));
        host.Engine.Registry["nginx:1.29"] = "sha256:" + new string('b', 64);
        host.Engine.AddContainer("web", "nginx:1.29", "sha256:web", volumes: ["web-data:/usr/share/nginx/html"]);
        host.Engine.AddVolume("web-data", "marker");
        // Docker's 409: it isn't paused (someone unpaused it meanwhile). Then the helper's removal fails.
        host.Engine.Failing["unpause web"] = "Container web is not paused";
        host.Engine.FailingStatus["unpause web"] = 409;
        host.Engine.Failing["rm " + HostScanHelper.NamePrefix + "backup-"] = "removal of container is already in progress";
        var log = new LogLines<BackupService>();

        var (progress, _, failed) = await SaveAsync(Service(host, log: log));

        Assert.Null(failed);
        Assert.Null(progress.Problem);
        Assert.False(File.Exists(host.Paths.PausedList));
        Assert.Contains(host.Engine.Containers.Keys, n => n.StartsWith(HostScanHelper.NamePrefix + "backup-", StringComparison.Ordinal));
        Assert.True(log.Has("Couldn't remove the helper"));
        Assert.False(log.Has("Couldn't unpause web"));
    }

    [Fact]
    public async Task The_start_after_a_save_that_didnt_end_keeps_what_it_couldnt_look_at_or_remove_for_the_next_one()
    {
        using var host = new BackupHost();
        var left = host.Engine.AddContainer(HostScanHelper.NamePrefix + "backup-0a1b2c", "gitberth:local", "sha256:own", running: false,
            labels: new Dictionary<string, string> { [HostScanHelper.Label] = "backup" });
        host.Engine.AddContainer(HostScanHelper.NamePrefix + "restore-3d4e5f", "gitberth:local", "sha256:own", running: false,
            labels: new Dictionary<string, string> { [HostScanHelper.Label] = "restore" });
        host.Engine.AddContainer("web", "nginx:1.29", "sha256:web", running: false);
        host.Engine.Failing["rm " + (string)left["Id"]!] = "removal of container is already in progress";
        host.Engine.InspectFails = name => name == "web" ? new HttpRequestException("Docker didn't answer.") : null;
        Directory.CreateDirectory(Path.GetDirectoryName(host.Paths.PausedList)!);
        await File.WriteAllTextAsync(host.Paths.PausedList, "not a list");
        await File.WriteAllTextAsync(host.Paths.StoppedList, """["web"]""");
        var log = new LogLines<BackupService>();

        await Service(host, log: log).RecoverAsync(default);

        // The paused list couldn't be read: nothing on it to bring back, so it goes. The stopped one stays for the next start.
        Assert.False(File.Exists(host.Paths.PausedList));
        Assert.True(File.Exists(host.Paths.StoppedList));
        Assert.True(host.Engine.Containers.ContainsKey(HostScanHelper.NamePrefix + "backup-0a1b2c"));
        Assert.False(host.Engine.Containers.ContainsKey(HostScanHelper.NamePrefix + "restore-3d4e5f"));
        Assert.True(log.Has("Couldn't remove the helper"));
        Assert.True(log.Has("Couldn't look at web after a save"));
    }

    [Fact]
    public async Task An_automatic_backup_goes_on_when_the_host_folders_cant_be_measured()
    {
        using var host = new BackupHost();
        var service = Service(host, log: new LogLines<BackupService>());
        var asked = 0;
        // The first look at Gitberth's own container (to measure what containers mount) fails; the save's own looks work.
        host.Engine.InspectFails = name => name == host.Options.OwnContainer && Interlocked.Increment(ref asked) == 1 ? new HttpRequestException("Docker didn't answer.") : null;
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);

        var made = await service.SaveToAsync(items => new BackupChoice(items.Where(i => i.Required).Select(i => i.Id).ToHashSet(), false), key,
            "gitberth-auto-homelab-20261127-030000.gbak", new MemoryStream(), TimeSpan.Zero, default);

        Assert.Null(made.Problem);
        Assert.True(made.Done);
        Assert.True(asked >= 1);
    }

    [Fact]
    public async Task A_stop_everything_list_that_cant_be_removed_after_the_save_stays_for_the_next_start()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("web", "nginx:1.29", "sha256:web");
        // The list becomes a folder while the save runs: it can't be removed as a file once everything runs again.
        host.Engine.OnCall = line =>
        {
            if (line != "stop web") return;
            File.Delete(host.Paths.StoppedList);
            Directory.CreateDirectory(host.Paths.StoppedList);
        };

        var (progress, _, failed) = await SaveAsync(Service(host), i => i.Id == "gitberth", stopAll: true);

        Assert.Null(failed);
        Assert.Null(progress.Problem);
        Assert.Contains("start web", host.Engine.Calls);
        Assert.True(Directory.Exists(host.Paths.StoppedList));
    }
}
