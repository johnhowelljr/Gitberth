using System.Security.Cryptography;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

// Import data from an uploaded dump (Settings › Databases, and what Move in leaves for a database it couldn't reach): the
// file streamed to Gitberth's data folder (imports/<id>/), then loaded into the database inside its server's container,
// under the same rules as a copy from a connection string, and removed once it's been tried.
public sealed partial class DatabaseService
{
    private const string DumpFile = "dump", DumpMeta = "upload.json";

    /// <summary>Where uploaded dumps wait for their import: Gitberth's data folder, imports/ (not in backups).</summary>
    public string DumpUploadsRoot => Path.Combine(options.DataDir, "imports");

    /// <summary>The most an uploaded dump may be; <see cref="DumpFiles.MaxSize"/>, smaller in tests.</summary>
    internal long DumpLimit { get; init; } = DumpFiles.MaxSize;

    private string DumpDir(string id) => Path.Combine(DumpUploadsRoot, id);

    private static bool IsDumpId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// A dump from its sender, for one of the app's Postgres databases on this host: the database is checked before any of
    /// it is read, then the file is streamed to the data folder (never held in memory), its size held to
    /// <see cref="DumpLimit"/>. A refusal throws its sentence (<see cref="UploadRefusedException"/> for the file,
    /// InvalidOperationException for the database) and leaves nothing behind. Dumps that waited longer than
    /// <see cref="DumpFiles.KeptFor"/> go first.
    /// </summary>
    public async Task<UploadedDump> ReceiveDumpAsync(int appId, int databaseId, string? fileName, Stream body, CancellationToken ct)
    {
        var name = UploadStore.CleanName(fileName);
        var row = (await RowsAsync(appId, ct)).FirstOrDefault(r => r.Id == databaseId);
        // A MongoDB database takes a mongodump archive; the rest the names of their dumps.
        if ((row?.Kind == DatabaseKind.MongoDb ? MongoArchive.NameProblem(name) : DumpFiles.NameProblem(name)) is { } bad) throw new UploadRefusedException(bad);
        if (row is null) throw new InvalidOperationException("That database isn't the app's any more.");
        if (row.Kind != DatabaseKind.Postgres && row.Kind != DatabaseKind.MongoDb && !MySqlSql.IsMySql(row.Kind))
            throw new InvalidOperationException($"Data is imported into a Postgres, MySQL, MariaDB or MongoDB database, and {row.Name} is {(row.Kind == DatabaseKind.Storage ? "file storage" : "a Redis")}.");
        if (MySqlSql.IsMySql(row.Kind) && DumpFiles.MySqlNameProblem(name) is { } notSql) throw new UploadRefusedException(notSql);
        if (await ServerAppAsync(appId, ct) is not null) throw new InvalidOperationException($"{row.Name} runs on a server: data is imported into a database on this host's Postgres servers.");

        SweepDumps();
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var dir = DumpDir(id);
        Directory.CreateDirectory(dir);
        try
        {
            long size = 0;
            await using (var file = new FileStream(Path.Combine(dir, DumpFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    size += n;
                    if (size > DumpLimit)
                        throw new UploadRefusedException($"The file is larger than {DumpFiles.Size(DumpLimit)}, the most Gitberth takes in an upload, so it isn't kept. Import it from its connection string instead.");
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            if (size == 0) throw new UploadRefusedException("The file is empty.");
            var dump = new UploadedDump(id, appId, databaseId, name, size, DateTime.UtcNow);
            await File.WriteAllTextAsync(Path.Combine(dir, DumpMeta), JsonSerializer.Serialize(dump), ct);
            logger.LogInformation("Received a dump for {Database} ({Size})", row.Name, DumpFiles.Size(size));
            return dump;
        }
        catch
        {
            DiscardDump(id);
            throw;
        }
    }

    /// <summary>An uploaded dump by its ID, for that database; null when it's gone (imported, discarded, or past its hour).</summary>
    public UploadedDump? FindDump(string? id, int appId, int databaseId)
    {
        if (!IsDumpId(id)) return null;
        var meta = Path.Combine(DumpDir(id!), DumpMeta);
        try
        {
            var dump = File.Exists(meta) ? JsonSerializer.Deserialize<UploadedDump>(File.ReadAllText(meta)) : null;
            return dump is not null && dump.Id == id && dump.AppId == appId && dump.DatabaseId == databaseId && DateTime.UtcNow - dump.At < DumpFiles.KeptFor
                && File.Exists(Path.Combine(DumpDir(id!), DumpFile)) ? dump : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>An uploaded dump goes (its import was tried, or the dialog was closed without it).</summary>
    public void DiscardDump(string? id)
    {
        if (!IsDumpId(id)) return;
        try
        {
            if (Directory.Exists(DumpDir(id!))) Directory.Delete(DumpDir(id!), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't remove the uploaded dump {Id}: {Why}", id, ex.Message);
        }
    }

    // The uploaded dumps being loaded now: never swept from under their load.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loading = new(StringComparer.Ordinal);

    /// <summary>
    /// Uploaded dumps no import came for within <see cref="DumpFiles.KeptFor"/> (a closed tab, a dropped connection): by
    /// when they were uploaded, or for one whose upload never finished, when it was last written to (so one still coming in
    /// stays). One being loaded stays. Run by the next upload, at startup and on a timer (<see cref="DumpSweeper"/>).
    /// </summary>
    public void SweepDumps()
    {
        if (!Directory.Exists(DumpUploadsRoot)) return;
        foreach (var dir in new DirectoryInfo(DumpUploadsRoot).EnumerateDirectories())
        {
            if (!IsDumpId(dir.Name) || _loading.ContainsKey(dir.Name)) continue;
            if (DateTime.UtcNow - UploadedAt(dir) > DumpFiles.KeptFor) DiscardDump(dir.Name);
        }
    }

    // When an uploaded dump came: its upload.json's time, else the last write to its folder or its file.
    private static DateTime UploadedAt(DirectoryInfo dir)
    {
        try
        {
            var meta = Path.Combine(dir.FullName, DumpMeta);
            if (File.Exists(meta) && JsonSerializer.Deserialize<UploadedDump>(File.ReadAllText(meta)) is { } dump) return dump.At;
            return dir.EnumerateFiles().Select(f => f.LastWriteTimeUtc).Append(dir.LastWriteTimeUtc).Max();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return dir.LastWriteTimeUtc;
        }
    }

    /// <summary>
    /// An uploaded dump (<see cref="ReceiveDumpAsync"/>) loaded into one of the app's Postgres databases on this host, as
    /// <see cref="ImportAsync"/> copies from a connection string, under the same rules: into an empty database, or with
    /// <paramref name="replace"/> into one that holds something, what it holds kept first; the app's database gate and lock;
    /// refused while it's being deployed. What the file holds is told by its first bytes: plain or gzipped SQL goes to psql
    /// (going on past each error, said as warnings; in its restricted mode, so the file's backslash commands never run, which
    /// needs a server from the release of August 2025 on), pg_dump's custom or tar format to pg_restore; both as the
    /// database's own role, never as the server's superuser. Audited as "from an uploaded file". The file is removed once
    /// this returns, whatever came of it.
    /// </summary>
    public async Task<ImportResult> ImportDumpAsync(int appId, int databaseId, string? uploadId, bool replace, CancellationToken ct = default)
    {
        if (FindDump(uploadId, appId, databaseId) is not { } dump) return Refused("The uploaded file is gone (it waits an hour at most): upload it again.");
        _loading.TryAdd(dump.Id, 0);
        try
        {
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
                if (MySqlSql.IsMySql(row.Kind) || row.Kind == DatabaseKind.MongoDb)
                {
                    if (app.OnServer) return Refused($"{row.Name} runs on {ServerNameOf(app)}: data is imported into a database on this host's servers.");
                    if (replace && !row.Created) return Refused($"Gitberth didn't make {row.Name}, so it never empties it: data goes into it only while it's empty.");
                    using (appLocks is null ? null : await appLocks.AcquireAsync(app.Id, ct))
                    {
                        if (await DeployingAsync(app.Id, ct))
                            return Refused($"{app.Name} is being deployed: import the data once its deploy is done, so its release command can't reach the database meanwhile.");
                        return row.Kind == DatabaseKind.MongoDb ? await ImportMongoDumpLockedAsync(app, row, dump, replace, ct) : await ImportMySqlDumpLockedAsync(app, row, dump, replace, ct);
                    }
                }
                if (row.Kind != DatabaseKind.Postgres) return Refused($"Data is imported into a Postgres database, and {row.Name} is {(row.Kind == DatabaseKind.Storage ? "file storage" : "a Redis")}.");
                if (app.OnServer) return Refused($"{row.Name} runs on {ServerNameOf(app)}: data is imported into a database on this host's Postgres servers.");
                if (replace && !row.Created) return Refused($"Gitberth didn't make {row.Name}, so it never empties it: data goes into it only while it's empty.");
                using (appLocks is null ? null : await appLocks.AcquireAsync(app.Id, ct))
                {
                    if (await DeployingAsync(app.Id, ct))
                        return Refused($"{app.Name} is being deployed: import the data once its deploy is done, so its release command can't reach the database meanwhile.");
                    return await ImportDumpLockedAsync(app, row, dump, replace, ct);
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _loading.TryRemove(dump.Id, out _);
            DiscardDump(dump.Id);
        }
    }

    private async Task<ImportResult> ImportDumpLockedAsync(AppDefinition app, ManagedDatabase row, UploadedDump dump, bool replace, CancellationToken ct)
    {
        var (server, login) = await servers.LoginAsync(row.Server, ct);
        if (server is null || login is null)
            return Refused(server is null ? $"There's no Postgres server called {row.Server} any more." : $"Gitberth can't use {row.Server} now: {server.Problem}");
        var path = Path.Combine(DumpDir(dump.Id), DumpFile);
        var head = new byte[512];
        int read;
        await using (var peek = File.OpenRead(path)) read = await peek.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var format = DumpFiles.Sniff(head.AsSpan(0, read));
        // Plain SQL only with the restricted mode of the psql in the server's container (which loads it), not the server's
        // version: an image can ship an older psql. Asked before anything changes.
        if (format is DumpFormat.Sql or DumpFormat.GzipSql && await _admin.PsqlVersionAsync(login, ct) is var psql && (psql is null || !PostgresSql.Restricts(psql.Value)))
            return Refused((psql is int v ? $"{row.Server}'s psql is {PostgresSql.VersionText(v)}, which can't" : $"Gitberth couldn't ask {row.Server}'s psql its version, so it can't tell whether it can")
                + " keep a SQL file's own commands from running: update the server to the release of August 2025 or later (18, 17.6, 16.10, 15.14, 14.19, 13.22), "
                + "or upload pg_dump's custom format (pg_dump -Fc).");

        var (count, unread) = await RelationsAsync(login, row, ct);
        if (count is null) return DumpFailed(app, row, dump, format, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {Things(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");
        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyForImportAsync(login, row, ct);
            if (problem is not null) return DumpFailed(app, row, dump, format, replace, keptIn, problem);
            kept = keptIn;
        }

        // As the database's own role, with its password: never cut off halfway (the exec's end wouldn't stop the load anyway).
        CopyResult result;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            result = await _admin.LoadDumpAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), format, file, CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await RelationsAsync(login, row, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return DumpFailed(app, row, dump, format, replace, kept,
                $"{dump.Name} couldn't be loaded: {(result.Error ?? "it failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var tool = format is DumpFormat.Sql or DumpFormat.GzipSql ? "psql" : "pg_restore";
        var message = (replace ? $"Replaced what {row.Name} held with {dump.Name}" : $"Loaded {dump.Name} into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : $", without what {tool} went on past below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported an uploaded dump ({Format}, {Size}) into {App}'s database {Database} on {Server}{Warnings}", DumpFiles.Words(format),
            DumpFiles.Size(dump.Size), app.Slug, row.Name, row.Server, result.Warnings.Count == 0 ? "" : $", {result.Warnings.Count} warning(s)");
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from an uploaded file {dump.Name}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some objects left out")}.",
            row, Audit.AuditOutcome.Succeeded, DumpChanges(dump, format, replace, kept, result.Warnings.Count == 0 ? "loaded" : "loaded, some objects left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    // A load that was tried and didn't happen: said, and audited by the file's name.
    private ImportResult DumpFailed(AppDefinition app, ManagedDatabase row, UploadedDump dump, DumpFormat format, bool replace, string? kept, string message)
    {
        logger.LogWarning("Importing an uploaded dump into {App}'s database {Database}: {Error}", app.Slug, row.Name, message);
        Audited("app.database.imported", app, $"Couldn't import data into {app.Name}'s database {row.Name} from an uploaded file {dump.Name}: {message.TrimEnd('.')}.",
            row, Audit.AuditOutcome.Failed, DumpChanges(dump, format, replace, kept, "not loaded"));
        return new ImportResult(false, message, []);
    }

    private static IReadOnlyList<Audit.AuditChange> DumpChanges(UploadedDump dump, DumpFormat format, bool replace, string? kept, string data) =>
    [
        new("Source", null, $"an uploaded file {dump.Name} ({DumpFiles.Words(format)}, {DumpFiles.Size(dump.Size)})"), new("Replace", null, replace ? "yes" : "no"),
        new("Data", null, data), .. kept is not null ? new[] { new Audit.AuditChange("Kept", null, kept) } : [],
    ];
}
