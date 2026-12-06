using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// Docker's Engine API where the other tests don't go: images loaded from a save, an archive or a pull Docker refuses, a
/// stream that stalls either way, an exec start that isn't upgraded or can't connect, events that stop, a network made
/// although its answer was lost, an engine that doesn't say its API version, a socket that isn't there; and the run
/// command's rarer health checks, sizes and addresses.
/// </summary>
public sealed class DockerLeftoversTests
{
    private static DockerApi Api(Func<HttpRequestMessage, string, HttpResponseMessage> answer, string host = "tcp://127.0.0.1:2375") =>
        new(host, new Handler(answer));

    private sealed class Handler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}"""));
            Interlocked.Increment(ref Calls);
            return Task.FromResult(answer(request, path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path));
        }
    }

    private static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text) };

    [Fact]
    public async Task Images_loaded_from_a_save_say_what_was_loaded_and_an_error_in_the_stream_throws()
    {
        var api = Api((_, _) => Text("{\"stream\":\"Loaded image: web:1\\n\"}\nnot json\n{\"stream\":\"  \"}\n"));
        Assert.Equal("Loaded image: web:1", await api.LoadImagesAsync(new MemoryStream([1, 2, 3])));

        var refused = Api((_, _) => Text("{\"errorDetail\":{\"message\":\"no space left on device\"},\"error\":\"no space left on device\"}\n"));
        Assert.Equal("no space left on device", (await Assert.ThrowsAsync<DockerApiException>(() => refused.LoadImagesAsync(new MemoryStream([1])))).Message);
        var down = Api((_, _) => EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy"));
        Assert.Equal(500, (await Assert.ThrowsAsync<DockerApiException>(() => down.LoadImagesAsync(new MemoryStream([1])))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => Api((_, _) => EngineAnswers.Error(HttpStatusCode.NotFound, "No such container: web"))
            .PutArchiveAsync("web", "/data", new MemoryStream([1])))).Status);
        await Assert.ThrowsAsync<DockerApiException>(() => down.SaveImagesAsync(["web:1"]));
        var denied = Api((_, _) => Text("{\"status\":\"Pulling\"}\nnot json\n{\"error\":\"pull access denied\"}\n"));
        Assert.Equal("pull access denied", (await Assert.ThrowsAsync<DockerApiException>(() => denied.PullImageAsync("acme/private", "1", null))).Message);
    }

    [Fact]
    public async Task A_stream_that_stalls_either_way_gives_up_with_how_long_it_waited()
    {
        var held = new HeldStream();
        var idle = new DockerApi.IdleStream(held, TimeSpan.FromMilliseconds(50));
        Assert.Equal((true, true, false), (idle.CanRead, idle.CanWrite, idle.CanSeek));
        Assert.Throws<NotSupportedException>(() => idle.Length);
        Assert.Throws<NotSupportedException>(() => idle.Position);
        Assert.Throws<NotSupportedException>(() => idle.Position = 1);
        Assert.Throws<NotSupportedException>(() => idle.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => idle.SetLength(1));
        Assert.Equal("Docker sent nothing for 0 minutes.", (await Assert.ThrowsAsync<TimeoutException>(() => idle.ReadAsync(new byte[4], 0, 4, CancellationToken.None))).Message);
        Assert.Equal("Docker took nothing for 0 minutes.", (await Assert.ThrowsAsync<TimeoutException>(() => idle.WriteAsync(new byte[4], 0, 4, CancellationToken.None))).Message);

        var plain = new MemoryStream();
        var passing = new DockerApi.IdleStream(plain, TimeSpan.FromMinutes(1));
        passing.Write([1, 2], 0, 2);
        await passing.WriteAsync(new byte[] { 3 }, 0, 1, CancellationToken.None);
        passing.Flush();
        await passing.FlushAsync(CancellationToken.None);
        plain.Position = 0;
        Assert.Equal(3, passing.Read(new byte[8], 0, 8));
    }

    // A stream whose reads and writes wait until they're cancelled.
    private sealed class HeldStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await Task.Delay(Timeout.Infinite, ct);
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public async Task An_exec_start_docker_refuses_or_cant_be_reached_says_why()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var answers = new Queue<string>(["HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: 30\r\n\r\n{\"message\":\"No such exec: e1\"}", "HTTP/1.1 101"]);
        var serving = Task.Run(async () =>
        {
            while (answers.Count > 0)
            {
                using var client = await server.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = 0;
                while (!Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                    read += await stream.ReadAsync(buffer.AsMemory(read));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answers.Dequeue()));
                await stream.FlushAsync();
                // Hung up only once the client has read the answer and let go (its unread body would reset the connection).
                client.Client.Shutdown(SocketShutdown.Send);
                try { while (await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0) { } }
                catch (Exception ex) when (ex is IOException or TimeoutException) { }
            }
        });
        var api = new DockerApi($"tcp://127.0.0.1:{port}", new Handler((_, path) =>
            path.EndsWith("/exec", StringComparison.Ordinal) ? EngineAnswers.Json("""{"Id":"e1"}""") : EngineAnswers.Json("""{"Running":false,"ExitCode":3}""")));

        var refused = await Assert.ThrowsAsync<DockerApiException>(() => api.ExecAsync("web", ["true"], null, null, null, CancellationToken.None));
        Assert.Equal((404, "No such exec: e1"), (refused.Status, refused.Message));
        // An answer that ends before its head does.
        await Assert.ThrowsAnyAsync<Exception>(() => api.ExecAsync("web", ["true"], null, null, null, CancellationToken.None));
        await serving.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, await api.ExecExitCodeAsync("e1"));

        server.Stop();
        await Assert.ThrowsAsync<SocketException>(() => api.ExecAsync("web", ["true"], null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task Events_that_docker_refuses_or_end_and_the_rarer_answers_are_read()
    {
        var down = Api((_, _) => EngineAnswers.Error(HttpStatusCode.ServiceUnavailable, "starting"));
        await Assert.ThrowsAsync<DockerApiException>(async () => { await foreach (var _ in down.StreamEventsAsync(DateTime.UtcNow)) { } });
        await Assert.ThrowsAsync<DockerApiException>(async () => { await foreach (var _ in down.StreamEventLinesAsync(DateTime.UtcNow, "{}")) { } });

        var ended = Api((_, _) => Text("\n{\"Type\":\"container\",\"Action\":\"start\",\"Actor\":{\"ID\":\"c1\",\"Attributes\":{\"name\":\"web\"}},\"time\":1763121600}\n"));
        var events = new List<Gitberth.Health.ContainerEvent>();
        await foreach (var e in ended.StreamEventsAsync(DateTime.UtcNow)) events.Add(e);
        Assert.Single(events);
        var lines = new List<string>();
        await foreach (var l in ended.StreamEventLinesAsync(DateTime.UtcNow, "{}")) lines.Add(l);
        Assert.Single(lines);

        Assert.Empty(await Api((_, _) => EngineAnswers.Json("[]")).ListRunningAsync());
        // An error without a message: its status and reason say it.
        var plain = await Assert.ThrowsAsync<DockerApiException>(() => Api((_, _) => EngineAnswers.Json("""{"error":"x"}""", HttpStatusCode.Conflict)).ListRunningAsync());
        Assert.Equal(409, plain.Status);
        Assert.Null(await Api((_, _) => Text("not json")).VolumeSizeAsync("data"));
        Assert.Equal(0, DockerApi.ParsePrune("not json"));
    }

    [Fact]
    public async Task A_network_made_through_the_engine_gives_its_id()
    {
        var api = Api((_, _) => EngineAnswers.Json("""{"Id":"n1","Warning":""}""", HttpStatusCode.Created));
        Assert.Equal("n1", await new DockerEngine(api).CreateNetworkAsync(new JsonObject { ["Name"] = "backend" }, CancellationToken.None));
    }

    [Fact]
    public async Task An_engine_that_doesnt_say_its_api_version_or_isnt_there_is_refused()
    {
        var silent = new DockerApi("tcp://127.0.0.1:2375", new Silent());
        Assert.Equal("Docker didn't say which API version it speaks.", (await Assert.ThrowsAsync<DockerApiException>(() => silent.ListAllAsync())).Message);

        var nowhere = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = "unix://" + Path.Combine(Path.GetTempPath(), "gitberth-none-" + Guid.NewGuid().ToString("N")[..8] + ".sock") });
        await Assert.ThrowsAnyAsync<Exception>(() => nowhere.ListAllAsync());
    }

    private sealed class Silent : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(EngineAnswers.Json("{}"));
    }

    [Fact]
    public void The_run_commands_rarer_health_checks_sizes_and_addresses_are_written()
    {
        static List<string> Args(GitExtras x) => ContainerSpec.ExtraArgs(x);
        Assert.Contains("curl -f http://localhost/", Args(new GitExtras { Health = new GitHealth(HealthMode.Custom, ["CMD", "curl", "-f", "http://localhost/"]) }));
        Assert.Contains("/bin/check", Args(new GitExtras { Health = new GitHealth(HealthMode.Custom, ["/bin/check"]) }));
        Assert.DoesNotContain("--health-cmd", Args(new GitExtras { Health = new GitHealth(HealthMode.Custom, []) }));
        Assert.Contains("3k", Args(new GitExtras { ShmSize = 3072 }));
        Assert.Contains("1000", Args(new GitExtras { ShmSize = 1000 }));
        Assert.Contains("8080:80", ContainerSpec.RuntimeKeyOf([new PortMapping { ContainerPort = 80, HostPort = 8080, Access = Network.PortAccess.Custom, HostIp = "[::1]" }], []));
        Assert.Contains("8080:80", ContainerSpec.RuntimeKeyOf([new PortMapping { ContainerPort = 80, HostPort = 8080, Access = Network.PortAccess.Custom, HostIp = " lan-box " }], []));
        Assert.True(ProcNet.Covers("host.lan", "HOST.lan"));
        Assert.Single(ProcNet.ParseIfInet6("zzzz0000000000000000000000000001 01 80 10 80       lo\nfe800000000000000000000000000001 02 40 20 80     eth0\n"));
    }
}
