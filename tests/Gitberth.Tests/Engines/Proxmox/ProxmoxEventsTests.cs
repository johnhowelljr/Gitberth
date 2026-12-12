using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gitberth.Docker;
using Gitberth.Engines.Proxmox;
using Gitberth.Health;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// The Proxmox engine's events, polled: what a round tells next to the round before (made, started, stopped, restarted,
/// renamed, changed, gone), the lines as Docker's event stream would have them, and the streams over a stand-in server,
/// round by round on a held clock (one list of guests a round).
/// </summary>
public sealed class ProxmoxEventsTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 9, 6, 0, 0, DateTimeKind.Utc);

    private readonly ProxmoxStandIn _server = new();
    private readonly HeldClock _clock = new();
    private readonly ProxmoxEngine _engine;

    public ProxmoxEventsTests() => _engine = _server.Engine(_clock);

    public void Dispose() => _engine.Dispose();

    private static ProxmoxEngine.Polled C(string id, string name = "web", string status = "running", long uptime = 100, long memory = 512,
        double cpus = 1, bool complete = true, Dictionary<string, string>? labels = null) =>
        new(id, name, "lxc", labels ?? new Dictionary<string, string> { ["proxmox.vmid"] = "1" }, status, uptime, memory, cpus, complete);

    private static ProxmoxEngine.Round R(DateTime at, params (int Vmid, ProxmoxEngine.Polled C)[] containers) =>
        new(at, containers.ToDictionary(c => ("pve", c.Vmid), c => c.C));

    private static List<(string Id, string Action, DateTime At)> Told(ProxmoxEngine.Round? before, ProxmoxEngine.Round after) =>
        [.. ProxmoxEngine.Compare(before, after).Changes.Select(c => (c.Id, c.Action, c.At))];

    [Fact]
    public void Nothing_is_told_without_an_earlier_round()
    {
        var round = R(T0, (101, C("a")));

        var (changes, seen) = ProxmoxEngine.Compare(null, round);

        Assert.Empty(changes);
        Assert.Equal(round.Containers, seen.Containers);
        Assert.Equal(T0, seen.At);
    }

    [Fact]
    public void A_new_container_is_made_and_started_when_it_runs()
    {
        var t1 = T0.AddSeconds(5);

        Assert.Equal([("a", "create", t1), ("a", "start", t1.AddSeconds(-3)), ("b", "create", t1)],
            Told(R(T0), R(t1, (101, C("a", uptime: 3)), (102, C("b", status: "stopped", uptime: 0)))));
    }

    [Fact]
    public void A_start_is_when_its_uptime_says_but_no_earlier_than_the_round_before_nor_later_than_this_one()
    {
        var t1 = T0.AddSeconds(5);

        Assert.Equal([("a", "start", t1.AddSeconds(-2))], Told(R(T0, (101, C("a", status: "stopped"))), R(t1, (101, C("a", uptime: 2)))));
        Assert.Equal([("a", "start", T0)], Told(R(T0, (101, C("a", status: "stopped"))), R(t1, (101, C("a", uptime: 100)))));
        Assert.Equal([("a", "start", t1)], Told(R(T0, (101, C("a", status: "stopped"))), R(t1, (101, C("a", uptime: -1)))));
    }

    [Fact]
    public void A_stop_is_a_death_then_a_stop()
    {
        var t1 = T0.AddSeconds(5);

        Assert.Equal([("a", "die", t1), ("a", "stop", t1)], Told(R(T0, (101, C("a"))), R(t1, (101, C("a", status: "stopped", uptime: 0)))));
    }

    [Fact]
    public void A_restart_between_rounds_is_told_whole()
    {
        var t1 = T0.AddSeconds(5);
        var started = t1.AddSeconds(-3);

        Assert.Equal(
            [("a", "die", started.AddMilliseconds(-1)), ("a", "stop", started.AddMilliseconds(-1)), ("a", "start", started), ("a", "restart", started)],
            Told(R(T0, (101, C("a", uptime: 100))), R(t1, (101, C("a", uptime: 3)))));
    }

    [Fact]
    public void A_rename_says_the_old_name()
    {
        var (changes, _) = ProxmoxEngine.Compare(R(T0, (101, C("a", "old"))), R(T0.AddSeconds(5), (101, C("a", "new", uptime: 105))));

        var rename = Assert.Single(changes);
        Assert.Equal("rename", rename.Action);
        Assert.Equal("/old", JsonNode.Parse(rename.Line)!["Actor"]!["Attributes"]!["oldName"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1024, 1, "x")]
    [InlineData(512, 2, "x")]
    [InlineData(512, 1, "y")]
    public void A_change_of_its_memory_cpus_or_labels_is_an_update(long memory, double cpus, string label)
    {
        var before = R(T0, (101, C("a", labels: new() { ["l"] = "x" })));
        var after = R(T0.AddSeconds(5), (101, C("a", memory: memory, cpus: cpus, uptime: 105, labels: new() { ["l"] = label })));

        Assert.Equal([("a", "update", T0.AddSeconds(5))], Told(before, after));
        Assert.Empty(Told(before, R(T0.AddSeconds(5), (101, C("a", uptime: 105, labels: new() { ["l"] = "x" })))));
        Assert.Equal([("a", "update", T0.AddSeconds(5))], Told(before, R(T0.AddSeconds(5), (101, C("a", uptime: 105, labels: new() { ["m"] = "x" })))));
        Assert.Equal([("a", "update", T0.AddSeconds(5))], Told(before, R(T0.AddSeconds(5), (101, C("a", uptime: 105, labels: new() { ["l"] = "x", ["m"] = "y" })))));
    }

    [Fact]
    public void A_container_that_went_is_destroyed_after_its_death_when_it_ran()
    {
        var t1 = T0.AddSeconds(5);

        Assert.Equal([("a", "die", t1), ("a", "destroy", t1), ("b", "destroy", t1)],
            Told(R(T0, (101, C("a")), (102, C("b", status: "stopped"))), R(t1)));
    }

    [Fact]
    public void Another_container_under_the_number_is_the_old_one_gone_and_a_new_one_made()
    {
        var t1 = T0.AddSeconds(5);

        Assert.Equal([("a", "die", t1), ("a", "destroy", t1), ("b", "create", t1), ("b", "start", t1.AddSeconds(-2))],
            Told(R(T0, (101, C("a"))), R(t1, (101, C("b", uptime: 2)))));
    }

    [Fact]
    public void One_proxmox_hasnt_read_since_is_as_it_was()
    {
        var t1 = T0.AddSeconds(5);
        var (changes, seen) = ProxmoxEngine.Compare(R(T0, (101, C("a", uptime: 100))), R(t1, (101, C("a", status: "unknown", uptime: 0, memory: 0, cpus: 0, complete: false))));

        Assert.Empty(changes);
        Assert.Equal(("running", 100L, 512L, 1.0, true), (seen.Containers[("pve", 101)].Status, seen.Containers[("pve", 101)].Uptime,
            seen.Containers[("pve", 101)].MemoryLimit, seen.Containers[("pve", 101)].Cpus, seen.Containers[("pve", 101)].Complete));
    }

    [Fact]
    public void A_new_container_proxmox_hasnt_read_is_made_and_once_read_started_without_an_update()
    {
        var t1 = T0.AddSeconds(5);
        var t2 = T0.AddSeconds(10);
        var (made, seen) = ProxmoxEngine.Compare(R(T0), R(t1, (101, C("a", status: "unknown", uptime: 0, memory: 0, cpus: 0, complete: false))));

        Assert.Equal(["create"], made.Select(c => c.Action));
        Assert.Equal([("a", "start", t2.AddSeconds(-2))], Told(seen, R(t2, (101, C("a", uptime: 2)))));
    }

    [Fact]
    public void A_change_is_the_line_dockers_event_stream_would_have_for_it()
    {
        var at = new DateTime(2026, 12, 9, 6, 22, 15, DateTimeKind.Utc).AddTicks(1234567);
        var c = C("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "shop",
            labels: new() { ["gitberth.app"] = "shop", ["name"] = "a label that's overruled" });

        var line = ProxmoxEngine.Line(c, "start", at);

        var e = DockerApi.ParseEvent(line)!;
        Assert.Equal(new ContainerEvent(at, c.Id, "shop", "start"), e);
        Assert.Equal((c.Id, "start"), ContainerSnapshot.ChangeOf(line));
        var parsed = JsonNode.Parse(line)!;
        Assert.Equal(("container", "start", "lxc", "local"), (parsed["Type"]!.GetValue<string>(), parsed["status"]!.GetValue<string>(), parsed["from"]!.GetValue<string>(), parsed["scope"]!.GetValue<string>()));
        Assert.Equal("shop", parsed["Actor"]!["Attributes"]!["gitberth.app"]!.GetValue<string>());
        Assert.Equal((at - DateTime.UnixEpoch).Ticks * 100, parsed["timeNano"]!.GetValue<long>());
        Assert.Equal(1_796_797_335L, parsed["time"]!.GetValue<long>());
        Assert.Null(parsed["Actor"]!["Attributes"]!["oldName"]);
        Assert.Null(DockerApi.ParseEvent(ProxmoxEngine.Line(c, "create", at)));
        Assert.Equal((c.Id, "destroy"), ContainerSnapshot.ChangeOf(ProxmoxEngine.Line(c, "destroy", at)));
    }

    [Fact]
    public async Task A_stream_follows_from_its_first_round_and_tells_what_changes_after()
    {
        var shop = _server.App(101, "shop", running: false);
        await using var stream = Follow(_engine.Api.StreamEventsAsync(DateTime.UtcNow));

        // The first round is where it starts: nothing to tell, and what's listed is kept from then on.
        await _clock.NextWaitAsync();
        Assert.True(_engine.Containers.Following);
        Assert.Equal(1, Count("GET cluster/resources?type=vm"));

        shop.Status = "running";
        shop.Uptime = 2;
        _clock.Advance(TimeSpan.FromSeconds(5));
        var started = await stream.NextAsync();
        Assert.Equal(("start", "shop", ProxmoxText.ContainerId("pve-1", "pve", 101, "1796797335")), (started.Action, started.Name, started.Id));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddSeconds(-2), started.Time);

        await _clock.NextWaitAsync();
        shop.Status = "stopped";
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("die", (await stream.NextAsync()).Action);
        Assert.Equal("stop", (await stream.NextAsync()).Action);
        await _clock.NextWaitAsync();
        // One list a round, and the configuration read once.
        Assert.Equal(3, Count("GET cluster/resources?type=vm"));
        Assert.Equal(1, Count("GET nodes/pve/lxc/101/config"));

        // Seen stopped then: its inspect says so.
        var stopped = _clock.GetUtcNow().UtcDateTime;
        Assert.Equal(stopped, (await _engine.Cli.InspectContainersAsync(["shop"])).Single().FinishedAt);

        await stream.DisposeAsync();
        Assert.False(_engine.Containers.Following);
    }

    [Fact]
    public async Task A_stream_that_starts_again_tells_what_changed_while_none_followed()
    {
        var shop = _server.App(101, "shop", running: false);
        await using (var first = Follow(_engine.Api.StreamEventsAsync(DateTime.UtcNow)))
            await _clock.NextWaitAsync();

        shop.Status = "running";
        shop.Uptime = 1;
        await using var again = Follow(_engine.Api.StreamEventsAsync(DateTime.UtcNow));

        Assert.Equal("start", (await again.NextAsync()).Action);
    }

    [Fact]
    public async Task A_stop_gitberth_made_keeps_its_own_time_when_the_stream_sees_it()
    {
        _server.App(101, "shop");
        await using var stream = Follow(_engine.Api.StreamEventsAsync(DateTime.UtcNow));
        await _clock.NextWaitAsync();
        await _engine.Api.StopContainerAsync("shop", 5);
        var stopped = _clock.GetUtcNow().UtcDateTime;

        _clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal("die", (await stream.NextAsync()).Action);
        await _clock.NextWaitAsync();

        Assert.Equal(stopped, (await _engine.Cli.InspectContainersAsync(["shop"])).Single().FinishedAt);
    }

    [Fact]
    public async Task The_event_lines_pass_dockers_type_and_event_filters()
    {
        var shop = _server.App(101, "shop", running: false);
        await using var lines = Follow(_engine.Api.StreamEventLinesAsync(DateTime.UtcNow, """{"type":["container"],"event":["start","die"]}"""));
        await _clock.NextWaitAsync();

        shop.Status = "running";
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _clock.NextWaitAsync();
        shop.Status = "stopped";
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("start", JsonNode.Parse(await lines.NextAsync())!["Action"]!.GetValue<string>());
        // The stop after it doesn't pass.
        Assert.Equal("die", JsonNode.Parse(await lines.NextAsync())!["Action"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("", "start", true)]
    [InlineData("  ", "die", true)]
    [InlineData("{}", "die", true)]
    [InlineData("""{"type":["container"]}""", "rename", true)]
    [InlineData("""{"type":["image","network"]}""", "start", false)]
    [InlineData("""{"event":["start"]}""", "start", true)]
    [InlineData("""{"event":["start"]}""", "stop", false)]
    [InlineData("""{"event":{"die":true,"start":false}}""", "die", true)]
    [InlineData("""{"event":{"die":true,"start":false}}""", "start", false)]
    [InlineData("""{"type":"container"}""", "start", true)]
    [InlineData("""{"event":{"die":true,"start":"yes","stop":{}}}""", "start", false)]
    [InlineData("""{"event":{"die":true,"start":"yes","stop":{}}}""", "stop", false)]
    public void Dockers_event_filters_are_understood(string filters, string action, bool passes)
    {
        var line = ProxmoxEngine.Line(C("a"), action, T0);

        Assert.Equal(passes, ProxmoxDockerApi.Filter(filters)(line));
    }

    [Fact]
    public void Filters_it_doesnt_understand_say_so()
    {
        Assert.EndsWith("Filtering events by label isn't available on Proxmox LXC yet.",
            Assert.Throws<NotSupportedException>(() => ProxmoxDockerApi.Filter("""{"type":["container"],"label":["gitberth.managed=true"]}""")).Message);
        Assert.Equal(400, Assert.Throws<DockerApiException>(() => ProxmoxDockerApi.Filter("not json")).Status);
        Assert.Equal(400, Assert.Throws<DockerApiException>(() => ProxmoxDockerApi.Filter("[]")).Status);
    }

    [Fact]
    public async Task A_stream_that_cant_read_the_list_fails_as_dockers_would()
    {
        _server.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Forbidden, "Permission check failed (/, Sys.Audit)")
            : null;

        var failed = await Assert.ThrowsAsync<DockerApiException>(async () =>
        {
            await foreach (var _ in _engine.Api.StreamEventsAsync(DateTime.UtcNow)) { }
        });
        Assert.Equal(403, failed.Status);
        await Assert.ThrowsAsync<DockerApiException>(async () =>
        {
            await foreach (var _ in _engine.Api.StreamEventLinesAsync(DateTime.UtcNow, "")) { }
        });
        Assert.False(_engine.Containers.Following);
    }

    [Fact]
    public async Task A_container_that_goes_meanwhile_is_left_out_of_a_round()
    {
        _server.App(101, "shop", notes: "```gitberth\n{\"Image\":\"ghcr.io/acme/shop:1.4\"}\n```");
        _server.App(102, "gone");
        _server.System(103, "files");
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/102/config"
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "Configuration file 'nodes/pve/lxc/102.conf' does not exist")
            : null;

        var round = await _engine.PollAsync(default);

        Assert.Equal([101, 103], round.Containers.Keys.Select(k => k.Vmid));
        var shop = round.Containers[("pve", 101)];
        Assert.Equal(("shop", "ghcr.io/acme/shop:1.4", "gitberth"), (shop.Name, shop.Image, shop.Labels["proxmox.tags"]));
        var files = round.Containers[("pve", 103)];
        Assert.Equal(("files", "lxc", false), (files.Name, files.Image, files.Labels.ContainsKey("proxmox.tags")));
    }

    private int Count(string call) => _server.Calls.Count(c => c == call);

    // A stream read in the background, each item as it comes.
    private static Followed<T> Follow<T>(IAsyncEnumerable<T> items) => new(items);

    private sealed class Followed<T> : IAsyncDisposable
    {
        private readonly Channel<T> _seen = Channel.CreateUnbounded<T>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reading;

        public Followed(IAsyncEnumerable<T> items) => _reading = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in items.WithCancellation(_stop.Token)) await _seen.Writer.WriteAsync(item);
            }
            catch (OperationCanceledException)
            {
            }
        });

        public async Task<T> NextAsync() => await _seen.Reader.ReadAsync().AsTask().WaitAsync(HeldClock.HangGuard);

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            await _stop.CancelAsync();
            await _reading;
            _stop.Dispose();
        }
    }
}
