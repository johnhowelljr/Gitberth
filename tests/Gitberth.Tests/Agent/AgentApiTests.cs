using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Agent;
using Gitberth.Docker;
using Gitberth.Logs;
using Gitberth.Network;
using LogQuery = Gitberth.Agent.LogQuery;
using LogStore = Gitberth.Agent.LogStore;

namespace Gitberth.Tests.Agent;

/// <summary>
/// The agent's API in this process, on a loopback port, reached as Gitberth reaches it: DockerApi.ForAgent with the key.
/// Its processes are stand-ins (<see cref="ScriptedProcess"/>); the real ones, signals and terminals are the contract's.
/// </summary>
public sealed class AgentApiTests : IDisposable
{
    private const string Key = "the-agents-key-0123456789abcdef";
    private readonly string _dir = Directory.CreateTempSubdirectory("gbagent-api-").FullName;
    private readonly LogStore _logs;
    private readonly ExecTable _execs = new();
    private readonly AgentServer _server;
    private Func<ExecConfig, IExecProcess> _start;
    private HealthMonitor? _health;

    public AgentApiTests()
    {
        _logs = LogStore.Open(Path.Combine(_dir, "logs"));
        _start = c => new ScriptedProcess(c, (_, _, _) => 0);
        Launcher = new ScriptedLauncher(c => _start(c));
        var api = new AgentApi(new AgentKey(Key), _logs, _execs, Launcher, () => _health, new ContainerArchive(Path.Combine(_dir, "agent")));
        _server = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), api);
        _server.Start();
    }

    private ScriptedLauncher Launcher { get; }

    public void Dispose()
    {
        _server.Dispose();
        _logs.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private DockerApi Api(string key = Key) => DockerApi.ForAgent("127.0.0.1", key, _server.Port);

    private HttpClient Plain(string? key = Key)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };
        if (key is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    [Fact]
    public async Task Answers_version_and_ping_and_dockers_404_for_what_isnt_its()
    {
        using var api = Api();
        Assert.Equal(new Version(1, 47), await api.ApiVersionAsync());
        Assert.Equal(AgentInfo.Version, await api.EngineVersionAsync());
        var version = JsonNode.Parse(await api.VersionAnswerAsync())!;
        Assert.Equal(("Gitberth agent", "linux", "1.24"), ((string?)version["Platform"]?["Name"], (string?)version["Os"], (string?)version["MinAPIVersion"]));
        Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));

        using var http = Plain();
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "_ping"));
        Assert.Equal((HttpStatusCode.OK, "1.47"), (head.StatusCode, head.Headers.GetValues("Api-Version").Single()));

        // Not the agent's to answer: Docker's 404, which DockerApi reads as "no such container" where it can.
        Assert.Null(await api.InspectContainerAsync("app"));
        var list = await Assert.ThrowsAsync<DockerApiException>(() => api.ListAllAsync());
        Assert.Equal((404, "Gitberth's agent doesn't answer GET /containers/json: the engine does."), (list.Status, list.Message));
        using var unknown = await http.GetAsync("v1.47/nothing/here");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("page not found", (string?)JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!["message"]);
    }

    [Fact]
    public async Task Refuses_every_call_without_its_key_the_hijack_too_and_never_says_a_key()
    {
        using var none = Plain(key: null);
        using var refused = await none.GetAsync("version");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("key was missing or wrong", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["message"]);

        using var wrong = Api("not-the-key");
        var ex = await Assert.ThrowsAsync<DockerApiException>(() => wrong.ApiVersionAsync());
        Assert.Equal(401, ex.Status);
        Assert.DoesNotContain("not-the-key", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, ex.Message, StringComparison.Ordinal);

        // A refused request's body is read past, so the connection stays usable.
        using var post = await none.PostAsync("v1.47/containers/app/exec", new StringContent("""{"Cmd": ["x"]}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);

        foreach (var authorization in new[] { "", "Authorization: Bearer nope\r\n", "Authorization: Basic eDp5\r\n" })
        {
            var (status, body) = await RawAsync($"POST /v1.47/exec/x/start HTTP/1.1\r\nHost: docker\r\n{authorization}Content-Type: application/json\r\n" +
                "Content-Length: 2\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n{}");
            Assert.Equal(401, status);
            Assert.NotNull(JsonNode.Parse(body)?["message"]);
        }
        Assert.Empty(Launcher.Started);
    }

    [Fact]
    public async Task Gives_the_logs_tail_and_follows_them_until_the_app_ends()
    {
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        _logs.Append(1, LogRecord.Nanos(t0), "out one\n"u8);
        _logs.Append(2, LogRecord.Nanos(t0.AddSeconds(1)), "err one\n"u8);
        _logs.Append(1, LogRecord.Nanos(t0.AddSeconds(2)), "out two\n"u8);
        using var api = Api();

        Assert.Equal("out one\nerr one\nout two\n", LogStream.Text(await api.ContainerLogsAsync("app", 10), tty: false));
        Assert.Equal("err one\nout two\n", LogStream.Text(await api.ContainerLogsAsync("app", 2), tty: false));

        using var follow = await api.FollowLogsAsync("app", t0.AddSeconds(1));
        await using var body = await follow.Content.ReadAsStreamAsync();
        var lines = new List<RawLine>();
        var reading = Task.Run(async () =>
        {
            var frames = new LogFrames(tty: false);
            var buffer = new byte[4096];
            int n;
            while ((n = await body.ReadAsync(buffer)) > 0)
                lock (lines) frames.Push(buffer.AsSpan(0, n), lines);
        });
        await Eventually.UntilAsync(() => Count(lines) == 2, "the lines from since on");
        _logs.Append(2, LogRecord.Nanos(DateTime.UtcNow), "later\n"u8);
        await Eventually.UntilAsync(() => Count(lines) == 3, "the line written while following");
        Assert.False(reading.IsCompleted);
        _logs.Close();
        await reading.WaitAsync(TimeSpan.FromSeconds(10));
        lock (lines)
        {
            Assert.Equal(["err one", "out two", "later"], lines.Select(l => l.Text));
            Assert.Equal(LogStreamKind.Stderr, lines[0].Stream);
            Assert.Equal(t0.AddSeconds(1), lines[0].Time);
        }

        using var http = Plain();
        using var bad = await http.GetAsync("v1.47/containers/app/logs?tail=5");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var badTime = await http.GetAsync("v1.47/containers/app/logs?stdout=1&since=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, badTime.StatusCode);
    }

    private static int Count(List<RawLine> lines)
    {
        lock (lines) return lines.Count;
    }

    [Fact]
    public async Task Ends_a_follow_whose_client_left_while_the_app_said_nothing()
    {
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /v1.47/containers/app/logs?follow=1&stdout=1&stderr=1 HTTP/1.1\r\nHost: docker\r\nAuthorization: Bearer {Key}\r\n\r\n"));
            using var reader = new StreamReader(stream, Encoding.ASCII);
            Assert.Equal("HTTP/1.1 200 OK", await reader.ReadLineAsync());
            await Eventually.UntilAsync(() => _logs.Followers == 1, "the follow to begin");
        }

        // Its client closed the connection (Gitberth restarted, say), and the app writes nothing: the follow still ends, and
        // its connection's place is free for the next one.
        await Eventually.UntilAsync(() => _logs.Followers == 0 && _server.Connections == 0, "the follow to end with its client gone", TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void Has_a_quiet_connection_probed_so_a_client_whose_host_vanished_is_noticed()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using var connection = new HttpConnection(listener.Accept());

        // A host gone without a word (no FIN, no reset) is found out by the system's probes, which a waiting follow then sees.
        Assert.Equal(1, (int)connection.Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        if (OperatingSystem.IsLinux())
            Assert.InRange((int)connection.Socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!, 1, 60);
        client.Dispose();
    }

    [Fact]
    public async Task Runs_a_command_with_its_input_output_and_exit_code_over_the_hijack()
    {
        _start = c => new ScriptedProcess(c, (stdin, stdout, stderr) =>
        {
            var said = new StreamReader(stdin).ReadToEnd();
            stdout.Write(Encoding.UTF8.GetBytes($"got: {said}"));
            stderr.Write("careful"u8);
            return 5;
        });
        using var api = Api();
        using var stdout = new MemoryStream();

        var ran = await api.ExecAsync("app", ["sh", "-c", "cat"], new Dictionary<string, string> { ["WORD"] = "w" }, new MemoryStream("hello"u8.ToArray()), stdout);

        Assert.Equal((5, "careful", "got: hello"), (ran.ExitCode, ran.StdErr, Encoding.UTF8.GetString(stdout.ToArray())));
        var config = Launcher.Started.Single();
        Assert.Equal(["sh", "-c", "cat"], config.Cmd);
        Assert.Equal(["WORD=w"], config.Env!);
        Assert.Equal((false, true, true, true), (config.Tty, config.AttachStdin, config.AttachStdout, config.AttachStderr));

        // Without input: the command's stdin isn't attached, and the output still comes.
        _start = c => new ScriptedProcess(c, (_, o, _) =>
        {
            o.Write("plain"u8);
            return 0;
        });
        using var plain = new MemoryStream();
        Assert.Equal(0, (await api.ExecAsync("app", ["true"], null, null, plain)).ExitCode);
        Assert.Equal(("plain", false), (Encoding.UTF8.GetString(plain.ToArray()), Launcher.Started[^1].AttachStdin));
    }

    [Fact]
    public async Task Says_why_a_command_couldnt_start_with_dockers_exit_codes()
    {
        using var api = Api();
        _start = _ => throw new SpawnException(Libc.ENOENT, "exec: \"/bin/nope\": stat /bin/nope: no such file or directory");
        var missing = await api.ExecAsync("app", ["/bin/nope"], null, null, null);
        Assert.Equal((127, "exec: \"/bin/nope\": stat /bin/nope: no such file or directory"), (missing.ExitCode, missing.StdErr));

        _start = _ => throw new UserException("unable to find user ghost: no matching entries in passwd file");
        var ghost = await api.ExecAsync("app", ["id"], null, null, null);
        Assert.Equal((126, "unable to find user ghost: no matching entries in passwd file"), (ghost.ExitCode, ghost.StdErr));

        // Anything else is Docker's 500, before the connection is handed over.
        _start = _ => throw new InvalidOperationException("broken");
        var broken = await Assert.ThrowsAsync<DockerApiException>(() => api.ExecAsync("app", ["x"], null, null, null));
        Assert.Equal((500, "broken"), (broken.Status, broken.Message));

        var none = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, "containers/app/exec", new JsonObject { ["Cmd"] = new JsonArray() }));
        Assert.Equal((400, "No exec command specified"), (none.Status, none.Message));
        var json = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, "containers/app/exec", JsonValue.Create("not an object")));
        Assert.Equal(400, json.Status);
    }

    [Fact]
    public async Task Gives_a_terminal_both_ways_resizes_it_and_hangs_it_up_at_the_end_of_input()
    {
        _start = c => new ScriptedProcess(c, (stdin, stdout, _) =>
        {
            // A shell that echoes what's typed and ends with exit.
            var reader = new StreamReader(stdin);
            while (reader.ReadLine() is { } line)
            {
                stdout.Write(Encoding.UTF8.GetBytes($"{line}\r\n"));
                if (line == "exit") return 7;
            }
            return 0;
        });
        using var api = Api();
        await using (var terminal = await api.OpenTerminalAsync("app", ["/bin/sh"], "0", cols: 120, rows: 30))
        {
            var config = Launcher.Started.Single();
            Assert.Equal((true, "0", 30, 120), (config.Tty, config.User, config.Rows, config.Cols));
            Assert.Equal(["TERM=xterm-256color"], config.Env!);
            await terminal.Stream.WriteAsync("hello\n"u8.ToArray());
            Assert.Equal("hello\r\n", await ReadAsync(terminal.Stream, 7));

            await api.ResizeTerminalAsync(terminal.Id, cols: 100, rows: 40);
            Assert.Equal((40, 100), ((ScriptedProcess)Launcher.Processes.Single()).Sizes.Single());

            await terminal.Stream.WriteAsync("exit\n"u8.ToArray());
            Assert.Equal("exit\r\n", await ReadAsync(terminal.Stream, 6));
            Assert.Equal(0, await terminal.Stream.ReadAsync(new byte[16]));
            Assert.Equal(7, await api.ExecExitCodeAsync(terminal.Id));
        }

        _start = c => new ScriptedProcess(c, null);
        await using var hung = await api.OpenTerminalAsync("app", ["/bin/sh"], null, cols: 80, rows: 24);
        hung.EndInput();
        Assert.Equal(0, await hung.Stream.ReadAsync(new byte[16]));
        Assert.True(((ScriptedProcess)Launcher.Processes[^1]).HungUp);
        Assert.Equal(129, await api.ExecExitCodeAsync(hung.Id));
    }

    private static async Task<string> ReadAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        return Encoding.UTF8.GetString(buffer);
    }

    [Fact]
    public async Task Inspects_starts_once_detaches_and_resizes_an_exec_as_docker_does()
    {
        using var api = Api();
        var id = (string)JsonNode.Parse(await api.SendAsync(HttpMethod.Post, "containers/app/exec",
            new JsonObject { ["Cmd"] = new JsonArray("sleep", "1"), ["User"] = "app", ["WorkingDir"] = "/srv", ["Tty"] = true, ["ConsoleSize"] = new JsonArray(10, 20) }))!["Id"]!;
        var before = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, $"exec/{id}/json"))!;
        Assert.Equal((id, false, null, "sleep", "app"), ((string?)before["ID"], (bool?)before["Running"], (int?)before["ExitCode"],
            (string?)before["ProcessConfig"]?["entrypoint"], (string?)before["ProcessConfig"]?["user"]));

        // Resized before it starts: the terminal starts at that size.
        await api.SendAsync(HttpMethod.Post, $"exec/{id}/resize?h=33&w=44");
        _start = c => new ScriptedProcess(c, (_, _, _) => 3);
        await api.SendAsync(HttpMethod.Post, $"exec/{id}/start", new JsonObject { ["Detach"] = true });
        Assert.Equal((33, 44, "/srv"), (Launcher.Started.Single().Rows, Launcher.Started.Single().Cols, Launcher.Started.Single().WorkingDir));
        Assert.False(Launcher.Started.Single().AttachStdout);
        await Eventually.UntilAsync(async () => await api.ExecExitCodeAsync(id) == 3, "the detached exec's end");

        var again = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, $"exec/{id}/start", new JsonObject { ["Detach"] = true }));
        Assert.Equal(409, again.Status);
        foreach (var path in new[] { "exec/nope/json", "exec/nope/start", "exec/nope/resize?h=1&w=1" })
        {
            var missing = await Assert.ThrowsAsync<DockerApiException>(() =>
                api.SendAsync(path.EndsWith("json", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post, path));
            Assert.Equal((404, "No such exec instance: nope"), (missing.Status, missing.Message));
        }
        var badSize = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, $"exec/{id}/resize?h=0&w=x"));
        Assert.Equal(400, badSize.Status);

        // A detached command that can't start ends with Docker's code.
        var failing = (string)JsonNode.Parse(await api.SendAsync(HttpMethod.Post, "containers/app/exec", new JsonObject { ["Cmd"] = new JsonArray("nope") }))!["Id"]!;
        _start = _ => throw new SpawnException(Libc.ENOENT, "exec: \"nope\": executable file not found in $PATH");
        await api.SendAsync(HttpMethod.Post, $"exec/{failing}/start", new JsonObject { ["Detach"] = true });
        Assert.Equal(127, await api.ExecExitCodeAsync(failing));
        var noUser = (string)JsonNode.Parse(await api.SendAsync(HttpMethod.Post, "containers/app/exec", new JsonObject { ["Cmd"] = new JsonArray("id") }))!["Id"]!;
        _start = _ => throw new UserException("unable to find user x");
        await api.SendAsync(HttpMethod.Post, $"exec/{noUser}/start", new JsonObject { ["Detach"] = true });
        Assert.Equal(126, await api.ExecExitCodeAsync(noUser));
    }

    [Fact]
    public async Task Gives_and_takes_tars_of_the_containers_files_and_refuses_what_lands_outside()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(_dir, "files");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "data", "kept.txt"), "kept\n");
        using var api = Api();

        await using (var back = await api.GetArchiveAsync("app", Path.Combine(root, "data")))
        {
            using var reader = new TarReader(back);
            var names = new List<string>();
            while (await reader.GetNextEntryAsync() is { } e) names.Add(e.Name);
            Assert.Equal(["data/", "data/kept.txt"], names);
        }
        using (var http = Plain())
        {
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"v1.47/containers/app/archive?path={Uri.EscapeDataString(root + "/data/kept.txt")}"));
            var stat = JsonNode.Parse(Convert.FromBase64String(head.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!;
            Assert.Equal(("kept.txt", 5L), ((string?)stat["name"], (long?)stat["size"]));
        }

        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "data/new.txt") { DataStream = new MemoryStream("new\n"u8.ToArray()), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        tar.Position = 0;
        await api.PutArchiveAsync("app", root, tar);
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(root, "data", "new.txt")));

        var bad = new MemoryStream();
        using (var writer = new TarWriter(bad, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../out.txt") { DataStream = new MemoryStream("x"u8.ToArray()) });
        bad.Position = 0;
        var refused = await Assert.ThrowsAsync<DockerApiException>(() => api.PutArchiveAsync("app", root, bad));
        Assert.Equal(400, refused.Status);
        Assert.False(File.Exists(Path.Combine(_dir, "out.txt")));

        Assert.True((await Assert.ThrowsAsync<DockerApiException>(() => api.GetArchiveAsync("app", Path.Combine(root, "missing")))).NotFound);
        Assert.Equal(403, (await Assert.ThrowsAsync<DockerApiException>(() => api.GetArchiveAsync("app", "/proc/self/environ"))).Status);
        using var plainHttp = Plain();
        using var noPath = await plainHttp.PutAsync("v1.47/containers/app/archive", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, noPath.StatusCode);
    }

    [Fact]
    public async Task Gives_the_health_checks_state_or_404_without_one()
    {
        using var api = Api();
        var none = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Get, "gitberth/health"));
        Assert.Equal((404, "The image has no health check."), (none.Status, none.Message));

        _health = new HealthMonitor(new HealthConfig { Test = ["CMD", "x"] }, _ => throw new InvalidOperationException(), DateTime.UtcNow);
        _health.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, "fine"));
        var state = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health"))!;
        Assert.Equal(("healthy", 0, "fine"), ((string?)state["Status"], (int?)state["FailingStreak"], (string?)state["Log"]?[0]?["Output"]));
    }

    [Fact]
    public async Task Says_a_health_check_that_doesnt_run_yet_is_starting_never_that_there_is_none()
    {
        // run.json has a health check, and the app hasn't started (the deploy's release command runs first): no monitor yet.
        using var server = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), new AgentApi(new AgentKey(Key), _logs, _execs, Launcher, () => _health,
            new ContainerArchive(Path.Combine(_dir, "agent")), checks: true));
        server.Start();
        using var api = DockerApi.ForAgent("127.0.0.1", Key, server.Port);

        var state = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health"))!;
        Assert.Equal(("starting", 0, 0), ((string?)state["Status"], (int?)state["FailingStreak"], state["Log"]!.AsArray().Count));

        // Once the app has started, its monitor says how it goes.
        _health = new HealthMonitor(new HealthConfig { Test = ["CMD", "x"] }, _ => throw new InvalidOperationException(), DateTime.UtcNow);
        _health.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, "fine"));
        Assert.Equal("healthy", (string?)JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health"))!["Status"]);
    }

    [Fact]
    public async Task Answers_a_request_it_cant_read_with_dockers_400_and_reads_chunked_bodies()
    {
        Assert.Equal(400, (await RawAsync("NOT HTTP\r\n\r\n")).Status);
        Assert.Equal(400, (await RawAsync($"GET /version HTTP/1.1\r\nno colon here\r\n\r\n")).Status);
        Assert.Equal(400, (await RawAsync($"GET /version HTTP/1.1\r\nContent-Length: x\r\n\r\n")).Status);
        Assert.Equal(431, (await RawAsync($"GET /version HTTP/1.1\r\nX-Big: {new string('a', 40 * 1024)}\r\n\r\n")).Status);
        // A chunked exec body, with an extension and a trailer.
        var json = """{"Cmd":["true"]}""";
        var (status, body) = await RawAsync($"POST /containers/app/exec HTTP/1.1\r\nAuthorization: Bearer {Key}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            $"{json.Length:x};ext=1\r\n{json}\r\n0\r\nX-Trailer: 1\r\n\r\n");
        Assert.Equal(201, status);
        Assert.Matches("^[0-9a-f]{64}$", (string?)JsonNode.Parse(body)!["Id"]);
        var (badChunk, _) = await RawAsync($"POST /containers/app/exec HTTP/1.1\r\nAuthorization: Bearer {Key}\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n");
        Assert.Equal(400, badChunk);
    }

    [Fact]
    public async Task Goes_on_with_a_command_whose_client_went_and_keeps_its_exit_code()
    {
        var wrote = new TaskCompletionSource();
        _start = c => new ScriptedProcess(c, (_, stdout, _) =>
        {
            // Output long after the client's gone: it goes nowhere, and the command ends as it would.
            Thread.Sleep(300);
            for (var i = 0; i < 64; i++) stdout.Write(new byte[16 * 1024]);
            wrote.SetResult();
            return 4;
        });
        using var api = Api();
        var id = (string)JsonNode.Parse(await api.SendAsync(HttpMethod.Post, "containers/app/exec",
            new JsonObject { ["Cmd"] = new JsonArray("yes"), ["AttachStdout"] = true, ["AttachStderr"] = true }))!["Id"]!;
        // Started on a connection written by hand, and dropped as soon as it's handed over.
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /v1.47/exec/{id}/start HTTP/1.1\r\nHost: docker\r\nAuthorization: Bearer {Key}\r\n" +
                "Content-Type: application/json\r\nContent-Length: 2\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n{}"));
            using var reader = new StreamReader(stream, Encoding.ASCII);
            Assert.StartsWith("HTTP/1.1 101 UPGRADED", await reader.ReadLineAsync());
        }
        await wrote.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(4, await Eventually.UntilAsync(async () => await api.ExecExitCodeAsync(id) is { } code ? (object)code : null, "the command's end"));
    }

    [Fact]
    public async Task Refuses_a_new_exec_only_when_every_one_it_holds_still_runs()
    {
        _start = c => new ScriptedProcess(c, null);
        using var api = Api();
        for (var i = 0; i < ExecTable.MaxEntries; i++)
        {
            var id = (string)JsonNode.Parse(await api.SendAsync(HttpMethod.Post, "containers/app/exec", new JsonObject { ["Cmd"] = new JsonArray("sleep") }))!["Id"]!;
            await api.SendAsync(HttpMethod.Post, $"exec/{id}/start", new JsonObject { ["Detach"] = true });
        }
        var full = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Post, "containers/app/exec", new JsonObject { ["Cmd"] = new JsonArray("x") }));
        Assert.Equal((503, $"Too many commands are running in this container ({ExecTable.MaxEntries})."), (full.Status, full.Message));
        foreach (var process in Launcher.Processes) process.Kill();
    }

    [Fact]
    public async Task Answers_400_to_a_request_cut_off_before_its_head_ended()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync("GET /version HTTP/1.1\r\nHost: x\r\n"u8.ToArray());
        tcp.Client.Shutdown(SocketShutdown.Send);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.StartsWith("HTTP/1.1 400 ", await reader.ReadLineAsync());
    }

    // One request written by hand on a connection of its own: the answer's status and its sized body.
    private async Task<(int Status, string Body)> RawAsync(string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = int.Parse((await reader.ReadLineAsync())!.Split(' ')[1]);
        var length = 0;
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
        var body = new char[length];
        await reader.ReadBlockAsync(body);
        return (status, new string(body));
    }
}
