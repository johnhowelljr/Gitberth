namespace Gitberth.Agent;

/// <summary>
/// The agent's own threads and words. As the container's first process it must never end by surprise: a thread of its
/// own that fails says why on the agent's stderr (the console) and ends alone, never the agent with it.
/// </summary>
internal static class AgentThreads
{
    /// <summary>GITBERTH_AGENT_DEBUG=1: the agent says more of what it does (which child it reaped), never anything secret.</summary>
    public static bool Debug { get; } = Environment.GetEnvironmentVariable("GITBERTH_AGENT_DEBUG") == "1";

    /// <summary>Starts <paramref name="body"/> on a background thread of its own; whatever it throws is said, not thrown.</summary>
    public static Thread Start(string name, Action body)
    {
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                Say($"{name} stopped: {ex.GetType().Name}: {ex.Message}");
            }
        }) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    /// <summary>
    /// A line on the agent's stderr, "gitberth-agent: …" (never anything secret), written straight to it: .NET's Console
    /// would set up a terminal's handling when the console is one (Proxmox's is), which the first process does without.
    /// </summary>
    public static unsafe void Say(string message)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("gitberth-agent: " + message + "\n");
        fixed (byte* p = bytes)
        {
            var written = 0;
            while (written < bytes.Length)
            {
                var n = Libc.Write(2, p + written, bytes.Length - written);
                if (n <= 0) return;
                written += (int)n;
            }
        }
    }
}
