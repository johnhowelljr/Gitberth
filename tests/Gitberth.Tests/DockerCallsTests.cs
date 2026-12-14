using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Health;
using Gitberth.Keeper;
using Gitberth.Logs;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Gitberth's calls to Docker counted (Docker/DockerCalls.cs): by what was called and by who called, in 10-minute windows
/// that go to the log at Debug and to Settings › System; every call of the Engine API client and the CLI; and the
/// background loops that name their calls.
/// </summary>
public sealed class DockerCallsTests
{
    private static DockerCallCount C(string caller, string call, long count) => new(caller, call, count);

    private static readonly DateTime Ten = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    // ---- Counting ----

    [Fact]
    public async Task Each_call_counts_under_the_caller_its_flow_names_and_what_the_flow_starts_carries_the_name()
    {
        var calls = new DockerCalls();
        calls.Count("GET version");
        using (DockerCalls.As("stats"))
        {
            calls.Count("GET containers/json");
            await Task.Run(() => calls.Count("GET containers/json"));
            using (DockerCalls.As("logs")) calls.Count("GET containers/{id}/json");
            calls.Count("GET containers/{id}/stats");
        }
        calls.Count("docker ps");

        Assert.Equal([C("logs", "GET containers/{id}/json", 1), C("other", "GET version", 1), C("other", "docker ps", 1),
            C("stats", "GET containers/json", 2), C("stats", "GET containers/{id}/stats", 1)], calls.Current.Calls);
        Assert.Equal(DockerCalls.Other, DockerCalls.Caller);
    }

    [Fact]
    public async Task A_requests_calls_count_as_the_webs()
    {
        var calls = new DockerCalls();

        await DockerCalls.Middleware(new Microsoft.AspNetCore.Http.DefaultHttpContext(), _ =>
        {
            calls.Count("GET containers/json");
            return Task.CompletedTask;
        });
        calls.Count("GET version");

        Assert.Equal([C("other", "GET version", 1), C("web", "GET containers/json", 1)], calls.Current.Calls);
    }

    [Theory]
    [InlineData("GET", "/v1.56/containers/json?all=true", "GET containers/json")]
    [InlineData("GET", "/v1.56/containers/4f1c2e/json", "GET containers/{id}/json")]
    [InlineData("GET", "/v1.56/containers/4f1c2e/stats?stream=false&one-shot=true", "GET containers/{id}/stats")]
    [InlineData("POST", "/v1.56/containers/create?name=web", "POST containers/create")]
    [InlineData("DELETE", "/v1.56/containers/web?force=false", "DELETE containers/{id}")]
    [InlineData("GET", "/version", "GET version")]
    [InlineData("GET", "/v1.56/events?since=1.0&filters=%7B%7D", "GET events")]
    [InlineData("GET", "/v1.56/images/ghcr.io%2Facme%2Fweb%3A1/json", "GET images/{id}/json")]
    [InlineData("POST", "/v1.56/images/load?quiet=1", "POST images/load")]
    [InlineData("GET", "/v1.56/networks", "GET networks")]
    [InlineData("POST", "/v1.56/networks/gitberth/connect", "POST networks/{id}/connect")]
    [InlineData("POST", "v1.56/exec/9a8b/start", "POST exec/{id}/start")]
    [InlineData("GET", "/v1.56/distribution/nginx%3Alatest/json", "GET distribution/{id}/json")]
    // A reference with slashes of its own, as the registry check and image calls send it: one {id}, whatever the image.
    [InlineData("GET", "/v1.56/distribution/ghcr.io/acme/web:1/json", "GET distribution/{id}/json")]
    [InlineData("GET", "/v1.56/images/ghcr.io/acme/web:1/json", "GET images/{id}/json")]
    [InlineData("POST", "/v1.56/images/ghcr.io/acme/web:1/tag?repo=gitberth/web&tag=previous", "POST images/{id}/tag")]
    [InlineData("DELETE", "/v1.56/images/ghcr.io/acme/web:1?force=false", "DELETE images/{id}")]
    [InlineData("GET", "/vendor/thing", "GET vendor/thing")]
    public void An_endpoint_is_counted_without_its_version_its_query_or_the_thing_it_names(string method, string path, string counted) =>
        Assert.Equal(counted, DockerCalls.Endpoint(new HttpMethod(method), path));

    [Theory]
    [InlineData("ps -a --no-trunc --format {{json .}}", "docker ps")]
    [InlineData("container inspect --format {{.Id}} web", "docker container inspect")]
    [InlineData("network connect --alias db gitberth web", "docker network connect")]
    [InlineData("compose -p shop -f compose.yaml up -d", "docker compose")]
    [InlineData("image --help", "docker image")]
    [InlineData("volume", "docker volume")]
    [InlineData("", "docker")]
    public void A_cli_command_is_counted_by_its_command(string line, string counted) =>
        Assert.Equal(counted, DockerCalls.Command(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public void Rolling_ends_the_window_under_way_keeps_it_as_the_last_one_and_starts_an_empty_one()
    {
        var clock = new HeldClock();
        var calls = new DockerCalls(clock);
        var start = clock.GetUtcNow().UtcDateTime;
        Assert.Null(calls.Last);
        calls.Count("GET containers/json");
        clock.Advance(TimeSpan.FromMinutes(10));

        var ended = calls.Roll();

        Assert.Same(ended, calls.Last);
        Assert.Equal((start, start.AddMinutes(10), 1L), (ended.From, ended.To, ended.Total));
        Assert.Equal(0.1, ended.PerMinute, 3);
        Assert.Empty(calls.Current.Calls);
        Assert.Equal(ended.To, calls.Current.From);
    }

    [Fact]
    public void The_summary_says_the_calls_by_caller_and_by_call_most_first_and_the_line_says_them_a_minute()
    {
        var window = new DockerCallWindow(Ten, Ten.AddMinutes(10),
        [
            C("logs", "GET containers/json", 120), C("other", "docker ps", 40), C("stats", "GET containers/json", 120),
            C("stats", "GET containers/{id}/stats", 3600), C("web", "GET containers/{id}/json", 2),
        ]);

        Assert.Equal("Docker calls from 10:00:00 to 10:10:00: 3,882 (388.2 a minute). By caller: stats 3,720 (GET containers/{id}/stats 3,600, "
            + "GET containers/json 120); logs 120 (GET containers/json 120); other 40 (docker ps 40); web 2 (GET containers/{id}/json 2). "
            + "By call: GET containers/{id}/stats 3,600; GET containers/json 240; docker ps 40; GET containers/{id}/json 2.", window.Summary());
        Assert.Equal("388.2 a minute (stats 372, logs 12, other 4, web 0.2)", window.Line());
    }

    [Fact]
    public void A_line_names_the_four_busiest_callers_and_the_rest_together_and_an_empty_window_only_its_rate()
    {
        var busy = new DockerCallWindow(Ten, Ten.AddMinutes(10), [C("a", "x", 60), C("b", "x", 50), C("c", "x", 40), C("d", "x", 30), C("e", "x", 20), C("f", "x", 10)]);
        Assert.Equal("21 a minute (a 6, b 5, c 4, d 3, the rest 3)", busy.Line());

        var empty = new DockerCallWindow(Ten, Ten.AddMinutes(10), []);
        Assert.Equal("0 a minute", empty.Line());
        Assert.Equal("Docker calls from 10:00:00 to 10:10:00: 0 (0 a minute).", empty.Summary());

        // Under a second long: the calls themselves, not a rate a minute.
        Assert.Equal(3, new DockerCallWindow(Ten, Ten, [C("a", "x", 3)]).PerMinute);
    }

    // ---- What counts them ----

    [Fact]
    public async Task The_engine_api_client_counts_every_request_it_sends_the_event_stream_and_the_log_follows_included()
    {
        var calls = new DockerCalls();
        var api = new DockerApi("unix:///var/run/docker.sock", new HostEngine(), calls);
        using (DockerCalls.As("stats"))
        {
            await api.ListAllAsync();
            await api.ListAllAsync();
            await api.InspectContainerAsync("postgres");
        }
        // The stand-in has neither: each is a 404, counted all the same.
        await Assert.ThrowsAsync<DockerApiException>(async () => { await foreach (var _ in api.StreamEventsAsync(DateTime.UtcNow)) { } });
        await Assert.ThrowsAsync<DockerApiException>(() => api.FollowLogsAsync("postgres", DateTime.UtcNow));

        Assert.Equal([C("other", "GET containers/{id}/logs", 1), C("other", "GET events", 1), C("stats", "GET containers/json", 2),
            C("stats", "GET containers/{id}/json", 1), C("stats", "GET version", 1)], calls.Current.Calls);
        api.Dispose();
    }

    [Fact]
    public async Task A_terminal_counts_its_exec_and_the_connection_docker_hands_over()
    {
        // The engine's own port, on loopback: it hands the connection over (101) for exec's start.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var handOver = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) > 0) head.Append((char)one[0]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"));
            // Until Gitberth hangs up.
            while (await stream.ReadAsync(one) > 0) { }
        });
        var engine = new EngineAnswers((_, path, _) => Task.FromResult(path == "/containers/web/exec"
            ? EngineAnswers.Json("""{"Id":"e1"}""", HttpStatusCode.Created) : EngineAnswers.Error(HttpStatusCode.NotFound, "no")));
        var calls = new DockerCalls();
        var api = new DockerApi($"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", engine, calls);

        using (DockerCalls.As(DockerCalls.Web))
            await using (await api.OpenTerminalAsync("web", ["sh"], null, 80, 24)) { }
        await handOver.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([C("web", "GET version", 1), C("web", "POST containers/{id}/exec", 1), C("web", "POST exec/{id}/start", 1)], calls.Current.Calls);
        api.Dispose();
    }

    [Fact]
    public async Task The_cli_counts_each_command_it_runs()
    {
        var calls = new DockerCalls();
        var engine = new HostEngine();
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }, calls: calls) { Runner = engine.RunAsync };

        using (DockerCalls.As("down-page")) await cli.ListContainersAsync(managedOnly: false);
        await cli.StartedAtAsync("postgres");

        Assert.Equal([C("down-page", "docker ps", 1), C("other", "docker container inspect", 1)], calls.Current.Calls);
    }

    [Fact]
    public async Task Every_ten_minutes_the_window_that_ended_goes_to_the_log_at_debug_and_becomes_the_last_one()
    {
        var clock = new HeldClock();
        var calls = new DockerCalls(clock);
        var log = new LogLines<DockerCallLog>();
        using var service = new DockerCallLog(calls, log, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(TimeSpan.FromMinutes(10), (await clock.NextWaitAsync()).Due);
            using (DockerCalls.As("stats")) calls.Count("GET containers/json");
            clock.Advance(TimeSpan.FromMinutes(10));
            await Eventually.UntilAsync(() => log.All.Count == 1, "the window's summary in the log");

            Assert.Equal("Debug: Docker calls from 12:00:00 to 12:10:00: 1 (0.1 a minute). By caller: stats 1 (GET containers/json 1). "
                + "By call: GET containers/json 1.", log.All[0]);
            Assert.Equal(1, calls.Last!.Total);
            Assert.Empty(calls.Current.Calls);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task With_debug_off_nothing_is_written_and_the_window_still_rolls_for_settings()
    {
        var clock = new HeldClock();
        var calls = new DockerCalls(clock);
        var log = new Quiet();
        using var service = new DockerCallLog(calls, log, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await clock.NextWaitAsync();
            calls.Count("GET containers/json");
            clock.Advance(TimeSpan.FromMinutes(10));
            await Eventually.UntilAsync(() => calls.Last is not null, "the window rolled");

            Assert.Equal(1, calls.Last!.Total);
            Assert.Equal(0, log.Written);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // A log with Debug off, which counts what's written to it all the same.
    private sealed class Quiet : ILogger<DockerCallLog>
    {
        public int Written;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel > LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Interlocked.Increment(ref Written);
    }

    // ---- The loops name their calls ----

    [Fact]
    public async Task A_stats_sample_counts_as_the_stats_loops()
    {
        using var rig = new AppsRig();
        rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        var calls = new DockerCalls();
        var api = new DockerApi("unix:///var/run/docker.sock", rig.Engine, calls);
        var stats = new ContainerStatsCollector(TestEngines.Of(api: api), rig.Health, rig.Store, rig.Events, NullLogger<ContainerStatsCollector>.Instance);

        await stats.SampleAsync(CancellationToken.None);

        var window = calls.Current;
        Assert.Equal(["stats"], window.ByCaller().Select(c => c.Caller));
        Assert.Equal(1, window.Calls.Single(c => c.Call == "GET containers/json").Count);
        Assert.Contains(window.Calls, c => c.Call == "GET containers/{id}/stats");
    }

    [Fact]
    public async Task A_look_for_logs_its_follows_and_a_start_it_hears_of_count_as_the_log_collectors()
    {
        using var rig = new AppsRig();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspected = 0;
        HttpResponseMessage Inspect()
        {
            Interlocked.Increment(ref inspected);
            return EngineAnswers.Json(
                """{"Id":"dddddddddddd4","Created":"2026-11-28T21:00:00Z","State":{"StartedAt":"2026-11-28T21:00:01Z"},"Config":{"Tty":false,"Image":"nginx","Labels":{}}}""");
        }
        var engine = new EngineAnswers((_, path, _) => Task.FromResult(path switch
        {
            "/containers/json" => EngineAnswers.Json("""[{"Id":"dddddddddddd4","Names":["/web"],"Image":"nginx","State":"running","Status":"Up","Labels":{}}]"""),
            "/containers/dddddddddddd4/json" => Inspect(),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldOpen(held.Task)) },
        }));
        var calls = new DockerCalls();
        var settings = new LogSettings(rig.Settings);
        var collector = new LogCollector(TestEngines.Of(api: new DockerApi("tcp://127.0.0.1:2375", engine, calls)), new LogStore(rig.Options), settings,
            new LogShipper(settings, rig.Http, NullLogger<LogShipper>.Instance), NullLogger<LogCollector>.Instance);
        try
        {
            await collector.LookAsync(CancellationToken.None);
            await Eventually.UntilAsync(() => Volatile.Read(ref inspected) == 1 && collector.Following == 1, "the follow started");

            // The event watcher hears the container start again: its handler runs in the watcher's flow.
            using (DockerCalls.As("events"))
                typeof(LogCollector).GetMethod("OnStarted", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(collector, ["web"]);
            await Eventually.UntilAsync(() => Volatile.Read(ref inspected) == 2, "the start looked at");

            Assert.Equal([C("logs", "GET containers/json", 1), C("logs", "GET containers/{id}/json", 2), C("logs", "GET containers/{id}/logs", 1),
                C("logs", "GET version", 1)], calls.Current.Calls);
        }
        finally
        {
            held.SetResult();
            await Eventually.UntilAsync(() => collector.Following == 0, "the follow ended");
            collector.Dispose();
        }
    }

    // A follow's body that stays open until the test lets it end.
    private sealed class HeldOpen(Task until) : Stream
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
    public async Task A_keep_running_pass_counts_as_the_keep_running_checks()
    {
        using var keeper = new KeeperRig();
        var calls = new DockerCalls();
        var api = new DockerApi("unix:///var/run/docker.sock", keeper.Rig.Engine, calls);
        var check = new AppKeeper(keeper.Rig.Db, TestEngines.Home(recreate: new DockerEngine(api)), keeper.Rig.Actions, keeper.Rig.ContainerLocks, keeper.Rig.Events, keeper.Notifier,
            keeper.Rig.Activity, keeper.Rig.Settings, keeper.Switch, keeper.Board, keeper.Rig.Options, NullLogger<AppKeeper>.Instance, keeper.Audit,
            expected: keeper.Expected);

        await check.PassAsync(new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc));

        Assert.Equal(["keep-running"], calls.Current.ByCaller().Select(c => c.Caller));
        Assert.Equal(1, calls.Current.Calls.Single(c => c.Call == "GET containers/json").Count);
    }

    [Fact]
    public async Task A_down_page_look_counts_as_the_down_watchers()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var calls = new DockerCalls();
        var cli = new DockerCli(rig.Options, calls: calls) { Runner = rig.Engine.RunAsync };
        var watcher = new DownWatcher(new DownStates(), rig.Domains, TestEngines.Home(cli: cli), rig.Events, rig.Db, NullLogger<DownWatcher>.Instance);

        await watcher.EvaluateAsync(CancellationToken.None);

        Assert.Equal([C("down-page", "docker ps", 1)], calls.Current.Calls);
    }

    [Fact]
    public async Task A_look_for_unhealthy_apps_counts_as_the_unhealthy_restarts()
    {
        await using var page = new PageRig();
        var calls = new DockerCalls();
        page.Services.AddSingleton(new DockerApi("unix:///var/run/docker.sock", page.Rig.Engine, calls));
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();

        await restarts.PassAsync(CancellationToken.None);

        Assert.Equal(["unhealthy"], calls.Current.ByCaller().Select(c => c.Caller));
        Assert.Equal(1, calls.Current.Calls.Single(c => c.Call == "GET containers/json").Count);
    }

    [Fact]
    public async Task Following_dockers_events_counts_as_the_event_watchers()
    {
        using var rig = new AppsRig();
        var calls = new DockerCalls();
        var api = new DockerApi("unix:///var/run/docker.sock", rig.Engine, calls);
        // The stand-in has no event stream: the watcher asks once, then waits to try again.
        var watcher = new ContainerEventWatcher(TestEngines.Home(api: api), rig.Store, NullLogger<ContainerEventWatcher>.Instance) { RetryAfter = TimeSpan.FromMinutes(5) };
        await watcher.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => calls.Current.Calls.Any(c => c.Call == "GET events"), "the stream asked for");
        }
        finally
        {
            await watcher.StopAsync(CancellationToken.None);
        }

        Assert.Equal([C("events", "GET events", 1), C("events", "GET version", 1)], calls.Current.Calls);
    }
}
