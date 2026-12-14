namespace Gitberth.Agent;

/// <summary>
/// gitberth-agent's commands:
/// <code>
/// gitberth-agent run [--config …] [--dir …] [--listen …]     the container's first process (Supervisor)
/// gitberth-agent files &lt;op&gt; &lt;mount path&gt; &lt;ro|rw&gt; …           the Files tab's operations (FilesCommand)
/// gitberth-agent pty-exec | as-user …                        the agent's own helper in front of a command (ExecHelper)
/// gitberth-agent version
/// </code>
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public static class AgentProgram
{
    public static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "run":
                return Supervisor.Run(args);
            case "files":
                return Files(args);
            case ExecHelper.PtyExec or ExecHelper.AsUser:
                return ExecHelper.Run(args);
            case "version":
                using (var stdout = new FdStream(1, owned: false)) stdout.Write(System.Text.Encoding.UTF8.GetBytes(AgentInfo.Version + "\n"));
                return 0;
            default:
                AgentThreads.Say("usage: gitberth-agent run | files | pty-exec | as-user | version");
                return 2;
        }
    }

    // The files command on the process's own stdin, stdout and stderr (left as they are), with the helper scripts' umask.
    private static int Files(string[] args)
    {
        Libc.Umask(0x12);
        using var stdin = new FdStream(0, owned: false);
        using var stdout = new FdStream(1, owned: false);
        using var stderr = new FdStream(2, owned: false);
        using var buffered = new BufferedStream(stdout, 64 * 1024);
        try
        {
            var code = FilesCommand.Run(args[1..], stdin, buffered, stderr);
            buffered.Flush();
            return code;
        }
        catch (Exception ex)
        {
            AgentThreads.Say($"files: {ex.Message}");
            return 1;
        }
    }
}
