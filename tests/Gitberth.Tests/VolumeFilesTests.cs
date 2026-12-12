using System.Formats.Tar;
using System.Text;
using Gitberth.Backup;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// VolumeFiles, where the engine's archive doesn't keep owners (Podman): a folder read and written by tar in a helper
/// started for it, tar's failure said with its exit code and what it printed, a read stopped early stops tar and lets the
/// helper go, and a host folder restored the same way.
/// </summary>
public sealed class VolumeFilesTests
{
    [Fact]
    public async Task A_host_folder_is_filled_by_tar_in_a_helper_started_for_it_where_the_archive_doesnt_keep_owners()
    {
        var engine = new BackupTestEngine { Podman = true };
        var tar = BackupTestEngine.FolderTar("photo-7f3a");
        await HostFolders.FillAsync(engine, "gitberth:local", "/srv/photos", new MemoryStream(tar), default, archiveKeepsOwners: false);

        Assert.Equal(tar, engine.Files["/srv/photos"]);
        var helper = Assert.Single(engine.Calls, c => c.StartsWith("create " + HostScanHelper.NamePrefix, StringComparison.Ordinal))["create ".Length..];
        Assert.Equal(["create " + helper, "start " + helper, "exec " + helper + " tar", "rm " + helper], engine.Calls.Where(c => c.Contains(helper, StringComparison.Ordinal)));
        Assert.DoesNotContain(engine.Calls, c => c.StartsWith("put ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Whether_a_host_folder_holds_files_is_read_by_tar_in_a_helper_started_for_it_where_the_archive_doesnt_keep_owners()
    {
        var engine = new BackupTestEngine { Podman = true };
        Assert.False(await HostFolders.HasFilesAsync(engine, "gitberth:local", "/srv/photos", default, archiveKeepsOwners: false));
        engine.Files["/srv/photos"] = BackupTestEngine.FolderTar("photo-7f3a");
        Assert.True(await HostFolders.HasFilesAsync(engine, "gitberth:local", "/srv/photos", default, archiveKeepsOwners: false));
        Assert.Equal(2, engine.Calls.Count(c => c.StartsWith("start " + HostScanHelper.NamePrefix, StringComparison.Ordinal)));
        Assert.Equal(2, engine.Calls.Count(c => c.StartsWith("exec " + HostScanHelper.NamePrefix, StringComparison.Ordinal) && c.EndsWith(" tar", StringComparison.Ordinal)));
        Assert.DoesNotContain(engine.Calls, c => c.StartsWith("get ", StringComparison.Ordinal));
        Assert.DoesNotContain(engine.Containers.Keys, n => n.StartsWith(HostScanHelper.NamePrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Podmans_archive_would_lose_a_folder_written_into_a_helper_that_isnt_running()
    {
        // The stand-in's Podman, as found on Podman 6.2.1: the archive's write at / goes beside the mount at /h.
        var engine = new BackupTestEngine { Podman = true };
        await HostFolders.FillAsync(engine, "gitberth:local", "/srv/photos", new MemoryStream(BackupTestEngine.FolderTar("lost")), default);
        Assert.False(engine.Files.ContainsKey("/srv/photos"));
        Assert.Contains(engine.Calls, c => c.EndsWith("(beside the mount: lost)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tars_failure_is_said_with_its_exit_code_and_what_it_printed_and_a_change_while_reading_isnt_one()
    {
        var engine = new BackupTestEngine { Podman = true };
        engine.AddContainer("helper", "gitberth:local", "sha256:own", volumes: ["shop-data:/v"]);
        engine.Exec = (_, command, _, stdout) => Task.FromResult<ExecResult?>(command.Contains("-cf") && command[^1] == "v"
            ? new ExecResult(2, "tar: v/broken: Cannot open: Input/output error\n")
            : command.Contains("-xf") ? new ExecResult(2, "tar: Unexpected EOF in archive\n") : null);

        await using (var failed = VolumeFiles.TarOut(engine, "helper", "/v", default))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => failed.CopyToAsync(Stream.Null));
            Assert.Equal("Reading /v failed: tar ended with exit code 2: tar: v/broken: Cannot open: Input/output error", error.Message);
        }
        var refused = await Assert.ThrowsAsync<IOException>(() => VolumeFiles.TarInAsync(engine, "helper", "/", new MemoryStream(new byte[10]), default));
        Assert.Equal("Writing the files at / failed: tar ended with exit code 2: tar: Unexpected EOF in archive", refused.Message);

        // 1: a file changed while tar read it (a running user's): what it read is the folder's, whole.
        engine.Exec = async (_, _, _, stdout) =>
        {
            await stdout!.WriteAsync("the files"u8.ToArray());
            return new ExecResult(1, "tar: v/log.txt: file changed as we read it\n");
        };
        await using var changed = VolumeFiles.TarOut(engine, "helper", "/v", default);
        using var copy = new MemoryStream();
        await changed.CopyToAsync(copy);
        Assert.Equal("the files", Encoding.UTF8.GetString(copy.ToArray()));
    }

    [Fact]
    public async Task A_read_stopped_early_stops_tar_and_then_lets_the_helper_go_once()
    {
        var engine = new BackupTestEngine { Podman = true };
        var stopped = new TaskCompletionSource();
        engine.ExecUntilStopped = async (_, _, _, stdout, ct) =>
        {
            try
            {
                // tar that would print forever, until it's stopped.
                while (true) await stdout!.WriteAsync(new byte[64 * 1024], ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                stopped.TrySetResult();
                throw;
            }
        };
        var done = 0;
        var files = VolumeFiles.TarOut(engine, "helper", "/v", default, () => { done++; return ValueTask.CompletedTask; });
        var some = new byte[1000];
        Assert.Equal(1000, await files.ReadAtLeastAsync(some, 1000));
        await files.DisposeAsync();
        await files.DisposeAsync();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, done);
    }

    [Theory]
    [InlineData("/v", "/", "v")]
    [InlineData("/h/", "/", "h")]
    [InlineData("/move/data", "/move", "data")]
    [InlineData("/var/lib/postgresql/data/", "/var/lib/postgresql", "data")]
    public void A_path_is_its_folder_and_its_own_name(string path, string parent, string name) =>
        Assert.Equal((parent, name), VolumeFiles.Split(path));

    [Theory]
    [InlineData("/")]
    [InlineData("v")]
    public void A_path_with_no_folder_of_its_own_is_refused(string path) =>
        Assert.Throws<ArgumentException>(() => VolumeFiles.Split(path));
}
