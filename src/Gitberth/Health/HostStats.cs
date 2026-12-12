using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Health;

/// <summary>
/// Every container's counters from the host's cgroup files, through the stats helper (<see cref="StatsHelper"/>), for the
/// stats collector: Gitberth makes the helper through Docker's API, attaches to its output (one long-lived call, before it
/// starts, so nothing it prints is missed) and keeps its newest reading. The helper ends by itself once its readings are
/// done (<see cref="Life"/>) and Gitberth starts the next at once, so a Gitberth that's gone leaves nothing running for
/// long; one a Gitberth that stopped left behind goes before this run's first, and this run's goes when Gitberth stops.
/// Where it can't work (Gitberth outside a container, cgroup v1, an engine that won't run it, a host whose cgroups it
/// can't find), there's no reading, and the collector asks Docker's stats API as it always did; the log says which way
/// it reads, once, and again only when that changes. It starts with the collector's first sample, which it learns its
/// timing from: each reading is taken a second before the collector samples.
/// </summary>
internal sealed class HostStats(IDockerApi docker, Func<CancellationToken, Task<string?>> ownImage, ILogger logger, TimeProvider? time = null)
    : IAsyncDisposable
{
    /// <summary>How long one helper runs: its readings take an hour.</summary>
    public static readonly TimeSpan DefaultLife = TimeSpan.FromHours(1);

    /// <summary>How long one helper runs (<see cref="DefaultLife"/>; shorter in tests).</summary>
    internal TimeSpan Life { get; init; } = DefaultLife;

    /// <summary>How often it reads: the collector's interval.</summary>
    internal TimeSpan Interval { get; init; } = ContainerStatsCollector.Interval;

    /// <summary>How long before each of the collector's samples the helper reads.</summary>
    internal TimeSpan Lead { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a helper may print nothing before Gitberth takes it for stuck, removes it and starts another.</summary>
    internal TimeSpan StallAfter { get; init; } = ContainerStatsCollector.Interval * 4;

    /// <summary>
    /// How long Gitberth waits before it starts a helper again after one failed: soon after one that worked (10 seconds),
    /// then 1, 2, 4… minutes after each that didn't, an hour at most.
    /// </summary>
    internal Func<int, bool, TimeSpan> RetryAfter { get; init; } = DefaultRetryAfter;

    internal static TimeSpan DefaultRetryAfter(int failures, bool worked) =>
        worked && failures <= 1 ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Max(0, failures - 1))));

    private enum Way { Unsaid, Host, Api }

    private enum Outcome { Done, Failed, NotHere }

    private readonly record struct Run(Outcome Outcome, int Readings, string Why);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly CancellationTokenSource _life = new();
    private Task _loop = Task.CompletedTask;
    private int _started;
    private HostStatsBlock? _latest;
    // When the collector last sampled, in milliseconds since 1970; -1 before it has.
    private long _sampled = -1;
    private IReadOnlyList<string>? _imageVolumes;
    private bool _swept;
    private Way _said;

    /// <summary>The helper running now, once it has read; null between helpers and while there's none.</summary>
    public string? Current { get; private set; }

    /// <summary>
    /// The collector sampled at <paramref name="at"/>: the helper's readings are timed by it. The first call starts the
    /// helper, in the background.
    /// </summary>
    public void Sampled(DateTime at)
    {
        Volatile.Write(ref _sampled, (long)(at - DateTime.UnixEpoch).TotalMilliseconds);
        if (_life.IsCancellationRequested || Interlocked.Exchange(ref _started, 1) == 1) return;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>
    /// The helper's newest reading when it was taken no more than two intervals before <paramref name="now"/>; null when
    /// there's none that recent (no helper, or one that's late), and Docker's stats API is asked.
    /// </summary>
    public HostStatsBlock? Fresh(DateTime now) =>
        Volatile.Read(ref _latest) is { } block && now - block.ReadAt <= Interval * 2 ? block : null;

    // One helper after the other, until Gitberth stops. One that ends at its time is replaced at once; one that fails, after
    // a while (RetryAfter); none at all when Gitberth isn't in a container.
    private async Task RunAsync()
    {
        using var caller = DockerCalls.As("stats");
        var ct = _life.Token;
        var failures = 0;
        try
        {
            while (true)
            {
                var run = await RunOneAsync(ct);
                switch (run.Outcome)
                {
                    case Outcome.Done:
                        failures = 0;
                        continue;
                    case Outcome.NotHere:
                        Say(Way.Api, run.Why);
                        return;
                }
                failures++;
                if (run.Readings > 0) logger.LogDebug("The stats helper stopped ({Why}); Gitberth starts another", run.Why);
                // A helper that never read anything here: Docker's API until the next try.
                else Say(Way.Api, run.Why);
                await Task.Delay(RetryAfter(failures, run.Readings > 0), _time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Never quietly: the collector asks Docker's API from now on.
            logger.LogWarning(ex, "Following the stats helper failed; Health reads containers' stats through Docker's stats API");
        }
    }

    // Makes, attaches to and starts one helper, and follows it until it ends. Unless it ended by itself at its time
    // (Docker removes it then), it's removed: stuck, failed, or Gitberth stopping.
    private async Task<Run> RunOneAsync(CancellationToken ct)
    {
        string? image;
        try
        {
            image = await ownImage(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new Run(Outcome.Failed, 0, $"Gitberth couldn't read its own image ({ex.Message.TrimEnd('.')})");
        }
        if (image is null) return new Run(Outcome.NotHere, 0, "Gitberth isn't running in a container here, so it has no stats helper");

        var name = HostScanHelper.NewName(StatsHelper.Kind);
        var made = false;
        var ended = false;
        try
        {
            if (!_swept) await SweepAsync(ct);
            // Its image's VOLUMEs get a tmpfs each (StatsHelper.Body): read once.
            _imageVolumes ??= (await docker.InspectImageAsync(image, ct))?["Config"]?["Volumes"] is JsonObject declared
                ? [.. declared.Select(v => v.Key)]
                : [];
            var period = (int)Interval.TotalMilliseconds;
            // Counted as made before it's asked for: one Docker made whose answer never came (a timeout, Gitberth stopping)
            // goes too, rather than stay created and never started (AutoRemove only acts once it has run).
            made = true;
            await docker.CreateContainerAsync(name, StatsHelper.Body(image, _imageVolumes, (int)(Life / Interval), Phase(period), period), ct);
            await using var output = await docker.AttachAsync(name, ct);
            await docker.StartContainerAsync(name, ct);
            logger.LogDebug("Started the stats helper {Helper}", name);
            var run = await FollowAsync(name, output, ct);
            ended = run.Outcome == Outcome.Done;
            return run;
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or TimeoutException
            or JsonException or NotSupportedException)
        {
            return new Run(Outcome.Failed, 0, $"the stats helper couldn't start ({ex.Message.TrimEnd('.')})");
        }
        finally
        {
            Current = null;
            if (made && !ended) await RemoveQuietlyAsync(name);
        }
    }

    // Its output until it ends: each reading kept as it completes.
    private async Task<Run> FollowAsync(string name, Stream output, CancellationToken ct)
    {
        var frames = new StatsHelperFrames();
        var said = new StatsHelperOutput();
        var lines = new List<string>();
        var buffer = new byte[16 * 1024];
        var readings = 0;
        while (true)
        {
            int n;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(StallAfter);
                try
                {
                    n = await output.ReadAsync(buffer, idle.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new Run(Outcome.Failed, readings,
                        $"the stats helper printed nothing for {StallAfter.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} seconds");
                }
                catch (IOException)
                {
                    // The connection went (Docker restarted, say): its output ends here.
                    n = 0;
                }
            }
            if (n == 0) break;
            frames.Push(buffer.AsSpan(0, n), lines);
            foreach (var line in lines)
            {
                if (said.Line(line) is not { } reading) continue;
                // Gitberth's own container is always there, and the helper's: none at all means it can't see them here.
                if (reading.Containers.Count == 0) return new Run(Outcome.Failed, readings, "the stats helper found no container's cgroup on this host");
                Volatile.Write(ref _latest, reading);
                if (readings++ == 0)
                {
                    Current = name;
                    Say(Way.Host, null);
                }
            }
            lines.Clear();
            if (said.Problem is { } problem) return new Run(Outcome.Failed, readings, StatsHelper.Problem(problem));
            if (said.Unreadable > 0) return new Run(Outcome.Failed, readings, "the stats helper's readings had no time");
        }
        return said.Ended
            ? new Run(Outcome.Done, readings, "")
            : new Run(Outcome.Failed, readings, frames.LastError is { } error ? $"the stats helper stopped: {error}" : "the stats helper stopped");
    }

    // Stats helpers a Gitberth that stopped left behind (running up to the end of their hour): before this run's first.
    private async Task SweepAsync(CancellationToken ct)
    {
        foreach (var c in await docker.Containers.ListAsync(Interval, ct))
            if (c.Labels.TryGetValue(HostScanHelper.Label, out var kind) && kind == StatsHelper.Kind)
            {
                logger.LogInformation("Removing the stats helper {Helper}, which a Gitberth that stopped left behind", c.Name);
                await RemoveQuietlyAsync(c.Name);
            }
        _swept = true;
    }

    // With a time of its own: the helper goes as Gitberth stops too.
    private async Task RemoveQuietlyAsync(string name)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await docker.RemoveContainerAsync(name, force: true, timer.Token);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or TimeoutException
            or OperationCanceledException or InvalidOperationException)
        {
            // Docker removes it once it ends, and it ends by itself within the hour.
            logger.LogDebug(ex, "Couldn't remove the stats helper {Helper}", name);
        }
    }

    // When the helper reads: Lead before each of the collector's samples, in milliseconds past a whole period of the clock.
    private int Phase(int period)
    {
        var sampled = Volatile.Read(ref _sampled);
        if (sampled < 0) return 0;
        var phase = (sampled - (long)Lead.TotalMilliseconds) % period;
        return (int)(phase < 0 ? phase + period : phase);
    }

    // Which way Health reads, said once, and again only when it changes.
    private void Say(Way way, string? why)
    {
        if (_said == way) return;
        _said = way;
        if (way == Way.Host)
            logger.LogInformation("Health reads every container's CPU, memory and network from the host's cgroup files, through its stats helper: "
                + "no calls to Docker's stats API");
        else
            logger.LogInformation("Health reads containers' stats through Docker's stats API, a call per container every {Seconds} seconds: {Why}",
                Interval.TotalSeconds.ToString("0", CultureInfo.InvariantCulture), why);
    }

    /// <summary>Stops following, and removes the helper.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_life.IsCancellationRequested) return;
        await _life.CancelAsync();
        await _loop;
    }
}
