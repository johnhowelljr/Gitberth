using System.Net;
using System.Net.Sockets;
using System.Text;
using Gitberth.Docker;

namespace Gitberth.Tests.Agent;

/// <summary>
/// Gitberth's side of the agent: DockerApi with a bearer key, sent both ways it talks (its HTTP client, and the exec
/// start it writes by hand), never anywhere else; and none at all without one, as before.
/// </summary>
public sealed class AgentDockerApiTests
{
    // An engine (or agent) that answers /version and an exec's making, and keeps each request's Authorization.
    private sealed class Engine : HttpMessageHandler
    {
        public List<(string Path, string? Authorization)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Seen) Seen.Add((path, request.Headers.Authorization?.ToString()));
            var body = path.EndsWith("/version", StringComparison.Ordinal) ? """{"ApiVersion":"1.47","Version":"1.12.6"}"""
                : path.EndsWith("/exec", StringComparison.Ordinal) ? """{"Id":"abc"}"""
                : "[]";
            return Task.FromResult(new HttpResponseMessage(path.EndsWith("/exec", StringComparison.Ordinal) ? HttpStatusCode.Created : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Theory]
    [InlineData("the-key", "Bearer the-key")]
    [InlineData(null, null)]
    public async Task Sends_the_key_on_every_call_of_its_http_client_and_none_without_one(string? key, string? expected)
    {
        var engine = new Engine();
        var calls = new DockerCalls();
        using var api = new DockerApi("tcp://127.0.0.1:1", engine, calls, key);

        await api.ApiVersionAsync();
        await api.ListAllAsync();

        Assert.Equal(2, engine.Seen.Count);
        Assert.All(engine.Seen, s => Assert.Equal(expected, s.Authorization));
        // Counted all the same, the key or not.
        Assert.Equal(2, calls.Current.Total);
    }

    [Theory]
    [InlineData("the-key", true)]
    [InlineData(null, false)]
    public async Task Writes_the_key_into_the_exec_start_it_writes_by_hand_and_none_without_one(string? key, bool sent)
    {
        // The hand-written start goes to the endpoint's own address: a listener that keeps its head and refuses it.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var head = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var bytes = new List<byte>();
            var one = new byte[1];
            while (!(bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
            {
                if (await stream.ReadAsync(one) == 0) break;
                bytes.Add(one[0]);
            }
            // Its body read too, so the answer isn't lost to a reset connection.
            var length = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.Ordinal))
                .Select(l => int.Parse(l[15..].Trim())).Single();
            await stream.ReadExactlyAsync(new byte[length]);
            var json = """{"message":"refused here"}"""u8.ToArray();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n"));
            await stream.WriteAsync(json);
            return Encoding.ASCII.GetString(bytes.ToArray());
        });
        using var api = new DockerApi($"tcp://127.0.0.1:{port}", new Engine(), key: key);

        var refused = await Assert.ThrowsAsync<DockerApiException>(() => api.ExecAsync("app", ["true"], null, null, null));

        Assert.Equal((401, "refused here"), (refused.Status, refused.Message));
        var request = await head;
        Assert.StartsWith("POST /v1.47/exec/abc/start HTTP/1.1\r\n", request);
        Assert.Equal(sent, request.Contains("\r\nAuthorization: Bearer the-key\r\n", StringComparison.Ordinal));
        Assert.Equal(sent, request.Contains("Authorization", StringComparison.Ordinal));
        Assert.Contains("\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n", request);
    }

    [Theory]
    [InlineData("192.0.2.10", "tcp://192.0.2.10:7781")]
    [InlineData("fd00::1", "tcp://[fd00::1]:7781")]
    [InlineData("agent.lan", "tcp://agent.lan:7781")]
    public void Makes_an_agents_client_for_its_address_on_the_agents_port(string address, string endpoint)
    {
        using var api = DockerApi.ForAgent(address, "k");
        Assert.Equal(endpoint, api.Endpoint);
        Assert.Equal(7781, DockerApi.AgentPort);
        using var other = DockerApi.ForAgent(address, "k", 9999);
        Assert.EndsWith(":9999", other.Endpoint, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_an_agents_client_without_an_address_or_a_key_a_header_can_carry_and_never_says_the_key()
    {
        Assert.Throws<ArgumentException>(() => DockerApi.ForAgent(" ", "k"));
        Assert.Throws<ArgumentException>(() => DockerApi.ForAgent("192.0.2.10", ""));
        foreach (var bad in new[] { "secret\r\nX-Other: 1", "two words", "tab\tkey", "naïve" })
        {
            var refused = Assert.Throws<ArgumentException>(() => DockerApi.ForAgent("192.0.2.10", bad));
            Assert.DoesNotContain(bad, refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", refused.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_agents_client_keeps_tcp_keepalive_on_its_connections_the_one_an_exec_writes_by_hand_too()
    {
        // Linux says which sockets have their keepalive timer running (/proc/net/tcp's tr 2): a server gone without a word
        // is then found out in about a minute, not at a scheduled command's time limit.
        if (!OperatingSystem.IsLinux()) return;
        using var agent = new Gitberth.Tests.Engines.AgentStandIn();
        using var running = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        agent.Run = (_, _, _, _) =>
        {
            running.Set();
            end.Wait(TimeSpan.FromSeconds(30));
            return 0;
        };
        using var api = agent.ClientFor("192.0.2.10", Gitberth.Tests.Engines.AgentStandIn.Key);
        Task<Gitberth.Backup.ExecResult>? exec = null;
        try
        {
            // A call through its HTTP client (its connection kept for the next), then a command that says nothing for a while
            // on a connection of its own.
            Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));
            exec = api.ExecAsync("app", ["sleep", "30"], null, null, Stream.Null, Stream.Null, Timeout.InfiniteTimeSpan);
            Assert.True(running.Wait(TimeSpan.FromSeconds(10)), "the command didn't start");
            var timers = await Eventually.UntilAsync(async () =>
            {
                await Task.Yield();
                return ClientTimers(agent.Server.Port) is { Count: >= 2 } t && t.All(x => x == 2) ? t : null;
            }, "the client's connections to the agent, each with its keepalive timer", TimeSpan.FromSeconds(10));
            Assert.True(timers.Count >= 2);
            Assert.Equal(30, DockerApi.AgentKeepAliveIdle);
        }
        finally
        {
            end.Set();
        }
        Assert.Equal(0, (await exec!.WaitAsync(TimeSpan.FromSeconds(30))).ExitCode);
    }

    // The timer of each established connection to the port, from the client's side (its remote port is the agent's): 0 none,
    // 1 a retransmit, 2 keepalive.
    private static List<int> ClientTimers(int port)
    {
        var timers = new List<int>();
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (!File.Exists(file)) continue;
            foreach (var line in File.ReadAllLines(file).Skip(1))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 6 || f[3] != "01") continue;
                if (Convert.ToInt32(f[2][(f[2].LastIndexOf(':') + 1)..], 16) != port) continue;
                timers.Add(Convert.ToInt32(f[5].Split(':')[0], 16));
            }
        }
        return timers;
    }

    [Fact]
    public async Task Reaches_an_agent_directly_never_through_the_proxy_the_tests_set()
    {
        // The unit tests' network guard is a proxy for every non-loopback host: an agent's client goes around it (a
        // refused connection, not the guard's 403).
        using var api = DockerApi.ForAgent("192.0.2.1", "k");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => api.ApiVersionAsync(cts.Token));
        Assert.IsNotType<DockerApiException>(failed);
    }
}
