using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Gitberth.Agent;

/// <summary>
/// Answers in Docker's ways: a status with Docker's headers (Api-Version, Docker-Experimental, Ostype, Server) and a
/// sized body; JSON, with Docker's {"message"} for an error; a stream in chunks (logs, an archive); or the 101 that hands
/// the connection over to an exec.
/// </summary>
internal static class HttpResponse
{
    public static string Server => $"Gitberth-agent/{AgentInfo.Version} (linux)";

    /// <summary>An answer with a body of its own size.</summary>
    public static void Send(HttpConnection connection, int status, string contentType, ReadOnlySpan<byte> body, bool keepAlive,
        IEnumerable<(string Name, string Value)>? headers = null, bool headOnly = false)
    {
        var head = Head(status, keepAlive, headers);
        if (contentType.Length > 0) head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        head.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n\r\n");
        connection.Write(Encoding.Latin1.GetBytes(head.ToString()));
        if (!headOnly && body.Length > 0) connection.Write(body);
    }

    /// <summary>JSON, from its source-generated type information.</summary>
    public static void Json<T>(HttpConnection connection, int status, T value, JsonTypeInfo<T> type, bool keepAlive) =>
        Send(connection, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(value, type), keepAlive);

    /// <summary>Docker's error answer: {"message": …}.</summary>
    public static void Error(HttpConnection connection, int status, string message, bool keepAlive) =>
        Json(connection, status, new ErrorAnswer(message), AgentJson.Default.ErrorAnswer, keepAlive);

    /// <summary>The start of a streamed answer: its headers, then a body in chunks written to what's returned.</summary>
    public static ChunkedStream Stream(HttpConnection connection, int status, string contentType, IEnumerable<(string Name, string Value)>? headers = null)
    {
        var head = Head(status, keepAlive: true, headers);
        head.Append("Content-Type: ").Append(contentType).Append("\r\nTransfer-Encoding: chunked\r\n\r\n");
        connection.Write(Encoding.Latin1.GetBytes(head.ToString()));
        return new ChunkedStream(connection);
    }

    /// <summary>
    /// The answer that hands the connection to an exec, as Docker writes it: 101 UPGRADED when the client asked to take it
    /// over (Connection: Upgrade, Upgrade: tcp), else 200 OK; what follows is the exec's raw stream.
    /// </summary>
    public static void Hijacked(HttpConnection connection, bool upgrade, bool tty)
    {
        var type = tty ? "application/vnd.docker.raw-stream" : "application/vnd.docker.multiplexed-stream";
        var head = upgrade
            ? $"HTTP/1.1 101 UPGRADED\r\nContent-Type: {type}\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n" + Common() + "\r\n"
            : $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\n" + Common() + "\r\n";
        connection.Write(Encoding.Latin1.GetBytes(head));
    }

    private static StringBuilder Head(int status, bool keepAlive, IEnumerable<(string Name, string Value)>? headers)
    {
        var head = new StringBuilder(256);
        head.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(status)).Append("\r\n");
        head.Append(Common());
        if (!keepAlive) head.Append("Connection: close\r\n");
        foreach (var (name, value) in headers ?? []) head.Append(name).Append(": ").Append(value).Append("\r\n");
        return head;
    }

    private static string Common() =>
        $"Api-Version: {AgentInfo.ApiVersion}\r\nDocker-Experimental: false\r\nOstype: linux\r\nServer: {Server}\r\n";

    internal static string Reason(int status) => status switch
    {
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    };
}

/// <summary>A streamed answer's body: each write a chunk, and its end (<see cref="Complete"/>) the empty chunk.</summary>
internal sealed class ChunkedStream(HttpConnection connection) : Stream
{
    private bool _completed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return;
        connection.Write(Encoding.ASCII.GetBytes(buffer.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n"));
        connection.Write(buffer);
        connection.Write("\r\n"u8);
    }

    /// <summary>The body's end; the connection can take the next request.</summary>
    public void Complete()
    {
        if (_completed) return;
        _completed = true;
        connection.Write("0\r\n\r\n"u8);
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
