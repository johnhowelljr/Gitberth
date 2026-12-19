using System.Text;
using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// A host folder restored where another container can write in a folder above it (the security review of 2026-12-17):
/// that container could have swapped the folder, or one on its way, for a link elsewhere on the host, which a helper's
/// bind follows, and had the backup's files written there as root. It's paused while the folder is filled, the way is
/// checked for links first, and Replace keeps the files as they were in a folder that container couldn't have made ready.
/// </summary>
public sealed class HostFolderLinksTests
{
    private static SavedHostFolder Saved(string path) => new() { Path = path, Part = HostFolders.PartName(path) };

    private static Task<string> FillAsync(BackupHost host, string path, RestoreAction action) =>
        host.Restore().FillFolderAsync(path, Saved(path), new MemoryStream(BackupTestEngine.FolderTar("saved")), action, "sha256:own", default);

    private static List<string> Pauses(BackupHost host) =>
        host.Engine.Calls.Where(c => c.StartsWith("pause ", StringComparison.Ordinal) || c.StartsWith("unpause ", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task A_folder_that_a_container_above_it_made_a_link_isnt_filled_and_that_container_runs_again()
    {
        using var host = new BackupHost();
        // files writes in /srv, photos in its own folder alone.
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", folders: ["/srv:/srv"]);
        host.Engine.AddContainer("photos", "photoprism:1", "sha256:photos", folders: ["/srv/photos:/photos"]);

        // The folder itself, or one on the way to it, swapped for a link (to /var/spool/cron/crontabs, say).
        foreach (var (path, link) in new[] { ("/srv/photos", "/srv/photos"), ("/srv/a/photos", "/srv/a") })
        {
            host.Engine.Links.Clear();
            host.Engine.Links.Add(link);
            host.Engine.Calls.Clear();
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, path, RestoreAction.Restore));
            Assert.Equal($"{path}, or a folder on the way to it, is a link now. A container that can write in /srv could point it anywhere on this host, "
                + "so the backup's files aren't put there: look at it on the host first.", refused.Message);
            Assert.False(host.Engine.Files.ContainsKey(path));
            // files was paused for it and runs again, and the list a stopped Gitberth would unpause it from is gone.
            Assert.Equal(["pause files", "unpause files"], Pauses(host));
            Assert.False(BackupInventory.Paused(host.Engine.Containers["files"]));
            Assert.False(File.Exists(host.Paths.PausedList));
        }

        // No link: filled while files is paused.
        host.Engine.Links.Clear();
        host.Engine.Calls.Clear();
        Assert.Equal("/srv/photos: filled.", await FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.Contains("saved", Encoding.UTF8.GetString(host.Engine.Files["/srv/photos"]));
        var calls = host.Engine.Calls;
        Assert.True(calls.IndexOf("pause files") < calls.FindLastIndex(c => c.StartsWith("create gitberth-helper-restore-", StringComparison.Ordinal)));
        Assert.Equal("unpause files", Pauses(host)[^1]);
        Assert.Contains(host.Restore().LogLines(0), l => l.EndsWith(" /srv/photos: files can write in a folder above it, so it's paused while it's filled.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_nobody_writing_above_it_nothing_is_paused_or_checked_and_replace_keeps_the_files_where_it_always_has()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("photos", "photoprism:1", "sha256:photos", folders: ["/srv/photos:/photos"]);
        host.Engine.AddContainer("music", "navidrome:0", "sha256:music", folders: ["/srv/music:/music"]);
        host.Engine.Files["/srv/photos"] = BackupTestEngine.FolderTar("here-now");

        await FillAsync(host, "/srv/photos", RestoreAction.Replace);
        Assert.Empty(Pauses(host));
        var before = Assert.Single(host.Engine.Files.Keys, k => k.StartsWith("/srv/photos.before-", StringComparison.Ordinal));
        Assert.Matches(@"^/srv/photos\.before-\d{12}$", before);
        Assert.Contains("here-now", Encoding.UTF8.GetString(host.Engine.Files[before]));
        Assert.Contains("saved", Encoding.UTF8.GetString(host.Engine.Files["/srv/photos"]));
    }

    [Fact]
    public async Task With_a_container_writing_above_replace_keeps_the_files_in_a_folder_it_couldnt_have_made_ready()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", folders: ["/srv:/srv"]);
        host.Engine.Files["/srv/photos"] = BackupTestEngine.FolderTar("here-now");
        // files made the folders this minute's and the next minute's Replace would use, as links to /etc.
        foreach (var at in new[] { DateTime.UtcNow, DateTime.UtcNow.AddMinutes(1) }) host.Engine.Links.Add(HostFolders.BeforePath("/srv/photos", at));

        await FillAsync(host, "/srv/photos", RestoreAction.Replace);
        var before = Assert.Single(host.Engine.Files.Keys, k => k.StartsWith("/srv/photos.before-", StringComparison.Ordinal));
        Assert.Matches(@"^/srv/photos\.before-\d{12}-[0-9a-f]{6}$", before);
        Assert.Contains("here-now", Encoding.UTF8.GetString(host.Engine.Files[before]));
        Assert.Contains("saved", Encoding.UTF8.GetString(host.Engine.Files["/srv/photos"]));
        Assert.Equal(["pause files", "unpause files"], Pauses(host));

        // A folder to keep them in that's there already, or a file on the way: refused, nothing written through it.
        host.Engine.Files["/srv/photos.kept"] = BackupTestEngine.FolderTar("theirs");
        var there = await Assert.ThrowsAsync<InvalidOperationException>(() => HostFolders.CheckWayAsync(host.Engine, "sha256:own", "/srv", "/srv/photos", "/srv/photos.kept", default));
        Assert.Equal("/srv/photos.kept is there already, so /srv/photos's files can't be kept in it.", there.Message);
        host.Engine.NotFolders.Add("/srv/photos");
        var file = await Assert.ThrowsAsync<InvalidOperationException>(() => HostFolders.CheckWayAsync(host.Engine, "sha256:own", "/srv", "/srv/photos", null, default));
        Assert.StartsWith("/srv/photos, or a folder on the way to it, is something but a folder now.", file.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_container_that_writes_in_the_hosts_root_is_paused_and_the_way_checked_from_there()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("agent", "agent:1", "sha256:agent", folders: ["/:/host"]);
        host.Engine.Links.Add("/srv");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.StartsWith("/srv/photos, or a folder on the way to it, is a link now. A container that can write in / could", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["pause agent", "unpause agent"], Pauses(host));
        var check = host.Engine.Made.Single(b => b["Cmd"] is System.Text.Json.Nodes.JsonArray { Count: > 1 } cmd && (string?)cmd[1] == HostFolders.WayScript);
        Assert.Equal(["/:/a:ro"], check["HostConfig"]!["Binds"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("d:srv/photos", (string?)check["Cmd"]![3]);
    }

    [Fact]
    public async Task A_container_that_reaches_the_folder_by_another_spelling_of_its_path_is_found_too()
    {
        // /mnt/media is /srv on this host (a link, or a bind mount of the host's), and /srv/photos/.. a spelling of /srv: a
        // container that writes there writes above /srv/photos all the same. Each is paused, and the way checked from where
        // it binds, by the way as the host has it.
        using var host = new BackupHost();
        host.Engine.RealPaths["/mnt/media"] = "/srv";
        host.Engine.AddContainer("media", "jellyfin:10", "sha256:media", folders: ["/mnt/media:/media"]);
        host.Engine.AddContainer("dots", "tool:1", "sha256:tool", folders: ["/srv/photos/..:/data"]);
        host.Engine.AddContainer("other", "tool:1", "sha256:tool", folders: ["/srv2:/data", "/mnt/media2:/more"]);
        Assert.Equal("/srv/photos: filled.", await FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.Equal(["pause dots", "pause media", "unpause dots", "unpause media"], Pauses(host).Order(StringComparer.Ordinal));
        var checks = host.Engine.Made.Where(b => b["Cmd"] is System.Text.Json.Nodes.JsonArray { Count: > 1 } cmd && (string?)cmd[1] == HostFolders.WayScript)
            .Select(b => (string)b["HostConfig"]!["Binds"]![0]! + " " + (string?)b["Cmd"]![3]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["/mnt/media:/a:ro d:photos", "/srv/photos/..:/a:ro d:photos"], checks);
        // The host's tree was read through a helper of its own, with the host's root read-only, and it's gone.
        var real = Assert.Single(host.Engine.Made, b => b["Cmd"] is System.Text.Json.Nodes.JsonArray { Count: 1 } cmd && (string?)cmd[0] == "600");
        Assert.Equal(["/:/host:ro"], real["HostConfig"]!["Binds"]!.AsArray().Select(x => (string)x!));
        Assert.DoesNotContain(host.Engine.Containers.Keys, n => n.StartsWith("gitberth-helper", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_isnt_filled_when_the_host_cant_say_who_writes_above_it()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer("files", "filebrowser:2", "sha256:files", folders: ["/srv:/srv"]);
        host.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command.Count > 2 && command[2] == HostFolders.RealScript
            ? new ExecResult(1, "sh: stat: not found") : null);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => FillAsync(host, "/srv/photos", RestoreAction.Restore));
        Assert.Equal("Gitberth couldn't tell which containers can write in a folder above /srv/photos, so its files aren't put there.", refused.Message);
        Assert.False(host.Engine.Files.ContainsKey("/srv/photos"));
        Assert.Empty(Pauses(host));
    }

    [Fact]
    public void The_hosts_answer_says_which_folders_the_target_is_really_under()
    {
        var real = RealFolders.Parse("a\t8:11\t/srv/photos\na\t8:10\t/srv\na\t8:2\t/\ns\t8:10\t/srv\ns\t9:4\t/data\ns\t-\t/gone\ns\t8:11\t/srv/photos\n",
            ["/mnt/media", "/data", "/gone", "/srv/photos"])!;
        Assert.Equal("/srv/photos", real.Target);
        Assert.Equal("photos", real.Below("/mnt/media"));
        Assert.Null(real.Below("/data"));
        Assert.Null(real.Below("/gone"));
        // The folder itself isn't above itself.
        Assert.Null(real.Below("/srv/photos"));
        Assert.Null(real.Below("/never/asked"));
        // Half an answer isn't one.
        Assert.Null(RealFolders.Parse("a\t8:11\t/srv/photos\n", ["/mnt/media"]));
        Assert.Null(RealFolders.Parse("", []));
        Assert.Null(RealFolders.Parse("x\t8:11\t/srv\n", []));
    }
}
