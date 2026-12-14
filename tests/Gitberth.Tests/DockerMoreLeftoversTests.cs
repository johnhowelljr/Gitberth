using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Domains;

namespace Gitberth.Tests;

/// <summary>
/// Docker where b7's tests didn't go: a docker CLI that isn't there or answers what can't be read, a stop that outlasts its
/// wait, a tunnel token kept in a file, an exec that goes quiet, can't take its input, or ends a moment before it says so,
/// a pull or a registry that stalls, a socket that isn't there, a terminal hung up twice, and a custom port binding.
/// </summary>
public sealed class DockerMoreLeftoversTests
{
    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";

    private static DockerCli Cli(Func<IReadOnlyList<string>, ProcessResult> answer) =>
        new(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (args, _, _) => Task.FromResult(answer(args)) };

    private static ProcessResult Ok(string output) => new(0, output, "");

    private static readonly ProcessResult Unexpected = new(1, "", "unexpected");

    // A tar of one file, as `docker cp container:file -` writes it: a 512-byte header (its size in octal at 124), then the file.
    private static string Tar(string text, string? size = null) =>
        "token".PadRight(124, '\0') + (size ?? Convert.ToString(text.Length, 8).PadLeft(11, '0')) + "\0" + new string('\0', 512 - 136) + text
        + new string('\0', 512 - text.Length % 512);

    [Fact]
    public async Task The_cli_says_when_docker_isnt_there_and_reads_what_it_cant_parse_as_nothing()
    {
        var missing = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath(), DockerPath = Path.Combine(Path.GetTempPath(), "no-docker-" + Guid.NewGuid().ToString("N")) });
        var r = await missing.RunAsync(["version"]);
        Assert.Equal(-1, r.ExitCode);
        Assert.StartsWith("The docker CLI wasn't found", r.StdErr);
        // Changes it names itself, with nobody listening for Gitberth's own: nothing to let go of.
        missing.Expect("network", ["create"], "web").Dispose();

        var odd = Cli(args => args switch
        {
            ["version", ..] => Ok("{not json"),
            ["ps", ..] => Ok("{not json\n"),
            ["container", "inspect", "web"] => Ok("""[{"State":{"Status":"running"}}]"""),
            _ => Unexpected,
        });
        Assert.Null((await odd.GetInfoAsync()).ServerVersion);
        Assert.Empty((await odd.ListContainersAsync(managedOnly: false)).Containers);
        Assert.Null(await odd.InspectStateAsync("web"));
        // A tar whose size isn't octal.
        Assert.Null(DockerCli.TarFileText(Tar("x", size: "zzzzzzzzzzz")));
    }

    [Fact]
    public async Task A_container_s_exit_code_and_out_of_memory_kill_are_read()
    {
        using var rig = new AppsRig();
        rig.Engine.SetExited("sample-index", 137, DateTime.UtcNow.AddMinutes(-1), oom: true);

        var details = Assert.Single(await rig.Cli.InspectContainersAsync(["sample-index"]));

        Assert.Equal((137, true), (details.ExitCode, details.OomKilled));
    }

    [Fact]
    public async Task A_stop_that_outlasts_its_wait_says_docker_is_still_stopping_it()
    {
        // Its own stop timeout is 0, so the call waits the grace or the change timeout, whichever is longer (15 s and a
        // minute; short here), for Docker's answer, which never comes.
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = async (args, _, ct) =>
            {
                if (args is ["container", "inspect", "--format", ..]) return Ok("0 \"nginx:1.27\"\n");
                await Task.Delay(Timeout.Infinite, ct);
                return Unexpected;
            },
            StopGrace = TimeSpan.FromMilliseconds(50),
            ChangeTimeout = TimeSpan.FromMilliseconds(200),
        };

        var r = await cli.StopStandaloneAsync("web", _ => false);

        Assert.Equal((-1, "Docker is still stopping web: it waits for the program to end, as its stop timeout asks."), (r.ExitCode, r.StdErr));
    }

    [Fact]
    public async Task A_restart_a_busy_engine_answers_after_its_stop_timeout_and_the_grace_is_waited_for_as_long_as_any_change()
    {
        // Its own stop timeout is 0 and the grace short, but Docker answers later, within the change timeout: a restart
        // that worked, as it would be through the API, not one cut short and counted as failed.
        var said = new List<string>();
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = async (args, _, ct) =>
            {
                if (args is ["container", "inspect", "--format", ..]) return Ok("0 \"alpine:3.21\"\n");
                said.Add(string.Join(' ', args));
                await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
                return Ok("web\n");
            },
            StopGrace = TimeSpan.FromMilliseconds(20),
            ChangeTimeout = TimeSpan.FromSeconds(20),
        };

        var r = await cli.RestartStandaloneAsync("web", _ => false);

        Assert.True(r.Ok, r.StdErr);
        Assert.Equal(["restart -t 0 web"], said);
    }

    [Fact]
    public async Task A_tunnel_started_with_a_token_file_is_found_from_the_file()
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        var cli = Cli(args => args switch
        {
            ["ps", ..] => Ok("""{"ID":"t1","Names":"tunnel","Image":"cloudflare/cloudflared:latest","State":"running","Status":"Up 1 hour","Ports":"","Labels":"","Command":"cloudflared tunnel run"}""" + "\n"),
            ["container", "inspect", "tunnel"] => Ok("""[{"Name":"/tunnel","Args":["tunnel","run","--token-file","/etc/cloudflared/token"],"Config":{"Env":[]},"HostConfig":{"NetworkMode":"host"},"NetworkSettings":{"Networks":{"host":{}}}}]"""),
            ["cp", "tunnel:/etc/cloudflared/token", "-"] => Ok(Tar(token + "\n")),
            _ => Unexpected,
        });

        var scan = await new TunnelLocator(TestEngines.Home(cli: cli)).FindAllAsync();

        Assert.Equal((AccountId, TunnelId), (Assert.Single(scan.Tunnels).AccountId, scan.Tunnels[0].TunnelId));
        // An inspect that isn't one: no cloudflared is read from it.
        Assert.Null(TunnelLocator.Parse("not json", "gitberth"));
        Assert.Null(TunnelLocator.Parse("[]", "gitberth"));
    }

    // ---- The Engine API ----

    private sealed class Handler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}"""));
            return answer(request, path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path, ct);
        }
    }

    // An exec made as e1, whose state Docker says as `state` gives it each time it's asked.
    private static Handler Execs(Func<int, string>? state = null)
    {
        var asked = 0;
        return new Handler((_, path, _) => Task.FromResult(path.EndsWith("/exec", StringComparison.Ordinal)
            ? EngineAnswers.Json("""{"Id":"e1"}""")
            : EngineAnswers.Json((state ?? (_ => """{"Running":false,"ExitCode":0}"""))(Interlocked.Increment(ref asked)))));
    }

    // Docker's side of an exec's own connection: the request read, then what `serve` does with the socket.
    private static (int Port, Task Served) ExecServer(Func<Socket, Task> serve)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var served = Task.Run(async () =>
        {
            try
            {
                using var client = await server.AcceptSocketAsync();
                var buffer = new byte[64 * 1024];
                var read = 0;
                string head;
                while (!(head = Encoding.ASCII.GetString(buffer, 0, read)).Contains("\r\n\r\n", StringComparison.Ordinal))
                    read += await client.ReceiveAsync(buffer.AsMemory(read));
                var length = int.Parse(head[(head.IndexOf("Content-Length: ", StringComparison.Ordinal) + 16)..].Split('\r')[0], System.Globalization.CultureInfo.InvariantCulture);
                var body = read - (head.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);
                while (body < length) body += await client.ReceiveAsync(buffer.AsMemory(0, Math.Min(buffer.Length, length - body)));
                await serve(client);
            }
            finally
            {
                server.Stop();
            }
        });
        return (((IPEndPoint)server.LocalEndpoint).Port, served);
    }

    private static Task Send(Socket socket, string text) => socket.SendAsync(Encoding.ASCII.GetBytes(text), SocketFlags.None);

    [Fact]
    public async Task An_exec_that_goes_quiet_is_given_up_on_with_how_long_it_waited()
    {
        var (port, served) = ExecServer(async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
            // Nothing more either way until the client gives up.
            try { while (await socket.ReceiveAsync(new byte[1024]) > 0) { } }
            catch (SocketException) { }
        });
        var api = new DockerApi($"tcp://127.0.0.1:{port}", Execs()) { ExecIdle = TimeSpan.FromMilliseconds(300) };

        var quiet = await Assert.ThrowsAsync<TimeoutException>(() => api.ExecAsync("web", ["psql"], null, null, null));

        Assert.Equal("The command in web took nothing and printed nothing for 0 minutes.", quiet.Message);
        await served.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_exec_that_ends_a_moment_before_docker_says_so_is_asked_again()
    {
        var (port, served) = ExecServer(async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n");
            // One frame of stdout ("ok\n"), then the end of the output.
            await socket.SendAsync(new byte[] { 1, 0, 0, 0, 0, 0, 0, 3, (byte)'o', (byte)'k', (byte)'\n' });
            socket.Shutdown(SocketShutdown.Send);
            try { while (await socket.ReceiveAsync(new byte[1024]) > 0) { } }
            catch (SocketException) { }
        });
        var api = new DockerApi($"tcp://127.0.0.1:{port}", Execs(n => n == 1 ? """{"Running":true}""" : """{"Running":false,"ExitCode":4}"""));
        var output = new MemoryStream();

        var result = await api.ExecAsync("web", ["true"], null, null, output);

        Assert.Equal(4, result.ExitCode);
        Assert.Equal("ok\n", Encoding.ASCII.GetString(output.ToArray()));
        await served.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_exec_whose_answer_cant_be_read_or_that_hangs_up_on_its_input_fails()
    {
        var (port, served) = ExecServer(socket => Send(socket, "HELLO\r\n\r\n"));
        var api = new DockerApi($"tcp://127.0.0.1:{port}", Execs());
        Assert.Equal("Docker's answer wasn't readable.", (await Assert.ThrowsAsync<IOException>(() => api.ExecAsync("web", ["true"], null, null, null))).Message);
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        // Docker hangs up (a reset) while the input is still being written: the input is let go, and nothing is left waiting
        // (on Windows the read after the reset fails the exec; on Linux it ends as Docker says it did).
        (port, served) = ExecServer(async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n");
            // Once the input has started coming.
            await socket.ReceiveAsync(new byte[64 * 1024]);
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        });
        api = new DockerApi($"tcp://127.0.0.1:{port}", Execs());
        var ended = await Record.ExceptionAsync(() => api.ExecAsync("web", ["psql"], null, new MemoryStream(new byte[8 * 1024 * 1024]), null).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(ended is TimeoutException, "the exec was left waiting");
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        // Docker's own socket isn't there.
        var nowhere = new DockerApi("unix:///tmp/gitberth-no-docker-" + Guid.NewGuid().ToString("N") + ".sock", Execs());
        await Assert.ThrowsAnyAsync<SocketException>(() => nowhere.ExecAsync("web", ["true"], null, null, null));
    }

    [Fact]
    public async Task A_terminal_hung_up_twice_lets_its_input_go_quietly()
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        socket.Dispose();
        await using var terminal = new TerminalExec("e1", Stream.Null, socket);
        terminal.EndInput();
        Assert.Equal("e1", terminal.Id);
    }

    // A body that never sends anything until the request is given up on.
    private sealed class SilentStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public async Task A_pull_or_a_registry_that_stalls_is_given_up_on_with_how_long_it_waited()
    {
        // Docker doesn't answer the pull at all, then answers and says nothing more.
        var answered = false;
        var api = new DockerApi("tcp://127.0.0.1:2375", new Handler(async (_, path, ct) =>
        {
            if (path.StartsWith("/distribution/", StringComparison.Ordinal) || !answered)
            {
                answered = path.StartsWith("/images/create", StringComparison.Ordinal);
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentStream()) };
        }))
        { PullIdleFor = TimeSpan.FromMilliseconds(200), RegistryWait = TimeSpan.FromMilliseconds(200) };

        async Task PullAsync()
        {
            await foreach (var _ in api.PullAsync("nginx", "1.27")) { }
        }

        Assert.Equal("Docker sent nothing about the pull for 0 seconds, so Gitberth stopped waiting.", (await Assert.ThrowsAsync<TimeoutException>(PullAsync)).Message);
        Assert.Equal("Docker sent nothing about the pull for 0 seconds, so Gitberth stopped waiting.", (await Assert.ThrowsAsync<TimeoutException>(PullAsync)).Message);
        Assert.Equal("Docker didn't answer within 0.2 seconds.", (await Assert.ThrowsAsync<TimeoutException>(() => api.DistributionAsync("nginx:1.27"))).Message);
    }

    [Fact]
    public async Task The_engine_reads_a_containers_memory_and_a_custom_binding_is_compared_by_its_address()
    {
        var engine = new DockerEngine(new EngineAnswers((_, path, _) => Task.FromResult(path.EndsWith("/stats", StringComparison.Ordinal)
            ? EngineAnswers.Json("""{"memory_stats":{"usage":1048576,"stats":{"inactive_file":0}},"cpu_stats":{"cpu_usage":{"total_usage":1}}}""")
            : EngineAnswers.Error(HttpStatusCode.NotFound, "No such container"))).Api());
        Assert.Equal(1048576UL, await engine.MemoryUsageAsync("web", CancellationToken.None));

        var spec = new ContainerSpec
        {
            Name = "sample-index", Image = "nginx:stable-alpine", Networks = [],
            Ports = [new PortMapping { ContainerPort = 80, HostPort = 9100, Access = Gitberth.Network.PortAccess.Custom, HostIp = "[10.0.0.5]" }],
        };
        Assert.False(spec.UpToDate(DockerFixtures.Inspect("sample-index")));
    }

    [Fact]
    public async Task A_program_whose_child_keeps_its_output_open_is_read_to_the_end()
    {
        if (!OperatingSystem.IsLinux()) return;
        // sh ends at once; the sleep it left behind holds its output open a moment (WaitForExitAsync waits for that too).
        var r = await ProcessRunner.RunAsync("sh", ["-c", "sleep 1 & echo started"]);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("started", r.StdOut);
    }
}
