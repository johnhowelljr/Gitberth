using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// A file Gitberth's save opens is known by the path the kernel has for it (/proc/self/fd): one swapped for a link since
/// the folder was listed, or reached through a folder swapped so, leads out of the folder, and isn't saved (the security
/// review of 2026-12-17). Linux's, where Gitberth runs.
/// </summary>
public sealed class SavedFileOpenedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-opened-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    [Fact]
    public void A_file_that_leads_out_of_its_folder_when_its_opened_is_told()
    {
        if (!OperatingSystem.IsLinux()) return;
        var folder = Path.Combine(_dir, "compose");
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllText(Path.Combine(folder, "app", "own.txt"), "the app's");
        File.WriteAllText(Path.Combine(_dir, "gitberth.db"), "Gitberth's own");
        File.CreateSymbolicLink(Path.Combine(folder, "app", "swapped.txt"), Path.Combine(_dir, "gitberth.db"));
        Directory.CreateSymbolicLink(Path.Combine(folder, "way"), _dir);
        var real = BackupService.RealPath(folder);

        using (var own = Open(Path.Combine(folder, "app", "own.txt"))) Assert.False(BackupService.OpenedElsewhere(own, real));
        using (var swapped = Open(Path.Combine(folder, "app", "swapped.txt"))) Assert.True(BackupService.OpenedElsewhere(swapped, real));
        using (var through = Open(Path.Combine(folder, "way", "gitberth.db"))) Assert.True(BackupService.OpenedElsewhere(through, real));
        // A file whose folder (the data folder) is itself reached by a link is under that folder's real path.
        Directory.CreateSymbolicLink(Path.Combine(_dir, "alias"), folder);
        var aliased = BackupService.RealPath(Path.Combine(_dir, "alias"));
        Assert.Equal(real, aliased);
        using (var own = Open(Path.Combine(_dir, "alias", "app", "own.txt"))) Assert.False(BackupService.OpenedElsewhere(own, aliased));
    }

    [Fact]
    public void A_paths_real_path_follows_each_link_on_its_way_as_realpath_does()
    {
        if (!OperatingSystem.IsLinux()) return;
        var real = Path.Combine(_dir, "real");
        Directory.CreateDirectory(Path.Combine(real, "a", "b"));
        Directory.CreateSymbolicLink(Path.Combine(_dir, "abs"), Path.Combine(real, "a"));
        Directory.CreateSymbolicLink(Path.Combine(real, "rel"), "a/b");
        var full = BackupService.RealPath(_dir);
        Assert.Equal(full + "/real/a/b", BackupService.RealPath(Path.Combine(_dir, "abs", "b")));
        Assert.Equal(full + "/real/a/b", BackupService.RealPath(Path.Combine(real, "rel")));
        Assert.Equal(full + "/real/a", BackupService.RealPath(Path.Combine(real, "rel") + "/.."));
        Assert.Equal(full + "/real", BackupService.RealPath(Path.Combine(real, "a", "..", ".", "")));
        Assert.Equal(full + "/real/missing/x", BackupService.RealPath(Path.Combine(real, "missing", "x")));
        // A loop of links stops (at the kernel's own limit), rather than going on for ever.
        Directory.CreateSymbolicLink(Path.Combine(_dir, "loop1"), Path.Combine(_dir, "loop2"));
        Directory.CreateSymbolicLink(Path.Combine(_dir, "loop2"), Path.Combine(_dir, "loop1"));
        Assert.EndsWith("/loop1", BackupService.RealPath(Path.Combine(_dir, "loop1")).Replace("loop2", "loop1", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal("/", BackupService.RealPath("/"));
    }
}
