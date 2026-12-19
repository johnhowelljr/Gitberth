using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Logs;
using Gitberth.Notifications;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Logs where the other tests don't go: syslog over TCP and TLS to a server on this machine, each way a destination fails
/// (no answer, can't be reached, the wrong URL, slow down, a body that can't be read, a sender that breaks), the collector
/// when logs.db or Docker fail at each step, the trims that fail or are cut short as Gitberth stops, Docker's stream when it
/// isn't framed, a line that never ends, and the History's download by stream.
/// </summary>
public sealed class LogsLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-logs-left-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SettingsService _settings;
    private readonly MemoryDb _db;

    private sealed class MemoryDb(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public LogsLeftoversTests()
    {
        Directory.CreateDirectory(_dir);
        _connection.Open();
        _db = new MemoryDb(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var db = _db.CreateDbContext()) db.Database.EnsureCreated();
        _settings = new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider()));
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static readonly DateTime T0 = new(2026, 11, 28, 21, 31, 0, DateTimeKind.Utc);
    private static LogSource Web => new("app:web", "web", "gb-web");
    private static PendingLine Line(DateTime at, string text) => new(Web, "c1", at, LogStreamKind.Stdout, text);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // A client that hands the response over as soon as its headers come, as a factory may: its body is read later, by the sender.
    private sealed class Streaming(HttpMessageHandler handler) : HttpClient(handler, disposeHandler: false)
    {
        public override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            base.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private sealed class StreamingFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new Streaming(handler);
    }

    private LogShipper Shipper(Func<HttpRequestMessage, HttpResponseMessage> answer, LogSettings? settings = null, Notifier? notifier = null,
        Microsoft.Extensions.Logging.ILogger<LogShipper>? logger = null, bool streaming = false) =>
        new(settings ?? new LogSettings(_settings), streaming ? new StreamingFactory(new Handler(answer)) : new Factory(new Handler(answer)),
            logger ?? NullLogger<LogShipper>.Instance, notifier)
        {
            Gather = TimeSpan.FromMilliseconds(10), FirstWait = TimeSpan.FromMinutes(1),
        };

    // ---- Syslog over TCP and TLS ----

    [Fact]
    public async Task A_test_line_goes_to_a_syslog_server_over_tcp_framed_with_its_length()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var received = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream());
            var buffer = new char[4096];
            var n = await reader.ReadAsync(buffer);
            return new string(buffer, 0, n);
        });
        var shipper = Shipper(_ => throw new InvalidOperationException("no HTTP here"));

        var problem = await shipper.TestAsync(new LogDrain { Name = "NAS", Kind = DrainKind.Syslog, Host = "127.0.0.1", Port = port, Transport = SyslogTransport.Tcp });

        Assert.Null(problem);
        var text = await received.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Matches(@"^\d+ <30>1 \S+ \S+ gitberth gitberth stdout - Gitberth can reach this destination", text);
    }

    [Fact]
    public async Task A_syslog_server_that_isnt_there_or_wont_speak_tls_is_said_in_words()
    {
        // Nothing listens: the port of a listener that's gone.
        var gone = new TcpListener(IPAddress.Loopback, 0);
        gone.Start();
        var closedPort = ((IPEndPoint)gone.LocalEndpoint).Port;
        gone.Stop();
        var shipper = Shipper(_ => throw new InvalidOperationException("no HTTP here"));
        Assert.Equal($"The syslog server 127.0.0.1:{closedPort} couldn't be reached over TCP: nothing answers there.",
            await shipper.TestAsync(new LogDrain { Kind = DrainKind.Syslog, Host = "127.0.0.1", Port = closedPort, Transport = SyslogTransport.Tcp }));

        // A server that hangs up on the TLS handshake.
        using var rude = new TcpListener(IPAddress.Loopback, 0);
        rude.Start();
        var port = ((IPEndPoint)rude.LocalEndpoint).Port;
        var hangUp = Task.Run(async () =>
        {
            using var client = await rude.AcceptTcpClientAsync();
            client.Client.Close();
        });
        var problem = await shipper.TestAsync(new LogDrain { Kind = DrainKind.Syslog, Host = "127.0.0.1", Port = port, Transport = SyslogTransport.Tls });
        await hangUp;
        Assert.StartsWith($"The syslog server 127.0.0.1:{port} couldn't be reached over TLS: ", problem);
    }

    [Fact]
    public void Why_a_server_couldnt_be_reached_is_said_in_words()
    {
        Assert.Equal("its name isn't known (DNS).", DrainSender.Reason(new SocketException((int)SocketError.HostNotFound)));
        Assert.Equal("nothing answers there.", DrainSender.Reason(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal("it didn't answer in time.", DrainSender.Reason(new SocketException((int)SocketError.TimedOut)));
        Assert.Equal("it didn't answer in time.", DrainSender.Reason(new OperationCanceledException()));
        Assert.Equal("its TLS certificate isn't trusted.", DrainSender.Reason(new System.Security.Authentication.AuthenticationException("bad cert")));
        Assert.Equal("nothing answers there.", DrainSender.Reason(new IOException("reset", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Equal("The pipe broke.", DrainSender.Reason(new IOException("The pipe broke")));
    }

    // ---- HTTP destinations ----

    private sealed class Unreadable : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("the connection dropped");
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Each_way_a_url_fails_is_said_in_words()
    {
        var loki = new LogDrain { Name = "Grafana", Kind = DrainKind.Loki, Url = "https://logs.example/loki/api/v1/push" };
        async Task<string?> Answered(Func<HttpRequestMessage, HttpResponseMessage> answer, LogDrain? drain = null, bool streaming = false) =>
            await Shipper(answer, streaming: streaming).TestAsync(drain ?? loki);

        Assert.Equal("Grafana didn't answer in time.", await Answered(_ => throw new TaskCanceledException("timed out")));
        Assert.Equal("Grafana couldn't be reached: nothing answers there.",
            await Answered(_ => throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Equal("Grafana says the URL doesn't exist (404): check it, it ends in /loki/api/v1/push.", await Answered(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Equal("Collector says the URL doesn't exist (404): check it.",
            await Answered(_ => new HttpResponseMessage(HttpStatusCode.NotFound), new LogDrain { Name = "Collector", Kind = DrainKind.Http, Url = "https://logs.example/in" }));
        Assert.Equal("Grafana asked Gitberth to slow down (429).", await Answered(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        // A body that can't be read: the status says it all the same.
        Assert.Equal("Grafana had a problem (502).", await Answered(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new Unreadable() }, streaming: true));
        // Cut short by something other than the caller: the test's own 20 seconds.
        Assert.Equal("Grafana didn't answer in 20 seconds.", await Answered(_ => throw new OperationCanceledException()));
    }

    [Fact]
    public async Task Lines_a_destination_refuses_for_what_they_are_are_dropped_and_a_sender_that_breaks_stops_saying_why()
    {
        var settings = new LogSettings(_settings);
        await settings.SaveDrainAsync(new LogDrain { Id = "refuses", Name = "Picky", Kind = DrainKind.Http, Url = "https://logs.example/in" });
        await settings.SaveDrainAsync(new LogDrain { Id = "breaks", Name = "Broken", Kind = DrainKind.Http, Url = "https://broken.example/in" });
        var log = new LogLines<LogShipper>();
        using var shipper = Shipper(r => r.RequestUri!.Host == "broken.example"
            ? throw new InvalidOperationException("the handler broke")
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("entry too far behind") }, settings, logger: log);

        shipper.Offer(Line(T0, "GET / 200"));

        await Eventually.UntilAsync(() => shipper.Health("refuses")?.Dropped == 1, "the refused line dropped");
        Assert.Equal("Picky didn't take the lines (400 Bad Request): entry too far behind.", shipper.Health("refuses")!.Error);
        await Eventually.UntilAsync(() => log.Has("Sending logs to Broken stopped"), "the broken sender said");

        // Removed in Settings: its worker stops.
        await settings.RemoveDrainAsync("refuses");
        shipper.Sync();
        Assert.Null(shipper.Health("refuses"));
    }

    [Fact]
    public async Task A_destination_that_fails_long_enough_is_told_even_when_the_notice_cant_be_written()
    {
        // The notice's link reads Gitberth's address from a database that's gone.
        var broken = new MemoryDb(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "missing", "x.db")};Mode=ReadOnly").Options);
        var store = new SettingsService(broken, new SecretProtector(new EphemeralDataProtectionProvider()));
        var notifier = new Notifier(new NotificationSettings(store), new NotificationSender(new Factory(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NoContent))),
            null!), store, NullLogger<Notifier>.Instance);
        var settings = new LogSettings(_settings);
        await settings.SaveDrainAsync(new LogDrain { Id = "down", Name = "Down", Kind = DrainKind.Http, Url = "https://logs.example/in" });
        var log = new LogLines<LogShipper>();
        using var shipper = Shipper(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), settings, notifier, log);
        shipper.FailFor = TimeSpan.Zero;

        shipper.Offer(Line(T0, "GET / 200"));

        await Eventually.UntilAsync(() => log.Has("Couldn't tell about Down"), "the notice's failure said");
    }

    // ---- The collector ----

    private sealed class Engine(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}"""));
            var unversioned = path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path;
            return Task.FromResult(answer(request, unversioned));
        }
    }

    private LogCollector Collector(Func<HttpRequestMessage, string, HttpResponseMessage> answer, LogStore store, LogSettings? settings = null,
        Microsoft.Extensions.Logging.ILogger<LogCollector>? logger = null, ImageService? images = null)
    {
        settings ??= new LogSettings(_settings);
        var shipper = new LogShipper(settings, new Factory(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NoContent))), NullLogger<LogShipper>.Instance);
        return new LogCollector(TestEngines.Of(api: new DockerApi("tcp://127.0.0.1:2375", new Engine(answer))), store, settings, shipper, logger ?? NullLogger<LogCollector>.Instance,
            images: images) { FirstTrimAfter = TimeSpan.Zero };
    }

    // A store whose file can't be opened: a folder where logs.db should be.
    private LogStore BrokenStore()
    {
        var path = Path.Combine(_dir, "broken-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(path);
        return new LogStore(path);
    }

    private static string Container(string id, string name) =>
        "{\"Id\":\"" + id + "\",\"Names\":[\"/" + name + "\"],\"Image\":\"nginx\",\"State\":\"running\",\"Status\":\"Up\",\"Labels\":{}}";

    private static HttpResponseMessage Inspect(string id) => EngineAnswers.Json(
        "{\"Id\":\"" + id + "\",\"Created\":\"2026-11-28T21:00:00Z\",\"State\":{\"StartedAt\":\"2026-11-28T21:00:01Z\"},\"Config\":{\"Tty\":false,\"Image\":\"nginx\",\"Labels\":{}}}");

    [Fact]
    public async Task Each_container_whose_logs_cant_be_followed_is_left_for_the_reason_docker_gives()
    {
        var log = new LogLines<LogCollector>();
        var collector = Collector((_, path) => path switch
        {
            "/containers/json" => EngineAnswers.Json($"[{Container("aaaaaaaaaaaa1", "gone")},{Container("bbbbbbbbbbbb2", "journald")},{Container("cccccccccccc3", "flaky")}]"),
            _ when path.EndsWith("/json", StringComparison.Ordinal) => Inspect(path.Split('/')[2]),
            "/containers/aaaaaaaaaaaa1/logs" => EngineAnswers.Error(HttpStatusCode.NotFound, "No such container: aaaaaaaaaaaa1"),
            "/containers/bbbbbbbbbbbb2/logs" => EngineAnswers.Error(HttpStatusCode.NotImplemented, "configured logging driver does not support reading"),
            _ => throw new HttpRequestException("the engine dropped the connection"),
        }, BrokenStore(), logger: log);
        // journald's was looked at before, and its wait is over: tried again, and its wait starts again quietly.
        var unreadable = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(LogCollector)
            .GetField("_unreadable", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(collector)!;
        unreadable["bbbbbbbbbbbb2"] = DateTime.UtcNow.AddMinutes(-1);

        await collector.LookAsync(CancellationToken.None);

        await Eventually.UntilAsync(() => collector.Following == 0, "every follow ended");
        Assert.True(unreadable["bbbbbbbbbbbb2"] > DateTime.UtcNow.AddMinutes(4));
        Assert.False(unreadable.ContainsKey("aaaaaaaaaaaa1"));
        Assert.Contains(log.All, l => l.Contains("Following the logs of flaky stopped", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.Contains("Couldn't forget the cursors of containers that are gone", StringComparison.Ordinal));
        Assert.DoesNotContain(log.All, l => l.Contains("can't keep the logs of journald", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_start_docker_tells_of_is_looked_at_and_an_inspect_that_fails_is_only_noted()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspected = 0;
        var log = new LogLines<LogCollector>();
        var store = new LogStore(Path.Combine(_dir, "logs.db"));
        var collector = Collector((_, path) => path switch
        {
            "/containers/json" => EngineAnswers.Json($"[{Container("dddddddddddd4", "web")}]"),
            // The follow's inspect works; the one after the start doesn't.
            _ when path.EndsWith("/json", StringComparison.Ordinal) => Interlocked.Increment(ref inspected) == 1
                ? Inspect("dddddddddddd4") : throw new HttpRequestException("the engine is restarting"),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream(held.Task)) },
        }, store, logger: log);
        await collector.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Volatile.Read(ref inspected) == 1 && collector.Following == 1, "the follow started");

        typeof(LogCollector).GetMethod("OnStarted", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(collector, ["web"]);

        await Eventually.UntilAsync(() => log.Has("Couldn't look at how web started"), "the failed inspect noted");
        // Gitberth stops: the follow that still reads is stopped with it.
        await collector.StopAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => collector.Following == 0, "the follow ended");
        held.SetResult();
        collector.Dispose();
    }

    // A follow's body that stays open until the test lets it end.
    private sealed class HeldStream(Task until) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await until.WaitAsync(ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_collector_whose_logs_db_and_docker_both_fail_says_each_once_and_stops_when_asked()
    {
        var log = new LogLines<LogCollector>();
        var collector = Collector((_, _) => EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is restarting"), BrokenStore(), logger: log);

        await collector.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => log.Has("Couldn't read where the logs were kept up to") && log.Has("Couldn't list the containers to follow their logs")
            && log.Has("Trimming the logs failed"), "every failure said");
        Assert.StartsWith("logs.db can't be read: ", collector.Problem);
        await collector.StopAsync(CancellationToken.None);
        collector.Dispose();
    }

    [Fact]
    public async Task Lines_that_cant_be_written_say_why_and_whats_queued_as_gitberth_stops_is_still_written()
    {
        var log = new LogLines<LogCollector>();
        var broken = Collector((_, _) => EngineAnswers.Error(HttpStatusCode.InternalServerError, "no"), BrokenStore(), logger: log);
        await broken.WriteAsync([Line(T0, "lost")], CancellationToken.None);
        Assert.StartsWith("logs.db can't be written: ", broken.Problem);
        Assert.True(log.Has("Couldn't keep 1 log lines"));

        var store = new LogStore(Path.Combine(_dir, "stop.db"));
        var looked = 0;
        var collector = Collector((_, path) =>
        {
            if (path != "/containers/json") return EngineAnswers.Error(HttpStatusCode.NotFound, "no");
            Interlocked.Increment(ref looked);
            return EngineAnswers.Json("[]");
        }, store);
        await collector.StartAsync(CancellationToken.None);
        // Running: its writer started before its first look.
        await Eventually.UntilAsync(() => Volatile.Read(ref looked) > 0, "the first look");
        var f = new LogCollector.Follower("c1", "web", Web, CancellationToken.None) { Resume = T0.AddSeconds(-1), Last = T0.AddSeconds(-1) };
        // More than a batch: the stop writes them a batch at a time.
        for (var i = 0; i < 5001; i++) collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddMilliseconds(10 * i), $"written as gitberth stops {i}"));
        await collector.StopAsync(CancellationToken.None);

        var page = await store.QueryAsync(new LogQuery(["app:web"], null, null, "\"stops 5000\"", LogStreams.All));
        Assert.Single(page.Lines);
    }

    private static ImageService Images(Func<DiskSpace> disk) =>
        new((IImageEngine)null!, new RegistryService(new ImageKit.Db(), ImageKit.Protector(), (IImageEngine)null!), new GitberthOptions { DataDir = Path.GetTempPath() }, new ImageKit.NoHttp(),
            NullLogger<ImageService>.Instance, new ImageKit.Db()) { ReadDisk = disk };

    [Fact]
    public async Task A_trim_the_writer_starts_that_fails_or_is_cut_short_as_gitberth_stops_lets_the_next_one_start()
    {
        var settings = new LogSettings(_settings);
        await settings.SaveRetentionAsync(1, 0.1);
        var text = new string('z', LogFrames.MaxLine);
        List<PendingLine> Batch() => [.. Enumerable.Range(0, 100).Select(i => Line(DateTime.UtcNow.AddMilliseconds(i), text))];

        // Docker's disk can't be read: the trim fails, and says so.
        var log = new LogLines<LogCollector>();
        var failing = Collector((_, _) => EngineAnswers.Json("[]"), new LogStore(Path.Combine(_dir, "a.db")), settings, log,
            Images(() => throw new InvalidOperationException("df failed")));
        for (var i = 0; i < 4; i++) await failing.WriteAsync(Batch(), CancellationToken.None);
        await Eventually.UntilAsync(() => log.Has("Trimming the logs failed; it's tried again in a while"), "the failed trim said");

        // Gitberth stops while the trim waits its turn: it ends quietly.
        var stopping = new CancellationTokenSource();
        var cut = Collector((_, _) => EngineAnswers.Json("[]"), new LogStore(Path.Combine(_dir, "b.db")), settings);
        typeof(LogCollector).GetField("_stopping", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(cut, stopping.Token);
        var gate = (SemaphoreSlim)typeof(LogCollector).GetField("_trimGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut)!;
        await gate.WaitAsync();
        var started = typeof(LogCollector).GetField("_trimStarted", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (var i = 0; i < 4; i++) await cut.WriteAsync(Batch(), CancellationToken.None);
        Assert.Equal(1, (int)started.GetValue(cut)!);
        await stopping.CancelAsync();
        await Eventually.UntilAsync(() => (int)started.GetValue(cut)! == 0, "the trim let go");
        Assert.Null(cut.LastTrim);
    }

    [Fact]
    public void A_containers_first_marker_names_a_retry_and_a_trigger_gitberth_doesnt_know()
    {
        System.Text.Json.Nodes.JsonObject Labels(string trigger) => System.Text.Json.Nodes.JsonNode.Parse(
            "{\"Config\":{\"Image\":\"gitberth/web:3f9c2ab\",\"Labels\":{\"gitberth.deployment\":\"42\",\"gitberth.trigger\":\"" + trigger + "\"}}}")!.AsObject();
        Assert.Equal("Deploy #42 started this version, from a retry.", LogCollector.NewContainer(Labels("Retry"), before: false));
        Assert.Equal("Deploy #42 started this version, from 99.", LogCollector.NewContainer(Labels("99"), before: false));
    }

    // ---- The store, the settings and the stream ----

    [Fact]
    public async Task Another_store_on_the_same_file_finds_the_apps_and_a_big_trim_goes_a_batch_at_a_time()
    {
        var path = Path.Combine(_dir, "shared.db");
        var first = new LogStore(path);
        var old = DateTime.UtcNow.AddDays(-3);
        await first.AddAsync([.. Enumerable.Range(0, 5001).Select(i => Line(old.AddMilliseconds(i), $"old line {i}"))]);
        await first.AddAsync([Line(DateTime.UtcNow, "a new line")]);

        // A second store (Gitberth started again) knows no app's number yet.
        var again = new LogStore(path);
        Assert.Single((await again.QueryAsync(new LogQuery(["app:web"], null, null, "new", LogStreams.All))).Lines);

        var trimmed = await again.TrimAsync(DateTime.UtcNow.AddDays(-1), long.MaxValue);
        Assert.Equal(5001, trimmed.Removed);
        Assert.Empty(LogSettings.ParseDrains("{ not json"));
    }

    [Fact]
    public void A_stream_that_isnt_framed_a_line_that_never_ends_and_lines_without_a_stamp_are_read_all_the_same()
    {
        // An engine that didn't frame it: read as it is.
        var frames = new LogFrames(tty: false);
        var lines = new List<RawLine>();
        frames.Push(Encoding.UTF8.GetBytes("2026-11-28T21:31:00Z plain text, no frames\nno stamp here\n"), lines);
        frames.Flush(lines);
        Assert.Equal([(LogStreamKind.Stdout, T0, "plain text, no frames"), (LogStreamKind.Stdout, T0, "no stamp here")],
            lines.Select(l => (l.Stream, l.Time, l.Text)));

        // A framed line with no end: given in pieces once it's past four times the longest kept.
        var framed = new LogFrames(tty: false);
        var pieces = new List<RawLine>();
        var payload = Encoding.UTF8.GetBytes(new string('a', LogFrames.MaxLine * 4 + 10));
        var frame = new byte[8 + payload.Length];
        frame[0] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        framed.Push(frame, pieces);
        Assert.Single(pieces);
        Assert.Equal(LogFrames.MaxLine, pieces[0].Text.Length);

        Assert.False(LogFrames.ParseStamp("2026-11-28T21:31:00+0100 a zone without its colon", out _, out _));
    }

    [Fact]
    public async Task The_historys_download_takes_a_stream_and_refuses_a_request_without_an_app()
    {
        var store = new LogStore(Path.Combine(_dir, "export.db"));
        await store.AddAsync([Line(T0, "out line"), new PendingLine(Web, "c1", T0.AddSeconds(1), LogStreamKind.Stderr, "err line")]);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        var tickets = new Gitberth.Workbench.WorkbenchTickets();
        builder.Services.AddSingleton(tickets);
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        LogEndpoints.Map(app);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single();
        var admin = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin")], "Cookies"));

        // Each download with its page's one-time ticket (Gitberth.Security.ExportTickets), as its button asks for one.
        async Task<(int Status, string Body)> GetAsync(string query, bool ticket = true)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services, User = admin };
            var url = ticket ? Gitberth.Security.ExportTickets.For(tickets, "admin", "logs/export" + query) : "logs/export" + query;
            context.Request.Path = LogEndpoints.ExportPath;
            context.Request.QueryString = new QueryString(url["logs/export".Length..]);
            var body = new MemoryStream();
            context.Response.Body = body;
            await endpoint.RequestDelegate!(context);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }

        // Without one (a copy of the sign-in's cookie gets none): refused.
        Assert.Equal(403, (await GetAsync("?key=app:web&stream=stdout", ticket: false)).Status);
        Assert.Equal(400, (await GetAsync("?key=nope")).Status);
        var stdout = await GetAsync("?key=app:web&stream=stdout");
        Assert.Contains("out line", stdout.Body);
        Assert.DoesNotContain("err line", stdout.Body);
        var stderr = await GetAsync("?key=app:web&stream=stderr");
        Assert.Contains("err line", stderr.Body);
        Assert.DoesNotContain("out line", stderr.Body);
    }
}
