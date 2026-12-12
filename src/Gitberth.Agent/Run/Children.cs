using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// A process to start: its command line, environment, folder, and the user and terminal it runs with (each makes it go
/// through <see cref="ExecHelper"/>), in a process group of its own or not.
/// </summary>
internal sealed record Launch(IReadOnlyList<string> Command, IReadOnlyList<string> Env, string Folder, UserIds? User, string? Slave, bool NewGroup);

/// <summary>
/// Every process the agent starts, and every one that ends up its child (as the first process, orphans come to it): each
/// started with posix_spawn and watched by its process ID, and every child reaped by the agent's own reaper, a thread that
/// waits in waitpid(-1) for whichever ends next, so none stays a zombie and each exit code reaches its watcher. A start and
/// its watch are one step under a lock the reaper takes before it looks a child up, so none ends unwatched between them.
/// <para>
/// Nothing else in the agent may wait for a child: no System.Diagnostics.Process, and no SIGCHLD handler of .NET's. When
/// the process is PID 1, .NET's own SIGCHLD handling (installed by a PosixSignalRegistration for SIGCHLD, by Process, or by
/// Console's terminal handling) reaps every child itself and drops their exit codes, so the agent registers none of
/// those, and leaves SIGCHLD as it found it (the default).
/// </para>
/// </summary>
internal sealed class Children
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Action<int>> _watched = [];
    private readonly AutoResetEvent _started = new(false);

    /// <summary>The agent's own program, run again as the helper.</summary>
    public string AgentPath { get; init; } = Environment.ProcessPath ?? "/.gitberth/gitberth-agent";

    /// <summary>Starts the reaper, on a thread of its own, for as long as the agent runs.</summary>
    public void StartReaper() => AgentThreads.Start("reaper", Reap);

    /// <summary>
    /// Starts <paramref name="launch"/> with <paramref name="io"/> as its stdin, stdout and stderr; <paramref name="exited"/>
    /// gets its exit code when it ends (128 + n for signal n). Its command is looked for in its own PATH.
    /// </summary>
    /// <exception cref="SpawnException">It couldn't start: Docker's words and exit code.</exception>
    public int Start(Launch launch, ChildIo io, Action<int> exited)
    {
        var command = launch.Command[0];
        var path = Spawn.Resolve(command, ChildEnv.Value(launch.Env, "PATH"))
            ?? throw new SpawnException(Libc.ENOENT, ExecHelper.NotFound(command));
        var helped = launch.User is not null || launch.Slave is not null;
        lock (_gate)
        {
            int pid;
            try
            {
                pid = helped
                    // The helper's own setsid makes the session and its group: it mustn't lead a group already.
                    ? Spawn.Start(AgentPath, ExecHelper.Arguments(launch.Slave, launch.User, launch.Folder, path, launch.Command), launch.Env, io, null,
                        launch.NewGroup && launch.Slave is null)
                    : Spawn.Start(path, launch.Command, launch.Env, io, launch.Folder, launch.NewGroup);
            }
            catch (SpawnException ex) when (!helped)
            {
                throw new SpawnException(ex.Errno, ExecHelper.ExecFailure(path, ex.Errno));
            }
            _watched[pid] = exited;
            _started.Set();
            return pid;
        }
    }

    // The reaper: whichever child ends next, its watcher told; with no child at all, it waits for one to start (an orphan
    // that comes meanwhile is reaped within a second).
    private unsafe void Reap()
    {
        while (true)
        {
            int status;
            var pid = Libc.WaitPid(-1, &status, 0);
            if (pid > 0)
            {
                Ended(pid, status);
                continue;
            }
            if (Marshal.GetLastPInvokeError() == Libc.EINTR) continue;
            _started.WaitOne(TimeSpan.FromSeconds(1));
        }
    }

    private void Ended(int pid, int status)
    {
        Action<int>? exited;
        // A child that ended as it started is looked up once its start has watched it.
        lock (_gate) _watched.Remove(pid, out exited);
        if (AgentThreads.Debug) AgentThreads.Say($"reaped {pid}: exit code {ExitCode(status)}{(exited is null ? " (an orphan)" : "")}");
        exited?.Invoke(ExitCode(status));
    }

    /// <summary>A wait status as an exit code: the process's own, or 128 + the signal that ended it.</summary>
    public static int ExitCode(int status) =>
        (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);

    /// <summary>Sends a signal to a process group; false when there's none left.</summary>
    public static bool SignalGroup(int group, int signal) => group > 0 && Libc.Kill(-group, signal) == 0;
}
