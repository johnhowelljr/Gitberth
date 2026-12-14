using System.Globalization;

namespace Gitberth.Agent;

/// <summary>
/// A deploy's release command as it runs in its new container (Gitberth's, not Docker's): its state, its exit code, why it
/// couldn't run, and the last <see cref="MaxOutput"/> bytes of what it printed (stdout and stderr as they came), counted
/// from its start, so Gitberth reads on from where it stopped (GET /gitberth/release?from=N). One per start of the agent.
/// </summary>
internal sealed class ReleaseRun(int deployment)
{
    public const int MaxOutput = 64 * 1024;

    /// <summary>Its states: running, then one of the others; ran when it ran at an earlier start of the container.</summary>
    public const string Running = "running", Succeeded = "succeeded", Failed = "failed", TimedOut = "timedout", Ran = "ran";

    private readonly object _gate = new();
    private byte[] _kept = [];
    private long _total;
    private string _state = Running;
    private int? _exitCode;
    private string? _error;

    /// <summary>The deploy whose release command it is.</summary>
    public int Deployment { get; } = deployment;

    public string State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public int? ExitCode
    {
        get
        {
            lock (_gate) return _exitCode;
        }
    }

    /// <summary>Whether it ran, and worked: the app may start.</summary>
    public bool Ok => State is Succeeded or Ran;

    /// <summary>What it printed next.</summary>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return;
        lock (_gate)
        {
            var keep = Math.Min(MaxOutput, _kept.Length + bytes.Length);
            var next = new byte[keep];
            var fromBytes = Math.Min(bytes.Length, keep);
            var fromKept = keep - fromBytes;
            _kept.AsSpan(_kept.Length - fromKept).CopyTo(next);
            bytes[^fromBytes..].CopyTo(next.AsSpan(fromKept));
            _kept = next;
            _total += bytes.Length;
        }
    }

    /// <summary>How it ended: its state (not running), its exit code, and why it couldn't run.</summary>
    public void End(string state, int? exitCode, string? error)
    {
        lock (_gate) (_state, _exitCode, _error) = (state, exitCode, error);
    }

    /// <summary>What GET /gitberth/release answers: its state, and what it printed from byte <paramref name="from"/> on (what's still kept of it).</summary>
    public ReleaseAnswer Answer(long from)
    {
        lock (_gate)
        {
            var keptFrom = _total - _kept.Length;
            var start = Math.Clamp(from, keptFrom, _total);
            return new ReleaseAnswer(_state, Deployment, _exitCode, _error, start, _total, _kept[(int)(start - keptFrom)..], from < keptFrom);
        }
    }
}

/// <summary>
/// Runs a deploy's release command in the container, before its app: /bin/sh -c with the command, as the app's user, in its
/// folder, with the container's environment (as an exec runs), its stdin empty, what it prints kept (<see cref="ReleaseRun"/>)
/// and copied to the console. Past its time limit, it and everything it started are killed. Whether it ran for its deploy
/// is kept in the agent's folder (release-done), so a later start of the same container (a restart, the server's boot)
/// doesn't run it again.
/// </summary>
internal static class ReleaseRunner
{
    /// <summary>The file that says which deploy's release command ran in this container, and worked.</summary>
    public const string DoneFile = "release-done";

    /// <summary>Whether the release command of <paramref name="deployment"/> ran in this container already (and worked).</summary>
    public static bool RanAlready(string dir, int deployment)
    {
        try
        {
            var path = Path.Combine(dir, DoneFile);
            return File.Exists(path) && File.ReadAllText(path).Trim() == deployment.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Says that the release command of <paramref name="deployment"/> ran in this container, and worked.</summary>
    public static void MarkDone(string dir, int deployment)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, DoneFile), deployment.ToString(CultureInfo.InvariantCulture) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentThreads.Say($"can't keep that the release command ran: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs it, and waits for its end (or its time limit). <paramref name="started"/> gets its process group as it starts, so
    /// a stop meanwhile reaches it.
    /// </summary>
    public static void Run(ReleaseRun run, IExecLauncher launcher, string command, TimeSpan timeout, ConsoleCopy? console, Action<int>? started = null)
    {
        IExecProcess process;
        try
        {
            process = launcher.Start(new ExecConfig(["/bin/sh", "-c", command], null, null, null, Tty: false, AttachStdin: false, AttachStdout: true, AttachStderr: true));
        }
        catch (SpawnException ex)
        {
            run.End(ReleaseRun.Failed, ex.ExitCode, ex.Message);
            return;
        }
        catch (UserException ex)
        {
            run.End(ReleaseRun.Failed, 126, ex.Message);
            return;
        }
        using (process)
        {
            started?.Invoke(process.Pid);
            var pumps = new[] { Pump(process.Output, 1, run, console), Pump(process.Errors, 2, run, console) };
            int? code;
            var state = ReleaseRun.Failed;
            if (process.Exited.Wait(timeout))
            {
                code = process.Exited.Result;
                if (code == 0) state = ReleaseRun.Succeeded;
            }
            else
            {
                // Past its time limit: it and whatever it started go.
                process.Kill();
                code = process.Exited.Wait(TimeSpan.FromSeconds(5)) ? process.Exited.Result : null;
                state = ReleaseRun.TimedOut;
            }
            // What it wrote comes in; a process it left behind that keeps its output open is cut off.
            foreach (var pump in pumps) pump?.Join(TimeSpan.FromSeconds(2));
            process.StopReading();
            foreach (var pump in pumps) pump?.Join(TimeSpan.FromSeconds(1));
            run.End(state, code, null);
        }
    }

    private static Thread? Pump(Stream? from, byte stream, ReleaseRun run, ConsoleCopy? console)
    {
        if (from is null) return null;
        return AgentThreads.Start(stream == 1 ? "release-stdout" : "release-stderr", () =>
        {
            var buffer = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = from.Read(buffer)) > 0)
                {
                    run.Append(buffer.AsSpan(0, n));
                    console?.Copy(stream, buffer.AsSpan(0, n));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        });
    }
}
