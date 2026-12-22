using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

/// <summary>What Import data came to.</summary>
/// <param name="Ok">The source's data is in the database, maybe with some objects left out (<paramref name="Warnings"/>).</param>
/// <param name="Message">What it did, or why it didn't, in a sentence or two: never the source's user or password.</param>
/// <param name="Warnings">What pg_restore went on past (an extension only a superuser makes, say), a few lines at most.</param>
public sealed record ImportResult(bool Ok, string Message, IReadOnlyList<string> Warnings);

// Import data: another Postgres's data copied into one of an app's own Postgres databases on this host, from its
// connection string (Settings › Databases, and Move in's data copy).
public sealed partial class DatabaseService
{
    /// <summary>How long an import's first question to its source may take (its connection gives up after 15 seconds).</summary>
    internal TimeSpan SourceWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Where a Replace at <paramref name="at"/> keeps what a database held before its import: Gitberth's data folder,
    /// dumps/&lt;server&gt;/&lt;database&gt;-&lt;UTC time&gt;.dump (dumps/postgres/shop-20261216T193512Z.dump), in pg_dump's custom
    /// format (pg_restore puts it back). One for each Replace, never written over (<see cref="PostgresAdmin.KeepAsync"/>):
    /// each stays until the owner deletes it.
    /// </summary>
    public string KeptDumpPath(ManagedDatabase row, DateTime at) =>
        Path.Combine(KeptDumpsFolder(row), $"{FileName(row.Name)}-{at.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture)}{(MySqlSql.IsMySql(row.Kind) ? ".sql" : row.Kind == DatabaseKind.MongoDb ? ".archive.gz" : ".dump")}");

    /// <summary>The folder a database's kept dumps are in: Gitberth's data folder, dumps/&lt;server&gt;.</summary>
    public string KeptDumpsFolder(ManagedDatabase row) => Path.Combine(options.DataDir, "dumps", FileName(row.Server));

    // Where Replace kept what the database held, as a message says it: the file, and that it stays until the owner deletes it.
    private static string KeptIn(string kept) => $"kept in {kept} (Gitberth's data folder) until you delete it";

    // Psql's count of what a database holds, asked as its own role (never the server's superuser).
    private Task<(long? Count, string? Error)> RelationsAsync(ServerLogin login, ManagedDatabase row, CancellationToken ct) =>
        _admin.RelationsAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), ct);

    // A name as a file's: anything but letters, digits, '-', '_' and '.' an '_', and never one that climbs out of the folder.
    private static string FileName(string name)
    {
        var text = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('.');
        return text.Length == 0 ? "_" : text;
    }

    /// <summary>
    /// Whether one of the app's Postgres databases on this host holds nothing yet (no table, view or sequence of its own),
    /// for Import data's dialog: Replace is offered only when it holds something. Null when it can't be told.
    /// </summary>
    public async Task<bool?> IsEmptyAsync(int appId, int databaseId, CancellationToken ct = default)
    {
        var row = (await RowsAsync(appId, ct)).FirstOrDefault(r => r.Id == databaseId && (r.Kind is DatabaseKind.Postgres or DatabaseKind.MongoDb || MySqlSql.IsMySql(r.Kind)));
        if (row is null || await ServerAppAsync(appId, ct) is not null) return null;
        if (MySqlSql.IsMySql(row.Kind)) return await IsMySqlEmptyAsync(row, ct);
        if (row.Kind == DatabaseKind.MongoDb) return await IsMongoEmptyAsync(row, ct);
        var (_, login) = await servers.LoginAsync(row.Server, ct);
        if (login is null) return null;
        var (count, _) = await RelationsAsync(login, row, ct);
        return count is null ? null : count == 0;
    }

    /// <summary>
    /// Copies another Postgres's data into one of the app's Postgres databases on this host, from its connection string
    /// (<see cref="DatabaseUrls.ReadImportSource"/>): pg_dump of the source into pg_restore, inside the database's server
    /// container, its objects owned by the database's role. The source is asked its version first: one newer than the
    /// server's pg_dump, or one that can't be reached, is refused before anything changes. Into an empty database, or with
    /// <paramref name="replace"/> into one that holds something: what it holds is kept first (<see cref="KeptDumpPath"/>), and
    /// nothing changes when it can't be; then the database is made again, empty, as Gitberth makes one (its role and the
    /// app's connection string stay), and the data goes in. Only a database Gitberth made is ever emptied.
    /// It runs under the app's database gate and the app's lock, so no add or removal of its databases, and no deploy's
    /// swap, start, stop or deletion of the app, runs meanwhile; it's refused while a deploy of the app is under way, whose
    /// release command could reach the database. Audited by the source's host alone: its user and password are never
    /// written anywhere, nor on any command line.
    /// </summary>
    public async Task<ImportResult> ImportAsync(int appId, int databaseId, string sourceUrl, bool replace, CancellationToken ct = default)
    {
        // A MySQL or MariaDB database takes a mysql:// connection string.
        var mine = (await RowsAsync(appId, ct)).FirstOrDefault(r => r.Id == databaseId);
        if (mine is not null && MySqlSql.IsMySql(mine.Kind)) return await ImportMySqlAsync(appId, databaseId, sourceUrl, replace, ct);
        // A MongoDB database takes a mongodb:// or mongodb+srv:// connection string.
        if (mine is { Kind: DatabaseKind.MongoDb }) return await ImportMongoAsync(appId, databaseId, sourceUrl, replace, ct);
        var (source, refusal) = DatabaseUrls.ReadImportSource(sourceUrl);
        if (source is null) return Refused(refusal ?? DatabaseUrls.NotPostgres);
        var gate = _appGates.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            AppDefinition? app;
            ManagedDatabase? row;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
                row = await db.ManagedDatabases.AsNoTracking().FirstOrDefaultAsync(d => d.Id == databaseId && d.AppId == appId, ct);
            }
            if (app is null || row is null) return Refused("That database isn't the app's any more.");
            if (row.Kind != DatabaseKind.Postgres) return Refused($"Data is imported into a Postgres database, and {row.Name} is {(row.Kind == DatabaseKind.Storage ? "file storage" : "a Redis")}.");
            if (app.OnServer) return Refused($"{row.Name} runs on {ServerNameOf(app)}: data is imported into a database on this host's Postgres servers.");
            if (replace && !row.Created) return Refused($"Gitberth didn't make {row.Name}, so it never empties it: data goes into it only while it's empty.");
            using (appLocks is null ? null : await appLocks.AcquireAsync(app.Id, ct))
            {
                if (await DeployingAsync(app.Id, ct))
                    return Refused($"{app.Name} is being deployed: import the data once its deploy is done, so its release command can't reach the database meanwhile.");
                return await ImportLockedAsync(app, row, source, replace, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The version of the Postgres a connection string names (170004), asked as Import data asks its source first, from the
    /// server new databases go on (else the first one Gitberth can use), before anything is made: for Move in's review, which
    /// warns when the server picked for its copy is older. Null when it can't be told: no server to ask from, a string that
    /// isn't one Import data takes, a source that is that server itself or doesn't answer within <see cref="SourceWait"/>.
    /// </summary>
    public async Task<int?> SourceVersionAsync(string url, CancellationToken ct = default)
    {
        var (source, _) = DatabaseUrls.ReadImportSource(url);
        if (source is null) return null;
        try
        {
            var list = await servers.ListAsync(ct);
            if ((await servers.DefaultAsync(list, ct) ?? list.FirstOrDefault(s => s.Usable)) is not { } server) return null;
            var (found, login) = await servers.LoginAsync(server.Container, ct);
            if (found is null || login is null || await ServerItselfAsync(found, login, source.Host, ct)) return null;
            using var ask = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ask.CancelAfter(SourceWait);
            return (await _admin.SourceVersionAsync(login, source, ask.Token)).Version;
        }
        catch (Exception ex) when (ex is InvalidOperationException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug("Couldn't ask {Host} its version: {Why}", source.Host, PostgresAdmin.Scrub(ex.Message, source, user: true));
            return null;
        }
    }

    private async Task<ImportResult> ImportLockedAsync(AppDefinition app, ManagedDatabase row, ImportSource source, bool replace, CancellationToken ct)
    {
        var (server, login) = await servers.LoginAsync(row.Server, ct);
        if (server is null || login is null)
            return Refused(server is null ? $"There's no Postgres server called {row.Server} any more." : $"Gitberth can't use {row.Server} now: {server.Problem}");
        if (source.Database == row.Name && server.Names.Contains(source.Host, StringComparer.OrdinalIgnoreCase))
            return Refused($"That's {row.Name}'s own connection string: give the one of the database to copy from.");
        // The copy runs inside the server's container, where localhost is that server (whose loopback may let any role in
        // without a password): such a string was copied from another computer, where it meant that computer.
        if (await ServerItselfAsync(server, login, source.Host, ct))
            return Refused($"{source.Host} would be {row.Server} itself, where the copy runs: give the address the database is reached at from this host.");

        // The source first: it answers, and isn't newer than what this server's pg_dump reads.
        (int? Version, string? Error) probe;
        using (var ask = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ask.CancelAfter(SourceWait);
            try
            {
                probe = await _admin.SourceVersionAsync(login, source, ask.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                probe = (null, $"it didn't answer within {SourceWait.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} seconds");
            }
        }
        if (probe.Version is not int version) return Failed(app, row, source, replace, null, ReachText(source, probe.Error ?? "psql failed"));
        if (PostgresSql.Newer(version, login.Version))
            return Failed(app, row, source, replace, null,
                $"{source.Host} runs Postgres {PostgresSql.VersionText(version)}, newer than {row.Server}'s Postgres {PostgresSql.VersionText(login.Version)}, whose pg_dump reads servers up to Postgres {PostgresSql.MajorText(login.Version)}.");

        var (count, unread) = await RelationsAsync(login, row, ct);
        if (count is null) return Failed(app, row, source, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {Things(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");

        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyForImportAsync(login, row, ct);
            if (problem is not null) return Failed(app, row, source, replace, keptIn, problem);
            kept = keptIn;
        }

        // As the database's own role, with its password: never cut off halfway (docker exec's end wouldn't stop the copy
        // inside the container anyway).
        var result = await _admin.ImportAsync(login, source, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await RelationsAsync(login, row, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return Failed(app, row, source, replace, kept,
                $"The data couldn't be copied from {source.Host}: {(result.Error ?? "pg_restore failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var message = (replace ? $"Replaced what {row.Name} held with the data from {source.Host}" : $"Copied the data from {source.Host} into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : ", without what pg_restore went on past below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported data into {App}'s database {Database} on {Server} from {Host}{Warnings}", app.Slug, row.Name, row.Server, source.Host,
            result.Warnings.Count == 0 ? "" : $", {result.Warnings.Count} warning(s)");
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from {source.Host}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some objects left out")}.",
            row, Audit.AuditOutcome.Succeeded, ImportChanges(source, replace, kept, result.Warnings.Count == 0 ? "copied" : "copied, some objects left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    /// <summary>
    /// Replace's first part: what the database holds kept, in a file of its own (<see cref="KeptDumpPath"/>, never written
    /// over), dumped as the database's own role; then the database made again, empty. (where it's kept, null) when it's
    /// done; else (where it's kept when it was, why not): nothing of it changed unless the answer says so.
    /// </summary>
    private async Task<(string? Kept, string? Problem)> EmptyForImportAsync(ServerLogin login, ManagedDatabase row, CancellationToken ct)
    {
        // What it holds is kept before anything changes: nothing is emptied that isn't kept.
        var (kept, notKept) = await _admin.KeepAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), KeptDumpPath(row, DateTime.UtcNow), ct);
        if (kept is null)
            return (null, $"Gitberth couldn't keep a copy of what {row.Name} holds, so nothing of it changed: {(notKept ?? "pg_dump failed").TrimEnd('.')}.");
        string? remade;
        await _createGate.WaitAsync(CancellationToken.None);
        try
        {
            var fresh = DatabaseNames.ForApp(row.Name + "_import", await TakenOnAsync(login, CancellationToken.None));
            remade = await _admin.RemakeAsync(login, row.Name, row.Role ?? row.Name, fresh);
        }
        catch (InvalidOperationException ex)
        {
            remade = ex.Message.TrimEnd('.');
        }
        finally
        {
            _createGate.Release();
        }
        return remade is null ? (kept, null) : (kept, $"{row.Name} couldn't be emptied: {remade.TrimEnd('.')}. What it held is {KeptIn(kept)}.");
    }

    // Names that are the machine they're looked up on (a Debian container's /etc/hosts has the ip6- ones).
    private static readonly HashSet<string> LoopbackNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "localhost.localdomain", "localhost6", "localhost6.localdomain6", "ip6-localhost", "ip6-loopback",
    };

    // Whether an import's source host is the server the copy runs in: a loopback or unspecified address in any spelling (0,
    // 0.0.0.0, 2130706433, 0x7f000001, 127.1, ::, ::1, ::ffff:127.0.0.1…), a name for one, or one of the server's own
    // names or addresses. A name is resolved where the copy connects from (the server's container), and every address it
    // gives is checked; one that doesn't resolve there isn't refused for it (the source's first question finds it can't be
    // reached).
    private async Task<bool> ServerItselfAsync(PostgresServer server, ServerLogin login, string host, CancellationToken ct)
    {
        var name = host.TrimEnd('.');
        if (LoopbackNames.Contains(name) || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || server.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
            return true;
        IReadOnlyList<System.Net.IPAddress> addresses;
        if (System.Net.IPAddress.TryParse(name, out var literal)) addresses = [literal];
        // Never a name getent would take for an option of its own.
        else if (name.Length == 0 || name.StartsWith('-')) return false;
        else
        {
            using var ask = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ask.CancelAfter(SourceWait);
            try
            {
                addresses = await _admin.ResolveAsync(login, name, ask.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
        var own = (server.Addresses ?? []).Select(a => System.Net.IPAddress.TryParse(a, out var ip) ? ip : null).OfType<System.Net.IPAddress>().ToList();
        return addresses.Any(a => LoopbackOrUnspecified(a) || own.Contains(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a));
    }

    /// <summary>
    /// 127.0.0.0/8 and 0.0.0.0/8 (0.0.0.0 reaches the machine itself), :: and ::1, and IPv6's spellings of IPv4's
    /// (::ffff:127.0.0.1, ::127.0.0.1).
    /// </summary>
    internal static bool LoopbackOrUnspecified(System.Net.IPAddress address)
    {
        var bytes = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
        if (bytes.Length == 16 && bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0) bytes = bytes[12..];
        return bytes.Length == 4 && (bytes[0] is 127 or 0);
    }

    // "12 tables, views or sequences", "1 table, view or sequence".
    private static string Things(long count) =>
        count == 1 ? "1 table, view or sequence" : $"{count.ToString(System.Globalization.CultureInfo.InvariantCulture)} tables, views or sequences";

    // Why the source couldn't be asked, with what to do when it's a server without TLS asked for it.
    private static string ReachText(ImportSource source, string error) =>
        $"Gitberth couldn't reach the source at {source.Host}: {error.TrimEnd('.')}."
        + (error.Contains("does not support SSL", StringComparison.OrdinalIgnoreCase)
            ? " If it has no TLS (on your own network, say), add ?sslmode=disable to its connection string."
            : "");

    // Whether a deploy of the app is queued or under way (its build, its release command, its swap).
    private async Task<bool> DeployingAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Deployments.AsNoTracking().AnyAsync(d => d.AppId == appId
            && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
    }

    // Refused before anything was asked of the source or done: said, not audited.
    private static ImportResult Refused(string message) => new(false, message, []);

    // An import that was tried and didn't happen: said, and audited by the source's host (its user masked in what libpq said).
    private ImportResult Failed(AppDefinition app, ManagedDatabase row, ImportSource source, bool replace, string? kept, string message)
    {
        logger.LogWarning("Importing data into {App}'s database {Database} from {Host}: {Error}", app.Slug, row.Name, source.Host, PostgresAdmin.Scrub(message, source, user: true));
        Audited("app.database.imported", app,
            $"Couldn't import data into {app.Name}'s database {row.Name} from {source.Host}: {PostgresAdmin.Scrub(message, source, user: true).TrimEnd('.')}.",
            row, Audit.AuditOutcome.Failed, ImportChanges(source, replace, kept, "not copied"));
        return new ImportResult(false, message, []);
    }

    private static IReadOnlyList<Audit.AuditChange> ImportChanges(ImportSource source, bool replace, string? kept, string data) =>
    [
        new("Source", null, source.Host), new("Replace", null, replace ? "yes" : "no"), new("Data", null, data),
        .. kept is not null ? new[] { new Audit.AuditChange("Kept", null, kept) } : [],
    ];
}
