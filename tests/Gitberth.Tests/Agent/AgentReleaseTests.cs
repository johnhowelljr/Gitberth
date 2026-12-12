using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Agent;
using Gitberth.Docker;
using Gitberth.Logs;
using Gitberth.Network;
using LogRecord = Gitberth.Agent.LogRecord;
using LogStore = Gitberth.Agent.LogStore;

namespace Gitberth.Tests.Agent;

/// <summary>
/// A deploy's release command in a server's new container (M6a1): run.json carries it, the agent runs it before the app
/// (through /bin/sh -c, as an exec runs), keeps what it prints and how it ended for GET /gitberth/release, and says in its
/// folder that it ran for its deploy, so a later start of the container doesn't run it again. And a follow of the logs
/// with until ends there, as Docker's does.
/// </summary>
public sealed class AgentReleaseTests : IDisposable
{
    private const string Key = "the-agents-key-0123456789abcdef";
    private readonly string _dir = Directory.CreateTempSubdirectory("gbagent-release-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Reads_the_release_command_and_its_time_limit_from_runjson()
    {
        var spec = RunSpec.Parse("""{"Cmd": ["node", "server.js"], "Release": {"Command": "npm run migrate", "TimeoutSeconds": 90}}""");

        Assert.Equal("npm run migrate", spec.ReleaseCommand());
        Assert.Equal(TimeSpan.FromSeconds(90), spec.Release!.Timeout);
        // Ten minutes without one of its own; none for an empty command or none at all.
        Assert.Equal(TimeSpan.FromMinutes(10), RunSpec.Parse("""{"Cmd": ["x"], "Release": {"Command": "y"}}""").Release!.Timeout);
        Assert.Null(RunSpec.Parse("""{"Cmd": ["x"], "Release": {"Command": "  "}}""").ReleaseCommand());
        Assert.Null(RunSpec.Parse("""{"Cmd": ["x"]}""").ReleaseCommand());
    }

    [Fact]
    public void Runs_the_release_through_the_shell_as_an_exec_and_keeps_what_it_printed()
    {
        var launcher = new ScriptedLauncher(c => new ScriptedProcess(c, (_, o, e) =>
        {
            o.Write("migrating\n"u8);
            e.Write("a warning\n"u8);
            o.Write("done"u8);
            return 0;
        }));
        var run = new ReleaseRun(12);
        var started = 0;

        ReleaseRunner.Run(run, launcher, "npm run migrate", TimeSpan.FromSeconds(30), null, pid => started = pid);

        var config = Assert.Single(launcher.Started);
        Assert.Equal(["/bin/sh", "-c", "npm run migrate"], config.Cmd);
        // As the app's user, in its folder (the launcher's own), with nothing on its stdin.
        Assert.Equal((null, null, false, false, true, true), (config.User, config.WorkingDir, config.Tty, config.AttachStdin, config.AttachStdout, config.AttachStderr));
        Assert.Equal(4242, started);
        Assert.Equal((ReleaseRun.Succeeded, 0, true), (run.State, run.ExitCode, run.Ok));
        var answer = run.Answer(0);
        var said = Encoding.UTF8.GetString(answer.Output);
        Assert.Contains("migrating\n", said);
        Assert.Contains("a warning\n", said);
        Assert.Contains("done", said);
        Assert.Equal((12, 0L, (long)answer.Output.Length, false), (answer.Deployment, answer.From, answer.Next, answer.Dropped));
    }

    [Fact]
    public void A_release_that_fails_couldnt_start_or_runs_too_long_says_how()
    {
        var failed = new ReleaseRun(1);
        ReleaseRunner.Run(failed, new ScriptedLauncher(c => new ScriptedProcess(c, (_, o, _) =>
        {
            o.Write("no database\n"u8);
            return 3;
        })), "x", TimeSpan.FromSeconds(30), null);
        Assert.Equal((ReleaseRun.Failed, 3, false), (failed.State, failed.ExitCode, failed.Ok));
        Assert.Equal("no database\n", Encoding.UTF8.GetString(failed.Answer(0).Output));

        var noShell = new ReleaseRun(2);
        ReleaseRunner.Run(noShell, new ScriptedLauncher(_ => throw new SpawnException(Libc.ENOENT, "exec: \"/bin/sh\": stat /bin/sh: no such file or directory")), "x",
            TimeSpan.FromSeconds(30), null);
        var answer = noShell.Answer(0);
        Assert.Equal((ReleaseRun.Failed, 127), (answer.State, answer.ExitCode));
        Assert.Contains("/bin/sh", answer.Error);

        // Past its limit: killed, and it says so.
        ScriptedProcess? hanging = null;
        var timedOut = new ReleaseRun(3);
        ReleaseRunner.Run(timedOut, new ScriptedLauncher(c => hanging = new ScriptedProcess(c, null)), "sleep 600", TimeSpan.FromMilliseconds(200), null);
        Assert.True(hanging!.Killed);
        Assert.Equal((ReleaseRun.TimedOut, 137), (timedOut.State, timedOut.ExitCode));
    }

    [Fact]
    public void Keeps_the_last_64_kib_of_what_it_printed_and_gives_it_from_where_the_reader_stopped()
    {
        var run = new ReleaseRun(5);
        run.Append("first\n"u8);
        var first = run.Answer(0);
        Assert.Equal(("first\n", 6L), (Encoding.UTF8.GetString(first.Output), first.Next));
        run.Append("second\n"u8);
        // From where the last answer ended: only what came since.
        Assert.Equal("second\n", Encoding.UTF8.GetString(run.Answer(first.Next).Output));
        Assert.Empty(run.Answer(13).Output);

        // More than it keeps: what was asked for and went is said to be gone.
        run.Append(new byte[ReleaseRun.MaxOutput]);
        var late = run.Answer(first.Next);
        Assert.True(late.Dropped);
        Assert.Equal(ReleaseRun.MaxOutput, late.Output.Length);
        Assert.Equal(13L + ReleaseRun.MaxOutput, late.Next);
        Assert.Equal(late.Next - ReleaseRun.MaxOutput, late.From);
    }

    [Fact]
    public void Says_in_its_folder_which_deploys_release_ran_so_a_later_start_doesnt_run_it_again()
    {
        Assert.False(ReleaseRunner.RanAlready(_dir, 7));

        ReleaseRunner.MarkDone(_dir, 7);

        Assert.True(ReleaseRunner.RanAlready(_dir, 7));
        // Another deploy's container never takes it for its own.
        Assert.False(ReleaseRunner.RanAlready(_dir, 8));
        Assert.Equal("7\n", File.ReadAllText(Path.Combine(_dir, ReleaseRunner.DoneFile)));
    }

    [Fact]
    public async Task Answers_how_the_release_goes_and_what_it_printed_from_a_byte_on()
    {
        using var logs = LogStore.Open(Path.Combine(_dir, "logs"));
        ReleaseRun? release = null;
        var api = new AgentApi(new AgentKey(Key), logs, new ExecTable(), new ScriptedLauncher(c => new ScriptedProcess(c, (_, _, _) => 0)), () => null,
            new ContainerArchive(Path.Combine(_dir, "agent")), () => release);
        using var server = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), api);
        server.Start();
        using var client = DockerApi.ForAgent("127.0.0.1", Key, server.Port);

        // None at this start.
        var none = JsonNode.Parse(await client.SendAsync(HttpMethod.Get, "gitberth/release"))!;
        Assert.Equal(("none", 0L), ((string?)none["State"], (long?)none["Next"]));

        release = new ReleaseRun(9);
        release.Append("step one\n"u8);
        var running = JsonNode.Parse(await client.SendAsync(HttpMethod.Get, "gitberth/release?from=0"))!;
        Assert.Equal(("running", 9, 9L), ((string?)running["State"], (int?)running["Deployment"], (long?)running["Next"]));
        Assert.Equal("step one\n", Encoding.UTF8.GetString(Convert.FromBase64String((string)running["Output"]!)));

        release.Append("step two\n"u8);
        release.End(ReleaseRun.Failed, 2, null);
        var ended = JsonNode.Parse(await client.SendAsync(HttpMethod.Get, "gitberth/release?from=9"))!;
        Assert.Equal(("failed", 2, 18L), ((string?)ended["State"], (int?)ended["ExitCode"], (long?)ended["Next"]));
        Assert.Equal("step two\n", Encoding.UTF8.GetString(Convert.FromBase64String((string)ended["Output"]!)));

        // Without the key, nothing.
        using var stranger = DockerApi.ForAgent("127.0.0.1", "not-" + Key, server.Port);
        Assert.Equal(401, (await Assert.ThrowsAsync<DockerApiException>(() => stranger.SendAsync(HttpMethod.Get, "gitberth/release"))).Status);
    }

    [Fact]
    public async Task A_follow_with_until_gives_whats_kept_up_to_it_and_ends_there()
    {
        using var logs = LogStore.Open(Path.Combine(_dir, "logs"));
        var api = new AgentApi(new AgentKey(Key), logs, new ExecTable(), new ScriptedLauncher(c => new ScriptedProcess(c, (_, _, _) => 0)), () => null,
            new ContainerArchive(Path.Combine(_dir, "agent")));
        using var server = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), api);
        server.Start();
        var t0 = DateTime.UtcNow.AddMinutes(-10);
        logs.Append(1, LogRecord.Nanos(t0), "early\n"u8);
        logs.Append(1, LogRecord.Nanos(t0.AddMinutes(2)), "middle\n"u8);
        logs.Append(1, LogRecord.Nanos(t0.AddMinutes(4)), "late\n"u8);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Key);
        string Seconds(DateTime at) => ((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond).ToString(System.Globalization.CultureInfo.InvariantCulture);

        // An until in the past: what's kept from since to until, and the answer ends at once although it follows.
        var past = await http.GetByteArrayAsync($"v1.47/containers/app/logs?stdout=1&follow=1&since={Seconds(t0.AddMinutes(1))}&until={Seconds(t0.AddMinutes(3))}");
        Assert.Equal("middle\n", LogStream.Text(past, tty: false));

        // An until a moment ahead: lines as they come, then the answer ends when it's passed, with the app still running.
        var soon = DateTime.UtcNow.AddSeconds(2);
        using var response = await http.GetAsync($"v1.47/containers/app/logs?stdout=1&follow=1&since={Seconds(DateTime.UtcNow.AddSeconds(-1))}&until={Seconds(soon)}",
            HttpCompletionOption.ResponseHeadersRead);
        logs.Append(1, LogRecord.Nanos(DateTime.UtcNow), "now\n"u8);
        var body = await response.Content.ReadAsByteArrayAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("now\n", LogStream.Text(body, tty: false));
        Assert.True(DateTime.UtcNow >= soon.AddSeconds(-1));
    }
}
