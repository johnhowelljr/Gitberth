using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// gitberth-agent run: the container's first process. It takes its key from the environment (and wipes it there), reads
/// /.gitberth/run.json, and starts the app with posix_spawn, in a process group of its own, as the image's user, in its
/// folder, with the container's environment (without the agent's own variables), its stdout and stderr through pipes into
/// the log store and the console. It reaps every child on SIGCHLD, orphans too. SIGTERM, SIGINT and SIGPWR (LXC's clean
/// shutdown) reach the app's group as the image's stop signal; SIGQUIT, SIGHUP, SIGUSR1 and SIGUSR2 as they are. It
/// serves its API on 0.0.0.0:7781, and runs the image's health check. When the app's process ends, the rest of its group
/// gets SIGTERM, then SIGKILL after <see cref="Grace"/>; the follows of its logs get what it wrote last and their answers'
/// ends (for up to <see cref="FollowsWait"/>), and the agent ends with the app's exit code (128 + n for signal n).
/// <code>
/// gitberth-agent run [--config /.gitberth/run.json] [--dir /.gitberth] [--listen 0.0.0.0:7781]
/// </code>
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

    public static int Run(string[] args)
    {
        var configPath = RunSpec.DefaultPath;
        var dir = AgentDir;
        var listen = new IPEndPoint(IPAddress.Any, AgentServer.DefaultPort);
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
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

        // Stops and other signals for the app's group, from before it starts: one that comes before is passed on as it starts.
        var stopSignal = spec.StopSignalNumber();
        var group = 0;
        var pendingStop = 0;
        void Forward(int signal)
        {
            var g = Volatile.Read(ref group);
            if (g > 0) Children.SignalGroup(g, signal);
            else if (signal == stopSignal) Volatile.Write(ref pendingStop, 1);
        }
        foreach (var (signal, forward) in new (int, int)[]
                 {
                     (Libc.SIGTERM, stopSignal), (Libc.SIGINT, stopSignal), (Libc.SIGPWR, stopSignal),
                     (Libc.SIGQUIT, Libc.SIGQUIT), (Libc.SIGHUP, Libc.SIGHUP), (Libc.SIGUSR1, Libc.SIGUSR1), (Libc.SIGUSR2, Libc.SIGUSR2),
                 })
            registrations.Add(PosixSignalRegistration.Create((PosixSignal)signal, context =>
            {
                context.Cancel = true;
                Forward(forward);
            }));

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

        var launcher = new ProcessLauncher(children, container, spec);
        var started = DateTime.UtcNow;
        var monitor = spec.Health() is { } check ? new HealthMonitor(check, timeout => HealthMonitor.Probe(launcher, check, timeout, () => DateTime.UtcNow), started) : null;
        var api = new AgentApi(key, store, new ExecTable(), launcher, () => monitor, new ContainerArchive(dir));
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
        monitor?.Start();

        var exitCode = exited.Task.GetAwaiter().GetResult();
        AgentThreads.Say($"the app ended: exit code {exitCode.ToString(CultureInfo.InvariantCulture)}");
        monitor?.Stop();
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
