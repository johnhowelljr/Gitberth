using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace Gitberth.Tests;

/// <summary>
/// No unit test reaches a real host (GitHub, GitLab, Bitbucket, Cloudflare, Docker Hub or any other). Before the first
/// test, this process's HTTP clients and the processes it starts (git) are sent through a trap: a proxy on a loopback
/// port that refuses every request (403, saying why) and keeps where it was going. git may use local repositories, and
/// http and https through the trap, nothing else (GIT_ALLOW_PROTOCOL: ssh and git:// go through no proxy, so they're
/// refused outright). Loopback stays direct (NO_PROXY), for the tests' own servers. NetworkGuardTests runs after every
/// other test and fails when anything tried: a test that needs a host's answers gives the code a stand-in (a GitClient
/// Runner, FakeHttp). What isn't covered: a handler that turns the proxy off, and name lookups on their own.
/// </summary>
internal static class NetworkGuard
{
    /// <summary>NetworkGuardTests' own requests go to hosts under this name: kept apart, never counted as a test's.</summary>
    public const string ProbeDomain = "network-guard.test";

    private static readonly ConcurrentQueue<string> AttemptList = new();
    private static readonly ConcurrentQueue<DateTime> AttemptTimes = new();
    private static readonly ConcurrentQueue<string> ProbeList = new();

    /// <summary>Where the tests' requests were going ("CONNECT github.com:443"), in the order they came.</summary>
    public static IReadOnlyCollection<string> Attempts => AttemptList;

    /// <summary>
    /// The attempts, each where it was going with how many times and when (UTC, first and last): a test that ran then is
    /// the one (the run's TRX file has each test's start and end).
    /// </summary>
    public static string Described()
    {
        string[] whats;
        DateTime[] times;
        lock (AttemptList)
        {
            whats = AttemptList.ToArray();
            times = AttemptTimes.ToArray();
        }
        return string.Join(", ", whats.Select((what, i) => (what, at: i < times.Length ? times[i] : default))
            .GroupBy(a => a.what)
            .Select(g => $"{g.Key} ({g.Count()}x, at {g.Min(a => a.at):HH:mm:ss.fff}" +
                         (g.Count() > 1 ? $" to {g.Max(a => a.at):HH:mm:ss.fff}" : "") + " UTC)"));
    }

    /// <summary>NetworkGuardTests' own requests (to hosts under <see cref="ProbeDomain"/>).</summary>
    public static IReadOnlyCollection<string> Probes => ProbeList;

#pragma warning disable CA2255 // A test assembly is the one place a module initializer belongs: it runs before any test.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        // Both spellings: curl (git's) reads the lowercase ones (and HTTPS_PROXY), .NET either. Windows has one of each.
        foreach (var name in new[] { "http_proxy", "https_proxy", "all_proxy", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            Environment.SetEnvironmentVariable(name, proxy);
        foreach (var name in new[] { "no_proxy", "NO_PROXY" })
            Environment.SetEnvironmentVariable(name, "localhost,127.0.0.1,::1");
        Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", "file:http:https");
        _ = Task.Run(() => AcceptAsync(listener));
    }

    private static async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (SocketException)
            {
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() => RefuseAsync(client));
        }
    }

    // The request's first line says where it was going (CONNECT host:443, or GET http://host/...), and its User-Agent who
    // sent it (git/2.47.1, or a client's own): only those are kept, never another header (one may carry a token). Its
    // headers are read to their end, then the answer: 403, and why.
    private static async Task RefuseAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var head = await ReadHeadAsync(stream, timeout.Token);
                var line = head.Split('\n', 2)[0].Trim();
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var method = parts.Length > 0 ? parts[0] : "?";
                var target = parts.Length > 1 ? parts[1] : "?";
                var host = method == "CONNECT" || !Uri.TryCreate(target, UriKind.Absolute, out var uri) ? target : uri.Authority;
                var where = host.Split(':')[0].TrimEnd('.');
                var probe = where.Equals(ProbeDomain, StringComparison.OrdinalIgnoreCase)
                    || where.EndsWith("." + ProbeDomain, StringComparison.OrdinalIgnoreCase);
                var agent = head.Split('\n').Select(h => h.Trim())
                    .FirstOrDefault(h => h.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))?["User-Agent:".Length..].Trim();
                if (probe)
                {
                    ProbeList.Enqueue($"{method} {host}");
                }
                else
                {
                    lock (AttemptList)
                    {
                        AttemptList.Enqueue($"{method} {host}" + (string.IsNullOrEmpty(agent) ? "" : $" from {agent}"));
                        AttemptTimes.Enqueue(DateTime.UtcNow);
                    }
                }
                var body = $"Gitberth's unit tests never reach a real host ({host}): give the test a stand-in.";
                var answer = "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain\r\nConnection: close\r\n" +
                    $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(answer), timeout.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
            {
            }
        }
    }

    // A request's head: up to its blank line, the stream's end, or 16 KB.
    private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1024];
        while (bytes.Count < 16 * 1024)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) break;
            bytes.AddRange(buffer.AsSpan(0, n).ToArray());
            var text = Encoding.ASCII.GetString(bytes.ToArray());
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal) || text.Contains("\n\n", StringComparison.Ordinal)) break;
        }
        return Encoding.ASCII.GetString(bytes.ToArray());
    }
}
