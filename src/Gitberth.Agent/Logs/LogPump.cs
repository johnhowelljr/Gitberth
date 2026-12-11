using System.Threading.Channels;

namespace Gitberth.Agent;

/// <summary>
/// Output cut into lines as Docker cuts it: each ends with its newline (kept), and one longer than <see cref="MaxLine"/>
/// bytes comes in parts of that size, the last with the newline. What's left when the output ends is a line of its own.
/// </summary>
internal sealed class LineSplitter
{
    /// <summary>Docker's longest part of a line (16 KiB).</summary>
    public const int MaxLine = 16 * 1024;

    private readonly byte[] _pending;
    private int _count;

    public LineSplitter(int maxLine = MaxLine) => _pending = new byte[maxLine];

    /// <summary>Takes the next bytes and gives every line (or part) they complete.</summary>
    public void Push(ReadOnlySpan<byte> data, Action<ReadOnlySpan<byte>> line)
    {
        while (data.Length > 0)
        {
            var end = data.IndexOf((byte)'\n');
            var take = end < 0 ? data.Length : end + 1;
            var room = _pending.Length - _count;
            if (take > room)
            {
                // A long line: its next part, whole.
                data[..room].CopyTo(_pending.AsSpan(_count));
                _count += room;
                data = data[room..];
                Emit(line);
                continue;
            }
            data[..take].CopyTo(_pending.AsSpan(_count));
            _count += take;
            data = data[take..];
            if (end >= 0 || _count == _pending.Length) Emit(line);
        }
    }

    /// <summary>The output ended: what's left, without its newline, is the last line.</summary>
    public void Flush(Action<ReadOnlySpan<byte>> line)
    {
        if (_count > 0) Emit(line);
    }

    private void Emit(Action<ReadOnlySpan<byte>> line)
    {
        line(_pending.AsSpan(0, _count));
        _count = 0;
    }
}

/// <summary>
/// The app's stdout or stderr, read from its pipe on a thread of its own until the app (and every process that kept the
/// pipe) is done: each line into the store with the time it came, and the bytes to the agent's own output as well, so
/// Proxmox's console shows them.
/// </summary>
internal static class LogPump
{
    public static Thread Start(FdStream source, byte stream, LogStore store, ConsoleCopy? console)
    {
        return AgentThreads.Start(stream == 1 ? "stdout" : "stderr", () => Run(source, stream, store, console));
    }

    internal static void Run(Stream source, byte stream, LogStore store, ConsoleCopy? console)
    {
        var splitter = new LineSplitter();
        var buffer = new byte[64 * 1024];
        long now = 0;
        void Keep(ReadOnlySpan<byte> line) => store.Append(stream, now, line);
        try
        {
            while (true)
            {
                var n = source.Read(buffer);
                if (n <= 0) break;
                now = LogRecord.Nanos(DateTime.UtcNow);
                console?.Copy(stream, buffer.AsSpan(0, n));
                splitter.Push(buffer.AsSpan(0, n), Keep);
                store.Flush();
            }
        }
        catch (IOException)
        {
        }
        now = LogRecord.Nanos(DateTime.UtcNow);
        splitter.Flush(Keep);
        store.Flush();
    }
}

/// <summary>
/// A copy of the app's output on the agent's own stdout and stderr (the container's console), written on a thread of its
/// own: a console nobody reads never holds the app up; past <see cref="Backlog"/> chunks or <see cref="BacklogBytes"/>
/// waiting, the rest is dropped (the store keeps every line anyway).
/// </summary>
internal sealed class ConsoleCopy
{
    public const int Backlog = 4096;

    /// <summary>The most bytes waiting for the console (4 MiB).</summary>
    public const long BacklogBytes = 4L * 1024 * 1024;

    // Wait mode: a full one refuses the chunk (TryWrite is false), so the bytes held for it are given back.
    private readonly Channel<(byte Stream, byte[] Bytes)> _queue =
        Channel.CreateBounded<(byte, byte[])>(new BoundedChannelOptions(Backlog) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Action<byte, byte[]> _write;
    private readonly Thread _writer;
    private long _queued;

    /// <summary>A copy on the agent's own stdout and stderr.</summary>
    public ConsoleCopy()
        : this(ToConsole)
    {
    }

    /// <summary>A copy written by <paramref name="write"/> (its stream, 1 or 2, and the bytes).</summary>
    internal ConsoleCopy(Action<byte, byte[]> write)
    {
        _write = write;
        _writer = AgentThreads.Start("console", Write);
    }

    public void Copy(byte stream, ReadOnlySpan<byte> bytes)
    {
        // Its room taken first (both pumps copy at once), and given back when it's dropped.
        if (Interlocked.Add(ref _queued, bytes.Length) <= BacklogBytes && _queue.Writer.TryWrite((stream, bytes.ToArray()))) return;
        Interlocked.Add(ref _queued, -bytes.Length);
    }

    /// <summary>No more output: what's queued is written, waited for up to <paramref name="wait"/>.</summary>
    public void Complete(TimeSpan wait)
    {
        _queue.Writer.TryComplete();
        _writer.Join(wait);
    }

    private void Write()
    {
        var reader = _queue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            while (reader.TryRead(out var item))
            {
                _write(item.Stream, item.Bytes);
                Interlocked.Add(ref _queued, -item.Bytes.Length);
            }
    }

    private static unsafe void ToConsole(byte stream, byte[] bytes)
    {
        var fd = stream == 2 ? 2 : 1;
        var written = 0;
        fixed (byte* p = bytes)
            while (written < bytes.Length)
            {
                var n = Libc.Write(fd, p + written, bytes.Length - written);
                if (n <= 0) break;
                written += (int)n;
            }
    }
}
