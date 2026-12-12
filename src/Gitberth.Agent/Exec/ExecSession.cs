using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Gitberth.Agent;

/// <summary>
/// An exec's start on the connection Gitberth hands over (POST exec/{id}/start, Docker's hijack): the answer that gives
/// the connection to the exec (101 UPGRADED), then its process, with the connection as its input and output. Without a
/// terminal its stdout and stderr come back in Docker's frames (stream 1 or 2, three zeros, a big-endian size) and its
/// stdin is what Gitberth sends until it closes its sending side (that's the end of the command's input); with one, the
/// terminal's bytes go both ways as they are, and the end of Gitberth's sending hangs the terminal up. When the process
/// ends its exit code is kept first (GET exec/{id}/json says it from then on), then what it left is sent, and the
/// connection closes. A command that can't start says why on stderr, with Docker's exit code (127 not found, 126 else).
/// </summary>
internal static class ExecSession
{
    /// <summary>How long the output may go on after the process ended (a child of it still writing) before it's cut.</summary>
    public static readonly TimeSpan Drain = TimeSpan.FromSeconds(1);

    public static void Run(HttpConnection connection, ExecInstance exec, IExecLauncher launcher, bool upgrade, Func<DateTime> now)
    {
        var config = exec.Config;
        if (exec.Size is { } size) config = config with { Rows = size.Rows, Cols = size.Cols };
        IExecProcess? process = null;
        string? failure = null;
        var failureCode = 0;
        try
        {
            process = launcher.Start(config);
        }
        catch (SpawnException ex)
        {
            (failure, failureCode) = (ex.Message, ex.ExitCode);
        }
        catch (UserException ex)
        {
            (failure, failureCode) = (ex.Message, 126);
        }
        HttpResponse.Hijacked(connection, upgrade, config.Tty);
        connection.Socket.ReceiveTimeout = 0;
        var gate = new object();
        var gone = false;
        // One frame (or a terminal's bytes) at a time to the client; a client that's gone takes nothing more.
        void Send(byte stream, ReadOnlySpan<byte> data)
        {
            lock (gate)
            {
                if (gone) return;
                try
                {
                    if (!config.Tty)
                    {
                        Span<byte> header = stackalloc byte[8];
                        header.Clear();
                        header[0] = stream;
                        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)data.Length);
                        connection.Write(header);
                    }
                    connection.Write(data);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
                {
                    gone = true;
                }
            }
        }

        if (process is null)
        {
            Send(2, Encoding.UTF8.GetBytes(failure + (config.Tty ? "\r\n" : "\n")));
            exec.Finish(failureCode, now());
            return;
        }
        exec.Begin(process);
        var pumps = new List<Thread>();
        if (process.Output is { } output) pumps.Add(Pump(output, 1, Send));
        if (process.Errors is { } errors) pumps.Add(Pump(errors, 2, Send));
        var input = AgentThreads.Start("exec stdin", () => Feed(connection, process));

        var code = process.Exited.GetAwaiter().GetResult();
        exec.Finish(code, now());
        // What it wrote before it ended still comes; then whatever holds its output open (a child it left) is cut off.
        var until = DateTime.UtcNow + Drain;
        foreach (var pump in pumps) pump.Join(Max(until - DateTime.UtcNow));
        process.StopReading();
        foreach (var pump in pumps) pump.Join(TimeSpan.FromSeconds(2));
        try
        {
            connection.Socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        input.Join(TimeSpan.FromSeconds(2));
        process.Dispose();
    }

    private static TimeSpan Max(TimeSpan t) => t > TimeSpan.Zero ? t : TimeSpan.Zero;

    // The process's output to the client, as it comes, until it ends.
    private static Thread Pump(Stream from, byte stream, SendAction send)
    {
        return AgentThreads.Start(stream == 1 ? "exec stdout" : "exec stderr", () =>
        {
            var buffer = new byte[32 * 1024];
            try
            {
                int n;
                while ((n = from.Read(buffer)) > 0) send(stream, buffer.AsSpan(0, n));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        });
    }

    private delegate void SendAction(byte stream, ReadOnlySpan<byte> data);

    // The client's bytes to the process's input, until the client's sending ends: then the input ends (a terminal hangs
    // up). Without an input attached, they're read and dropped (the client's end still ends nothing).
    private static void Feed(HttpConnection connection, IExecProcess process)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var n = connection.Read(buffer);
                if (n <= 0) break;
                if (process.Input is { } stdin) stdin.Write(buffer.AsSpan(0, n));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
        }
        if (process.Input is not null && !process.Exited.IsCompleted) process.EndInput();
    }
}
