using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Gitberth.Databases;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Postgres server on 127.0.0.1 that speaks as much of the protocol as the Neon stand-in uses: the startup packet, a
/// sign-in by SCRAM-SHA-256 (checked against the password's verifier, as Postgres checks it), md5 or cleartext, then
/// simple queries and extended ones, each answered from what it's asked. It keeps what it was sent.
/// </summary>
internal sealed class FakePostgres : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;

    public string User { get; init; } = "shop";
    public string Password { get; init; } = "Pw 4 sh@p";
    public string Auth { get; init; } = "scram";

    public List<List<KeyValuePair<string, string>>> Startups { get; } = [];
    public List<string> Queries { get; } = [];
    public List<IReadOnlyList<string?>> Parameters { get; } = [];
    public int Terminated;

    /// <summary>Queries with "hold" in them wait until the test lets them go (<see cref="Release"/>); how many waited at once, at most.</summary>
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _held;
    public int MostHeld;

    /// <summary>What a query with "big" in it gets, whole (ParseComplete to ReadyForQuery): <see cref="Answer"/>'s, made once by a test.</summary>
    public byte[]? Big { get; set; }

    /// <summary>
    /// An extended query's whole answer: ParseComplete, BindComplete, a RowDescription of <paramref name="columns"/> text
    /// columns, <paramref name="rows"/> DataRows each with <paramref name="value"/> in every column, CommandComplete, ReadyForQuery.
    /// </summary>
    public static byte[] Answer(int columns, int rows, byte[] value)
    {
        var description = new List<byte[]> { I16((short)columns) };
        for (var c = 0; c < columns; c++) description.AddRange([S("c" + c), I32(0), I16(0), I32(25), I16(-1), I32(-1), I16(0)]);
        var row = M('D', I16((short)columns), Cat(Enumerable.Range(0, columns).Select(_ => Cat(I32(value.Length), value)).ToArray()));
        var all = new byte[(M('1').Length * 2) + M('T', [.. description]).Length + (row.Length * rows) + M('C', S($"SELECT {rows}")).Length + 6];
        var at = 0;
        foreach (var part in new[] { M('1'), M('2'), M('T', [.. description]) }) { part.CopyTo(all, at); at += part.Length; }
        for (var r = 0; r < rows; r++) { row.CopyTo(all, at); at += row.Length; }
        foreach (var part in new[] { M('C', S($"SELECT {rows}")), M('Z', [(byte)'I']) }) { part.CopyTo(all, at); at += part.Length; }
        return all;
    }

    public FakePostgres()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public NeonBackend Backend => new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(client.GetStream());
                    }
                    catch (Exception ex) when (ex is IOException or PgProtocolException or OperationCanceledException or ObjectDisposedException)
                    {
                    }
                }
            });
        }
    }

    private static byte[] M(char type, params byte[][] parts) => PgWire.Message((byte)type, Cat(parts));

    /// <summary>The parts one after the other.</summary>
    public static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] I32(int v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        return b;
    }

    private static byte[] I16(short v)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        return b;
    }

    private static byte[] S(string text) => [.. Encoding.UTF8.GetBytes(text), 0];

    public static byte[] Error(string code, string message) =>
        M('E', [(byte)'S'], S("ERROR"), [(byte)'V'], S("ERROR"), [(byte)'C'], S(code), [(byte)'M'], S(message), [(byte)'F'], S("fake.c"), [(byte)'L'], S("1"), [(byte)'R'], S("Fake"), [0]);

    private async Task ServeAsync(Stream stream)
    {
        var reader = new PgReader(stream);
        var startup = await reader.ReadStartupAsync(_stop.Token);
        if (startup is null) return;
        var (version, parameters) = PgWire.ParseStartup(startup);
        if (version == PgWire.CancelRequest) return;
        lock (this) Startups.Add(parameters);
        if (!await SignInAsync(stream, reader, parameters.First(p => p.Key == "user").Value)) return;
        await stream.WriteAsync(Cat(M('S', S("server_version"), S("18.1")), M('K', I32(42), I32(7)), M('Z', [(byte)'I'])));
        var inTransaction = false;
        string? parsed = null;
        List<string?> bound = [];
        var failed = false;
        while (await reader.ReadAsync(_stop.Token) is { } m)
        {
            switch ((char)m.Type)
            {
                case 'X':
                    Interlocked.Increment(ref Terminated);
                    return;
                case 'Q':
                    var sql = PgWire.ParsePassword(m.Body);
                    lock (this) Queries.Add(sql);
                    if (sql.StartsWith("BEGIN", StringComparison.Ordinal)) inTransaction = true;
                    if (sql is "COMMIT" or "ROLLBACK") inTransaction = false;
                    await stream.WriteAsync(Cat(M('C', S(sql.Split(' ')[0])), M('Z', [(byte)(inTransaction ? 'T' : 'I')])));
                    break;
                case 'P':
                    var at = Array.IndexOf(m.Body, (byte)0) + 1;
                    parsed = Encoding.UTF8.GetString(m.Body, at, Array.IndexOf(m.Body, (byte)0, at) - at);
                    lock (this) Queries.Add(parsed);
                    failed = parsed.Contains("nothing_here", StringComparison.Ordinal);
                    break;
                case 'B':
                    bound = Bind(m.Body);
                    lock (this) Parameters.Add(bound);
                    break;
                case 'D' or 'E':
                    break;
                case 'S':
                    if (parsed!.Contains("hold", StringComparison.Ordinal))
                    {
                        var now = Interlocked.Increment(ref _held);
                        lock (this) MostHeld = Math.Max(MostHeld, now);
                        await Release.Task;
                        Interlocked.Decrement(ref _held);
                    }
                    if (parsed.Contains("big", StringComparison.Ordinal) && Big is { } big)
                    {
                        await stream.WriteAsync(big);
                        break;
                    }
                    var answer = new List<byte>();
                    if (failed)
                    {
                        answer.AddRange(Error("42P01", "relation \"nothing_here\" does not exist"));
                        if (inTransaction) inTransaction = true;
                    }
                    else if (parsed!.StartsWith("SELECT", StringComparison.Ordinal))
                    {
                        answer.AddRange(M('1'));
                        answer.AddRange(M('2'));
                        answer.AddRange(M('T', I16(2), S("id"), I32(16385), I16(1), I32(23), I16(4), I32(-1), I16(0),
                            S("name"), I32(16385), I16(2), I32(25), I16(-1), I32(-1), I16(0)));
                        answer.AddRange(M('D', I16(2), I32(1), "1"u8.ToArray(), I32(6), "kettle"u8.ToArray()));
                        answer.AddRange(M('D', I16(2), I32(1), "2"u8.ToArray(), I32(-1)));
                        if (bound.Count > 0) answer.AddRange(M('D', I16(2), I32(1), "3"u8.ToArray(), I32(Encoding.UTF8.GetByteCount(bound[0] ?? "null")), Encoding.UTF8.GetBytes(bound[0] ?? "null")));
                        answer.AddRange(M('C', S($"SELECT {(bound.Count > 0 ? 3 : 2)}")));
                    }
                    else
                    {
                        answer.AddRange(M('1'));
                        answer.AddRange(M('2'));
                        answer.AddRange(M('n'));
                        answer.AddRange(M('C', S("INSERT 0 1")));
                    }
                    answer.AddRange(M('Z', [(byte)(failed && inTransaction ? 'E' : inTransaction ? 'T' : 'I')]));
                    await stream.WriteAsync(answer.ToArray());
                    break;
            }
        }
    }

    private static List<string?> Bind(byte[] body)
    {
        var at = Array.IndexOf(body, (byte)0) + 1;
        at = Array.IndexOf(body, (byte)0, at) + 1;
        var formats = BinaryPrimitives.ReadInt16BigEndian(body.AsSpan(at));
        at += 2 + formats * 2;
        var count = BinaryPrimitives.ReadInt16BigEndian(body.AsSpan(at));
        at += 2;
        var values = new List<string?>();
        for (var i = 0; i < count; i++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(at));
            at += 4;
            values.Add(length < 0 ? null : Encoding.UTF8.GetString(body, at, length));
            if (length > 0) at += length;
        }
        return values;
    }

    // The sign-in as Postgres runs it; a wrong password gets its 28P01.
    private async Task<bool> SignInAsync(Stream stream, PgReader reader, string user)
    {
        var refused = Error("28P01", $"password authentication failed for user \"{user}\"");
        switch (Auth)
        {
            case "cleartext":
            {
                await stream.WriteAsync(M('R', I32(3)));
                var ok = PgWire.ParsePassword((await reader.ReadAsync(_stop.Token))!.Body) == Password && user == User;
                await stream.WriteAsync(ok ? M('R', I32(0)) : refused);
                return ok;
            }
            case "md5":
            {
                byte[] salt = [1, 2, 3, 4];
                await stream.WriteAsync(M('R', I32(5), salt));
                var ok = PgWire.ParsePassword((await reader.ReadAsync(_stop.Token))!.Body) == PgWire.Md5Answer(User, Password, salt) && user == User;
                await stream.WriteAsync(ok ? M('R', I32(0)) : refused);
                return ok;
            }
            default:
            {
                await stream.WriteAsync(M('R', I32(10), S("SCRAM-SHA-256"), [0]));
                var initial = (await reader.ReadAsync(_stop.Token))!.Body;
                var at = Array.IndexOf(initial, (byte)0) + 1;
                var length = BinaryPrimitives.ReadInt32BigEndian(initial.AsSpan(at));
                var clientFirst = Encoding.UTF8.GetString(initial, at + 4, length);
                var clientFirstBare = clientFirst["n,,".Length..];
                var clientNonce = clientFirstBare.Split(',').First(p => p.StartsWith("r=", StringComparison.Ordinal))[2..];
                var salt = RandomNumberGenerator.GetBytes(16);
                var verifier = Scram.Parse(Scram.Verifier(Password, salt))!.Value;
                var serverFirst = $"r={clientNonce}srv{Convert.ToBase64String(RandomNumberGenerator.GetBytes(9))},s={Convert.ToBase64String(salt)},i={Scram.Iterations}";
                await stream.WriteAsync(M('R', I32(11), Encoding.UTF8.GetBytes(serverFirst)));
                var clientFinal = Encoding.UTF8.GetString((await reader.ReadAsync(_stop.Token))!.Body);
                var withoutProof = clientFinal[..clientFinal.IndexOf(",p=", StringComparison.Ordinal)];
                var proof = Convert.FromBase64String(clientFinal[(clientFinal.IndexOf(",p=", StringComparison.Ordinal) + 3)..]);
                var authMessage = Encoding.UTF8.GetBytes($"{clientFirstBare},{serverFirst},{withoutProof}");
                var signature = HMACSHA256.HashData(verifier.StoredKey, authMessage);
                var clientKey = proof.Select((b, i) => (byte)(b ^ signature[i])).ToArray();
                var ok = SHA256.HashData(clientKey).SequenceEqual(verifier.StoredKey) && withoutProof.StartsWith("c=biws,", StringComparison.Ordinal);
                if (!ok)
                {
                    await stream.WriteAsync(refused);
                    return false;
                }
                var serverSignature = Convert.ToBase64String(HMACSHA256.HashData(verifier.ServerKey, authMessage));
                await stream.WriteAsync(Cat(M('R', I32(12), Encoding.UTF8.GetBytes("v=" + serverSignature)), M('R', I32(0))));
                return true;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>Postgres's wire protocol as the stand-in reads and writes it.</summary>
public sealed class NeonWireTests
{
    private static KeyValuePair<string, string> P(string key, string value) => new(key, value);

    // A stream that hands its bytes out one at a time, as a slow network would.
    private sealed class Trickle(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    [Fact]
    public async Task Messages_come_whole_however_the_bytes_arrive_and_what_follows_stays_unread()
    {
        var startup = PgWire.Startup(PgWire.Protocol3, [P("user", "shop"), P("database", "shop"), P("application_name", "café")]);
        var password = PgWire.Password("p@ss wörd");
        var reader = new PgReader(new Trickle([.. startup, .. password, .. PgWire.Query("SELECT 1")]));

        var (version, parameters) = PgWire.ParseStartup((await reader.ReadStartupAsync(CancellationToken.None))!);
        Assert.Equal(PgWire.Protocol3, version);
        Assert.Equal([P("user", "shop"), P("database", "shop"), P("application_name", "café")], parameters);
        var p = (await reader.ReadAsync(CancellationToken.None))!;
        Assert.Equal(((byte)'p', "p@ss wörd"), (p.Type, PgWire.ParsePassword(p.Body)));
        Assert.Equal(password, p.Bytes());
        // Read one byte at a time, so only the query's first byte or so is ahead: a stream read whole keeps the rest.
        var whole = new PgReader(new MemoryStream([.. password, .. PgWire.Query("SELECT 1")]));
        await whole.ReadAsync(CancellationToken.None);
        Assert.Equal(PgWire.Query("SELECT 1"), whole.Unread.ToArray());
        Assert.Null(await new PgReader(new MemoryStream()).ReadAsync(CancellationToken.None));
        await Assert.ThrowsAsync<PgProtocolException>(async () => await new PgReader(new MemoryStream([(byte)'Q', 0, 0, 0, 40, 1])).ReadAsync(CancellationToken.None));
        await Assert.ThrowsAsync<PgProtocolException>(async () => await new PgReader(new MemoryStream([(byte)'Q', 0x7f, 0, 0, 0])).ReadAsync(CancellationToken.None));
    }

    [Fact]
    public void A_statement_goes_as_parse_bind_describe_execute_and_sync_in_text_with_nulls()
    {
        var bytes = PgWire.Extended("SELECT $1, $2", ["café", null]);
        var messages = new List<byte[]>();
        for (var at = 0; at < bytes.Length; at += 1 + BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 1)))
            messages.Add(bytes[at..(at + 1 + BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 1)))]);
        Assert.Equal("PBDES", string.Concat(messages.Select(m => (char)m[0])));
        // Bind: unnamed portal and statement, every parameter text (no format codes), "café" in UTF-8, then NULL (-1), every result text.
        byte[] bind = [(byte)'B', 0, 0, 0, 25, 0, 0, 0, 0, 0, 2, 0, 0, 0, 5, .. "café"u8.ToArray(), 0xff, 0xff, 0xff, 0xff, 0, 0];
        Assert.Equal(bind, messages[1]);
        // Describe the unnamed portal; execute it for every row.
        Assert.Equal(new byte[] { (byte)'D', 0, 0, 0, 6, (byte)'P', 0 }, messages[2]);
        Assert.Equal(new byte[] { (byte)'E', 0, 0, 0, 9, 0, 0, 0, 0, 0 }, messages[3]);
    }

    [Fact]
    public void Postgres_answers_are_read_field_by_field()
    {
        var error = PgWire.ParseError(FakePostgres.Error("42P01", "relation \"x\" does not exist").AsSpan(5).ToArray());
        Assert.Equal(("42P01", "relation \"x\" does not exist", "ERROR", "fake.c"), (error.Code, error.Message, error['S'], error['F']));
        Assert.Null(error['D']);
        Assert.Equal(("INSERT", (long?)1), NeonSql.Tag("INSERT 0 1"));
        Assert.Equal(("SELECT", (long?)2), NeonSql.Tag("SELECT 2"));
        Assert.Equal(("CREATE", (long?)null), NeonSql.Tag("CREATE TABLE"));
        Assert.Equal(("", (long?)null), NeonSql.Tag(null));
    }

    [Fact]
    public void An_md5_answer_is_postgres_own()
    {
        byte[] salt = [0xde, 0xad, 0xbe, 0xef];
        var inner = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes("secretshop")));
        var expected = "md5" + Convert.ToHexStringLower(MD5.HashData([.. Encoding.ASCII.GetBytes(inner), .. salt]));
        Assert.Equal(expected, PgWire.Md5Answer("shop", "secret", salt));
    }

    [Fact]
    public void Scram_refuses_a_server_that_doesnt_know_the_password_or_asks_for_too_much()
    {
        var client = new ScramClient("pw", "abc");
        Assert.Equal("n,,n=,r=abc", client.First());
        Assert.Throws<PgProtocolException>(() => client.Final("r=xyz,s=c2FsdA==,i=4096"));
        Assert.Throws<PgProtocolException>(() => client.Final($"r=abcdef,s=c2FsdA==,i={ScramClient.MaxIterations + 1}"));
        Assert.Throws<PgProtocolException>(() => client.Final("r=abcdef,s=not base64!,i=4096"));
        client.Final("r=abcdef,s=c2FsdA==,i=1");
        Assert.False(client.Verify("v=" + Convert.ToBase64String(new byte[32])));
        Assert.False(client.Verify("e=invalid-proof"));
    }

    [Theory]
    [InlineData("scram")]
    [InlineData("md5")]
    [InlineData("cleartext")]
    public async Task It_signs_in_however_postgres_asks_and_a_wrong_password_is_postgres_own_refusal(string auth)
    {
        await using var postgres = new FakePostgres { Auth = auth };
        foreach (var (password, ok) in new[] { (postgres.Password, true), ("wrong", false) })
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(postgres.Backend.Host, postgres.Backend.Port);
            var stream = tcp.GetStream();
            var signIn = await PgSignInFlow.RunAsync(stream, new PgReader(stream), PgWire.Protocol3, [P("user", "shop"), P("database", "shop")], password, CancellationToken.None);
            Assert.Equal(ok, signIn.Ok);
            if (ok) Assert.Equal(PgWire.AuthenticationOk(), signIn.Last.Bytes());
            else Assert.Equal(("28P01", "password authentication failed for user \"shop\""), (signIn.Error!.Code, signIn.Error.Message));
        }
    }
}

/// <summary>Neon's SQL over HTTP, answered from Postgres.</summary>
public sealed class NeonSqlTests
{
    private static KeyValuePair<string, string> P(string key, string value) => new(key, value);

    private static NeonLogin Login(FakePostgres postgres, string password, string extra = "")
    {
        var (login, problem) = NeonSql.Login($"postgresql://shop:{Uri.EscapeDataString(password)}@db.postgres.neon.gitberth.internal/shop?sslmode=require{extra}");
        Assert.Null(problem);
        return login!;
    }

    private static NeonOptions Options(params (string Name, string Value)[] headers)
    {
        var (options, problem) = NeonSql.Options(name => headers.FirstOrDefault(h => h.Name == name).Value);
        Assert.Null(problem);
        return options!;
    }

    private static JsonElement Json(NeonAnswer answer) => JsonDocument.Parse(answer.Json).RootElement;

    [Fact]
    public void The_request_is_read_as_neon_reads_it()
    {
        var (one, _, _) = NeonSql.Body("""{"query":"SELECT $1, $2, $3, $4, $5, $6","params":[null,"text",1.5,true,{"a":[1,"b"]},[1,"two \"q\"",null,[{"x":1}]]]}"""u8);
        var q = Assert.Single(one!.Queries);
        Assert.False(one.Batch);
        Assert.Equal([null, "text", "1.5", "true", """{"a":[1,"b"]}""", """{1,"two \"q\"",NULL,{"{\"x\":1}"}}"""], q.Parameters);
        var (batch, _, _) = NeonSql.Body("""{"queries":[{"query":"SELECT 1"},{"query":"SELECT $1","params":["x"],"arrayMode":false}]}"""u8);
        Assert.True(batch!.Batch);
        Assert.Equal([(bool?)null, false], batch.Queries.Select(x => x.ArrayMode));
        Assert.Equal("a statement needs its query, as a string", NeonSql.Body("""{"params":[]}"""u8).Problem);
        Assert.StartsWith("the request body isn't JSON", NeonSql.Body("{"u8).Problem);
        Assert.Equal("params isn't a list", NeonSql.Body("""{"query":"x","params":1}"""u8).Problem);

        Assert.Equal("BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY DEFERRABLE",
            NeonSql.Begin(Options(("Neon-Batch-Isolation-Level", "RepeatableRead"), ("Neon-Batch-Read-Only", "true"), ("Neon-Batch-Deferrable", "true"))));
        Assert.Equal("BEGIN", NeonSql.Begin(Options()));
        Assert.Equal("invalid isolation level", NeonSql.Options(n => n == "Neon-Batch-Isolation-Level" ? "Chaos" : null).Problem);
        Assert.True(Options(("Neon-Array-Mode", "true")).ArrayMode);

        var (login, _) = NeonSql.Login("postgres://sh%40p:p%3Aw%2Fd%20x@api.postgres.neon.gitberth.internal:5432?application_name=pkg%3Anpm%2F%40neondatabase%2Fserverless%401.2.2&options=-c%20search_path%3Dapp");
        Assert.Equal(("sh@p", "p:w/d x", "sh@p"), (login!.User, login.Password, login.Database));
        Assert.Equal([P("user", "sh@p"), P("database", "sh@p"), P("client_encoding", "UTF8"),
            P("application_name", "pkg:npm/@neondatabase/serverless@1.2.2"), P("options", "-c search_path=app")], login.Startup);
        Assert.Equal("missing Neon-Connection-String header", NeonSql.Login(null).Problem);
        Assert.StartsWith("the connection string has no password", NeonSql.Login("postgres://shop@db.x/shop").Problem);
        Assert.Equal("Neon-Connection-String isn't a postgres:// URL with a user", NeonSql.Login("mysql://u:p@h/d").Problem);
    }

    [Fact]
    public async Task A_query_is_answered_with_neons_fields_rows_command_and_count_signed_in_as_the_role()
    {
        await using var postgres = new FakePostgres();
        var (request, _, _) = NeonSql.Body("""{"query":"SELECT id, name FROM items WHERE note = $1","params":["ünï"]}"""u8);

        var answer = await NeonSql.RunAsync(postgres.Backend, Login(postgres, postgres.Password), request!, Options(("Neon-Array-Mode", "true")), CancellationToken.None);

        Assert.Equal(200, answer.Status);
        const string expected = """{"fields":[{"name":"id","dataTypeID":23,"tableID":16385,"columnID":1,"dataTypeSize":4,"dataTypeModifier":-1,"format":"text"},{"name":"name","dataTypeID":25,"tableID":16385,"columnID":2,"dataTypeSize":-1,"dataTypeModifier":-1,"format":"text"}],"rows":[["1","kettle"],["2",null],["3","ünï"]],"command":"SELECT","rowCount":3,"rowAsArray":true}""";
        Assert.Equal(expected, Encoding.UTF8.GetString(answer.Json));
        Assert.Equal(["ünï"], Assert.Single(postgres.Parameters));
        var startup = Assert.Single(postgres.Startups);
        Assert.Equal([P("user", "shop"), P("database", "shop"), P("client_encoding", "UTF8"), P("application_name", NeonSql.ApplicationName)], startup);
        await Eventually.UntilAsync(() => postgres.Terminated == 1, "the connection's goodbye");

        // Objects instead of arrays, when the request asks for none.
        var objects = await NeonSql.RunAsync(postgres.Backend, Login(postgres, postgres.Password), NeonSql.Body("""{"query":"SELECT id, name FROM items"}"""u8).Request!,
            Options(), CancellationToken.None);
        var rows = Json(objects).GetProperty("rows");
        Assert.Equal("kettle", rows[0].GetProperty("name").GetString());
        Assert.False(Json(objects).GetProperty("rowAsArray").GetBoolean());
    }

    [Fact]
    public async Task A_batch_runs_as_one_transaction_with_the_headers_isolation_and_says_so()
    {
        await using var postgres = new FakePostgres();
        var (request, _, _) = NeonSql.Body("""{"queries":[{"query":"SELECT id, name FROM items"},{"query":"INSERT INTO items (name) VALUES ($1)","params":["x"]}]}"""u8);
        var options = Options(("Neon-Array-Mode", "true"), ("Neon-Batch-Isolation-Level", "Serializable"), ("Neon-Batch-Read-Only", "false"));

        var answer = await NeonSql.RunAsync(postgres.Backend, Login(postgres, postgres.Password), request!, options, CancellationToken.None);

        Assert.Equal(200, answer.Status);
        Assert.Equal(["BEGIN ISOLATION LEVEL SERIALIZABLE", "SELECT id, name FROM items", "INSERT INTO items (name) VALUES ($1)", "COMMIT"], postgres.Queries);
        var results = Json(answer).GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal(("INSERT", 1), (results[1].GetProperty("command").GetString(), results[1].GetProperty("rowCount").GetInt32()));
        Assert.Equal(0, results[1].GetProperty("fields").GetArrayLength());
        Assert.Equal([new KeyValuePair<string, string>("Neon-Batch-Isolation-Level", "Serializable")], answer.Headers);
    }

    [Fact]
    public async Task Postgres_errors_and_refusals_are_a_400_in_neons_shape_and_a_failed_batch_never_commits()
    {
        await using var postgres = new FakePostgres();
        var bad = await NeonSql.RunAsync(postgres.Backend, Login(postgres, postgres.Password), NeonSql.Body("""{"query":"SELECT * FROM nothing_here"}"""u8).Request!,
            Options(), CancellationToken.None);
        Assert.Equal(400, bad.Status);
        var error = Json(bad);
        Assert.Equal(("relation \"nothing_here\" does not exist", "42P01", "ERROR", "fake.c", "1", "Fake"),
            (error.GetProperty("message").GetString(), error.GetProperty("code").GetString(), error.GetProperty("severity").GetString(),
                error.GetProperty("file").GetString(), error.GetProperty("line").GetString(), error.GetProperty("routine").GetString()));
        Assert.Equal(JsonValueKind.Null, error.GetProperty("detail").ValueKind);
        Assert.Equal(["message", "code", "detail", "hint", "position", "internalPosition", "internalQuery", "severity", "where", "table", "column", "schema",
            "dataType", "constraint", "file", "line", "routine"], error.EnumerateObject().Select(p => p.Name));

        var batch = NeonSql.Body("""{"queries":[{"query":"SELECT * FROM nothing_here"},{"query":"SELECT 1"}]}"""u8).Request!;
        var failed = await NeonSql.RunAsync(postgres.Backend, Login(postgres, postgres.Password), batch, Options(), CancellationToken.None);
        Assert.Equal(400, failed.Status);
        Assert.DoesNotContain("COMMIT", postgres.Queries);
        Assert.DoesNotContain("SELECT 1", postgres.Queries);

        var refused = await NeonSql.RunAsync(postgres.Backend, Login(postgres, "wrong"), batch, Options(), CancellationToken.None);
        Assert.Equal((400, "28P01"), (refused.Status, Json(refused).GetProperty("code").GetString()));

        // Postgres not there: the stand-in says so, and the driver reads it as a server error.
        var port = postgres.Backend.Port;
        await postgres.DisposeAsync();
        var away = await NeonSql.RunAsync(new NeonBackend("127.0.0.1", port), Login(postgres, "x"), batch, Options(), CancellationToken.None);
        Assert.Equal(500, away.Status);
        Assert.StartsWith("the stand-in couldn't reach Postgres at 127.0.0.1:", Json(away).GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal("""{"message":"x","code":"08006","detail":null,"hint":null,"position":null,"internalPosition":null,"internalQuery":null,"severity":null,"where":null,"table":null,"column":null,"schema":null,"dataType":null,"constraint":null,"file":null,"line":null,"routine":null}""",
            Encoding.UTF8.GetString(NeonAnswer.Failed(400, "x", "08006").Json));
    }

    [Fact]
    public void The_backend_is_read_from_its_variable()
    {
        Assert.Equal(new NeonBackend("postgres", 5432), NeonBackend.Parse("postgres:5432"));
        Assert.Equal(new NeonBackend("pg-main", 6432), NeonBackend.Parse("pg-main:6432"));
        Assert.Equal(new NeonBackend("postgres", 5432), NeonBackend.Parse("postgres"));
        Assert.Null(NeonBackend.Parse("postgres:99999"));
        Assert.Null(NeonBackend.Parse(" "));
        Assert.Equal("postgres:5432", new NeonBackend("postgres", 5432).ToString());
    }
}

/// <summary>What runs in the stand-in's container: a WebSocket and Postgres's own protocol, relayed to Postgres.</summary>
public sealed class NeonStandInServerTests : IDisposable
{
    private static KeyValuePair<string, string> P(string key, string value) => new(key, value);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-neonsrv-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NeonCertificates _certificates;

    public NeonStandInServerTests() => _certificates = new NeonCertificates(new GitberthOptions { DataDir = _dir });

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // Two ends of a TCP connection on 127.0.0.1.
    private static async Task<(TcpClient Client, TcpClient Server)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var accept = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var server = await accept;
        listener.Stop();
        return (client, server);
    }

    // Reads messages until ReadyForQuery: their types.
    private static async Task<string> UntilReadyAsync(PgReader reader)
    {
        var types = new StringBuilder();
        while (await reader.ReadAsync(CancellationToken.None) is { } m)
        {
            types.Append((char)m.Type);
            if (m.Type == (byte)'Z') break;
        }
        return types.ToString();
    }

    [Fact]
    public async Task Over_a_websocket_the_driver_pipelines_its_password_and_first_query_and_gets_postgres_answers()
    {
        await using var postgres = new FakePostgres();
        var (clientTcp, serverTcp) = await PairAsync();
        using (clientTcp)
        using (serverTcp)
        {
            using var serverSocket = WebSocket.CreateFromStream(serverTcp.GetStream(), new WebSocketCreationOptions { IsServer = true });
            using var clientSocket = WebSocket.CreateFromStream(clientTcp.GetStream(), new WebSocketCreationOptions { IsServer = false });
            var relay = NeonStandInServer.RelayWebSocketAsync(serverSocket, postgres.Backend, NullLogger.Instance, CancellationToken.None);
            await using var client = new NeonWebSocketStream(clientSocket);

            // As the driver sends them: the startup, the password and the first query at once, before it's asked.
            await client.WriteAsync(FakePostgres.Cat(PgWire.Startup(PgWire.Protocol3, [P("user", "shop"), P("database", "shop")]), PgWire.Password(postgres.Password),
                PgWire.Query("BEGIN")));
            var reader = new PgReader(client);
            var ask = (await reader.ReadAsync(CancellationToken.None))!;
            Assert.Equal(PgWire.AskCleartext(), ask.Bytes());
            // AuthenticationOk, what Postgres says after it, and its ReadyForQuery; then the first query's answer.
            Assert.Equal("RSKZ", await UntilReadyAsync(reader));
            Assert.Equal("CZ", await UntilReadyAsync(reader));
            await client.WriteAsync(PgWire.Extended("SELECT id, name FROM items", []));
            Assert.Equal("12TDDCZ", await UntilReadyAsync(reader));
            Assert.Equal(["BEGIN", "SELECT id, name FROM items"], postgres.Queries);
            Assert.Equal([P("user", "shop"), P("database", "shop")], Assert.Single(postgres.Startups));
            await client.WriteAsync(PgWire.Terminate());
            await relay.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task Over_a_websocket_a_wrong_password_gets_postgres_own_refusal()
    {
        await using var postgres = new FakePostgres();
        var (clientTcp, serverTcp) = await PairAsync();
        using (clientTcp)
        using (serverTcp)
        {
            using var serverSocket = WebSocket.CreateFromStream(serverTcp.GetStream(), new WebSocketCreationOptions { IsServer = true });
            using var clientSocket = WebSocket.CreateFromStream(clientTcp.GetStream(), new WebSocketCreationOptions { IsServer = false });
            var relay = NeonStandInServer.RelayWebSocketAsync(serverSocket, postgres.Backend, NullLogger.Instance, CancellationToken.None);
            await using var client = new NeonWebSocketStream(clientSocket);
            // A request for TLS inside the WebSocket gets no: the WebSocket's own TLS is the one.
            await client.WriteAsync(new byte[] { 0, 0, 0, 8, 0x04, 0xd2, 0x16, 0x2f });
            var no = new byte[1];
            Assert.Equal(1, await client.ReadAsync(no));
            Assert.Equal((byte)'N', no[0]);
            await client.WriteAsync(FakePostgres.Cat(PgWire.Startup(PgWire.Protocol3, [P("user", "shop"), P("database", "shop")]), PgWire.Password("wrong")));
            var reader = new PgReader(client);
            Assert.Equal((byte)'R', (await reader.ReadAsync(CancellationToken.None))!.Type);
            var refusal = (await reader.ReadAsync(CancellationToken.None))!;
            Assert.Equal(((byte)'E', "28P01"), (refusal.Type, PgWire.ParseError(refusal.Body).Code));
            await relay.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Null(await reader.ReadAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task On_5432_a_client_that_asks_for_tls_gets_the_stand_ins_certificate_and_signs_in_to_postgres_itself()
    {
        await using var postgres = new FakePostgres();
        var (certificatePem, keyPem, _) = _certificates.Issue(NeonStandIn.NamesOf("postgres"));
        using var certificate = NeonStandInServer.Certificate(certificatePem, keyPem);
        Assert.True(certificate.HasPrivateKey);
        var (clientTcp, serverTcp) = await PairAsync();
        using (clientTcp)
        using (serverTcp)
        {
            var relay = NeonStandInServer.RelayPostgresAsync(serverTcp.GetStream(), postgres.Backend, certificate, CancellationToken.None);
            var plain = clientTcp.GetStream();
            await plain.WriteAsync(new byte[] { 0, 0, 0, 8, 0x04, 0xd2, 0x16, 0x2f });
            var yes = new byte[1];
            await plain.ReadExactlyAsync(yes);
            Assert.Equal((byte)'S', yes[0]);
            // TLS checked against the CA alone, for the stand-in's own name (sslmode=verify-full).
            using var authority = X509Certificate2.CreateFromPem(_certificates.AuthorityPem());
            await using var tls = new SslStream(plain, false, (_, presented, _, _) =>
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(authority);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return presented is X509Certificate2 leaf && chain.Build(leaf) && leaf.MatchesHostname("db.postgres.neon.gitberth.internal");
            });
            await tls.AuthenticateAsClientAsync("db.postgres.neon.gitberth.internal");
            var reader = new PgReader(tls);
            var signIn = await PgSignInFlow.RunAsync(tls, reader, PgWire.Protocol3, [P("user", "shop"), P("database", "shop")], postgres.Password, CancellationToken.None);
            Assert.True(signIn.Ok);
            Assert.Equal("SKZ", await UntilReadyAsync(reader));
            await tls.WriteAsync(PgWire.Extended("SELECT id, name FROM items", []));
            Assert.Equal("12TDDCZ", await UntilReadyAsync(reader));
            await tls.WriteAsync(PgWire.Terminate());
            await relay.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}
