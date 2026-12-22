using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Gitberth.Analytics;

/// <summary>A count of requests for one stretch of time (a minute, an hour or a day), or for a range added up.</summary>
public sealed class TrafficCounts
{
    public long Requests, Views, Visitors, S2, S3, S4, S5, Bytes, TimeMs;
    public long[] Histogram = new long[Traffic.BucketCount];

    public void Add(TrafficCounts other)
    {
        Requests += other.Requests;
        Views += other.Views;
        Visitors += other.Visitors;
        S2 += other.S2;
        S3 += other.S3;
        S4 += other.S4;
        S5 += other.S5;
        Bytes += other.Bytes;
        TimeMs += other.TimeMs;
        for (var i = 0; i < Histogram.Length; i++) Histogram[i] += other.Histogram[i];
    }
}

/// <summary>
/// One entry of a day's top list: a page, a referrer, a country… with what was counted of it. A page's response times are
/// a histogram too (<see cref="Traffic.Buckets"/>), for its 95th percentile; the other lists leave it empty.
/// </summary>
public sealed class TopCounts
{
    public long Views, Visitors, Requests, TimeMs, Errors;
    public long[] Histogram = new long[Traffic.BucketCount];

    public void Add(TopCounts other)
    {
        Views += other.Views;
        Visitors += other.Visitors;
        Requests += other.Requests;
        TimeMs += other.TimeMs;
        Errors += other.Errors;
        for (var i = 0; i < Histogram.Length; i++) Histogram[i] += other.Histogram[i];
    }
}

/// <summary>
/// How a deploy's first minutes went on its app's domains (<see cref="DeployErrorAlerts"/>): the requests and 5xx answers
/// in the minutes after it, and in the hour before; whether that was a jump (an alert); and whether its banner was put away.
/// </summary>
public sealed record DeployCheck(int DeploymentId, int AppId, DateTime At, bool Fired, long AfterRequests, long AfterErrors, long BeforeRequests, long BeforeErrors,
    bool Dismissed = false)
{
    /// <summary>The share of 5xx answers in the minutes after the deploy (0 to 1).</summary>
    public double AfterShare => AfterRequests == 0 ? 0 : (double)AfterErrors / AfterRequests;

    /// <summary>The share of 5xx answers in the hour before it (0 to 1).</summary>
    public double BeforeShare => BeforeRequests == 0 ? 0 : (double)BeforeErrors / BeforeRequests;
}

/// <summary>A rolling release's count for one version: its requests, and how many of them were server errors (5xx).</summary>
public sealed class RolloutTally
{
    public long Requests, Errors;

    public void Add(RolloutTally other)
    {
        Requests += other.Requests;
        Errors += other.Errors;
    }
}

/// <summary>What a flush writes: counts to add, visitors first seen, new salts, and how far the edge's output was read.</summary>
public sealed class AnalyticsBatch
{
    public Dictionary<(string Scope, int Grain, long T), TrafficCounts> Traffic { get; } = [];
    public Dictionary<(string Scope, long Day, string Kind, string Key), TopCounts> Tops { get; } = [];
    public List<(long Day, string Scope, long Hash)> Seen { get; } = [];
    public Dictionary<long, byte[]> Salts { get; } = [];

    /// <summary>The rolling releases' counts: each deploy's new version (true) and running one (false).</summary>
    public Dictionary<(int Deployment, bool New), RolloutTally> Rollouts { get; } = [];

    /// <summary>The stamp of the last line of the edge's output this batch counts: a restart reads on after it.</summary>
    public DateTime? Cursor { get; set; }

    public bool Empty => Traffic.Count == 0 && Tops.Count == 0 && Seen.Count == 0 && Salts.Count == 0 && Rollouts.Count == 0 && Cursor is null;
}

/// <summary>
/// The edge's counts on disk, in a database of their own next to Gitberth's (analytics.db, in backups): per app (scope
/// "a:12") and per site of files ("s:5"), counts a minute (kept 48 hours), an hour (90 days) and a day (400 days), each day's
/// top lists (pages, referrers, countries, browsers, operating systems, devices, errors), and the visitors seen today as
/// salted hashes with the day's random salt, both dropped once the day is over. No address is ever written here. It also
/// keeps how each deploy's first minutes went (<see cref="DeployCheck"/>), 90 days.
/// </summary>
public sealed class AnalyticsStore
{
    public const string FileName = "analytics.db";

    /// <summary>
    /// A copy of analytics.db made for a backup, without the day's salts and the visitors' hashes (seen): a backup, which
    /// may go off-site, never holds what could tell a visitor's hash back from a guessed address and browser (the security
    /// review of 2026-12-21). The copy is written over again (VACUUM), so nothing of them is left in its free pages. Its
    /// counts and lists stay; a Gitberth restored from it counts today's visitors again from the start of the restore.
    /// </summary>
    public static void ForBackup(string copy)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString());
        connection.Open();
        // Only the tables it has (a file a store never opened has none), so a backup never fails on it.
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('salts', 'seen')";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA secure_delete = ON;\n" + string.Concat(tables.Select(t => $"DELETE FROM {t};\n")) + "VACUUM;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Counts a minute, an hour, a day: the grain is the stretch's length in minutes.</summary>
    public const int Minute = 1, Hour = 60, Day = 1440;

    public static readonly TimeSpan MinutesKept = TimeSpan.FromHours(48), HoursKept = TimeSpan.FromDays(90), DaysKept = TimeSpan.FromDays(400);

    /// <summary>The most entries a day's top list takes while the day runs; more go to "Other".</summary>
    public const int LiveTop = 1000;

    /// <summary>The entries a day's top list keeps once the day is over; the rest are added up as "Other".</summary>
    public const int KeptTop = 200;

    /// <summary>The entry the rest of a top list is added up in.</summary>
    public const string Other = "Other";

    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _created;

    public AnalyticsStore(GitberthOptions options) : this(Path.Combine(options.DataDir, FileName))
    {
    }

    internal AnalyticsStore(string path) =>
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();

    private static readonly string HistColumns = string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => "h" + i.ToString(CultureInfo.InvariantCulture)));

    // The same columns added up, for a top list over several days.
    private static readonly string HistSums = string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => $"sum(h{i})"));

    /// <summary>Adds a batch's counts, in one transaction with how far the edge's output was read.</summary>
    public async Task FlushAsync(AnalyticsBatch batch, CancellationToken ct = default)
    {
        if (batch.Empty) return;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await db.BeginTransactionAsync(ct);
            if (batch.Traffic.Count > 0)
            {
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                var hist = Enumerable.Range(0, Traffic.BucketCount).Select(i => "$h" + i.ToString(CultureInfo.InvariantCulture)).ToList();
                cmd.CommandText = $"""
                    INSERT INTO traffic (scope, grain, t, requests, views, visitors, s2, s3, s4, s5, bytes, time_ms, {HistColumns})
                    VALUES ($scope, $grain, $t, $requests, $views, $visitors, $s2, $s3, $s4, $s5, $bytes, $time, {string.Join(", ", hist)})
                    ON CONFLICT (scope, grain, t) DO UPDATE SET requests = requests + excluded.requests, views = views + excluded.views,
                    visitors = visitors + excluded.visitors, s2 = s2 + excluded.s2, s3 = s3 + excluded.s3, s4 = s4 + excluded.s4,
                    s5 = s5 + excluded.s5, bytes = bytes + excluded.bytes, time_ms = time_ms + excluded.time_ms,
                    {string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => $"h{i} = h{i} + excluded.h{i}"))}
                    """;
                foreach (var ((scope, grain, t), c) in batch.Traffic)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$scope", scope);
                    cmd.Parameters.AddWithValue("$grain", grain);
                    cmd.Parameters.AddWithValue("$t", t);
                    cmd.Parameters.AddWithValue("$requests", c.Requests);
                    cmd.Parameters.AddWithValue("$views", c.Views);
                    cmd.Parameters.AddWithValue("$visitors", c.Visitors);
                    cmd.Parameters.AddWithValue("$s2", c.S2);
                    cmd.Parameters.AddWithValue("$s3", c.S3);
                    cmd.Parameters.AddWithValue("$s4", c.S4);
                    cmd.Parameters.AddWithValue("$s5", c.S5);
                    cmd.Parameters.AddWithValue("$bytes", c.Bytes);
                    cmd.Parameters.AddWithValue("$time", c.TimeMs);
                    for (var i = 0; i < Traffic.BucketCount; i++) cmd.Parameters.AddWithValue(hist[i], c.Histogram[i]);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            if (batch.Tops.Count > 0) await AddTopsAsync(db, tx, batch.Tops, ct);
            if (batch.Seen.Count > 0)
            {
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO seen (day, scope, hash) VALUES ($day, $scope, $hash)";
                foreach (var (day, scope, hash) in batch.Seen)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$day", day);
                    cmd.Parameters.AddWithValue("$scope", scope);
                    cmd.Parameters.AddWithValue("$hash", hash);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            foreach (var (day, salt) in batch.Salts)
            {
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO salts (day, salt) VALUES ($day, $salt)";
                cmd.Parameters.AddWithValue("$day", day);
                cmd.Parameters.AddWithValue("$salt", salt);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (batch.Rollouts.Count > 0)
            {
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO rollouts (deployment, version, requests, errors, t) VALUES ($deployment, $version, $requests, $errors, $t)
                    ON CONFLICT (deployment, version) DO UPDATE SET requests = requests + excluded.requests, errors = errors + excluded.errors, t = excluded.t
                    """;
                var t = Unix(DateTime.UtcNow);
                foreach (var ((deployment, isNew), c) in batch.Rollouts)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$deployment", deployment);
                    cmd.Parameters.AddWithValue("$version", isNew ? "n" : "o");
                    cmd.Parameters.AddWithValue("$requests", c.Requests);
                    cmd.Parameters.AddWithValue("$errors", c.Errors);
                    cmd.Parameters.AddWithValue("$t", t);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            if (batch.Cursor is { } cursor) await SetStateAsync(db, tx, "cursor", cursor.Ticks.ToString(CultureInfo.InvariantCulture), ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // A day's top list takes new entries until it has LiveTop of them; after that they're added up as "Other".
    private static async Task AddTopsAsync(SqliteConnection db, SqliteTransaction tx, Dictionary<(string Scope, long Day, string Kind, string Key), TopCounts> tops, CancellationToken ct)
    {
        foreach (var group in tops.GroupBy(t => (t.Key.Scope, t.Key.Day, t.Key.Kind)))
        {
            long count;
            await using (var c = db.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "SELECT count(*) FROM tops WHERE scope = $scope AND day = $day AND kind = $kind";
                c.Parameters.AddWithValue("$scope", group.Key.Scope);
                c.Parameters.AddWithValue("$day", group.Key.Day);
                c.Parameters.AddWithValue("$kind", group.Key.Kind);
                count = (long)(await c.ExecuteScalarAsync(ct) ?? 0L);
            }
            foreach (var entry in group)
            {
                var (scope, day, kind) = group.Key;
                var key = entry.Key.Key;
                if (await AddTopAsync(db, tx, scope, day, kind, key, entry.Value, insert: false, ct)) continue;
                if (count >= LiveTop)
                {
                    key = Other;
                    if (await AddTopAsync(db, tx, scope, day, kind, key, entry.Value, insert: false, ct)) continue;
                }
                await AddTopAsync(db, tx, scope, day, kind, key, entry.Value, insert: true, ct);
                count++;
            }
        }
    }

    private static async Task<bool> AddTopAsync(SqliteConnection db, SqliteTransaction tx, string scope, long day, string kind, string key, TopCounts c, bool insert, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var hist = Enumerable.Range(0, Traffic.BucketCount).Select(i => "$h" + i.ToString(CultureInfo.InvariantCulture)).ToList();
        cmd.CommandText = insert
            ? $"INSERT INTO tops (scope, day, kind, key, views, visitors, requests, time_ms, errors, {HistColumns}) VALUES ($scope, $day, $kind, $key, $views, $visitors, $requests, $time, $errors, {string.Join(", ", hist)})"
            : "UPDATE tops SET views = views + $views, visitors = visitors + $visitors, requests = requests + $requests, time_ms = time_ms + $time, errors = errors + $errors, "
              + string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => $"h{i} = h{i} + $h{i}"))
              + " WHERE scope = $scope AND day = $day AND kind = $kind AND key = $key";
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$day", day);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$views", c.Views);
        cmd.Parameters.AddWithValue("$visitors", c.Visitors);
        cmd.Parameters.AddWithValue("$requests", c.Requests);
        cmd.Parameters.AddWithValue("$time", c.TimeMs);
        cmd.Parameters.AddWithValue("$errors", c.Errors);
        for (var i = 0; i < Traffic.BucketCount; i++) cmd.Parameters.AddWithValue(hist[i], c.Histogram[i]);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>How far the edge's output was counted: the stamp of the last line, or null before the first.</summary>
    public async Task<DateTime?> CursorAsync(CancellationToken ct = default)
    {
        var text = await StateAsync("cursor", ct);
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }

    /// <summary>The salts of the days still kept (today's, and yesterday's until the cleanup drops it).</summary>
    public async Task<Dictionary<long, byte[]>> SaltsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<long, byte[]>();
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT day, salt FROM salts";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) result[reader.GetInt64(0)] = (byte[])reader[1];
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    /// <summary>The visitors (salted hashes) seen for a scope on a day, while that day is kept.</summary>
    public async Task<HashSet<long>> SeenAsync(long day, string scope, CancellationToken ct = default)
    {
        var result = new HashSet<long>();
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT hash FROM seen WHERE day = $day AND scope = $scope";
            cmd.Parameters.AddWithValue("$day", day);
            cmd.Parameters.AddWithValue("$scope", scope);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) result.Add(reader.GetInt64(0));
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    /// <summary>A scope's counts of one grain from <paramref name="from"/> (unix seconds, the stretch's start) on, oldest first.</summary>
    public async Task<List<(long T, TrafficCounts Counts)>> TrafficAsync(string scope, int grain, long from, CancellationToken ct = default)
    {
        var result = new List<(long, TrafficCounts)>();
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT t, requests, views, visitors, s2, s3, s4, s5, bytes, time_ms, {HistColumns} FROM traffic WHERE scope = $scope AND grain = $grain AND t >= $from ORDER BY t";
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$grain", grain);
            cmd.Parameters.AddWithValue("$from", from);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var c = new TrafficCounts
                {
                    Requests = reader.GetInt64(1), Views = reader.GetInt64(2), Visitors = reader.GetInt64(3), S2 = reader.GetInt64(4), S3 = reader.GetInt64(5),
                    S4 = reader.GetInt64(6), S5 = reader.GetInt64(7), Bytes = reader.GetInt64(8), TimeMs = reader.GetInt64(9),
                };
                for (var i = 0; i < Traffic.BucketCount; i++) c.Histogram[i] = reader.GetInt64(10 + i);
                result.Add((reader.GetInt64(0), c));
            }
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    /// <summary>A scope's top list of one kind over the days from <paramref name="fromDay"/> on (days since 1970), added up by entry.</summary>
    public async Task<Dictionary<string, TopCounts>> TopsAsync(string scope, string kind, long fromDay, CancellationToken ct = default)
    {
        var result = new Dictionary<string, TopCounts>(StringComparer.Ordinal);
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT key, sum(views), sum(visitors), sum(requests), sum(time_ms), sum(errors), {HistSums} FROM tops
                WHERE scope = $scope AND kind = $kind AND day >= $from GROUP BY key
                """;
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$from", fromDay);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var c = new TopCounts
                {
                    Views = reader.GetInt64(1), Visitors = reader.GetInt64(2), Requests = reader.GetInt64(3), TimeMs = reader.GetInt64(4), Errors = reader.GetInt64(5),
                };
                for (var i = 0; i < Traffic.BucketCount; i++) c.Histogram[i] = reader.GetInt64(6 + i);
                result[reader.GetString(0)] = c;
            }
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    /// <summary>
    /// The daily cleanup: counts past their time go (minutes after 48 hours, hours after 90 days, days and top lists after
    /// 400 days); the visitors' hashes and salts of the days before <paramref name="today"/> go; each finished day's top
    /// lists keep their first <see cref="KeptTop"/> entries and add the rest up as "Other"; and the counts of apps and sites
    /// that are gone go (<paramref name="live"/>: the scopes that are still there; null keeps every scope).
    /// </summary>
    public async Task CleanupAsync(DateTime now, IReadOnlyCollection<string>? live = null, CancellationToken ct = default)
    {
        var today = DayOf(now);
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await db.BeginTransactionAsync(ct);
            await using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM traffic WHERE grain = 1 AND t < $minutes;
                    DELETE FROM traffic WHERE grain = 60 AND t < $hours;
                    DELETE FROM traffic WHERE grain = 1440 AND t < $days;
                    DELETE FROM tops WHERE day < $topDays;
                    DELETE FROM seen WHERE day < $today;
                    DELETE FROM salts WHERE day < $today;
                    DELETE FROM deploy_checks WHERE at < $hours;
                    DELETE FROM rollouts WHERE t < $hours;
                    """;
                cmd.Parameters.AddWithValue("$minutes", Unix(now - MinutesKept));
                cmd.Parameters.AddWithValue("$hours", Unix(now - HoursKept));
                cmd.Parameters.AddWithValue("$days", Unix(now - DaysKept));
                cmd.Parameters.AddWithValue("$topDays", DayOf(now - DaysKept));
                cmd.Parameters.AddWithValue("$today", today);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (live is not null)
            {
                var scopes = new List<string>();
                await using (var cmd = db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT DISTINCT scope FROM traffic UNION SELECT DISTINCT scope FROM tops";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) scopes.Add(reader.GetString(0));
                }
                foreach (var gone in scopes.Where(s => !live.Contains(s)))
                {
                    await using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM traffic WHERE scope = $scope; DELETE FROM tops WHERE scope = $scope; DELETE FROM seen WHERE scope = $scope";
                    cmd.Parameters.AddWithValue("$scope", gone);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            await TrimTopsAsync(db, tx, today, ct);
            await SetStateAsync(db, tx, "cleaned", today.ToString(CultureInfo.InvariantCulture), ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Each finished day's lists longer than KeptTop: the rest added up as "Other".
    private static async Task TrimTopsAsync(SqliteConnection db, SqliteTransaction tx, long today, CancellationToken ct)
    {
        var groups = new List<(string Scope, long Day, string Kind)>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT scope, day, kind FROM tops WHERE day < $today AND key <> $other GROUP BY scope, day, kind HAVING count(*) > $kept";
            cmd.Parameters.AddWithValue("$today", today);
            cmd.Parameters.AddWithValue("$other", Other);
            cmd.Parameters.AddWithValue("$kept", KeptTop);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) groups.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }
        foreach (var (scope, day, kind) in groups)
        {
            var rest = new List<(string Key, TopCounts Counts)>();
            await using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    SELECT key, views, visitors, requests, time_ms, errors, {HistColumns} FROM tops WHERE scope = $scope AND day = $day AND kind = $kind AND key <> $other
                    ORDER BY views + visitors + requests + errors DESC, key LIMIT -1 OFFSET $kept
                    """;
                cmd.Parameters.AddWithValue("$scope", scope);
                cmd.Parameters.AddWithValue("$day", day);
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$other", Other);
                cmd.Parameters.AddWithValue("$kept", KeptTop);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var c = new TopCounts { Views = reader.GetInt64(1), Visitors = reader.GetInt64(2), Requests = reader.GetInt64(3), TimeMs = reader.GetInt64(4), Errors = reader.GetInt64(5) };
                    for (var i = 0; i < Traffic.BucketCount; i++) c.Histogram[i] = reader.GetInt64(6 + i);
                    rest.Add((reader.GetString(0), c));
                }
            }
            var sum = new TopCounts();
            foreach (var (key, counts) in rest)
            {
                sum.Add(counts);
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM tops WHERE scope = $scope AND day = $day AND kind = $kind AND key = $key";
                cmd.Parameters.AddWithValue("$scope", scope);
                cmd.Parameters.AddWithValue("$day", day);
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$key", key);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (!await AddTopAsync(db, tx, scope, day, kind, Other, sum, insert: false, ct)) await AddTopAsync(db, tx, scope, day, kind, Other, sum, insert: true, ct);
        }
    }

    // A top list kept before pages had their histogram (the first builds of this version): its columns are added.
    private static async Task AddTopHistogramAsync(SqliteConnection db, CancellationToken ct)
    {
        var have = new HashSet<string>(StringComparer.Ordinal);
        await using (var info = db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(tops)";
            await using var reader = await info.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) have.Add(reader.GetString(1));
        }
        foreach (var column in Enumerable.Range(0, Traffic.BucketCount).Select(i => "h" + i.ToString(CultureInfo.InvariantCulture)).Where(c => !have.Contains(c)))
        {
            await using var add = db.CreateCommand();
            add.CommandText = $"ALTER TABLE tops ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0";
            await add.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>A scope's counts of one grain added up over [<paramref name="from"/>, <paramref name="to"/>) (unix seconds, the stretches' starts).</summary>
    public async Task<TrafficCounts> SumAsync(string scope, int grain, long from, long to, CancellationToken ct = default)
    {
        var sum = new TrafficCounts();
        foreach (var (t, counts) in await TrafficAsync(scope, grain, from, ct))
            if (t < to) sum.Add(counts);
        return sum;
    }

    /// <summary>The deploys that were checked already, of those asked about.</summary>
    public async Task<HashSet<int>> CheckedAsync(IReadOnlyCollection<int> deployments, CancellationToken ct = default)
    {
        var result = new HashSet<int>();
        if (deployments.Count == 0) return result;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT deployment FROM deploy_checks WHERE deployment IN ({string.Join(", ", deployments.Select(d => d.ToString(CultureInfo.InvariantCulture)))})";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) result.Add(reader.GetInt32(0));
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    /// <summary>Records how a deploy's first minutes went. False when it was recorded already (it's judged once).</summary>
    public async Task<bool> RecordCheckAsync(DeployCheck check, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO deploy_checks (deployment, app, at, fired, after_requests, after_errors, before_requests, before_errors, dismissed)
                VALUES ($deployment, $app, $at, $fired, $ar, $ae, $br, $be, $dismissed)
                """;
            cmd.Parameters.AddWithValue("$deployment", check.DeploymentId);
            cmd.Parameters.AddWithValue("$app", check.AppId);
            cmd.Parameters.AddWithValue("$at", Unix(check.At));
            cmd.Parameters.AddWithValue("$fired", check.Fired ? 1 : 0);
            cmd.Parameters.AddWithValue("$ar", check.AfterRequests);
            cmd.Parameters.AddWithValue("$ae", check.AfterErrors);
            cmd.Parameters.AddWithValue("$br", check.BeforeRequests);
            cmd.Parameters.AddWithValue("$be", check.BeforeErrors);
            cmd.Parameters.AddWithValue("$dismissed", check.Dismissed ? 1 : 0);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The app's newest deploy whose errors jumped and whose banner wasn't put away; null when there's none.</summary>
    public async Task<DeployCheck?> AlertAsync(int appId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT deployment, app, at, after_requests, after_errors, before_requests, before_errors FROM deploy_checks
                WHERE app = $app AND fired = 1 AND dismissed = 0 ORDER BY deployment DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$app", appId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new DeployCheck(reader.GetInt32(0), reader.GetInt32(1), DateTime.UnixEpoch.AddSeconds(reader.GetInt64(2)), true, reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetInt64(6))
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts a deploy's alert banner away (Dismiss on the app's page).</summary>
    public async Task DismissAsync(int deploymentId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE deploy_checks SET dismissed = 1 WHERE deployment = $deployment";
            cmd.Parameters.AddWithValue("$deployment", deploymentId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A rolling release's counts so far, both versions (each written every few seconds as the edge's lines are counted).</summary>
    public async Task<Deploy.RolloutCounts> RolloutAsync(int deploymentId, CancellationToken ct = default)
    {
        long newRequests = 0, newErrors = 0, oldRequests = 0, oldErrors = 0;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT version, requests, errors FROM rollouts WHERE deployment = $deployment";
            cmd.Parameters.AddWithValue("$deployment", deploymentId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) == "n") (newRequests, newErrors) = (reader.GetInt64(1), reader.GetInt64(2));
                else (oldRequests, oldErrors) = (reader.GetInt64(1), reader.GetInt64(2));
            }
        }
        finally
        {
            _gate.Release();
        }
        return new Deploy.RolloutCounts(newRequests, newErrors, oldRequests, oldErrors);
    }

    /// <summary>The day the cleanup last ran (days since 1970), or null before the first.</summary>
    public async Task<long?> CleanedAsync(CancellationToken ct = default) =>
        long.TryParse(await StateAsync("cleaned", ct), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var day) ? day : null;

    /// <summary>A time's unix seconds.</summary>
    public static long Unix(DateTime time) => (long)Math.Floor((time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds);

    /// <summary>A time's day (UTC), as days since 1970.</summary>
    public static long DayOf(DateTime time) => (long)Math.Floor((time.ToUniversalTime() - DateTime.UnixEpoch).TotalDays);

    private async Task<string?> StateAsync(string key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT value FROM state WHERE key = $key";
            cmd.Parameters.AddWithValue("$key", key);
            return await cmd.ExecuteScalarAsync(ct) as string;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task SetStateAsync(SqliteConnection db, SqliteTransaction tx, string key, string value, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO state (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        // NORMAL is safe with a write-ahead log and skips a disk flush on every write; a crash loses at most the last batch.
        cmd.CommandText = _created ? "PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 10000" : $"""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 10000;
            CREATE TABLE IF NOT EXISTS traffic (
                scope TEXT NOT NULL, grain INTEGER NOT NULL, t INTEGER NOT NULL,
                requests INTEGER NOT NULL DEFAULT 0, views INTEGER NOT NULL DEFAULT 0, visitors INTEGER NOT NULL DEFAULT 0,
                s2 INTEGER NOT NULL DEFAULT 0, s3 INTEGER NOT NULL DEFAULT 0, s4 INTEGER NOT NULL DEFAULT 0, s5 INTEGER NOT NULL DEFAULT 0,
                bytes INTEGER NOT NULL DEFAULT 0, time_ms INTEGER NOT NULL DEFAULT 0,
                {string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => $"h{i} INTEGER NOT NULL DEFAULT 0"))},
                PRIMARY KEY (scope, grain, t)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS tops (
                scope TEXT NOT NULL, day INTEGER NOT NULL, kind TEXT NOT NULL, key TEXT NOT NULL,
                views INTEGER NOT NULL DEFAULT 0, visitors INTEGER NOT NULL DEFAULT 0, requests INTEGER NOT NULL DEFAULT 0,
                time_ms INTEGER NOT NULL DEFAULT 0, errors INTEGER NOT NULL DEFAULT 0,
                {string.Join(", ", Enumerable.Range(0, Traffic.BucketCount).Select(i => $"h{i} INTEGER NOT NULL DEFAULT 0"))},
                PRIMARY KEY (scope, day, kind, key)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS seen (day INTEGER NOT NULL, scope TEXT NOT NULL, hash INTEGER NOT NULL, PRIMARY KEY (day, scope, hash)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS salts (day INTEGER PRIMARY KEY, salt BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS deploy_checks (
                deployment INTEGER PRIMARY KEY, app INTEGER NOT NULL, at INTEGER NOT NULL, fired INTEGER NOT NULL,
                after_requests INTEGER NOT NULL, after_errors INTEGER NOT NULL, before_requests INTEGER NOT NULL, before_errors INTEGER NOT NULL,
                dismissed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS rollouts (
                deployment INTEGER NOT NULL, version TEXT NOT NULL, requests INTEGER NOT NULL DEFAULT 0, errors INTEGER NOT NULL DEFAULT 0,
                t INTEGER NOT NULL, PRIMARY KEY (deployment, version)) WITHOUT ROWID;
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        if (!_created) await AddTopHistogramAsync(db, ct);
        _created = true;
        return db;
    }
}
