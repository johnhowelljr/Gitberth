using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Gitberth.Databases;

/// <summary>
/// The Neon stand-in itself: what runs in its container (Gitberth's own image, dotnet Gitberth.dll --neon-standin), in front
/// of one Postgres server. It answers what Neon's own driver asks of Neon's endpoint, with no change to the app:
/// <list type="bullet">
/// <item>HTTPS on 443: POST /sql, Neon's SQL over HTTP (<see cref="NeonSql"/>), which neon() and @vercel/postgres's sql call;</item>
/// <item>WebSockets on 443 (the driver asks for /v2; any path is taken): Postgres's own protocol inside, as Pool and Client
/// speak it. The client is asked for its password in cleartext, as Neon's proxy asks (the driver sends it before it's
/// asked), and the stand-in signs in to Postgres with it however Postgres asks (SCRAM-SHA-256), then relays both ways;</item>
/// <item>Postgres's own protocol on 5432, TLS when the client asks for it (sslmode=require), relayed as it is: migrations
/// and psql that read the same DATABASE_URL work too.</item>
/// </list>
/// TLS is its certificate from Gitberth's local CA (GITBERTH_NEON_CERT and GITBERTH_NEON_KEY); its Postgres is
/// GITBERTH_NEON_BACKEND (host:port). It keeps no password, logs none, and signs in as whoever the client says, with their
/// own password: Postgres decides.
/// </summary>
public static class NeonStandInServer
{
    /// <summary>The argument that makes Gitberth.dll the stand-in.</summary>
    public const string Flag = "--neon-standin";

    public const string BackendVariable = "GITBERTH_NEON_BACKEND";
    public const string CertificateVariable = "GITBERTH_NEON_CERT";
    public const string KeyVariable = "GITBERTH_NEON_KEY";

    /// <summary>How long a new connection may take to say what it is (its startup packet, its password) before it's dropped.</summary>
    internal static readonly TimeSpan HelloWait = TimeSpan.FromSeconds(30);

    /// <summary>The stand-in's process: runs until it's stopped. Its exit code says why it couldn't start.</summary>
    public static async Task<int> RunAsync()
    {
        var backend = NeonBackend.Parse(Environment.GetEnvironmentVariable(BackendVariable));
        var certificatePem = Environment.GetEnvironmentVariable(CertificateVariable);
        var keyPem = Environment.GetEnvironmentVariable(KeyVariable);
        if (backend is null || string.IsNullOrWhiteSpace(certificatePem) || string.IsNullOrWhiteSpace(keyPem))
        {
            await Console.Error.WriteLineAsync($"The Neon stand-in needs {BackendVariable}, {CertificateVariable} and {KeyVariable}.");
            return 2;
        }
        using var certificate = Certificate(certificatePem, keyPem);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Gitberth", LogLevel.Information);
        // The slim builder leaves HTTPS out until it's asked for.
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            Limit(k);
            k.ListenAnyIP(NeonStandIn.HttpsPort, l =>
            {
                l.Protocols = HttpProtocols.Http1AndHttp2;
                l.UseHttps(certificate);
            });
        });
        var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gitberth.NeonStandIn");
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Run(context => HandleAsync(context, backend, log));

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
        // IPv4: Gitberth's network gives its containers IPv4 addresses, which the stand-in's names resolve to.
        var listener = new TcpListener(IPAddress.Any, NeonStandIn.PostgresPort);
        listener.Start();
        var postgres = AcceptAsync(listener, backend, certificate, log, PostgresAtOnce, stopping.Token);
        log.LogInformation("Neon stand-in for {Backend}: HTTPS and WebSockets on {Https}, Postgres on {Postgres}", backend, NeonStandIn.HttpsPort, NeonStandIn.PostgresPort);
        await app.RunAsync();
        stopping.Cancel();
        listener.Stop();
        try
        {
            await postgres;
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }

    /// <summary>The certificate with its key, as TLS on Linux and Windows both take it.</summary>
    internal static X509Certificate2 Certificate(string certificatePem, string keyPem)
    {
        using var pem = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>
    /// How many /sql requests are signed in, read, run and answered at once. Each can take Neon's 10 MiB in and 10 MiB out
    /// (and its parameters as strings), so this many fit in the stand-in's memory (<see cref="NeonStandIn.Memory"/>) with room
    /// to spare; the next waits its turn.
    /// </summary>
    internal const int SqlAtOnce = 4;

    /// <summary>How many connections on 5432 are relayed at once: one past it is closed as soon as it's taken.</summary>
    internal const int PostgresAtOnce = 256;

    /// <summary>How many HTTP connections Kestrel keeps at once, and how many of them may be WebSockets.</summary>
    internal const int ConnectionsAtOnce = 512, WebSocketsAtOnce = 256;

    /// <summary>The /sql requests under way: <see cref="SqlAtOnce"/> at most.</summary>
    internal static readonly SemaphoreSlim SqlGate = new(SqlAtOnce, SqlAtOnce);

    /// <summary>
    /// Kestrel's limits for the stand-in: Neon's 10 MiB for a request's body, and a bounded number of connections and of
    /// WebSockets (each WebSocket holds a connection to Postgres and two small buffers).
    /// </summary>
    internal static void Limit(KestrelServerOptions k)
    {
        k.AddServerHeader = false;
        k.Limits.MaxRequestBodySize = NeonSql.MaxRequest;
        k.Limits.MaxConcurrentConnections = ConnectionsAtOnce;
        k.Limits.MaxConcurrentUpgradedConnections = WebSocketsAtOnce;
    }

    // ---- HTTPS: /sql, and WebSockets ----

    /// <summary>
    /// One request on 443: a WebSocket is relayed; POST /sql is answered through <paramref name="sqlGate"/> (the stand-in's
    /// own, <see cref="SqlGate"/>, unless a test gives one), from its sign-in to the last byte of its answer.
    /// </summary>
    internal static async Task HandleAsync(HttpContext context, NeonBackend backend, ILogger log, SemaphoreSlim? sqlGate = null)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            try
            {
                await RelayWebSocketAsync(socket, backend, log, context.RequestAborted);
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or SocketException or PgProtocolException or OperationCanceledException)
            {
                log.LogDebug(ex, "A WebSocket connection ended");
            }
            return;
        }
        var response = context.Response;
        response.Headers.AccessControlAllowOrigin = "*";
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            response.Headers.AccessControlAllowHeaders = "*";
            response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/sql")
        {
            await AnswerAsync(response, NeonAnswer.Failed(StatusCodes.Status404NotFound, "the stand-in answers POST /sql and WebSockets"), context.RequestAborted);
            return;
        }
        // What the headers say costs nothing: a request they refuse never waits, signs in or has its body read.
        var request = context.Request;
        string? Header(string name) => request.Headers.TryGetValue(name, out var v) && v.Count > 0 ? v[0] : null;
        var (login, loginProblem) = NeonSql.Login(Header(NeonSql.ConnectionStringHeader));
        var (options, optionsProblem) = NeonSql.Options(Header);
        NeonAnswer? refused = login is null ? NeonAnswer.Failed(StatusCodes.Status400BadRequest, loginProblem!)
            : options is null ? NeonAnswer.Failed(StatusCodes.Status400BadRequest, optionsProblem!)
            : request.ContentLength > NeonSql.MaxRequest ? TooLarge()
            : null;
        if (refused is not null)
        {
            await AnswerAsync(response, refused, context.RequestAborted);
            return;
        }
        var gate = sqlGate ?? SqlGate;
        await gate.WaitAsync(context.RequestAborted);
        try
        {
            await AnswerAsync(response, await SqlAsync(request, login!, options!, backend, log, context.RequestAborted), context.RequestAborted);
        }
        finally
        {
            gate.Release();
        }
    }

    private static NeonAnswer TooLarge() =>
        NeonAnswer.Failed(StatusCodes.Status413PayloadTooLarge, $"request is too large (max is {NeonSql.MaxRequest.ToString(CultureInfo.InvariantCulture)} bytes)");

    /// <summary>
    /// A /sql request: signed in first, with the connection string's role and password (Postgres's refusal is the answer, and
    /// the body is never read); then its body, up to Neon's 10 MiB; then its statements, on that connection.
    /// </summary>
    private static async Task<NeonAnswer> SqlAsync(HttpRequest request, NeonLogin login, NeonOptions options, NeonBackend backend, ILogger log, CancellationToken ct)
    {
        NeonRequest? sql = null;
        try
        {
            var (connection, refused) = await NeonConnection.OpenAsync(backend, login, ct);
            if (connection is null) return refused!;
            await using (connection)
            {
                if (await BodyAsync(request, ct) is not { } body) return TooLarge();
                var (parsed, problem, code) = NeonSql.Body(body);
                if (parsed is null) return NeonAnswer.Failed(StatusCodes.Status400BadRequest, problem!, code);
                sql = parsed;
                return await NeonSql.RunAsync(connection, sql, options, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or PgProtocolException)
        {
            log.LogWarning("A query over HTTP as {User} on {Database} ({What}) failed: {Why}", login.User, login.Database,
                sql is null ? "before its statements" : NeonSql.Describe(sql), ex.Message);
            return NeonAnswer.Failed(StatusCodes.Status500InternalServerError, $"the stand-in lost its connection to Postgres ({ex.Message})");
        }
    }

    /// <summary>The request's body, up to <see cref="NeonSql.MaxRequest"/>; null when it's longer.</summary>
    internal static async Task<ReadOnlyMemory<byte>?> BodyAsync(HttpRequest request, CancellationToken ct)
    {
        var buffer = new byte[(int)Math.Min(request.ContentLength ?? 64 * 1024, NeonSql.MaxRequest) + 1];
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length > NeonSql.MaxRequest) return null;
                    Array.Resize(ref buffer, (int)Math.Min((long)buffer.Length * 2, NeonSql.MaxRequest + 1L));
                }
                var read = await request.Body.ReadAsync(buffer.AsMemory(length), ct);
                if (read == 0) return buffer.AsMemory(0, length);
                length += read;
                if (length > NeonSql.MaxRequest) return null;
            }
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            // Kestrel's own limit (the same 10 MiB) took it first.
            return null;
        }
    }

    private static async Task AnswerAsync(HttpResponse response, NeonAnswer answer, CancellationToken ct)
    {
        response.StatusCode = answer.Status;
        response.ContentType = "application/json";
        foreach (var (name, value) in answer.Headers) response.Headers[name] = value;
        response.ContentLength = answer.Body.Length;
        await answer.Body.CopyToAsync(response.Body, ct);
    }

    /// <summary>
    /// A WebSocket connection: the client's startup packet (a request for TLS inside is said no to: TLS is the WebSocket's),
    /// then its password in cleartext, asked as Neon asks it (the driver has usually sent it already). The stand-in signs in to
    /// Postgres with the same startup and that password; Postgres's refusal goes to the client as it is. Once in, the
    /// client gets AuthenticationOk and what Postgres said after it, Postgres gets whatever the client sent ahead (its first
    /// query), and the rest is relayed both ways as it comes.
    /// </summary>
    internal static async Task RelayWebSocketAsync(WebSocket socket, NeonBackend backend, ILogger log, CancellationToken ct)
    {
        await using var client = new NeonWebSocketStream(socket);
        // Before it has signed in, a client sends nothing bigger than a startup packet (its password included).
        var fromClient = new PgReader(client, PgWire.MaxStartup);
        byte[]? startup;
        int version;
        List<KeyValuePair<string, string>> parameters;
        string password;
        using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hello.CancelAfter(HelloWait);
            while (true)
            {
                startup = await fromClient.ReadStartupAsync(hello.Token);
                if (startup is null) return;
                version = BinaryPrimitives.ReadInt32BigEndian(startup);
                if (version is not (PgWire.SslRequest or PgWire.GssEncRequest)) break;
                await client.WriteAsync("N"u8.ToArray(), hello.Token);
            }
            if (version == PgWire.CancelRequest)
            {
                await CancelAsync(backend, startup, ct);
                return;
            }
            parameters = PgWire.ParseStartup(startup).Parameters;
            if (version >> 16 != 3)
            {
                await client.WriteAsync(PgWire.Message((byte)'E', ErrorBody(PgError.Of("unsupported frontend protocol", "0A000"))), ct);
                return;
            }
            await client.WriteAsync(PgWire.AskCleartext(), hello.Token);
            var answer = await fromClient.ReadAsync(hello.Token);
            if (answer is not { Type: (byte)'p' }) return;
            password = PgWire.ParsePassword(answer.Body);
        }

        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(backend.Host, backend.Port, ct);
        var server = tcp.GetStream();
        var fromServer = new PgReader(server);
        var signIn = await PgSignInFlow.RunAsync(server, fromServer, version, parameters, password, ct);
        await client.WriteAsync(signIn.Last.Bytes(), ct);
        if (!signIn.Ok)
        {
            log.LogInformation("Postgres refused {User} over a WebSocket: {Why}", User(parameters), signIn.Error?.Message);
            return;
        }
        if (fromServer.Unread.Length > 0) await client.WriteAsync(fromServer.Unread, ct);
        if (fromClient.Unread.Length > 0) await server.WriteAsync(fromClient.Unread, ct);
        await PipeAsync(client, server, ct);
    }

    // ---- Postgres's own protocol on 5432 ----

    /// <summary>
    /// Takes connections on 5432 and relays each (<see cref="RelayPostgresAsync"/>), <paramref name="atOnce"/> at most: one
    /// past them is closed as soon as it's taken.
    /// </summary>
    internal static async Task AcceptAsync(TcpListener listener, NeonBackend backend, X509Certificate2 certificate, ILogger log, int atOnce, CancellationToken ct)
    {
        var places = new SemaphoreSlim(atOnce, atOnce);
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (ct.IsCancellationRequested) return;
                continue;
            }
            if (!places.Wait(0))
            {
                log.LogWarning("A connection on {Port} was closed: {AtOnce} are relayed already", NeonStandIn.PostgresPort, atOnce);
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                        await RelayPostgresAsync(client.GetStream(), backend, certificate, ct);
                }
                catch (Exception ex) when (ex is IOException or SocketException or PgProtocolException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
                {
                    log.LogDebug(ex, "A Postgres connection ended");
                }
                finally
                {
                    places.Release();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// A connection on 5432: a request for TLS gets yes and the stand-in's certificate (one for GSS encryption gets no), a
    /// cancel request goes to Postgres as it is, and a startup packet goes to Postgres, followed by everything else both ways
    /// as it comes: the client signs in to Postgres itself.
    /// </summary>
    internal static async Task RelayPostgresAsync(Stream stream, NeonBackend backend, X509Certificate2 certificate, CancellationToken ct)
    {
        var head = new byte[8];
        var secured = false;
        using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hello.CancelAfter(HelloWait);
            while (true)
            {
                await stream.ReadExactlyAsync(head, hello.Token);
                var length = BinaryPrimitives.ReadInt32BigEndian(head);
                var code = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4));
                if (length == 8 && code == PgWire.SslRequest && !secured)
                {
                    await stream.WriteAsync("S"u8.ToArray(), hello.Token);
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        // What libpq 17 and later offer; a client that offers none (node-postgres) gets none.
                        ApplicationProtocols = [new SslApplicationProtocol("postgresql")],
                    }, hello.Token);
                    stream = tls;
                    secured = true;
                    continue;
                }
                if (length == 8 && code == PgWire.GssEncRequest)
                {
                    await stream.WriteAsync("N"u8.ToArray(), hello.Token);
                    continue;
                }
                if (length == 16 && code == PgWire.CancelRequest)
                {
                    var key = new byte[8];
                    await stream.ReadExactlyAsync(key, hello.Token);
                    await CancelAsync(backend, head[4..].Concat(key).ToArray(), ct);
                    return;
                }
                if (length < 8 || length > PgWire.MaxStartup) return;
                break;
            }
        }
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(backend.Host, backend.Port, ct);
        var server = tcp.GetStream();
        await server.WriteAsync(head, ct);
        await PipeAsync(stream, server, ct);
    }

    // A cancel request (its body: code, process, key) to Postgres on a connection of its own, as Postgres takes one.
    private static async Task CancelAsync(NeonBackend backend, byte[] body, CancellationToken ct)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(backend.Host, backend.Port, ct);
        var packet = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        body.CopyTo(packet, 4);
        await tcp.GetStream().WriteAsync(packet, ct);
    }

    // Both ways as it comes, until either side is done; then both close.
    private static async Task PipeAsync(Stream client, Stream server, CancellationToken ct)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = CopyAsync(client, server, both.Token);
        var down = CopyAsync(server, client, both.Token);
        await Task.WhenAny(up, down);
        both.Cancel();
        try
        {
            await Task.WhenAll(up, down);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await from.ReadAsync(buffer, ct);
            if (read == 0) return;
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
            await to.FlushAsync(ct);
        }
    }

    private static byte[] ErrorBody(PgError error)
    {
        var body = new List<byte>();
        foreach (var (code, value) in error.Fields)
        {
            body.Add((byte)code);
            body.AddRange(System.Text.Encoding.UTF8.GetBytes(value));
            body.Add(0);
        }
        body.Add(0);
        return body.ToArray();
    }

    private static string User(IEnumerable<KeyValuePair<string, string>> parameters) => parameters.FirstOrDefault(p => p.Key == "user").Value ?? "";
}

/// <summary>
/// A WebSocket as a stream of bytes, as Postgres's protocol is carried in one: each write a binary message, each read what
/// the next message has (a close is the end of the stream).
/// </summary>
internal sealed class NeonWebSocketStream(WebSocket socket) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (socket.State is not (WebSocketState.Open or WebSocketState.CloseSent)) return 0;
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return 0;
            }
            if (result.Count > 0) return result.Count;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length > 0) await socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (socket.State == WebSocketState.Open)
        {
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
            {
            }
        }
        await base.DisposeAsync();
    }
}
