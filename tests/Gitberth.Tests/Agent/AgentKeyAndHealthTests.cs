using System.Runtime.InteropServices;
using System.Text;
using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>The agent's key (compared in constant time, taken from the environment and wiped there), its exec table, and its health check.</summary>
public sealed class AgentKeyAndHealthTests
{
    [Fact]
    public void Accepts_only_its_own_key_as_a_bearer()
    {
        var key = new AgentKey("s3cr3t-key-0123456789");

        Assert.True(key.Accepts("Bearer s3cr3t-key-0123456789"));
        Assert.True(key.Accepts("bearer s3cr3t-key-0123456789 "));
        foreach (var wrong in new[]
                 {
                     null, "", "Bearer", "Bearer ", "s3cr3t-key-0123456789", "Basic s3cr3t-key-0123456789", "Bearer s3cr3t-key-012345678",
                     "Bearer s3cr3t-key-01234567890", "Bearer S3CR3T-KEY-0123456789", "Bearer x3cr3t-key-0123456789",
                 })
            Assert.False(key.Accepts(wrong), wrong);
    }

    [Fact]
    public void Compares_every_byte_whatever_the_first_difference_and_never_an_empty_key()
    {
        Assert.True(AgentKey.Same("abc"u8, "abc"u8));
        Assert.False(AgentKey.Same("abd"u8, "abc"u8));
        Assert.False(AgentKey.Same("ab"u8, "abc"u8));
        Assert.False(AgentKey.Same("abcd"u8, "abc"u8));
        Assert.False(AgentKey.Same(""u8, ""u8));
        Assert.False(AgentKey.Same(""u8, "abc"u8));
    }

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int SetEnv(string name, string value, int overwrite);

    [DllImport("libc", EntryPoint = "unsetenv")]
    private static extern int UnsetEnv(string name);

    [DllImport("libc", EntryPoint = "getenv")]
    private static extern nint GetEnv(string name);

    [Fact]
    public void Takes_its_key_from_the_environment_and_wipes_its_value_there()
    {
        if (!OperatingSystem.IsLinux()) return;
        UnsetEnv(AgentKey.Variable);
        Assert.Null(AgentKey.TakeFromEnvironment());
        SetEnv(AgentKey.Variable, "", 1);
        Assert.Null(AgentKey.TakeFromEnvironment());
        try
        {
            SetEnv(AgentKey.Variable, "taken-key", 1);
            var key = AgentKey.TakeFromEnvironment();

            Assert.NotNull(key);
            Assert.True(key.Accepts("Bearer taken-key"));
            // The value's bytes are zeros now, where the environment keeps them.
            Assert.Equal(0, Marshal.ReadByte(GetEnv(AgentKey.Variable)));
        }
        finally
        {
            UnsetEnv(AgentKey.Variable);
        }
    }

    private static ExecConfig Config(params string[] cmd) => new(cmd, null, null, null, false, false, true, true);

    [Fact]
    public void Keeps_execs_by_their_docker_shaped_id_while_they_run_and_a_while_after()
    {
        var clock = new FakeClock();
        var table = new ExecTable(clock);

        var exec = table.Add(Config("true"))!;
        Assert.Matches("^[0-9a-f]{64}$", exec.Id);
        Assert.Same(exec, table.Get(exec.Id));
        Assert.Null(table.Get("nope"));
        Assert.True(exec.TryStart());
        Assert.False(exec.TryStart());
        Assert.False(exec.Running);
        exec.Finish(3, table.Now);
        Assert.Equal((false, 3), (exec.Running, exec.ExitCode));

        // Kept for a while after it ended, then gone at the next exec's making; one never started goes as well.
        var unstarted = table.Add(Config("x"))!;
        clock.Advance(ExecTable.Keep + TimeSpan.FromSeconds(1));
        var next = table.Add(Config("y"))!;
        Assert.Null(table.Get(exec.Id));
        Assert.Null(table.Get(unstarted.Id));
        Assert.Same(next, table.Get(next.Id));
        Assert.Equal(1, table.Count);
    }

    [Fact]
    public void Never_holds_more_than_its_limit_and_refuses_a_new_one_only_when_every_one_runs()
    {
        var table = new ExecTable(new FakeClock());
        var first = table.Add(Config("a"))!;
        for (var i = 1; i < ExecTable.MaxEntries; i++) table.Add(Config("a"));
        Assert.Equal(ExecTable.MaxEntries, table.Count);

        // Full: the oldest that isn't running goes.
        Assert.NotNull(table.Add(Config("b")));
        Assert.Null(table.Get(first.Id));
        Assert.Equal(ExecTable.MaxEntries, table.Count);

        var running = new FakeTable(ExecTable.MaxEntries);
        Assert.Null(running.Table.Add(Config("c")));
    }

    // A table every exec of which runs.
    private sealed class FakeTable
    {
        public ExecTable Table { get; } = new(new FakeClock());

        public FakeTable(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var e = Table.Add(Config("run"))!;
                e.TryStart();
                e.Begin(new StillRunning());
            }
        }
    }

    private sealed class StillRunning : IExecProcess
    {
        public int Pid => 42;
        public Stream? Input => null;
        public Stream? Output => null;
        public Stream? Errors => null;
        public Task<int> Exited { get; } = new TaskCompletionSource<int>().Task;
        public void EndInput() { }
        public bool Resize(int rows, int cols) => false;
        public void StopReading() { }
        public void Kill() { }
        public void Dispose() { }
    }

    private static readonly DateTime Started = new(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

    private static HealthMonitor Monitor(long startPeriodSeconds = 0, int retries = 2) =>
        new(new HealthConfig
        {
            Test = ["CMD", "check"], Interval = 10_000_000_000, StartInterval = 2_000_000_000, StartPeriod = startPeriodSeconds * 1_000_000_000, Retries = retries,
        }, _ => throw new InvalidOperationException("not run here"), Started);

    private static ProbeResult Probe(int second, int exit, string output = "") =>
        new(Started.AddSeconds(second), Started.AddSeconds(second).AddMilliseconds(5), exit, output);

    [Fact]
    public void Is_healthy_after_a_check_that_passes_and_unhealthy_after_its_retries_fail_in_a_row()
    {
        var health = Monitor(retries: 2);
        Assert.Equal(HealthMonitor.Starting, health.Status);

        health.Record(Probe(10, 0, "fine"));
        Assert.Equal((HealthMonitor.Healthy, 0), (health.Status, health.Answer().FailingStreak));
        health.Record(Probe(20, 1, "down"));
        Assert.Equal((HealthMonitor.Healthy, 1), (health.Status, health.Answer().FailingStreak));
        health.Record(Probe(30, 1));
        Assert.Equal((HealthMonitor.Unhealthy, 2), (health.Status, health.Answer().FailingStreak));
        health.Record(Probe(40, 0));
        Assert.Equal((HealthMonitor.Healthy, 0), (health.Status, health.Answer().FailingStreak));

        var answer = health.Answer();
        Assert.Equal(4, answer.Log.Count);
        Assert.Equal(("2026-12-09T15:00:10Z", "2026-12-09T15:00:10.005Z", 0, "fine"), (answer.Log[0].Start, answer.Log[0].End, answer.Log[0].ExitCode, answer.Log[0].Output));
    }

    [Fact]
    public void Doesnt_count_failures_in_the_start_period_until_its_first_pass()
    {
        var health = Monitor(startPeriodSeconds: 60, retries: 1);
        health.Record(Probe(5, 1));
        health.Record(Probe(10, 1));
        Assert.Equal((HealthMonitor.Starting, 0), (health.Status, health.Answer().FailingStreak));
        // Past the start period, a failure counts.
        health.Record(Probe(61, 1));
        Assert.Equal(HealthMonitor.Unhealthy, health.Status);

        // Healthy once within it: a failure counts from then on.
        var early = Monitor(startPeriodSeconds: 60, retries: 1);
        early.Record(Probe(5, 0));
        early.Record(Probe(7, 1));
        Assert.Equal(HealthMonitor.Unhealthy, early.Status);
    }

    [Fact]
    public void Waits_the_start_interval_while_starting_in_the_start_period_else_the_interval()
    {
        var health = Monitor(startPeriodSeconds: 60);
        Assert.Equal(TimeSpan.FromSeconds(2), health.NextWait(Started.AddSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(10), health.NextWait(Started.AddSeconds(61)));
        health.Record(Probe(3, 0));
        Assert.Equal(TimeSpan.FromSeconds(10), health.NextWait(Started.AddSeconds(4)));
        Assert.Equal(TimeSpan.FromSeconds(10), Monitor().NextWait(Started));
    }

    [Fact]
    public void Keeps_the_last_five_checks_each_with_four_kib_of_output_at_most()
    {
        var health = Monitor();
        for (var i = 0; i < 7; i++) health.Record(Probe(i, 0, i == 6 ? new string('x', 5000) + "é" : $"run {i}"));

        var log = health.Answer().Log;
        Assert.Equal(HealthMonitor.MaxLog, log.Count);
        Assert.Equal("run 2", log[0].Output);
        Assert.Equal(HealthMonitor.MaxOutput, Encoding.UTF8.GetByteCount(log[^1].Output));
    }

    [Theory]
    [InlineData(0L, "0s")]
    [InlineData(5L, "500ns")]
    [InlineData(15L, "1.5µs")]
    [InlineData(5_000_000L, "500ms")]
    [InlineData(300_000_000L, "30s")]
    [InlineData(15_000_000L, "1.5s")]
    [InlineData(900_000_000L, "1m30s")]
    [InlineData(36_000_000_000L, "1h0m0s")]
    [InlineData(36_610_000_000L, "1h1m1s")]
    public void Writes_a_duration_as_go_does(long ticks, string text) => Assert.Equal(text, HealthMonitor.GoDuration(TimeSpan.FromTicks(ticks)));

    [Fact]
    public async Task Runs_its_check_on_its_interval_until_stopped()
    {
        var runs = 0;
        var health = new HealthMonitor(new HealthConfig { Test = ["CMD", "x"], Interval = 20_000_000, Retries = 1 },
            _ => Interlocked.Increment(ref runs) switch
            {
                1 => new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, "ok"),
                2 => throw new InvalidOperationException("it broke"),
                _ => new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 1, "no"),
            }, DateTime.UtcNow);
        var thread = health.Start();
        await Eventually.UntilAsync(() => Volatile.Read(ref runs) >= 3, "three checks");
        health.Stop();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        var log = health.Answer().Log;
        Assert.Equal(HealthMonitor.Unhealthy, health.Status);
        Assert.Contains(log, l => l is { ExitCode: -1, Output: "it broke" });
    }

    [Fact]
    public void Runs_a_check_through_the_launcher_with_its_output_and_kills_one_past_its_timeout()
    {
        var config = new HealthConfig { Test = ["CMD-SHELL", "check"] };
        var now = () => Started;

        var passing = new ScriptedLauncher(c => new ScriptedProcess(c, (_, output, errors) =>
        {
            output.Write("all "u8);
            errors.Write("good"u8);
            return 0;
        }));
        var ok = HealthMonitor.Probe(passing, config, TimeSpan.FromSeconds(5), now);
        Assert.Equal((0, 8), (ok.ExitCode, ok.Output.Length));
        Assert.Equal(["/bin/sh", "-c", "check"], passing.Started.Single().Cmd);

        var hanging = new ScriptedLauncher(c => new ScriptedProcess(c, null));
        var late = HealthMonitor.Probe(hanging, config, TimeSpan.FromMilliseconds(50), now);
        Assert.Equal((-1, "Health check exceeded timeout (50ms)"), (late.ExitCode, late.Output));
        Assert.True(((ScriptedProcess)hanging.Processes.Single()).Killed);

        var missing = new ScriptedLauncher(_ => throw new SpawnException(Libc.ENOENT, "exec: \"/bin/sh\": stat /bin/sh: no such file or directory"));
        Assert.Equal((-1, "exec: \"/bin/sh\": stat /bin/sh: no such file or directory"), (HealthMonitor.Probe(missing, config, TimeSpan.FromSeconds(1), now).ExitCode,
            HealthMonitor.Probe(missing, config, TimeSpan.FromSeconds(1), now).Output));
    }
}
