using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Analytics;

/// <summary>
/// Counts the edge's requests in memory, by app or site (its scope), and hands them to <see cref="AnalyticsStore"/> in
/// batches (<see cref="FlushAsync"/>, every few seconds): never on a request's way. Each line adds to its minute, hour and
/// day; a page view (<see cref="Traffic.IsPageView"/>, or one a page's script posted: <see cref="Traffic.PostedView"/>) adds to
/// the day's top lists too. A visitor is a hash of their address
/// and user agent with the day's salt (random, made for the day, dropped with it): one seen for the first time that day
/// counts once, in its hour and its day, and the address is never kept.
/// </summary>
public sealed class AnalyticsCounter(AnalyticsStore store, ILogger<AnalyticsCounter>? logger = null)
{
    /// <summary>The most visitors a scope's day remembers; past it, each page view's visitor counts as new.</summary>
    public const int MaxSeen = 200_000;

    /// <summary>The longest path kept in a top list; a longer one is cut there.</summary>
    public const int MaxKey = 300;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AnalyticsBatch _batch = new();
    private Dictionary<long, byte[]>? _salts;
    private readonly Dictionary<(string Scope, long Day), HashSet<long>> _seen = [];

    /// <summary>Counts one request for its scope ("a:12", "s:5"); <paramref name="stamp"/> is its line's place in the edge's output.</summary>
    public async Task AddAsync(EdgeLogLine line, string scope, DateTime stamp, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _salts ??= await store.SaltsAsync(ct);
            // A rolling release's version that answered: counted for the release, whatever else the line counts.
            Roll(line);
            var unix = AnalyticsStore.Unix(line.Time);
            var day = AnalyticsStore.DayOf(line.Time);
            var hour = unix - unix % 3600;
            // A view a page's script posted (a single-page app's navigation): a page view of the page it names, and nothing
            // else. It isn't one of the app's own requests: the edge answered it.
            var posted = Traffic.PostedView(line);
            var view = posted is not null || Traffic.IsPageView(line);
            var ms = (long)Math.Round(line.RequestMs);
            var bucket = Traffic.BucketOf(line.RequestMs);
            foreach (var (grain, t) in new[] { (AnalyticsStore.Minute, unix - unix % 60), (AnalyticsStore.Hour, hour), (AnalyticsStore.Day, day * 86400) })
            {
                var c = Row(scope, grain, t);
                if (view) c.Views++;
                if (posted is not null) continue;
                c.Requests++;
                switch (line.Status / 100)
                {
                    case 2: c.S2++; break;
                    case 3: c.S3++; break;
                    case 4: c.S4++; break;
                    case 5: c.S5++; break;
                }
                c.Bytes += line.Bytes;
                c.TimeMs += ms;
                c.Histogram[bucket]++;
            }
            if (posted is null && line.Status >= 500) Top(scope, day, "error", Key(line.Path)).Errors++;
            if (!view) return;
            var page = Top(scope, day, "page", Key(posted?.Path ?? line.Path));
            page.Views++;
            if (posted is null)
            {
                // Only the page's own requests are timed: a posted view took no time of the app's.
                page.Requests++;
                page.TimeMs += ms;
                page.Histogram[bucket]++;
            }
            if (Traffic.ReferrerHost(posted?.Referrer ?? line.Referrer, line.Host) is { } from) Top(scope, day, "referrer", Key(from)).Views++;
            var country = line.Country.Length == 2 && line.Country.All(char.IsAsciiLetterUpper) ? line.Country : "XX";
            var kinds = new[] { ("country", country), ("browser", Traffic.Browser(line.UserAgent)), ("os", Traffic.OperatingSystem(line.UserAgent)), ("device", Traffic.Device(line.UserAgent)) };
            foreach (var (kind, key) in kinds) Top(scope, day, kind, key).Views++;
            if (!await FirstSeenAsync(scope, day, line.Ip, line.UserAgent, ct)) return;
            Row(scope, AnalyticsStore.Hour, hour).Visitors++;
            Row(scope, AnalyticsStore.Day, day * 86400).Visitors++;
            foreach (var (kind, key) in kinds) Top(scope, day, kind, key).Visitors++;
        }
        finally
        {
            if (stamp > (_batch.Cursor ?? DateTime.MinValue)) _batch.Cursor = stamp;
            _gate.Release();
        }
    }

    /// <summary>
    /// Marks how far the edge's output was read, for a line that counts nothing for analytics (an app whose analytics are
    /// off, a gone app's): during a rolling release, its version's answer still counts for the release.
    /// </summary>
    public async Task PassAsync(DateTime stamp, EdgeLogLine line, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Roll(line);
            if (stamp > (_batch.Cursor ?? DateTime.MinValue)) _batch.Cursor = stamp;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Under the gate: the line's rolling release version ("n:57"), its request and, a 5xx, its error.
    private void Roll(EdgeLogLine line)
    {
        if (line.View is not null || EdgeLogLine.RolloutOf(line.Rollout) is not { } r) return;
        if (!_batch.Rollouts.TryGetValue((r.Deployment, r.New), out var tally)) _batch.Rollouts[(r.Deployment, r.New)] = tally = new RolloutTally();
        tally.Requests++;
        if (line.Status >= 500) tally.Errors++;
    }

    /// <summary>Marks how far the edge's output was read, for a line that counted nothing (another app's, a bad line).</summary>
    public async Task PassAsync(DateTime stamp, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (stamp > (_batch.Cursor ?? DateTime.MinValue)) _batch.Cursor = stamp;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes what was counted since the last flush. One that fails is kept and added to the next, so nothing is lost while
    /// the disk is busy a moment. Visitors of days before yesterday are forgotten in memory.
    /// </summary>
    public async Task FlushAsync(DateTime now, CancellationToken ct = default)
    {
        AnalyticsBatch batch;
        await _gate.WaitAsync(ct);
        try
        {
            batch = _batch;
            _batch = new AnalyticsBatch();
            var oldest = AnalyticsStore.DayOf(now) - 1;
            foreach (var key in _seen.Keys.Where(k => k.Day < oldest).ToList()) _seen.Remove(key);
            if (_salts is not null) foreach (var day in _salts.Keys.Where(d => d < oldest).ToList()) _salts.Remove(day);
        }
        finally
        {
            _gate.Release();
        }
        if (batch.Empty) return;
        try
        {
            await store.FlushAsync(batch, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Writing the edge's counts to {File} failed; they're tried again with the next", AnalyticsStore.FileName);
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                Merge(batch, _batch);
                _batch = batch;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // The newer batch's counts added to the one that failed, which goes again.
    private static void Merge(AnalyticsBatch into, AnalyticsBatch from)
    {
        foreach (var (key, c) in from.Traffic)
        {
            if (into.Traffic.TryGetValue(key, out var have)) have.Add(c);
            else into.Traffic[key] = c;
        }
        foreach (var (key, c) in from.Tops)
        {
            if (into.Tops.TryGetValue(key, out var have)) have.Add(c);
            else into.Tops[key] = c;
        }
        into.Seen.AddRange(from.Seen);
        foreach (var (day, salt) in from.Salts) into.Salts.TryAdd(day, salt);
        foreach (var (key, c) in from.Rollouts)
        {
            if (into.Rollouts.TryGetValue(key, out var have)) have.Add(c);
            else into.Rollouts[key] = c;
        }
        if (from.Cursor > (into.Cursor ?? DateTime.MinValue)) into.Cursor = from.Cursor;
    }

    /// <summary>
    /// The visitor's hash for the day: HMAC-SHA256 of their address and user agent, keyed with the day's salt, its first 8
    /// bytes. Without the salt (dropped once the day is over) nobody can tell whose it was.
    /// </summary>
    internal static long Hash(byte[] salt, string ip, string userAgent) =>
        BitConverter.ToInt64(HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(ip + "\n" + userAgent)), 0);

    private async Task<bool> FirstSeenAsync(string scope, long day, string ip, string userAgent, CancellationToken ct)
    {
        if (!_salts!.TryGetValue(day, out var salt))
        {
            salt = RandomNumberGenerator.GetBytes(32);
            _salts[day] = salt;
            _batch.Salts[day] = salt;
        }
        var hash = Hash(salt, ip, userAgent);
        if (!_seen.TryGetValue((scope, day), out var seen))
        {
            seen = await store.SeenAsync(day, scope, ct);
            _seen[(scope, day)] = seen;
        }
        if (seen.Count >= MaxSeen) return !seen.Contains(hash);
        if (!seen.Add(hash)) return false;
        _batch.Seen.Add((day, scope, hash));
        return true;
    }

    private TrafficCounts Row(string scope, int grain, long t)
    {
        if (!_batch.Traffic.TryGetValue((scope, grain, t), out var c)) _batch.Traffic[(scope, grain, t)] = c = new TrafficCounts();
        return c;
    }

    private TopCounts Top(string scope, long day, string kind, string key)
    {
        if (!_batch.Tops.TryGetValue((scope, day, kind, key), out var c)) _batch.Tops[(scope, day, kind, key)] = c = new TopCounts();
        return c;
    }

    private static string Key(string text) => text.Length == 0 ? "/" : text.Length > MaxKey ? text[..MaxKey] : text;
}
