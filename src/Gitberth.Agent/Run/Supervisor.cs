using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// gitberth-agent run: the container's first process. It takes its key from the environment (and wipes it there), reads
/// /.gitberth/run.json, serves its API on 0.0.0.0:7781, and starts the app with posix_spawn, in a process group of its own,
/// as the image's user, in its folder, with the container's environment (without the agent's own variables), its stdout
/// and stderr through pipes into the log store and the console. It reaps every child on SIGCHLD, orphans too. SIGTERM,
/// SIGINT and SIGPWR (LXC's clean shutdown) reach the app's group as the image's stop signal; SIGQUIT, SIGHUP, SIGUSR1 and
/// SIGUSR2 as they are. It runs the image's health check. When the app's process ends, the rest of its group gets SIGTERM,
/// then SIGKILL after <see cref="Grace"/>; the follows of its logs get what it wrote last and their answers' ends (for up
/// to <see cref="FollowsWait"/>), and the agent ends with the app's exit code (128 + n for signal n).
/// <para>
/// With --release &lt;deploy&gt; (a deploy's new container), run.json's release command runs first, unless it ran for that
/// deploy at an earlier start of the container (<see cref="ReleaseRunner"/>): the app starts only once it has worked. One
/// that fails, runs past its time limit or is stopped leaves the app unstarted; the agent keeps answering (GET
/// /gitberth/release says how it ended, for the deploy that waits for it, which reads it within a second) until it's
/// stopped, or for <see cref="ReleaseWait"/> at most (--release-wait, in seconds), and ends with the command's exit code.
/// So its container stops then: one started again with no deploy following it (a person's Start, the server's boot during
/// a release) shows as stopped when its release command fails, never as running with no app.
/// </para>
/// <code>
/// gitberth-agent run [--config /.gitberth/run.json] [--dir /.gitberth] [--listen 0.0.0.0:7781] [--release &lt;deploy&gt;] [--release-wait &lt;seconds&gt;]
///                    [--hold] [--hold-wait &lt;seconds&gt;]
/// </code>
/// <para>
/// With --hold (a restore's new container), nothing of the app's runs, its release command neither, until Gitberth has put
/// its data back and said so (POST /gitberth/start, <see cref="Hold"/>); the API answers meanwhile. A GET of an archive with pause=1 (a save's
/// copy of a volume) stops the app's process group for exactly that copy (SIGSTOP, then SIGCONT whatever happens), as
/// Docker pauses a container for this host's saves.
/// </para>
/// Its own exit codes: 2 for a run.json it can't use, 126 for a user that isn't there or a folder it can't make, and 127
/// or 126 (Docker's) for an app that can't start.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class Supervisor
{
    public const string AgentDir = "/.gitberth";

    /// <summary>How long what's left of the app's group gets between SIGTERM and SIGKILL once the app has ended.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    /// <summary>How long the agent waits, once the app has ended, for the follows of its logs to bring what it wrote last.</summary>
    public static readonly TimeSpan FollowsWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long the agent keeps answering after a release command that didn't work, unless it's stopped sooner: the deploy
    /// that follows it reads how it ended (it asks twice a second), then stops the container itself.
    /// </summary>
    public static readonly TimeSpan ReleaseWait = TimeSpan.FromMinutes(2);

    public static int Run(string[] args)
    {
        var configPath = RunSpec.DefaultPath;
        var dir = AgentDir;
        var listen = new IPEndPoint(IPAddress.Any, AgentServer.DefaultPort);
        int? releaseFor = null;
        var releaseWait = ReleaseWait;
        var hold = false;
        var holdWait = Hold.Wait;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--release-wait" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0:
                    releaseWait = TimeSpan.FromSeconds(seconds);
                    i++;
                    break;
                case "--hold-wait" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var held) && held > 0:
                    holdWait = TimeSpan.FromSeconds(held);
                    i++;
                    break;
                case "--hold":
                    hold = true;
                    break;
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--dir" when i + 1 < args.Length:
                    dir = args[++i];
                    break;
                case "--listen" when i + 1 < args.Length && IPEndPoint.TryParse(args[i + 1], out var endpoint):
                    listen = endpoint;
                    i++;
                    break;
                case "--release" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var deployment) && deployment > 0:
                    releaseFor = deployment;
                    i++;
                    break;
                default:
                    AgentThreads.Say($"run: unknown option {args[i]}");
                    return 2;
            }
        }

        // Before anything else reads the environment: the key is the agent's alone.
        var key = AgentKey.TakeFromEnvironment();
        // A client gone mid-write is an error to handle, never the agent's end; and orphans come to the agent even when
        // it isn't the first process.
        Libc.Signal(Libc.SIGPIPE, Libc.SIG_IGN);
        Libc.Prctl(Libc.PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0);

        RunSpec spec;
        try
        {
            spec = RunSpec.Load(configPath);
        }
        catch (RunSpecException ex)
        {
            AgentThreads.Say(ex.Message);
            return 2;
        }

        // The agent's own reaper, and no SIGCHLD handler: as PID 1, .NET's would reap every child itself (Children).
        var children = new Children();
        children.StartReaper();
        var registrations = new List<PosixSignalRegistration>();

        var container = ChildEnv.Container();
        UserIds? user = null;
        if (spec.User is { Length: > 0 } userSpec)
        {
            try
            {
                user = Users.Resolve(userSpec);
            }
            catch (UserException ex)
            {
                AgentThreads.Say(ex.Message);
                return 126;
            }
        }
        var folder = spec.Folder();
        try
        {
            // Docker makes the image's folder when it isn't there.
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentThreads.Say($"can't make the app's folder {folder}: {ex.Message}");
            return 126;
        }

        using var store = LogStore.Open(Path.Combine(dir, "logs"));
        var console = new ConsoleCopy();

        // Its API first, so a deploy that waits for its release command reads it as it runs; then the release, then the app.
        // Until the app has started, a health check run.json has is starting (its monitor is made with the app).
        var launcher = new ProcessLauncher(children, container, spec);
        HealthMonitor? monitor = null;
        ReleaseRun? release = null;
        // The process group of the app (or of its release command while it runs); 0 before either has started.
        var group = 0;
        var api = new AgentApi(key, store, new ExecTable(), launcher, () => Volatile.Read(ref monitor), new ContainerArchive(dir), () => Volatile.Read(ref release),
            checks: spec.Health() is not null,
            pauseApp: stop => Children.SignalGroup(Volatile.Read(ref group), stop ? Libc.SIGSTOP : Libc.SIGCONT),
            letStart: hold ? () => Hold.MarkDone(dir) : null);
        AgentServer? server = null;
        try
        {
            server = new AgentServer(listen, api);
            server.Start();
        }
        catch (SocketException ex)
        {
            AgentThreads.Say($"can't listen on {listen}: {ex.Message}; the app runs without the agent's API");
        }
        if (key is null) AgentThreads.Say($"{AgentKey.Variable} isn't set: the API refuses every call");

        // Stops and other signals for the app's group (or the release command's, while it runs), from before it starts: one
        // that comes before is passed on as it starts.
        var stopSignal = spec.StopSignalNumber();
        var pendingStop = 0;
        // Never disposed: a signal can still come as the agent ends.
        var stopped = new ManualResetEventSlim();
        void Forward(int signal, bool stop)
        {
            if (stop) stopped.Set();
            var g = Volatile.Read(ref group);
            if (g > 0) Children.SignalGroup(g, signal);
            else if (signal == stopSignal) Volatile.Write(ref pendingStop, 1);
        }
        foreach (var (signal, forward) in new (int, int)[]
                 {
                     (Libc.SIGTERM, stopSignal), (Libc.SIGINT, stopSignal), (Libc.SIGPWR, stopSignal),
                     (Libc.SIGQUIT, Libc.SIGQUIT), (Libc.SIGHUP, Libc.SIGHUP), (Libc.SIGUSR1, Libc.SIGUSR1), (Libc.SIGUSR2, Libc.SIGUSR2),
                 })
        {
            var stop = signal is Libc.SIGTERM or Libc.SIGINT or Libc.SIGPWR;
            registrations.Add(PosixSignalRegistration.Create((PosixSignal)signal, context =>
            {
                context.Cancel = true;
                Forward(forward, stop);
            }));
        }

        // On a server the container's card gets its address from DHCP once it has started: the release command and the app
        // (which may reach its database as it starts) wait for it, a little while at most.
        NetworkWait.Until(NetworkWait.ReadRoutes, NetworkWait.Limit, stopped);

        // A restore's new container: its data goes back first, through the API, and only then does anything of the app run.
        if (hold && !Hold.Released(dir) && Hold.Until(dir, stopped, holdWait) is var outcome and not Hold.Outcome.Released)
        {
            server?.Dispose();
            store.Close();
            console.Complete(TimeSpan.FromSeconds(1));
            GC.KeepAlive(registrations);
            return outcome == Hold.Outcome.Stopped ? 0 : 1;
        }

        // A deploy's release command, once for its deploy: the app starts only once it has worked.
        if (releaseFor is int deploy && spec.ReleaseCommand() is { } releaseCommand)
        {
            var run = new ReleaseRun(deploy);
            Volatile.Write(ref release, run);
            if (ReleaseRunner.RanAlready(dir, deploy))
            {
                run.End(ReleaseRun.Ran, 0, null);
                AgentThreads.Say($"the release command of deploy {deploy.ToString(CultureInfo.InvariantCulture)} ran at an earlier start: the app starts");
            }
            else
            {
                AgentThreads.Say($"running the release command of deploy {deploy.ToString(CultureInfo.InvariantCulture)} before the app starts");
                ReleaseRunner.Run(run, launcher, releaseCommand, spec.Release!.Timeout, console, pid =>
                {
                    Volatile.Write(ref group, pid);
                    if (Volatile.Read(ref pendingStop) == 1) Children.SignalGroup(pid, stopSignal);
                });
                Volatile.Write(ref group, 0);
                if (run.Ok) ReleaseRunner.MarkDone(dir, deploy);
            }
            if (!run.Ok || stopped.IsSet)
            {
                AgentThreads.Say(run.Ok ? "stopped after the release command: the app isn't started"
                    : run.State == ReleaseRun.TimedOut ? $"the release command ran past its time limit ({spec.Release!.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s) and was stopped: the app isn't started"
                    : $"the release command failed (exit code {run.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}): the app isn't started");
                // What it said stays readable for the deploy that waits for it, until it stops the container; one that nothing
                // stops (a start no deploy follows) ends the agent, so its container stops and says so.
                if (!stopped.Wait(releaseWait))
                    AgentThreads.Say($"nothing stopped the container within {releaseWait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s: the agent ends, and the container with it");
                server?.Dispose();
                store.Close();
                console.Complete(TimeSpan.FromSeconds(1));
                GC.KeepAlive(registrations);
                return run.Ok ? 0 : run.ExitCode is > 0 and var code ? code : 1;
            }
        }

        var (outRead, outWrite) = Spawn.Pipe();
        var (errRead, errWrite) = Spawn.Pipe();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int pid;
        try
        {
            pid = children.Start(new Launch(spec.Command(), ChildEnv.For(container, null, user, tty: false), folder, user, null, NewGroup: true),
                new ChildIo(-1, outWrite, errWrite), code => exited.TrySetResult(code));
        }
        catch (SpawnException ex)
        {
            AgentThreads.Say($"the app can't start: {ex.Message}");
            store.Append(2, LogRecord.Nanos(DateTime.UtcNow), System.Text.Encoding.UTF8.GetBytes(ex.Message + "\n"));
            foreach (var fd in new[] { outRead, outWrite, errRead, errWrite }) Libc.Close(fd);
            return ex.ExitCode;
        }
        Volatile.Write(ref group, pid);
        if (Volatile.Read(ref pendingStop) == 1) Children.SignalGroup(pid, stopSignal);
        Libc.Close(outWrite);
        Libc.Close(errWrite);
        var stdout = new FdStream(outRead);
        var stderr = new FdStream(errRead);
        var pumps = new[] { LogPump.Start(stdout, 1, store, console), LogPump.Start(stderr, 2, store, console) };
        AgentThreads.Say($"the app started: process {pid.ToString(CultureInfo.InvariantCulture)}");

        var started = DateTime.UtcNow;
        var health = spec.Health() is { } check ? new HealthMonitor(check, timeout => HealthMonitor.Probe(launcher, check, timeout, () => DateTime.UtcNow), started) : null;
        Volatile.Write(ref monitor, health);
        health?.Start();

        var exitCode = exited.Task.GetAwaiter().GetResult();
        AgentThreads.Say($"the app ended: exit code {exitCode.ToString(CultureInfo.InvariantCulture)}");
        health?.Stop();
        EndGroup(pid);
        // What it wrote comes in; a process of another group that keeps the pipes open is cut off.
        foreach (var pump in pumps) pump.Join(TimeSpan.FromSeconds(2));
        stdout.Stop();
        stderr.Stop();
        foreach (var pump in pumps) pump.Join(TimeSpan.FromSeconds(1));
        store.Close();
        server?.Dispose();
        // Each follow brings what's left and its answer's end before the agent ends, which would cut it off (a follow whose
        // client is gone or doesn't read isn't waited for long).
        if (api.Follows is var follows and > 0)
            AgentThreads.Say($"waiting up to {FollowsWait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s for {follows.ToString(CultureInfo.InvariantCulture)} open follow(s) of the app's logs to end");
        api.WaitForFollows(FollowsWait);
        console.Complete(TimeSpan.FromSeconds(1));
        GC.KeepAlive(registrations);
        return exitCode;
    }

    // What's left of the app's group: SIGTERM, then SIGKILL for whatever's still there after the grace.
    private static void EndGroup(int group)
    {
        if (!Children.SignalGroup(group, Libc.SIGTERM)) return;
        var until = DateTime.UtcNow + Grace;
        while (DateTime.UtcNow < until)
        {
            if (Libc.Kill(-group, 0) != 0 && Marshal.GetLastPInvokeError() != Libc.EPERM) return;
            Thread.Sleep(50);
        }
        Children.SignalGroup(group, Libc.SIGKILL);
    }
}
