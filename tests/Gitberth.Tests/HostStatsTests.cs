using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Health's stats from the host's cgroup files (StatsHelper, HostStats and the collector): the helper's output read, its
/// readings the same as Docker's API's for the same counters, every container it has read from it and the rest from
/// Docker's API, CPU from its counters, and its life: made, attached and started, a failed start, its end, a stuck one,
/// the leftovers swept, and its removal when Gitberth stops.
/// </summary>
public class HostStatsTests
{
    private static readonly string A = new('a', 64), B = new('b', 64), H = new('c', 64), J = new('d', 64);
    private static readonly DateTime T0 = new(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc);

    private static string Ns(DateTime at) => ((at - DateTime.UnixEpoch).Ticks * 100).ToString(CultureInfo.InvariantCulture);

    /// <summary>One reading as the helper prints it.</summary>
    private static string Reading(DateTime at, params string[] containers) => $"T {Ns(at)}\n{string.Concat(containers.Select(c => c + "\n"))}.\n";

    private static List<HostStatsBlock> Read(string output)
    {
        var said = new StatsHelperOutput();
        var blocks = new List<HostStatsBlock>();
        foreach (var line in output.Split('\n'))
            if (said.Line(line) is { } block) blocks.Add(block);
        return blocks;
    }

    // ---- The helper's output ----

    [Fact]
    public void A_reading_gives_each_containers_counters_by_its_id()
    {
        var block = Assert.Single(Read(Reading(T0,
            $"C {A} 1500000 104857600 10485760 max eth0:1000:2000 eth1:500:0",
            $"C {B} 12 2048 4096 536870912",
            $"C {H} 7 100 0 max -")));

        Assert.Equal(T0, block.ReadAt);
        Assert.Equal(DateTimeKind.Utc, block.ReadAt.Kind);
        var a = block.Containers[A];
        Assert.Equal((1_500_000UL, 104_857_600UL, 10_485_760UL, ulong.MaxValue), (a.CpuMicros!.Value, a.MemoryCurrent!.Value, a.InactiveFile!.Value, a.MemoryMax!.Value));
        Assert.Equal([new HostInterface("eth0", 1000, 2000), new HostInterface("eth1", 500, 0)], a.Interfaces);
        // No interface but lo: none; "-": they couldn't be read.
        Assert.Empty(block.Containers[B].Interfaces!);
        Assert.Equal(536_870_912UL, block.Containers[B].MemoryMax);
        Assert.Null(block.Containers[H].Interfaces);
    }

    [Fact]
    public void What_the_helper_couldnt_read_is_unknown_and_a_line_that_isnt_one_is_left_out()
    {
        var block = Assert.Single(Read(Reading(T0,
            $"C {A} - 100 - max eth0:1:2",
            $"C {B} 1 2 3 max eth0:x:2",
            "C not-an-id 1 2 3 max",
            $"C {new string('A', 64)} 1 2 3 max",
            $"C {H} 1 2",
            "something else")));

        Assert.Equal([A, B], block.Containers.Keys.Order());
        Assert.Null(block.Containers[A].CpuMicros);
        Assert.Null(block.Containers[A].InactiveFile);
        Assert.Equal(100UL, block.Containers[A].MemoryCurrent);
        // An interface it couldn't read makes them all unknown.
        Assert.Null(block.Containers[B].Interfaces);
    }

    [Fact]
    public void A_container_that_comes_twice_in_a_reading_isnt_taken_from_it()
    {
        var block = Assert.Single(Read(Reading(T0, $"C {A} 1 2 3 max", $"C {B} 1 2 3 max", $"C {A} 9 9 9 max")));
        Assert.Equal([B], block.Containers.Keys);

        // The next reading starts afresh.
        Assert.Equal([A], Assert.Single(Read(Reading(T0, $"C {A} 1 2 3 max"))).Containers.Keys);
    }

    [Fact]
    public void Only_whole_readings_count_and_the_helper_says_when_it_cant_read_or_is_done()
    {
        var said = new StatsHelperOutput();
        // Before its time line, and a reading cut short by the next one.
        Assert.Null(said.Line($"C {A} 1 2 3 max"));
        Assert.Null(said.Line("."));
        Assert.Null(said.Line($"T {Ns(T0)}"));
        Assert.Null(said.Line($"C {A} 1 2 3 max"));
        Assert.Null(said.Line($"T {Ns(T0.AddSeconds(5))}"));
        Assert.Null(said.Line($"C {B} 1 2 3 max"));
        var block = said.Line(".");
        Assert.Equal(T0.AddSeconds(5), block!.ReadAt);
        Assert.Equal([B], block.Containers.Keys);
        Assert.Equal(0, said.Unreadable);

        // A time it can't read: never a reading.
        Assert.Null(said.Line("T soon"));
        Assert.Null(said.Line($"C {A} 1 2 3 max"));
        Assert.Null(said.Line("."));
        Assert.Equal(1, said.Unreadable);

        Assert.Null(said.Problem);
        said.Line("! v1");
        Assert.Equal("v1", said.Problem);
        Assert.False(said.Ended);
        said.Line("Z");
        Assert.True(said.Ended);
        Assert.Equal("this host's cgroups are version 1, which the stats helper doesn't read", StatsHelper.Problem("v1"));
    }

    private static byte[] Frame(byte stream, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + payload.Length];
        frame[0] = stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    [Fact]
    public void Its_output_comes_in_docker_frames_split_anywhere_and_stderr_says_why()
    {
        byte[] bytes = [.. Frame(1, "T 1\r\nC "), .. Frame(2, "awk: line 3: oops\n"), .. Frame(1, "x\n.\n"), .. Frame(2, "find: gone\n")];
        var frames = new StatsHelperFrames();
        var lines = new List<string>();
        // A byte at a time: a header, a payload and a line each split across reads.
        for (var i = 0; i < bytes.Length; i++) frames.Push(bytes.AsSpan(i, 1), lines);

        Assert.Equal(["T 1", "C x", "."], lines);
        Assert.Equal("find: gone", frames.LastError);
    }

    [Fact]
    public void Output_that_isnt_framed_is_read_as_it_comes_and_a_line_too_long_is_dropped()
    {
        var frames = new StatsHelperFrames();
        var lines = new List<string>();
        frames.Push("T 1\nC "u8, lines);
        frames.Push(Encoding.ASCII.GetBytes(new string('x', StatsHelperFrames.MaxLine + 10) + "\n.\n"), lines);

        Assert.Equal(["T 1", "."], lines);
    }

    // ---- The readings: the same as Docker's API's ----

    [Fact]
    public void A_reading_is_what_dockers_stats_api_gives_for_the_same_counters()
    {
        // The counters Docker's API read for one container on cgroup v2 (Docker Desktop, 2026-12-07), as the API gave them
        // and as the helper read them from the same files.
        var api = DockerApi.ParseStats("""
            {"read":"2026-12-07T21:24:17.250909049Z","cpu_stats":{"cpu_usage":{"total_usage":57364000}},
             "memory_stats":{"usage":2764800,"stats":{"inactive_file":393216,"active_file":1925120},"limit":33657511936},
             "networks":{"eth0":{"rx_bytes":1508,"tx_bytes":126}}}
            """);
        var counters = StatsHelper.Container($"C {A} 57364 2764800 393216 max eth0:1508:126")!.Value.Counters;

        var host = counters.Reading(api.ReadAt!.Value, "bridge", 33_657_511_936)!;

        Assert.Equal(api, host);
    }

    [Fact]
    public void Memory_leaves_out_the_inactive_file_cache_and_the_limit_is_no_more_than_the_hosts_memory()
    {
        HostCounters Counters(ulong current, ulong inactive, ulong max) => new(1, current, inactive, max, []);

        Assert.Equal((90UL, 64UL), Of(Counters(100, 10, 64).Reading(T0, "bridge", 1000)!));
        // A cache that isn't smaller than the use: the use itself, as Gitberth reads Docker's.
        Assert.Equal((100UL, 1000UL), Of(Counters(100, 100, ulong.MaxValue).Reading(T0, "bridge", 1000)!));
        // A limit over the host's memory is the host's memory, as Docker gives it; no host memory known: as it is.
        Assert.Equal(1000UL, Counters(100, 0, 5000).Reading(T0, "bridge", 1000)!.MemoryLimit);
        Assert.Equal(ulong.MaxValue, Counters(100, 0, ulong.MaxValue).Reading(T0, "bridge", 0)!.MemoryLimit);

        static (ulong, ulong) Of(StatsReading r) => (r.MemoryBytes, r.MemoryLimit);
    }

    [Fact]
    public void Cpu_is_in_nanoseconds_and_traffic_is_summed_over_every_interface_docker_made()
    {
        // eth0 and eth1 are Docker's (a container on two networks); wg0 is a tunnel the container made itself, which
        // Docker's API doesn't count.
        var r = new HostCounters(2_500_000, 1, 0, ulong.MaxValue, [new("eth0", 1000, 2000), new("wg0", 30000, 30000), new("eth1", 500, 7)])
            .Reading(T0, "gitberth", 4096)!;

        Assert.Equal(2_500_000_000UL, r.CpuNanos);
        Assert.Equal(new NetCounters(1500, 2007), r.Network);
        Assert.Equal(T0, r.ReadAt);
    }

    [Theory]
    [InlineData("eth0", true)]
    [InlineData("eth12", true)]
    [InlineData("eth", false)]
    [InlineData("eth0.5", false)]
    [InlineData("wg0", false)]
    [InlineData("tun0", false)]
    [InlineData("tailscale0", false)]
    [InlineData("veth1a2b3c", false)]
    public void Docker_made_the_interfaces_it_names_eth_and_a_number(string name, bool made) => Assert.Equal(made, HostCounters.DockerMade(name));

    [Theory]
    // The host's network: its interfaces are the host's, of which Docker counts nothing for the container.
    [InlineData("host", true, false, true)]
    [InlineData("host", false, false, true)]
    // No network: none either way.
    [InlineData("none", false, false, true)]
    [InlineData("none", true, false, true)]
    // Any other: Docker's interfaces, and nothing to read without them.
    [InlineData("bridge", true, true, true)]
    [InlineData("bridge", false, false, false)]
    [InlineData(null, false, false, false)]
    public void Which_network_it_counts(string? mode, bool interfacesRead, bool counted, bool reading)
    {
        var r = new HostCounters(1, 1, 0, 1, interfacesRead ? [new("eth0", 1, 2)] : null).Reading(T0, mode, 4096);

        Assert.Equal(reading, r is not null);
        if (r is not null) Assert.Equal(counted, r.Network is not null);
    }

    [Fact]
    public void A_container_whose_only_interface_is_its_own_tunnel_has_no_network()
    {
        Assert.Null(new HostCounters(1, 1, 0, 1, [new("tun0", 5, 5)]).Reading(T0, "bridge", 4096)!.Network);
    }

    [Fact]
    public void A_container_with_no_interface_but_lo_has_no_network_and_one_missing_a_counter_has_no_reading()
    {
        Assert.Null(new HostCounters(1, 1, 0, 1, []).Reading(T0, "bridge", 4096)!.Network);
        Assert.Null(new HostCounters(null, 1, 0, 1, []).Reading(T0, "bridge", 4096));
        Assert.Null(new HostCounters(1, null, 0, 1, []).Reading(T0, "bridge", 4096));
        Assert.Null(new HostCounters(1, 1, null, 1, []).Reading(T0, "bridge", 4096));
        Assert.Null(new HostCounters(1, 1, 0, null, []).Reading(T0, "bridge", 4096));
        Assert.Null(new HostStatsBlock(T0, new Dictionary<string, HostCounters>()).Reading(A, "bridge", 4096));
    }

    [Fact]
    public void Cpu_from_two_readings_is_the_share_of_a_core_used_between_them()
    {
        var a = StatsHelper.Container($"C {A} 10000000 1 0 max eth0:1000:5000")!.Value.Counters.Reading(T0, "bridge", 4096)!;
        var b = StatsHelper.Container($"C {A} 12500000 1 0 max eth0:6000:5000")!.Value.Counters.Reading(T0.AddSeconds(5), "bridge", 4096)!;

        var p = ContainerStatsCollector.Rate(new(A, T0, a), new(A, T0.AddSeconds(5), b))!.Value;

        Assert.Equal(50, p.Cpu, 3);
        Assert.Equal(1000, p.RxRate!.Value, 3);
        Assert.Equal(0, p.TxRate!.Value, 3);
        // The same reading twice (no new one since the last sample) is no point at all.
        Assert.Null(ContainerStatsCollector.Rate(new(A, T0.AddSeconds(5), b), new(A, T0.AddSeconds(5), b)));
    }

    // ---- What it is ----

    [Fact]
    public void The_helper_is_made_to_read_the_host_and_nothing_else()
    {
        var body = StatsHelper.Body("sha256:own", ["/data", "/data"], 720, 1234, 5000);
        var host = body["HostConfig"]!.AsObject();

        Assert.Equal("sha256:own", (string)body["Image"]!);
        Assert.Equal(["/bin/sh", "-c"], body["Entrypoint"]!.AsArray().Select(e => (string)e!));
        Assert.Equal([StatsHelper.Script, "sh", "720", "1234", "5000", StatsHelper.Hex, StatsHelper.Awk], body["Cmd"]!.AsArray().Select(e => (string)e!));
        Assert.Equal("65534:65534", (string)body["User"]!);
        Assert.Equal(StatsHelper.Kind, (string)body["Labels"]![HostScanHelper.Label]!);
        Assert.Equal(("host", "host", "host", "none"),
            ((string)host["PidMode"]!, (string)host["CgroupnsMode"]!, (string)host["UsernsMode"]!, (string)host["NetworkMode"]!));
        Assert.True((bool)host["ReadonlyRootfs"]!);
        Assert.True((bool)host["AutoRemove"]!);
        Assert.Equal(["ALL"], host["CapDrop"]!.AsArray().Select(e => (string)e!));
        Assert.Equal(["no-new-privileges", "label=disable"], host["SecurityOpt"]!.AsArray().Select(e => (string)e!));
        Assert.Equal(32L * 1024 * 1024, (long)host["Memory"]!);
        // Its output goes to Gitberth alone: no log of it anywhere.
        Assert.Equal("none", (string)host["LogConfig"]!["Type"]!);
        // The image's /data gets a tmpfs, so no volume is made for it.
        Assert.Equal(["/data"], host["Tmpfs"]!.AsObject().Select(t => t.Key));
        Assert.Equal(64 * 8, StatsHelper.Hex.Length);
        Assert.Equal(StatsHelper.What, HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = StatsHelper.Kind }));
        // sh and awk read them line by line: a checkout with Windows line endings must not give them a \r on each line.
        Assert.DoesNotContain('\r', StatsHelper.Script);
        Assert.DoesNotContain('\r', StatsHelper.Awk);
    }

    // ---- Its life ----

    private static HostStats Stats(StatsEngine engine, ILogger logger, Func<CancellationToken, Task<string?>>? image = null, int readings = 720,
        TimeSpan? stall = null, Func<int, bool, TimeSpan>? retry = null) =>
        new(engine.Api, image ?? (_ => Task.FromResult<string?>("sha256:own")), logger)
        {
            Life = ContainerStatsCollector.Interval * readings,
            StallAfter = stall ?? TimeSpan.FromSeconds(30),
            RetryAfter = retry ?? ((_, _) => TimeSpan.FromMilliseconds(50)),
        };

    [Fact]
    public async Task It_starts_with_the_first_sample_attached_before_it_runs_and_reads_a_second_before_each_sample()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        await using var stats = Stats(engine, log);
        var sampled = new DateTime(2026, 12, 7, 18, 0, 3, 250, DateTimeKind.Utc);

        stats.Sampled(sampled);
        var helper = await engine.AttachedAsync(1);
        await engine.StartedAsync(helper);

        Assert.StartsWith("gitberth-helper-stats-", helper, StringComparison.Ordinal);
        Assert.Equal([$"create {helper}", $"attach {helper}", $"start {helper}"], engine.Steps);
        // 720 readings of 5 seconds, at 2.25 s past each 5 seconds of the clock: a second before each sample.
        Assert.Equal(["720", "2250", "5000"], engine.Made.Single().Body["Cmd"]!.AsArray().Skip(2).Take(3).Select(e => (string)e!));

        await engine.PrintAsync(helper, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        await Eventually.UntilAsync(() => stats.Fresh(DateTime.UtcNow) is not null, "the reading kept");
        Assert.Equal(helper, stats.Current);
        Assert.Single(log.All, l => l == "Information: Health reads every container's CPU, memory and network from the host's cgroup files, through its stats helper: no calls to Docker's stats API");
        // One sample later it's still the newest; two intervals old, it's too late to use.
        Assert.NotNull(stats.Fresh(DateTime.UtcNow.AddSeconds(5)));
        Assert.Null(stats.Fresh(DateTime.UtcNow.AddSeconds(11)));
    }

    [Fact]
    public async Task One_that_ends_at_its_time_is_replaced_at_once_and_docker_removes_it()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        var retries = 0;
        await using var stats = Stats(engine, log, retry: (_, _) =>
        {
            Interlocked.Increment(ref retries);
            return TimeSpan.FromMilliseconds(50);
        });

        stats.Sampled(DateTime.UtcNow);
        var first = await engine.AttachedAsync(1);
        await engine.PrintAsync(first, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        await engine.PrintAsync(first, "Z\n");
        engine.End(first);
        var second = await engine.AttachedAsync(2);
        await engine.PrintAsync(second, Reading(DateTime.UtcNow, $"C {A} 2 2 3 max"));
        await Eventually.UntilAsync(() => stats.Current == second, "the next one's reading");

        Assert.NotEqual(first, second);
        // Docker removed the first itself (AutoRemove); no wait between them; the log said it once.
        Assert.DoesNotContain($"remove {first}", engine.Steps);
        Assert.Equal(0, Volatile.Read(ref retries));
        Assert.Single(log.All, l => l.Contains("from the host's cgroup files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_start_reads_through_dockers_api_until_a_later_try_works()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        var tries = new ConcurrentQueue<(int Failures, bool Worked)>();
        var refused = 0;
        engine.Refuse = call => call == "POST /containers/create" && Interlocked.Increment(ref refused) <= 2
            ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "cgroup namespaces aren't supported")
            : null;
        await using var stats = Stats(engine, log, retry: (n, worked) =>
        {
            tries.Enqueue((n, worked));
            return TimeSpan.FromMilliseconds(50);
        });

        stats.Sampled(DateTime.UtcNow);
        await Eventually.UntilAsync(() => tries.Count == 2, "two tries");
        Assert.Null(stats.Fresh(DateTime.UtcNow));
        var helper = await engine.AttachedAsync(1);
        await engine.PrintAsync(helper, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        await Eventually.UntilAsync(() => stats.Fresh(DateTime.UtcNow) is not null, "the third try's reading");

        // Each failed try waits longer (RetryAfter); the log said each way once.
        Assert.Equal([(1, false), (2, false)], tries);
        Assert.Equal(
        [
            "Information: Health reads containers' stats through Docker's stats API, a call per container every 5 seconds: "
                + "the stats helper couldn't start (cgroup namespaces aren't supported)",
            "Information: Health reads every container's CPU, memory and network from the host's cgroup files, through its stats helper: no calls to Docker's stats API",
        ], log.All.Where(l => l.StartsWith("Information:", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_failed_helper_is_tried_again_soon_once_then_less_and_less_often()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), HostStats.DefaultRetryAfter(1, worked: true));
        Assert.Equal(TimeSpan.FromMinutes(1), HostStats.DefaultRetryAfter(1, worked: false));
        Assert.Equal(TimeSpan.FromMinutes(2), HostStats.DefaultRetryAfter(2, worked: true));
        Assert.Equal(TimeSpan.FromMinutes(16), HostStats.DefaultRetryAfter(5, worked: false));
        Assert.Equal(TimeSpan.FromMinutes(60), HostStats.DefaultRetryAfter(12, worked: false));
    }

    [Fact]
    public async Task A_helper_that_stops_printing_is_removed_and_another_started()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        var tries = new ConcurrentQueue<(int Failures, bool Worked)>();
        await using var stats = Stats(engine, log, stall: TimeSpan.FromMilliseconds(500), retry: (n, worked) =>
        {
            tries.Enqueue((n, worked));
            return TimeSpan.FromMilliseconds(50);
        });

        stats.Sampled(DateTime.UtcNow);
        var first = await engine.AttachedAsync(1);
        await engine.PrintAsync(first, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        var second = await engine.AttachedAsync(2);

        Assert.Contains($"remove {first}", engine.Steps);
        Assert.True(engine.Steps.IndexOf($"remove {first}") < engine.Steps.IndexOf($"create {second}"), string.Join(", ", engine.Steps));
        // It had read, so the next one came soon, and the log didn't say Docker's API.
        Assert.Equal((1, true), tries.First());
        Assert.DoesNotContain(log.All, l => l.Contains("Docker's stats API, a call", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.StartsWith("Debug: The stats helper stopped (the stats helper printed nothing for ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("! v1\n", "this host's cgroups are version 1, which the stats helper doesn't read")]
    [InlineData("T 1\n.\n", "the stats helper found no container's cgroup on this host")]
    [InlineData("T soon\n.\n", "the stats helper's readings had no time")]
    public async Task One_that_cant_read_here_is_removed_and_tried_again_later(string output, string why)
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        var tries = new ConcurrentQueue<(int Failures, bool Worked)>();
        await using var stats = Stats(engine, log, retry: (n, worked) =>
        {
            tries.Enqueue((n, worked));
            return TimeSpan.FromMinutes(5);
        });

        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);
        await engine.PrintAsync(helper, output);
        await Eventually.UntilAsync(() => !tries.IsEmpty, "the try after it");

        Assert.Equal((1, false), Assert.Single(tries));
        Assert.Contains($"remove {helper}", engine.Steps);
        Assert.Single(log.All, l => l == $"Information: Health reads containers' stats through Docker's stats API, a call per container every 5 seconds: {why}");
    }

    [Fact]
    public async Task One_that_ends_before_its_time_is_replaced_soon_and_says_why()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        await using var stats = Stats(engine, log);

        stats.Sampled(DateTime.UtcNow);
        var first = await engine.AttachedAsync(1);
        await engine.PrintAsync(first, "awk: not found\n", stream: 2);
        engine.End(first);
        await engine.AttachedAsync(2);

        Assert.Contains(log.All, l => l == "Information: Health reads containers' stats through Docker's stats API, a call per container every 5 seconds: "
            + "the stats helper stopped: awk: not found");
    }

    [Fact]
    public async Task Outside_a_container_there_is_no_helper_and_the_log_says_so_once()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        await using var stats = Stats(engine, log, image: _ => Task.FromResult<string?>(null));

        stats.Sampled(DateTime.UtcNow);
        await Eventually.UntilAsync(() => log.All.Count > 0, "the log line");
        stats.Sampled(DateTime.UtcNow);

        Assert.Equal(["Information: Health reads containers' stats through Docker's stats API, a call per container every 5 seconds: "
            + "Gitberth isn't running in a container here, so it has no stats helper"], log.All);
        Assert.Empty(engine.Steps);
        Assert.Null(stats.Fresh(DateTime.UtcNow));
    }

    [Fact]
    public async Task A_failed_look_at_its_own_image_is_tried_again_later_not_taken_for_no_container()
    {
        await using var engine = new StatsEngine();
        var log = new LogLines<HostStats>();
        var tries = new ConcurrentQueue<(int Failures, bool Worked)>();
        var looks = 0;
        await using var stats = Stats(engine, log,
            image: _ => Interlocked.Increment(ref looks) == 1
                ? throw new InvalidOperationException("Docker didn't say which image Gitberth's own container runs")
                : Task.FromResult<string?>("sha256:own"),
            retry: (n, worked) =>
            {
                tries.Enqueue((n, worked));
                return TimeSpan.FromMilliseconds(50);
            });

        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);
        await engine.PrintAsync(helper, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        await Eventually.UntilAsync(() => stats.Fresh(DateTime.UtcNow) is not null, "the second try's reading");

        Assert.Equal([(1, false)], tries);
        Assert.Equal(
        [
            "Information: Health reads containers' stats through Docker's stats API, a call per container every 5 seconds: "
                + "Gitberth couldn't read its own image (Docker didn't say which image Gitberth's own container runs)",
            "Information: Health reads every container's CPU, memory and network from the host's cgroup files, through its stats helper: no calls to Docker's stats API",
        ], log.All.Where(l => l.StartsWith("Information:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Only_outside_a_container_is_there_no_image_for_the_helper_and_one_docker_doesnt_give_is_a_failure()
    {
        var answer = new ProcessResult(1, "", "Error response from daemon: i/o timeout");
        DockerCli Cli(GitberthOptions o) => new(o) { Runner = (_, _, _) => Task.FromResult(answer) };
        var outside = new GitberthOptions { DataDir = Path.GetTempPath() };
        var inside = new GitberthOptions { DataDir = Path.GetTempPath(), OwnContainer = "gitberth" };

        Assert.Null(await ContainerStatsCollector.OwnImageOf(new SelfContainer(Cli(outside), outside, NullLogger<SelfContainer>.Instance))(CancellationToken.None));
        var own = ContainerStatsCollector.OwnImageOf(new SelfContainer(Cli(inside), inside, NullLogger<SelfContainer>.Instance));
        await Assert.ThrowsAsync<InvalidOperationException>(() => own(CancellationToken.None));

        answer = new ProcessResult(0, "sha256:own\n", "");
        Assert.Equal("sha256:own", await own(CancellationToken.None));
    }

    [Fact]
    public async Task A_helper_whose_create_failed_is_removed_by_its_name_in_case_docker_made_it()
    {
        await using var engine = new StatsEngine();
        var tries = new ConcurrentQueue<(int Failures, bool Worked)>();
        var refused = 0;
        // As a create whose answer was lost (a timeout): an error, though Docker may have made the container.
        engine.Refuse = call => call == "POST /containers/create" && Interlocked.Increment(ref refused) == 1
            ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "context deadline exceeded")
            : null;
        await using var stats = Stats(engine, NullLogger.Instance, retry: (n, worked) =>
        {
            tries.Enqueue((n, worked));
            return TimeSpan.FromMilliseconds(50);
        });

        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);

        // Its name was removed before the next helper was made, so none stays created and never started.
        var steps = engine.Steps;
        var removed = Assert.Single(steps, s => s.StartsWith("remove gitberth-helper-stats-", StringComparison.Ordinal));
        Assert.NotEqual($"remove {helper}", removed);
        Assert.True(steps.IndexOf(removed) < steps.IndexOf($"create {helper}"), string.Join(", ", steps));
        Assert.Equal([(1, false)], tries);
    }

    [Fact]
    public async Task A_stats_helper_left_behind_goes_before_the_first_and_others_helpers_stay()
    {
        await using var engine = new StatsEngine();
        engine.Others.Add((new string('e', 64), "gitberth-helper-stats-0123456789ab", "none", StatsHelper.Kind));
        engine.Others.Add((new string('f', 64), "gitberth-helper-files-0123456789ab", "none", "files"));
        await using var stats = Stats(engine, NullLogger.Instance);

        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);

        Assert.Equal(["remove gitberth-helper-stats-0123456789ab", $"create {helper}", $"attach {helper}"], engine.Steps.Take(3));
        Assert.DoesNotContain("remove gitberth-helper-files-0123456789ab", engine.Steps);
    }

    [Fact]
    public async Task When_gitberth_stops_its_helper_goes()
    {
        await using var engine = new StatsEngine();
        var stats = Stats(engine, NullLogger.Instance);
        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);
        await engine.PrintAsync(helper, Reading(DateTime.UtcNow, $"C {A} 1 2 3 max"));
        await Eventually.UntilAsync(() => stats.Current == helper, "its reading");

        await stats.DisposeAsync();

        Assert.Equal($"remove {helper}", engine.Steps[^1]);
        // No new one after the stop.
        stats.Sampled(DateTime.UtcNow);
        await Task.Delay(100);
        Assert.Single(engine.Made);
    }

    [Fact]
    public async Task The_helpers_own_few_calls_are_the_stats_loops_and_its_readings_are_none()
    {
        var calls = new DockerCalls();
        await using var engine = new StatsEngine(calls);
        await using var stats = Stats(engine, NullLogger.Instance);

        stats.Sampled(DateTime.UtcNow);
        var helper = await engine.AttachedAsync(1);
        for (var i = 0; i < 3; i++) await engine.PrintAsync(helper, Reading(DateTime.UtcNow, $"C {A} {i} 2 3 max"));
        await Eventually.UntilAsync(() => stats.Fresh(DateTime.UtcNow)?.Containers[A].CpuMicros == 2, "the third reading");

        // A helper costs a list (the sweep), its image's inspect, its create, the attach and its start: once an hour, whatever
        // it reads. The attach is counted though it goes on a connection of its own.
        Assert.Equal(["stats"], calls.Current.ByCaller().Select(c => c.Caller));
        Assert.Equal(
            ["GET containers/json", "GET images/{id}/json", "GET version", "POST containers/create", "POST containers/{id}/attach", "POST containers/{id}/start"],
            calls.Current.Calls.Select(c => c.Call).Order(StringComparer.Ordinal));
        Assert.All(calls.Current.Calls, c => Assert.Equal(1, c.Count));
    }

    // ---- The collector ----

    [Fact]
    public async Task The_collector_reads_what_the_helper_has_and_asks_dockers_api_for_the_rest()
    {
        await using var engine = new StatsEngine();
        engine.Others.Add((A, "web", "gitberth", null));
        engine.Others.Add((B, "worker", "gitberth", null));
        engine.Others.Add((H, "cloudflared", "host", null));
        engine.Others.Add((J, "sidecar", $"container:{A}", null));
        var options = new GitberthOptions { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-hoststats-" + Guid.NewGuid().ToString("N")[..8]) };
        Directory.CreateDirectory(options.DataDir);
        using var db = new ImageKit.Db();
        var log = new LogLines<ContainerStatsCollector>();
        var store = new StatsStore(options);
        var collector = new ContainerStatsCollector(TestEngines.Of(api: engine.Api), new HealthSettings(new SettingsService(db, ImageKit.Protector())), store,
            new ContainerEventWatcher(TestEngines.Home(api: engine.Api), store, NullLogger<ContainerEventWatcher>.Instance), log)
        {
            Host = Stats(engine, log),
        };
        try
        {
            // The first sample starts the helper; until it has read, every container is Docker's API's. The helper's first
            // reading comes from before that sample's: no point between them.
            var at = DateTime.UtcNow.AddSeconds(-1);
            await collector.SampleAsync(CancellationToken.None);
            Assert.Equal(1, engine.StatsOf(A));
            var helper = await engine.AttachedAsync(1);

            await engine.PrintAsync(helper, Reading(at,
                $"C {A} 10000000 104857600 10485760 max eth0:1000:5000",
                $"C {H} 1000 2048 0 max eth0:9:9 wlan0:9:9",
                $"C {J} 5000 4096 0 max eth0:1000:5000"));
            await Eventually.UntilAsync(() => collector.Host!.Fresh(DateTime.UtcNow) is not null, "the helper's reading");
            await collector.SampleAsync(CancellationToken.None);
            await engine.PrintAsync(helper, Reading(at.AddSeconds(5),
                $"C {A} 12500000 115343360 10485760 max eth0:6000:5000",
                $"C {H} 251000 2048 0 max eth0:99:99 wlan0:99:99",
                $"C {J} 5000 4096 0 max eth0:6000:5000"));
            await Eventually.UntilAsync(() => collector.Host!.Fresh(DateTime.UtcNow)?.ReadAt == at.AddSeconds(5), "the next reading");
            await collector.SampleAsync(CancellationToken.None);

            // Only the worker, which the helper hadn't read, was asked of Docker after the first sample.
            Assert.Equal((1, 3, 1, 1), (engine.StatsOf(A), engine.StatsOf(B), engine.StatsOf(H), engine.StatsOf(J)));
            var web = collector.Current.Containers.Single(c => c.Name == "web");
            var point = Assert.Single(web.Recent);
            Assert.Equal(at.AddSeconds(5), point.Time);
            Assert.Equal(50, point.Cpu, 3);
            Assert.Equal((1000, 0), (point.RxRate!.Value, point.TxRate!.Value));
            Assert.Equal(104_857_600UL, web.MemoryBytes);
            Assert.Equal(StatsEngine.HostMemory, web.MemoryLimit);
            // The host's network: no traffic of its own; on the web's network: the web's.
            Assert.Null(Assert.Single(collector.Current.Containers.Single(c => c.Name == "cloudflared").Recent).RxRate);
            Assert.Equal(5, Assert.Single(collector.Current.Containers.Single(c => c.Name == "cloudflared").Recent).Cpu, 3);
            Assert.Equal(1000, Assert.Single(collector.Current.Containers.Single(c => c.Name == "sidecar").Recent).RxRate!.Value, 3);
            Assert.Contains(log.All, l => l == "Debug: The stats helper has no reading of worker: Docker's stats API is asked for it");

            // No new reading since: no new point, and still no call for the ones it has.
            await collector.SampleAsync(CancellationToken.None);
            Assert.Single(collector.Current.Containers.Single(c => c.Name == "web").Recent);
            Assert.Equal((1, 4), (engine.StatsOf(A), engine.StatsOf(B)));
        }
        finally
        {
            await collector.Host!.DisposeAsync();
            try { Directory.Delete(options.DataDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_reading_two_intervals_old_isnt_used_and_without_a_helper_every_container_is_the_apis()
    {
        await using var engine = new StatsEngine();
        engine.Others.Add((A, "web", "gitberth", null));
        var options = new GitberthOptions { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-hoststats-" + Guid.NewGuid().ToString("N")[..8]) };
        Directory.CreateDirectory(options.DataDir);
        using var db = new ImageKit.Db();
        var store = new StatsStore(options);
        var settings = new HealthSettings(new SettingsService(db, ImageKit.Protector()));
        var events = new ContainerEventWatcher(TestEngines.Home(api: engine.Api), store, NullLogger<ContainerEventWatcher>.Instance);
        var collector = new ContainerStatsCollector(TestEngines.Of(api: engine.Api), settings, store, events, NullLogger<ContainerStatsCollector>.Instance)
        {
            Host = Stats(engine, NullLogger.Instance),
        };
        try
        {
            await collector.SampleAsync(CancellationToken.None);
            var helper = await engine.AttachedAsync(1);
            await engine.PrintAsync(helper, Reading(DateTime.UtcNow.AddSeconds(-11), $"C {A} 1 2 3 max eth0:1:1"));
            await Eventually.UntilAsync(() => collector.Host!.Current == helper, "the late reading taken");

            await collector.SampleAsync(CancellationToken.None);
            Assert.Equal(2, engine.StatsOf(A));

            // Without a helper (no SelfContainer, as in tests and outside a container): Docker's API, as it always was.
            var plain = new ContainerStatsCollector(TestEngines.Of(api: engine.Api), settings, store, events, NullLogger<ContainerStatsCollector>.Instance);
            Assert.Null(plain.Host);
            await plain.SampleAsync(CancellationToken.None);
            Assert.Equal(3, engine.StatsOf(A));
        }
        finally
        {
            await collector.Host!.DisposeAsync();
            try { Directory.Delete(options.DataDir, recursive: true); } catch (IOException) { }
        }
    }
}

/// <summary>
/// Docker as the stats helper meets it, in memory: a few containers of a test's, and the helpers made, attached to, started
/// and removed by name (each step written down, in order). A helper's attach is served over a connection of its own (a
/// loopback listener DockerApi dials, as Docker hands an attach over): 101, then whatever the test prints, framed as
/// Docker frames a container's output, until the test ends it. Docker's stats API answers for every container, counted.
/// </summary>
internal sealed class StatsEngine : IAsyncDisposable
{
    public const ulong HostMemory = 8_589_934_592;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private readonly object _gate = new();
    private readonly Dictionary<string, (bool Running, string? Kind)> _helpers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TcpClient> _attached = new(StringComparer.Ordinal);
    private readonly List<string> _attachOrder = [];
    private readonly ConcurrentDictionary<string, int> _stats = new(StringComparer.Ordinal);

    /// <param name="calls">Where DockerApi counts each call it makes; none by default.</param>
    public StatsEngine(DockerCalls? calls = null)
    {
        _listener.Start();
        _accepting = AcceptAsync();
        Engine = new EngineAnswers(AnswerAsync);
        Api = new DockerApi($"tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}", Engine, calls);
    }

    public EngineAnswers Engine { get; }

    public DockerApi Api { get; }

    /// <summary>The containers Docker lists besides the helpers Gitberth makes: full ID, name, network mode, helper kind.</summary>
    public List<(string Id, string Name, string NetworkMode, string? Kind)> Others { get; } = [];

    /// <summary>Every helper made, in order: its name and its create body.</summary>
    public List<(string Name, JsonObject Body)> Made { get; } = [];

    /// <summary>"create X", "attach X", "start X", "remove X", in order.</summary>
    public List<string> Steps
    {
        get
        {
            lock (_gate) return [.. _steps];
        }
    }

    private readonly List<string> _steps = [];

    /// <summary>"METHOD /path" (no API version, no query): an answer in place of Docker's own, or null for it.</summary>
    public Func<string, HttpResponseMessage?>? Refuse { get; set; }

    /// <summary>How many times Docker's stats API was asked for the container.</summary>
    public int StatsOf(string id) => _stats.GetValueOrDefault(id);

    /// <summary>The <paramref name="count"/>th helper attached to (waits for it): its name.</summary>
    public async Task<string> AttachedAsync(int count)
    {
        await Eventually.UntilAsync(() =>
        {
            lock (_gate) return _attachOrder.Count >= count;
        }, $"helper {count} attached to");
        lock (_gate) return _attachOrder[count - 1];
    }

    public Task StartedAsync(string helper) => Eventually.UntilAsync(() => Steps.Contains($"start {helper}"), $"{helper} started");

    /// <summary>The helper prints <paramref name="text"/>: on stdout (1) or stderr (2).</summary>
    public async Task PrintAsync(string helper, string text, byte stream = 1)
    {
        await StartedAsync(helper);
        TcpClient client;
        lock (_gate) client = _attached[helper];
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + payload.Length];
        frame[0] = stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        await client.GetStream().WriteAsync(frame);
    }

    /// <summary>The helper ends: its output with it, and Docker removes it (AutoRemove).</summary>
    public void End(string helper)
    {
        lock (_gate)
        {
            _helpers.Remove(helper);
            if (_attached.Remove(helper, out var client)) client.Dispose();
        }
    }

    private Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        var call = $"{request.Method.Method} {path}";
        if (Refuse?.Invoke(call) is { } refused) return Task.FromResult(refused);
        if (call == "GET /info")
            return Task.FromResult(EngineAnswers.Json($$"""{"Name":"host","NCPU":4,"MemTotal":{{HostMemory}},"ServerVersion":"29.0.0"}"""));
        if (call == "GET /containers/json")
            lock (_gate)
                return Task.FromResult(EngineAnswers.Json(new JsonArray([
                    .. Others.Select(c => (JsonNode?)Listed(c.Id, c.Name, c.NetworkMode, c.Kind)),
                    .. _helpers.Where(h => h.Value.Running).Select(h => (JsonNode?)Listed("id-" + h.Key, h.Key, "none", h.Value.Kind)),
                ]).ToJsonString()));
        if (call.StartsWith("GET /images/", StringComparison.Ordinal)) return Task.FromResult(EngineAnswers.Json("""{"Id":"sha256:own","Config":{"Volumes":{"/data":{}}}}"""));
        if (call == "POST /containers/create") return CreateAsync(request, ct);
        if (Regex.Match(path, "^/containers/([^/]+)/stats$") is { Success: true } s)
        {
            var n = _stats.AddOrUpdate(s.Groups[1].Value, 1, (_, v) => v + 1);
            return Task.FromResult(EngineAnswers.Json(new JsonObject
            {
                ["read"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                ["cpu_stats"] = new JsonObject { ["cpu_usage"] = new JsonObject { ["total_usage"] = n * 1_000_000_000L } },
                ["memory_stats"] = new JsonObject { ["usage"] = 1048576, ["stats"] = new JsonObject { ["inactive_file"] = 0 }, ["limit"] = HostMemory },
                ["networks"] = new JsonObject { ["eth0"] = new JsonObject { ["rx_bytes"] = n, ["tx_bytes"] = n } },
            }.ToJsonString()));
        }
        if (Regex.Match(path, "^/containers/([^/]+)(/start|/json)?$") is { Success: true } m)
        {
            var name = Uri.UnescapeDataString(m.Groups[1].Value);
            lock (_gate)
            {
                switch (request.Method.Method, m.Groups[2].Value)
                {
                    case ("POST", "/start"):
                        _steps.Add($"start {name}");
                        if (!_helpers.ContainsKey(name)) return Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}"));
                        _helpers[name] = (true, _helpers[name].Kind);
                        return Task.FromResult(EngineAnswers.NoContent());
                    case ("DELETE", ""):
                        _steps.Add($"remove {name}");
                        if (_attached.Remove(name, out var client)) client.Dispose();
                        return Task.FromResult(_helpers.Remove(name) || Others.RemoveAll(o => o.Name == name) > 0
                            ? EngineAnswers.NoContent()
                            : EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}"));
                    case ("GET", "/json"):
                        return Task.FromResult(_helpers.TryGetValue(name, out var h)
                            ? EngineAnswers.Json(new JsonObject { ["Id"] = "id-" + name, ["State"] = new JsonObject { ["Running"] = h.Running } }.ToJsonString())
                            : EngineAnswers.Error(HttpStatusCode.NotFound, $"No such container: {name}"));
                }
            }
        }
        return Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"page not found: {call}"));
    }

    private static JsonObject Listed(string id, string name, string networkMode, string? kind) => new()
    {
        ["Id"] = id, ["Names"] = new JsonArray("/" + name), ["Image"] = "app", ["State"] = "running", ["Status"] = "Up",
        ["Labels"] = kind is null ? new JsonObject() : new JsonObject { [HostScanHelper.Label] = kind },
        ["HostConfig"] = new JsonObject { ["NetworkMode"] = networkMode },
    };

    private async Task<HttpResponseMessage> CreateAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var name = Uri.UnescapeDataString(Regex.Match(request.RequestUri!.Query, "name=([^&]+)").Groups[1].Value);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
        lock (_gate)
        {
            Made.Add((name, body));
            _steps.Add($"create {name}");
            _helpers[name] = (false, (string?)body["Labels"]?[HostScanHelper.Label]);
        }
        return EngineAnswers.Json($$"""{"Id":"id-{{name}}","Warnings":[]}""", HttpStatusCode.Created);
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // POST /v1.xx/containers/{name}/attach?stream=1&stdout=1&stderr=1, hijacked: 101, then what the test prints.
    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
        var lines = head.ToString().Split("\r\n");
        var length = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(l => int.Parse(l[15..].Trim(), CultureInfo.InvariantCulture)).FirstOrDefault();
        await stream.ReadExactlyAsync(new byte[length]);
        var match = Regex.Match(lines[0], "^POST /v[0-9.]+/containers/([^/]+)/attach\\?stream=1&stdout=1&stderr=1 HTTP/1.1$");
        var name = match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : "";
        bool there;
        lock (_gate)
        {
            there = _helpers.ContainsKey(name);
            if (there)
            {
                _attached[name] = client;
                _attachOrder.Add(name);
                _steps.Add($"attach {name}");
            }
        }
        if (!there)
        {
            var said = Encoding.UTF8.GetBytes($$"""{"message":"No such container: {{name}}"}""");
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: {said.Length}\r\n\r\n"));
            await stream.WriteAsync(said);
            client.Dispose();
            return;
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.multiplexed-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"));
        try
        {
            // Until Gitberth lets go of it (or the test ended it).
            await stream.CopyToAsync(Stream.Null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        lock (_gate)
            if (_attached.TryGetValue(name, out var current) && current == client) _attached.Remove(name);
        client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        lock (_gate)
        {
            foreach (var client in _attached.Values) client.Dispose();
            _attached.Clear();
        }
        await _accepting;
        Api.Dispose();
    }
}
