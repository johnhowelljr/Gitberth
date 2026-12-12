using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// A stream over one of the agent's own descriptors (a pipe's end, a terminal's master), read and written on the calling
/// thread. The descriptor is non-blocking and waited on with poll, a quarter of a second at a time, so a read can be told
/// to stop (<see cref="Stop"/>): from then on it gives what's already there and then the end, never waiting for more. A
/// terminal's master whose other side is closed reads as the end (EIO), as does a pipe whose writers are all gone.
/// </summary>
internal sealed unsafe class FdStream : Stream
{
    private const int Tick = 250;
    private int _fd;
    private readonly bool _owned;
    private volatile bool _stopping;

    /// <param name="owned">The agent's own descriptor: made non-blocking, and closed with the stream. A standard one (0, 1,
    /// 2 of the files command) stays as it is, shared with whoever else has it, and open.</param>
    public FdStream(int fd, bool owned = true)
    {
        _fd = fd;
        _owned = owned;
        if (!owned) return;
        var flags = Libc.Fcntl(fd, Libc.F_GETFL, 0);
        if (flags >= 0) Libc.Fcntl(fd, Libc.F_SETFL, flags | Libc.O_NONBLOCK);
    }

    public int Fd => _fd;

    /// <summary>Reads give what's there now and then the end: the process is over, and what it left is drained.</summary>
    public void Stop() => _stopping = true;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            var fd = _fd;
            if (fd < 0) return 0;
            nint n;
            fixed (byte* p = buffer) n = Libc.Read(fd, p, buffer.Length);
            if (n > 0) return (int)n;
            if (n == 0) return 0;
            var errno = Marshal.GetLastPInvokeError();
            if (errno == Libc.EINTR) continue;
            // A terminal whose slave side every process closed.
            if (errno == Libc.EIO) return 0;
            if (errno != Libc.EAGAIN) throw new IOException(Libc.Error(errno));
            if (_stopping) return 0;
            Wait(fd, Libc.POLLIN);
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var fd = _fd;
            if (fd < 0) throw new ObjectDisposedException(nameof(FdStream));
            nint n;
            fixed (byte* p = buffer) n = Libc.Write(fd, p, buffer.Length);
            if (n > 0)
            {
                buffer = buffer[(int)n..];
                continue;
            }
            var errno = Marshal.GetLastPInvokeError();
            if (errno == Libc.EINTR) continue;
            if (errno != Libc.EAGAIN) throw new IOException(Libc.Error(errno));
            if (_stopping) throw new IOException("The process is over.");
            Wait(fd, Libc.POLLOUT);
        }
    }

    // Until the descriptor is ready (or a tick passed, so a stop is seen).
    private static void Wait(int fd, short events)
    {
        var poll = new Libc.PollFd { Fd = fd, Events = events };
        Libc.Poll(&poll, 1, Tick);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0 && _owned) Libc.Close(fd);
        base.Dispose(disposing);
    }
}
