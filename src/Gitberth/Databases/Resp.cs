using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Gitberth.Databases;

/// <summary>A Redis reply, as RESP2 gives it (the KV stand-in never asks Redis for RESP3).</summary>
public abstract record RespValue;

/// <summary>+OK, +PONG, +QUEUED: a status line.</summary>
public sealed record RespSimple(string Text) : RespValue;

/// <summary>-ERR wrong number of arguments…: Redis's refusal, with its code first.</summary>
public sealed record RespError(string Message) : RespValue;

/// <summary>:42.</summary>
public sealed record RespInteger(long Value) : RespValue;

/// <summary>$5 hello: a string of bytes; null for Redis's nil.</summary>
public sealed record RespBulk(byte[]? Bytes) : RespValue;

/// <summary>*2 …: a list of replies; null for a nil list (an EXEC a WATCH aborted, a blocking pop that timed out).</summary>
public sealed record RespArray(IReadOnlyList<RespValue>? Items) : RespValue;

/// <summary>Why a Redis connection can't be used any more: it broke, or Redis said something that isn't RESP.</summary>
public class RespException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A reply bigger than its request may take (<see cref="RespBudget"/>): the rest is never read, so its connection is dropped.</summary>
public sealed class RespTooBigException(string message) : RespException(message);

/// <summary>A request that would hold more of what every request shares than is left (<see cref="RespBudget.Hold"/>): asked again later, it may go.</summary>
public sealed class RespBusyException(string message) : RespException(message);

/// <summary>
/// What one request's replies may hold together: so many bytes of strings and so many items of lists, so a request can't
/// fill the stand-in's memory however Redis answers it (the security review of phase A, 2026-12-20). With
/// <paramref name="hold"/>, the bytes it holds (its replies' strings, and its body) also come from what every request in
/// flight shares, given back with <see cref="Held"/> when it's done.
/// </summary>
public sealed class RespBudget(long bytes, long items, Func<long, bool>? hold = null)
{
    private long _bytes = bytes, _items = items;

    /// <summary>The bytes it holds of what every request shares, to give back when its request is done.</summary>
    public long Held { get; private set; }

    /// <exception cref="RespTooBigException">The replies hold more than that.</exception>
    /// <exception cref="RespBusyException">Every request together already holds as much as they may.</exception>
    public void Take(long bytes, long items)
    {
        _bytes -= bytes;
        _items -= items;
        if (_bytes < 0 || _items < 0) throw new RespTooBigException("Redis's reply is bigger than the request may take.");
        Hold(bytes);
    }

    /// <summary>Bytes the request holds in memory, from what every request shares.</summary>
    /// <exception cref="RespBusyException">There isn't that much left.</exception>
    public void Hold(long bytes)
    {
        if (bytes <= 0 || hold is null) return;
        if (!hold(bytes)) throw new RespBusyException("The requests in flight hold as much memory as they may.");
        Held += bytes;
    }
}

/// <summary>
/// One connection to a Redis, signed in with its password, speaking RESP2: commands go out as arrays of bulk strings, and
/// replies are read back in order, so several can be written before the first is read (a pipeline). Not thread-safe: one
/// request uses it at a time (<see cref="KvStandInServer"/>'s pool hands it out).
/// </summary>
public sealed class RespConnection : IAsyncDisposable
{
    /// <summary>
    /// The longest string a reply may carry here, as long as a request may be (a value written through the REST API reads
    /// back through it): a value bigger than this breaks the connection instead of the stand-in's memory.
    /// </summary>
    public const int MaxBulk = 16 * 1024 * 1024;

    /// <summary>How deep replies may nest (arrays of arrays…): Redis's own go a few levels at most.</summary>
    private const int MaxDepth = 32;

    private readonly TcpClient? _tcp;
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start, _end;

    /// <summary>Whether it broke: it's thrown away then, never handed out again.</summary>
    public bool Broken { get; private set; }

    /// <summary>A connection over a stream already open (tests use a pipe).</summary>
    public RespConnection(Stream stream) => _stream = stream;

    private RespConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    /// <summary>Connects to host:port and signs in with the password (AUTH), when there's one.</summary>
    /// <exception cref="RespException">It couldn't connect, or Redis refused the password.</exception>
    public static async Task<RespConnection> OpenAsync(string host, int port, string? password, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, ct);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            throw new RespException($"Redis at {host}:{port.ToString(CultureInfo.InvariantCulture)} didn't answer ({ex.Message.TrimEnd('.')}).", ex);
        }
        var connection = new RespConnection(tcp);
        if (password is { Length: > 0 })
        {
            var auth = await connection.SendAsync([Bytes("AUTH"), Bytes(password)], ct);
            if (auth is RespError refused)
            {
                await connection.DisposeAsync();
                throw new RespException($"Redis at {host} refused its password: {refused.Message}");
            }
        }
        return connection;
    }

    /// <summary>A string's UTF-8 bytes, as a command's argument.</summary>
    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>One command: written, then its reply read.</summary>
    public async Task<RespValue> SendAsync(IReadOnlyList<byte[]> command, CancellationToken ct)
    {
        await WriteAsync([command], ct);
        return await ReadAsync(ct);
    }

    /// <summary>Commands written in one go, each an array of bulk strings; their replies are read with <see cref="ReadAsync"/>, in order.</summary>
    public async Task WriteAsync(IEnumerable<IReadOnlyList<byte[]>> commands, CancellationToken ct)
    {
        using var output = new MemoryStream();
        foreach (var command in commands) Encode(output, command);
        try
        {
            await _stream.WriteAsync(output.GetBuffer().AsMemory(0, (int)output.Length), ct);
            await _stream.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Broken = true;
            throw new RespException("The connection to Redis broke while a command was sent.", ex);
        }
    }

    /// <summary>A command as RESP sends it: *&lt;n&gt;, then each argument as $&lt;length&gt; and its bytes.</summary>
    internal static void Encode(Stream output, IReadOnlyList<byte[]> command)
    {
        WriteLine(output, "*" + command.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var arg in command)
        {
            WriteLine(output, "$" + arg.Length.ToString(CultureInfo.InvariantCulture));
            output.Write(arg);
            output.Write("\r\n"u8);
        }
    }

    private static void WriteLine(Stream output, string text)
    {
        output.Write(Encoding.ASCII.GetBytes(text));
        output.Write("\r\n"u8);
    }

    /// <summary>The next reply.</summary>
    /// <exception cref="RespException">The connection broke, or what came isn't RESP (it's <see cref="Broken"/> then).</exception>
    public Task<RespValue> ReadAsync(CancellationToken ct) => ReadAsync(null, ct);

    /// <summary>The next reply, its strings and items taken from <paramref name="budget"/>.</summary>
    /// <exception cref="RespException">The connection broke, what came isn't RESP, or it's more than the budget (<see cref="RespTooBigException"/>); it's <see cref="Broken"/> then.</exception>
    public async Task<RespValue> ReadAsync(RespBudget? budget, CancellationToken ct)
    {
        try
        {
            return await ReadValueAsync(0, budget, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or FormatException or EndOfStreamException)
        {
            Broken = true;
            throw new RespException("The connection to Redis broke while a reply was read.", ex);
        }
        catch (RespException)
        {
            Broken = true;
            throw;
        }
    }

    private async Task<RespValue> ReadValueAsync(int depth, RespBudget? budget, CancellationToken ct)
    {
        if (depth > MaxDepth) throw new RespException("Redis's reply nests deeper than the stand-in reads.");
        var line = await ReadLineAsync(ct);
        if (line.Length == 0) throw new RespException("Redis sent an empty line.");
        var rest = line[1..];
        switch (line[0])
        {
            case '+':
                return new RespSimple(rest);
            case '-':
                return new RespError(rest);
            case ':':
                return new RespInteger(long.Parse(rest, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
            case '$':
            {
                var length = int.Parse(rest, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (length < 0) return new RespBulk(null);
                if (length > MaxBulk) throw new RespTooBigException($"Redis's reply holds a value of {length} bytes, more than the REST API here passes on ({MaxBulk} bytes).");
                budget?.Take(length, 0);
                var bytes = await ReadExactAsync(length, ct);
                await ExpectCrLfAsync(ct);
                return new RespBulk(bytes);
            }
            case '*':
            {
                var count = int.Parse(rest, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (count < 0) return new RespArray(null);
                budget?.Take(0, count);
                var items = new List<RespValue>(Math.Min(count, 1024));
                for (var i = 0; i < count; i++) items.Add(await ReadValueAsync(depth + 1, budget, ct));
                return new RespArray(items);
            }
            default:
                throw new RespException($"Redis sent something that isn't RESP2 ('{line[0]}').");
        }
    }

    // A line up to CRLF, without it (status lines, errors, lengths): 64 KiB at most.
    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            var span = _buffer.AsSpan(_start, _end - _start);
            var at = span.IndexOf("\r\n"u8);
            if (at >= 0)
            {
                var line = Encoding.UTF8.GetString(span[..at]);
                _start += at + 2;
                return line;
            }
            if (_start == 0 && _end == _buffer.Length) throw new RespException("Redis sent a line longer than 64 KiB.");
            await FillAsync(ct);
        }
    }

    private async Task<byte[]> ReadExactAsync(int length, CancellationToken ct)
    {
        var bytes = new byte[length];
        var got = 0;
        while (got < length)
        {
            if (_end == _start) await FillAsync(ct);
            var take = Math.Min(length - got, _end - _start);
            Buffer.BlockCopy(_buffer, _start, bytes, got, take);
            _start += take;
            got += take;
        }
        return bytes;
    }

    private async Task ExpectCrLfAsync(CancellationToken ct)
    {
        while (_end - _start < 2) await FillAsync(ct);
        if (_buffer[_start] != '\r' || _buffer[_start + 1] != '\n') throw new RespException("Redis's string didn't end where its length said.");
        _start += 2;
    }

    // More bytes from the socket, after what's still unread (moved to the front first).
    private async Task FillAsync(CancellationToken ct)
    {
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        var n = await _stream.ReadAsync(_buffer.AsMemory(_end), ct);
        if (n == 0) throw new EndOfStreamException("Redis closed the connection.");
        _end += n;
    }

    public async ValueTask DisposeAsync()
    {
        Broken = true;
        await _stream.DisposeAsync();
        _tcp?.Dispose();
    }
}
