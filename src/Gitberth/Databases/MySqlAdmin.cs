using System.Globalization;
using System.IO.Pipelines;
using Gitberth.Data;
using Gitberth.Docker;

namespace Gitberth.Databases;

/// <summary>The MySQL or MariaDB server Import data copies from, read from its mysql:// connection string: memory only, never its user or password in its text form.</summary>
/// <param name="Tls">Whether the connection is encrypted: on unless the connection string turned it off (ssl-mode=DISABLED, sslmode=disable, ssl=false).</param>
public sealed record MySqlSource(string Host, int Port, string User, string Password, string Database, bool Tls)
{
    /// <summary>db.example.com:3306/shop: never the user or the password.</summary>
    public override string ToString() => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}/{Database}";
}

/// <summary>
/// Gitberth's work on a MySQL or MariaDB server, inside the server's own container (the client, the dump tool and the admin
/// tool through docker exec): the SQL on the client's standard input, a password only through its environment (MYSQL_PWD).
/// Root signs in only to make and drop databases and users and to read their names and sizes: whatever reads or writes an
/// app's own database (a count, a dump, a load, a copy) signs in as that database's own user, so nothing in it ever runs
/// with more than that user's rights. A dump loaded into an app's database goes through <see cref="MySqlDumpFilter"/> and
/// the client's binary mode, so no client command in it runs.
/// </summary>
/// <param name="streams">The engine's exec that streams (Docker's API), for a dump or a load: the docker CLI's exec carries text only.</param>
internal sealed class MySqlAdmin(IDockerCli docker, Func<Backup.IBackupEngine>? streams = null)
{
    /// <summary>The client's environment: the password in MYSQL_PWD when there's one.</summary>
    internal static Dictionary<string, string> Env(string? password)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(password)) env[MySqlSql.PasswordVariable] = password;
        return env;
    }

    /// <summary>An app's user's environment: its name, its database and its password.</summary>
    internal static Dictionary<string, string> UserEnv(string database, string user, string? password)
    {
        var env = Env(password);
        env["DB_USER"] = user;
        env["DB_NAME"] = database;
        return env;
    }

    private Task<ProcessResult> RootAsync(MySqlLogin login, string sql, CancellationToken ct) =>
        docker.ExecAsync(login.Container, MySqlSql.AsRoot(login.Kind), sql, Env(login.Password), ct, maxCapture: 256 * 1024);

    private Backup.IBackupEngine Engine => streams?.Invoke() ?? throw new InvalidOperationException("Gitberth can't stream a dump in or out of a container here.");

    /// <summary>Every database and user name on the server.</summary>
    /// <exception cref="InvalidOperationException">The client failed: its first line says why.</exception>
    public async Task<HashSet<string>> NamesAsync(MySqlLogin login, CancellationToken ct)
    {
        var r = await RootAsync(login, MySqlSql.Names, ct);
        if (!r.Ok) throw new InvalidOperationException($"Gitberth couldn't read the names on {login.Container}: {FirstLine(r.ErrorText) ?? "the client failed"}.");
        var (databases, users) = MySqlSql.ParseNames(r.StdOut);
        databases.UnionWith(users);
        return databases;
    }

    /// <summary>The database and its user, with every right on it and none beyond. Null when they're made, else why not (and nothing is left of them).</summary>
    public async Task<string?> CreateAsync(MySqlLogin login, string database, string user, string password, CancellationToken ct)
    {
        var r = await RootAsync(login, MySqlSql.Create(database, user, password), ct);
        if (r.Ok) return null;
        // What the script made before the statement that failed goes again; the one that failed made nothing, so a database
        // or user someone else made meanwhile by that name is never touched.
        var failed = MySqlSql.FailedLine(r.StdErr);
        if (failed == 3) await RootAsync(login, MySqlSql.Drop(database, user), CancellationToken.None);
        else if (failed == 2) await RootAsync(login, MySqlSql.Drop(database, null), CancellationToken.None);
        return $"{login.Container} refused the database {database}: {FirstLine(r.ErrorText) ?? "the client failed"}.";
    }

    /// <summary>
    /// The grants of these databases' users made ones on their own database's name alone (<see cref="MySqlSql.Escape"/>): a
    /// grant that names the database as a pattern (`api_2`.*, which reaches apiv2 too) is replaced, read from the server
    /// first, so a user whose grant is right already is left as it is. The databases whose users were changed (none when
    /// none needed it), or why it couldn't be done.
    /// </summary>
    public async Task<(IReadOnlyList<string> Changed, string? Error)> EscapeGrantsAsync(MySqlLogin login, IReadOnlyList<(string Database, string User)> databases, CancellationToken ct)
    {
        if (databases.Count == 0) return ([], null);
        var read = await RootAsync(login, MySqlSql.DatabaseGrants(databases.Select(d => d.User).Distinct(StringComparer.Ordinal)), ct);
        if (!read.Ok) return ([], FirstLine(read.ErrorText) ?? "the client failed");
        var granted = MySqlSql.ParseDatabaseGrants(read.StdOut);
        var sql = new System.Text.StringBuilder();
        var changed = new List<string>();
        foreach (var (database, user) in databases)
        {
            var statements = MySqlSql.Escape(database, user, granted.Where(g => g.User == user).Select(g => g.Database));
            if (statements.Length == 0) continue;
            sql.Append(statements);
            changed.Add(database);
        }
        if (sql.Length == 0) return ([], null);
        var run = await RootAsync(login, sql.ToString(), ct);
        return run.Ok ? (changed, null) : ([], FirstLine(run.ErrorText) ?? "the client failed");
    }

    /// <summary>The database and its user, the user's sessions ended first. Null when they're gone, else why not.</summary>
    public async Task<string?> DropAsync(MySqlLogin login, string database, string? user, CancellationToken ct)
    {
        if (user is not null)
        {
            var sessions = await RootAsync(login, MySqlSql.Sessions(user), ct);
            if (sessions.Ok && MySqlSql.Kill(sessions.StdOut) is { Length: > 0 } kill)
                await docker.ExecAsync(login.Container, MySqlSql.AsRootEach(login.Kind), kill, Env(login.Password), ct, maxCapture: 16 * 1024);
        }
        var r = await RootAsync(login, MySqlSql.Drop(database, user), ct);
        return r.Ok ? null : $"{login.Container} didn't drop {database}: {FirstLine(r.ErrorText) ?? "the client failed"}.";
    }

    /// <summary>Each database's size in bytes; the ones the server doesn't have are left out.</summary>
    public async Task<Dictionary<string, long>> SizesAsync(MySqlLogin login, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        if (databases.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var r = await RootAsync(login, MySqlSql.Sizes(login.Kind, databases), ct);
        return r.Ok ? MySqlSql.ParseSizes(r.StdOut) : new Dictionary<string, long>(StringComparer.Ordinal);
    }

    /// <summary>How many tables and views the database holds, asked inside it as its own user; else why it couldn't be read.</summary>
    public async Task<(long? Count, string? Error)> TablesAsync(MySqlLogin login, string database, string user, string? password, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, MySqlSql.AsUser(login.Kind), MySqlSql.Tables, UserEnv(database, user, password), ct, maxCapture: 16 * 1024);
        if (!r.Ok) return (null, FirstLine(r.ErrorText) ?? "the client failed");
        return MySqlSql.ParseNumber(r.StdOut) is long count ? (count, null) : (null, "it didn't say how many tables it has");
    }

    /// <summary>The database made again, empty, as root (its user's rights stay: they're by its name). Null when done, else why not.</summary>
    public async Task<string?> RemakeAsync(MySqlLogin login, string database, string? user)
    {
        if (user is not null)
        {
            var sessions = await RootAsync(login, MySqlSql.Sessions(user), CancellationToken.None);
            if (sessions.Ok && MySqlSql.Kill(sessions.StdOut) is { Length: > 0 } kill)
                await docker.ExecAsync(login.Container, MySqlSql.AsRootEach(login.Kind), kill, Env(login.Password), CancellationToken.None, maxCapture: 16 * 1024);
        }
        var r = await RootAsync(login, MySqlSql.Remake(database), CancellationToken.None);
        return r.Ok ? null : FirstLine(r.ErrorText) ?? "the client failed";
    }

    /// <summary>
    /// What the database holds now, kept as its dump tool writes it (SQL), dumped as its own user and streamed out of the
    /// server's container: written beside <paramref name="file"/> first, given that name once the dump is done, never over a
    /// file that's there (then -2, -3…). (Where it's kept, null), else (null, why not).
    /// </summary>
    public async Task<(string? Kept, string? Error)> KeepAsync(MySqlLogin login, string database, string user, string? password, string file, CancellationToken ct)
    {
        var partial = file + ".partial";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Backup.ExecResult r;
            await using (var to = File.Create(partial))
                r = await Engine.ExecAsync(login.Container, MySqlSql.Dump(login.Kind), UserEnv(database, user, password), null, to, ct);
            if (!r.Ok) return (null, $"{MySqlSql.DumpTool(login.Kind)} failed: {MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
            if (new FileInfo(partial).Length == 0) return (null, $"{MySqlSql.DumpTool(login.Kind)} wrote nothing");
            for (var n = 1; ; n++)
            {
                var kept = n == 1 ? file : Path.Combine(Path.GetDirectoryName(file)!, $"{Path.GetFileNameWithoutExtension(file)}-{n.ToString(CultureInfo.InvariantCulture)}{Path.GetExtension(file)}");
                if (File.Exists(kept)) continue;
                try
                {
                    File.Move(partial, kept, overwrite: false);
                    return (kept, null);
                }
                catch (IOException) when (File.Exists(kept))
                {
                    // Taken meanwhile: the next name.
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.Message.TrimEnd('.'));
        }
        finally
        {
            try
            {
                File.Delete(partial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left beside the kept ones.
            }
        }
    }

    /// <summary>
    /// One database's data into another on the same server, each signed in as its own user (never root): the dump of
    /// <paramref name="from"/> as its user, through <see cref="MySqlDumpFilter"/> (its DEFINER clauses out, so what it made is
    /// the new user's), loaded as <paramref name="to"/>'s user. What the load went on past is a warning; the dump stopping, or
    /// the load unable to sign in, is an error.
    /// </summary>
    public Task<CopyResult> CopyAsync(MySqlLogin login, (string Database, string User, string Password) from, (string Database, string User, string Password) to,
        CancellationToken ct) =>
        PipeAsync(login, MySqlSql.Dump(login.Kind), UserEnv(from.Database, from.User, from.Password), to, oneDatabase: false, null, ct);

    /// <summary>
    /// Import data's source asked its version from inside the server's container (its parts in the exec's environment only);
    /// else why it couldn't be asked, the password masked should it be in it.
    /// </summary>
    public async Task<(string? Version, string? Error)> SourceVersionAsync(MySqlLogin login, MySqlSource source, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, MySqlSql.SourceProbe(login.Kind, source.Tls), null, SourceEnv(source), ct, maxCapture: 16 * 1024);
        if (!r.Ok) return (null, Scrub(FirstLine(r.ErrorText) ?? $"the client failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})", source));
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { Length: > 0 } version
            ? (version, null) : (null, "it didn't say its version");
    }

    /// <summary>
    /// The import's source copied into the database: the dump tool reads the source from inside the server's container (its
    /// parts for it alone, through the exec's environment), the dump goes through <see cref="MySqlDumpFilter"/>, and the
    /// client loads it signed in as the database's own user. A source that won't list its routines and events (PlanetScale's,
    /// say) is read again without them, and that's said.
    /// </summary>
    public async Task<CopyResult> ImportAsync(MySqlLogin login, MySqlSource source, string database, string user, string? password, CancellationToken ct)
    {
        var to = (database, user, password ?? "");
        var result = await PipeAsync(login, MySqlSql.SourceDump(login.Kind, source.Tls), SourceEnv(source), to, oneDatabase: true, source, ct);
        if (result.Ok || result.Error is not { } error || !RoutinesRefused(error)) return result;
        // Nothing went in before the dump stopped at its routines (they're read before any table): read again without them.
        var again = await PipeAsync(login, MySqlSql.SourceDump(login.Kind, source.Tls, routines: false), SourceEnv(source), to, oneDatabase: true, source, ct);
        return again.Ok ? again with { Warnings = [.. again.Warnings, "its routines and events weren't copied: the source wouldn't list them"] } : again;
    }

    private static bool RoutinesRefused(string error) =>
        error.Contains("FUNCTION STATUS", StringComparison.OrdinalIgnoreCase) || error.Contains("PROCEDURE STATUS", StringComparison.OrdinalIgnoreCase)
        || error.Contains("SHOW EVENTS", StringComparison.OrdinalIgnoreCase) || error.Contains("information_schema.EVENTS", StringComparison.OrdinalIgnoreCase)
        || error.Contains("mysql.proc", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> SourceEnv(MySqlSource source) => new(StringComparer.Ordinal)
    {
        ["SOURCE_HOST"] = source.Host, ["SOURCE_PORT"] = source.Port.ToString(CultureInfo.InvariantCulture), ["SOURCE_USER"] = source.User,
        ["SOURCE_DATABASE"] = source.Database, [MySqlSql.PasswordVariable] = source.Password,
    };

    // A dump made in the server's container streamed through the filter into the client signed in as the target's user.
    private async Task<CopyResult> PipeAsync(MySqlLogin login, IReadOnlyList<string> dump, IReadOnlyDictionary<string, string> dumpEnv,
        (string Database, string User, string Password) to, bool oneDatabase, MySqlSource? source, CancellationToken ct)
    {
        var engine = Engine;
        var pipe = new Pipe();
        var dumping = Task.Run(async () =>
        {
            try
            {
                await using var output = pipe.Writer.AsStream();
                return await engine.ExecAsync(login.Container, dump, dumpEnv, null, output, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await pipe.Writer.CompleteAsync(ex);
                return new Backup.ExecResult(1, ex.Message);
            }
        }, CancellationToken.None);
        var filter = new MySqlDumpFilter(pipe.Reader.AsStream()) { OneDatabase = oneDatabase };
        Backup.ExecResult loaded;
        string? stopped = null;
        try
        {
            loaded = await engine.ExecAsync(login.Container, MySqlSql.Load(login.Kind), UserEnv(to.Database, to.User, to.Password), filter, Stream.Null, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex.InnerException is InvalidDataException)
        {
            stopped = (ex as InvalidDataException ?? (InvalidDataException)ex.InnerException!).Message;
            loaded = new Backup.ExecResult(1, "");
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
        }
        var dumped = await dumping;
        string Clean(string text) => source is null ? text : Scrub(text, source);
        if (stopped is not null) return new CopyResult(false, [], stopped);
        var dumpErrors = MySqlSql.Errors(dumped.StdErr);
        if (!dumped.Ok && loaded.Ok || !dumped.Ok && !MySqlSql.Fatal(loaded.StdErr))
            return new CopyResult(false, [], $"{MySqlSql.DumpTool(login.Kind)} stopped: {Clean(dumpErrors.FirstOrDefault() ?? FirstLine(dumped.StdErr) ?? $"exit code {dumped.ExitCode.ToString(CultureInfo.InvariantCulture)}")}");
        if (MySqlSql.Fatal(loaded.StdErr))
            return new CopyResult(false, [], Clean(MySqlSql.Errors(loaded.StdErr).FirstOrDefault() ?? "the client couldn't sign in"));
        var warnings = MySqlSql.Errors(loaded.StdErr).Select(Clean).Take(5).ToList();
        if (filter.Said() is { } said) warnings.Insert(0, said.TrimEnd('.'));
        return new CopyResult(true, warnings, null);
    }

    /// <summary>
    /// An uploaded dump (plain SQL, or gzipped and unpacked as it goes) loaded into the database as its own user, through
    /// <see cref="MySqlDumpFilter"/> (one database made with --databases goes into the app's; more than one is refused) and
    /// the client's binary mode. What the client went on past is a warning; a file that couldn't be read whole is an error.
    /// </summary>
    public async Task<CopyResult> LoadDumpAsync(MySqlLogin login, string database, string user, string password, DumpFormat format, Stream dump, CancellationToken ct)
    {
        uint? packedSize = null;
        if (format == DumpFormat.GzipSql && dump.CanSeek && dump.Length >= 18)
        {
            var trailer = new byte[4];
            dump.Seek(-4, SeekOrigin.End);
            await dump.ReadExactlyAsync(trailer, ct);
            dump.Seek(0, SeekOrigin.Begin);
            packedSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        }
        await using var input = new DumpFiles.Watched(format == DumpFormat.GzipSql ? new System.IO.Compression.GZipStream(dump, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true) : dump);
        await using var filter = new MySqlDumpFilter(input) { OneDatabase = true };
        Backup.ExecResult r;
        try
        {
            r = await Engine.ExecAsync(login.Container, MySqlSql.Load(login.Kind), UserEnv(database, user, password), filter, Stream.Null, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex.InnerException is InvalidDataException)
        {
            var why = (ex as InvalidDataException ?? (InvalidDataException)ex.InnerException!).Message;
            return new CopyResult(false, [], input.Failed is not null ? $"the file isn't a whole gzip file ({input.Failed.Message.TrimEnd('.')}): part of it may have gone in" : why);
        }
        if (input.Failed is { } unread)
            return new CopyResult(false, [], format == DumpFormat.GzipSql && unread is InvalidDataException
                ? $"the file isn't a whole gzip file ({unread.Message.TrimEnd('.')}): part of it may have gone in"
                : $"the file couldn't be read to its end ({unread.Message.TrimEnd('.')}): part of it may have gone in");
        if (format == DumpFormat.GzipSql && (packedSize is null || (uint)(input.Count & 0xFFFFFFFF) != packedSize))
            return new CopyResult(false, [], "the file isn't a whole gzip file (it ends before its own end): part of it may have gone in");
        if (MySqlSql.Fatal(r.StdErr)) return new CopyResult(false, [], MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? "the client couldn't sign in");
        var warnings = MySqlSql.Errors(r.StdErr).Take(5).ToList();
        if (filter.Said() is { } said) warnings.Insert(0, said.TrimEnd('.'));
        return new CopyResult(true, warnings, null);
    }

    /// <summary>The text with the source's password masked wherever it's in it, and with <paramref name="user"/> its user too.</summary>
    internal static string Scrub(string text, MySqlSource source, bool user = false)
    {
        if (source.Password.Length >= 4) text = text.Replace(source.Password, Security.Masking.Mask, StringComparison.Ordinal);
        if (user && source.User.Length > 0) text = text.Replace($"'{source.User}'", $"'{Security.Masking.Mask}'", StringComparison.Ordinal);
        return text;
    }

    /// <summary>The first line of what the client said, without its "ERROR 1045 (28000):" or tool's name in front.</summary>
    internal static string? FirstLine(string? text)
    {
        var line = text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => !l.Contains("[Warning]", StringComparison.Ordinal) && !l.StartsWith("WARNING:", StringComparison.Ordinal));
        return line is null ? null : MySqlSql.Said(line);
    }
}
