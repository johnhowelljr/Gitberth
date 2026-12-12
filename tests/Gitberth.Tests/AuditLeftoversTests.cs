using System.Net;
using System.Security.Claims;
using Gitberth.Audit;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Docker;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The audit log where it's rarely tested: what every docker command and Engine API call Gitberth makes is expected to
/// cause, Docker's own events in the words an entry uses, the event follower when Docker refuses it or the apps can't be
/// read, and the log itself closing with entries the file never took, a listener or a logger that throws, a writer held
/// far behind, a file from a newer Gitberth, and the daily prune failing.
/// </summary>
public sealed class AuditLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-audit-left-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _owned = [];

    public AuditLeftoversTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- What each command is expected to cause ----

    private static (string Type, bool Any, string Subjects) S(ExpectedChanges.Spec s) => (s.Type, s.Any, string.Join(",", s.Subjects));

    [Fact]
    public void Every_docker_command_gitberth_runs_expects_the_events_it_causes()
    {
        static List<(string, bool, string)> Cli(params string[] args) => ExpectedChanges.CliExpectations(args).Select(S).ToList();

        Assert.Empty(Cli("builder", "prune"));
        Assert.Equal([("container", true, ""), ("image", true, ""), ("network", true, ""), ("volume", true, "")], Cli("system", "prune", "-f"));
        Assert.Empty(Cli("system", "df"));
        Assert.Equal([("image", true, "")], Cli("rmi", "nginx:1"));
        Assert.Equal([("container", false, "web")], Cli("kill", "web"));
        Assert.Equal([("container", false, "web")], Cli("pause", "web"));
        Assert.Equal([("container", false, "web")], Cli("unpause", "web"));
        Assert.Equal([("container", true, "")], Cli("container", "prune", "-f"));
        Assert.Equal([("image", true, "")], Cli("load", "-i", "x.tar"));
        Assert.Equal([("image", true, "")], Cli("image", "import", "x.tar"));
        Assert.Equal([("network", false, "backend")], Cli("network", "rm", "backend"));
        Assert.Equal([("network", false, "backend")], Cli("network", "disconnect", "backend", "web"));
        Assert.Empty(Cli("network", "disconnect"));
        Assert.Equal([("network", true, "")], Cli("network", "prune", "-f"));
        Assert.Equal([("volume", false, "data")], Cli("volume", "create", "--name", "data"));
        Assert.Equal([("volume", false, "data")], Cli("volume", "create", "data"));
        Assert.Equal([("volume", true, "")], Cli("volume", "create"));
        Assert.Equal([("volume", true, "")], Cli("volume", "prune", "-f"));
        // Without -p, Compose may touch anything of each kind; and a build makes buildx's own builder where BuildKit isn't the
        // engine's own (Podman).
        Assert.Equal([("container", true, ""), ("network", true, ""), ("volume", true, ""), ("image", true, ""),
            ("container", false, "buildx_buildkit_default"), ("volume", false, "buildx_buildkit_default_state")], Cli("compose", "up", "-d"));
        // After --, everything is a name, dashes and all; a run without --name expects any container.
        Assert.Equal([("container", false, "-odd,web")], Cli("rm", "--", "-odd", "web"));
        Assert.Equal(("container", true, ""), Cli("run", "-d", "nginx")[0]);
    }

    [Fact]
    public void Every_engine_api_call_gitberth_makes_expects_the_events_it_causes()
    {
        static List<(string, bool, string)> Api(HttpMethod method, string path, string? body = null) =>
            ExpectedChanges.ApiExpectations(method, path, body is null ? null : System.Text.Json.Nodes.JsonNode.Parse(body)).Select(S).ToList();

        Assert.Equal([("container", true, "")], Api(HttpMethod.Post, "/containers/prune"));
        Assert.Equal([("container", false, "web")], Api(HttpMethod.Post, "/containers/web/kill"));
        Assert.Equal([("container", false, "web")], Api(HttpMethod.Post, "/containers/web/restart?t=10"));
        // A rename that doesn't say the new name expects the old one's events only.
        Assert.Equal([("container", false, "web")], Api(HttpMethod.Post, "/containers/web/rename"));
        Assert.Equal([("network", true, "")], Api(HttpMethod.Post, "/networks/prune"));
        Assert.Equal([("network", false, "backend")], Api(HttpMethod.Delete, "/networks/backend"));
        Assert.Equal([("image", true, "")], Api(HttpMethod.Post, "/images/load?quiet=1"));
        Assert.Equal([("image", true, "")], Api(HttpMethod.Post, "/images/nginx/tag?repo=x&tag=1"));
        Assert.Equal([("image", true, "")], Api(HttpMethod.Post, "/commit?container=web"));
        Assert.Equal([("volume", true, "")], Api(HttpMethod.Post, "/volumes/prune"));
    }

    [Fact]
    public void An_expectation_of_anything_of_a_type_covers_its_events_but_not_by_name()
    {
        var expected = new ExpectedChanges();
        using (expected.ExpectAny("image", ExpectedChanges.ImageRemove))
        {
            var untag = DockerChange.Parse("""{"Type":"image","Action":"untag","Actor":{"ID":"sha256:abc","Attributes":{"name":"nginx:1"}},"time":"""
                + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + "}")!;
            Assert.True(expected.Matches(untag));
            Assert.False(expected.MatchesByName(untag));
        }
    }

    // ---- Docker's events in the log's words ----

    private static DockerChange Event(string type, string action, string id, string name, int second) =>
        DockerChange.Parse("{\"Type\":\"" + type + "\",\"Action\":\"" + action + "\",\"Actor\":{\"ID\":\"" + id + "\",\"Attributes\":{\"name\":\"" + name + "\"}},\"time\":"
            + (1763121600 + second) + "}")!;

    [Fact]
    public void A_pause_an_unpause_and_an_action_gitberth_has_no_words_for_are_said_as_they_are()
    {
        var changes = OutsideChangeBuffer.CollapseContainer(
        [
            Event("container", "pause", "c0ffee", "web", 0), Event("container", "unpause", "c0ffee", "web", 1), Event("container", "exec_die", "c0ffee", "web", 2),
        ]);
        Assert.Equal(["Paused outside Gitberth: web.", "Unpaused outside Gitberth: web.", "exec_die outside Gitberth: web."], changes.Select(c => c.Summary));
        Assert.Equal(["docker.container.paused", "docker.container.unpaused", "docker.container.exec_die"], changes.Select(c => c.Action));
    }

    [Fact]
    public void An_images_untag_load_import_and_other_events_are_said_as_they_are()
    {
        foreach (var (action, said, verb) in new[]
        {
            ("untag", "Took the tag nginx:1 off an image outside Gitberth.", "untagged"),
            ("load", "Loaded the image nginx:1 outside Gitberth.", "loaded"),
            ("import", "Imported the image nginx:1 outside Gitberth.", "imported"),
            ("prune", "Changed the image nginx:1 outside Gitberth.", "prune"),
        })
        {
            var change = Assert.Single(OutsideChangeBuffer.CollapseImage([Event("image", action, "sha256:abc", "nginx:1", 0)]));
            Assert.Equal((said, $"docker.image.{verb}"), (change.Summary, change.Action));
        }
    }

    // ---- The follower ----

    private sealed class Answers(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}"""));
            return Task.FromResult(answer(request, path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path));
        }
    }

    private (OutsideChanges Follower, AuditLog Audit, LogLines<OutsideChanges> Log) Follower(Func<HttpRequestMessage, string, HttpResponseMessage> answer, ImageKit.Db db)
    {
        var audit = new AuditLog();
        var log = new LogLines<OutsideChanges>();
        var follower = new OutsideChanges(TestEngines.Home(api: new DockerApi("tcp://127.0.0.1:2375", new Answers(answer))), new ExpectedChanges(), audit,
            new GitberthOptions { DataDir = _dir }, db, log) { RetryAfter = TimeSpan.FromMilliseconds(20) };
        return (follower, audit, log);
    }

    [Fact]
    public async Task Docker_refusing_the_events_is_said_once_while_it_lasts_and_a_stop_ends_the_wait_before_the_next_try()
    {
        using var db = new ImageKit.Db();
        var tries = 0;
        // Refused three times, then a stream that stays open (nothing happens) until the stop.
        var (follower, _, log) = Follower((_, _) => Interlocked.Increment(ref tries) <= 3
            ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is restarting")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream()) }, db);

        await follower.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Volatile.Read(ref tries) >= 4, "a fourth try");
        await follower.StopAsync(CancellationToken.None);

        Assert.Single(log.All, l => l.Contains("stopped following Docker's events", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stop_during_the_wait_before_the_next_try_ends_the_follower()
    {
        using var db = new ImageKit.Db();
        var log = new LogLines<OutsideChanges>();
        using var slow = new OutsideChanges(TestEngines.Home(api: new DockerApi("tcp://127.0.0.1:2375", new Answers((_, _) => EngineAnswers.Error(HttpStatusCode.InternalServerError, "no")))),
            new ExpectedChanges(), new AuditLog(), new GitberthOptions { DataDir = _dir }, db, log);

        await slow.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => log.Has("stopped following Docker's events"), "the refusal said");
        // Ten seconds before the next try: the stop doesn't wait for them.
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await slow.StopAsync(CancellationToken.None);
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(9));
    }

    // A response body that never ends until it's disposed: Docker's event stream with nothing happening.
    private sealed class HeldStream : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await _closed.Task.WaitAsync(ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task A_change_seen_while_the_apps_cant_be_read_is_still_recorded_and_the_stream_ending_waits_to_follow_again()
    {
        using var db = new ImageKit.Db();
        await using (var ctx = db.CreateDbContext()) await ctx.Database.ExecuteSqlRawAsync("ALTER TABLE Apps RENAME TO AppsGone");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var served = 0;
        var (follower, audit, log) = Follower((_, path) =>
        {
            if (path != "/events") return EngineAnswers.Error(HttpStatusCode.NotFound, "no");
            // One tag Gitberth didn't expect, then the stream ends (as when Docker restarts); the next one stays open.
            return Interlocked.Increment(ref served) == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Type":"image","Action":"tag","Actor":{"ID":"sha256:feed","Attributes":{"name":"acme/web:2"}},"time":""" + now + "}\n"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream()) };
        }, db);

        await follower.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => audit.Entries.Any(e => e.Action == "docker.image.tagged"), "the tag recorded");
        await Eventually.UntilAsync(() => Volatile.Read(ref served) >= 2, "the events followed again");
        await follower.StopAsync(CancellationToken.None);

        var entry = audit.Entries.Single(e => e.Action == "docker.image.tagged");
        Assert.Equal(("Tagged an image acme/web:2 outside Gitberth.", null), (entry.Summary, entry.AppName));
        Assert.Equal(2, served);
        Assert.DoesNotContain(log.All, l => l.StartsWith("Warning", StringComparison.Ordinal));
    }

    // ---- The log ----

    private sealed class ThrowingLogger : ILogger<AuditLog>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("the log is gone");
    }

    private AuditLog FileLog(ILogger<AuditLog> logger, Func<Task>? beforeBatch = null, Func<AuditDraft, Exception?>? fault = null, TimeProvider? time = null)
    {
        var log = new AuditLog(new GitberthOptions { DataDir = _dir }, logger)
        {
            RetryCap = TimeSpan.FromSeconds(30), BeforeBatch = beforeBatch, StoreFault = fault, Time = time ?? TimeProvider.System,
        };
        _owned.Add(log);
        return log;
    }

    [Fact]
    public void A_change_recorded_after_the_log_closed_is_said_and_a_logger_that_throws_never_breaks_the_change()
    {
        var lines = new LogLines<AuditLog>();
        var log = FileLog(lines);
        log.Dispose();
        log.Record(new AuditEntry("app.started", "Started web."));
        Assert.Contains(lines.All, l => l.Contains("The audit log is closed; this change wasn't recorded: app.started", StringComparison.Ordinal));

        // A broken entry with a logger that throws as well: Record still returns.
        var broken = new AuditLog(new GitberthOptions { DataDir = Path.Combine(_dir, "b") }, new ThrowingLogger());
        _owned.Add(broken);
        Directory.CreateDirectory(Path.Combine(_dir, "b"));
        broken.Record(null!);
        Assert.Equal(0, broken.Pending);
    }

    [Fact]
    public async Task A_listener_that_throws_doesnt_stop_the_others_and_an_empty_log_says_theres_nothing_to_check()
    {
        var log = new AuditLog();
        var heard = 0;
        log.Recorded += _ => throw new InvalidOperationException("a page that's gone");
        log.Recorded += _ => heard++;

        Assert.Equal((true, "The log is empty: there's nothing to check yet."), await log.VerifyAsync() is var v ? (v.Ok, v.Message) : default);
        log.Record(new AuditEntry("app.started", "Started web.") { AppId = 3 });
        log.Record(new AuditEntry("app.started", "Started api.") { AppId = 4 });

        Assert.Equal(2, heard);
        Assert.Equal(["Started web."], (await log.QueryAsync(new AuditQuery { AppId = 3 })).Entries.Select(e => e.Summary));
        Assert.Null(log.StoreFault);
        Assert.Empty(AuditStore.ParseChanges("[not json"));
    }

    [Fact]
    public async Task A_writer_held_far_behind_warns_and_a_flush_or_a_stop_that_cant_wait_says_so()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new LogLines<AuditLog>();
        var log = FileLog(lines, beforeBatch: () => gate.Task);
        for (var i = 0; i < AuditLog.QueueWarning; i++) log.Record(new AuditEntry("app.started", $"Started web {i}."));
        Assert.Contains(lines.All, l => l.Contains($"The audit log is {AuditLog.QueueWarning} entries behind", StringComparison.Ordinal));

        using var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.False(await log.FlushAsync(TimeSpan.FromMinutes(1), soon.Token));
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await log.StopAsync(stopped.Token);
        Assert.Contains(lines.All, l => l.Contains($"Gitberth stopped with {AuditLog.QueueWarning} audit entries not written yet (still writing)", StringComparison.Ordinal));

        gate.SetResult();
        Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task While_gitberth_stops_a_file_that_refuses_is_tried_again_every_half_second_until_it_takes_them()
    {
        var clock = new HeldClock();
        var failing = true;
        var log = FileLog(NullLogger<AuditLog>.Instance, fault: _ => Volatile.Read(ref failing) ? new IOException("the disk is failing") : null, time: clock);
        log.Record(new AuditEntry("app.started", "Started web."));
        var first = await clock.NextWaitAsync();
        Assert.Equal(TimeSpan.FromSeconds(2), first.Due);

        var stop = log.StopAsync(CancellationToken.None);
        var stopping = await clock.NextWaitAsync();
        Assert.Equal((true, TimeSpan.FromMilliseconds(500)), (first.Cancelled, stopping.Due));
        Volatile.Write(ref failing, false);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await stop;

        Assert.Equal(0, log.Pending);
        Assert.Equal(["Started web."], log.Entries.Select(e => e.Summary));
    }

    [Fact]
    public async Task A_log_that_closes_while_the_file_refuses_an_entry_stops_waiting_for_it()
    {
        var clock = new HeldClock();
        var lines = new LogLines<AuditLog>();
        // Not the file's own failure: tried as a whole three times, then on its own, where the log closes.
        var log = FileLog(lines, fault: _ => new InvalidOperationException("the entry can't be stored"), time: clock);
        log.Record(new AuditEntry("app.started", "Started web."));
        clock.Advance((await clock.NextWaitAsync()).Due);
        clock.Advance((await clock.NextWaitAsync()).Due);
        var alone = await clock.NextWaitAsync();
        Assert.Equal(TimeSpan.FromSeconds(1), alone.Due);

        // Dispose waits up to 10 s for the writer, then closes the log under it.
        await Task.Run(log.Dispose);

        Assert.True(alone.Cancelled);
        Assert.Equal(1, log.Pending);
    }

    [Fact]
    public void A_writer_that_failed_on_its_own_doesnt_stop_the_log_closing()
    {
        var log = FileLog(NullLogger<AuditLog>.Instance, beforeBatch: () => throw new InvalidOperationException("the writer broke"));
        log.Record(new AuditEntry("app.started", "Started web."));

        // Its writer has failed (or fails while it's waited for): the wait says so, and closing goes on.
        log.Dispose();

        Assert.Equal(1, log.Pending);
    }

    [Fact]
    public async Task The_app_logos_kinds_are_kept_as_they_were_when_the_apps_cant_be_read()
    {
        var readAt = typeof(AppKinds).GetField("readAt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var asked = new FailingFactory();
        // Other tests read the kinds too: tried until this read is the one that goes to the database.
        for (var i = 0; i < 100 && asked.Count == 0; i++)
        {
            readAt.SetValue(null, DateTime.MinValue);
            var kinds = await AppKinds.LoadAsync(asked);
            Assert.NotNull(kinds);
        }
        Assert.True(asked.Count > 0);
    }

    private sealed class FailingFactory : IDbContextFactory<GitberthDb>
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public GitberthDb CreateDbContext()
        {
            Interlocked.Increment(ref _count);
            throw new InvalidOperationException("the database can't be opened");
        }
    }

    [Fact]
    public async Task A_file_from_a_newer_gitberth_is_refused_rather_than_written_over()
    {
        var path = Path.Combine(_dir, "newer.db");
        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            await cmd.ExecuteNonQueryAsync();
        }
        using var store = AuditStore.AtFile(path);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(CancellationToken.None));
        Assert.Contains("from a newer Gitberth (schema 99", refused.Message);
    }

    [Fact]
    public async Task A_daily_prune_that_fails_is_said_and_tried_again_the_next_day()
    {
        var log = FileLog(NullLogger<AuditLog>.Instance);
        log.Record(new AuditEntry("app.started", "Started web."));
        Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(30)));
        await using (var connection = new SqliteConnection($"Data Source={log.FilePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "ALTER TABLE entries RENAME TO entries_gone";
            await cmd.ExecuteNonQueryAsync();
        }
        var lines = new LogLines<AuditMaintenance>();
        using var maintenance = new AuditMaintenance(log, new AuditSettings(null!, log), lines) { FirstWait = TimeSpan.Zero };

        await maintenance.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => lines.Has("Couldn't prune the audit log; trying again tomorrow"), "the failed prune said");
        await maintenance.StopAsync(CancellationToken.None);
    }

    // ---- A page's circuit ----

    private sealed class Auth(Func<Task<AuthenticationState>> state) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => state();
    }

    [Fact]
    public async Task What_a_signed_out_circuit_sends_runs_without_an_actor_even_when_its_sign_in_isnt_set_yet()
    {
        var anonymous = new AuditCircuitHandler(new Auth(() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())))), new HttpContextAccessor());
        var notYet = new AuditCircuitHandler(new Auth(() => throw new InvalidOperationException("Do not call GetAuthenticationStateAsync outside of the DI scope")),
            new HttpContextAccessor());
        foreach (var handler in new[] { anonymous, notYet })
        {
            AuditActor? seen = AuditActor.Gitberth;
            await handler.CreateInboundActivityHandler(_ =>
            {
                seen = AuditScope.Current == AuditActor.Gitberth ? null : AuditScope.Current;
                return Task.CompletedTask;
            })(null!);
            Assert.Null(handler.Actor);
            Assert.Null(seen);
        }
    }
}
