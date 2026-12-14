using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Railpack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What RailpackBuildKitTests left: a builder buildx won't make, a BuildKit that answers only on its second look or after
/// a look that ran out of time, a stop that fails when it's idle and one cut short as Gitberth stops, and a disk whose size
/// can't be read, which bounds its cache at the least.
/// </summary>
public sealed partial class RailpackBuildKitTests
{
    // As Make(), with the test's own answer to some of the docker CLI's commands (null: the stand-in's), and the disk's size
    // read from the data folder (diskTotal null).
    private (RailpackBuildKit BuildKit, Kit Kit, ManualTime Time, LogLines<RailpackBuildKit> Log) MakeWith(
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>?> answer, string? dataDir = null, long? diskTotal = 100_000_000_000,
        TimeSpan? readyWait = null)
    {
        var kit = new Kit();
        var options = new GitberthOptions { DataDir = dataDir ?? _logs };
        var time = new ManualTime();
        var log = new LogLines<RailpackBuildKit>();
        var cli = new DockerCli(options) { Runner = (a, o, ct) => answer(a, ct) ?? kit.RunAsync(a, o, ct) };
        var buildKit = new RailpackBuildKit(TestEngines.Home(cli: cli), options, log)
        {
            DiskTotal = diskTotal is long total ? () => total : null, Time = time, ReadyPause = TimeSpan.Zero, ReadyWait = readyWait ?? TimeSpan.FromSeconds(60),
        };
        return (buildKit, kit, time, log);
    }

    private static void Ready(Kit kit) => (kit.Exists, kit.Running, kit.Stamp, kit.HasImage, kit.Builder) = (true, true, RailpackBuildKit.Stamp(Script), true, true);

    [Fact]
    public async Task A_builder_buildx_wont_make_fails_the_build_with_its_words()
    {
        var (buildKit, kit, _, _) = MakeWith((a, _) => a is ["buildx", "create", ..]
            ? Task.FromResult(new ProcessResult(1, "", "ERROR: failed to find driver \"remote\"\nRun 'docker buildx create --help' for more information"))
            : null);
        Ready(kit);
        kit.Builder = false;
        var (log, _) = Log();

        var failed = await Assert.ThrowsAsync<DeployException>(() => buildKit.EnsureAsync(log, CancellationToken.None));
        log.Dispose();

        Assert.Equal(RailpackText.BuildKitFailed("ERROR: failed to find driver \"remote\""), failed.Message);
    }

    [Fact]
    public async Task A_buildkit_that_answers_on_its_second_look_or_after_one_that_ran_out_of_time_is_ready()
    {
        // Not answering at first, then answering.
        var looks = 0;
        var (buildKit, kit, _, _) = MakeWith((a, _) => a is ["buildx", "inspect", "--bootstrap", _] && ++looks == 1
            ? Task.FromResult(new ProcessResult(1, "", "ERROR: failed to connect")) : null);
        Ready(kit);
        var (log, _) = Log();
        await buildKit.EnsureAsync(log, CancellationToken.None);
        log.Dispose();
        Assert.Equal(2, looks);

        // The first look hangs past its wait, which ends it; the second answers.
        var waits = 0;
        (buildKit, kit, _, _) = MakeWith((a, ct) => a is ["buildx", "inspect", "--bootstrap", _] && ++waits == 1
            ? Hang(ct) : null, readyWait: TimeSpan.FromMilliseconds(50));
        Ready(kit);
        (log, _) = Log();
        await buildKit.EnsureAsync(log, CancellationToken.None);
        log.Dispose();
        Assert.Equal(2, waits);

        static async Task<ProcessResult> Hang(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ProcessResult(0, "", "");
        }
    }

    [Fact]
    public async Task An_idle_stop_that_fails_is_logged_and_one_cut_short_as_gitberth_stops_is_let_go()
    {
        // Docker refuses the stop.
        var (buildKit, kit, time, log) = MakeWith((a, _) => a is ["stop", ..] ? Task.FromResult(new ProcessResult(1, "", "Error response from daemon: cannot stop container")) : null);
        Ready(kit);
        buildKit.BuildEnded();
        time.Fire(0);
        await Eventually.UntilAsync(() => log.Has("Stopping gitberth-buildkit failed: Error response from daemon: cannot stop container"), "the failed stop logged");
        Assert.True(kit.Running);

        // Gitberth stops while the idle stop looks at it: let go, nothing thrown at the timer.
        var asked = 0;
        (buildKit, kit, time, log) = MakeWith((a, _) => a is ["container", "inspect", ..] && ++asked == 1 ? throw new ObjectDisposedException("Process") : (Task<ProcessResult>?)null);
        Ready(kit);
        buildKit.BuildEnded();
        time.Fire(0);
        Assert.Equal(1, asked);
        Assert.DoesNotContain(kit.Calls, c => c[0] == "stop");
        // It still answers afterwards: what it held was let go.
        Assert.NotNull(await buildKit.StatusAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_disk_whose_size_cant_be_read_bounds_the_cache_at_the_least()
    {
        // A data folder whose path can't be read (a NUL in it): the disk's size isn't known, so the cache gets the floor.
        var (buildKit, kit, _, _) = MakeWith((_, _) => null, dataDir: "gitberth-data\0bad", diskTotal: null);
        var (log, _) = Log();

        await buildKit.EnsureAsync(log, CancellationToken.None);
        log.Dispose();

        Assert.EndsWith("--oci-worker-gc-keepstorage=2048,0,2048", kit.Calls.Single(c => c[0] == "run")[^1]);
    }
}
