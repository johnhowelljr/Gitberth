using System.Collections.Concurrent;
using System.Globalization;

namespace Gitberth.Domains;

/// <summary>
/// Moves an app's domains onto Gitberth's edge with nothing for the owner to do, and checks they still answer as before.
/// A sync puts the app's server into the edge while its domains still go straight to it (<see cref="DomainService.EdgePlan.Staged"/>);
/// then, here, in the background: the edge is asked for each domain's front page and the app straight, from inside the
/// edge's container (<see cref="ProbeAsync"/>), and each domain's public address is asked once through Cloudflare
/// (<see cref="PublicAsync"/>). When the edge answers as the app does, the app is ready and a new sync sends its domains
/// to the edge. After that sync, once cloudflared runs it, each public address is asked again: an answer of another kind
/// than before (a 502 where it answered 200, say) holds the app back (<see cref="Data.AppDefinition.EdgeHeld"/>), and its
/// domains go straight to it again, with why on its Domains card. An app that doesn't answer straight either (it has just
/// started, say) is asked again, less and less often, for up to <see cref="StartWait"/>; one that still doesn't isn't
/// moved yet: it's tried again at a later sync.
/// </summary>
public class EdgeMoves(EdgeService edge, IHttpClientFactory? http, ILogger<EdgeMoves> logger)
{
    /// <summary>The name of the HTTP client the public checks use (no redirects, 10 seconds).</summary>
    public const string ClientName = "edge-check";

    /// <summary>What the checks send as their user agent: Gitberth's analytics counts no visit of it.</summary>
    public const string UserAgent = "Gitberth-EdgeCheck/1.0";

    /// <summary>
    /// How many times the edge is asked before an app is held back: after a reload, nginx's old workers may still answer
    /// from the configuration before it for a moment (a fresh edge's first one answers 404 for every name).
    /// </summary>
    public const int Tries = 5;

    /// <summary>The wait between two tries.</summary>
    public static readonly TimeSpan TryEvery = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long an app that doesn't answer straight yet is asked again before its check is left to a later sync: one that has
    /// just started (Start after Stop, a container replaced) may take a while to listen, and the next sync may be far off.
    /// </summary>
    public static readonly TimeSpan StartWait = TimeSpan.FromMinutes(2);

    /// <summary>The longest wait between two tries while the app doesn't answer yet (they start at <see cref="TryEvery"/>, doubling).</summary>
    public static readonly TimeSpan StartEvery = TimeSpan.FromSeconds(15);

    /// <summary><see cref="StartWait"/>, shorter in tests.</summary>
    internal TimeSpan StartingFor { get; init; } = StartWait;

    // The apps that passed the edge's check, with each domain's public answer before the move (null: no answer).
    private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, int?>> _ready = new();
    // The apps being checked now: one check at a time each.
    private readonly ConcurrentDictionary<int, byte> _checking = new();
    // The apps whose move is being checked after it.
    private readonly ConcurrentDictionary<int, byte> _after = new();

    /// <summary>Whether the app passed the edge's check, so its domains may go there.</summary>
    public bool IsReady(int appId) => _ready.ContainsKey(appId);

    /// <summary>Forgets what was found of the app: its next move is checked from the start.</summary>
    public void Forget(int appId)
    {
        _ready.TryRemove(appId, out _);
        _after.TryRemove(appId, out _);
    }

    /// <summary>
    /// Checks a staged app in the background (once at a time): the edge against the app for each of its domains, then each
    /// public address as it answers now. Ready: <paramref name="ready"/> runs (a sync, which moves it). Answering
    /// differently: <paramref name="hold"/> runs with why. Not answering straight: asked again for a while (it may be starting),
    /// then nothing, for a later sync to try again.
    /// </summary>
    /// <param name="upstream">Where the edge reaches the app: http://name:port, or its address on a server.</param>
    public void Check(int appId, string appName, IReadOnlyList<string> hosts, string upstream, Func<Task> ready, Func<string, Task> hold)
    {
        if (hosts.Count == 0 || _ready.ContainsKey(appId) || !_checking.TryAdd(appId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                (bool Ok, string? Why) verdict = (false, null);
                var (differed, pause, since) = (0, TryEvery, DateTime.UtcNow);
                while (true)
                {
                    verdict = Verdict(appName, await ProbeAsync(hosts, upstream, CancellationToken.None));
                    if (verdict.Ok) break;
                    if (verdict.Why is not null)
                    {
                        // The edge answers otherwise: asked again a few times (a reloading edge), then the app is held.
                        if (++differed >= Tries) break;
                        await Task.Delay(TryEvery);
                        continue;
                    }
                    // The app itself doesn't answer yet (it has just started, say): asked again, less and less often, for a
                    // while; then a later sync tries again.
                    if (DateTime.UtcNow - since >= StartingFor) break;
                    await Task.Delay(pause);
                    pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, StartEvery.Ticks));
                }
                if (!verdict.Ok)
                {
                    if (verdict.Why is not null) await hold(verdict.Why);
                    return;
                }
                var before = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
                foreach (var host in hosts) before[host] = await PublicAsync(host, CancellationToken.None);
                _ready[appId] = before;
                await ready();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Checking {App} on Gitberth's edge failed; a later sync tries again", appName);
            }
            finally
            {
                _checking.TryRemove(appId, out _);
            }
        });
    }

    /// <summary>
    /// After the sync that sent a ready app's domains to the edge: once cloudflared runs it (<paramref name="live"/>), each
    /// public address is asked again, and one that answers otherwise than before the move holds the app back.
    /// </summary>
    public void AfterMove(int appId, string appName, Func<Task<bool>> live, Func<string, Task> hold)
    {
        if (!_ready.TryGetValue(appId, out var before) || !_after.TryAdd(appId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await live()) return;
                foreach (var (host, was) in before)
                {
                    if (was is null) continue;
                    var now = await PublicAsync(host, CancellationToken.None);
                    if (MovedWell(was.Value, now) is { } why)
                    {
                        await hold($"{host} {why}");
                        return;
                    }
                }
                logger.LogInformation("{App}'s domains go through Gitberth's edge now, and answer as before", appName);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Checking {App}'s domains after their move to Gitberth's edge failed", appName);
            }
            finally
            {
                _ready.TryRemove(appId, out _);
                _after.TryRemove(appId, out _);
            }
        });
    }

    /// <summary>
    /// What the edge's check found: ready (true), held back with why (false, why), or not yet, as the app doesn't answer
    /// straight either (false, null).
    /// </summary>
    internal static (bool Ok, string? Why) Verdict(string appName, IReadOnlyList<(string Host, int? Edge, int? Direct)> answers)
    {
        if (answers.Count == 0) return (false, null);
        foreach (var (host, through, direct) in answers)
        {
            if (direct is null) return (false, null);
            if (through is null) return (false, $"{host} got no answer through Gitberth's edge, while {appName} answered {direct} straight.");
            if (through / 100 != direct / 100) return (false, $"{host} answered {through} through Gitberth's edge and {direct} straight from {appName}.");
        }
        return (true, null);
    }

    /// <summary>
    /// Whether a public address answers after the move as it did before: of the same kind (2xx, 3xx…). Null when it does,
    /// else the end of the sentence that says it doesn't.
    /// </summary>
    internal static string? MovedWell(int before, int? after) =>
        after is null ? $"answered {before} before its move to Gitberth's edge and nothing after it."
        : after / 100 == before / 100 ? null
        : $"answered {before} before its move to Gitberth's edge and {after} after it.";

    // From inside the edge: each domain's front page through the edge (127.0.0.1:80, with its Host) and from the app
    // straight, by raw HTTP (busybox nc), so nothing follows a redirect. The request's input stays open until the answer's
    // first bytes are in (at most 15 seconds): nc closes its sending side when its input ends, and nginx takes a client
    // that did as gone while it waits for the app (a 499, and nothing sent). One line a domain: "host|edge's status line|app's".
    internal const string Probe =
        "probe() { f=/tmp/gitberth-probe.$$; rm -f \"$f\"; { printf 'GET / HTTP/1.1\\r\\nHost: %s\\r\\nUser-Agent: " + UserAgent
        + "\\r\\nAccept: text/html,*/*\\r\\nConnection: close\\r\\n\\r\\n' \"$1\"; "
        + "i=0; while [ $i -lt 150 ] && [ ! -s \"$f\" ]; do sleep 0.1; i=$((i+1)); done; } "
        + "| nc -w 10 \"$2\" \"$3\" > \"$f\" 2>/dev/null; head -n 1 \"$f\" | tr -d '\\r'; rm -f \"$f\"; }; "
        + "while read -r host addr port; do [ -n \"$host\" ] || continue; a=$(probe \"$host\" 127.0.0.1 80); b=$(probe \"$host\" \"$addr\" \"$port\"); "
        + "echo \"$host|$a|$b\"; done";

    /// <summary>The edge's answer and the app's for each domain's front page (null: none), asked from inside the edge.</summary>
    public virtual async Task<IReadOnlyList<(string Host, int? Edge, int? Direct)>> ProbeAsync(IReadOnlyList<string> hosts, string upstream, CancellationToken ct)
    {
        if (!Uri.TryCreate(upstream, UriKind.Absolute, out var uri)) return [];
        var input = string.Concat(hosts.Select(h => $"{h} {uri.Host.Trim('[', ']')} {uri.Port.ToString(CultureInfo.InvariantCulture)}\n"));
        var output = await edge.ExecAsync(["sh", "-c", Probe], input, ct);
        return output is null ? [] : ParseProbe(output, hosts);
    }

    /// <summary><see cref="Probe"/>'s lines, by domain; a domain with no line wasn't asked (none).</summary>
    internal static IReadOnlyList<(string Host, int? Edge, int? Direct)> ParseProbe(string output, IReadOnlyList<string> hosts)
    {
        var said = new Dictionary<string, (int?, int?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|');
            if (parts.Length == 3) said[parts[0]] = (StatusOf(parts[1]), StatusOf(parts[2]));
        }
        return hosts.Select(h => said.TryGetValue(h, out var s) ? (h, s.Item1, s.Item2) : (h, (int?)null, (int?)null)).ToList();
    }

    /// <summary>The status of an HTTP status line ("HTTP/1.1 200 OK"), or null for anything else.</summary>
    internal static int? StatusOf(string line)
    {
        var parts = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.Ordinal) && parts[1].Length == 3
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status) && status is >= 100 and <= 599 ? status : null;
    }

    /// <summary>The domain's public address as a visitor gets it (https://host/, through Cloudflare): its status, or null for none.</summary>
    public virtual async Task<int?> PublicAsync(string host, CancellationToken ct)
    {
        if (http is null) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,*/*");
            using var response = await http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
