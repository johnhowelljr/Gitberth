using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Keeper;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The containers' list the background loops share (Docker/ContainerSnapshot.cs): no older than each caller allows, one
/// call for the callers who ask while it's read, stale after any change Docker's events tell of, kept only while the
/// events are followed, and a container's inspect kept until its next event. Each loop moved over to it (Health's stats,
/// the logs, the keep-running check, unhealthy restarts, the down page) still sees a change within its own interval, and
/// at once when Docker tells of it.
/// </summary>
public sealed class ContainerSnapshotTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static RunningContainer Box(string id, string name) => new(id, name, "nginx", "running", "Up", null, new Dictionary<string, string>());

    /// <summary>Docker's list as the test has it, each read counted; one can be held, or fail.</summary>
    private sealed class Lister
    {
        public int Reads;
        public List<RunningContainer> Now = [Box("a1", "web")];
        public TaskCompletionSource? Held;
        public Exception? Fails;

        public async Task<List<RunningContainer>> ListAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            if (Held is { } held) await held.Task;
            if (Fails is { } ex) throw ex;
            return [.. Now];
        }
    }

    // A snapshot whose events are followed (as the event watcher's stream does), on a clock of the test's.
    private static (ContainerSnapshot Snapshot, Lister Docker, HeldClock Clock) Followed()
    {
        var docker = new Lister();
        var clock = new HeldClock();
        var snapshot = new ContainerSnapshot(docker.ListAsync) { Time = clock };
        snapshot.StartedFollowing();
        return (snapshot, docker, clock);
    }

    // ---- The list ----

    [Fact]
    public async Task A_list_read_no_longer_ago_than_a_caller_allows_is_shared_and_an_older_one_is_read_again()
    {
        var (snapshot, docker, clock) = Followed();

        await snapshot.ListAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(5));
        await snapshot.ListAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, docker.Reads);

        // 6 seconds old: young enough for a loop of 30 seconds, not for one of 5.
        clock.Advance(TimeSpan.FromSeconds(1));
        await snapshot.ListAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, docker.Reads);
        await snapshot.ListAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, docker.Reads);
    }

    [Fact]
    public async Task While_the_events_arent_followed_nothing_is_kept_between_asks()
    {
        var docker = new Lister();
        var snapshot = new ContainerSnapshot(docker.ListAsync) { Time = new HeldClock() };

        await snapshot.ListAsync(Minute);
        await snapshot.ListAsync(Minute);
        Assert.False(snapshot.Following);
        Assert.Equal(2, docker.Reads);

        // Followed: kept. The stream ends: dropped, and nothing is kept until it follows again.
        snapshot.StartedFollowing();
        Assert.True(snapshot.Following);
        await snapshot.ListAsync(Minute);
        await snapshot.ListAsync(Minute);
        Assert.Equal(3, docker.Reads);
        snapshot.StoppedFollowing();
        await snapshot.ListAsync(Minute);
        await snapshot.ListAsync(Minute);
        Assert.Equal(5, docker.Reads);

        // Following again: what was kept before is stale, since whatever happened meanwhile wasn't heard of.
        snapshot.StartedFollowing();
        await snapshot.ListAsync(Minute);
        snapshot.StoppedFollowing();
        snapshot.StartedFollowing();
        await snapshot.ListAsync(Minute);
        Assert.Equal(7, docker.Reads);
    }

    [Fact]
    public async Task Callers_who_ask_while_a_list_is_read_share_that_one_call_followed_or_not()
    {
        var docker = new Lister { Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var snapshot = new ContainerSnapshot(docker.ListAsync) { Time = new HeldClock() };

        var asks = Enumerable.Range(0, 3).Select(_ => snapshot.ListAsync(TimeSpan.FromSeconds(5))).ToList();
        docker.Held.SetResult();
        var lists = await Task.WhenAll(asks);

        Assert.Equal(1, docker.Reads);
        Assert.All(lists, list => Assert.Same(lists[0], list));
        Assert.Equal("web", Assert.Single(lists[0]).Name);
    }

    [Fact]
    public async Task Each_change_docker_tells_of_makes_the_list_stale_and_events_that_change_nothing_dont()
    {
        var (snapshot, docker, _) = Followed();
        await snapshot.ListAsync(Minute);

        // A health check's run, an attach, a terminal's resize: the list says the same.
        foreach (var quiet in new[] { "exec_create", "exec_start", "exec_die", "attach", "detach", "resize", "top", "copy", "archive-path" })
            snapshot.Changed("a1", quiet);
        await snapshot.ListAsync(Minute);
        Assert.Equal(1, docker.Reads);

        var reads = 1;
        foreach (var change in new[] { "create", "start", "restart", "die", "kill", "stop", "oom", "pause", "unpause", "destroy", "rename", "update", "health_status" })
        {
            snapshot.Changed("b2", change);
            await snapshot.ListAsync(Minute);
            await snapshot.ListAsync(Minute);
            Assert.Equal(++reads, docker.Reads);
        }
    }

    [Fact]
    public async Task A_read_under_way_when_something_changes_isnt_given_to_those_who_ask_after_the_change()
    {
        var (snapshot, docker, _) = Followed();
        docker.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var before = snapshot.ListAsync(Minute);
        snapshot.Changed("b2", "create");
        var after = snapshot.ListAsync(Minute);
        Assert.Equal(2, docker.Reads);
        docker.Now = [Box("a1", "web"), Box("b2", "db")];
        docker.Held.SetResult();
        await Task.WhenAll(before, after);

        // The read after the change is the one kept.
        Assert.Equal(2, (await snapshot.ListAsync(Minute)).Count);
        Assert.Equal(2, docker.Reads);
    }

    [Fact]
    public async Task A_read_that_fails_fails_its_callers_and_the_next_ask_reads_again()
    {
        var (snapshot, docker, _) = Followed();
        docker.Fails = new DockerApiException(500, "the daemon is restarting");

        Assert.Equal("the daemon is restarting", (await Assert.ThrowsAsync<DockerApiException>(() => snapshot.ListAsync(Minute))).Message);
        docker.Fails = null;
        Assert.Single(await snapshot.ListAsync(Minute));
        Assert.Equal(2, docker.Reads);
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_read_to_the_others()
    {
        var (snapshot, docker, _) = Followed();
        docker.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();

        var givesUp = snapshot.ListAsync(Minute, stop.Token);
        var waits = snapshot.ListAsync(Minute);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givesUp);
        docker.Held.SetResult();

        Assert.Single(await waits);
        Assert.Equal(1, docker.Reads);
    }

    // ---- Inspects ----

    [Fact]
    public async Task An_inspect_is_kept_until_that_containers_next_event_and_only_while_the_events_are_followed()
    {
        var (snapshot, _, _) = Followed();
        var reads = 0;
        Task<JsonObject?> Read(string id, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id, ["State"] = new JsonObject { ["StartedAt"] = "2026-12-07T10:00:00Z" } });
        }

        var first = await snapshot.InspectAsync("a1", Minute, Read);
        var second = await snapshot.InspectAsync("a1", Minute, Read);
        Assert.Equal(1, reads);
        // Each caller reads its own copy.
        Assert.NotSame(first, second);
        Assert.Equal("2026-12-07T10:00:00Z", (string?)second!["State"]!["StartedAt"]);

        // Another container's change, or a health check's run in this one: still kept.
        snapshot.Changed("b2", "start");
        snapshot.Changed("a1", "exec_start");
        await snapshot.InspectAsync("a1", Minute, Read);
        Assert.Equal(1, reads);

        // Its own change: read again.
        snapshot.Changed("a1", "die");
        await snapshot.InspectAsync("a1", Minute, Read);
        Assert.Equal(2, reads);

        // The stream ends: nothing is kept.
        snapshot.StoppedFollowing();
        await snapshot.InspectAsync("a1", Minute, Read);
        await snapshot.InspectAsync("a1", Minute, Read);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task An_inspect_is_kept_no_longer_than_its_asker_allows_so_an_event_docker_never_sent_hides_nothing_for_longer()
    {
        var (snapshot, _, clock) = Followed();
        var reads = 0;
        Task<JsonObject?> Read(string id, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id });
        }

        // Asked for by one with a 5-second look, then by one with a 30-second pass: each takes it while it's young enough.
        await snapshot.InspectAsync("a1", TimeSpan.FromSeconds(5), Read);
        clock.Advance(TimeSpan.FromSeconds(4));
        await snapshot.InspectAsync("a1", TimeSpan.FromSeconds(5), Read);
        Assert.Equal(1, reads);
        clock.Advance(TimeSpan.FromSeconds(2));
        await snapshot.InspectAsync("a1", TimeSpan.FromSeconds(30), Read);
        Assert.Equal(1, reads);
        // Older than the look allows: read again, and kept from then.
        await snapshot.InspectAsync("a1", TimeSpan.FromSeconds(5), Read);
        Assert.Equal(2, reads);
        clock.Advance(TimeSpan.FromSeconds(31));
        await snapshot.InspectAsync("a1", TimeSpan.FromSeconds(30), Read);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task An_inspect_read_while_something_changed_or_of_a_container_not_there_isnt_kept_and_a_failure_is_the_callers()
    {
        var (snapshot, _, _) = Followed();
        var reads = 0;

        // Something changed while it was read: it could be from before the change.
        await snapshot.InspectAsync("a1", Minute, (id, _) =>
        {
            reads++;
            snapshot.Changed("b2", "start");
            return Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id });
        });
        await snapshot.InspectAsync("a1", Minute, (id, _) =>
        {
            reads++;
            return Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id });
        });
        Assert.Equal(2, reads);

        // Not there: asked again the next time.
        Assert.Null(await snapshot.InspectAsync("gone", Minute, (_, _) => Task.FromResult<JsonObject?>(null)));
        Assert.Equal("gone", (string?)(await snapshot.InspectAsync("gone", Minute, (id, _) => Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id })))!["Id"]);

        // The caller's own way to Docker, and its own failures.
        await Assert.ThrowsAsync<EngineException>(() => snapshot.InspectAsync("c3", Minute, (_, _) => throw new EngineException(0, "Docker didn't answer")));
    }

    // ---- Docker's event stream ----

    [Theory]
    [InlineData("""{"Type":"container","Action":"create","Actor":{"ID":"a1","Attributes":{"name":"web"}}}""", "a1", "create")]
    [InlineData("""{"Type":"container","Action":"health_status: unhealthy","Actor":{"ID":"a1"}}""", "a1", "health_status")]
    [InlineData("""{"Type":"container","Action":"exec_start: sh -c true","Actor":{"ID":"a1"}}""", "a1", "exec_start")]
    [InlineData("""{"status":"destroy","id":"a1"}""", "a1", "destroy")]
    // Podman's removal, as its Docker-compatible stream says it: Docker's destroy.
    [InlineData("""{"Type":"container","Action":"remove","Actor":{"ID":"a1","Attributes":{"image":"docker.io/library/redis:8","name":"cache"}},"status":"remove"}""", "a1", "destroy")]
    public void Each_line_of_the_event_stream_is_read_as_a_containers_change(string line, string id, string action) =>
        Assert.Equal<(string, string)?>((id, action), ContainerSnapshot.ChangeOf(line));

    [Theory]
    [InlineData("""{"Type":"network","Action":"connect","Actor":{"ID":"n1"}}""")]
    [InlineData("""{"Type":"container","Action":"start","Actor":{}}""")]
    [InlineData("""{"Type":"container","Actor":{"ID":"a1"}}""")]
    [InlineData("""["not","an","event"]""")]
    [InlineData("""{"Type":""")]
    [InlineData("")]
    public void A_line_that_isnt_a_containers_change_is_none(string line) => Assert.Null(ContainerSnapshot.ChangeOf(line));

    /// <summary>A body that sends the lines a test gives it, as they come, and ends when the test says.</summary>
    private sealed class LineStream : Stream
    {
        private readonly Channel<byte[]> _lines = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _at;

        public void Send(string line) => _lines.Writer.TryWrite(Encoding.UTF8.GetBytes(line + "\n"));

        public void End() => _lines.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_at >= _current.Length)
            {
                if (!await _lines.Reader.WaitToReadAsync(ct)) return 0;
                if (_lines.Reader.TryRead(out var next)) (_current, _at) = (next, 0);
            }
            var n = Math.Min(buffer.Length, _current.Length - _at);
            _current.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_event_stream_keeps_the_list_while_it_follows_makes_it_stale_at_each_change_and_drops_it_when_it_ends()
    {
        var events = new LineStream();
        var engine = new EngineAnswers((_, path, _) => Task.FromResult(path switch
        {
            "/containers/json" => EngineAnswers.Json("""[{"Id":"a1","Names":["/web"],"Image":"nginx","State":"running","Status":"Up","Labels":{}}]"""),
            "/events" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) },
            _ => EngineAnswers.Error(HttpStatusCode.NotFound, "no"),
        }));
        var api = engine.Api();
        int Lists()
        {
            lock (engine.Calls) return engine.Calls.Count(c => c == "GET /containers/json");
        }

        // Before the stream follows: every ask reads.
        await api.Containers.ListAsync(Minute);
        await api.Containers.ListAsync(Minute);
        Assert.Equal(2, Lists());

        var heard = new List<string>();
        var following = Task.Run(async () =>
        {
            await foreach (var e in api.StreamEventsAsync(DateTime.UtcNow))
                lock (heard) heard.Add($"{e.Action} {e.Name}");
        });
        await Eventually.UntilAsync(() => api.Containers.Following, "the stream followed");
        await api.Containers.ListAsync(Minute);
        await api.Containers.ListAsync(Minute);
        Assert.Equal(3, Lists());

        // A container made: no event the watcher keeps, but the list is stale all the same, before the start is heard.
        events.Send("""{"Type":"container","Action":"create","Actor":{"ID":"b2","Attributes":{"name":"db"}},"time":1765101600,"timeNano":1765101600000000000}""");
        events.Send("""{"Type":"container","Action":"exec_start: true","Actor":{"ID":"a1","Attributes":{"name":"web"}},"time":1765101600,"timeNano":1765101600100000000}""");
        events.Send("""{"Type":"container","Action":"start","Actor":{"ID":"b2","Attributes":{"name":"db"}},"time":1765101601,"timeNano":1765101601000000000}""");
        await Eventually.UntilAsync(() =>
        {
            lock (heard) return heard.Count > 0;
        }, "the start heard");
        lock (heard) Assert.Equal(["start db"], heard);
        await api.Containers.ListAsync(Minute);
        await api.Containers.ListAsync(Minute);
        Assert.Equal(4, Lists());

        // The stream ends: nothing is kept any more.
        events.End();
        await following.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(api.Containers.Following);
        await api.Containers.ListAsync(Minute);
        await api.Containers.ListAsync(Minute);
        Assert.Equal(6, Lists());
    }

    [Fact]
    public void A_containers_own_change_is_told_by_its_id_and_a_start_or_end_of_the_events_as_everything()
    {
        var snapshot = new ContainerSnapshot(_ => Task.FromResult(new List<RunningContainer>()));
        var told = new List<string>();
        // One handler that throws first: the others are still told, and the stream isn't stopped.
        snapshot.Stale += _ => throw new InvalidOperationException("a handler's own trouble");
        snapshot.Stale += id => told.Add(id ?? "everything");

        snapshot.StartedFollowing();
        snapshot.Changed("c1", "update");
        // A health check's run changes nothing kept.
        snapshot.Changed("c1", "exec_start");
        snapshot.Changed("c2", "die");
        // A change Gitberth made itself comes with an event of its own: nobody is told twice.
        snapshot.Touched();
        snapshot.Changed("c3", "health_status");
        snapshot.StoppedFollowing();

        Assert.Equal(["everything", "c1", "c2", "c3", "everything"], told);
    }

    // ---- The loops ----

    [Fact]
    public async Task Health_stats_sample_a_new_container_at_the_first_sample_after_docker_tells_of_it_and_without_that_within_a_minute()
    {
        using var rig = new AppsRig();
        rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        var clock = new HeldClock();
        rig.Api.Containers.Time = clock;
        rig.Api.Containers.StartedFollowing();
        await rig.Stats.SampleAsync(CancellationToken.None);
        bool Sampled(string name) => rig.Stats.Current.Containers.Any(c => c.Name == name);
        // Counted between samples, with no call to Docker under way.
        int Lists() => rig.Engine.Requests.Count(r => r.StartsWith("GET ", StringComparison.Ordinal) && r.EndsWith("/containers/json", StringComparison.Ordinal));
        var listed = Lists();

        // Made without its event heard yet: the list read at the last sample stands while it's younger than a minute, and
        // the samples in between (every 5 seconds) don't ask Docker for it again.
        rig.Engine.AddLike("postgres", "newcomer");
        clock.Advance(TimeSpan.FromSeconds(5));
        await rig.Stats.SampleAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(54));
        await rig.Stats.SampleAsync(CancellationToken.None);
        Assert.False(Sampled("newcomer"));
        Assert.Equal(listed, Lists());
        clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Stats.SampleAsync(CancellationToken.None);
        Assert.True(Sampled("newcomer"));

        // Its event heard: the very next sample.
        var id = rig.Engine.AddLike("postgres", "second");
        rig.Api.Containers.Changed(id, "start");
        await rig.Stats.SampleAsync(CancellationToken.None);
        Assert.True(Sampled("second"));
    }

    [Fact]
    public async Task The_logs_follow_a_new_container_at_the_first_look_after_docker_tells_of_it_and_without_that_within_a_minute()
    {
        using var rig = new AppsRig();
        var listed = new List<string> { Container("aaaaaaaaaaaa1", "web") };
        var engine = new EngineAnswers((_, path, _) => Task.FromResult(path switch
        {
            "/containers/json" => EngineAnswers.Json("[" + string.Join(",", listed) + "]"),
            _ when path.EndsWith("/json", StringComparison.Ordinal) => EngineAnswers.Json(
                """{"Created":"2026-11-28T21:00:00Z","State":{"StartedAt":"2026-11-28T21:00:01Z"},"Config":{"Tty":false,"Image":"nginx","Labels":{}}}"""),
            // Gone between the list and the follow: the follow ends quietly.
            _ => EngineAnswers.Error(HttpStatusCode.NotFound, "No such container"),
        }));
        var api = engine.Api();
        var clock = new HeldClock();
        api.Containers.Time = clock;
        api.Containers.StartedFollowing();
        var settings = new LogSettings(rig.Settings);
        var collector = new LogCollector(TestEngines.Of(api: api), new LogStore(rig.Options), settings, new LogShipper(settings, rig.Http, NullLogger<LogShipper>.Instance),
            NullLogger<LogCollector>.Instance);
        bool Followed(string id)
        {
            lock (engine.Calls) return engine.Calls.Contains($"GET /containers/{id}/logs");
        }

        await collector.LookAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Followed("aaaaaaaaaaaa1") && collector.Following == 0, "web followed");

        // Made without its event heard: the list read at the last look stands for a minute (Docker drops events for a reader
        // that falls behind), however often the logs look.
        listed.Add(Container("bbbbbbbbbbbb2", "newcomer"));
        clock.Advance(ContainerSnapshot.Followed - TimeSpan.FromSeconds(1));
        await collector.LookAsync(CancellationToken.None);
        Assert.False(Followed("bbbbbbbbbbbb2"));
        clock.Advance(TimeSpan.FromSeconds(2));
        await collector.LookAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Followed("bbbbbbbbbbbb2"), "the newcomer followed a minute later");

        // Its event heard: the very next look.
        listed.Add(Container("cccccccccccc3", "second"));
        api.Containers.Changed("cccccccccccc3", "start");
        await collector.LookAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Followed("cccccccccccc3"), "the second followed at once");
        await Eventually.UntilAsync(() => collector.Following == 0, "every follow ended");
        collector.Dispose();
    }

    private static string Container(string id, string name) =>
        "{\"Id\":\"" + id + "\",\"Names\":[\"/" + name + "\"],\"Image\":\"nginx\",\"State\":\"running\",\"Status\":\"Up\",\"Labels\":{}}";

    [Fact]
    public async Task The_keep_running_check_sees_a_stop_at_the_first_pass_after_docker_tells_of_it_and_without_that_within_a_minute()
    {
        using var k = new KeeperRig();
        var clock = new HeldClock();
        var reads = 0;
        var shared = new ContainerSnapshot(ct =>
        {
            Interlocked.Increment(ref reads);
            return k.Rig.Api.ListAllAsync(ct);
        }) { Time = clock };
        shared.StartedFollowing();
        var keeper = new AppKeeper(k.Rig.Db, TestEngines.Home(recreate: k.Engine), k.Rig.Actions, k.Rig.ContainerLocks, k.Rig.Events, k.Notifier, k.Rig.Activity, k.Rig.Settings,
            k.Switch, k.Board, k.Rig.Options, NullLogger<AppKeeper>.Instance, k.Audit, expected: k.Expected, containers: shared);
        var at = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        await keeper.PassAsync(at);
        Assert.Equal(KeepState.None, keeper.StatusOf(k.Rig.OrbId).State);

        // orb crashes, its event not heard yet: the list read at the first pass stands for a minute.
        k.Rig.Engine.SetExited("gb-orb", 1, at.AddSeconds(59));
        clock.Advance(TimeSpan.FromSeconds(59));
        await keeper.PassAsync(at.AddSeconds(59));
        Assert.Equal(KeepState.None, keeper.StatusOf(k.Rig.OrbId).State);
        clock.Advance(TimeSpan.FromSeconds(2));
        await keeper.PassAsync(at.AddSeconds(61));
        Assert.Equal(KeepState.Soon, keeper.StatusOf(k.Rig.OrbId).State);
        Assert.Equal(2, reads);

        // kanban crashes and Docker says so: the very next pass.
        k.Rig.Engine.SetExited("gb-kanban", 1, at.AddSeconds(62));
        shared.Changed((string)k.Rig.Engine.Inspect("gb-kanban")["Id"]!, "die");
        await keeper.PassAsync(at.AddSeconds(62));
        Assert.Equal(KeepState.Soon, keeper.StatusOf(k.Rig.KanbanId).State);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task The_keep_running_check_brings_back_a_container_whose_stop_docker_never_told_of_though_its_running_inspect_is_kept()
    {
        using var k = new KeeperRig();
        var clock = new HeldClock();
        var shared = new ContainerSnapshot(k.Rig.Api.ListAllAsync) { Time = clock };
        shared.StartedFollowing();
        var keeper = new AppKeeper(k.Rig.Db, TestEngines.Home(recreate: k.Engine), k.Rig.Actions, k.Rig.ContainerLocks, k.Rig.Events, k.Notifier, k.Rig.Activity, k.Rig.Settings,
            k.Switch, k.Board, k.Rig.Options, NullLogger<AppKeeper>.Instance, k.Audit, expected: k.Expected, containers: shared);
        var at = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        await keeper.PassAsync(at);
        Assert.Equal(KeepState.None, keeper.StatusOf(k.Rig.OrbId).State);

        // The logs start following orb 20 seconds on: its inspect, running, is kept.
        var orb = (string)k.Rig.Engine.Inspect("gb-orb")["Id"]!;
        clock.Advance(TimeSpan.FromSeconds(20));
        var kept = await shared.InspectAsync(orb, ContainerSnapshot.Followed, k.Engine.InspectContainerAsync);
        Assert.Equal("running", (string?)kept!["State"]!["Status"]);

        // orb crashes, and its die event never comes (Docker drops events for a reader that falls behind). At the first pass
        // the list is older than allows, it's read again; orb's stop is read afresh, not from the inspect kept 41 seconds
        // before, which still says it runs: so it's brought back.
        k.Rig.Engine.SetExited("gb-orb", 1, at.AddSeconds(55));
        clock.Advance(TimeSpan.FromSeconds(41));
        await keeper.PassAsync(at.AddSeconds(61));
        Assert.Equal(KeepState.Soon, keeper.StatusOf(k.Rig.OrbId).State);
    }

    [Fact]
    public async Task Unhealthy_restarts_see_a_container_turn_unhealthy_at_the_first_pass_after_docker_tells_of_it_and_without_that_within_a_minute()
    {
        await using var page = new PageRig();
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        var clock = new HeldClock();
        page.Rig.Api.Containers.Time = clock;
        page.Rig.Api.Containers.StartedFollowing();
        await restarts.PassAsync(CancellationToken.None);
        int Restarted(string name) => page.Rig.Engine.Commands.Count(c => c == $"restart -t 20 {name}");

        // Unhealthy, its health change not heard yet: the list read at the first pass stands for a minute.
        Unhealthy(page, "gb-orb");
        clock.Advance(ContainerSnapshot.Followed - TimeSpan.FromSeconds(1));
        await restarts.PassAsync(CancellationToken.None);
        Assert.Equal(0, Restarted("gb-orb"));
        clock.Advance(TimeSpan.FromSeconds(2));
        await restarts.PassAsync(CancellationToken.None);
        Assert.Equal(1, Restarted("gb-orb"));

        // Docker says kanban turned unhealthy: the very next pass.
        Unhealthy(page, "gb-kanban");
        page.Rig.Api.Containers.Changed((string)page.Rig.Engine.Inspect("gb-kanban")["Id"]!, "health_status");
        await restarts.PassAsync(CancellationToken.None);
        Assert.Equal(1, Restarted("gb-kanban"));
    }

    private static void Unhealthy(PageRig page, string name)
    {
        var listed = page.Rig.Engine.Listed(name);
        listed["State"] = "running";
        listed["Status"] = "Up 3 minutes (unhealthy)";
    }

    [Fact]
    public async Task The_down_page_reads_the_shared_list_no_older_than_a_minute_and_at_once_after_a_change()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var clock = new HeldClock();
        var docker = new Lister();
        var shared = new ContainerSnapshot(docker.ListAsync) { Time = clock };
        shared.StartedFollowing();
        var states = new DownStates();
        var watcher = new DownWatcher(states, rig.Domains, rig.Home, rig.Events, rig.Db, NullLogger<DownWatcher>.Instance, containers: shared);

        await watcher.EvaluateAsync(CancellationToken.None);
        clock.Advance(ContainerSnapshot.Followed);
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Equal(1, docker.Reads);
        clock.Advance(TimeSpan.FromSeconds(1));
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Equal(2, docker.Reads);
        shared.Changed("a1", "die");
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Equal(3, docker.Reads);
        // The shared list, not the docker CLI's.
        Assert.DoesNotContain(rig.Engine.Commands, c => c.StartsWith("ps ", StringComparison.Ordinal));
        Assert.True(states.Ready);
    }

    [Fact]
    public async Task The_down_page_changes_nothing_while_docker_cant_be_read()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var docker = new Lister { Fails = new HttpRequestException("Cannot connect to the Docker daemon") };
        var states = new DownStates();
        var watcher = new DownWatcher(states, rig.Domains, rig.Home, rig.Events, rig.Db, NullLogger<DownWatcher>.Instance,
            containers: new ContainerSnapshot(docker.ListAsync));

        await watcher.EvaluateAsync(CancellationToken.None);

        Assert.False(states.Ready);
        Assert.Equal(1, docker.Reads);
    }

    [Fact]
    public async Task Without_the_shared_list_the_down_page_reads_dockers_cli_and_changes_nothing_while_it_fails()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var asked = new List<string>();
        var cli = new DockerCli(rig.Options)
        {
            Runner = (args, _, _) =>
            {
                lock (asked) asked.Add(string.Join(' ', args));
                return Task.FromResult(new ProcessResult(1, "", "Cannot connect to the Docker daemon at unix:///var/run/docker.sock."));
            },
        };
        var states = new DownStates();
        var watcher = new DownWatcher(states, rig.Domains, TestEngines.Home(cli: cli), rig.Events, rig.Db, NullLogger<DownWatcher>.Instance);

        await watcher.EvaluateAsync(CancellationToken.None);

        Assert.Equal(["ps -a --no-trunc --size=false --format {{json .}}"], asked);
        Assert.False(states.Ready);
    }

    // ---- The pages, and the changes Gitberth makes itself ----

    [Fact]
    public async Task The_pages_list_with_ports_and_networks_comes_from_the_loops_own_read()
    {
        var engine = new EngineAnswers((_, path, _) => Task.FromResult(path == "/containers/json"
            ? EngineAnswers.Json("""
                [{"Id":"aaaaaaaaaaaa1","Names":["/web"],"Image":"nginx","ImageID":"sha256:1","State":"running","Status":"Up 2 minutes","Command":"nginx -g daemon off;",
                  "Labels":{"gitberth.managed":"true"},"Ports":[{"IP":"0.0.0.0","PrivatePort":80,"PublicPort":8080,"Type":"tcp"}],
                  "HostConfig":{"NetworkMode":"shared"},"NetworkSettings":{"Networks":{"shared":{"IPAddress":"172.20.0.5","Aliases":["web"]}}}}]
                """)
            : EngineAnswers.Error(HttpStatusCode.NotFound, "No such container")));
        var api = engine.Api();
        api.Containers.Time = new HeldClock();
        api.Containers.StartedFollowing();

        var loops = await api.Containers.ListAsync(ContainerSnapshot.Followed);
        var pages = await api.Containers.ListWithNetworksAsync(ContainerSnapshot.Followed);
        var again = await api.Containers.ListWithNetworksAsync(ContainerSnapshot.Followed);

        Assert.Equal("web", Assert.Single(loops).Name);
        var web = Assert.Single(pages);
        Assert.Equal(("web", "running", "shared"), (web.Name, web.State, web.NetworkMode));
        Assert.Equal(new NetworkPort("0.0.0.0", 80, 8080, "tcp"), Assert.Single(web.Ports));
        Assert.Equal(("shared", "172.20.0.5"), (Assert.Single(web.Networks).Network, web.Networks[0].IpAddress));
        // One call to Docker for both, and the pages' list made once from it.
        Assert.Single(engine.Calls, c => c == "GET /containers/json");
        Assert.Same(pages, again);
    }

    [Fact]
    public async Task A_list_that_isnt_dockers_own_answer_has_no_networks_to_give()
    {
        var (snapshot, _, _) = Followed();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => snapshot.ListWithNetworksAsync(Minute));

        Assert.Contains("no networks", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_gitberth_made_itself_makes_the_list_and_every_inspect_stale()
    {
        var (snapshot, docker, _) = Followed();
        var inspects = 0;
        Task<JsonObject?> Inspect(string id, CancellationToken ct)
        {
            inspects++;
            return Task.FromResult<JsonObject?>(new JsonObject { ["Id"] = id });
        }
        await snapshot.ListAsync(Minute);
        await snapshot.InspectAsync("a1", Minute, Inspect);
        await snapshot.ListAsync(Minute);
        await snapshot.InspectAsync("a1", Minute, Inspect);
        Assert.Equal((1, 1), (docker.Reads, inspects));

        snapshot.Touched();
        await snapshot.ListAsync(Minute);
        await snapshot.InspectAsync("a1", Minute, Inspect);

        Assert.Equal((2, 2), (docker.Reads, inspects));
    }

    [Fact]
    public async Task The_apis_own_changes_make_the_list_stale_once_made_and_its_reads_and_execs_dont()
    {
        var engine = new EngineAnswers((request, path, _) => Task.FromResult(
            path == "/containers/json" ? EngineAnswers.Json("[" + Container("aaaaaaaaaaaa1", "web") + "]")
            : path.EndsWith("/kill", StringComparison.Ordinal) ? EngineAnswers.Error(HttpStatusCode.Conflict, "Container aaaaaaaaaaaa1 is not running")
            : request.Method == HttpMethod.Get ? EngineAnswers.Json("""{"Id":"aaaaaaaaaaaa1"}""")
            : EngineAnswers.Json("""{"Id":"e1"}""")));
        var api = engine.Api();
        api.Containers.Time = new HeldClock();
        api.Containers.StartedFollowing();
        int Lists()
        {
            lock (engine.Calls) return engine.Calls.Count(c => c == "GET /containers/json");
        }
        await api.Containers.ListAsync(Minute);

        // A read, and a command run in a container (an exec, as the Files tab's), change no container.
        await api.SendAsync(HttpMethod.Get, "containers/aaaaaaaaaaaa1/json");
        await api.SendAsync(HttpMethod.Post, "containers/aaaaaaaaaaaa1/exec", new JsonObject { ["Cmd"] = new JsonArray("true") });
        await api.SendAsync(HttpMethod.Post, "exec/e1/start", new JsonObject { ["Detach"] = true });
        await api.Containers.ListAsync(Minute);
        Assert.Equal(1, Lists());

        // A stop does, as soon as it's made: its event may not be heard yet.
        await api.SendAsync(HttpMethod.Post, "containers/aaaaaaaaaaaa1/stop");
        await api.Containers.ListAsync(Minute);
        Assert.Equal(2, Lists());

        // One Docker refused, too: what it did first isn't known.
        await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, "containers/aaaaaaaaaaaa1/kill"));
        await api.Containers.ListAsync(Minute);
        Assert.Equal(3, Lists());
    }

    [Fact]
    public async Task The_clis_own_changes_make_the_list_stale_once_made_and_its_reads_dont()
    {
        var (snapshot, docker, _) = Followed();
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }, containers: snapshot)
        {
            Runner = (args, _, _) => Task.FromResult(args[0] == "kill" ? new ProcessResult(1, "", "Error: container web is not running") : new ProcessResult(0, "", "")),
        };
        await snapshot.ListAsync(Minute);

        string[][] reads =
        [
            ["ps", "-a", "--no-trunc", "--size=false", "--format", "{{json .}}"], ["container", "inspect", "web"], ["exec", "web", "true"],
            ["logs", "--tail", "5", "web"], ["version", "--format", "{{json .}}"], ["compose", "-p", "shop", "ps"], ["image", "inspect", "nginx"],
        ];
        foreach (var read in reads) await cli.RunAsync(read);
        await snapshot.ListAsync(Minute);
        Assert.Equal(1, docker.Reads);

        await cli.RunAsync(["stop", "web"]);
        await snapshot.ListAsync(Minute);
        Assert.Equal(2, docker.Reads);

        // A Compose project brought up, a network connected, a change that failed: each the same.
        await cli.RunAsync(["compose", "-p", "shop", "up", "-d"]);
        await snapshot.ListAsync(Minute);
        await cli.RunAsync(["network", "connect", "shared", "web"]);
        await snapshot.ListAsync(Minute);
        Assert.False((await cli.RunAsync(["kill", "web"])).Ok);
        await snapshot.ListAsync(Minute);
        Assert.Equal(5, docker.Reads);
    }

    [Fact]
    public async Task The_engines_version_is_asked_once_for_every_open_page_and_again_once_its_answer_is_old()
    {
        var asked = 0;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = async (args, _, _) =>
            {
                Interlocked.Increment(ref asked);
                await answer.Task;
                return new ProcessResult(0, """{"Client":{"Version":"29.1.2"},"Server":{"Version":"29.1.1"}}""", "");
            },
        };

        // Five tabs' badges ask while the first ask is under way, and one asks after: one `docker version` for them all.
        var pages = Enumerable.Range(0, 5).Select(_ => cli.GetInfoAsync(TimeSpan.FromSeconds(30))).ToList();
        answer.SetResult();
        var infos = await Task.WhenAll(pages);
        var later = await cli.GetInfoAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, asked);
        Assert.All(infos.Append(later), i => Assert.Equal(("29.1.1", "29.1.2", (string?)null), (i.ServerVersion, i.ClientVersion, i.Error)));

        // An answer older than a page allows is asked for again.
        await cli.GetInfoAsync(TimeSpan.Zero);
        Assert.Equal(2, asked);
    }
}
