using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Redis of the test's own, in the test process: RESP2 over a socket on 127.0.0.1, with a password, the few commands the
/// KV stand-in's tests send (strings, a counter, a list, MULTI/EXEC, CONFIG), and COMMAND's flags as Redis 8 gives them.
/// </summary>
internal sealed class FakeRedis : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, byte[]> _strings = new();
    private readonly ConcurrentDictionary<string, List<byte[]>> _lists = new();
    private readonly Lock _gate = new();

    public string Password { get; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    /// <summary>Every command it ran, by name, in order (AUTH and COMMAND too).</summary>
    public ConcurrentQueue<string> Ran { get; } = new();
    public int Connections;
    /// <summary>How many DEBUG commands it's holding: it answers none of them until it's stopped (a command that never ends).</summary>
    public int Hanging;

    public FakeRedis(string password = "redis-pw")
    {
        Password = password;
        _listener.Start();
        _ = AcceptAsync();
    }

    public string? Get(string key) => _strings.TryGetValue(key, out var v) ? Encoding.UTF8.GetString(v) : null;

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
            Interlocked.Increment(ref Connections);
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new BufferedStream(stream);
        var authed = false;
        List<List<byte[]>>? queued = null;
        var dirty = false;
        try
        {
            while (await ReadCommandAsync(reader) is { } command)
            {
                var name = Encoding.UTF8.GetString(command[0]).ToLowerInvariant();
                Ran.Enqueue(name);
                string reply;
                if (name == "auth") reply = (authed = command.Count == 2 && Encoding.UTF8.GetString(command[1]) == Password) ? "+OK\r\n" : "-WRONGPASS invalid username-password pair\r\n";
                else if (!authed) reply = "-NOAUTH Authentication required.\r\n";
                else if (name == "multi") (queued, dirty, reply) = ([], false, "+OK\r\n");
                else if (name == "exec")
                {
                    if (queued is null) reply = "-ERR EXEC without MULTI\r\n";
                    else if (dirty) reply = "-EXECABORT Transaction discarded because of previous errors.\r\n";
                    else
                    {
                        var all = new StringBuilder("*" + queued.Count + "\r\n");
                        foreach (var q in queued) all.Append(Run(q));
                        reply = all.ToString();
                    }
                    queued = null;
                }
                else if (name == "debug")
                {
                    Interlocked.Increment(ref Hanging);
                    await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    reply = "+OK\r\n";
                }
                else if (queued is not null)
                {
                    if (Arity(name, command.Count) is { } wrong)
                    {
                        dirty = true;
                        reply = wrong;
                    }
                    else
                    {
                        queued.Add(command);
                        reply = "+QUEUED\r\n";
                    }
                }
                else reply = Run(command);
                var bytes = Encoding.UTF8.GetBytes(reply);
                await stream.WriteAsync(bytes);
            }
        }
        catch (Exception)
        {
            // The client went.
        }
    }

    private static string? Arity(string name, int count) => name switch
    {
        "get" or "incr" when count != 2 => $"-ERR wrong number of arguments for '{name}' command\r\n",
        "set" when count < 3 => "-ERR wrong number of arguments for 'set' command\r\n",
        "ping" or "echo" or "get" or "set" or "del" or "incr" or "lpush" or "rpush" or "lrange" or "command" or "config" or "eval" or "publish" => null,
        _ => $"-ERR unknown command '{name}', with args beginning with: \r\n",
    };

    private string Run(List<byte[]> c)
    {
        var name = Encoding.UTF8.GetString(c[0]).ToLowerInvariant();
        if (Arity(name, c.Count) is { } error) return error;
        string S(int i) => Encoding.UTF8.GetString(c[i]);
        static string Bulk(byte[]? b) => b is null ? "$-1\r\n" : $"${b.Length}\r\n{Encoding.UTF8.GetString(b)}\r\n";
        lock (_gate)
        {
            switch (name)
            {
                case "ping": return c.Count > 1 ? Bulk(c[1]) : "+PONG\r\n";
                case "echo": return Bulk(c[1]);
                case "get": return Bulk(_strings.TryGetValue(S(1), out var v) ? v : null);
                case "set":
                    if (c.Skip(3).Any(a => Encoding.UTF8.GetString(a).Equals("NX", StringComparison.OrdinalIgnoreCase)) && _strings.ContainsKey(S(1))) return "$-1\r\n";
                    _strings[S(1)] = c[2];
                    return "+OK\r\n";
                case "del":
                    return ":" + c.Skip(1).Count(k => _strings.TryRemove(Encoding.UTF8.GetString(k), out _) | _lists.TryRemove(Encoding.UTF8.GetString(k), out _)) + "\r\n";
                case "incr":
                    var n = (_strings.TryGetValue(S(1), out var old) ? long.Parse(Encoding.UTF8.GetString(old)) : 0) + 1;
                    _strings[S(1)] = Encoding.UTF8.GetBytes(n.ToString());
                    return ":" + n + "\r\n";
                case "lpush":
                    var list = _lists.GetOrAdd(S(1), _ => []);
                    foreach (var item in c.Skip(2)) list.Insert(0, item);
                    return ":" + list.Count + "\r\n";
                case "rpush":
                    var tail = _lists.GetOrAdd(S(1), _ => []);
                    tail.AddRange(c.Skip(2));
                    return ":" + tail.Count + "\r\n";
                case "lrange":
                    var items = _lists.TryGetValue(S(1), out var l) ? l : [];
                    return "*" + items.Count + "\r\n" + string.Concat(items.Select(Bulk));
                case "config":
                    return "*2\r\n$9\r\nmaxmemory\r\n$1\r\n0\r\n";
                case "publish":
                    return ":0\r\n";
                case "eval":
                    return "*2\r\n+OK\r\n:1\r\n";
                case "command":
                    return CommandTable;
                default:
                    return "-ERR unknown command\r\n";
            }
        }
    }

    // COMMAND as Redis 8 answers it, for the commands here: name, arity, flags, keys, ACL categories, tips, key specs, subcommands.
    private static string Entry(string name, int arity, string[] flags, string subs = "*0\r\n") =>
        $"*10\r\n${name.Length}\r\n{name}\r\n:{arity}\r\n*{flags.Length}\r\n{string.Concat(flags.Select(f => $"+{f}\r\n"))}:1\r\n:1\r\n:1\r\n*0\r\n*0\r\n*0\r\n{subs}";

    private static readonly string CommandTable = "*10\r\n"
        + Entry("get", 2, ["readonly", "fast"]) + Entry("set", -3, ["write", "denyoom"]) + Entry("del", -2, ["write"])
        + Entry("incr", 2, ["write", "denyoom", "fast"]) + Entry("lpush", -3, ["write", "denyoom", "fast"]) + Entry("lrange", 4, ["readonly"])
        + Entry("ping", -1, ["fast"]) + Entry("eval", -3, ["noscript", "stale", "skip_monitor", "may_replicate", "no_mandatory_keys", "movablekeys"])
        + Entry("publish", 3, ["pubsub", "loading", "stale", "fast", "may_replicate"])
        + Entry("config", -2, [], "*2\r\n" + Entry("config|get", -3, ["admin", "noscript", "loading", "stale"]) + Entry("config|set", -4, ["admin", "noscript", "loading", "stale"]));

    private static async Task<List<byte[]>?> ReadCommandAsync(Stream s)
    {
        var line = await LineAsync(s);
        if (line is null) return null;
        if (!line.StartsWith('*')) throw new InvalidDataException(line);
        var n = int.Parse(line[1..]);
        var args = new List<byte[]>();
        for (var i = 0; i < n; i++)
        {
            var len = int.Parse((await LineAsync(s))![1..]);
            var buf = new byte[len + 2];
            await s.ReadExactlyAsync(buf);
            args.Add(buf[..len]);
        }
        return args;
    }

    private static async Task<string?> LineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one) == 0) return null;
            if (one[0] == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
    }
}

/// <summary>Upstash's REST API as the KV stand-in answers it, in front of a Redis (the test's own), as @upstash/redis calls it.</summary>
public sealed class KvStandInServerTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-kv-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeRedis _redis = new();
    private readonly KvState _state;
    private const string Full = "gbkv_fulltoken";
    private const string ReadOnly = "gbkvro_readtoken";

    public KvStandInServerTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, KvTokens.FileName), KvTokens.Write(
        [
            (Full, new KvBackend("127.0.0.1", _redis.Port, _redis.Password, ReadOnly: false)),
            (ReadOnly, new KvBackend("127.0.0.1", _redis.Port, _redis.Password, ReadOnly: true)),
        ]));
        _state = new KvState(new KvTokenSource(Path.Combine(_dir, KvTokens.FileName)));
    }

    public async ValueTask DisposeAsync()
    {
        await _state.DisposeAsync();
        await _redis.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // One request as the client sends it: POST with a JSON body, its token as a Bearer, Upstash-Encoding: base64 when asked.
    private async Task<(int Status, JsonElement Json, DefaultHttpContext Context)> CallAsync(string path, string? body, string? token = Full, bool base64 = false,
        string method = "POST", string? query = null, KvState? state = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        if (token is not null) context.Request.Headers.Authorization = "Bearer " + token;
        if (base64) context.Request.Headers["Upstash-Encoding"] = "base64";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body ?? ""));
        context.Response.Body = new MemoryStream();
        await KvStandInServer.HandleAsync(context, state ?? _state);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, doc.RootElement.Clone(), context);
    }

    // ---- What one token holder can't do to every other app (the security review of phase A, 2026-12-20) ----

    [Fact]
    public async Task Blocking_commands_are_refused_a_read_only_token_too()
    {
        foreach (var command in new[]
        {
            """["XREAD","BLOCK","0","STREAMS","s","$"]""", """["xreadgroup","GROUP","g","c","block","10","STREAMS","s",">"]""",
            """["BLPOP","q","0"]""", """["WAIT","1","0"]""", """["BZPOPMIN","z","0"]""", """["BLMOVE","a","b","LEFT","RIGHT","0"]""",
        })
        {
            var (status, json, _) = await CallAsync("/", command, ReadOnly);
            Assert.Equal(400, status);
            Assert.EndsWith("blocking commands aren't, through the REST API", json.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.DoesNotContain(_redis.Ran, n => n is "xread" or "xreadgroup" or "blpop" or "wait" or "bzpopmin" or "blmove");
        // Without BLOCK, XREAD goes to Redis as it is.
        await CallAsync("/", """["XREAD","COUNT","1","STREAMS","s","0"]""", ReadOnly);
        Assert.Contains("xread", _redis.Ran);
    }

    [Fact]
    public async Task A_reply_bigger_than_the_rest_api_passes_on_is_an_error_not_the_stand_ins_memory()
    {
        var nine = new string('x', 9 * 1024 * 1024);
        Assert.Equal(200, (await CallAsync("/", $"[\"SET\",\"a\",\"{nine}\"]")).Status);
        Assert.Equal(200, (await CallAsync("/", $"[\"SET\",\"b\",\"{nine}\"]")).Status);
        Assert.Equal(200, (await CallAsync("/", """["GET","a"]""")).Status);
        // Both in one request are more than 16 MiB.
        const string TooBig = "ERR the reply is bigger than the REST API passes on here (16 MiB, 100,000 items): ask for less at once";
        var (status, json, _) = await CallAsync("/pipeline", """[["GET","a"],["GET","b"]]""");
        Assert.Equal((400, TooBig), (status, json.GetProperty("error").GetString()));
        // So is a reply of more items than that.
        Assert.Equal(200, (await CallAsync("/", "[\"RPUSH\",\"l\"" + string.Concat(Enumerable.Repeat(",\"i\"", 100_001)) + "]")).Status);
        (status, json, _) = await CallAsync("/", """["LRANGE","l",0,-1]""");
        Assert.Equal((400, TooBig), (status, json.GetProperty("error").GetString()));
        // And the stand-in answers the next one.
        Assert.Equal(200, (await CallAsync("/", """["GET","nothing"]""")).Status);
    }

    // A response body that remembers its biggest write.
    private sealed class Writes : MemoryStream
    {
        public int Biggest;

        public override void Write(byte[] buffer, int offset, int count)
        {
            Biggest = Math.Max(Biggest, count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Biggest = Math.Max(Biggest, buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Biggest = Math.Max(Biggest, count);
            return base.WriteAsync(buffer, offset, count, ct);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Biggest = Math.Max(Biggest, buffer.Length);
            return base.WriteAsync(buffer, ct);
        }
    }

    [Fact]
    public async Task A_big_answer_goes_out_as_it_is_written_never_whole_in_memory()
    {
        var nine = new string('é', 3 * 1024 * 1024) + "\"\\\n\u0001" + new string('x', 3 * 1024 * 1024);
        await CallAsync("/", JsonSerializer.Serialize(new[] { "SET", "a", nine }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        foreach (var base64 in new[] { false, true })
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/pipeline";
            context.Request.Headers.Authorization = "Bearer " + Full;
            if (base64) context.Request.Headers["Upstash-Encoding"] = "base64";
            context.Request.Body = new MemoryStream("""[["GET","a"],["PING"]]"""u8.ToArray());
            var body = new Writes();
            context.Response.Body = body;

            await KvStandInServer.HandleAsync(context, _state);

            Assert.Equal(200, context.Response.StatusCode);
            Assert.True(body.Biggest <= 256 * 1024, $"{body.Biggest} bytes in one write");
            using var doc = JsonDocument.Parse(body.ToArray());
            var result = doc.RootElement[0].GetProperty("result").GetString()!;
            Assert.Equal(nine, base64 ? Encoding.UTF8.GetString(Convert.FromBase64String(result)) : result);
        }
    }

    // Databases of their own, each its own Redis, with a token each, read by a stand-in of their own (state).
    private async Task<(KvState State, List<FakeRedis> Redises, List<string> Tokens)> DatabasesAsync(int count, TimeSpan? deadline = null)
    {
        var redises = Enumerable.Range(0, count).Select(_ => new FakeRedis()).ToList();
        var tokens = redises.Select((_, i) => $"gbkv_db{i}token").ToList();
        var file = Path.Combine(_dir, $"many-{count}-{KvTokens.FileName}");
        await File.WriteAllBytesAsync(file, KvTokens.Write(redises.Select((r, i) => (tokens[i], new KvBackend("127.0.0.1", r.Port, r.Password, ReadOnly: false))).ToList()));
        return (new KvState(new KvTokenSource(file)) { Deadline = deadline ?? TimeSpan.FromSeconds(30) }, redises, tokens);
    }

    // A request with a body (its size not said), as the client sends it; its status, and its error when it has one.
    private static async Task<(int Status, string? Error)> SendAsync(KvState state, string token, byte[] body, CancellationToken until = default)
    {
        var context = new DefaultHttpContext { RequestAborted = until };
        context.Request.Method = "POST";
        context.Request.Path = "/";
        context.Request.Headers.Authorization = "Bearer " + token;
        context.Request.Body = new MemoryStream(body, writable: false);
        context.Response.Body = new MemoryStream();
        try { await KvStandInServer.HandleAsync(context, state); }
        catch (OperationCanceledException) { }
        string? error = null;
        if (context.Response.Body.Length > 0)
        {
            context.Response.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(context.Response.Body);
            if (doc.RootElement.TryGetProperty("error", out var e)) error = e.GetString();
        }
        return (context.Response.StatusCode, error);
    }

    private const string Busy = "ERR the stand-in holds as much as it may for other requests: try again in a moment";

    [Fact]
    public async Task Big_requests_at_once_share_what_the_stand_in_may_hold_and_the_rest_ask_again()
    {
        // Big requests at once from several databases, each held for what it carried, past the stand-in's 256 MiB. One past
        // what every request may hold together is answered 503, and goes once the others are done.
        var (state, redises, tokens) = await DatabasesAsync(5);
        await using var _ = state;
        try
        {
            var value = new string('v', 11 * 1024 * 1024);
            var sleep = Encoding.UTF8.GetBytes($"[\"DEBUG\",\"SLEEP\",\"{value}\"]");
            // Four databases hold two of 11 MiB each, while their Redis works on them (each within its share): a fifth's won't fit.
            using var stop = new CancellationTokenSource();
            var held = Enumerable.Range(0, 8).Select(i => SendAsync(state, tokens[i / 2], sleep, stop.Token)).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (redises.Take(4).Sum(r => Volatile.Read(ref r.Hanging)) < 8 && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Assert.Equal(8, redises.Take(4).Sum(r => Volatile.Read(ref r.Hanging)));

            Assert.Equal((503, Busy), await SendAsync(state, tokens[4], Encoding.UTF8.GetBytes($"[\"SET\",\"big\",\"{value}\"]")).WaitAsync(TimeSpan.FromSeconds(5)));

            await stop.CancelAsync();
            await Task.WhenAll(held);
            // What they held is given back: a big one goes again.
            Assert.Equal(0, state.Held);
            Assert.Equal((200, null), await SendAsync(state, tokens[4], Encoding.UTF8.GetBytes($"[\"SET\",\"big\",\"{value}\"]")));
        }
        finally
        {
            foreach (var redis in redises) await redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task One_databases_requests_hold_their_share_of_what_every_request_may_and_the_others_go_on()
    {
        // A token holder's few big requests that never end held all 96 MiB, and every other app's request with a body got 503
        // (the security review of 2026-12-21). Now they hold their database's share, 24 MiB, and the other databases go on.
        var (state, redises, tokens) = await DatabasesAsync(2);
        await using var _ = state;
        try
        {
            var value = new string('v', 10 * 1024 * 1024);
            using var stop = new CancellationTokenSource();
            var held = Enumerable.Range(0, 2).Select(_ => SendAsync(state, tokens[0], Encoding.UTF8.GetBytes($"[\"DEBUG\",\"SLEEP\",\"{value}\"]"), stop.Token)).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref redises[0].Hanging) < 2 && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Assert.Equal(2, Volatile.Read(ref redises[0].Hanging));
            Assert.True(state.HeldBy($"127.0.0.1:{redises[0].Port}") <= KvState.PerDatabase);

            // A third as big from the same database is past its share; another database's goes.
            var set = Encoding.UTF8.GetBytes($"[\"SET\",\"big\",\"{value}\"]");
            Assert.Equal((503, Busy), await SendAsync(state, tokens[0], set).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal((200, null), await SendAsync(state, tokens[1], set).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(value, redises[1].Get("big"));

            await stop.CancelAsync();
            await Task.WhenAll(held);
            Assert.Equal(0, state.Held);
        }
        finally
        {
            foreach (var redis in redises) await redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_body_that_says_it_is_big_and_comes_slowly_holds_what_came_and_ends_in_the_requests_time()
    {
        // Six requests that said Content-Length: 16 MiB and sent their bodies at 250 bytes a second held all 96 MiB for hours:
        // the size said was held before a byte came, and the request's time began only once its body was in (the security
        // review of 2026-12-21). Now each piece is held as it comes, and the request's time covers its body.
        await using var quick = new KvState(new KvTokenSource(Path.Combine(_dir, KvTokens.FileName))) { Deadline = TimeSpan.FromMilliseconds(500) };
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("[\"SET\",\"slow\",\"" + new string('s', 1000)));
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/";
        context.Request.Headers.Authorization = "Bearer " + Full;
        context.Request.ContentLength = KvStandInServer.MaxBody;
        context.Request.Body = pipe.Reader.AsStream();
        context.Response.Body = new MemoryStream();
        var handled = KvStandInServer.HandleAsync(context, quick);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (quick.Held == 0 && !handled.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
        Assert.InRange(quick.Held, 1, KvBody.Piece);

        await handled.WaitAsync(TimeSpan.FromSeconds(5));
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal((504, "ERR the request didn't end within 0.5 seconds"), (context.Response.StatusCode, doc.RootElement.GetProperty("error").GetString()));
        Assert.Equal(0, quick.Held);
        Assert.Null(_redis.Get("slow"));
    }

    [Fact]
    public async Task A_body_read_in_pieces_is_the_body_that_came()
    {
        // A pipeline bigger than one piece, its size said or not, and a value sent as the body, come out as they went in.
        var value = string.Concat(Enumerable.Range(0, 150_000).Select(i => (char)('a' + i % 26)));
        foreach (var said in new[] { false, true })
        {
            var body = Encoding.UTF8.GetBytes($"[[\"SET\",\"p{said}\",\"{value}\"],[\"GET\",\"p{said}\"]]");
            Assert.True(body.Length > 2 * KvBody.Piece);
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/pipeline";
            context.Request.Headers.Authorization = "Bearer " + Full;
            if (said) context.Request.ContentLength = body.Length;
            context.Request.Body = new MemoryStream(body);
            context.Response.Body = new MemoryStream();
            await KvStandInServer.HandleAsync(context, _state);
            context.Response.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(context.Response.Body);
            Assert.Equal(value, doc.RootElement[1].GetProperty("result").GetString());
        }
        var (status, _, _) = await CallAsync("/set/raw", value + value + value + value + value);
        Assert.Equal(200, status);
        Assert.Equal(value + value + value + value + value, _redis.Get("raw"));
        Assert.Equal(0, _state.Held);
    }

    // A request that's held until the test lets it go (its client goes away then).
    private async Task HeldAsync(KvState state, CancellationToken stop)
    {
        var context = new DefaultHttpContext { RequestAborted = stop };
        context.Request.Method = "POST";
        context.Request.Path = "/";
        context.Request.Headers.Authorization = "Bearer " + Full;
        context.Request.Body = new MemoryStream("""["DEBUG","SLEEP","0"]"""u8.ToArray());
        context.Response.Body = new MemoryStream();
        try { await KvStandInServer.HandleAsync(context, state); }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task One_database_gets_so_many_requests_at_once_and_a_request_ends_in_its_time()
    {
        // A token holder held every connection of the stand-in with commands that never end, and other apps' calls hung.
        using var stop = new CancellationTokenSource();
        var held = Enumerable.Range(0, KvState.AtOnce + KvState.Waiting).Select(_ => HeldAsync(_state, stop.Token)).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _redis.Hanging) < KvState.AtOnce && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        Assert.Equal(KvState.AtOnce, Volatile.Read(ref _redis.Hanging));
        var next = CallAsync("/", """["GET","x"]""");
        var (status, json, _) = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((429, $"ERR too many requests at once for this database ({KvState.AtOnce} running, {KvState.Waiting} waiting): try again in a moment"),
            (status, json.GetProperty("error").GetString()));
        await stop.CancelAsync();
        await Task.WhenAll(held);

        // A command that doesn't end in its time is answered so.
        await using var quick = new KvState(new KvTokenSource(Path.Combine(_dir, KvTokens.FileName))) { Deadline = TimeSpan.FromMilliseconds(300) };
        var slow = CallAsync("/", """["DEBUG","SLEEP","0"]""", state: quick);
        (status, json, _) = await slow.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((504, "ERR the request didn't end within 0.3 seconds"), (status, json.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task A_command_as_a_json_array_runs_on_the_tokens_redis_and_answers_as_upstash_does()
    {
        var (status, json, context) = await CallAsync("/", """["SET","greeting","hello wörld"]""");
        Assert.Equal((200, "OK"), (status, json.GetProperty("result").GetString()));
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.False(string.IsNullOrEmpty(context.Response.Headers["Upstash-Sync-Token"]));
        Assert.Equal("hello wörld", _redis.Get("greeting"));

        (status, json, _) = await CallAsync("/", """["GET","greeting"]""");
        Assert.Equal((200, "hello wörld"), (status, json.GetProperty("result").GetString()));
        // Numbers go to Redis as they were written, and come back as numbers when Redis answers an integer.
        (_, json, _) = await CallAsync("/", """["SET","n",41]""");
        (_, json, _) = await CallAsync("/", """["INCR","n"]""");
        Assert.Equal(42, json.GetProperty("result").GetInt64());
        // Nil is null; a list is an array.
        (_, json, _) = await CallAsync("/", """["GET","nothing"]""");
        Assert.Equal(JsonValueKind.Null, json.GetProperty("result").ValueKind);
        await CallAsync("/", """["LPUSH","l","a","b"]""");
        (_, json, _) = await CallAsync("/", """["LRANGE","l",0,-1]""");
        Assert.Equal(["b", "a"], json.GetProperty("result").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task With_upstash_encoding_base64_every_string_is_base64_but_a_top_level_ok()
    {
        var (_, json, _) = await CallAsync("/", """["SET","k","välue"]""", base64: true);
        Assert.Equal("OK", json.GetProperty("result").GetString());
        (_, json, _) = await CallAsync("/", """["GET","k"]""", base64: true);
        Assert.Equal("välue", Encoding.UTF8.GetString(Convert.FromBase64String(json.GetProperty("result").GetString()!)));
        (_, json, _) = await CallAsync("/", """["PING"]""", base64: true);
        Assert.Equal(Convert.ToBase64String("PONG"u8.ToArray()), json.GetProperty("result").GetString());
        // In a list, even an OK is base64 (the client decodes every string of an array), and integers stay numbers.
        (_, json, _) = await CallAsync("/", """["EVAL","return 1",0]""", base64: true);
        var items = json.GetProperty("result").EnumerateArray().ToList();
        Assert.Equal((Convert.ToBase64String("OK"u8.ToArray()), 1L), (items[0].GetString(), items[1].GetInt64()));
    }

    [Fact]
    public async Task The_command_can_be_in_the_path_with_the_value_as_the_body_and_options_as_query_parameters()
    {
        var (status, json, _) = await CallAsync("/set/path%2Fkey", "the body's value", query: "?EX=100&NX");
        Assert.Equal((200, "OK"), (status, json.GetProperty("result").GetString()));
        Assert.Equal("the body's value", _redis.Get("path/key"));
        // NX: it's there already, so nothing's set.
        (_, json, _) = await CallAsync("/set/path%2Fkey/other", null, method: "GET", query: "?NX");
        Assert.Equal(JsonValueKind.Null, json.GetProperty("result").ValueKind);
        (_, json, _) = await CallAsync("/get/path%2Fkey", null, method: "GET");
        Assert.Equal("the body's value", json.GetProperty("result").GetString());
        // The token in the query instead of a header.
        (status, json, _) = await CallAsync("/get/path%2Fkey", null, token: null, method: "GET", query: "?_token=" + Full);
        Assert.Equal((200, "the body's value"), (status, json.GetProperty("result").GetString()));
    }

    [Fact]
    public async Task A_pipeline_answers_each_command_in_order_with_its_result_or_its_error_on_one_connection()
    {
        var before = _redis.Connections;
        var (status, json, _) = await CallAsync("/pipeline", """[["SET","a","1"],["INCR","a"],["GET","a","extra"],["GET","a"]]""");
        Assert.Equal(200, status);
        var answers = json.EnumerateArray().ToList();
        Assert.Equal("OK", answers[0].GetProperty("result").GetString());
        Assert.Equal(2, answers[1].GetProperty("result").GetInt64());
        Assert.StartsWith("ERR wrong number of arguments for 'get'", answers[2].GetProperty("error").GetString());
        Assert.Equal("2", answers[3].GetProperty("result").GetString());
        // Connections are kept for the next requests: this one and the next reuse the first.
        await CallAsync("/", """["GET","a"]""");
        Assert.Equal(1, _redis.Connections - before);
    }

    [Fact]
    public async Task Multi_exec_runs_all_or_nothing()
    {
        var (status, json, _) = await CallAsync("/multi-exec", """[["SET","t","1"],["INCR","t"],["GET","t"]]""", base64: true);
        Assert.Equal(200, status);
        var answers = json.EnumerateArray().ToList();
        Assert.Equal(("OK", 2L), (answers[0].GetProperty("result").GetString(), answers[1].GetProperty("result").GetInt64()));
        Assert.Equal("2", Encoding.UTF8.GetString(Convert.FromBase64String(answers[2].GetProperty("result").GetString()!)));
        Assert.Contains("multi", _redis.Ran);

        // A command Redis won't queue: nothing runs, and the answer says why.
        (status, json, _) = await CallAsync("/multi-exec", """[["SET","t","9"],["GET"]]""");
        Assert.Equal(400, status);
        Assert.StartsWith("ERR wrong number of arguments for 'get'", json.GetProperty("error").GetString());
        Assert.Equal("2", _redis.Get("t"));
    }

    [Fact]
    public async Task Redis_errors_are_400_with_its_words_and_bad_bodies_are_refused()
    {
        var (status, json, _) = await CallAsync("/", """["NOSUCH","x"]""");
        Assert.Equal(400, status);
        Assert.StartsWith("ERR unknown command 'nosuch'", json.GetProperty("error").GetString());
        (status, json, _) = await CallAsync("/", """{"not":"an array"}""");
        Assert.Equal((400, "ERR the body isn't a JSON array with a command"), (status, json.GetProperty("error").GetString()));
        (status, _, _) = await CallAsync("/pipeline", "[]");
        Assert.Equal(400, status);
        (status, json, _) = await CallAsync("/", "[]", method: "DELETE");
        Assert.Equal((405, "Method Not Allowed"), (status, json.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task A_token_it_doesnt_know_or_none_is_401_and_reaches_no_redis()
    {
        foreach (var token in new[] { "gbkv_wrong", null, Full + "x" })
        {
            var (status, json, _) = await CallAsync("/", """["GET","a"]""", token: token);
            Assert.Equal((401, "Unauthorized"), (status, json.GetProperty("error").GetString()));
        }
        Assert.Equal(0, _redis.Connections);
    }

    [Fact]
    public async Task The_read_only_token_runs_what_redis_marks_as_reading_and_refuses_what_writes()
    {
        await CallAsync("/", """["SET","r","1"]""");
        var (status, json, _) = await CallAsync("/", """["GET","r"]""", token: ReadOnly);
        Assert.Equal((200, "1"), (status, json.GetProperty("result").GetString()));
        foreach (var write in new[] { """["SET","r","2"]""", """["incr","r"]""", """["CONFIG","SET","maxmemory","1"]""", """["CONFIG","GET","maxmemory"]""", """["EVAL","return 1",0]""", """["PUBLISH","c","m"]""" })
        {
            (status, json, _) = await CallAsync("/", write, token: ReadOnly);
            Assert.Equal(400, status);
            Assert.StartsWith("NOPERM this token only reads", json.GetProperty("error").GetString());
        }
        Assert.Equal("1", _redis.Get("r"));
        // In a pipeline each write is refused on its own; a transaction with one is refused whole.
        (_, json, _) = await CallAsync("/pipeline", """[["GET","r"],["SET","r","3"],["PING"]]""", token: ReadOnly);
        var answers = json.EnumerateArray().ToList();
        Assert.Equal("1", answers[0].GetProperty("result").GetString());
        Assert.StartsWith("NOPERM", answers[1].GetProperty("error").GetString());
        Assert.Equal("PONG", answers[2].GetProperty("result").GetString());
        (status, _, _) = await CallAsync("/multi-exec", """[["GET","r"],["SET","r","3"]]""", token: ReadOnly);
        Assert.Equal(400, status);
        Assert.Equal("1", _redis.Get("r"));
        // COMMAND is read once.
        Assert.Single(_redis.Ran, c => c == "command");
    }

    [Theory]
    [InlineData("""["SUBSCRIBE","news"]""")]
    [InlineData("""["select","1"]""")]
    [InlineData("""["AUTH","x"]""")]
    [InlineData("""["MULTI"]""")]
    [InlineData("""["client","reply","off"]""")]
    public async Task Commands_that_would_change_the_shared_connection_arent_taken(string command)
    {
        var (status, json, _) = await CallAsync("/", command);
        Assert.Equal(400, status);
        Assert.StartsWith("ERR Command is not available", json.GetProperty("error").GetString());
    }

    private sealed class HeldTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_token_written_to_the_file_after_the_stand_in_started_works_on_its_first_request()
    {
        var time = new HeldTime();
        await using var state = new KvState(new KvTokenSource(Path.Combine(_dir, KvTokens.FileName), time));
        var (status, _, _) = await CallAsync("/", """["PING"]""", token: "gbkv_new", state: state);
        Assert.Equal(401, status);
        time.Now += TimeSpan.FromMilliseconds(250);
        File.WriteAllBytes(Path.Combine(_dir, KvTokens.FileName), KvTokens.Write([("gbkv_new", new KvBackend("127.0.0.1", _redis.Port, _redis.Password, false))]));
        (status, _, _) = await CallAsync("/", """["PING"]""", token: "gbkv_new", state: state);
        Assert.Equal(200, status);
        // The file has it alone now: the old tokens stop working.
        time.Now += TimeSpan.FromSeconds(2);
        (status, _, _) = await CallAsync("/", """["PING"]""", state: state);
        Assert.Equal(401, status);
    }

    [Fact]
    public void The_tokens_file_holds_no_token_and_no_password_and_only_a_token_opens_its_entry()
    {
        var bytes = KvTokens.Write([("gbkv_secret-token", new KvBackend("shop-redis", 6379, "the-redis-password", true))]);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("gbkv_secret-token", text);
        Assert.DoesNotContain("the-redis-password", text);
        var entries = KvTokens.Read(bytes);
        Assert.Equal(new KvBackend("shop-redis", 6379, "the-redis-password", true), KvTokens.Open(entries, "gbkv_secret-token"));
        Assert.Null(KvTokens.Open(entries, "gbkv_secret-tokeN"));
        Assert.Null(KvTokens.Open(entries, ""));
        Assert.Matches("^gbkv_[A-Za-z0-9]{44}$", KvTokens.NewToken(readOnly: false));
        Assert.Matches("^gbkvro_[A-Za-z0-9]{44}$", KvTokens.NewToken(readOnly: true));
    }

    [Fact]
    public void Commands_flags_are_read_from_redis_8s_command_table_with_its_subcommands()
    {
        var table = KvState.CommandFlags(new RespArray([
            new RespArray([new RespBulk("get"u8.ToArray()), new RespInteger(2), new RespArray([new RespSimple("readonly")])]),
            new RespArray([new RespBulk("config"u8.ToArray()), new RespInteger(-2), new RespArray([]), new RespInteger(0), new RespInteger(0), new RespInteger(0),
                new RespArray([]), new RespArray([]), new RespArray([]),
                new RespArray([new RespArray([new RespBulk("config|set"u8.ToArray()), new RespInteger(-4), new RespArray([new RespSimple("admin")])])])]),
        ]));
        Assert.Equal(["readonly"], table["get"]);
        Assert.Equal(["admin"], table["config|set"]);
        Assert.Throws<RespException>(() => KvState.CommandFlags(new RespError("ERR")));
    }
}

/// <summary>Making the KV stand-in, its tokens file, and the variables an app's Redis gives it.</summary>
public sealed class KvStandInServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-kvsvc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitberthOptions _options;
    private readonly Factory _db;
    private readonly StandInDocker _docker = new();
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly KvStandIn _standIn;
    private readonly int _shopId, _farId;

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public KvStandInServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new GitberthOptions { DataDir = _dir, OwnContainer = "gitberth" };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            var far = new AppDefinition { Name = "Far", Slug = "far", Owner = "acme", Repo = "far", EngineId = "pve" };
            db.Apps.AddRange(shop, far);
            db.SaveChanges();
            (_shopId, _farId) = (shop.Id, far.Id);
        }
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        _standIn = new KvStandIn(cli, _options, new SelfContainer(cli, _options, NullLogger<SelfContainer>.Instance) { DataHostDir = "/var/lib/gitberth-data" }, _protector,
            NullLogger<KvStandIn>.Instance, _db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<ManagedDatabase> AddRedisAsync(int appId, string name, string variable = "REDIS_URL")
    {
        await using var db = _db.CreateDbContext();
        var row = new ManagedDatabase
        {
            AppId = appId, Kind = DatabaseKind.Redis, Server = "gb-" + name, Name = name, Variable = variable, ProtectedPassword = _protector.Protect("pw-" + name),
        };
        db.ManagedDatabases.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    [Fact]
    public async Task An_apps_redis_gives_it_vercel_kvs_and_upstashs_variables_with_tokens_of_its_own_and_the_stand_in_is_made()
    {
        var row = await AddRedisAsync(_shopId, "shop-redis");
        var vars = await _standIn.VariablesAsync(row, "redis://:pw-shop-redis@shop-redis:6379", new HashSet<string> { "REDIS_URL" });

        Assert.Equal(KvStandIn.VariableNames, vars.Select(v => v.Key));
        var map = vars.ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(("http://kv.gitberth.internal", "http://kv.gitberth.internal"), (map["KV_REST_API_URL"], map["UPSTASH_REDIS_REST_URL"]));
        Assert.Equal(map["KV_REST_API_TOKEN"], map["UPSTASH_REDIS_REST_TOKEN"]);
        Assert.NotEqual(map["KV_REST_API_TOKEN"], map["KV_REST_API_READ_ONLY_TOKEN"]);
        Assert.Equal("redis://:pw-shop-redis@shop-redis:6379", map["KV_URL"]);
        // The address alone isn't a secret; the tokens and the URL are.
        Assert.Empty(vars.Single(v => v.Key == "KV_REST_API_URL").Secrets);
        Assert.Contains(map["KV_REST_API_TOKEN"], vars.Single(v => v.Key == "KV_REST_API_TOKEN").Secrets);
        Assert.Contains("pw-shop-redis", vars.Single(v => v.Key == "KV_URL").Secrets);

        // The same tokens every time; kept protected, never as they are.
        var again = (await _standIn.VariablesAsync(row, "redis://x", new HashSet<string>())).ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(map["KV_REST_API_TOKEN"], again["KV_REST_API_TOKEN"]);
        await using (var db = _db.CreateDbContext())
        {
            var kept = (await db.Settings.SingleAsync(s => s.Key == KvStandIn.TokenKey(row.Id))).Value;
            Assert.DoesNotContain(map["KV_REST_API_TOKEN"], kept);
        }
        // A name the app's databases use already is theirs.
        Assert.DoesNotContain(await _standIn.VariablesAsync(row, "redis://x", new HashSet<string> { "KV_URL" }), v => v.Key == "KV_URL");

        // The file opens the tokens to this Redis, read-only for the read-only one.
        var entries = KvTokens.Read(File.ReadAllBytes(Path.Combine(_dir, "kv", KvTokens.FileName)));
        Assert.Equal(new KvBackend("shop-redis", 6379, "pw-shop-redis", false), KvTokens.Open(entries, map["KV_REST_API_TOKEN"]));
        Assert.Equal(new KvBackend("shop-redis", 6379, "pw-shop-redis", true), KvTokens.Open(entries, map["KV_REST_API_READ_ONLY_TOKEN"]));

        // The stand-in: this docker run, Gitberth's own image, its tokens folder read-only.
        var (args, _) = Assert.Single(_docker.Runs);
        var made = _docker.Label("gitberth-kv", KvStandIn.MadeLabel);
        Assert.Equal(
        [
            "run", "-d", "--name", "gitberth-kv",
            "--label", "gitberth.helper=kv", "--label", $"gitberth.kv-image={StandInDocker.OwnImage}", "--label", "gitberth.kv-folder=/var/lib/gitberth-data/kv",
            "--label", $"gitberth.kv-made={made}",
            "--restart", "unless-stopped", "--pull", "never",
            "--network", "gitberth", "--network-alias", "kv.gitberth.internal",
            "--user", "65534:65534", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--sysctl", "net.ipv4.ip_unprivileged_port_start=0", "--memory", "256m", "--cpus", Docker.HelperCpus.Of(1), "--pids-limit", "256",
            "--tmpfs", "/tmp:size=16m", "--tmpfs", "/data:size=1m",
            "-v", "/var/lib/gitberth-data/kv:/kv:ro",
            "-e", "GITBERTH_KV_TOKENS=/kv/tokens.json",
            "-e", "ASPNETCORE_HTTP_PORTS=", "-e", "ASPNETCORE_URLS=", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0", "-e", "DOTNET_gcServer=0",
            "--log-opt", "max-size=10m", "--log-opt", "max-file=3",
            "--entrypoint", "dotnet", StandInDocker.OwnImage, "Gitberth.dll", "--kv-standin",
        ], args);
        Assert.DoesNotContain(args, a => a.Contains(map["KV_REST_API_TOKEN"], StringComparison.Ordinal) || a.Contains("pw-shop-redis", StringComparison.Ordinal));
        Assert.Equal(KvStandIn.What, HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = KvStandIn.HelperKind }));
    }

    [Fact]
    public async Task An_app_on_a_server_isnt_in_the_file_and_a_redis_forgotten_leaves_it_and_the_keeper_removes_the_stand_in_after_its_grace()
    {
        var shop = await AddRedisAsync(_shopId, "shop-redis");
        var far = await AddRedisAsync(_farId, "gb-far--redis");
        var shopVars = (await _standIn.VariablesAsync(shop, "redis://x", new HashSet<string>())).ToDictionary(v => v.Key, v => v.Value);
        var entries = KvTokens.Read(File.ReadAllBytes(Path.Combine(_dir, "kv", KvTokens.FileName)));
        Assert.Equal(2, entries.Count);

        await using (var db = _db.CreateDbContext())
            await db.ManagedDatabases.Where(d => d.Id == shop.Id).ExecuteDeleteAsync();
        await _standIn.ForgetAsync([shop.Id]);
        entries = KvTokens.Read(File.ReadAllBytes(Path.Combine(_dir, "kv", KvTokens.FileName)));
        Assert.Empty(entries);
        Assert.Null(KvTokens.Open(entries, shopVars["KV_REST_API_TOKEN"]));
        Assert.Equal(far.Name, far.Name);

        // Made just now: kept for its grace, then removed.
        await _standIn.TidyAsync();
        Assert.True(_docker.Containers.ContainsKey("gitberth-kv"));
        _docker.SetLabel("gitberth-kv", KvStandIn.MadeLabel, DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds().ToString());
        await _standIn.TidyAsync();
        Assert.False(_docker.Containers.ContainsKey("gitberth-kv"));
    }

    [Fact]
    public async Task A_deploy_gets_the_kv_variables_beside_its_redis_url_and_an_app_on_a_server_gets_its_redis_url_alone()
    {
        await AddRedisAsync(_shopId, "shop-redis");
        await AddRedisAsync(_farId, "gb-far--redis");
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: cli), new Services.SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance);
        var service = new DatabaseService(_db, TestEngines.Home(cli: cli), _protector, servers, _options, NullLogger<DatabaseService>.Instance, kv: _standIn);

        var values = await service.ValuesAsync(_shopId);
        Assert.Equal(["REDIS_URL", .. KvStandIn.VariableNames], values.Select(v => v.Key));
        Assert.Equal("redis://:pw-shop-redis@shop-redis:6379", values.Single(v => v.Key == "KV_URL").Value);
        Assert.Equal(values.Single(v => v.Key == "REDIS_URL").Value, values.Single(v => v.Key == "KV_URL").Value);
        Assert.Equal(["REDIS_URL"], (await service.ValuesAsync(_farId)).Select(v => v.Key));

        // What the Environment tab and the Databases section list for each.
        await using var db = _db.CreateDbContext();
        var rows = await db.ManagedDatabases.AsNoTracking().ToListAsync();
        Assert.Equal(["REDIS_URL", .. KvStandIn.VariableNames], DatabaseService.VariablesOf(rows[0], rows, onServer: false));
        Assert.Equal(["REDIS_URL"], DatabaseService.VariablesOf(rows[1], rows, onServer: true));
    }

    [Fact]
    public async Task A_container_called_gitberth_kv_that_isnt_the_stand_in_is_left_alone()
    {
        _docker.Containers["gitberth-kv"] = StandInDocker.Server("gitberth-kv");
        var row = await AddRedisAsync(_shopId, "shop-redis");
        await Assert.ThrowsAsync<KvStandInException>(() => _standIn.RefreshAsync());
        Assert.Empty(_docker.Runs);
        // The variables still come: the app gets them, and the stand-in is made once the name is free.
        Assert.Equal(6, (await _standIn.VariablesAsync(row, "redis://x", new HashSet<string>())).Count);
    }
}
