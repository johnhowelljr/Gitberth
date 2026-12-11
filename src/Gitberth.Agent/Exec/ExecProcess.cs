namespace Gitberth.Agent;

/// <summary>An exec as it was made (POST containers/{id}/exec): its command and what it's attached to.</summary>
internal sealed record ExecConfig(
    IReadOnlyList<string> Cmd,
    IReadOnlyList<string>? Env,
    string? User,
    string? WorkingDir,
    bool Tty,
    bool AttachStdin,
    bool AttachStdout,
    bool AttachStderr,
    int Rows = 24,
    int Cols = 80);

/// <summary>
/// A command running for an exec (or a health check): its input, its output (a terminal's, both ways, when it has one),
/// and its end. The agent's own processes are one kind; the unit tests give the API stand-ins.
/// </summary>
internal interface IExecProcess : IDisposable
{
    int Pid { get; }

    /// <summary>Its stdin (the terminal, with one); null when it isn't attached.</summary>
    Stream? Input { get; }

    /// <summary>Its stdout (the terminal, with one); null when it isn't attached.</summary>
    Stream? Output { get; }

    /// <summary>Its stderr; null with a terminal, or when it isn't attached.</summary>
    Stream? Errors { get; }

    /// <summary>Its exit code once it ended (128 + n for signal n).</summary>
    Task<int> Exited { get; }

    /// <summary>Its input ended: end of file on its stdin; with a terminal, the terminal hangs up.</summary>
    void EndInput();

    /// <summary>The terminal's new size; false without one.</summary>
    bool Resize(int rows, int cols);

    /// <summary>It's over: its output gives what's already there, then ends, whoever else holds it open.</summary>
    void StopReading();

    /// <summary>Ends it and everything in its group (SIGKILL): a health check past its timeout.</summary>
    void Kill();
}

/// <summary>Starts the processes an exec or a health check runs.</summary>
internal interface IExecLauncher
{
    /// <exception cref="SpawnException">It couldn't start (its words and exit code, as Docker's).</exception>
    /// <exception cref="UserException">Its user isn't in the container.</exception>
    IExecProcess Start(ExecConfig config);
}

/// <summary>
/// The agent's own exec processes: the container's environment (without the agent's variables) with the exec's over it, as
/// the exec's user (else the image's), in the exec's folder (else the image's), in a process group of its own, and with a
/// terminal of its own when it asks for one (then the terminal's session and group).
/// </summary>
internal sealed class ProcessLauncher(Children children, IReadOnlyDictionary<string, string> container, RunSpec? spec) : IExecLauncher
{
    public IExecProcess Start(ExecConfig config)
    {
        if (config.Cmd.Count == 0 || config.Cmd[0].Length == 0) throw new SpawnException(Libc.ENOENT, "No exec command specified", 126);
        var userSpec = config.User is { Length: > 0 } u ? u : spec?.User;
        var user = userSpec is { Length: > 0 } ? Users.Resolve(userSpec) : null;
        var folder = config.WorkingDir is { Length: > 0 } w ? w : spec?.Folder() ?? "/";
        if (FileStat.Of(folder) is not { IsDirectory: true })
            throw new SpawnException(Libc.ENOENT, $"chdir to cwd (\"{folder}\") set in config.json failed: no such file or directory", 126);
        var env = ChildEnv.For(container, config.Env, user, config.Tty);
        return config.Tty ? StartWithTerminal(config, env, folder, user) : StartWithPipes(config, env, folder, user);
    }

    private ChildProcess StartWithTerminal(ExecConfig config, List<string> env, string folder, UserIds? user)
    {
        var (master, slave) = Pty.Open(config.Rows, config.Cols);
        var terminal = new FdStream(master);
        var process = new ChildProcess(terminal, terminal, null, master);
        try
        {
            process.Pid = children.Start(new Launch(config.Cmd, env, folder, user, slave, NewGroup: false), ChildIo.Null, process.Ended);
            return process;
        }
        catch
        {
            terminal.Dispose();
            throw;
        }
    }

    private ChildProcess StartWithPipes(ExecConfig config, List<string> env, string folder, UserIds? user)
    {
        var made = new List<int>();
        try
        {
            int Track(int fd)
            {
                made.Add(fd);
                return fd;
            }
            (int Read, int Write)? stdin = config.AttachStdin ? Spawn.Pipe() : null;
            (int Read, int Write)? stdout = config.AttachStdout ? Spawn.Pipe() : null;
            (int Read, int Write)? stderr = config.AttachStderr ? Spawn.Pipe() : null;
            foreach (var p in new[] { stdin, stdout, stderr })
                if (p is { } pipe)
                {
                    Track(pipe.Read);
                    Track(pipe.Write);
                }
            var process = new ChildProcess(
                stdin is { } i ? new FdStream(i.Write) : null,
                stdout is { } o ? new FdStream(o.Read) : null,
                stderr is { } e ? new FdStream(e.Read) : null,
                master: -1);
            var io = new ChildIo(stdin?.Read ?? -1, stdout?.Write ?? -1, stderr?.Write ?? -1);
            try
            {
                process.Pid = children.Start(new Launch(config.Cmd, env, folder, user, null, NewGroup: true), io, process.Ended);
            }
            catch
            {
                process.Dispose();
                foreach (var fd in new[] { io.Stdin, io.Stdout, io.Stderr }) if (fd >= 0) Libc.Close(fd);
                throw;
            }
            // The child has its ends now; the agent keeps only its own.
            foreach (var fd in new[] { io.Stdin, io.Stdout, io.Stderr }) if (fd >= 0) Libc.Close(fd);
            return process;
        }
        catch (IOException ex)
        {
            foreach (var fd in made) Libc.Close(fd);
            throw new SpawnException(Libc.EIO, ex.Message, 126);
        }
    }
}

/// <summary>One of the agent's own exec processes (<see cref="ProcessLauncher"/>).</summary>
internal sealed class ChildProcess(FdStream? input, FdStream? output, FdStream? errors, int master) : IExecProcess
{
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _inputEnded;

    public int Pid { get; set; }
    public Stream? Input => input;
    public Stream? Output => output;
    public Stream? Errors => errors;
    public Task<int> Exited => _exited.Task;

    /// <summary>Its exit code, from the reaper.</summary>
    public void Ended(int code) => _exited.TrySetResult(code);

    public void EndInput()
    {
        if (Interlocked.Exchange(ref _inputEnded, 1) == 1) return;
        if (master < 0)
        {
            input?.Dispose();
            return;
        }
        // The terminal hangs up, as a closed terminal window does: SIGHUP to what it runs now and to its session's leader,
        // then, for whatever ignores that, SIGKILL a while later.
        HangUp(Libc.SIGHUP);
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
        {
            if (!Exited.IsCompleted) HangUp(Libc.SIGKILL);
        }, TaskScheduler.Default);
    }

    private void HangUp(int signal)
    {
        var foreground = Pty.ForegroundGroup(master);
        if (foreground > 0) Children.SignalGroup(foreground, signal);
        Children.SignalGroup(Pid, signal);
    }

    public bool Resize(int rows, int cols) => master >= 0 && Pty.Resize(master, rows, cols);

    public void StopReading()
    {
        output?.Stop();
        errors?.Stop();
    }

    public void Kill()
    {
        if (!Children.SignalGroup(Pid, Libc.SIGKILL)) Libc.Kill(Pid, Libc.SIGKILL);
    }

    public void Dispose()
    {
        // A terminal's master is input and output both: closed once.
        input?.Dispose();
        output?.Dispose();
        errors?.Dispose();
    }
}
