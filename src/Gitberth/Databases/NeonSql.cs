using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace Gitberth.Databases;

/// <summary>One statement of a /sql request: its text, its parameters as text (null for NULL), and its own array mode when it says.</summary>
internal sealed record NeonQuery(string Text, IReadOnlyList<string?> Parameters, bool? ArrayMode = null);

/// <summary>A /sql request: one statement, or a batch that runs as one transaction.</summary>
internal sealed record NeonRequest(IReadOnlyList<NeonQuery> Queries, bool Batch);

/// <summary>
/// What a /sql request's headers ask: rows as arrays (Neon-Array-Mode), and a batch's transaction (Neon-Batch-Isolation-Level,
/// Neon-Batch-Read-Only, Neon-Batch-Deferrable).
/// </summary>
internal sealed record NeonOptions(bool ArrayMode, string? Isolation, bool ReadOnly, bool Deferrable);

/// <summary>Who a /sql request signs in as, from its Neon-Connection-String: the database's own role and password.</summary>
internal sealed record NeonLogin(string User, string Password, string Database, IReadOnlyList<KeyValuePair<string, string>> Startup);

/// <summary>A /sql answer: its status, its JSON (as it was written, in chunks), and the headers that echo a batch's transaction.</summary>
internal sealed record NeonAnswer(int Status, NeonJsonBuffer Body, IReadOnlyList<KeyValuePair<string, string>> Headers)
{
    /// <summary>Its JSON in one array.</summary>
    public byte[] Json => Body.ToArray();

    public static NeonAnswer Failed(int status, string message, string code = "") => new(status, NeonJsonBuffer.Of(NeonSql.ErrorJson(PgError.Of(message, code), ownWords: true)), []);
}

/// <summary>
/// The Neon stand-in's POST /sql: Neon's SQL over HTTP (its proxy's sql_over_http, which the driver's neon() and its
/// transactions call), answered from a plain Postgres. The connection string in Neon-Connection-String says who signs in,
/// with their own password; each request gets a connection of its own (<see cref="NeonConnection"/>), signed in before its
/// body is read, then used and closed. Neon's own limits hold: 10 MiB in, 10 MiB out. A statement runs in
/// Postgres's extended protocol with its parameters as text and its rows in text, as Neon runs it; a batch runs as one
/// transaction (BEGIN with the headers' isolation level, read only and deferrable; COMMIT), and any error rolls it back.
/// The answer is Neon's: fields, rows (text, or null), command, rowCount and rowAsArray, or {results: […]} for a batch; an
/// error of Postgres's is a 400 with its fields under Neon's names. Rows are always text, as every version of the driver
/// asks (Neon-Raw-Text-Output: true).
/// </summary>
internal static class NeonSql
{
    /// <summary>The largest request body taken, as Neon's own limit.</summary>
    public const int MaxRequest = 10 * 1024 * 1024;

    /// <summary>The largest answer made, as Neon's own limit: past it, a 507.</summary>
    public const int MaxResponse = 10 * 1024 * 1024;

    /// <summary>The most JSON values a request may hold.</summary>
    public const int MaxValues = 200_000;

    public const string ConnectionStringHeader = "Neon-Connection-String";
    public const string ArrayModeHeader = "Neon-Array-Mode";
    public const string RawTextHeader = "Neon-Raw-Text-Output";
    public const string IsolationHeader = "Neon-Batch-Isolation-Level";
    public const string ReadOnlyHeader = "Neon-Batch-Read-Only";
    public const string DeferrableHeader = "Neon-Batch-Deferrable";

    /// <summary>What a connection says it is when its connection string names nothing (application_name).</summary>
    public const string ApplicationName = "gitberth-neon-standin";

    // ---- Reading the request ----

    /// <summary>The headers' options; null and why when the isolation level isn't one of Neon's four.</summary>
    public static (NeonOptions? Options, string? Problem) Options(Func<string, string?> header)
    {
        var isolation = header(IsolationHeader);
        string? sql = isolation switch
        {
            null => null,
            "Serializable" => "SERIALIZABLE",
            "RepeatableRead" => "REPEATABLE READ",
            "ReadCommitted" => "READ COMMITTED",
            "ReadUncommitted" => "READ UNCOMMITTED",
            _ => "",
        };
        if (sql == "") return (null, "invalid isolation level");
        return (new NeonOptions(header(ArrayModeHeader) == "true", sql, header(ReadOnlyHeader) == "true", header(DeferrableHeader) == "true"), null);
    }

    /// <summary>
    /// Who signs in, from the connection string: its user and password (unescaped), its database (the user's name when it
    /// names none, as libpq takes it), and what the connection starts with: those, UTF-8, its application_name (else the
    /// stand-in's own) and its options when it gives them. Null and why when it isn't a postgres:// URL with a user and a
    /// password.
    /// </summary>
    public static (NeonLogin? Login, string? Problem) Login(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return (null, $"missing {ConnectionStringHeader} header");
        if (DatabaseUrls.ParsePostgres(connectionString) is not { User: { Length: > 0 } user } url)
            return (null, $"{ConnectionStringHeader} isn't a postgres:// URL with a user");
        if (url.Password is not { Length: > 0 } password) return (null, "the connection string has no password: the stand-in signs in with the database's own role and password");
        var query = Query(url.Rest);
        var database = url.Database ?? user;
        var startup = new List<KeyValuePair<string, string>>
        {
            new("user", user), new("database", database), new("client_encoding", "UTF8"),
            new("application_name", query.GetValueOrDefault("application_name") is { Length: > 0 } app ? app : ApplicationName),
        };
        if (query.GetValueOrDefault("options") is { Length: > 0 } options) startup.Add(new("options", options));
        return (new NeonLogin(user, password, database, startup), null);
    }

    /// <summary>The body: {"query", "params", "arrayMode"} or {"queries": [ … ]}; null, why and its SQLSTATE when it's neither.</summary>
    public static (NeonRequest? Request, string? Problem, string Code) Body(byte[] json) => Body(json.AsMemory());

    /// <inheritdoc cref="Body(byte[])"/>
    public static (NeonRequest? Request, string? Problem, string Code) Body(ReadOnlySpan<byte> json) => Body(json.ToArray().AsMemory());

    /// <summary>
    /// The body: {"query", "params", "arrayMode"} or {"queries": [ … ]}; null, why and its SQLSTATE when it's neither. Its
    /// values are counted first, without making anything of them: past <see cref="MaxValues"/> it's refused before a document
    /// is built or a value made a string; a statement with more parameters than Postgres's protocol carries
    /// (<see cref="MaxParameters"/>) is refused too (54000, as Postgres's own limits are).
    /// </summary>
    public static (NeonRequest? Request, string? Problem, string Code) Body(ReadOnlyMemory<byte> json)
    {
        var values = 0;
        var reader = new Utf8JsonReader(json.Span, new JsonReaderOptions { MaxDepth = 256 });
        try
        {
            while (reader.Read())
                if (reader.TokenType is not (JsonTokenType.PropertyName or JsonTokenType.EndArray or JsonTokenType.EndObject or JsonTokenType.Comment)
                    && ++values > MaxValues)
                    return (null, TooManyValues, LimitCode);
        }
        catch (JsonException ex)
        {
            return (null, $"the request body isn't JSON ({ex.Message})", "");
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException ex)
        {
            return (null, $"the request body isn't JSON ({ex.Message})", "");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "the request body isn't a JSON object", "");
            if (root.TryGetProperty("queries", out var queries))
            {
                if (queries.ValueKind != JsonValueKind.Array) return (null, "queries isn't a list", "");
                var list = new List<NeonQuery>();
                foreach (var q in queries.EnumerateArray())
                {
                    var (one, problem, code) = Statement(q);
                    if (one is null) return (null, problem, code);
                    list.Add(one);
                }
                return (new NeonRequest(list, Batch: true), null, "");
            }
            var (single, why, what) = Statement(root);
            return single is null ? (null, why, what) : (new NeonRequest([single], Batch: false), null, "");
        }
    }

    /// <summary>The most parameters a statement takes: what Postgres's protocol carries (its count is two bytes).</summary>
    public const int MaxParameters = short.MaxValue;

    /// <summary>What a statement with more than <see cref="MaxParameters"/> gets.</summary>
    public const string TooManyParameters = "a statement takes 32767 parameters at most";

    /// <summary>What a request with more than <see cref="MaxValues"/> values gets.</summary>
    public static readonly string TooManyValues = $"the request has more than {MaxValues.ToString(CultureInfo.InvariantCulture)} values";

    // program_limit_exceeded: a limit of the stand-in's or of Postgres's protocol, said as Postgres says its own.
    private const string LimitCode = "54000";

    private static (NeonQuery? Query, string? Problem, string Code) Statement(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("query", out var text) || text.ValueKind != JsonValueKind.String)
            return (null, "a statement needs its query, as a string", "");
        var parameters = new List<string?>();
        if (e.TryGetProperty("params", out var ps))
        {
            if (ps.ValueKind != JsonValueKind.Array) return (null, "params isn't a list", "");
            if (ps.GetArrayLength() > MaxParameters) return (null, TooManyParameters, LimitCode);
            parameters.Capacity = ps.GetArrayLength();
            foreach (var p in ps.EnumerateArray()) parameters.Add(Text(p));
        }
        bool? arrayMode = e.TryGetProperty("arrayMode", out var am) && am.ValueKind is JsonValueKind.True or JsonValueKind.False ? am.GetBoolean() : null;
        return (new NeonQuery(text.GetString()!, parameters, arrayMode), null, "");
    }

    /// <summary>
    /// A parameter as Postgres takes it in text, as Neon's proxy turns JSON into it: null is NULL, a string is itself, a
    /// number, true, false or an object is its JSON, and a list is a Postgres array ({1,"two",NULL}).
    /// </summary>
    public static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => ArrayText(value),
        _ => value.GetRawText(),
    };

    // A list as a Postgres array: strings quoted and escaped as JSON writes them, objects as their JSON quoted, NULL for null.
    private static string? ArrayText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => JsonSerializer.Serialize(value.GetString(), Quoting),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Object => JsonSerializer.Serialize(value.GetRawText(), Quoting),
        _ => "{" + string.Join(',', value.EnumerateArray().Select(v => ArrayText(v) ?? "NULL")) + "}",
    };

    // A string quoted as JSON with only quotes and backslashes escaped (never as \u codes): what an array literal reads.
    private static readonly JsonSerializerOptions Quoting = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The answers' JSON as Neon writes it: text as it is (UTF-8), only what JSON itself needs escaped.
    private static readonly JsonWriterOptions Writing = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A URL's query (?a=1&amp;b=2) as names and their unescaped values; the first of a name wins.</summary>
    public static Dictionary<string, string> Query(string rest)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = rest.IndexOf('?', StringComparison.Ordinal);
        if (start < 0) return found;
        var end = rest.IndexOf('#', StringComparison.Ordinal);
        var text = end > start ? rest[(start + 1)..end] : rest[(start + 1)..];
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString((at < 0 ? pair : pair[..at]).Replace('+', ' '));
            var value = at < 0 ? "" : Uri.UnescapeDataString(pair[(at + 1)..].Replace('+', ' '));
            found.TryAdd(name, value);
        }
        return found;
    }

    /// <summary>The batch's BEGIN, with the transaction the headers ask for.</summary>
    public static string Begin(NeonOptions options) =>
        "BEGIN" + (options.Isolation is { } level ? " ISOLATION LEVEL " + level : "") + (options.ReadOnly ? " READ ONLY" : "") + (options.Deferrable ? " DEFERRABLE" : "");

    // ---- Running it ----

    /// <summary>
    /// Runs the request on a new connection to <paramref name="backend"/>, signed in as <paramref name="login"/>: Neon's
    /// answer, or Postgres's refusal (a 400 with its fields), or a 500 when Postgres couldn't be reached.
    /// </summary>
    public static async Task<NeonAnswer> RunAsync(NeonBackend backend, NeonLogin login, NeonRequest request, NeonOptions options, CancellationToken ct)
    {
        var (connection, refused) = await NeonConnection.OpenAsync(backend, login, ct);
        if (connection is null) return refused!;
        await using (connection)
            return await RunAsync(connection, request, options, ct);
    }

    /// <summary>
    /// Runs the request on a connection already signed in: each statement's answer is written as Postgres sends it, a value's
    /// bytes straight into the answer (<see cref="NeonJsonWriter"/>: never a string for each value, never a buffer bigger than
    /// a chunk), and stops once the answer passes <see cref="MaxResponse"/>: what it held goes at once, the rest is read past,
    /// and the answer is Neon's 507. A batch runs as one transaction; an error, or an answer too large, leaves it uncommitted,
    /// and the connection's end rolls it back.
    /// </summary>
    public static async Task<NeonAnswer> RunAsync(NeonConnection connection, NeonRequest request, NeonOptions options, CancellationToken ct)
    {
        var buffer = new NeonJsonBuffer();
        var json = new NeonJsonWriter(buffer, MaxResponse);
        if (request.Batch)
        {
            if (await SimpleAsync(connection, Begin(options), ct) is { } begin) return Refused(begin);
            json.Raw("{\"results\":["u8);
        }
        for (var i = 0; i < request.Queries.Count; i++)
        {
            if (i > 0) json.Raw(","u8);
            var q = request.Queries[i];
            var (error, tooLarge) = await StatementAsync(connection, q, q.ArrayMode ?? options.ArrayMode, json, ct);
            if (error is not null) return Refused(error);
            if (tooLarge) return TooLarge();
        }
        if (request.Batch)
        {
            if (await SimpleAsync(connection, "COMMIT", ct) is { } commit) return Refused(commit);
            json.Raw("]}"u8);
        }
        var headers = new List<KeyValuePair<string, string>>();
        if (request.Batch)
        {
            if (options.ReadOnly) headers.Add(new(ReadOnlyHeader, "true"));
            if (options.Deferrable) headers.Add(new(DeferrableHeader, "true"));
            if (options.Isolation is { } level) headers.Add(new(IsolationHeader, IsolationHeaderValue(level)));
        }
        return new NeonAnswer(200, buffer, headers);
    }

    private static NeonAnswer Refused(PgError error) => new(400, NeonJsonBuffer.Of(ErrorJson(error)), []);

    private static NeonAnswer TooLarge() => NeonAnswer.Failed(507, $"response is too large (max is {MaxResponse.ToString(CultureInfo.InvariantCulture)} bytes)");

    private static string IsolationHeaderValue(string sql) => sql switch
    {
        "SERIALIZABLE" => "Serializable",
        "REPEATABLE READ" => "RepeatableRead",
        "READ COMMITTED" => "ReadCommitted",
        _ => "ReadUncommitted",
    };

    /// <summary>What follows AuthenticationOk, up to ReadyForQuery: the error that ends it instead, when one does.</summary>
    internal static async Task<PgError?> ReadyAsync(PgReader reader, CancellationToken ct)
    {
        PgError? error = null;
        while (await reader.ReadViewAsync(PgWire.MaxStartup, ct) is { } m)
        {
            if (m.Type == (byte)'E' && !m.Skipped) error ??= PgWire.ParseError(m.Body.Span);
            else if (m.Type == (byte)'Z') return error;
        }
        return error ?? PgError.Of("Postgres closed the connection after it signed in");
    }

    // A simple query (BEGIN, COMMIT): its error, or null.
    private static async Task<PgError?> SimpleAsync(NeonConnection connection, string sql, CancellationToken ct)
    {
        await connection.Stream.WriteAsync(PgWire.Query(sql), ct);
        PgError? error = null;
        while (await connection.Reader.ReadViewAsync(PgWire.MaxStartup, ct) is { } m)
        {
            if (m.Type == (byte)'E' && !m.Skipped) error ??= PgWire.ParseError(m.Body.Span);
            else if (m.Type == (byte)'Z') return error;
        }
        return error ?? PgError.Of($"Postgres closed the connection during {sql}");
    }

    /// <summary>
    /// One statement in the extended protocol, written into the answer as it comes, up to its ReadyForQuery: Postgres's error
    /// (the answer's then thrown away), or whether the answer passed its limit (what it held goes at once, and what Postgres
    /// still sends is read past without being kept: a DataRow longer than the limit is never read whole).
    /// </summary>
    internal static async Task<(PgError? Error, bool TooLarge)> StatementAsync(NeonConnection connection, NeonQuery query, bool arrayMode, NeonJsonWriter json,
        CancellationToken ct)
    {
        await connection.Stream.WriteAsync(PgWire.Extended(query.Text, query.Parameters), ct);
        byte[][] names = [];
        var started = false;
        var rows = 0;
        var tooLarge = false;
        string? tag = null;
        PgError? error = null;
        while (true)
        {
            var m = await connection.Reader.ReadViewAsync(MaxResponse, ct) ?? throw new PgProtocolException("Postgres closed the connection during a query");
            if (m.Skipped)
            {
                if (m.Type != (byte)'D') throw new PgProtocolException($"Postgres sent '{(char)m.Type}' of more than {MaxResponse.ToString(CultureInfo.InvariantCulture)} bytes");
                tooLarge = true;
                json.Drop();
                continue;
            }
            switch ((char)m.Type)
            {
                case 'T' when error is null && !tooLarge:
                    var fields = PgWire.ParseRowDescription(m.Body.Span);
                    names = fields.Select(f => NeonJsonWriter.Name(f.Name)).ToArray();
                    Begin(json, fields);
                    started = true;
                    break;
                case 'n' when error is null && !tooLarge:
                    Begin(json, []);
                    started = true;
                    break;
                case 'D' when error is null && !tooLarge:
                    if (!started)
                    {
                        Begin(json, []);
                        started = true;
                    }
                    if (rows++ > 0) json.Raw(","u8);
                    if (!Row(json, m.Body.Span, arrayMode, names))
                    {
                        tooLarge = true;
                        json.Drop();
                    }
                    break;
                case 'C':
                    tag = PgWire.ParseTag(m.Body.Span);
                    break;
                case 'E':
                    error ??= PgWire.ParseError(m.Body.Span);
                    break;
                case 'Z':
                    if (error is not null || tooLarge) return (error, tooLarge);
                    if (!started) Begin(json, []);
                    var (command, count) = Tag(tag);
                    json.Raw("],\"command\":"u8);
                    json.String(Encoding.UTF8.GetBytes(command));
                    json.Raw(",\"rowCount\":"u8);
                    if (count is long n) json.Number(n);
                    else json.Raw("null"u8);
                    json.Raw(arrayMode ? ",\"rowAsArray\":true}"u8 : ",\"rowAsArray\":false}"u8);
                    return (null, json.Over);
            }
        }
    }

    // A statement's answer up to its rows: {"fields": [ … ], "rows": [
    private static void Begin(NeonJsonWriter json, IReadOnlyList<PgField> fields)
    {
        json.Raw("{\"fields\":["u8);
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            json.Raw(i == 0 ? "{\"name\":"u8 : ",{\"name\":"u8);
            json.String(Encoding.UTF8.GetBytes(f.Name));
            json.Raw(",\"dataTypeID\":"u8);
            json.Number(f.TypeId);
            json.Raw(",\"tableID\":"u8);
            json.Number(f.TableId);
            json.Raw(",\"columnID\":"u8);
            json.Number(f.ColumnId);
            json.Raw(",\"dataTypeSize\":"u8);
            json.Number(f.TypeSize);
            json.Raw(",\"dataTypeModifier\":"u8);
            json.Number(f.TypeModifier);
            json.Raw(",\"format\":\"text\"}"u8);
        }
        json.Raw("],\"rows\":["u8);
    }

    // A DataRow, from its own bytes: each value as the text it is (UTF-8 straight through), or null; false once the answer
    // passed its limit.
    private static bool Row(NeonJsonWriter json, ReadOnlySpan<byte> body, bool arrayMode, byte[][] names)
    {
        var count = BinaryPrimitives.ReadInt16BigEndian(body);
        var at = 2;
        json.Raw(arrayMode ? "["u8 : "{"u8);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) json.Raw(","u8);
            if (!arrayMode)
            {
                json.Raw(i < names.Length ? names[i] : NeonJsonWriter.Name(i.ToString(CultureInfo.InvariantCulture)));
                json.Raw(":"u8);
            }
            var length = BinaryPrimitives.ReadInt32BigEndian(body[at..]);
            at += 4;
            if (length < 0)
            {
                json.Raw("null"u8);
                continue;
            }
            if (!json.String(body.Slice(at, length))) return false;
            at += length;
        }
        json.Raw(arrayMode ? "]"u8 : "}"u8);
        return !json.Over;
    }

    /// <summary>A command tag's command and its row count, as Neon reads them: "INSERT 0 1" is INSERT and 1, "CREATE TABLE" has none.</summary>
    public static (string Command, long? Count) Tag(string? tag)
    {
        var parts = (tag ?? "").Split(' ');
        var command = parts[0];
        var number = command == "INSERT" ? parts.ElementAtOrDefault(2) : parts.ElementAtOrDefault(1);
        return (command, long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null);
    }

    /// <summary>
    /// An error as Neon answers one: message, code and every field of Postgres's under Neon's name (null when Postgres
    /// didn't give it). An error of the stand-in's own (<paramref name="ownWords"/>) has its message and code only.
    /// </summary>
    public static byte[] ErrorJson(PgError error, bool ownWords = false)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, Writing))
        {
            w.WriteStartObject();
            w.WriteString("message", error.Message);
            w.WriteString("code", error.Code);
            foreach (var (name, field) in Fields)
            {
                var value = ownWords ? null : error[field];
                if (name == "severity" && !ownWords) value ??= error['V'];
                if (value is null) w.WriteNull(name);
                else w.WriteString(name, value);
            }
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }

    // Neon's names for ErrorResponse's fields, in its order.
    private static readonly (string Name, char Field)[] Fields =
    [
        ("detail", 'D'), ("hint", 'H'), ("position", 'P'), ("internalPosition", 'p'), ("internalQuery", 'q'), ("severity", 'S'),
        ("where", 'W'), ("table", 't'), ("column", 'c'), ("schema", 's'), ("dataType", 'd'), ("constraint", 'n'), ("file", 'F'),
        ("line", 'L'), ("routine", 'R'),
    ];

    /// <summary>The request's text, for a log line: never its parameters or the connection string.</summary>
    public static string Describe(NeonRequest request) =>
        request.Batch ? $"a batch of {request.Queries.Count.ToString(CultureInfo.InvariantCulture)}" : Shorten(request.Queries[0].Text);

    private static string Shorten(string text)
    {
        var one = string.Join(' ', text.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return one.Length > 80 ? one[..80] + "…" : one;
    }
}

/// <summary>
/// A connection to Postgres for one /sql request, signed in as the request's own role: made before the request's body is
/// read, so a client that can't sign in costs no more than a sign-in. Its end says goodbye (Terminate), and an open
/// transaction goes with it.
/// </summary>
internal sealed class NeonConnection : IAsyncDisposable
{
    private readonly TcpClient _tcp;

    private NeonConnection(TcpClient tcp)
    {
        _tcp = tcp;
        Stream = tcp.GetStream();
        Reader = new PgReader(Stream);
    }

    public Stream Stream { get; }

    public PgReader Reader { get; }

    /// <summary>
    /// A connection to <paramref name="backend"/>, signed in as <paramref name="login"/> and ready for a query; or the answer
    /// that says why not: Postgres's own refusal (a 400 with its fields), or a 500 when it can't be reached.
    /// </summary>
    public static async Task<(NeonConnection? Connection, NeonAnswer? Refused)> OpenAsync(NeonBackend backend, NeonLogin login, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(backend.Host, backend.Port, ct);
        }
        catch (SocketException ex)
        {
            tcp.Dispose();
            return (null, NeonAnswer.Failed(500, $"the stand-in couldn't reach Postgres at {backend} ({ex.Message})"));
        }
        var connection = new NeonConnection(tcp);
        try
        {
            var signIn = await PgSignInFlow.RunAsync(connection.Stream, connection.Reader, PgWire.Protocol3, login.Startup, login.Password, ct);
            var refused = !signIn.Ok ? signIn.Error : await NeonSql.ReadyAsync(connection.Reader, ct);
            if (refused is null) return (connection, null);
            await connection.DisposeAsync();
            return (null, new NeonAnswer(400, NeonJsonBuffer.Of(NeonSql.ErrorJson(refused)), []));
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.WriteAsync(PgWire.Terminate());
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
        _tcp.Dispose();
    }
}

/// <summary>
/// An answer's JSON written by hand into its buffer, Neon's shape and nothing else: a value's bytes go straight from
/// Postgres's DataRow into the answer, with only what JSON needs escaped (quotes, backslashes, control characters), a run at
/// a time, so a big value never asks for a big buffer and no string is made of it; and every write knows when the answer
/// passed its limit.
/// </summary>
internal sealed class NeonJsonWriter(NeonJsonBuffer buffer, long limit)
{
    private const int Run = 64 * 1024;

    // What JSON can't take as it is in a string.
    private static readonly SearchValues<byte> Escaped =
        SearchValues.Create([.. Enumerable.Range(0, 32).Select(b => (byte)b), (byte)'"', (byte)'\\']);

    // Each of those as JSON writes it.
    private static readonly byte[][] Escapes = [.. Enumerable.Range(0, 256).Select(b => Encoding.ASCII.GetBytes(b switch
    {
        '"' => "\\\"",
        '\\' => "\\\\",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\b' => "\\b",
        '\f' => "\\f",
        _ => "\\u" + b.ToString("x4", CultureInfo.InvariantCulture),
    }))];

    /// <summary>Whether the answer passed its limit.</summary>
    public bool Over => buffer.Length > limit;

    /// <summary>Its bytes as they are (JSON's own punctuation).</summary>
    public void Raw(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(buffer.GetSpan(bytes.Length));
        buffer.Advance(bytes.Length);
    }

    public void Number(long n)
    {
        Span<byte> digits = stackalloc byte[24];
        n.TryFormat(digits, out var written, default, CultureInfo.InvariantCulture);
        Raw(digits[..written]);
    }

    /// <summary>
    /// A JSON string of UTF-8 text, its bytes as they are but for what JSON escapes (text that isn't UTF-8 is written with its
    /// bad bytes replaced); false once the answer passed its limit, with the rest of it left out.
    /// </summary>
    public bool String(ReadOnlySpan<byte> utf8)
    {
        if (!Utf8.IsValid(utf8)) return String(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8)));
        Raw("\""u8);
        while (true)
        {
            var at = utf8.IndexOfAny(Escaped);
            var plain = at < 0 ? utf8 : utf8[..at];
            while (plain.Length > 0)
            {
                var take = Math.Min(plain.Length, Run);
                Raw(plain[..take]);
                plain = plain[take..];
                if (Over) return false;
            }
            if (at < 0) break;
            Raw(Escapes[utf8[at]]);
            if (Over) return false;
            utf8 = utf8[(at + 1)..];
        }
        Raw("\""u8);
        return !Over;
    }

    /// <summary>A column's name as an object's key: the JSON string, then nothing (the caller writes the colon).</summary>
    public static byte[] Name(string name)
    {
        var buffer = new NeonJsonBuffer();
        new NeonJsonWriter(buffer, long.MaxValue).String(Encoding.UTF8.GetBytes(name));
        return buffer.ToArray();
    }

    /// <summary>What the answer held goes: it won't be sent.</summary>
    public void Drop() => buffer.Drop();
}

/// <summary>
/// An answer's JSON as it's written: chunks of 64 KiB, so it grows without being copied, and goes out as it is. Dropped,
/// it lets go of what it held at once.
/// </summary>
internal sealed class NeonJsonBuffer : IBufferWriter<byte>
{
    private const int Chunk = 64 * 1024;
    private readonly List<(byte[] Bytes, int Used)> _full = [];
    private byte[] _current = [];
    private int _used;

    /// <summary>What's written so far.</summary>
    public long Length { get; private set; }

    /// <summary>A buffer holding these bytes.</summary>
    public static NeonJsonBuffer Of(byte[] json)
    {
        var buffer = new NeonJsonBuffer();
        json.CopyTo(buffer.GetSpan(json.Length));
        buffer.Advance(json.Length);
        return buffer;
    }

    public void Advance(int count)
    {
        _used += count;
        Length += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        var wanted = Math.Max(sizeHint, 1);
        if (_current.Length - _used < wanted)
        {
            if (_used > 0) _full.Add((_current, _used));
            _current = new byte[Math.Max(Chunk, wanted)];
            _used = 0;
        }
        return _current.AsMemory(_used);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    /// <summary>Everything written so far goes: the answer won't be sent.</summary>
    public void Drop()
    {
        _full.Clear();
        _current = [];
        _used = 0;
        Length = 0;
    }

    /// <summary>Writes it out, chunk by chunk.</summary>
    public async Task CopyToAsync(Stream stream, CancellationToken ct)
    {
        foreach (var (bytes, used) in _full) await stream.WriteAsync(bytes.AsMemory(0, used), ct);
        if (_used > 0) await stream.WriteAsync(_current.AsMemory(0, _used), ct);
    }

    /// <summary>It all in one array (for a test or a log).</summary>
    public byte[] ToArray()
    {
        var all = new byte[Length];
        var at = 0;
        foreach (var (bytes, used) in _full)
        {
            bytes.AsSpan(0, used).CopyTo(all.AsSpan(at));
            at += used;
        }
        _current.AsSpan(0, _used).CopyTo(all.AsSpan(at));
        return all;
    }
}

/// <summary>Where a stand-in's Postgres is: its server's name on Gitberth's network, and its port.</summary>
internal sealed record NeonBackend(string Host, int Port)
{
    public override string ToString() => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>host:port (GITBERTH_NEON_BACKEND); null when it isn't one.</summary>
    public static NeonBackend? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var at = text.LastIndexOf(':');
        if (at <= 0) return new NeonBackend(text.Trim(), 5432);
        return int.TryParse(text[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
            ? new NeonBackend(text[..at].Trim(), port)
            : null;
    }
}
