using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace Gitberth.Agent;

/// <summary>One line the app wrote (or a part of a long one): its stream (1 stdout, 2 stderr), when, and its bytes.</summary>
internal sealed record LogRecord(byte Stream, long Time, byte[] Payload)
{
    /// <summary>When it was written, as a time.</summary>
    public DateTime At => DateTime.UnixEpoch.AddTicks(Time / 100);

    /// <summary>A time as the store keeps it: nanoseconds since 1970 (to the tenth of a microsecond, as .NET's clock goes).</summary>
    public static long Nanos(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
}

/// <summary>
/// The app's output, kept under /.gitberth/logs so Gitberth can read it back (GET containers/{id}/logs): app.log, and the
/// one before it, app.log.1, which it becomes once it holds <see cref="Cap"/> bytes (10 MiB): so at most twice that is
/// kept, and the newest <see cref="Cap"/> at least. Each record is a 16-byte header, then the line's bytes as the app wrote
/// them (its newline included):
/// <code>
/// [stream: 1 stdout, 2 stderr][0][0][0][size: big-endian uint32][time: big-endian int64, nanoseconds since 1970]
/// </code>
/// the first 8 bytes as Docker frames a line. A record cut short at the end (the agent killed while writing) is left out
/// when the file is read. Readers get what's kept up to now and, when they follow, each record as it's added, until the
/// app ends (<see cref="Close"/>).
/// </summary>
internal sealed class LogStore : IDisposable
{
    public const string CurrentName = "app.log", PreviousName = "app.log.1";
    public const int HeaderSize = 16;
    public const long DefaultCap = 10L * 1024 * 1024;

    /// <summary>How many records a follower may fall behind by before it's let go (it reads again from where it was).</summary>
    public const int FollowerBacklog = 20_000;

    /// <summary>And how many bytes of them (4 MiB): a follower that reads nothing (its host frozen, say) never holds more.</summary>
    public const long FollowerBytes = 4L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly List<Follower> _followers = [];
    private readonly string _current, _previous;
    private FileStream? _file;
    private long _length;
    private bool _closed;

    private LogStore(string dir, long cap)
    {
        Directory.CreateDirectory(dir);
        _current = Path.Combine(dir, CurrentName);
        _previous = Path.Combine(dir, PreviousName);
        Cap = cap;
        _file = OpenCurrent();
    }

    /// <summary>The size app.log reaches before it becomes app.log.1.</summary>
    public long Cap { get; }

    /// <summary>How many readers follow it now.</summary>
    public int Followers
    {
        get
        {
            lock (_gate) return _followers.Count;
        }
    }

    /// <summary>The store in <paramref name="dir"/>: what an earlier run kept stays, and new records go after it.</summary>
    public static LogStore Open(string dir, long cap = DefaultCap) => new(dir, cap);

    // app.log for appending, its end where its last whole record ends.
    private FileStream OpenCurrent()
    {
        var file = new FileStream(_current, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        var whole = WholeLength(file);
        if (whole != file.Length) file.SetLength(whole);
        file.Position = whole;
        _length = whole;
        return file;
    }

    // Where the file's last whole record ends.
    private static long WholeLength(Stream file)
    {
        file.Position = 0;
        var header = new byte[HeaderSize];
        long at = 0;
        while (true)
        {
            if (file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize) return at;
            var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (!Valid(header) || at + HeaderSize + size > file.Length) return at;
            at += HeaderSize + size;
            file.Position = at;
        }
    }

    private static bool Valid(ReadOnlySpan<byte> header) => header[0] is 1 or 2 && header[1] == 0 && header[2] == 0 && header[3] == 0;

    /// <summary>A line (or part of one), written now and given to the followers; nothing once the store is closed.</summary>
    public void Append(byte stream, long time, ReadOnlySpan<byte> payload)
    {
        var record = new LogRecord(stream, time, payload.ToArray());
        lock (_gate)
        {
            if (_closed || _file is null) return;
            if (_length > 0 && _length + HeaderSize + payload.Length > Cap) Rotate();
            Span<byte> header = stackalloc byte[HeaderSize];
            WriteHeader(header, stream, payload.Length, time);
            try
            {
                _file.Write(header);
                _file.Write(payload);
                _length += HeaderSize + payload.Length;
            }
            catch (IOException)
            {
                // A full disk: the line still goes to the followers and the console, and the next one tries again.
            }
            for (var i = _followers.Count - 1; i >= 0; i--)
                if (!_followers[i].Offer(record))
                {
                    // It fell too far behind: let go, and it reads again from where it was.
                    _followers[i].End(new TimeoutException("The reader fell behind the app's output."));
                    _followers.RemoveAt(i);
                }
        }
    }

    /// <summary>What's written goes to the file (readers see it).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            try
            {
                _file?.Flush();
            }
            catch (IOException)
            {
            }
        }
    }

    // app.log becomes app.log.1 (the one before goes), and a new app.log starts.
    private void Rotate()
    {
        try
        {
            _file!.Flush();
            _file.Dispose();
            File.Move(_current, _previous, overwrite: true);
        }
        catch (IOException)
        {
        }
        _file = OpenCurrent();
    }

    internal static void WriteHeader(Span<byte> header, byte stream, int size, long time)
    {
        header.Clear();
        header[0] = stream;
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)size);
        BinaryPrimitives.WriteInt64BigEndian(header[8..], time);
    }

    /// <summary>
    /// What's kept up to now, oldest first, as two open files and how far to read each (records added later aren't in
    /// them, and a rotation meanwhile doesn't change what they read); and, to follow, what's added from then on, which ends
    /// when the app does.
    /// </summary>
    public LogSnapshot Snapshot(bool follow)
    {
        lock (_gate)
        {
            try
            {
                _file?.Flush();
            }
            catch (IOException)
            {
            }
            var previous = OpenForReading(_previous);
            var current = OpenForReading(_current);
            Follower? follower = null;
            if (follow)
            {
                follower = new Follower();
                if (_closed) follower.End();
                else _followers.Add(follower);
            }
            return new LogSnapshot(previous, previous?.Length ?? 0, current, Math.Min(current?.Length ?? 0, _length), follower, () => Unfollow(follower));
        }
    }

    /// <summary>
    /// What a follower hasn't read yet: at most <see cref="FollowerBacklog"/> records and <see cref="FollowerBytes"/> of their
    /// bytes. A record past either is refused, and the follower is let go, never silently short of lines.
    /// </summary>
    private sealed class Follower : ChannelReader<LogRecord>
    {
        // Wait mode: a full one refuses the record (TryWrite is false) rather than saying it took it.
        private readonly Channel<LogRecord> _channel =
            Channel.CreateBounded<LogRecord>(new BoundedChannelOptions(FollowerBacklog) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private long _bytes;

        /// <summary>The record queued; false when there's no room for it.</summary>
        public bool Offer(LogRecord record)
        {
            if (Interlocked.Add(ref _bytes, record.Payload.Length) <= FollowerBytes && _channel.Writer.TryWrite(record)) return true;
            Interlocked.Add(ref _bytes, -record.Payload.Length);
            return false;
        }

        /// <summary>No more records: its reader gets what's queued, then the end (or <paramref name="why"/> it was let go).</summary>
        public void End(Exception? why = null) => _channel.Writer.TryComplete(why);

        public override bool TryRead([MaybeNullWhen(false)] out LogRecord item)
        {
            if (!_channel.Reader.TryRead(out item)) return false;
            Interlocked.Add(ref _bytes, -item.Payload.Length);
            return true;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => _channel.Reader.WaitToReadAsync(cancellationToken);

        public override Task Completion => _channel.Reader.Completion;
    }

    private static FileStream? OpenForReading(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Unfollow(Follower? follower)
    {
        if (follower is null) return;
        lock (_gate) _followers.Remove(follower);
    }

    /// <summary>The app ended: nothing more is added, and every follower's stream ends.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try
            {
                _file?.Flush();
            }
            catch (IOException)
            {
            }
            foreach (var follower in _followers) follower.End();
            _followers.Clear();
        }
    }

    public void Dispose()
    {
        Close();
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    /// <summary>The records of a file, up to <paramref name="length"/> bytes, oldest first; a damaged or cut record ends them.</summary>
    internal static IEnumerable<LogRecord> Records(Stream file, long length)
    {
        file.Position = 0;
        var header = new byte[HeaderSize];
        long at = 0;
        while (at + HeaderSize <= length)
        {
            if (file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize || !Valid(header)) yield break;
            var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (at + HeaderSize + size > length) yield break;
            var payload = new byte[size];
            if (file.ReadAtLeast(payload, (int)size, throwOnEndOfStream: false) < size) yield break;
            at += HeaderSize + size;
            yield return new LogRecord(header[0], BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8)), payload);
        }
    }
}

/// <summary>What a reader of the store gets (<see cref="LogStore.Snapshot"/>): the files to read, and what comes after.</summary>
internal sealed class LogSnapshot(FileStream? previous, long previousLength, FileStream? current, long currentLength, ChannelReader<LogRecord>? follow, Action unfollow)
    : IDisposable
{
    /// <summary>Every record kept when it was taken, oldest first.</summary>
    public IEnumerable<LogRecord> Kept()
    {
        if (previous is not null)
            foreach (var r in LogStore.Records(previous, previousLength)) yield return r;
        if (current is not null)
            foreach (var r in LogStore.Records(current, currentLength)) yield return r;
    }

    /// <summary>The records added since, as they come; null when not following.</summary>
    public ChannelReader<LogRecord>? Follow => follow;

    public void Dispose()
    {
        unfollow();
        previous?.Dispose();
        current?.Dispose();
    }
}
