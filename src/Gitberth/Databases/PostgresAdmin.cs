using System.Globalization;
using Gitberth.Docker;

namespace Gitberth.Databases;

/// <summary>What a copy of production's data into a preview's database came to.</summary>
/// <param name="Ok">The data was copied, maybe with some objects left out (<paramref name="Warnings"/>).</param>
/// <param name="Warnings">pg_restore's errors it went on past (an extension only a superuser makes, say), a few lines at most.</param>
/// <param name="Error">Why nothing was copied.</param>
public sealed record CopyResult(bool Ok, IReadOnlyList<string> Warnings, string? Error);

/// <summary>
/// Gitberth's work on a Postgres server, inside the server's own container (psql, pg_dump and pg_restore through docker
/// exec): the SQL goes on psql's standard input, and the superuser's password, when psql needs one, through its
/// environment. Nothing of it is ever on a command line, and a password only ever as its SCRAM verifier. The superuser
/// signs in only to the server's postgres database: whatever reads or writes an app's own database (a count, a dump, a
/// restore) signs in as that database's own role, so nothing in it ever runs with more than that role's rights.
/// </summary>
/// <param name="streams">
/// The engine's exec that streams a command's output (Docker's API, as save and restore use it), for a dump kept in a file:
/// the docker CLI's exec carries text only. Asked for only when a dump is kept.
/// </param>
internal sealed class PostgresAdmin(IDockerCli docker, Func<Backup.IBackupEngine>? streams = null)
{
    /// <summary>psql as <paramref name="user"/> on <paramref name="database"/>, the script on its standard input.</summary>
    internal static Task<ProcessResult> RunAsync(IDockerCli docker, string container, string user, string? password, string database, string sql, CancellationToken ct) =>
        docker.ExecAsync(container, PostgresSql.Psql(user, database), sql, Env(password), ct, maxCapture: 256 * 1024);

    private static Dictionary<string, string> Env(string? password)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { [PostgresSql.CatalogOnlyOptions.Key] = PostgresSql.CatalogOnlyOptions.Value };
        if (!string.IsNullOrEmpty(password)) env["PGPASSWORD"] = password;
        return env;
    }

    private Task<ProcessResult> PsqlAsync(ServerLogin login, string sql, CancellationToken ct) =>
        RunAsync(docker, login.Container, login.User, login.Password, "postgres", sql, ct);

    /// <summary>Every database and role name on the server.</summary>
    /// <exception cref="InvalidOperationException">psql failed: its first line says why.</exception>
    public async Task<HashSet<string>> NamesAsync(ServerLogin login, CancellationToken ct)
    {
        var r = await PsqlAsync(login, PostgresSql.Names, ct);
        if (!r.Ok) throw new InvalidOperationException($"Gitberth couldn't read the names on {login.Container}: {FirstLine(r.ErrorText) ?? "psql failed"}.");
        var (databases, roles) = PostgresSql.ParseNames(r.StdOut);
        databases.UnionWith(roles);
        return databases;
    }

    /// <summary>The database and its role, with the password as its verifier. Null when it's made, else why not (and nothing is left of it).</summary>
    public async Task<string?> CreateAsync(ServerLogin login, string database, string role, string password, CancellationToken ct)
    {
        var r = await PsqlAsync(login, PostgresSql.Create(database, role, Scram.Verifier(password)), ct);
        if (r.Ok) return null;
        // What the script made before the statement that failed goes again, so nothing is left behind; the statement that
        // failed made nothing, so a role or database someone else made meanwhile by that name is never touched.
        var failed = PostgresSql.FailedStatement(r.ErrorText);
        if (failed >= PostgresSql.CreateRevokeStatement) await PsqlAsync(login, PostgresSql.Drop(database, role, login.Version), CancellationToken.None);
        else if (failed == PostgresSql.CreateDatabaseStatement) await PsqlAsync(login, PostgresSql.DropRole(role), CancellationToken.None);
        return $"{login.Container} refused the database {database}: {FirstLine(r.ErrorText) ?? "psql failed"}.";
    }

    /// <summary>The database (and whoever is connected to it) and its role. Null when they're gone, else why not.</summary>
    public async Task<string?> DropAsync(ServerLogin login, string database, string? role, CancellationToken ct)
    {
        var r = await PsqlAsync(login, PostgresSql.Drop(database, role, login.Version), ct);
        return r.Ok ? null : $"{login.Container} didn't drop {database}: {FirstLine(r.ErrorText) ?? "psql failed"}.";
    }

    /// <summary>Each database's size in bytes; the ones the server doesn't have are left out.</summary>
    public async Task<Dictionary<string, long>> SizesAsync(ServerLogin login, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        if (databases.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var r = await PsqlAsync(login, PostgresSql.Sizes(databases), ct);
        return r.Ok ? PostgresSql.ParseSizes(r.StdOut) : new Dictionary<string, long>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Why production's database named by a URL (one Gitberth doesn't keep for the app) may not be copied into a preview, or
    /// null when it may: the URL's own user and password must sign in to the server (checked against the verifier Postgres
    /// keeps, <see cref="Scram.Checks"/>), and that role must own the database, be granted CONNECT on it, or be a superuser.
    /// The copy reads it as that role inside the server's container, whose socket may not ask for a password at all (the
    /// postgres image trusts it), so without this anyone who can set the app's variables (a repo's GitHub variables) could
    /// have another app's database copied into a preview whose code they write.
    /// </summary>
    public async Task<string?> CopyRefusalAsync(ServerLogin login, PostgresUrl url, string database, CancellationToken ct)
    {
        if (url.User is not { Length: > 0 } user || url.Password is not { Length: > 0 } password)
            return "its URL has no user and password to check that they may read it";
        if (user.Length > DatabaseNames.MaxLength || database.Length > DatabaseNames.MaxLength) return $"{user} isn't a role on {login.Container}";
        var r = await PsqlAsync(login, PostgresSql.CopyAccess(user, database), ct);
        if (!r.Ok) return $"Gitberth couldn't check who may read it ({FirstLine(r.ErrorText) ?? "psql failed"})";
        if (PostgresSql.ParseCopyAccess(r.StdOut) is not { } access) return $"{user} isn't a role on {login.Container}, or it has no database {database}";
        if (!Scram.Checks(password, user, access.Verifier)) return $"the URL's password doesn't sign in to {login.Container} as {user}";
        return access.Allowed ? null : $"{user} doesn't own {database} and wasn't granted CONNECT on it";
    }

    /// <summary>
    /// Production's data into a preview's database, owned by the preview's role (pg_dump into pg_restore, inside the server's
    /// container, <see cref="PostgresSql.Copy"/>): production's read as its own role, the preview's written as its own, each
    /// signed in with its own password, never as the server's superuser. What pg_restore went on past is a warning; pg_dump
    /// stopping (a table its role can't read, say), or nothing copied at all, is an error.
    /// </summary>
    public async Task<CopyResult> CopyAsync(ServerLogin login, (string Database, string Role, string Password) from, (string Database, string Role, string Password) to,
        CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, PostgresSql.Copy(from.Role, from.Database, to.Role, to.Database), null,
            PostgresSql.CopyEnvironment(from.Password, to.Password), ct, maxCapture: 64 * 1024);
        var lines = (r.StdErr + "\n" + r.StdOut).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // pg_dump stopped (pg_restore then fails on what it got, or took only part of it).
        if (lines.FirstOrDefault(l => l.StartsWith("pg_dump: error:", StringComparison.Ordinal)) is { } dump)
            return new CopyResult(false, [], "pg_dump stopped: " + Said(dump));
        if (r.Ok) return new CopyResult(true, [], null);
        // pg_restore went on past some statements: the rest is there.
        if (lines.Any(l => l.Contains("errors ignored on restore", StringComparison.OrdinalIgnoreCase)))
            return new CopyResult(true, lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(5).ToList(), null);
        return new CopyResult(false, [], FirstLine(r.ErrorText) ?? $"pg_dump or pg_restore failed (exit code {r.ExitCode}).");
    }

    // ---- Import data ----

    /// <summary>
    /// The import source's version number (170004), asked with psql inside the server's container, the source's parts in
    /// the exec's environment only (<see cref="PostgresSql.SourceProbe"/>); else why it couldn't be asked: the first line of
    /// what psql said, the password masked should it ever be in it. The server's own password isn't given to it.
    /// </summary>
    public async Task<(int? Version, string? Error)> SourceVersionAsync(ServerLogin login, ImportSource source, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, PostgresSql.SourceProbe(), PostgresSql.SourceVersion, PostgresSql.SourceEnvironment(source), ct, maxCapture: 16 * 1024);
        if (!r.Ok) return (null, Scrub(Said(r.ErrorText) ?? $"psql failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})", source));
        return PostgresSql.ParseNumber(r.StdOut) is long version && version is > 0 and < int.MaxValue ? ((int)version, null) : (null, "it didn't say its version");
    }

    /// <summary>
    /// The version of the psql in the server's container (psql --version), which loads a plain SQL dump: not the server's,
    /// which can be newer than the psql its image ships. Null when it doesn't say.
    /// </summary>
    public async Task<int?> PsqlVersionAsync(ServerLogin login, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, ["psql", "--version"], null, null, ct, maxCapture: 4 * 1024);
        return r.Ok ? PostgresSql.ParsePsqlVersion(r.StdOut) : null;
    }

    /// <summary>
    /// The addresses a host name resolves to inside the server's container, where an import's copy connects from (getent
    /// ahosts: the container's /etc/hosts, then its networks' DNS); none when it doesn't resolve there, or can't be asked.
    /// The name reaches getent through the exec's environment (SOURCE_HOST, as the copy's), never a command line.
    /// </summary>
    public async Task<IReadOnlyList<System.Net.IPAddress>> ResolveAsync(ServerLogin login, string host, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, PostgresSql.Resolve(), null, new Dictionary<string, string>(StringComparer.Ordinal) { ["SOURCE_HOST"] = host },
            ct, maxCapture: 16 * 1024);
        if (!r.Ok) return [];
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => System.Net.IPAddress.TryParse(l.Split([' ', '\t'], 2)[0], out var ip) ? ip : null).OfType<System.Net.IPAddress>().Distinct().ToList();
    }

    /// <summary>
    /// How many tables, views and sequences of its own the database holds (<see cref="PostgresSql.Relations"/>), asked inside
    /// it as its own role with its password (<see cref="PostgresSql.PsqlAs"/>), never as the server's superuser: the database
    /// and what runs there are its role's. Else why it couldn't be read.
    /// </summary>
    public async Task<(long? Count, string? Error)> RelationsAsync(ServerLogin login, string database, string role, string? password, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, PostgresSql.PsqlAs(role, database), PostgresSql.Relations, Env(password), ct, maxCapture: 16 * 1024);
        if (!r.Ok) return (null, FirstLine(r.ErrorText) ?? "psql failed");
        return PostgresSql.ParseNumber(r.StdOut) is long count ? (count, null) : (null, "psql didn't say how many tables it has");
    }

    /// <summary>
    /// What the database holds now, kept as pg_dump's custom format with its owners and privileges, dumped as the database's
    /// own role with its password (never as the server's superuser) and streamed out of the server's container: written
    /// beside <paramref name="file"/> first, and given that name only once pg_dump is done; never over a file that's there
    /// (then the name takes -2, -3…), so no kept dump is ever written over. (Where it's kept, null), else (null, why not).
    /// </summary>
    public async Task<(string? Kept, string? Error)> KeepAsync(ServerLogin login, string database, string role, string? password, string file, CancellationToken ct)
    {
        var partial = file + ".partial";
        try
        {
            var engine = streams?.Invoke() ?? throw new InvalidOperationException("Gitberth can't read a dump out of a container here.");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Backup.ExecResult r;
            await using (var to = File.Create(partial))
                r = await engine.ExecAsync(login.Container, PostgresSql.KeepDump(role, database), Env(password), null, to, ct);
            if (!r.Ok) return (null, $"pg_dump failed: {Said(r.StdErr) ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
            if (new FileInfo(partial).Length == 0) return (null, "pg_dump wrote nothing");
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
    /// The database made again, empty, as Gitberth makes one (<see cref="PostgresSql.Remake"/>), never cut off halfway. Null
    /// when it's done, else why not: nothing of the old one changed then (the fresh one, when it was made, goes again), unless
    /// the old one was dropped and the fresh one can't take its name even when asked twice, which the answer says.
    /// </summary>
    public async Task<string?> RemakeAsync(ServerLogin login, string database, string role, string fresh)
    {
        var r = await PsqlAsync(login, PostgresSql.Remake(database, role, fresh, login.Version), CancellationToken.None);
        if (r.Ok) return null;
        var failed = PostgresSql.FailedStatement(r.ErrorText);
        if (failed == PostgresSql.RemakeRenameStatement)
        {
            var again = await PsqlAsync(login, PostgresSql.Rename(fresh, database), CancellationToken.None);
            if (again.Ok) return null;
            return $"{database} was dropped, and its fresh copy {fresh} couldn't take its name ({FirstLine(again.ErrorText) ?? "psql failed"}): rename it to {database} on {login.Container}";
        }
        if (failed is > PostgresSql.RemakeCreateStatement and < PostgresSql.RemakeRenameStatement)
            await PsqlAsync(login, PostgresSql.Drop(fresh, null, login.Version), CancellationToken.None);
        return FirstLine(r.ErrorText) ?? "psql failed";
    }

    /// <summary>
    /// The import's source copied into the database, its objects the role's: pg_dump of the source (its parts for pg_dump
    /// alone, through the exec's environment) into pg_restore signed in as the database's own role with its password, never
    /// as the server's superuser, inside the server's container (<see cref="PostgresSql.Import"/>). What pg_restore went on
    /// past is a warning; pg_dump stopping, or nothing copied, is an error. The source's password is masked in all of it,
    /// should it ever be there.
    /// </summary>
    public async Task<CopyResult> ImportAsync(ServerLogin login, ImportSource source, string database, string role, string? password, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(PostgresSql.SourceEnvironment(source), StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(password)) env["PGPASSWORD"] = password;
        var r = await docker.ExecAsync(login.Container, PostgresSql.Import(role, database), null, env, ct, maxCapture: 64 * 1024);
        var lines = (r.StdErr + "\n" + r.StdOut).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => Scrub(l, source)).ToList();
        // pg_dump stopped (pg_restore then fails on what it got, or took only part of it).
        if (lines.FirstOrDefault(l => l.StartsWith("pg_dump: error:", StringComparison.Ordinal)) is { } dump)
            return new CopyResult(false, [], "pg_dump stopped: " + Said(dump));
        if (r.Ok) return new CopyResult(true, [], null);
        if (lines.Any(l => l.Contains("errors ignored on restore", StringComparison.OrdinalIgnoreCase)))
            return new CopyResult(true, lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(5).ToList(), null);
        return new CopyResult(false, [], Said(string.Join('\n', lines)) ?? $"pg_dump or pg_restore failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}).");
    }

    /// <summary>
    /// An uploaded dump loaded into the database, fed to the command's standard input inside the server's container
    /// (<see cref="PostgresSql.LoadDump"/>), as the database's role with its password in the environment alone; a gzipped one
    /// unpacked as it goes. Plain SQL: what psql went on past is a warning, psql itself stopping an error. Custom or tar:
    /// as <see cref="ImportAsync"/> takes pg_restore's end. A file that couldn't be read whole (a gzip cut short) is an error.
    /// </summary>
    public async Task<CopyResult> LoadDumpAsync(ServerLogin login, string database, string role, string password, DumpFormat format, Stream dump, CancellationToken ct)
    {
        var engine = streams?.Invoke() ?? throw new InvalidOperationException("Gitberth can't send a file into a container here.");
        // A gzip says its unpacked size (modulo 4 GiB) in its last 4 bytes: one cut short says another, or nothing at all.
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
        var r = await engine.ExecAsync(login.Container, PostgresSql.LoadDump(role, database, format, DumpFiles.RestrictKey()), Env(password), input, Stream.Null, ct);
        if (input.Failed is { } unread)
            return new CopyResult(false, [], format == DumpFormat.GzipSql && unread is InvalidDataException
                ? $"the file isn't a whole gzip file ({unread.Message.TrimEnd('.')}): part of it may have gone in"
                : $"the file couldn't be read to its end ({unread.Message.TrimEnd('.')}): part of it may have gone in");
        if (r.Ok && format == DumpFormat.GzipSql && (packedSize is null || (uint)(input.Count & 0xFFFFFFFF) != packedSize))
            return new CopyResult(false, [], "the file isn't a whole gzip file (it ends before its own end): part of it may have gone in");
        var lines = DumpFiles.Lines(r.StdErr);
        if (format is DumpFormat.Sql or DumpFormat.GzipSql)
        {
            // Its psql couldn't enter restricted mode (or sign in) before the file: nothing of it ran.
            if (r.ExitCode == PostgresSql.NoRestrictExit)
                return new CopyResult(false, [], FirstLine(r.StdErr) is { } said && said.Contains("restrict", StringComparison.Ordinal)
                    ? $"psql here can't keep the file's own commands from running ({said}), so none of it ran"
                    : $"{FirstLine(r.StdErr) ?? "psql couldn't start"}, so none of it ran");
            // psql goes on past each error (ON_ERROR_STOP=0): only psql itself stopping (it couldn't sign in, say) fails it.
            if (!r.Ok) return new CopyResult(false, [], FirstLine(r.StdErr) ?? $"psql stopped (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})");
            // The server's refusals first; then psql's own (a backslash command restricted mode kept from running, as
            // pg_dump's own \restrict line is).
            var errors = lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).ToList();
            return new CopyResult(true, errors.Where(l => l.Contains("ERROR:", StringComparison.Ordinal)).Concat(errors.Where(l => !l.Contains("ERROR:", StringComparison.Ordinal))).Take(5).ToList(), null);
        }
        if (r.Ok) return new CopyResult(true, [], null);
        if (lines.Any(l => l.Contains("errors ignored on restore", StringComparison.OrdinalIgnoreCase)))
            return new CopyResult(true, lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(5).ToList(), null);
        return new CopyResult(false, [], Said(string.Join('\n', lines)) ?? $"pg_restore failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>
    /// The text with the source's password masked wherever it's in it (libpq never prints it: this is in case), and with
    /// <paramref name="user"/> its user too where libpq names it ("alice"), for what's kept in the audit log.
    /// </summary>
    internal static string Scrub(string text, ImportSource source, bool user = false)
    {
        if (source.Password.Length >= 4) text = text.Replace(source.Password, Security.Masking.Mask, StringComparison.Ordinal);
        if (user && source.User.Length > 0) text = text.Replace($"\"{source.User}\"", $"\"{Security.Masking.Mask}\"", StringComparison.Ordinal);
        return text;
    }

    // The first line of what psql, pg_dump or pg_restore said, without the program's name and "error:" in front.
    private static string? Said(string? text)
    {
        var line = text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null) return null;
        foreach (var prefix in new[] { "pg_dump: error:", "pg_restore: error:" })
            if (line.StartsWith(prefix, StringComparison.Ordinal)) line = line[prefix.Length..].Trim();
        return FirstLine(line);
    }

    /// <summary>The first line of a message, without psql's "psql: error:" or "ERROR:" in front.</summary>
    internal static string? FirstLine(string? text)
    {
        var line = text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null) return null;
        foreach (var prefix in new[] { "psql:<stdin>:", "psql: error:", "psql:" })
            if (line.StartsWith(prefix, StringComparison.Ordinal)) line = line[prefix.Length..].Trim();
        // psql:<stdin>:3: ERROR:  database "x" already exists
        var error = line.IndexOf("ERROR:", StringComparison.Ordinal);
        if (error >= 0) line = line[(error + "ERROR:".Length)..].Trim();
        return line.TrimEnd('.');
    }
}
