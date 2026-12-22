using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Gitberth.Databases;

/// <summary>
/// The KV stand-in itself: what runs in its container (Gitberth's own image, dotnet Gitberth.dll --kv-standin). It answers
/// Upstash's REST API, as @upstash/redis and @vercel/kv call it, in front of each app's own Redis on Gitberth's network:
/// <list type="bullet">
/// <item>a token in <c>Authorization: Bearer …</c> (or <c>?_token=</c>) picks the Redis, from the tokens file Gitberth
/// writes (<see cref="KvTokens"/>); a token it doesn't know is 401;</item>
/// <item><c>POST /</c> with a command as a JSON array, or the command in the path (<c>GET /get/key</c>, <c>POST /set/key</c>
/// with the value as the body, more arguments as query parameters); <c>POST /pipeline</c> and <c>POST /multi-exec</c> with
/// a JSON array of commands;</item>
/// <item>answers as Upstash gives them: <c>{"result": …}</c> (strings, integers, null, nested arrays), base64 strings when
/// the request says <c>Upstash-Encoding: base64</c>, <c>{"error": …}</c> with 400 for Redis's own errors;</item>
/// <item>a read-only token runs only commands Redis's own COMMAND table doesn't mark as writing (write, admin,
/// may_replicate, pubsub).</item>
/// </list>
/// Commands that would change the shared connection (AUTH, SELECT, MULTI…, SUBSCRIBE…, MONITOR) aren't taken; subscribe
/// and streaming aren't served. It keeps no password of its own: each Redis's is sealed in the file with its tokens.
/// </summary>
public static class KvStandInServer
{
    /// <summary>The argument that makes Gitberth.dll the stand-in.</summary>
    public const string Flag = "--kv-standin";

    /// <summary>The tokens file it reads (its folder is mounted read-only from Gitberth's data folder).</summary>
    public const string TokensVariable = "GITBERTH_KV_TOKENS";

    /// <summary>Where it listens (80 unless a test says otherwise).</summary>
    public const string PortVariable = "GITBERTH_KV_PORT";

    /// <summary>Where the tokens file is in its container.</summary>
    public const string TokensPath = "/kv/" + KvTokens.FileName;

    /// <summary>The most a request's body may hold: a value, or a pipeline of them.</summary>
    public const int MaxBody = 16 * 1024 * 1024;

    /// <summary>
    /// How many connections one address (an app's container) may hold open at once: more than its databases' turns
    /// (<see cref="KvState.AtOnce"/> running and <see cref="KvState.Waiting"/> waiting each) ever use.
    /// </summary>
    public const int PerAddress = 128;

    /// <summary>The stand-in's process: runs until it's stopped.</summary>
    public static async Task<int> RunAsync()
    {
        var path = Environment.GetEnvironmentVariable(TokensVariable) is { Length: > 0 } p ? p : TokensPath;
        var port = int.TryParse(Environment.GetEnvironmentVariable(PortVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : KvStandIn.Port;
        var (app, state) = Build(path, port);
        await using (state)
        {
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gitberth.KvStandIn");
            log.LogInformation("KV stand-in: Upstash's REST API on {Port}, tokens from {Path}", port, path);
            await app.RunAsync();
        }
        return 0;
    }

    /// <summary>
    /// The stand-in's server, not started: Kestrel on the port (HTTP/1.1), with the helpers' limits
    /// (<see cref="Security.AddressConnections.Limits"/>: short waits for headers and between requests, a connection count)
    /// and <see cref="PerAddress"/> connections at most from one address, answering every request with
    /// <see cref="HandleAsync"/>.
    /// </summary>
    internal static (WebApplication App, KvState State) Build(string tokensPath, int port, KvState? state = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Gitberth", LogLevel.Information);
        var connections = new Security.AddressConnections(PerAddress);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = MaxBody;
            Security.AddressConnections.Limits(k.Limits);
            // HTTP/1.1: without TLS, clients don't ask for HTTP/2 (and Kestrel would warn at every start).
            k.ListenAnyIP(port, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.Use(connections.Middleware);
            });
        });
        var app = builder.Build();
        state ??= new KvState(new KvTokenSource(tokensPath));
        app.Run(context => HandleAsync(context, state));
        return (app, state);
    }

    // ---- One request ----

    /// <summary>One request: its token, its command (or commands), Redis's answer as JSON.</summary>
    internal static async Task HandleAsync(HttpContext context, KvState state)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsPut(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            await AnswerAsync(context, 405, w => w.WriteString("error", "Method Not Allowed"));
            return;
        }
        var token = TokenOf(request);
        if (token is null || state.Tokens.Find(token) is not { } backend)
        {
            await AnswerAsync(context, 401, w => w.WriteString("error", "Unauthorized"));
            return;
        }
        var base64 = string.Equals(request.Headers["Upstash-Encoding"].ToString(), "base64", StringComparison.OrdinalIgnoreCase);
        var segments = Segments(context);
        context.Response.Headers["Upstash-Sync-Token"] = state.SyncToken();
        IDisposable? turn = null;
        // What it holds in memory, its body and its replies, from what every request in flight shares (KvState.AllBytes), and
        // from its database's share of that (KvState.PerDatabase).
        var database = backend.Address;
        var budget = new RespBudget(MaxReplyBytes, MaxReplyItems, bytes => state.Hold(database, bytes));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // One database's requests (both its tokens') take so many turns at once, their bodies read only then, and each
            // has its time: one token holder never holds every connection or all the memory the stand-in has (the security
            // review of phase A, 2026-12-20).
            turn = await state.Turns.EnterAsync(backend.Address, ct);
            if (turn is null)
            {
                await AnswerAsync(context, 429, w => w.WriteString("error",
                    $"ERR too many requests at once for this database ({KvState.AtOnce} running, {KvState.Waiting} waiting): try again in a moment"));
                return;
            }
            // From its turn on, the request has its time for all of it: its body read, its commands run and its answer written.
            // A body sent slowly, or an answer read slowly, never holds a turn or memory past it (the security review of
            // 2026-12-21).
            deadline.CancelAfter(state.Deadline);
            var run = deadline.Token;
            KvBody body;
            try
            {
                body = await ReadBodyAsync(context, budget, run);
            }
            catch (Exception ex) when (ex is TooBigException or Microsoft.AspNetCore.Http.BadHttpRequestException)
            {
                await AnswerAsync(context, 413, w => w.WriteString("error", $"ERR the request is bigger than {MaxBody / 1024 / 1024} MiB"));
                return;
            }
            if (segments.Count == 1 && segments[0] is "pipeline" or "multi-exec")
            {
                if (ParseCommands(body.Sequence) is not { } commands)
                {
                    await AnswerAsync(context, 400, w => w.WriteString("error", "ERR the body isn't a JSON array of commands"));
                    return;
                }
                if (segments[0] == "pipeline") await PipelineAsync(context, state, backend, commands, base64, budget, run);
                else await MultiExecAsync(context, state, backend, commands, base64, budget, run);
                return;
            }
            var command = segments.Count == 0 ? ParseCommand(body.Sequence) : PathCommand(segments, request.Query, body.ToArray());
            if (command is not { Count: > 0 })
            {
                await AnswerAsync(context, 400, w => w.WriteString("error", segments.Count == 0 ? "ERR the body isn't a JSON array with a command" : "ERR no command"));
                return;
            }
            var refused = await RefusalAsync(state, backend, command, run);
            var reply = refused is not null ? new RespError(refused) : await state.RunAsync(backend, [command], run, budget) is [var one] ? one : new RespError("ERR no reply");
            if (reply is RespError error) await AnswerAsync(context, 400, w => w.WriteString("error", error.Message));
            else await StreamAsync(context, run, async json =>
            {
                await json.TextAsync("{\"result\":");
                await json.ValueAsync(reply, base64, top: true);
                await json.TextAsync("}");
            });
        }
        catch (RespTooBigException)
        {
            await AnswerAsync(context, 400, w => w.WriteString("error", TooBig));
        }
        catch (RespBusyException)
        {
            await AnswerAsync(context, 503, w => w.WriteString("error", "ERR the stand-in holds as much as it may for other requests: try again in a moment"));
        }
        catch (RespException ex)
        {
            await AnswerAsync(context, 500, w => w.WriteString("error", ex.Message));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested && !context.Response.HasStarted)
        {
            var seconds = state.Deadline.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            await AnswerAsync(context, 504, w => w.WriteString("error", $"ERR the request didn't end within {seconds} seconds"));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Its answer was going out when its time ran out (a client that reads it slowly): the connection is cut, so the
            // client can tell the answer didn't end.
            context.Abort();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went.
        }
        finally
        {
            state.Free(database, budget.Held);
            turn?.Dispose();
        }
    }

    /// <summary>The most one request's replies may hold together: bytes of strings, and items of lists.</summary>
    public const long MaxReplyBytes = 16 * 1024 * 1024, MaxReplyItems = 100_000;

    /// <summary>What a request whose replies hold more than that is answered (400), Upstash-style.</summary>
    internal const string TooBig = "ERR the reply is bigger than the REST API passes on here (16 MiB, 100,000 items): ask for less at once";

    // Each command runs, in order, on one connection; a refused one is answered with its refusal and the others still run.
    private static async Task PipelineAsync(HttpContext context, KvState state, KvBackend backend, List<List<byte[]>> commands, bool base64, RespBudget budget, CancellationToken ct)
    {
        var refusals = new string?[commands.Count];
        for (var i = 0; i < commands.Count; i++) refusals[i] = commands[i].Count == 0 ? "ERR empty command" : await RefusalAsync(state, backend, commands[i], ct);
        var runs = commands.Where((_, i) => refusals[i] is null).ToList();
        var replies = runs.Count == 0 ? [] : await state.RunAsync(backend, runs, ct, budget);
        var all = new List<RespValue>(commands.Count);
        var next = 0;
        for (var i = 0; i < commands.Count; i++) all.Add(refusals[i] is { } refused ? new RespError(refused) : replies[next++]);
        await StreamAsync(context, ct, json => json.ResultsAsync(all, base64));
    }

    // MULTI, the commands, EXEC: all or none. A refused command, or one Redis won't queue, ends it with nothing run.
    private static async Task MultiExecAsync(HttpContext context, KvState state, KvBackend backend, List<List<byte[]>> commands, bool base64, RespBudget budget, CancellationToken ct)
    {
        foreach (var command in commands)
            if ((command.Count == 0 ? "ERR empty command" : await RefusalAsync(state, backend, command, ct)) is { } refused)
            {
                await AnswerAsync(context, 400, w => w.WriteString("error", refused));
                return;
            }
        var all = new List<IReadOnlyList<byte[]>> { new[] { RespConnection.Bytes("MULTI") } };
        all.AddRange(commands);
        all.Add([RespConnection.Bytes("EXEC")]);
        var replies = await state.RunAsync(backend, all, ct, budget);
        if (replies[^1] is RespError aborted)
        {
            // Why it was discarded: the first command Redis wouldn't queue says it best.
            var why = replies.Skip(1).Take(commands.Count).OfType<RespError>().FirstOrDefault()?.Message ?? aborted.Message;
            await AnswerAsync(context, 400, w => w.WriteString("error", why));
            return;
        }
        if (replies[^1] is not RespArray { Items: { } results })
        {
            await AnswerAsync(context, 400, w => w.WriteString("error", "EXECABORT the transaction was discarded"));
            return;
        }
        await StreamAsync(context, ct, json => json.ResultsAsync(results, base64));
    }

    // A 200 answer written as it's made (KvJson), never built whole in memory first, within the request's time (ct).
    private static async Task StreamAsync(HttpContext context, CancellationToken ct, Func<KvJson, ValueTask> write)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        var json = new KvJson(HttpMethods.IsHead(context.Request.Method) ? Stream.Null : context.Response.Body, ct);
        await write(json);
        await json.FlushAsync();
    }

    // ---- What a request asks ----

    /// <summary>Its token: <c>Authorization: Bearer …</c>, else <c>?_token=</c>.</summary>
    internal static string? TokenOf(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth[7..].Trim() is { Length: > 0 } bearer) return bearer;
        return request.Query["_token"].ToString() is { Length: > 0 } query ? query : null;
    }

    // The path's segments as sent (an encoded / stays inside its segment), each decoded; empty ones left out.
    private static List<string> Segments(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } target ? target : (context.Request.PathBase + context.Request.Path).ToString();
        var q = raw.IndexOf('?');
        if (q >= 0) raw = raw[..q];
        return raw.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
    }

    private sealed class TooBigException : Exception;

    /// <summary>
    /// The body, read in pieces of up to 64 KiB, each one taken (and held from what every request shares, through
    /// <paramref name="budget"/>) only as the body's bytes come for it: a body that says it's big and comes slowly holds what
    /// came, never what it said (the security review of 2026-12-21). A request that can't have a body reads none.
    /// </summary>
    internal static async Task<KvBody> ReadBodyAsync(HttpContext context, RespBudget budget, CancellationToken ct)
    {
        var request = context.Request;
        var body = new KvBody();
        if (request.ContentLength > MaxBody) throw new TooBigException();
        if (request.ContentLength == 0 || context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: false }) return body;
        while (true)
        {
            var left = request.ContentLength is long length ? length - body.Length : KvBody.Piece;
            if (left <= 0) return body;
            var size = (int)Math.Min(left, KvBody.Piece);
            budget.Hold(size);
            var piece = new byte[size];
            var used = 0;
            int read;
            while (used < size && (read = await request.Body.ReadAsync(piece.AsMemory(used), ct)) > 0) used += read;
            if (body.Length + used > MaxBody) throw new TooBigException();
            if (used > 0) body.Add(piece, used);
            // The piece wasn't filled: the body ended.
            if (used < size) return body;
        }
    }

    /// <summary>A command from a JSON array: strings as they are, numbers as they were written, true and false as words; null when it isn't one.</summary>
    internal static List<byte[]>? ParseCommand(ReadOnlySequence<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Command(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Commands from a JSON array of arrays; null when it isn't one.</summary>
    internal static List<List<byte[]>>? ParseCommands(ReadOnlySequence<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return null;
            var list = new List<List<byte[]>>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (Command(e) is not { } command) return null;
                list.Add(command);
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<byte[]>? Command(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array) return null;
        var args = new List<byte[]>();
        foreach (var a in e.EnumerateArray())
        {
            args.Add(a.ValueKind switch
            {
                JsonValueKind.String => Encoding.UTF8.GetBytes(a.GetString()!),
                JsonValueKind.Number => Encoding.UTF8.GetBytes(a.GetRawText()),
                JsonValueKind.True => "true"u8.ToArray(),
                JsonValueKind.False => "false"u8.ToArray(),
                _ => null!,
            });
            if (args[^1] is null) return null;
        }
        return args;
    }

    /// <summary>A command in the path (/set/key/value), the body after it when there's one (the value), then each query parameter but _token (?EX=100&amp;NX).</summary>
    internal static List<byte[]> PathCommand(IReadOnlyList<string> segments, IQueryCollection query, byte[] body)
    {
        var args = segments.Select(RespConnection.Bytes).ToList();
        if (body.Length > 0) args.Add(body);
        foreach (var (name, values) in query)
        {
            if (name == "_token") continue;
            args.Add(RespConnection.Bytes(name));
            foreach (var value in values.Where(v => v is { Length: > 0 })) args.Add(RespConnection.Bytes(value!));
        }
        return args;
    }

    // ---- What a token may run ----

    /// <summary>
    /// Commands no token runs here: they'd change the connection the stand-in shares between requests (its password, its
    /// database, a transaction outside /multi-exec, a subscription, its replies), or stream.
    /// </summary>
    internal static readonly HashSet<string> NotHere = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth", "hello", "select", "multi", "exec", "discard", "watch", "unwatch", "subscribe", "unsubscribe", "psubscribe", "punsubscribe",
        "ssubscribe", "sunsubscribe", "monitor", "sync", "psync", "replconf", "reset", "quit",
    };

    /// <summary>The flags that make a command one a read-only token can't run.</summary>
    internal static readonly string[] WriteFlags = ["write", "admin", "may_replicate", "pubsub"];

    /// <summary>
    /// Commands that wait for something to happen (BLPOP, WAIT…), holding a connection of the stand-in's all the while, and
    /// with a read-only token too: no token runs them here, nor XREAD or XREADGROUP with BLOCK (the security review of phase A).
    /// </summary>
    internal static readonly HashSet<string> Blocking = new(StringComparer.OrdinalIgnoreCase)
    {
        "blpop", "brpop", "brpoplpush", "blmove", "blmpop", "bzpopmin", "bzpopmax", "bzmpop", "wait", "waitaof",
    };

    // XREAD's and XREADGROUP's BLOCK option, before STREAMS (XREADGROUP's own GROUP name consumer first).
    private static bool BlockOption(string name, IReadOnlyList<byte[]> command)
    {
        var from = name.Equals("xread", StringComparison.OrdinalIgnoreCase) ? 1 : name.Equals("xreadgroup", StringComparison.OrdinalIgnoreCase) ? 4 : -1;
        if (from < 0) return false;
        foreach (var arg in command.Skip(from).Select(a => Encoding.UTF8.GetString(a)))
        {
            if (arg.Equals("streams", StringComparison.OrdinalIgnoreCase)) return false;
            if (arg.Equals("block", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Why this token can't run the command, as Redis would say it; null when it can.</summary>
    internal static async Task<string?> RefusalAsync(KvState state, KvBackend backend, IReadOnlyList<byte[]> command, CancellationToken ct)
    {
        var name = Encoding.UTF8.GetString(command[0]);
        var sub = command.Count > 1 ? Encoding.UTF8.GetString(command[1]) : null;
        if (NotHere.Contains(name) || name.Equals("client", StringComparison.OrdinalIgnoreCase) && sub?.Equals("reply", StringComparison.OrdinalIgnoreCase) == true)
            return $"ERR Command is not available: '{name}'";
        if (Blocking.Contains(name)) return $"ERR Command is not available: '{name}': blocking commands aren't, through the REST API";
        if (BlockOption(name, command)) return $"ERR BLOCK is not available for '{name}': blocking commands aren't, through the REST API";
        if (!backend.ReadOnly) return null;
        var flags = await state.FlagsAsync(backend, ct);
        var key = name.ToLowerInvariant();
        var of = sub is not null && flags.TryGetValue(key + "|" + sub.ToLowerInvariant(), out var subFlags) ? subFlags : flags.GetValueOrDefault(key);
        return of is not null && WriteFlags.Any(of.Contains)
            ? $"NOPERM this token only reads: it can't run '{name}'"
            : null;
    }

    // ---- Answers ----

    private static Task AnswerAsync(HttpContext context, int status, Action<Utf8JsonWriter> fields) =>
        WriteJsonAsync(context, status, w =>
        {
            w.WriteStartObject();
            fields(w);
            w.WriteEndObject();
        });

    private static async Task WriteJsonAsync(HttpContext context, int status, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer)) write(w);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = buffer.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), context.RequestAborted);
    }
}

/// <summary>
/// The tokens file as the stand-in reads it: read again when it changes (looked at once a second at most, and at once for a
/// token it doesn't know, so a token Gitberth has just written works on the app's first request).
/// </summary>
public sealed class KvTokenSource(string path, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private Dictionary<string, KvTokens.Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KvBackend?> _opened = new(StringComparer.Ordinal);
    private (DateTime Written, long Length) _seen;
    private DateTimeOffset _looked = DateTimeOffset.MinValue;

    /// <summary>Where the token leads; null when the file has no entry it opens.</summary>
    public KvBackend? Find(string token)
    {
        Look(TimeSpan.FromSeconds(1));
        if (_opened.TryGetValue(token, out var known) && known is not null) return known;
        // Not known: the file may have just been written.
        Look(TimeSpan.FromMilliseconds(200));
        var backend = KvTokens.Open(_entries, token);
        // Only what opens is remembered: tokens that don't never fill the stand-in's memory.
        if (backend is not null) _opened[token] = backend;
        return backend;
    }

    // Reads the file again when it changed, at most this often.
    private void Look(TimeSpan every)
    {
        var now = _time.GetUtcNow();
        if (now - _looked < every) return;
        lock (_gate)
        {
            if (now - _looked < every) return;
            _looked = now;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    if (_entries.Count > 0) (_entries, _seen) = (new(StringComparer.Ordinal), default);
                    _opened.Clear();
                    return;
                }
                if ((info.LastWriteTimeUtc, info.Length) == _seen) return;
                _entries = KvTokens.Read(File.ReadAllBytes(path));
                _seen = (info.LastWriteTimeUtc, info.Length);
                _opened.Clear();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Halfway through a write, or unreadable for a moment: the next look reads it.
            }
        }
    }
}

/// <summary>
/// What the stand-in keeps between requests: its tokens, a few idle connections to each Redis (signed in), and each Redis's
/// COMMAND flags (read once), which say what a read-only token may run.
/// </summary>
public sealed class KvState(KvTokenSource tokens) : IAsyncDisposable
{
    /// <summary>How many idle connections to one Redis are kept for the next requests.</summary>
    internal const int IdlePerRedis = 16;

    /// <summary>How many requests for one Redis run at once (its two tokens together).</summary>
    public const int AtOnce = 8;

    /// <summary>How many more for one Redis wait their turn; past them, 429 at once.</summary>
    public const int Waiting = 64;

    /// <summary>How long a request's commands may take: past it, 504, and the connection isn't kept.</summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a request waits for its database's turn before it's answered 429.</summary>
    public static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(10);

    /// <summary>The turns each Redis's requests take (<see cref="AtOnce"/>, <see cref="Waiting"/>), by its address.</summary>
    internal Security.KeyedGate Turns { get; } = new(AtOnce, Waiting, TurnWait);

    /// <summary>
    /// The bytes every request in flight may hold together, their bodies and their replies' strings: one token holder's big
    /// requests (or a few apps' at once) never run the stand-in out of its memory (<see cref="KvStandIn.Memory"/>). Past
    /// it, a request is answered 503, and goes when asked again.
    /// </summary>
    public const long AllBytes = 96L * 1024 * 1024;

    /// <summary>
    /// The most of <see cref="AllBytes"/> one database's requests (both its tokens') hold at once: a request as big as the
    /// REST API takes (16 MiB) and more, but never so much that one database's holder leaves the others too little (the
    /// security review of 2026-12-21).
    /// </summary>
    public const long PerDatabase = 24L * 1024 * 1024;

    private readonly Lock _holding = new();
    private readonly Dictionary<string, long> _heldBy = new(StringComparer.Ordinal);
    private long _held;

    /// <summary>
    /// Takes bytes of <see cref="AllBytes"/> for a request of this database (its Redis's address); false when there aren't
    /// that many left, of all or of the database's share (<see cref="PerDatabase"/>).
    /// </summary>
    internal bool Hold(string database, long bytes)
    {
        lock (_holding)
        {
            var mine = _heldBy.GetValueOrDefault(database);
            if (_held + bytes > AllBytes || mine + bytes > PerDatabase) return false;
            _heldBy[database] = mine + bytes;
            _held += bytes;
            return true;
        }
    }

    /// <summary>Gives back what a request of this database held, once it's answered.</summary>
    internal void Free(string database, long bytes)
    {
        if (bytes <= 0) return;
        lock (_holding)
        {
            _held -= bytes;
            var left = _heldBy.GetValueOrDefault(database) - bytes;
            if (left > 0) _heldBy[database] = left;
            else _heldBy.Remove(database);
        }
    }

    /// <summary>The bytes the requests in flight hold.</summary>
    internal long Held
    {
        get
        {
            lock (_holding) return _held;
        }
    }

    /// <summary>The bytes one database's requests in flight hold.</summary>
    internal long HeldBy(string database)
    {
        lock (_holding) return _heldBy.GetValueOrDefault(database);
    }

    private readonly ConcurrentDictionary<string, ConcurrentBag<RespConnection>> _idle = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<Dictionary<string, HashSet<string>>>>> _flags = new(StringComparer.Ordinal);
    private long _sync;

    public KvTokenSource Tokens => tokens;

    /// <summary>The value of Upstash-Sync-Token on an answer: the client sends it back, as Upstash's read-your-writes asks.</summary>
    public string SyncToken() => Interlocked.Increment(ref _sync).ToString(CultureInfo.InvariantCulture);

    // Idle connections are kept per Redis and password: a password changed (a Redis made again) never reuses an old one.
    private static string PoolKey(KvBackend backend) => backend.Address + "\n" + backend.Password;

    /// <summary>
    /// The commands written in one go on one connection, and their replies, in order. A connection that was idle and turns out
    /// to be closed (its Redis restarted) is dropped and the commands go once more on a new one, unless a reply had come.
    /// </summary>
    /// <param name="budget">What the replies may hold together, all of the request's commands' (KvStandInServer.MaxReplyBytes and MaxReplyItems, by default).</param>
    public async Task<IReadOnlyList<RespValue>> RunAsync(KvBackend backend, IReadOnlyList<IReadOnlyList<byte[]>> commands, CancellationToken ct, RespBudget? budget = null)
    {
        budget ??= new RespBudget(KvStandInServer.MaxReplyBytes, KvStandInServer.MaxReplyItems);
        for (var attempt = 0; ; attempt++)
        {
            var (connection, reused) = await RentAsync(backend, ct);
            var replies = new List<RespValue>(commands.Count);
            try
            {
                await connection.WriteAsync(commands, ct);
                for (var i = 0; i < commands.Count; i++) replies.Add(await connection.ReadAsync(budget, ct));
                Return(backend, connection);
                return replies;
            }
            catch (RespException ex) when (ex is not (RespTooBigException or RespBusyException) && reused && replies.Count == 0 && attempt == 0 && !ct.IsCancellationRequested)
            {
                await connection.DisposeAsync();
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }

    private async Task<(RespConnection Connection, bool Reused)> RentAsync(KvBackend backend, CancellationToken ct)
    {
        if (_idle.TryGetValue(PoolKey(backend), out var bag))
            while (bag.TryTake(out var idle))
                if (!idle.Broken) return (idle, true);
        return (await RespConnection.OpenAsync(backend.Host, backend.Port, backend.Password, ct), false);
    }

    private void Return(KvBackend backend, RespConnection connection)
    {
        var bag = _idle.GetOrAdd(PoolKey(backend), _ => []);
        if (connection.Broken || bag.Count >= IdlePerRedis) _ = connection.DisposeAsync().AsTask();
        else bag.Add(connection);
    }

    /// <summary>Each command's flags as this Redis's COMMAND gives them (subcommands as "config|set"), read once per Redis.</summary>
    public async Task<Dictionary<string, HashSet<string>>> FlagsAsync(KvBackend backend, CancellationToken ct)
    {
        var lazy = _flags.GetOrAdd(backend.Address, _ => new Lazy<Task<Dictionary<string, HashSet<string>>>>(() => ReadFlagsAsync(backend)));
        try
        {
            return await lazy.Value.WaitAsync(ct);
        }
        catch (RespException)
        {
            // Not read this time (its Redis was down): the next request asks again.
            _flags.TryRemove(backend.Address, out _);
            throw;
        }
    }

    private async Task<Dictionary<string, HashSet<string>>> ReadFlagsAsync(KvBackend backend)
    {
        var replies = await RunAsync(backend, [[RespConnection.Bytes("COMMAND")]], CancellationToken.None);
        return CommandFlags(replies[0]);
    }

    /// <summary>COMMAND's reply as a table: each command's name (lower case) and its flags; Redis 7's subcommands as "name|sub".</summary>
    internal static Dictionary<string, HashSet<string>> CommandFlags(RespValue reply)
    {
        var table = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (reply is not RespArray { Items: { } commands }) throw new RespException("Redis's COMMAND didn't answer with its commands.");
        void Add(RespValue entry)
        {
            if (entry is not RespArray { Items: { Count: >= 3 } parts } || Text(parts[0]) is not { Length: > 0 } name) return;
            table[name.ToLowerInvariant()] = (parts[2] as RespArray)?.Items?.Select(Text).OfType<string>().Select(f => f.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal) ?? [];
            if (parts.Count >= 10 && parts[9] is RespArray { Items: { } subs })
                foreach (var sub in subs) Add(sub);
        }
        foreach (var command in commands) Add(command);
        return table;
    }

    private static string? Text(RespValue value) => value switch
    {
        RespSimple s => s.Text,
        RespBulk { Bytes: { } b } => Encoding.UTF8.GetString(b),
        _ => null,
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var bag in _idle.Values)
            while (bag.TryTake(out var connection))
                await connection.DisposeAsync();
    }
}

/// <summary>
/// A request's body as the KV stand-in read it (<see cref="KvStandInServer.ReadBodyAsync"/>): its pieces, in order, read
/// as JSON where they lie, and put together into one array only for a value sent as the body.
/// </summary>
internal sealed class KvBody
{
    /// <summary>The biggest piece a body is read in.</summary>
    internal const int Piece = 64 * 1024;

    private readonly List<ReadOnlyMemory<byte>> _pieces = [];

    /// <summary>How many bytes came.</summary>
    public long Length { get; private set; }

    /// <summary>A piece that came: the first <paramref name="count"/> bytes of it.</summary>
    public void Add(byte[] piece, int count)
    {
        _pieces.Add(piece.AsMemory(0, count));
        Length += count;
    }

    /// <summary>The body as one sequence of bytes, over its pieces.</summary>
    public ReadOnlySequence<byte> Sequence
    {
        get
        {
            if (_pieces.Count == 0) return ReadOnlySequence<byte>.Empty;
            if (_pieces.Count == 1) return new ReadOnlySequence<byte>(_pieces[0]);
            var first = new Segment(_pieces[0], null);
            var last = first;
            for (var i = 1; i < _pieces.Count; i++) last = new Segment(_pieces[i], last);
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }
    }

    /// <summary>The body in one array (a value sent as the body).</summary>
    public byte[] ToArray()
    {
        var all = new byte[Length];
        var at = 0;
        foreach (var piece in _pieces)
        {
            piece.Span.CopyTo(all.AsSpan(at));
            at += piece.Length;
        }
        return all;
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, Segment? previous)
        {
            Memory = memory;
            if (previous is null) return;
            RunningIndex = previous.RunningIndex + previous.Memory.Length;
            previous.Next = this;
        }
    }
}

/// <summary>
/// An answer's JSON written to the response as it's made, 64 KiB at a time, so a big value is never in memory twice over as
/// a whole JSON text built first would be (the security review of phase A, 2026-12-20). Values as Upstash writes them: a
/// status line as a string (with base64, every string is base64 but a top-level OK, which the client takes as it is), a bulk
/// string as a string (base64: its bytes), an integer as a number, nil as null, a list as an array of the same. A string's
/// quote, backslash and control characters are escaped, the rest goes as UTF-8, and bytes that aren't UTF-8 as U+FFFD.
/// </summary>
internal sealed class KvJson(Stream body, CancellationToken ct)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _used;

    /// <summary>Everything written so far, out to the response.</summary>
    public async ValueTask FlushAsync()
    {
        if (_used == 0) return;
        await body.WriteAsync(_buffer.AsMemory(0, _used), ct);
        _used = 0;
    }

    /// <summary>Some of the JSON's own text ({"result":, a comma…), as it is.</summary>
    public async ValueTask TextAsync(string ascii)
    {
        if (_buffer.Length - _used < ascii.Length) await FlushAsync();
        _used += Encoding.ASCII.GetBytes(ascii, _buffer.AsSpan(_used));
    }

    /// <summary>A pipeline's or a transaction's answers: an array of {"result": …} or {"error": …}.</summary>
    public async ValueTask ResultsAsync(IReadOnlyList<RespValue> values, bool base64)
    {
        await TextAsync("[");
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0) await TextAsync(",");
            if (values[i] is RespError error)
            {
                await TextAsync("{\"error\":");
                await StringAsync(Encoding.UTF8.GetBytes(error.Message), base64: false);
            }
            else
            {
                await TextAsync("{\"result\":");
                await ValueAsync(values[i], base64, top: true);
            }
            await TextAsync("}");
        }
        await TextAsync("]");
    }

    /// <summary>One reply, as Upstash writes it.</summary>
    public async ValueTask ValueAsync(RespValue value, bool base64, bool top = false)
    {
        switch (value)
        {
            case RespSimple s:
                await StringAsync(Encoding.UTF8.GetBytes(s.Text), base64 && !(top && s.Text == "OK"));
                break;
            case RespBulk { Bytes: null }:
            case RespArray { Items: null }:
                await TextAsync("null");
                break;
            case RespBulk b:
                await StringAsync(b.Bytes!, base64);
                break;
            case RespInteger i:
                await TextAsync(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case RespArray a:
                await TextAsync("[");
                for (var k = 0; k < a.Items!.Count; k++)
                {
                    if (k > 0) await TextAsync(",");
                    await ValueAsync(a.Items[k], base64);
                }
                await TextAsync("]");
                break;
            case RespError e:
                await StringAsync(Encoding.UTF8.GetBytes(e.Message), base64: false);
                break;
        }
    }

    // A JSON string of the bytes: base64 of them, or their text escaped; the buffer goes out whenever it's nearly full.
    private async ValueTask StringAsync(byte[] bytes, bool base64)
    {
        await TextAsync("\"");
        var at = 0;
        while (at < bytes.Length)
        {
            // Room for one more of the biggest piece either writes: four base64 characters, or one escaped character.
            if (_buffer.Length - _used < 16) await FlushAsync();
            at = base64 ? Base64Some(bytes, at) : EscapeSome(bytes, at);
        }
        await TextAsync("\"");
    }

    // As much of the bytes, from at, as fits in the buffer as base64 (whole groups of three but at the end); where it stopped.
    private int Base64Some(byte[] bytes, int at)
    {
        var take = Math.Min((_buffer.Length - _used) / 4 * 3, bytes.Length - at);
        var last = at + take == bytes.Length;
        if (!last) take -= take % 3;
        System.Buffers.Text.Base64.EncodeToUtf8(bytes.AsSpan(at, take), _buffer.AsSpan(_used), out var consumed, out var written, isFinalBlock: last);
        _used += written;
        return at + consumed;
    }

    // As much of the bytes, from at, as fits in the buffer as a JSON string's text; where it stopped.
    private int EscapeSome(byte[] bytes, int at)
    {
        var input = bytes.AsSpan();
        while (at < input.Length && _buffer.Length - _used >= 16)
        {
            var b = input[at];
            if (b is >= 0x20 and < 0x80 && b != '"' && b != '\\')
            {
                _buffer[_used++] = b;
                at++;
                continue;
            }
            var status = Rune.DecodeFromUtf8(input[at..], out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) rune = Rune.ReplacementChar;
            at += Math.Max(consumed, 1);
            var escape = rune.Value switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                < 0x20 => "\\u" + rune.Value.ToString("x4", CultureInfo.InvariantCulture),
                _ => null,
            };
            if (escape is not null) _used += Encoding.ASCII.GetBytes(escape, _buffer.AsSpan(_used));
            else _used += rune.EncodeToUtf8(_buffer.AsSpan(_used));
        }
        return at;
    }
}
