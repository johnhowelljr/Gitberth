using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Logs;
using Gitberth.Notifications;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Logs that last: Docker's log stream read into lines, the store (by app, searched by words, paged, trimmed by age and
/// size), the per-container limit and its markers, the destinations' formats and checks, what Settings keeps (secrets
/// encrypted, nothing secret in the audit log), the shipper's queue, retries and notifications, and backups leaving the
/// logs out unless ticked. Nothing leaves the test.
/// </summary>
public sealed class LogsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-logs-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SettingsService _settings;

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private sealed class Endpoint : HttpMessageHandler
    {
        private readonly List<(HttpRequestMessage Request, string Body)> _calls = [];
        public Func<HttpRequestMessage, int, HttpResponseMessage>? Respond { get; set; }

        public List<(HttpRequestMessage Request, string Body)> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            int n;
            lock (_calls)
            {
                _calls.Add((request, body));
                n = _calls.Count;
            }
            return Respond?.Invoke(request, n) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    public LogsTests()
    {
        Directory.CreateDirectory(_dir);
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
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

    private static byte[] Frame(int stream, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + payload.Length];
        frame[0] = (byte)stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    private static LogSource Web => new("app:web", "web", "gb-web");

    private static PendingLine Line(LogSource source, DateTime at, string text, LogStreamKind stream = LogStreamKind.Stdout, string id = "c1") =>
        new(source, id, at, stream, text);

    // ---- Docker's stream ----

    [Fact]
    public void A_framed_stream_gives_each_line_with_its_stream_and_dockers_stamp_however_the_bytes_come()
    {
        var bytes = Frame(1, "2026-11-28T21:31:00.123456789Z listening on :3000\n")
            .Concat(Frame(2, "2026-11-28T21:31:01Z Error: db down\n"))
            .Concat(Frame(1, "2026-11-28T21:31:02.5Z ünïcödé ✓\n")).ToArray();
        var frames = new LogFrames(tty: false);
        var lines = new List<RawLine>();
        // One byte at a time: frames, characters and stamps split anywhere.
        foreach (var b in bytes) frames.Push([b], lines);
        Assert.Equal([
            new RawLine(LogStreamKind.Stdout, T0.AddTicks(1234567), "listening on :3000"),
            new RawLine(LogStreamKind.Stderr, T0.AddSeconds(1), "Error: db down"),
            new RawLine(LogStreamKind.Stdout, T0.AddSeconds(2.5), "ünïcödé ✓"),
        ], lines);
    }

    [Fact]
    public void A_line_docker_split_is_joined_under_its_first_stamp_and_a_tty_stream_is_read_as_it_is()
    {
        var frames = new LogFrames(tty: false);
        var lines = new List<RawLine>();
        frames.Push(Frame(1, "2026-11-28T21:31:00Z part one, "), lines);
        Assert.Empty(lines);
        frames.Push(Frame(1, "2026-11-28T21:31:00.1Z part two\n"), lines);
        Assert.Equal(new RawLine(LogStreamKind.Stdout, T0, "part one, part two"), Assert.Single(lines));

        var tty = new LogFrames(tty: true);
        var raw = new List<RawLine>();
        tty.Push(Encoding.UTF8.GetBytes("2026-11-28T21:31:00Z one\r\n2026-11-28T21:31:01Z tw"), raw);
        tty.Push(Encoding.UTF8.GetBytes("o\r\n2026-11-28T21:31:02Z no end"), raw);
        tty.Flush(raw);
        Assert.Equal(["one", "two", "no end"], raw.Select(l => l.Text));
        Assert.All(raw, l => Assert.Equal(LogStreamKind.Stdout, l.Stream));
        Assert.Equal(T0.AddSeconds(2), raw[^1].Time);
    }

    [Fact]
    public void A_very_long_line_is_cut_and_says_so()
    {
        var frames = new LogFrames(tty: false);
        var lines = new List<RawLine>();
        frames.Push(Frame(1, "2026-11-28T21:31:00Z " + new string('x', LogFrames.MaxLine + 500) + "\n"), lines);
        var line = Assert.Single(lines);
        Assert.Equal(LogFrames.MaxLine, line.Text.Length);
        Assert.EndsWith("…", line.Text);
    }

    [Theory]
    [InlineData("2026-11-28T21:31:00Z x", 0)]
    [InlineData("2026-11-28T21:31:00.000000001Z x", 0)]
    [InlineData("2026-11-28T21:31:00.9999999Z x", 9999999)]
    [InlineData("2026-11-28T22:31:00+01:00 x", 0)]
    public void Dockers_stamps_are_read_to_a_tenth_of_a_microsecond(string text, long ticks)
    {
        Assert.True(LogFrames.ParseStamp(text, out var t, out var length));
        Assert.Equal(T0.AddTicks(ticks), t);
        Assert.Equal("x", text[length..]);
        Assert.False(LogFrames.ParseStamp("no stamp here at all", out _, out _));
    }

    // ---- Whose lines ----

    [Fact]
    public void Lines_are_kept_by_app_so_a_deploys_temporary_container_and_a_composes_services_land_in_its_history()
    {
        var app = new Dictionary<string, string> { ["gitberth.app"] = "web" };
        Assert.Equal(new LogSource("app:web", "web", "gb-web"), LogSources.For("gb-web", app));
        Assert.Equal("app:web", LogSources.For("gb-web_next", new Dictionary<string, string>(app) { ["gitberth.bridge"] = "true" }).Key);
        Assert.Equal("app:shop/worker", LogSources.For("gb-shop_worker", new Dictionary<string, string> { ["gitberth.app"] = "shop", ["gitberth.service"] = "worker" }).Key);
        Assert.Equal("app:shop/db:redis", LogSources.For("gb-shop_redis", new Dictionary<string, string> { ["gitberth.app"] = "shop", ["gitberth.database"] = "redis" }).Key);
        Assert.Equal(new LogSource("ctr:postgres", "postgres", "postgres"), LogSources.For("postgres", new Dictionary<string, string>()));

        var git = new AppDefinition { Slug = "web", Source = AppSource.Git };
        Assert.Equal(["app:web", "ctr:gb-web"], LogSources.KeysFor(git, "gb-web", app));
        var adopted = new AppDefinition { Slug = "postgres", Source = AppSource.Existing, Container = "postgres" };
        Assert.Equal(["ctr:postgres"], LogSources.KeysFor(adopted, "postgres", new Dictionary<string, string>()));
        var compose = new AppDefinition { Slug = "shop", Source = AppSource.Compose, WebService = "web" };
        Assert.Equal(["app:shop/worker", "ctr:gb-shop_worker"], LogSources.KeysFor(compose, "gb-shop_worker", null, "worker"));

        // A destination for shop takes its services and its Redis; one for web never takes web-pr-12's (a preview is an app).
        Assert.True(LogSources.Covers(["app:shop"], "app:shop/worker"));
        Assert.True(LogSources.Covers(["app:shop"], "app:shop/db:redis"));
        Assert.False(LogSources.Covers(["app:web"], "app:web-pr-12"));
    }

    // ---- The store ----

    private LogStore Store() => new(Path.Combine(_dir, "logs.db"));

    [Fact]
    public async Task The_history_pages_back_from_the_newest_line_and_keeps_apps_apart()
    {
        var store = Store();
        var other = new LogSource("ctr:postgres", "postgres", "postgres");
        await store.AddAsync([.. Enumerable.Range(0, 12).Select(i => Line(Web, T0.AddSeconds(i), $"web line {i}")), Line(other, T0, "postgres line", id: "c2")]);

        var page = await store.QueryAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All, Limit: 5));
        Assert.Equal(["web line 7", "web line 8", "web line 9", "web line 10", "web line 11"], page.Lines.Select(l => l.Text));
        Assert.True(page.More);
        var older = await store.QueryAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All, page.Next, Limit: 5));
        Assert.Equal(["web line 2", "web line 3", "web line 4", "web line 5", "web line 6"], older.Lines.Select(l => l.Text));
        var last = await store.QueryAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All, older.Next, Limit: 5));
        Assert.Equal(["web line 0", "web line 1"], last.Lines.Select(l => l.Text));
        Assert.False(last.More);

        // An app's old and new keys together; a key nobody has, nothing.
        var both = await store.QueryAsync(new LogQuery(["app:web", "ctr:postgres"], T0, T0.AddSeconds(1), null, LogStreams.All));
        Assert.Equal(["web line 0", "postgres line"], both.Lines.Select(l => l.Text).Order(StringComparer.Ordinal).Reverse());
        Assert.Empty((await store.QueryAsync(new LogQuery(["app:nobody"], null, null, null, LogStreams.All))).Lines);
    }

    [Fact]
    public async Task Search_finds_every_word_and_quoted_phrases_and_a_stream_filter_keeps_the_markers()
    {
        var store = Store();
        await store.AddAsync([
            Line(Web, T0, "GET /health 200 in 3ms"),
            Line(Web, T0.AddSeconds(1), "Error: connection refused to db:5432", LogStreamKind.Stderr),
            Line(Web, T0.AddSeconds(2), "refused connection, retrying", LogStreamKind.Stderr),
            Line(Web, T0.AddSeconds(3), "Deploy #4 started this version: commit 3f9c2ab.", LogStreamKind.Marker),
            Line(Web, T0.AddSeconds(4), "user_id=42 connected"),
        ]);
        async Task<string[]> Find(string? search, LogStreams streams = LogStreams.All) =>
            [.. (await store.QueryAsync(new LogQuery(["app:web"], null, null, search, streams))).Lines.Select(l => l.Text)];

        Assert.Equal(["Error: connection refused to db:5432", "refused connection, retrying"], await Find("refused CONNECTION"));
        Assert.Equal(["Error: connection refused to db:5432"], await Find("\"connection refused\""));
        Assert.Equal(["Error: connection refused to db:5432", "refused connection, retrying", "user_id=42 connected"], await Find("conn*"));
        Assert.Equal(["user_id=42 connected"], await Find("user_id"));
        // FTS5's own words are only words here: OR, NOT and a column filter find nothing extra and break nothing.
        Assert.Empty(await Find("health OR deploy"));
        Assert.Empty(await Find("text: NOT"));
        Assert.Equal(await Find(null), await Find(" ;; - "));

        Assert.Equal(["GET /health 200 in 3ms", "Deploy #4 started this version: commit 3f9c2ab.", "user_id=42 connected"], await Find(null, LogStreams.Stdout));
        Assert.Equal(["Error: connection refused to db:5432", "refused connection, retrying", "Deploy #4 started this version: commit 3f9c2ab."],
            await Find(null, LogStreams.Stderr));
    }

    [Fact]
    public async Task The_download_has_every_matching_line_oldest_first_with_its_time_and_stream()
    {
        var store = Store();
        await store.AddAsync([.. Enumerable.Range(0, 1200).Select(i => Line(Web, T0.AddMilliseconds(i), $"n {i}")),
            Line(Web, T0.AddSeconds(5), "boom", LogStreamKind.Stderr)]);
        var text = new StringWriter();
        await store.ExportAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All, Limit: 10), text);
        var lines = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1201, lines.Length);
        Assert.Equal("2026-11-28T21:31:00.000Z stdout n 0", lines[0]);
        Assert.Equal("2026-11-28T21:31:05.000Z stderr boom", lines[^1]);
    }

    [Fact]
    public async Task Trimming_takes_the_oldest_lines_past_the_days_then_past_the_size_and_the_index_with_them()
    {
        var store = Store();
        await store.AddAsync([.. Enumerable.Range(0, 300).Select(i => Line(Web, T0.AddMinutes(i), $"line {i} findme"))]);
        var trimmed = await store.TrimAsync(T0.AddMinutes(100), long.MaxValue);
        Assert.Equal(100, trimmed.Removed);
        var left = await store.QueryAsync(new LogQuery(["app:web"], null, null, "findme", LogStreams.All, Limit: 5000));
        Assert.Equal(200, left.Lines.Count);
        Assert.Equal("line 100 findme", left.Lines[0].Text);

        // Over the size: the oldest go until it's back under.
        await store.AddAsync([.. Enumerable.Range(0, 3000).Select(i => Line(Web, T0.AddHours(6).AddSeconds(i), new string('y', 400) + i))]);
        var before = await store.SizeAsync();
        var cap = before.UsedBytes / 2;
        var bySize = await store.TrimAsync(T0, cap);
        Assert.True(bySize.Removed > 0);
        var after = await store.SizeAsync();
        Assert.True(after.Lines < before.Lines, $"{after.Lines} lines left of {before.Lines}");
        // The newest stay.
        var newest = await store.QueryAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All, Limit: 1));
        Assert.EndsWith("2999", newest.Lines.Single().Text);
    }

    [Fact]
    public async Task Each_container_resumes_after_its_newest_kept_line_and_gone_ones_are_forgotten()
    {
        var store = Store();
        await store.AddAsync([Line(Web, T0, "a", id: "c1"), Line(Web, T0.AddSeconds(2), "b", id: "c1"), Line(Web, T0.AddSeconds(1), "c", id: "c2")]);
        await store.AddAsync([Line(Web, T0.AddSeconds(1), "late", id: "c1")]);
        var cursors = await store.CursorsAsync();
        Assert.Equal(T0.AddSeconds(2), cursors["c1"]);
        Assert.Equal(T0.AddSeconds(1), cursors["c2"]);
        await store.ForgetCursorsAsync(new HashSet<string> { "c2" });
        Assert.Equal(["c2"], (await store.CursorsAsync()).Keys);
    }

    // ---- The collector ----

    private (LogCollector Collector, LogStore Store, LogShipper Shipper) Collector(LogSettings? settings = null)
    {
        var store = Store();
        settings ??= new LogSettings(_settings);
        var shipper = new LogShipper(settings, new Factory(new Endpoint()), NullLogger<LogShipper>.Instance);
        var docker = new Docker.DockerApi("unix:///nowhere.sock", new Endpoint());
        return (new LogCollector(TestEngines.Of(api: docker), store, settings, shipper, NullLogger<LogCollector>.Instance), store, shipper);
    }

    [Fact]
    public void A_restart_is_known_by_the_containers_start_time_even_when_the_old_follow_read_past_it()
    {
        var (collector, _, _) = Collector();
        // First seen: its start is noted, and nothing is said.
        Assert.False(collector.Restarted("c1", T0, cursor: null));
        Assert.False(collector.Restarted("c1", T0, cursor: T0.AddSeconds(30)));
        // A quick restart: the old follow read the new run's first lines, so the last line kept is later than the new
        // start. The start time changed, so it's a restart all the same, said once.
        Assert.True(collector.Restarted("c1", T0.AddSeconds(10), cursor: T0.AddSeconds(12)));
        Assert.False(collector.Restarted("c1", T0.AddSeconds(10), cursor: T0.AddSeconds(12)));
        // A Gitberth that hasn't seen a container start (it restarted itself) goes by the last line kept, as before.
        Assert.True(collector.Restarted("c2", T0.AddSeconds(5), cursor: T0));
        Assert.False(collector.Restarted("c3", T0, cursor: T0.AddSeconds(5)));
    }

    [Fact]
    public void Past_a_thousand_lines_a_second_the_rest_are_counted_and_skipped_with_a_marker()
    {
        var (collector, _, _) = Collector();
        // Following again from its cursor, a second before: Docker gives that line again, and it isn't kept twice.
        var f = new LogCollector.Follower("c1", "chatty", Web, CancellationToken.None) { Resume = T0.AddSeconds(-1), Last = T0.AddSeconds(-1) };
        collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddSeconds(-1), "kept before"));
        // A burst: two lines at a time can share a stamp to the tenth of a microsecond, and both are kept.
        for (var i = 0; i < 2500; i++) collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddTicks(i / 2 * 100), $"line {i}"));
        // The next second starts again, and says what the last one skipped.
        collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddSeconds(1), "calm again"));
        var queued = Queued(collector);
        Assert.Equal(LogCollector.LinesPerSecond + 2, queued.Count);
        Assert.Equal(("line 0", "line 1", queued[0].Time), (queued[0].Text, queued[1].Text, queued[1].Time));
        Assert.Equal(T0.AddSeconds(1), f.Last);
        var marker = queued[^2];
        Assert.Equal((LogStreamKind.Marker, "Gitberth skipped 1,500 lines here: chatty wrote more than 1,000 lines a second."), (marker.Stream, marker.Text));
        Assert.Equal("calm again", queued[^1].Text);
    }

    [Fact]
    public void Past_256_kb_a_second_the_rest_is_counted_and_skipped_too_so_a_flood_of_long_lines_cant_fill_the_disk()
    {
        var (collector, _, _) = Collector();
        var f = new LogCollector.Follower("c1", "site", Web, CancellationToken.None) { Resume = T0.AddSeconds(-1), Last = T0.AddSeconds(-1) };
        // A public site's access log under a flood of long requests: 100 lines as long as Gitberth keeps them, in one second.
        var line = new string('x', LogFrames.MaxLine);
        for (var i = 0; i < 100; i++) collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddMilliseconds(i), line));
        collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddSeconds(1), "calm again"));
        var queued = Queued(collector);
        // 256 KB of them: 16.
        var kept = LogCollector.BytesPerSecond / LogFrames.MaxLine;
        Assert.Equal(16, kept);
        Assert.Equal(kept + 2, queued.Count);
        Assert.All(queued.Take(kept), q => Assert.Equal(line, q.Text));
        Assert.Equal((LogStreamKind.Marker, "Gitberth skipped 84 lines here: site wrote more than 256 KB a second."), (queued[^2].Stream, queued[^2].Text));
        Assert.Equal("calm again", queued[^1].Text);
    }

    [Fact]
    public async Task While_writing_lags_the_queue_holds_64_mb_at_most_and_says_how_many_lines_it_couldnt_keep()
    {
        var (collector, store, _) = Collector();
        var f = new LogCollector.Follower("c1", "site", Web, CancellationToken.None) { Resume = T0.AddSeconds(-1), Last = T0.AddSeconds(-1) };
        // Long lines, 16 a second (within the limits), for long enough to take more than the queue's memory.
        var line = new string('y', LogFrames.MaxLine);
        var fit = (int)(LogCollector.QueueBytes / new PendingLine(Web, "c1", T0, LogStreamKind.Stdout, line).Memory);
        for (var i = 0; i < fit + 50; i++) collector.Accept(f, new RawLine(LogStreamKind.Stdout, T0.AddSeconds(i / 16).AddTicks(i), line));
        Assert.Equal(fit, Queued(collector).Count);

        // The writer's next batch says what was lost, where.
        await collector.WriteAsync([], CancellationToken.None);
        var marker = Assert.Single((await store.QueryAsync(new LogQuery(["app:web"], null, null, null, LogStreams.All))).Lines);
        Assert.Equal((LogStreamKind.Marker, "Gitberth couldn't keep 50 lines here: writing them fell behind."), (marker.Stream, marker.Text));
    }

    [Fact]
    public async Task Once_new_lines_come_to_5_percent_of_the_most_a_trim_starts_at_once_not_10_minutes_later()
    {
        var settings = new LogSettings(_settings);
        // At most 0.1 GB: a trim once about 5 MB of new lines are written. A line from 3 days ago is past the day kept.
        await settings.SaveRetentionAsync(1, 0.1);
        var (collector, store, _) = Collector(settings);
        await store.AddAsync([Line(Web, DateTime.UtcNow.AddDays(-3), "an old line")]);
        var trimmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.Trimmed += () => trimmed.TrySetResult();
        var text = new string('z', LogFrames.MaxLine);
        List<PendingLine> Batch() => [.. Enumerable.Range(0, 100).Select(i => Line(Web, DateTime.UtcNow.AddMilliseconds(i), text))];

        // 1.6 MB: under it, nothing is trimmed.
        await collector.WriteAsync(Batch(), CancellationToken.None);
        Assert.Null(collector.LastTrimAt);
        // 6.6 MB in all: past it, the writer starts a trim.
        for (var i = 0; i < 3; i++) await collector.WriteAsync(Batch(), CancellationToken.None);
        await trimmed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, collector.LastTrim!.Removed);
        Assert.Empty((await store.QueryAsync(new LogQuery(["app:web"], null, null, "old", LogStreams.All))).Lines);
    }

    [Fact]
    public async Task A_destination_that_lags_keeps_32_mb_of_lines_at_most_the_oldest_going_first()
    {
        var endpoint = new Endpoint { Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        var settings = new LogSettings(_settings);
        await settings.SaveDrainAsync(new LogDrain { Id = "h1", Name = "Collector", Kind = DrainKind.Http, Url = "https://logs.example/in" });
        using var shipper = new LogShipper(settings, new Factory(endpoint), NullLogger<LogShipper>.Instance) { FirstWait = TimeSpan.FromMinutes(1) };
        var line = new string('q', LogFrames.MaxLine);
        for (var i = 0; i < 3000; i++) shipper.Offer(Line(Web, T0.AddMilliseconds(i), line));
        var fit = LogShipper.MaxQueueBytes / Line(Web, T0, line).Memory;
        var health = shipper.Health("h1")!;
        // What waits fits in 32 MB; the rest went, counted, but for the one batch being tried.
        Assert.InRange(health.Waiting, 1, fit);
        Assert.InRange(health.Dropped, 3000 - fit - LogShipper.BatchSize, 3000 - fit);
    }

    private static List<PendingLine> Queued(LogCollector collector)
    {
        var field = typeof(LogCollector).GetField("_queue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var reader = ((System.Threading.Channels.Channel<PendingLine>)field.GetValue(collector)!).Reader;
        var list = new List<PendingLine>();
        while (reader.TryRead(out var line)) list.Add(line);
        return list;
    }

    [Fact]
    public void A_new_containers_marker_says_which_deploy_and_commit_made_it_or_its_image()
    {
        var deploy = JsonNode.Parse("""{"Config":{"Image":"gitberth/web:3f9c2ab","Labels":{"gitberth.app":"web","gitberth.deployment":"42","gitberth.trigger":"Webhook","gitberth.commit":"3f9c2ab8d1e04c5a"}}}""")!.AsObject();
        Assert.Equal("Deploy #42 started this version: commit 3f9c2ab, from a push.", LogCollector.NewContainer(deploy, before: false));
        var image = JsonNode.Parse("""{"Config":{"Image":"nginx:1.27","Labels":{}}}""")!.AsObject();
        Assert.Equal("A new container started, from nginx:1.27.", LogCollector.NewContainer(image, before: false));
        Assert.Equal("Gitberth keeps this container's output from here on: the hour before it first saw it.", LogCollector.NewContainer(image, before: true));
        Assert.Equal(T0.AddTicks(1234567), LogCollector.Time(JsonValue.Create("2026-11-28T21:31:00.123456789Z")));
        Assert.Null(LogCollector.Time(JsonValue.Create("0001-01-01T00:00:00Z")));
    }

    // ---- Search terms ----

    [Fact]
    public void A_search_is_quoted_term_by_term_so_nothing_typed_is_fts5s_own_syntax()
    {
        Assert.Equal("\"error\" \"connection refused\" \"db\"*", LogSearch.Match("error \"connection refused\" db*"));
        // A quote opens a phrase, which ends at the next one or at the end.
        Assert.Equal("\"say\" \"hi there\"", LogSearch.Match("say \"hi there"));
        Assert.Equal("\"OR\" \"NEAR\"", LogSearch.Match("OR NEAR"));
        Assert.Null(LogSearch.Match("  - ;; *  "));
        Assert.Equal(LogSearch.MaxTerms, LogSearch.Terms(string.Join(' ', Enumerable.Range(0, 40).Select(i => $"w{i}"))).Count);
        var marks = LogSearch.Marks("Error: Connection refused", LogSearch.Terms("connection"));
        Assert.Equal([("Error: ", false), ("Connection", true), (" refused", false)], marks);
    }

    // ---- Destinations ----

    private static readonly PendingLine Out = Line(Web, T0, "GET / 200");
    private static readonly PendingLine Err = Line(Web, T0.AddTicks(5), "boom", LogStreamKind.Stderr);

    [Fact]
    public void Loki_gets_a_stream_per_app_container_and_stream_with_nanosecond_times()
    {
        var body = JsonNode.Parse(DrainFormats.Loki([Out, Err, Line(Web, T0.AddTicks(1), "second")]))!;
        var streams = body["streams"]!.AsArray();
        Assert.Equal(2, streams.Count);
        var stdout = streams.Single(s => (string)s!["stream"]!["stream"]! == "stdout")!;
        Assert.Equal(("web", "gb-web"), ((string)stdout["stream"]!["app"]!, (string)stdout["stream"]!["container"]!));
        var ns = (T0.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        Assert.Equal([[ns.ToString(), "GET / 200"], [(ns + 100).ToString(), "second"]],
            stdout["values"]!.AsArray().Select(v => v!.AsArray().Select(x => (string)x!).ToArray()).ToArray());
        Assert.Equal("1795901460000000000", ns.ToString());
    }

    [Fact]
    public void Syslog_gets_rfc5424_with_daemon_info_or_err_and_octet_counting_on_tcp()
    {
        Assert.Equal("<30>1 2026-11-28T21:31:00.000000Z docker web gb-web stdout - GET / 200", DrainFormats.Syslog(Out, "docker"));
        Assert.Equal("<27>1 2026-11-28T21:31:00.000000Z my_host web gb-web stderr - boom", DrainFormats.Syslog(Err, "my host"));
        var framed = Encoding.UTF8.GetString(DrainFormats.Frame("<30>1 x ✓", SyslogTransport.Tcp));
        Assert.Equal("11 <30>1 x ✓", framed);
        var udp = DrainFormats.Frame(new string('é', 6000), SyslogTransport.Udp);
        Assert.True(udp.Length <= DrainFormats.UdpMax);
        Assert.Equal(new string('é', udp.Length / 2), Encoding.UTF8.GetString(udp));
    }

    [Fact]
    public void A_url_gets_a_json_array_of_lines()
    {
        var lines = JsonNode.Parse(DrainFormats.Http([Err, Out]))!.AsArray();
        Assert.Equal(["GET / 200", "boom"], lines.Select(l => (string)l!["line"]!));
        Assert.Equal(("2026-11-28T21:31:00.0000000Z", "web", "gb-web", "stdout"),
            ((string)lines[0]!["time"]!, (string)lines[0]!["app"]!, (string)lines[0]!["container"]!, (string)lines[0]!["stream"]!));
    }

    [Fact]
    public void A_destination_is_checked_cleaned_and_shown_without_its_secrets()
    {
        Assert.Equal("Enter Loki's push URL, like http://loki:3100/loki/api/v1/push, starting with http:// or https://.",
            DrainText.Problem(new LogDrain { Kind = DrainKind.Loki, Url = "loki:3100" }));
        Assert.Equal("Enter the user name and the password, or choose no sign-in.",
            DrainText.Problem(new LogDrain { Kind = DrainKind.Loki, Url = "http://loki:3100", Auth = DrainAuth.Basic, User = "me" }));
        Assert.Equal("Enter only the server's name or address, without udp:// or a path.", DrainText.Problem(new LogDrain { Kind = DrainKind.Syslog, Host = "udp://nas" }));
        Assert.Equal("Choose at least one app, or send every app's logs.", DrainText.Problem(new LogDrain { Kind = DrainKind.Http, Url = "https://x.example", AllApps = false }));
        Assert.Equal("Leave the user name and password out of the URL: Gitberth has fields for them.",
            DrainText.Problem(new LogDrain { Kind = DrainKind.Http, Url = "https://me:pw@x.example/in" }));

        var loki = DrainText.Clean(new LogDrain { Kind = DrainKind.Loki, Url = " http://loki:3100/ ", Auth = DrainAuth.Bearer, Token = " tok-9f8e7d6c5b4a ", User = "unused", Password = "unused" });
        Assert.Equal(("http://loki:3100/loki/api/v1/push", "tok-9f8e7d6c5b4a", (string?)null, (string?)null), (loki.Url, loki.Token, loki.User, loki.Password));
        Assert.Null(DrainText.Problem(loki));
        var http = DrainText.Clean(new LogDrain { Kind = DrainKind.Http, Url = "https://logs.example.com/in?key=s3cr3t-api-key", Token = "tok-9f8e7d6c5b4a" });
        Assert.Equal(DrainAuth.Bearer, http.Auth);
        Assert.Equal("https://logs.example.com/in", DrainText.Target(http));
        Assert.Equal("nas:6514 over TLS", DrainText.Target(new LogDrain { Kind = DrainKind.Syslog, Host = "nas", Port = 6514, Transport = SyslogTransport.Tls }));
        Assert.Equal("web, api and 2 more", DrainText.Covered(new LogDrain
        {
            AllApps = false, Apps = [new("web", ["app:web"]), new("api", ["app:api"]), new("db", ["ctr:db"]), new("x", ["ctr:x"])],
        }));
    }

    [Fact]
    public void An_edit_keeps_a_saved_password_or_token_only_while_the_url_stays_the_same()
    {
        var loki = DrainText.Clean(new LogDrain { Kind = DrainKind.Loki, Url = "http://loki:3100", Auth = DrainAuth.Bearer, Token = "tok-9f8e7d6c5b4a" });
        Assert.True(DrainText.SameUrl(loki, DrainKind.Loki, ""));
        Assert.True(DrainText.SameUrl(loki, DrainKind.Loki, " http://loki:3100 "));
        Assert.True(DrainText.SameUrl(loki, DrainKind.Loki, "http://loki:3100/loki/api/v1/push"));
        Assert.False(DrainText.SameUrl(loki, DrainKind.Loki, "http://lokki:3100"));
        var http = DrainText.Clean(new LogDrain { Kind = DrainKind.Http, Url = "https://logs.example.com/in", Token = "tok-9f8e7d6c5b4a" });
        Assert.True(DrainText.SameUrl(http, DrainKind.Http, "https://logs.example.com/in"));
        Assert.False(DrainText.SameUrl(http, DrainKind.Http, "https://logs.example.net/in"));
    }

    [Fact]
    public async Task Settings_keep_the_limits_and_the_destinations_encrypted_and_the_audit_log_names_only_names()
    {
        var audit = new Audit.AuditLog();
        var settings = new LogSettings(_settings, audit);
        await settings.SaveRetentionAsync(30, 5.26);
        await Assert.ThrowsAsync<ArgumentException>(() => settings.SaveRetentionAsync(0, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => settings.SaveRetentionAsync(14, 0.05));
        await settings.SaveDrainAsync(new LogDrain { Id = "d1", Name = "Grafana", Kind = DrainKind.Loki, Url = "https://logs.grafana.example", Auth = DrainAuth.Basic, User = "123456", Password = "s3cr3t-api-key" });
        await settings.SaveDrainAsync(new LogDrain { Id = "d2", Kind = DrainKind.Syslog, Host = "nas", Port = 514, AllApps = false, Apps = [new("web", ["app:web", "ctr:gb-web"])] });

        var again = new LogSettings(_settings);
        await again.LoadAsync();
        Assert.Equal((30, 5.3), (again.KeepDays, again.MaxGb));
        Assert.Equal(["Grafana", "Syslog"], again.Drains.Select(d => d.Title));
        Assert.Equal("s3cr3t-api-key", again.Drains[0].Password);
        Assert.True(again.Drains[1].Covers("app:web") && !again.Drains[1].Covers("app:api"));
        // Encrypted as a whole; in clear only the limits.
        var raw = await _settings.GetAsync(LogSettings.DrainsKey);
        Assert.DoesNotContain("s3cr3t", raw);
        Assert.DoesNotContain("grafana", raw, StringComparison.OrdinalIgnoreCase);
        Assert.All(audit.Entries, e => Assert.DoesNotContain("s3cr3t", JsonSerializer.Serialize(e)));
        Assert.Contains(audit.Entries, e => e.Summary == "Logs are sent to Grafana (Loki) now: Every app.");

        await again.RemoveDrainAsync("d1");
        Assert.Equal(["d2"], again.Drains.Select(d => d.Id));
    }

    [Fact]
    public async Task The_shipper_sends_batches_to_each_destination_that_covers_the_app_and_tells_once_it_fails_and_works_again()
    {
        var endpoint = new Endpoint();
        var settings = new LogSettings(_settings);
        var choices = new NotificationSettings(_settings);
        await choices.SaveDestinationAsync(new Destination { Kind = DestinationKind.Webhook, Url = "https://notify.example/hook" });
        var notifier = new Notifier(choices, new NotificationSender(new Factory(new Endpoint()), new NullMailer()), _settings, NullLogger<Notifier>.Instance);
        var shipper = new LogShipper(settings, new Factory(endpoint), NullLogger<LogShipper>.Instance, notifier)
        {
            Gather = TimeSpan.FromMilliseconds(20), FailFor = TimeSpan.FromMilliseconds(300), FirstWait = TimeSpan.FromMilliseconds(50),
        };
        await settings.SaveDrainAsync(new LogDrain { Id = "h1", Name = "Collector", Kind = DrainKind.Http, Url = "https://logs.example/in", AllApps = false, Apps = [new("web", ["app:web"])] });
        using var stop = new CancellationTokenSource();
        await shipper.StartAsync(stop.Token);
        try
        {
            shipper.Offer(Out);
            shipper.Offer(Line(new LogSource("app:api", "api", "gb-api"), T0, "not for this one"));
            await Until(() => endpoint.Calls.Count >= 1);
            var sent = JsonNode.Parse(endpoint.Calls[0].Body)!.AsArray();
            Assert.Equal(["GET / 200"], sent.Select(l => (string)l!["line"]!));

            // Down: the lines wait, it's tried again, and after FailFor it's told, once.
            endpoint.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            shipper.Offer(Err);
            await Until(() => shipper.Health("h1")?.FailingSince is not null);
            Assert.Equal("Collector had a problem (503).", shipper.Health("h1")!.Error);
            var told = await NoticeAsync(notifier, NotifyEvent.LogDrainFailed);
            Assert.Equal("Sending logs to Collector fails", told.Title);
            Assert.StartsWith("Gitberth couldn't send logs to Collector (HTTP) for 10 minutes: Collector had a problem (503).", told.Text);

            endpoint.Respond = null;
            var ok = await NoticeAsync(notifier, NotifyEvent.LogDrainOk);
            Assert.Equal("Sending logs to Collector works again", ok.Title);
            Assert.Null(shipper.Health("h1")!.FailingSince);
            Assert.Contains(endpoint.Calls, c => c.Body.Contains("boom", StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await shipper.StopAsync(CancellationToken.None);
        }
    }

    private sealed class NullMailer : IMailer
    {
        public Task SendAsync(Destination channel, MailNotice mail, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task<Notice> NoticeAsync(Notifier notifier, NotifyEvent e)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var notice = await notifier.Queued.ReadAsync(timeout.Token);
            if (notice.Event == e) return notice;
        }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    [Fact]
    public async Task A_test_line_says_what_went_wrong_in_words_without_the_url()
    {
        var endpoint = new Endpoint { Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var shipper = new LogShipper(new LogSettings(_settings), new Factory(endpoint), NullLogger<LogShipper>.Instance);
        var problem = await shipper.TestAsync(new LogDrain { Name = "Grafana", Kind = DrainKind.Loki, Url = "https://logs.example/loki/api/v1/push", Auth = DrainAuth.Basic, User = "1", Password = "s3cr3t-api-key" });
        Assert.Equal("Grafana refused the sign-in (401): check the user name and password.", problem);
        var call = Assert.Single(endpoint.Calls);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("1:s3cr3t-api-key")), call.Request.Headers.Authorization!.ToString());
        Assert.Contains("Gitberth can reach this destination", call.Body);
        endpoint.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("entry too far behind\nmore") };
        Assert.Equal("Grafana didn't take the lines (400 Bad Request): entry too far behind.",
            await shipper.TestAsync(new LogDrain { Name = "Grafana", Kind = DrainKind.Loki, Url = "https://logs.example/loki/api/v1/push" }));
    }

    // ---- Backups ----

    [Fact]
    public void A_backup_offers_the_logs_under_gitberths_data_unticked()
    {
        var options = new GitberthOptions { DataDir = _dir };
        Assert.Null(Backup.BackupInventory.LogsBytes(options));
        File.WriteAllBytes(Path.Combine(_dir, "logs.db"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(_dir, "logs.db-wal"), new byte[100]);
        Assert.Equal(4196, Backup.BackupInventory.LogsBytes(options));
        Assert.Contains("logs.db", Backup.BackupPaths.AllDataFiles);
        Assert.DoesNotContain("logs.db", Backup.BackupPaths.DataFiles);
        // Ticked in the automatic backups' list, it's kept as an addition (the list leaves it out by default).
        var items = new List<Backup.BackupItem>
        {
            new(Backup.BackupInventory.GitberthItem, Backup.BackupItemKind.GitberthData, "Gitberth's data", null, 1, true, true, null),
            new(Backup.BackupInventory.LogsItem, Backup.BackupItemKind.GitberthData, "App logs", null, 4196, false, false, Backup.BackupInventory.GitberthItem),
        };
        Assert.DoesNotContain(Backup.BackupInventory.LogsItem, Backup.AutoBackupRules.Ticked(items, [], []));
        Assert.Contains(Backup.BackupInventory.LogsItem, Backup.AutoBackupRules.Ticked(items, [], [Backup.BackupInventory.LogsItem]));
    }
}
