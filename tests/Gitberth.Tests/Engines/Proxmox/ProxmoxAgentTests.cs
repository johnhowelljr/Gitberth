using System.Globalization;
using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Agent;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Logs;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// The agent behind a Proxmox engine's faces: a container Gitberth made on the server for one of its apps (its number in
/// the server's range, its labels this install's and the app's, the app running there with its key) has its logs, commands,
/// terminal, files and health answered by Gitberth's agent in it, at the container's own address, with the app's key; the
/// owner's own containers, another Gitberth's, and any outside the range or of an app on another server have none of it, and
/// the agent is never asked about them. The app's key is read again when the agent refuses the one kept, and the
/// container's address when its agent can't be reached at the one kept. The agent here is Gitberth's own, in this process.
/// </summary>
public sealed class ProxmoxAgentTests : IDisposable
{
    private const string Shop = "gb-shop";
    private const string NotYet = "isn't available on Proxmox LXC yet.";

    private readonly ProxmoxStandIn _server = new();
    private readonly AgentStandIn _agent = new();
    private readonly KeysStandIn _keys = new(ServerAgents.Install);
    private readonly ProxmoxEngine _engine;

    public ProxmoxAgentTests()
    {
        // Gitberth's app shop (ID 7) on this server, its container in the range, running with the agent.
        _keys.Apps[7] = ("pve-1", AgentStandIn.Key);
        _server.App(9001, Shop, notes: ServerAgents.Notes(7, "shop"));
        // The owner's own container; another Gitberth's (another install); one of this install's outside the range; one of
        // an app that runs on another server.
        _server.App(101, "shop", notes: EngineAppsTests.ShopNotes);
        _server.App(9002, "gb-theirs", notes: ServerAgents.Notes(7, "theirs", install: "11111111-2222-3333-4444-555555555555"));
        _server.App(102, "gb-outside", notes: ServerAgents.Notes(7, "outside"));
        _keys.Apps[8] = ("pve-2", AgentStandIn.Key);
        _server.App(9003, "gb-elsewhere", notes: ServerAgents.Notes(8, "elsewhere"));
        _engine = _server.Engine(_keys, _agent.ClientFor);
    }

    public void Dispose()
    {
        _engine.Dispose();
        _agent.Dispose();
    }

    private async Task<IReadOnlyDictionary<string, string>> LabelsAsync(string name) =>
        (await _engine.Api.ListContainersAsync()).Single(c => c.Name == name).Labels;

    // A port nothing listens on: a connection there is refused at once.
    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task A_client_nothing_asked_for_in_an_hour_is_let_go_of_but_never_closed_under_a_call_still_reading_through_it()
    {
        var clock = new HeldClock();
        _keys.Apps[9] = ("pve-1", AgentStandIn.Key);
        _server.App(9004, "gb-other", notes: ServerAgents.Notes(9, "other"));
        using var engine = _server.Engine(_keys, _agent.ClientFor, clock);
        // A long follow starts through the shop's client, and nothing asks for that client again.
        var following = (await engine.AgentAsync(Shop, fresh: false, default))!;

        clock.Advance(TimeSpan.FromHours(2));
        await engine.AgentAsync("gb-other", fresh: false, default);

        // The shop's was let go of (the next call makes another), but what still reads through it goes on.
        Assert.NotSame(following, await engine.AgentAsync(Shop, fresh: false, default));
        Assert.Equal("OK", (await following.Api.SendAsync(HttpMethod.Get, "_ping")).Trim());
    }

    [Fact]
    public async Task Gives_the_logs_commands_terminal_and_files_of_a_container_gitberth_made_through_its_agent_with_the_apps_key()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-1);
        _agent.Wrote("one", t0);
        _agent.Wrote("two", t0.AddSeconds(1), stream: 2);
        var api = _engine.Api;

        // Its log's end, in Docker's frames.
        Assert.Equal("one\ntwo\n", LogStream.Text(await api.ContainerLogsAsync(Shop, 10), tty: false));
        Assert.Equal("two\n", LogStream.Text(await api.ContainerLogsAsync(Shop, 1), tty: false));

        // Followed from a time on, stamped, as the logs that last read it; by its ID as well as its name.
        var id = (await api.ListAllAsync()).Single(c => c.Name == Shop).Id;
        using (var follow = await api.FollowLogsAsync(id, t0.AddMilliseconds(500)))
        {
            await using var body = await follow.Content.ReadAsStreamAsync();
            var frames = new LogFrames(tty: false);
            var lines = new List<RawLine>();
            var buffer = new byte[4096];
            while (lines.Count < 1 && await body.ReadAsync(buffer) is var n and > 0) frames.Push(buffer.AsSpan(0, n), lines);
            Assert.Equal(("two", LogStreamKind.Stderr), (lines[0].Text, lines[0].Stream));
        }

        // A command: its output and exit code, its environment, run as the user asked for.
        _agent.Run = (c, stdin, stdout, stderr) =>
        {
            stdout.Write(Encoding.UTF8.GetBytes("hello " + new StreamReader(stdin).ReadToEnd()));
            stderr.Write("trouble"u8);
            return 3;
        };
        using var output = new MemoryStream();
        var ran = await api.ExecAsync(Shop, ["sh", "-c", "work"], new Dictionary<string, string> { ["WORD"] = "w" }, new MemoryStream("fed"u8.ToArray()), output, user: "0");
        Assert.Equal((3, "trouble", "hello fed"), (ran.ExitCode, ran.StdErr, Encoding.UTF8.GetString(output.ToArray())));
        var exec = _agent.Launcher.Started[^1];
        Assert.Equal(["sh", "-c", "work"], exec.Cmd);
        Assert.Equal(("0", false), (exec.User, exec.Tty));
        Assert.Contains("WORD=w", exec.Env ?? []);
        // Without a user: the container's own.
        _agent.Run = (_, _, _, _) => 0;
        await api.ExecAsync(Shop, ["true"], null, null, null);
        Assert.Null(_agent.Launcher.Started[^1].User);

        // A terminal: its bytes both ways, its resize and its exit code, by the exec ID the engine gave it.
        _agent.Run = (c, stdin, stdout, _) =>
        {
            var one = new byte[1];
            while (stdin.Read(one) > 0) stdout.Write(one);
            return 0;
        };
        var terminal = await api.OpenTerminalAsync(Shop, ["/bin/sh"], "0", 100, 30);
        Assert.StartsWith(id + ".", terminal.Id, StringComparison.Ordinal);
        Assert.Equal((true, "0", 30, 100), (_agent.Launcher.Started[^1].Tty, _agent.Launcher.Started[^1].User, _agent.Launcher.Started[^1].Rows, _agent.Launcher.Started[^1].Cols));
        await using (terminal)
        {
            await terminal.Stream.WriteAsync("hi"u8.ToArray());
            var echoed = new byte[2];
            await terminal.Stream.ReadExactlyAsync(echoed);
            Assert.Equal("hi", Encoding.ASCII.GetString(echoed));
            await api.ResizeTerminalAsync(terminal.Id, 120, 40);
            var shell = (Gitberth.Tests.Agent.ScriptedProcess)_agent.Launcher.Processes[^1];
            Assert.Contains((40, 120), shell.Sizes);
            Assert.Null(await api.ExecExitCodeAsync(terminal.Id));
            terminal.EndInput();
            // Its end: the hang-up (129), or the scripted shell's own end of input just before it (0).
            await Eventually.UntilAsync(async () => await api.ExecExitCodeAsync(terminal.Id) is 0 or 129, "the shell to end");
        }

        // Files copied out and in (archive GET and PUT).
        var folder = Directory.CreateTempSubdirectory("gbagent-archive-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "note.txt"), "kept");
            await using (var tar = await api.GetArchiveAsync(Shop, folder))
            {
                using var reader = new TarReader(tar);
                var names = new List<string>();
                while (await reader.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
                Assert.Contains(names, n => n.EndsWith("note.txt", StringComparison.Ordinal));
            }
            using var into = new MemoryStream();
            await using (var writer = new TarWriter(into, leaveOpen: true))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "put.txt") { DataStream = new MemoryStream("put"u8.ToArray()) };
                await writer.WriteEntryAsync(entry);
            }
            into.Position = 0;
            await api.PutArchiveAsync(Shop, folder, into);
            Assert.Equal("put", await File.ReadAllTextAsync(Path.Combine(folder, "put.txt")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // Every call went to the container's own address, through the one client made for it, with the app's key.
        Assert.Equal(["10.1.1.21"], _agent.Addresses.Distinct());
        Assert.Single(_agent.Addresses);
        Assert.All(_keys.Asked, a => Assert.Equal((7, false), a));
    }

    [Theory]
    [InlineData("shop")]
    [InlineData("gb-theirs")]
    [InlineData("gb-outside")]
    [InlineData("gb-elsewhere")]
    public async Task Leaves_a_container_without_gitberths_agent_as_it_was_and_never_asks_an_agent(string name)
    {
        var api = _engine.Api;

        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.ContainerLogsAsync(name, 10))).Message);
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.FollowLogsAsync(name, DateTime.UtcNow))).Message);
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.ExecAsync(name, ["true"], null, null, null))).Message);
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.OpenTerminalAsync(name, ["sh"], null, 80, 24))).Message);
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.GetArchiveAsync(name, "/"))).Message);
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.PutArchiveAsync(name, "/", Stream.Null))).Message);
        Assert.Equal("Reading a container's logs isn't available on Proxmox LXC yet.", (await _engine.Cli.RunAsync(["logs", name])).ErrorText);
        Assert.Equal("Running a command in a container isn't available on Proxmox LXC yet.", (await _engine.Cli.ExecAsync(name, ["true"])).ErrorText);
        // What it can do: the server's, and no more; its inspect says nothing of a health check.
        Assert.Equal(ProxmoxEngine.Capabilities, await _engine.CanForAsync(await LabelsAsync(name)));
        Assert.Null((await api.InspectContainerAsync(name))!["State"]!["Health"]);
        Assert.Null((await _engine.Cli.InspectStateAsync(name))!.Health);

        Assert.Empty(_agent.Addresses);
        Assert.Empty(_agent.Launcher.Started);
        // Gitberth's own app's container, beside it, can do what its agent does.
        Assert.Equal(ProxmoxEngine.Capabilities | ProxmoxEngine.AgentCapabilities, await _engine.CanForAsync(await LabelsAsync(Shop)));
    }

    [Fact]
    public async Task An_engine_without_the_keys_reaches_no_agent_and_a_container_not_running_or_not_there_says_so()
    {
        using (var keyless = _server.Engine(id: "pve-1"))
        {
            Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => keyless.Api.ContainerLogsAsync(Shop, 1))).Message);
            Assert.Equal(ProxmoxEngine.Capabilities, await keyless.CanForAsync(await LabelsAsync(Shop)));
        }

        var missing = await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ContainerLogsAsync("nope", 1));
        Assert.Equal((404, "No such container: nope"), (missing.Status, missing.Message));
        _server.Guests[9001].Status = "stopped";
        var stopped = await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ExecAsync(Shop, ["true"], null, null, null));
        Assert.Equal((409, "Container gb-shop is not running"), (stopped.Status, stopped.Message));
        // As the terminal's words take it: it isn't running.
        Assert.Equal("gb-shop isn't running, so it has no terminal now. Start it, then open the terminal again.",
            Gitberth.Workbench.TerminalSessions.Refusal(Shop, stopped.Message));
        Assert.Empty(_agent.Addresses);

        // An exec ID the engine never gave is no exec of any agent's.
        var foreign = await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ResizeTerminalAsync("abc", 80, 24));
        Assert.Equal((404, "No such exec instance: abc"), (foreign.Status, foreign.Message));
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ExecExitCodeAsync(".x"))).Status);
    }

    [Fact]
    public async Task A_container_the_kept_list_misses_for_a_moment_is_read_live_before_its_said_to_be_gone()
    {
        _agent.Wrote("one", DateTime.UtcNow.AddSeconds(-5));
        // Proxmox's own list leaves it out once (as it can a container made a moment ago).
        var misses = 1;
        _server.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal) && Interlocked.Decrement(ref misses) >= 0
            ? ProxmoxStandIn.Data(new JsonArray())
            : null;

        Assert.Equal("one\n", LogStream.Text(await _engine.Api.ContainerLogsAsync(Shop, 5), tty: false));
        Assert.Equal(-1, misses);
    }

    [Fact]
    public async Task A_container_gitberth_renamed_goes_by_its_new_name_before_proxmoxs_own_list_has_caught_up()
    {
        // Proxmox's list says what its status loop last read, about ten seconds behind.
        _server.Lag = true;
        _server.Refresh();
        var shop = new ServerAppRef(7, "shop", ServerAgents.Install);

        // A swap's rename: the app's container becomes the one before, by its configuration, at once.
        await _engine.Deploys!.RenameAsync(shop, 9001, ServerNames.Previous("shop"), startsAtBoot: false);

        Assert.Contains(await _engine.Api.ListAllAsync(), c => c.Name == "gb-shop--prev");
        Assert.DoesNotContain(await _engine.Api.ListAllAsync(), c => c.Name == Shop);
        // So the app's name reaches no container of the old one's: none is called that now.
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ContainerLogsAsync(Shop, 1))).Status);
        Assert.Empty(_agent.Addresses);
    }

    [Fact]
    public async Task Reads_the_apps_key_again_when_the_agent_refuses_the_one_kept_and_never_says_either()
    {
        const string Stale = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
        _agent.Wrote("one", DateTime.UtcNow.AddSeconds(-5));
        var keys = new FreshKeys(ServerAgents.Install, Stale, AgentStandIn.Key);
        using var engine = _server.Engine(keys, _agent.ClientFor);

        Assert.Equal("one\n", LogStream.Text(await engine.Api.ContainerLogsAsync(Shop, 5), tty: false));
        Assert.Equal([false, true], keys.Fresh);
        // A client for the new key, kept from then on.
        Assert.Equal(2, _agent.Addresses.Count);
        Assert.Equal("one\n", LogStream.Text(await engine.Api.ContainerLogsAsync(Shop, 5), tty: false));
        Assert.Equal([false, true, false], keys.Fresh);
        Assert.Equal(2, _agent.Addresses.Count);

        // Refused again with the key read afresh: said in the agent's words, which never hold a key.
        var refusing = new FreshKeys(ServerAgents.Install, Stale, Stale);
        using var wrong = _server.Engine(refusing, _agent.ClientFor);
        var refused = await Assert.ThrowsAsync<DockerApiException>(() => wrong.Api.ExecAsync(Shop, ["true"], null, null, null));
        Assert.Equal(401, refused.Status);
        Assert.DoesNotContain(Stale, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentStandIn.Key, refused.Message, StringComparison.Ordinal);
        Assert.Empty(_agent.Launcher.Started);
    }

    /// <summary>App 7's keys as the database would give them: one at first, another once read afresh (kept from then on).</summary>
    private sealed class FreshKeys(string install, string firstKey, string freshKey) : IAgentKeys
    {
        private bool _read;

        public List<bool> Fresh { get; } = [];

        public Task<string?> InstallIdAsync(CancellationToken ct = default) => Task.FromResult<string?>(install);

        public Task<string?> KeyAsync(string engineId, IReadOnlyDictionary<string, string> labels, bool fresh = false, CancellationToken ct = default)
        {
            if (ServerNames.AppOf(labels, install) != 7 || engineId != "pve-1") return Task.FromResult<string?>(null);
            lock (Fresh)
            {
                Fresh.Add(fresh);
                _read |= fresh;
                return Task.FromResult<string?>(_read ? freshKey : firstKey);
            }
        }
    }

    [Fact]
    public async Task Reads_the_containers_address_again_when_its_agent_cant_be_reached_at_the_one_kept()
    {
        _agent.Wrote("one", DateTime.UtcNow.AddSeconds(-5));
        var closed = ClosedPort();
        var asked = new List<string>();
        // The container's agent answers at its new address only; the one it had takes no connection.
        using var engine = _server.Engine(_keys, (address, key) =>
        {
            lock (asked) asked.Add(address);
            return DockerApi.ForAgent("127.0.0.1", key, address == "10.1.1.99" ? _agent.Server.Port : closed);
        });
        // Read at its old address (kept), then moved.
        Assert.Equal(ProxmoxEngine.Capabilities | ProxmoxEngine.AgentCapabilities, await engine.CanForAsync(await LabelsAsync(Shop)));
        await engine.Api.InspectContainerAsync(Shop);
        _server.Guests[9001].Address = "10.1.1.99";

        Assert.Equal("one\n", LogStream.Text(await engine.Api.ContainerLogsAsync(Shop, 5), tty: false));
        Assert.Equal(["10.1.1.21", "10.1.1.99"], asked.Distinct());
        // From then on, its new address.
        Assert.Equal("one\n", LogStream.Text(await engine.Api.ContainerLogsAsync(Shop, 5), tty: false));
        Assert.Equal("10.1.1.99", asked[^1]);

        // An agent that can't be reached at either: said with where it was looked for, as a connection that failed.
        _server.Guests[9001].Address = "10.1.1.98";
        using var nowhere = _server.Engine(_keys, (_, key) => DockerApi.ForAgent("127.0.0.1", key, closed));
        var unreached = await Assert.ThrowsAsync<HttpRequestException>(() => nowhere.Api.ContainerLogsAsync(Shop, 5));
        Assert.StartsWith($"Gitberth's agent in gb-shop didn't answer at 127.0.0.1:{closed}", unreached.Message);
        // The command face says the same, as a failed command.
        var said = await nowhere.Cli.RunAsync(["logs", Shop]);
        Assert.False(said.Ok);
        Assert.StartsWith("Gitberth's agent in gb-shop didn't answer at", said.ErrorText);
        // A command that wrote something before its connection went isn't tried again.
        Assert.False(ProxmoxEngine.Unreached(new IOException("The connection was reset."), CancellationToken.None));
        Assert.False(ProxmoxEngine.Unreached(new SocketException((int)SocketError.TimedOut), new CancellationToken(canceled: true)));
        Assert.True(ProxmoxEngine.Unreached(new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)), CancellationToken.None));
        Assert.True(ProxmoxEngine.Unreached(new TaskCanceledException("slow", new TimeoutException()), CancellationToken.None));
    }

    [Fact]
    public async Task Gives_a_containers_health_from_its_agent_in_its_inspect_through_both_faces()
    {
        // The image's health check, healthy after its first run.
        var monitor = new HealthMonitor(new HealthConfig { Test = ["CMD", "true"] }, _ => new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, ""), DateTime.UtcNow);
        monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, "fine"));
        _agent.Health = monitor;

        var health = (await _engine.Api.InspectContainerAsync(Shop))!["State"]!["Health"]!;
        Assert.Equal(("healthy", 0, "fine"), ((string)health["Status"]!, (int)health["FailingStreak"]!, (string)health["Log"]![0]!["Output"]!));
        Assert.Equal("healthy", (await _engine.Cli.InspectStateAsync(Shop))!.Health);
        Assert.Equal("healthy", Assert.Single(await _engine.Cli.InspectContainersAsync([Shop])).Health);

        // Unhealthy: said as Docker says it, so what waits for health waits the same way here.
        monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 1, "down"));
        monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 1, "down"));
        monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 1, "down"));
        Assert.Equal("unhealthy", (await _engine.Cli.InspectStateAsync(Shop))!.Health);

        // An image without one: nothing said of it, as Docker says nothing.
        _agent.Health = null;
        Assert.Null((await _engine.Api.InspectContainerAsync(Shop))!["State"]!["Health"]);
        Assert.Null((await _engine.Cli.InspectStateAsync(Shop))!.Health);

        // An agent that can't be reached: the inspect goes on without it, at once.
        using var nowhere = _server.Engine(_keys, (_, key) => DockerApi.ForAgent("127.0.0.1", key, ClosedPort()));
        var started = DateTime.UtcNow;
        var inspect = await nowhere.Api.InspectContainerAsync(Shop);
        Assert.Equal(("running", (JsonNode?)null), ((string)inspect!["State"]!["Status"]!, inspect["State"]!["Health"]));
        Assert.True(DateTime.UtcNow - started < ProxmoxEngine.HealthWait + TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Its_command_face_gives_docker_logs_and_exec_through_the_agent_as_the_command_would()
    {
        var t0 = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        _agent.Wrote("one", t0);
        _agent.Wrote("two", t0.AddSeconds(1), stream: 2);
        var cli = _engine.Cli;

        var seen = new List<string>();
        var tail = await cli.RunAsync(["logs", "--tail", "5", Shop], new ProcessOptions { OnLine = l => { lock (seen) seen.Add(l); } });
        Assert.True(tail.Ok, tail.ErrorText);
        Assert.Equal(("one\n", "two\n"), (tail.StdOut, tail.StdErr));
        Assert.Equal(["one", "two"], seen);
        Assert.Equal("two\n", (await cli.LogsTailAsync(Shop, 1)).StdErr);
        var stamped = await cli.RunAsync(["logs", "-t", "-n", "1", Shop]);
        Assert.Equal("2026-12-09T10:00:01.000000000Z two\n", stamped.StdErr);

        // Followed, each line as it comes, until the app ends.
        var lines = new List<string>();
        var following = cli.RunAsync(["logs", "-f", "--timestamps", "--tail", "all", Shop], new ProcessOptions { OnLine = l => { lock (lines) lines.Add(l); } });
        await Eventually.UntilAsync(() => { lock (lines) return lines.Count == 2; }, "the lines so far");
        _agent.Wrote("three", DateTime.UtcNow);
        await Eventually.UntilAsync(() => { lock (lines) return lines.Count == 3; }, "the line written while following");
        Assert.False(following.IsCompleted);
        _agent.Logs.Close();
        var followed = await following.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(followed.Ok);
        Assert.EndsWith(" three", lines[2], StringComparison.Ordinal);

        // A command: its output, its error and its exit code, with the input given.
        _agent.Run = (c, stdin, stdout, stderr) =>
        {
            stdout.Write(Encoding.UTF8.GetBytes(new StreamReader(stdin).ReadToEnd().ToUpperInvariant()));
            stderr.Write("said"u8);
            return 4;
        };
        var ran = await cli.ExecAsync(Shop, ["tr"], stdin: "fed", environment: new Dictionary<string, string> { ["A"] = "1" });
        Assert.Equal((4, "FED", "said"), (ran.ExitCode, ran.StdOut, ran.StdErr));
        Assert.Contains("A=1", _agent.Launcher.Started[^1].Env ?? []);

        // What it doesn't do, as the command would say it.
        Assert.Equal("docker logs --details isn't available on Proxmox LXC yet.", (await cli.RunAsync(["logs", "--details", Shop])).ErrorText);
        Assert.Equal("invalid value for \"since\": soon", (await cli.RunAsync(["logs", "--since", "soon", Shop])).ErrorText);
        Assert.Equal("\"docker logs\" requires exactly 1 argument.", (await cli.RunAsync(["logs", "-f"])).ErrorText);
        Assert.Equal("invalid value for \"tail\": x", (await cli.RunAsync(["logs", "--tail", "x", Shop])).ErrorText);
        Assert.Equal("Error response from daemon: No such container: nope", (await cli.RunAsync(["logs", "nope"])).ErrorText);
        Assert.Equal("docker ps isn't available on Proxmox LXC yet.", (await cli.RunAsync(["ps"])).ErrorText);
    }

    [Fact]
    public async Task Its_command_face_gives_docker_logs_since_and_until_through_the_agent()
    {
        var t0 = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        _agent.Wrote("early", t0);
        _agent.Wrote("middle", t0.AddMinutes(2));
        _agent.Wrote("late", t0.AddMinutes(4));
        var cli = _engine.Cli;

        // A time each, as the docker command takes them: RFC 3339, and Unix seconds.
        var between = await cli.LogsAsync(Shop, new LogsQuery(Since: "2026-12-09T10:01:00Z", Until: Seconds(t0.AddMinutes(3)), Timestamps: true));
        Assert.True(between.Ok, between.ErrorText);
        Assert.Equal("2026-12-09T10:02:00.000000000Z middle\n", between.StdOut);
        Assert.Equal("early\n", (await cli.RunAsync(["logs", "--until", "2026-12-09T10:01:00Z", Shop])).StdOut);
        // A duration back from now: everything here is older than a minute ago, and newer than a year ago.
        Assert.Equal("", (await cli.RunAsync(["logs", "--since", "1m", Shop])).StdOut);
        Assert.Equal("early\nmiddle\nlate\n", (await cli.RunAsync(["logs", "--since", "8760h", Shop])).StdOut);
    }

    private static string Seconds(DateTime at) => ((at - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("10m", "1797011634.000000000")]
    [InlineData("1h30m", "1797006834.000000000")]
    [InlineData("1.5s", "1797012232.500000000")]
    [InlineData("1797012000", "1797012000.000000000")]
    [InlineData("1797012000.25", "1797012000.25")]
    [InlineData("2026-12-11T18:00:00Z", "1797012000.000000000")]
    [InlineData("2026-12-11T19:00:00+01:00", "1797012000.000000000")]
    [InlineData("yesterday", null)]
    [InlineData("10x", null)]
    public void Takes_since_and_until_as_the_docker_command_does(string value, string? expected)
    {
        var now = new DateTime(2026, 12, 11, 18, 3, 54, DateTimeKind.Utc);
        Assert.Equal(expected, ProxmoxDockerCli.Timestamp(value, now));
    }

    [Fact]
    public async Task Its_command_face_gives_a_commands_lines_as_they_come_through_the_agent()
    {
        _agent.Run = (c, _, stdout, stderr) =>
        {
            stdout.Write("one\ntw"u8);
            stdout.Flush();
            stderr.Write("trouble\n"u8);
            stdout.Write("o\nlast"u8);
            return 5;
        };
        var lines = new List<string>();

        var ran = await _engine.Cli.ExecLinesAsync(Shop, ["/bin/sh", "-c", "./report"], new ProcessOptions { OnLine = l => { lock (lines) lines.Add(l); } });

        Assert.Equal((5, "one\ntwo\nlast\n", "trouble\n"), (ran.ExitCode, ran.StdOut, ran.StdErr));
        // Each line once, stdout's in their order (stderr's may come between them).
        Assert.Equal(["last", "one", "trouble", "two"], lines.Order(StringComparer.Ordinal));
        Assert.Equal(["one", "two", "last"], lines.Where(l => l != "trouble"));
        Assert.Equal(["/bin/sh", "-c", "./report"], _agent.Launcher.Started[^1].Cmd);
        // A container that isn't there: the command's own words.
        Assert.StartsWith("Error response from daemon: ", (await _engine.Cli.ExecLinesAsync("nope", ["true"])).ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Its_deploys_face_copies_files_and_runs_commands_through_the_containers_agent_and_reaches_none_that_doesnt_run()
    {
        var deploys = _engine.Deploys!;
        var r = new ServerAppRef(7, "shop", ServerAgents.Install);
        var folder = Directory.CreateTempSubdirectory("gbagent-deploys-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "note.txt"), "kept");
            await using (var tar = await deploys.ReadFilesAsync(r, 9001, folder, pauseApp: false))
            {
                using var reader = new TarReader(tar);
                var names = new List<string>();
                while (await reader.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
                Assert.Contains(names, n => n.EndsWith("note.txt", StringComparison.Ordinal));
            }
            using var into = new MemoryStream();
            await using (var writer = new TarWriter(into, leaveOpen: true))
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "put.txt") { DataStream = new MemoryStream("put"u8.ToArray()) });
            into.Position = 0;
            await deploys.WriteFilesAsync(r, 9001, folder, into);
            Assert.Equal("put", await File.ReadAllTextAsync(Path.Combine(folder, "put.txt")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // A command: what it printed, and its exit code.
        _agent.Run = (_, _, stdout, _) =>
        {
            stdout.Write("hi\n"u8);
            return 3;
        };
        using var output = new MemoryStream();
        var done = await deploys.ExecAsync(r, 9001, ["say", "hi"], null, null, output);
        Assert.Equal(3, done.ExitCode);
        Assert.Equal("hi\n", Encoding.UTF8.GetString(output.ToArray()));
        _agent.Run = (_, _, _, _) => 0;

        // Nothing is held in it: there's nothing to let start.
        await Assert.ThrowsAnyAsync<Exception>(() => deploys.LetStartAsync(r, 9001));

        // One that doesn't run: its agent can't be reached, said before anything is asked of it.
        _server.Guests[9001].Status = "stopped";
        var stopped = await Assert.ThrowsAsync<EngineException>(() => deploys.ReadFilesAsync(r, 9001, "/", pauseApp: false));
        Assert.Contains("doesn't run, so Gitberth's agent in it can't be reached", stopped.Message, StringComparison.Ordinal);
    }
}
