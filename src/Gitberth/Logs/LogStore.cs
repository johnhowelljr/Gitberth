using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Gitberth.Logs;

/// <summary>
/// Every container's kept output, in a database of its own next to Gitberth's (/data/logs.db), like stats.db: raw SQLite
/// with a write-ahead log. Lines are kept by source (an app, or a container by name; see <see cref="LogSource"/>) with
/// Docker's time stamp, and found by words through an FTS5 index Gitberth keeps itself (contentless, so it holds no second
/// copy of the text). Trimmed oldest first, to a number of days and a size. One writer at a time; reads never wait for it.
/// </summary>
public sealed class LogStore
{
    public const string FileName = "logs.db";

    // How many lines one delete takes: small enough that the writer is never held up for long.
    private const int DeleteBatch = 5000;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _units = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _createGate = new(1, 1);
    private volatile bool _created;

    public LogStore(GitberthOptions options) : this(Path.Combine(options.DataDir, FileName))
    {
    }

    internal LogStore(string path)
    {
        FilePath = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    /// <summary>The database file (logs.db in Gitberth's data folder).</summary>
    public string FilePath { get; }

    /// <summary>Adds the lines, each under its source, and moves each container's cursor to its newest line.</summary>
    public async Task AddAsync(IReadOnlyList<PendingLine> lines, CancellationToken ct = default)
    {
        if (lines.Count == 0) return;
        await _gate.WaitAsync(ct);
        var made = new List<string>();
        try
        {
            await using var db = await OpenAsync(ct);
            await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync(ct);
            var units = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var key in lines.Select(l => l.Source.Key).Distinct(StringComparer.Ordinal))
                units[key] = await UnitAsync(db, transaction, key, made, ct);

            await using var insert = db.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO lines (unit, t, stream, text) VALUES ($unit, $t, $stream, $text) RETURNING id";
            var unit = insert.Parameters.Add("$unit", SqliteType.Integer);
            var t = insert.Parameters.Add("$t", SqliteType.Integer);
            var stream = insert.Parameters.Add("$stream", SqliteType.Integer);
            var text = insert.Parameters.Add("$text", SqliteType.Text);
            await using var index = db.CreateCommand();
            index.Transaction = transaction;
            index.CommandText = "INSERT INTO lines_fts (rowid, text) VALUES ($id, $text)";
            var id = index.Parameters.Add("$id", SqliteType.Integer);
            var indexed = index.Parameters.Add("$text", SqliteType.Text);
            var cursors = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                unit.Value = units[line.Source.Key];
                t.Value = line.Time.Ticks;
                stream.Value = (int)line.Stream;
                text.Value = line.Text;
                id.Value = (long)(await insert.ExecuteScalarAsync(ct))!;
                indexed.Value = line.Text;
                await index.ExecuteNonQueryAsync(ct);
                // A marker counts too: it's never later than the lines that come after it (a start, the lines it skipped).
                if (line.ContainerId.Length > 0)
                    cursors[line.ContainerId] = Math.Max(cursors.GetValueOrDefault(line.ContainerId), line.Time.Ticks);
            }

            await using var cursor = db.CreateCommand();
            cursor.Transaction = transaction;
            cursor.CommandText = "INSERT INTO cursors (container, t) VALUES ($c, $t) ON CONFLICT(container) DO UPDATE SET t = MAX(t, excluded.t)";
            var c = cursor.Parameters.Add("$c", SqliteType.Text);
            var ct2 = cursor.Parameters.Add("$t", SqliteType.Integer);
            foreach (var (container, ticks) in cursors)
            {
                c.Value = container;
                ct2.Value = ticks;
                await cursor.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
            made.Clear();
        }
        finally
        {
            // A batch that didn't commit took its new sources with it: their ids aren't kept.
            foreach (var key in made) _units.TryRemove(key, out _);
            _gate.Release();
        }
    }

    private async Task<long> UnitAsync(SqliteConnection db, SqliteTransaction transaction, string key, List<string> made, CancellationToken ct)
    {
        if (_units.TryGetValue(key, out var known)) return known;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT OR IGNORE INTO units (key) VALUES ($key); SELECT id FROM units WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        _units[key] = id;
        made.Add(key);
        return id;
    }

    /// <summary>The newest kept line's time of each container, by its ID: where following it starts again.</summary>
    public async Task<Dictionary<string, DateTime>> CursorsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        await using var db = await OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT container, t FROM cursors";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result[reader.GetString(0)] = new DateTime(reader.GetInt64(1), DateTimeKind.Utc);
        return result;
    }

    /// <summary>Forgets the cursors of containers that are gone (all but <paramref name="keep"/>).</summary>
    public async Task ForgetCursorsAsync(IReadOnlySet<string> keep, CancellationToken ct = default)
    {
        var gone = (await CursorsAsync(ct)).Keys.Where(id => !keep.Contains(id)).ToList();
        if (gone.Count == 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM cursors WHERE container = $c";
            var c = cmd.Parameters.Add("$c", SqliteType.Text);
            foreach (var id in gone)
            {
                c.Value = id;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A page of an app's History: the newest lines that match, older than <see cref="LogQuery.Before"/>, given oldest first.
    /// Markers show whatever stream is asked for (but have to match a search too).
    /// </summary>
    public async Task<LogPage> QueryAsync(LogQuery q, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var units = await UnitIdsAsync(db, q.Keys, ct);
        if (units.Count == 0) return LogPage.Empty;
        await using var cmd = Select(db, q, units, newestFirst: true);
        var limit = Math.Clamp(q.Limit, 1, 5000);
        cmd.CommandText += " LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit + 1);
        var lines = new List<HistoryLine>(Math.Min(limit + 1, 1024));
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) lines.Add(Read(reader));
        var more = lines.Count > limit;
        if (more) lines.RemoveAt(lines.Count - 1);
        var next = more && lines.Count > 0 ? new LogCursor(lines[^1].Time.Ticks, lines[^1].Id) : (LogCursor?)null;
        lines.Reverse();
        return new LogPage(lines, more, next);
    }

    /// <summary>Every line the query matches (its limit and page aside), oldest first, as text: the History's download.</summary>
    public async Task ExportAsync(LogQuery q, TextWriter writer, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var units = await UnitIdsAsync(db, q.Keys, ct);
        if (units.Count == 0) return;
        await using var cmd = Select(db, q with { Before = null }, units, newestFirst: false);
        cmd.CommandTimeout = 0;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var line = Read(reader);
            await writer.WriteAsync(line.Time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            await writer.WriteAsync(line.Stream switch { LogStreamKind.Stderr => " stderr ", LogStreamKind.Marker => " gitberth ", _ => " stdout " });
            await writer.WriteLineAsync(line.Text);
        }
    }

    private static SqliteCommand Select(SqliteConnection db, LogQuery q, IReadOnlyList<long> units, bool newestFirst)
    {
        var cmd = db.CreateCommand();
        var sql = new StringBuilder("SELECT l.id, l.t, l.stream, l.text FROM lines l WHERE ");
        if (units.Count == 1) sql.Append("l.unit = $u0");
        else sql.Append("l.unit IN (").Append(string.Join(", ", units.Select((_, i) => "$u" + i.ToString(CultureInfo.InvariantCulture)))).Append(')');
        for (var i = 0; i < units.Count; i++) cmd.Parameters.AddWithValue("$u" + i.ToString(CultureInfo.InvariantCulture), units[i]);
        if (LogSearch.Match(q.Search) is { } match)
        {
            sql.Append(" AND l.id IN (SELECT rowid FROM lines_fts WHERE lines_fts MATCH $match)");
            cmd.Parameters.AddWithValue("$match", match);
        }
        if (q.From is { } from)
        {
            sql.Append(" AND l.t >= $from");
            cmd.Parameters.AddWithValue("$from", from.ToUniversalTime().Ticks);
        }
        if (q.To is { } to)
        {
            sql.Append(" AND l.t < $to");
            cmd.Parameters.AddWithValue("$to", to.ToUniversalTime().Ticks);
        }
        if (q.Streams != LogStreams.All)
        {
            sql.Append(" AND l.stream IN (0, $stream)");
            cmd.Parameters.AddWithValue("$stream", q.Streams == LogStreams.Stderr ? (int)LogStreamKind.Stderr : (int)LogStreamKind.Stdout);
        }
        if (q.Before is { } before)
        {
            sql.Append(" AND (l.t < $bt OR (l.t = $bt AND l.id < $bid))");
            cmd.Parameters.AddWithValue("$bt", before.Ticks);
            cmd.Parameters.AddWithValue("$bid", before.Id);
        }
        sql.Append(newestFirst ? " ORDER BY l.t DESC, l.id DESC" : " ORDER BY l.t, l.id");
        cmd.CommandText = sql.ToString();
        return cmd;
    }

    private static HistoryLine Read(SqliteDataReader reader) =>
        new(reader.GetInt64(0), new DateTime(reader.GetInt64(1), DateTimeKind.Utc), (LogStreamKind)reader.GetInt32(2), reader.GetString(3));

    private async Task<List<long>> UnitIdsAsync(SqliteConnection db, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var ids = new List<long>();
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (_units.TryGetValue(key, out var known))
            {
                ids.Add(known);
                continue;
            }
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT id FROM units WHERE key = $key";
            cmd.Parameters.AddWithValue("$key", key);
            if (await cmd.ExecuteScalarAsync(ct) is long id)
            {
                _units[key] = id;
                ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>
    /// Trims the store, oldest lines first: those older than <paramref name="keepFrom"/>, then as many as it takes to bring
    /// what it uses to about 85% of <paramref name="maxBytes"/> when it's over. Free pages go back to the disk when many are.
    /// </summary>
    public async Task<TrimResult> TrimAsync(DateTime keepFrom, long maxBytes, CancellationToken ct = default)
    {
        long removed = 0;
        long cut;
        await using (var db = await OpenAsync(ct))
        {
            if (await RangeAsync(db, ct) is not { } range) return new TrimResult(0, await UsedBytesAsync(db, ct));
            cut = await FirstAtOrAfterAsync(db, range.Min, range.Max, keepFrom.ToUniversalTime().Ticks, ct);
        }
        removed += await DeleteBeforeAsync(cut, ct);

        await using (var db = await OpenAsync(ct))
        {
            var used = await UsedBytesAsync(db, ct);
            if (used > maxBytes && await RangeAsync(db, ct) is { } range)
            {
                var rows = range.Max - range.Min + 1;
                var perLine = Math.Max(1, used / Math.Max(1, rows));
                var drop = Math.Clamp((used - (long)(maxBytes * 0.85)) / perLine, 1, rows);
                cut = range.Min + drop;
            }
            else cut = 0;
        }
        if (cut > 0) removed += await DeleteBeforeAsync(cut, ct);

        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            if (removed > 0)
            {
                // The index's deleted rows go when its segments are merged: a little of it each trim.
                await using var merge = db.CreateCommand();
                merge.CommandText = "INSERT INTO lines_fts (lines_fts, rank) VALUES ('merge', 500)";
                await merge.ExecuteNonQueryAsync(ct);
            }
            // Free pages are used again for new lines; they go back to the disk only when they're a quarter of the file.
            if (await PragmaAsync(db, "freelist_count", ct) * 4 > await PragmaAsync(db, "page_count", ct))
            {
                await using var vacuum = db.CreateCommand();
                vacuum.CommandText = "PRAGMA incremental_vacuum";
                await vacuum.ExecuteNonQueryAsync(ct);
            }
            return new TrimResult(removed, await UsedBytesAsync(db, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    // Every line before the id, a batch at a time, each its own transaction so the writer waits a moment at most.
    private async Task<long> DeleteBeforeAsync(long cut, CancellationToken ct)
    {
        long removed = 0;
        while (true)
        {
            await _gate.WaitAsync(ct);
            try
            {
                await using var db = await OpenAsync(ct);
                await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync(ct);
                var ids = new List<long>(DeleteBatch);
                await using (var select = db.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = "SELECT id FROM lines WHERE id < $cut ORDER BY id LIMIT $n";
                    select.Parameters.AddWithValue("$cut", cut);
                    select.Parameters.AddWithValue("$n", DeleteBatch);
                    await using var reader = await select.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
                }
                if (ids.Count == 0) return removed;
                await using (var index = db.CreateCommand())
                {
                    index.Transaction = transaction;
                    index.CommandText = "DELETE FROM lines_fts WHERE rowid = $id";
                    var id = index.Parameters.Add("$id", SqliteType.Integer);
                    foreach (var each in ids)
                    {
                        id.Value = each;
                        await index.ExecuteNonQueryAsync(ct);
                    }
                }
                await using (var delete = db.CreateCommand())
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM lines WHERE id <= $last";
                    delete.Parameters.AddWithValue("$last", ids[^1]);
                    removed += await delete.ExecuteNonQueryAsync(ct);
                }
                await transaction.CommitAsync(ct);
                if (ids.Count < DeleteBatch) return removed;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // The first line, by id, stamped at or after the time: ids grow with time (lines are added as they come), so it's
    // found by halving.
    private static async Task<long> FirstAtOrAfterAsync(SqliteConnection db, long min, long max, long ticks, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, t FROM lines WHERE id >= $mid ORDER BY id LIMIT 1";
        var mid = cmd.Parameters.Add("$mid", SqliteType.Integer);
        long lo = min, hi = max + 1;
        while (lo < hi)
        {
            var m = lo + (hi - lo) / 2;
            mid.Value = m;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetInt64(1) >= ticks) hi = m;
            else lo = reader.GetInt64(0) + 1;
        }
        return lo;
    }

    private static async Task<(long Min, long Max)?> RangeAsync(SqliteConnection db, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT MIN(id), MAX(id) FROM lines";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0)) return null;
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<long> PragmaAsync(SqliteConnection db, string name, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA " + name;
        return await cmd.ExecuteScalarAsync(ct) is long n ? n : 0;
    }

    private static async Task<long> UsedBytesAsync(SqliteConnection db, CancellationToken ct) =>
        (await PragmaAsync(db, "page_count", ct) - await PragmaAsync(db, "freelist_count", ct)) * await PragmaAsync(db, "page_size", ct);

    /// <summary>What the store takes: the pages it uses, the file (and its write-ahead log), its oldest line, and about how many lines.</summary>
    public async Task<LogStoreSize> SizeAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var used = await UsedBytesAsync(db, ct);
        long file = 0;
        foreach (var suffix in new[] { "", "-wal" })
            if (new FileInfo(FilePath + suffix) is { Exists: true } f) file += f.Length;
        DateTime? oldest = null;
        long lines = 0;
        if (await RangeAsync(db, ct) is { } range)
        {
            lines = range.Max - range.Min + 1;
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT t FROM lines WHERE id = $min";
            cmd.Parameters.AddWithValue("$min", range.Min);
            if (await cmd.ExecuteScalarAsync(ct) is long t) oldest = new DateTime(t, DateTimeKind.Utc);
        }
        return new LogStoreSize(used, file, oldest, lines);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(ct);
        if (!_created)
        {
            await _createGate.WaitAsync(ct);
            try
            {
                if (!_created)
                {
                    await using var create = db.CreateCommand();
                    // auto_vacuum only takes on a new file: it's set before anything else is made in it.
                    create.CommandText = """
                        PRAGMA auto_vacuum = INCREMENTAL;
                        PRAGMA journal_mode = WAL;
                        CREATE TABLE IF NOT EXISTS units (id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE);
                        CREATE TABLE IF NOT EXISTS lines (id INTEGER PRIMARY KEY, unit INTEGER NOT NULL, t INTEGER NOT NULL,
                            stream INTEGER NOT NULL, text TEXT NOT NULL);
                        CREATE INDEX IF NOT EXISTS lines_by_unit ON lines (unit, t);
                        CREATE TABLE IF NOT EXISTS cursors (container TEXT PRIMARY KEY, t INTEGER NOT NULL) WITHOUT ROWID;
                        CREATE VIRTUAL TABLE IF NOT EXISTS lines_fts USING fts5(text, content='', contentless_delete=1);
                        """;
                    await create.ExecuteNonQueryAsync(ct);
                    _created = true;
                }
            }
            finally
            {
                _createGate.Release();
            }
        }
        await using var cmd = db.CreateCommand();
        // NORMAL is safe with a write-ahead log and skips a flush on every write; a crash loses at most the last lines.
        cmd.CommandText = "PRAGMA synchronous = NORMAL";
        await cmd.ExecuteNonQueryAsync(ct);
        return db;
    }
}
