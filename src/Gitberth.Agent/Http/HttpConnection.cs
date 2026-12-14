using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Gitberth.Agent;

/// <summary>A request that can't be read: the status to answer (400, 413, 431) and why.</summary>
internal sealed class BadRequestException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// One client connection, read and written on the thread that serves it: requests one after another (HTTP/1.1 keep-alive),
/// and, once a request takes it over (exec's start), the raw bytes both ways. What was read past a request's end stays in
/// its buffer and comes first.
/// </summary>
internal sealed class HttpConnection : IDisposable
{
    /// <summary>The longest request head taken (its request line and headers).</summary>
    public const int MaxHead = 32 * 1024;

    /// <summary>A quiet connection is probed after this many seconds, then every <see cref="KeepAliveInterval"/>, and given up after <see cref="KeepAliveProbes"/> unanswered.</summary>
    public const int KeepAliveIdle = 30, KeepAliveInterval = 10, KeepAliveProbes = 3;

    private readonly byte[] _buffer = new byte[MaxHead];
    private int _start, _end;

    public HttpConnection(Socket socket)
    {
        Socket = socket;
        socket.NoDelay = true;
        // A client whose host vanished (no FIN, no reset) is found out by the system's probes, about a minute on: a follow
        // waiting for the app's next line then sees its connection broken.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveIdle);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveInterval);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveProbes);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // The system's own timing, where these can't be set.
        }
    }

    public Socket Socket { get; }

    /// <summary>
    /// The next request's head, read up to its blank line; null when the connection ended (or went quiet past its receive
    /// timeout) before a request began. A head that's too long or can't be read is a <see cref="BadRequestException"/>.
    /// </summary>
    public HttpRequest? ReadRequest()
    {
        var scanned = 0;
        while (true)
        {
            var span = _buffer.AsSpan(_start, _end - _start);
            var end = span[Math.Max(0, scanned - 3)..].IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                end += Math.Max(0, scanned - 3);
                var head = Encoding.Latin1.GetString(span[..end]);
                _start += end + 4;
                return HttpRequest.Parse(head, this);
            }
            scanned = span.Length;
            if (_start > 0)
            {
                Array.Copy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buffer.Length) throw new BadRequestException(431, "The request's headers are too long.");
            int n;
            try
            {
                n = Socket.Receive(_buffer, _end, _buffer.Length - _end, SocketFlags.None);
            }
            catch (SocketException) when (_end == 0)
            {
                return null;
            }
            if (n == 0)
            {
                if (_end - _start == 0) return null;
                throw new BadRequestException(400, "The connection ended in the middle of a request.");
            }
            _end += n;
        }
    }

    /// <summary>Raw bytes from the client: what's buffered first, then the socket. 0 at the end of its sending.</summary>
    public int Read(Span<byte> into)
    {
        if (into.Length == 0) return 0;
        if (_end > _start)
        {
            var n = Math.Min(into.Length, _end - _start);
            _buffer.AsSpan(_start, n).CopyTo(into);
            _start += n;
            return n;
        }
        return Socket.Receive(into, SocketFlags.None);
    }

    /// <summary>All of <paramref name="data"/> to the client.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        Written += data.Length;
        while (data.Length > 0)
        {
            var n = Socket.Send(data, SocketFlags.None);
            data = data[n..];
        }
    }

    /// <summary>How many bytes went to the client so far: an answer that hasn't begun can still be an error's.</summary>
    public long Written { get; private set; }

    /// <summary>
    /// Closes as a careful server does: its sending side first, then what the client still sends is read and dropped for a
    /// moment, so an answer sent before the client's request ended (an error, a refusal) isn't lost to a reset connection.
    /// </summary>
    public void Dispose()
    {
        try
        {
            Socket.Shutdown(SocketShutdown.Send);
            Socket.ReceiveTimeout = 500;
            var rest = new byte[16 * 1024];
            var until = Environment.TickCount64 + 1000;
            while (Environment.TickCount64 < until && Socket.Receive(rest) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        Socket.Dispose();
    }
}

/// <summary>A request's head as the client sent it, and its body (<see cref="Body"/>) to read from the connection.</summary>
internal sealed class HttpRequest
{
    private HttpRequest(string method, string target, string path, Dictionary<string, string> query, Dictionary<string, string> headers, bool http11)
    {
        Method = method;
        Target = target;
        Path = path;
        Query = query;
        Headers = headers;
        Http11 = http11;
    }

    public string Method { get; }

    /// <summary>The request's target as sent: /v1.47/containers/x/logs?tail=10.</summary>
    public string Target { get; }

    /// <summary>Its path, decoded, without the query.</summary>
    public string Path { get; }

    public IReadOnlyDictionary<string, string> Query { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public bool Http11 { get; }

    /// <summary>The body: Content-Length's bytes, or chunked; nothing for a request without one.</summary>
    public BodyStream Body { get; private set; } = null!;

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>Whether the connection may carry another request after this one's answer.</summary>
    public bool KeepAlive
    {
        get
        {
            var connection = Header("Connection") ?? "";
            return Http11 ? !Has(connection, "close") : Has(connection, "keep-alive");
        }
    }

    /// <summary>Whether the client asked to take the connection over (Connection: Upgrade, with an Upgrade header).</summary>
    public bool WantsUpgrade => Has(Header("Connection") ?? "", "upgrade") && Header("Upgrade") is { Length: > 0 };

    private static bool Has(string list, string token) =>
        list.Split(',').Any(t => t.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));

    internal static HttpRequest Parse(string head, HttpConnection connection)
    {
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || first[1].Length == 0)
            throw new BadRequestException(400, "The request line isn't HTTP/1.x.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new BadRequestException(400, "A header line has no name.");
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var before) ? $"{before}, {value}" : value;
        }
        var target = first[1];
        var question = target.IndexOf('?');
        var rawPath = question < 0 ? target : target[..question];
        var request = new HttpRequest(first[0], target, Uri.UnescapeDataString(rawPath), ParseQuery(question < 0 ? "" : target[(question + 1)..]), headers,
            first[2] == "HTTP/1.1");

        long? length = null;
        if (headers.TryGetValue("Content-Length", out var l))
        {
            if (!long.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) throw new BadRequestException(400, "Content-Length isn't a number.");
            length = parsed;
        }
        var chunked = headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        request.Body = new BodyStream(connection, chunked ? null : length ?? 0, chunked);
        return request;
    }

    /// <summary>A query string's names and values, decoded as Go decodes them (+ is a space); the last of a name wins.</summary>
    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = Decode(eq < 0 ? pair : pair[..eq]);
            result[name] = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
        }
        return result;
    }

    private static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
}

/// <summary>
/// A request's body as it's read from the connection: exactly Content-Length's bytes, or the chunks of a chunked one
/// (their trailers skipped). What a handler leaves unread is read past (<see cref="Drain"/>) before the next request.
/// </summary>
internal sealed class BodyStream(HttpConnection connection, long? length, bool chunked) : Stream
{
    private long _left = length ?? 0;
    private bool _done = !chunked && (length ?? 0) == 0;

    public bool Done => _done;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_done || buffer.Length == 0) return 0;
        if (chunked && _left == 0)
        {
            _left = NextChunk();
            if (_left == 0)
            {
                SkipTrailers();
                _done = true;
                return 0;
            }
        }
        var n = connection.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        if (n == 0) throw new IOException("The client's request ended before its body did.");
        _left -= n;
        if (_left == 0)
        {
            if (chunked) ReadLine();
            else _done = true;
        }
        return n;
    }

    /// <summary>Reads what's left of the body and throws it away, up to <paramref name="most"/> bytes: false when there was more.</summary>
    public bool Drain(long most)
    {
        var buffer = new byte[16 * 1024];
        long read = 0;
        while (!_done)
        {
            var n = Read(buffer);
            if (n == 0) break;
            read += n;
            if (read > most) return false;
        }
        return true;
    }

    /// <summary>The whole body, up to <paramref name="most"/> bytes (a <see cref="BadRequestException"/> past it).</summary>
    public byte[] ReadAll(int most)
    {
        using var all = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = Read(buffer)) > 0)
        {
            all.Write(buffer, 0, n);
            if (all.Length > most) throw new BadRequestException(413, "The request's body is too large.");
        }
        return all.ToArray();
    }

    // The next chunk's size line ("1a2b;ext=1").
    private long NextChunk()
    {
        var line = ReadLine();
        var semicolon = line.IndexOf(';');
        if (semicolon >= 0) line = line[..semicolon];
        return long.TryParse(line.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) && size >= 0
            ? size
            : throw new BadRequestException(400, "A chunk's size isn't readable.");
    }

    private void SkipTrailers()
    {
        while (ReadLine().Length > 0)
        {
        }
    }

    private string ReadLine()
    {
        var bytes = new List<byte>();
        Span<byte> one = stackalloc byte[1];
        while (true)
        {
            if (connection.Read(one) == 0) throw new IOException("The client's request ended in the middle of a chunk.");
            if (one[0] == '\n') break;
            if (bytes.Count > 4096) throw new BadRequestException(400, "A chunk's line is too long.");
            bytes.Add(one[0]);
        }
        return Encoding.Latin1.GetString(bytes.ToArray()).TrimEnd('\r');
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
