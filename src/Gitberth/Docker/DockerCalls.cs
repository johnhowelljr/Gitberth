using System.Globalization;
using System.Text;

namespace Gitberth.Docker;

/// <summary>
/// Counts Gitberth's calls to Docker: by what was called (an Engine API endpoint such as "GET containers/{id}/stats", or a
/// docker CLI command such as "docker ps") and by who called, the background loop that asked (named with <see cref="As"/>),
/// "web" for a page or the API, "other" for the rest. Counted in windows of <see cref="Window"/>: the one under way and the
/// last one done, which <see cref="DockerCallLog"/> writes to the log and Settings › System shows. A count is an increment
/// under a lock, nothing next to the call it counts.
/// </summary>
public sealed class DockerCalls
{
    /// <summary>How long a window lasts.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>The caller of a call no loop named.</summary>
    public const string Other = "other";

    /// <summary>The caller of a call a page or the API made.</summary>
    public const string Web = "web";

    private static readonly AsyncLocal<string?> CallerSlot = new();

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private Dictionary<(string Caller, string Call), long> _counts = [];
    private DateTime _since;

    public DockerCalls(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _since = _time.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// The calls made from here on in this flow, and in what it starts (tasks, timers), are <paramref name="caller"/>'s,
    /// until the scope is disposed.
    /// </summary>
    public static Scope As(string caller)
    {
        var before = CallerSlot.Value;
        CallerSlot.Value = caller;
        return new Scope(before);
    }

    /// <summary>Who calls now: the name <see cref="As"/> gave this flow, else <see cref="Other"/>.</summary>
    public static string Caller => CallerSlot.Value ?? Other;

    /// <summary>A request's calls (a page's, the API's) are the web's.</summary>
    public static async Task Middleware(HttpContext context, RequestDelegate next)
    {
        using var caller = As(Web);
        await next(context);
    }

    /// <summary>A call of <see cref="Caller"/>'s: <paramref name="call"/> is what it called.</summary>
    public void Count(string call)
    {
        var key = (Caller, call);
        lock (_gate) _counts[key] = _counts.GetValueOrDefault(key) + 1;
    }

    /// <summary>The window under way, so far.</summary>
    public DockerCallWindow Current
    {
        get
        {
            lock (_gate) return Take(_counts, _since, _time.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>The last window done; null before the first one ends.</summary>
    public DockerCallWindow? Last { get; private set; }

    /// <summary>Ends the window under way and starts the next: the one that ended, which is <see cref="Last"/> from now on.</summary>
    public DockerCallWindow Roll()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var ended = Take(_counts, _since, now);
            _counts = [];
            _since = now;
            Last = ended;
            return ended;
        }
    }

    private static DockerCallWindow Take(Dictionary<(string Caller, string Call), long> counts, DateTime from, DateTime to) =>
        new(from, to, counts.Select(c => new DockerCallCount(c.Key.Caller, c.Key.Call, c.Value))
            .OrderBy(c => c.Caller, StringComparer.Ordinal).ThenBy(c => c.Call, StringComparer.Ordinal).ToList());

    /// <summary>
    /// An Engine API call as counted: the method and the path without the API version and the query, with the container,
    /// image, network, volume or exec it names as {id}: "GET containers/{id}/json".
    /// </summary>
    internal static string Endpoint(HttpMethod method, string path)
    {
        var query = path.IndexOf('?');
        var bare = (query < 0 ? path : path[..query]).Trim('/');
        var parts = bare.Split('/');
        // The API version every path but /version and /_ping starts with: "v1.47/".
        if (parts.Length > 1 && parts[0].StartsWith('v') && Version.TryParse(parts[0][1..], out _)) parts = parts[1..];
        if (parts.Length > 1 && parts[0] is "containers" or "images" or "networks" or "volumes" or "exec" or "distribution" or "plugins"
            && parts[1] is not ("json" or "create" or "prune" or "load" or "get" or "search"))
        {
            // An image's reference may have slashes of its own (ghcr.io/owner/app:1.2): all of it up to the action is the {id}.
            if (parts[0] is "images" or "distribution")
                parts = parts.Length > 2 && parts[^1] is "json" or "history" or "push" or "tag" or "get" ? [parts[0], "{id}", parts[^1]] : [parts[0], "{id}"];
            else
                parts[1] = "{id}";
        }
        return $"{method.Method} {string.Join('/', parts)}";
    }

    /// <summary>
    /// A docker CLI command as counted: "docker ps", "docker container inspect" (a management command and its own command),
    /// "docker compose" (whatever Compose was asked).
    /// </summary>
    internal static string Command(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return "docker";
        var first = args[0];
        return first is "container" or "image" or "network" or "volume" or "buildx" or "builder" or "system" or "plugin" or "context"
            && args.Count > 1 && !args[1].StartsWith('-')
            ? $"docker {first} {args[1]}"
            : $"docker {first}";
    }

    /// <summary>Gives the flow its caller back when disposed.</summary>
    public readonly struct Scope(string? before) : IDisposable
    {
        public void Dispose() => CallerSlot.Value = before;
    }
}

/// <summary>One caller's calls of one kind in a window.</summary>
public readonly record struct DockerCallCount(string Caller, string Call, long Count);

/// <summary>The calls counted from <paramref name="From"/> to <paramref name="To"/>.</summary>
public sealed record DockerCallWindow(DateTime From, DateTime To, IReadOnlyList<DockerCallCount> Calls)
{
    public long Total => Calls.Sum(c => c.Count);

    /// <summary>Calls a minute over the window (all of them when it's under a second long).</summary>
    public double PerMinute => Rate(Total);

    /// <summary>Each caller's count, most first.</summary>
    public IReadOnlyList<(string Caller, long Count)> ByCaller() =>
        Calls.GroupBy(c => c.Caller, StringComparer.Ordinal).Select(g => (g.Key, g.Sum(c => c.Count)))
            .OrderByDescending(g => g.Item2).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();

    /// <summary>Each call's count, whoever made it, most first.</summary>
    public IReadOnlyList<(string Call, long Count)> ByCall() =>
        Calls.GroupBy(c => c.Call, StringComparer.Ordinal).Select(g => (g.Key, g.Sum(c => c.Count)))
            .OrderByDescending(g => g.Item2).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Everything, for the log: "Docker calls from 10:00:00 to 10:10:00: 4,321 (432.1 a minute). By caller: stats 3,720
    /// (GET containers/{id}/stats 3,600, GET containers/json 120); … By call: GET containers/{id}/stats 3,600; …"
    /// </summary>
    public string Summary()
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Docker calls from {From:HH:mm:ss} to {To:HH:mm:ss}: {N(Total)} ({PerMinute.ToString("0.#", CultureInfo.InvariantCulture)} a minute).");
        if (Total == 0) return text.ToString();
        text.Append(" By caller: ");
        text.AppendJoin("; ", ByCaller().Select(c => $"{c.Caller} {N(c.Count)} (" +
            string.Join(", ", Calls.Where(x => x.Caller == c.Caller).OrderByDescending(x => x.Count).ThenBy(x => x.Call, StringComparer.Ordinal)
                .Select(x => $"{x.Call} {N(x.Count)}")) + ")"));
        text.Append(". By call: ");
        text.AppendJoin("; ", ByCall().Select(c => $"{c.Call} {N(c.Count)}"));
        return text.Append('.').ToString();
    }

    /// <summary>
    /// A line for Settings › System: calls a minute, and the callers who made the most: "432 a minute (stats 372, logs 24,
    /// keep-running 2, other 34)".
    /// </summary>
    public string Line()
    {
        var head = $"{Rate(Total).ToString("0.#", CultureInfo.InvariantCulture)} a minute";
        if (Total == 0) return head;
        var callers = ByCaller();
        var shown = callers.Take(callers.Count > 5 ? 4 : 5).Select(c => $"{c.Caller} {Rate(c.Count).ToString("0.#", CultureInfo.InvariantCulture)}").ToList();
        if (callers.Count > 5) shown.Add($"the rest {Rate(callers.Skip(4).Sum(c => c.Count)).ToString("0.#", CultureInfo.InvariantCulture)}");
        return $"{head} ({string.Join(", ", shown)})";
    }

    private double Rate(long count) => To - From is { TotalSeconds: >= 1 } span ? count / span.TotalMinutes : count;

    private static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>
/// Every <see cref="DockerCalls.Window"/>, the window that ended goes to the log at Debug (Gitberth.Docker.DockerCallLog),
/// and becomes the one Settings › System shows. Nothing is built for the log while Debug is off.
/// </summary>
public sealed class DockerCallLog(DockerCalls calls, ILogger<DockerCallLog> logger, TimeProvider? time = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(DockerCalls.Window, time ?? TimeProvider.System);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var ended = calls.Roll();
                if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("{Summary}", ended.Summary());
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

/// <summary>Counts each request the Engine API client sends (<see cref="DockerCalls.Endpoint"/>), then sends it on.</summary>
internal sealed class CountingHandler(DockerCalls calls) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        calls.Count(DockerCalls.Endpoint(request.Method, request.RequestUri?.AbsolutePath ?? ""));
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Every request carries the key: Authorization: Bearer &lt;key&gt; (a Gitberth agent's). The key goes nowhere else.</summary>
internal sealed class BearerHandler(string key) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return base.SendAsync(request, cancellationToken);
    }
}
