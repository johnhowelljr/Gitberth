using System.IO.Pipelines;
using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>A stand-in for the agent's launcher: each start makes a process with the body given (or throws what it throws).</summary>
internal sealed class ScriptedLauncher(Func<ExecConfig, IExecProcess> start) : IExecLauncher
{
    public List<ExecConfig> Started { get; } = [];
    public List<IExecProcess> Processes { get; } = [];

    public IExecProcess Start(ExecConfig config)
    {
        lock (Started) Started.Add(config);
        var process = start(config);
        lock (Processes) Processes.Add(process);
        return process;
    }
}

/// <summary>
/// A stand-in exec process over in-memory pipes: its body runs on a thread of its own with the command's stdin, stdout and
/// stderr (with a terminal, stderr is stdout and the input is echoed by the body itself, as a shell would), and returns
/// its exit code; a body of null runs until it's killed or hung up.
/// </summary>
internal sealed class ScriptedProcess : IExecProcess
{
    private readonly Pipe _in = new(), _out = new(), _err = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ScriptedProcess(ExecConfig config, Func<Stream, Stream, Stream, int>? body)
    {
        Config = config;
        var tty = config.Tty;
        Input = tty || config.AttachStdin ? _in.Writer.AsStream() : null;
        Output = tty || config.AttachStdout ? _out.Reader.AsStream() : null;
        Errors = !tty && config.AttachStderr ? _err.Reader.AsStream() : null;
        if (body is null) return;
        _ = Task.Run(() =>
        {
            var stdout = _out.Writer.AsStream();
            var code = body(_in.Reader.AsStream(), stdout, tty ? stdout : _err.Writer.AsStream());
            Finish(code);
        });
    }

    public ExecConfig Config { get; }
    public int Pid => 4242;
    public Stream? Input { get; }
    public Stream? Output { get; }
    public Stream? Errors { get; }
    public Task<int> Exited => _exited.Task;
    public bool Killed { get; private set; }
    public bool HungUp { get; private set; }
    public List<(int Rows, int Cols)> Sizes { get; } = [];

    private void Finish(int code)
    {
        _out.Writer.Complete();
        _err.Writer.Complete();
        _exited.TrySetResult(code);
    }

    public void EndInput()
    {
        _in.Writer.Complete();
        if (!Config.Tty) return;
        // A terminal hung up: the shell ends as SIGHUP ends it.
        HungUp = true;
        Finish(129);
    }

    public bool Resize(int rows, int cols)
    {
        lock (Sizes) Sizes.Add((rows, cols));
        return Config.Tty;
    }

    public void StopReading()
    {
    }

    public void Kill()
    {
        Killed = true;
        Finish(137);
    }

    public void Dispose()
    {
    }
}
