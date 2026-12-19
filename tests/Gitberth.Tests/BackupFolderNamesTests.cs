using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// What the verification of the security fixes found around saved folders (2026-12-18). A save named a Compose app's kept
/// files by turning every \ into a /, so a file a container called ..\..\gitberth.db became ../../gitberth.db in the tar,
/// and a restore wrote it into Gitberth's own data; the restore now refuses any .. part, and a part's entries stay under
/// its own folder. An empty file (a pipe, a device) is never opened. And a folder's restore looks at every container that
/// can write above it, whatever its state, a volume bound to the host among them, and refuses what it can't look into.
/// </summary>
public sealed class BackupFolderNamesTests
{
    private static async Task<List<TarEntry>> ComposePartAsync(byte[] file)
    {
        using var reader = await BackupReader.OpenAsync(new MemoryStream(file), BackupHost.Passphrase);
        while (await reader.NextPartAsync() is { } part)
        {
            if (part.Name != "data/compose")
            {
                await part.Content.CopyToAsync(Stream.Null);
                continue;
            }
            var entries = new List<TarEntry>();
            var tar = new TarReader(part.Content);
            while (await tar.GetNextEntryAsync(copyData: true) is { } entry) entries.Add(entry);
            return entries;
        }
        throw new InvalidOperationException("No data/compose part.");
    }

    [Fact]
    public async Task A_kept_file_named_with_backslashes_stays_one_name_and_a_pipe_is_saved_empty_without_being_opened()
    {
        if (OperatingSystem.IsWindows()) return;
        using var host = new BackupHost();
        var uploads = Path.Combine(host.Options.DataDir, "compose", "shop", "data", "uploads");
        Directory.CreateDirectory(uploads);
        await File.WriteAllTextAsync(Path.Combine(uploads, "..\\..\\..\\..\\gitberth.db"), "the attacker's database");
        await File.WriteAllTextAsync(Path.Combine(uploads, "photo.txt"), "a photo");
        using (var mkfifo = Process.Start("mkfifo", Path.Combine(uploads, "q"))!) await mkfifo.WaitForExitAsync();
        // A writer in Docker's restart back-off isn't paused (Docker would refuse) by the walk or by its folder's copy: the save
        // goes on.
        host.Engine.AddContainer("gb-shop-web", "acme/shop:1", "sha256:shop", folders: [uploads + ":/app/uploads"]);
        host.Engine.Containers["gb-shop-web"]["State"]!["Restarting"] = true;

        var service = host.Backup();
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), StopEverything: false), BackupHost.Passphrase);
        var file = new MemoryStream();
        await service.WriteAsync(service.Claim(ticket.Id)!, file, default).WaitAsync(TimeSpan.FromSeconds(60));

        var entries = await ComposePartAsync(file.ToArray());
        var names = entries.Select(e => e.Name).ToList();
        Assert.Contains("compose/shop/data/uploads/..\\..\\..\\..\\gitberth.db", names);
        Assert.DoesNotContain(names, n => n.Contains("../", StringComparison.Ordinal));
        var pipe = Assert.Single(entries, e => e.Name == "compose/shop/data/uploads/q");
        Assert.Equal((TarEntryType.RegularFile, 0L), (pipe.EntryType, pipe.Length));
        Assert.False(host.Engine.Calls.Contains("pause gb-shop-web"), string.Join(" | ", host.Engine.Calls));

        // Running again: the walk pauses it, as before.
        host.Engine.Containers["gb-shop-web"]["State"]!["Restarting"] = false;
        var again = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), StopEverything: false), BackupHost.Passphrase);
        await service.WriteAsync(service.Claim(again.Id)!, new MemoryStream(), default).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Contains("pause gb-shop-web", host.Engine.Calls);
    }

    [Fact]
    public async Task A_restore_writes_no_entry_with_a_dotdot_part_and_a_parts_entries_stay_under_its_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "gitberth-names-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var tar = new MemoryStream();
            await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            {
                PaxTarEntry Text(string name, string text) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };
                // As a save before the fix wrote a container's ..\..\ names, and as one made to look like it.
                await writer.WriteEntryAsync(Text("compose/shop/data/uploads/../../../../gitberth.db", "the attacker's database"));
                await writer.WriteEntryAsync(Text("compose/shop/data/uploads/..\\..\\x", "climbing"));
                await writer.WriteEntryAsync(Text("compose/shop/data/uploads/photo.txt", "a photo"));
                await writer.WriteEntryAsync(Text("keys/key-1.xml", "<key/>"));
            }
            tar.Position = 0;
            await RestoreService.ExtractAsync(tar, root, default, name => RestoreService.WithinPart("data/compose", name));

            Assert.False(File.Exists(Path.Combine(root, "gitberth.db")));
            Assert.Equal(["photo.txt"], Directory.GetFiles(Path.Combine(root, "compose", "shop", "data", "uploads")).Select(Path.GetFileName));
            // Not data/compose's: never written by it.
            Assert.False(Directory.Exists(Path.Combine(root, "keys")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        Assert.True(RestoreService.Climbs("a/../b"));
        Assert.True(RestoreService.Climbs("a\\..\\b"));
        Assert.False(RestoreService.Climbs("a/..b/c..d"));
        Assert.Equal("compose/", RestoreService.WithinPart("data/compose", "compose/"));
        Assert.Null(RestoreService.WithinPart("data/compose", "composer/x"));
    }

    // ---- a folder's restore, and who can write above it ----

    private static SavedHostFolder Saved(string path) => new() { Path = path, Part = HostFolders.PartName(path) };

    private static Task<string> FillAsync(BackupHost host, string path, RestoreAction action) =>
        host.Restore().FillFolderAsync(path, Saved(path), new MemoryStream(BackupTestEngine.FolderTar("saved")), action, "sha256:own", default);

    [Fact]
    public async Task A_stopped_writer_above_the_folder_is_checked_too_and_replace_keeps_the_old_files_under_a_name_it_couldnt_guess()
    {
        using var host = new BackupHost();
        // files made /srv/photos a link, then stopped.
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", running: false, folders: ["/srv:/srv"]);
        host.Engine.Links.Add("/srv/photos");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.StartsWith("/srv/photos, or a folder on the way to it, is a link now.", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Engine.Calls, c => c.StartsWith("pause ", StringComparison.Ordinal));

        host.Engine.Links.Clear();
        host.Engine.Files["/srv/photos"] = BackupTestEngine.FolderTar("here-now");
        await FillAsync(host, "/srv/photos", RestoreAction.Replace);
        Assert.Matches(@"^/srv/photos\.before-\d{12}-[0-9a-f]{6}$", Assert.Single(host.Engine.Files.Keys, k => k.StartsWith("/srv/photos.before-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_restarting_writer_above_the_folder_stops_its_restore_and_nothing_is_written()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", folders: ["/srv:/srv"]);
        host.Engine.Containers["files"]["State"]!["Restarting"] = true;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.Equal("files can write in a folder above /srv/photos, and it's restarting, so it can't be paused while the folder is filled: stop it, then restore the folder again.",
            refused.Message);
        Assert.False(host.Engine.Files.ContainsKey("/srv/photos"));
    }

    [Fact]
    public async Task A_writer_whose_volume_binds_a_folder_above_is_paused_and_checked()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", volumes: ["srv:/srv"]);
        host.Engine.Volumes["srv"]["Driver"] = "local";
        host.Engine.Volumes["srv"]["Options"] = new JsonObject { ["type"] = "none", ["o"] = "bind", ["device"] = "/srv" };
        host.Engine.Links.Add("/srv/photos");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.StartsWith("/srv/photos, or a folder on the way to it, is a link now. A container that can write in /srv", refused.Message, StringComparison.Ordinal);
        Assert.Contains("pause files", host.Engine.Calls);
        Assert.Contains("unpause files", host.Engine.Calls);
    }

    [Fact]
    public async Task A_folder_the_check_cant_look_into_stops_the_restore_and_the_restores_own_paused_list_is_brought_back_at_the_next_start()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", folders: ["/srv:/srv"]);
        host.Engine.Unsearchable.Add("/srv");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.StartsWith("/srv/photos, or a folder on the way to it, is a folder Gitberth can't look into now.", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(host.Paths.RestorePausedList));

        // A Gitberth that stopped in the middle of a folder's restore: its own list, not a save's, and the next start reads it.
        host.Engine.Containers["files"]["State"]!["Paused"] = true;
        Directory.CreateDirectory(host.Paths.BackupDir);
        await File.WriteAllTextAsync(host.Paths.RestorePausedList, "[\"files\"]");
        await host.Backup().RecoverAsync(default);
        Assert.False((bool)host.Engine.Containers["files"]["State"]!["Paused"]!);
        Assert.False(File.Exists(host.Paths.RestorePausedList));
    }
}
