using System.Globalization;
using System.Text;

namespace Gitberth.Agent;

/// <summary>One run of the health check: when it started and ended, its exit code (-1 when it couldn't run or ran too long), and what it printed.</summary>
internal sealed record ProbeResult(DateTime Start, DateTime End, int ExitCode, string Output);

/// <summary>
/// The image's HEALTHCHECK, run as Docker runs it (daemon/health.go): the first check an interval after the app started,
/// then one every interval; during the start period, every start interval while the app hasn't been healthy yet, and
/// failures then don't count. A check that exits 0 makes it healthy (and the failing streak 0); one that doesn't adds to
/// the streak, and the retries' count of them in a row makes it unhealthy. A check past its timeout is killed and counts as
/// a failure (-1, "Health check exceeded timeout (30s)"). The last <see cref="MaxLog"/> checks are kept, each with up to
/// <see cref="MaxOutput"/> bytes of what it printed. GET /gitberth/health gives Docker's State.Health.
/// </summary>
internal sealed class HealthMonitor
{
    public const int MaxLog = 5, MaxOutput = 4096;
    public const string Starting = "starting", Healthy = "healthy", Unhealthy = "unhealthy";

    private readonly object _gate = new();
    private readonly HealthConfig _config;
    private readonly Func<TimeSpan, ProbeResult> _probe;
    private readonly TimeProvider _clock;
    private readonly DateTime _started;
    private readonly List<ProbeResult> _log = [];
    private readonly CancellationTokenSource _stop = new();
    private string _status = Starting;
    private int _streak;

    /// <param name="probe">Runs the check once, within the timeout it's given.</param>
    /// <param name="started">When the app started.</param>
    public HealthMonitor(HealthConfig config, Func<TimeSpan, ProbeResult> probe, DateTime started, TimeProvider? clock = null)
    {
        _config = config;
        _probe = probe;
        _clock = clock ?? TimeProvider.System;
        _started = started;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public string Status
    {
        get
        {
            lock (_gate) return _status;
        }
    }

    /// <summary>The wait before the next check: the start interval while starting within the start period, else the interval.</summary>
    internal TimeSpan NextWait(DateTime now)
    {
        if (now - _started >= _config.StartPeriodOr0) return _config.IntervalOr30s;
        lock (_gate) return _status == Starting ? _config.StartIntervalOr5s : _config.IntervalOr30s;
    }

    /// <summary>A check's result, kept, and the status and streak it makes.</summary>
    internal void Record(ProbeResult result)
    {
        lock (_gate)
        {
            _log.Add(result with { Output = Trim(result.Output) });
            if (_log.Count > MaxLog) _log.RemoveRange(0, _log.Count - MaxLog);
            if (result.ExitCode == 0)
            {
                _streak = 0;
                _status = Healthy;
                return;
            }
            // Never healthy yet and still in the start period: it doesn't count.
            if (_status == Starting && result.Start - _started < _config.StartPeriodOr0) return;
            _streak++;
            if (_streak >= _config.RetriesOr3) _status = Unhealthy;
        }
    }

    /// <summary>Docker's State.Health: Status, FailingStreak, and the kept checks' Log.</summary>
    public HealthAnswer Answer()
    {
        lock (_gate)
            return new HealthAnswer(_status, _streak, [.. _log.Select(r => new HealthLogAnswer(Time(r.Start), Time(r.End), r.ExitCode, r.Output))]);
    }

    /// <summary>Checks until <see cref="Stop"/>, on a thread of its own.</summary>
    public Thread Start()
    {
        return AgentThreads.Start("health", Loop);
    }

    public void Stop() => _stop.Cancel();

    private void Loop()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(NextWait(Now))) return;
            ProbeResult result;
            try
            {
                result = _probe(_config.TimeoutOr30s);
            }
            catch (Exception ex)
            {
                result = new ProbeResult(Now, Now, -1, ex.Message);
            }
            if (!token.IsCancellationRequested) Record(result);
        }
    }

    /// <summary>
    /// One check through <paramref name="launcher"/> (its command as the app's user, in its folder): what it printed on
    /// stdout and stderr, up to <see cref="MaxOutput"/> bytes, and its exit code; killed past <paramref name="timeout"/>.
    /// </summary>
    public static ProbeResult Probe(IExecLauncher launcher, HealthConfig config, TimeSpan timeout, Func<DateTime> now)
    {
        var start = now();
        IExecProcess process;
        try
        {
            process = launcher.Start(new ExecConfig(config.Command(), null, null, null, Tty: false, AttachStdin: false, AttachStdout: true, AttachStderr: true));
        }
        catch (Exception ex) when (ex is SpawnException or UserException)
        {
            return new ProbeResult(start, now(), -1, ex.Message);
        }
        using (process)
        {
            var output = new StringBuilder();
            var readers = new[] { process.Output, process.Errors }.OfType<Stream>().Select(s => Read(s, output)).ToList();
            var ended = process.Exited.Wait(timeout);
            if (!ended)
            {
                process.Kill();
                process.StopReading();
                foreach (var r in readers) r.Join(TimeSpan.FromSeconds(2));
                return new ProbeResult(start, now(), -1, $"Health check exceeded timeout ({GoDuration(timeout)})");
            }
            foreach (var r in readers) r.Join(TimeSpan.FromSeconds(1));
            process.StopReading();
            foreach (var r in readers) r.Join(TimeSpan.FromSeconds(2));
            lock (output) return new ProbeResult(start, now(), process.Exited.Result, output.ToString());
        }
    }

    private static Thread Read(Stream from, StringBuilder into) =>
        AgentThreads.Start("health output", () =>
        {
            var buffer = new byte[4096];
            try
            {
                int n;
                while ((n = from.Read(buffer)) > 0)
                    lock (into)
                        if (into.Length < MaxOutput * 2) into.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        });

    // Docker keeps at most 4 KiB of a check's output.
    private static string Trim(string output)
    {
        var bytes = Encoding.UTF8.GetBytes(output);
        return bytes.Length <= MaxOutput ? output : Encoding.UTF8.GetString(bytes, 0, MaxOutput);
    }

    // Go's time as JSON writes it: RFC 3339 with up to nine decimals, trailing zeros dropped.
    private static string Time(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.') + "Z";

    /// <summary>A duration as Go writes it: 30s, 1m30s, 1h0m0s, 1.5s, 500ms.</summary>
    internal static string GoDuration(TimeSpan d)
    {
        if (d == TimeSpan.Zero) return "0s";
        if (d < TimeSpan.FromSeconds(1))
        {
            if (d.Ticks < 10) return (d.Ticks * 100).ToString(CultureInfo.InvariantCulture) + "ns";
            return d < TimeSpan.FromMilliseconds(1)
                ? (d.Ticks / 10.0).ToString("0.#######", CultureInfo.InvariantCulture) + "µs"
                : d.TotalMilliseconds.ToString("0.#######", CultureInfo.InvariantCulture) + "ms";
        }
        var hours = (long)d.TotalHours;
        var minutes = d.Minutes;
        var seconds = (d - TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(minutes)).TotalSeconds;
        var text = new StringBuilder();
        if (hours > 0) text.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('h');
        if (hours > 0 || minutes > 0) text.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('m');
        text.Append(seconds.ToString("0.#######", CultureInfo.InvariantCulture)).Append('s');
        return text.ToString();
    }
}
