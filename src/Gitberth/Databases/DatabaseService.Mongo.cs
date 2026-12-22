using System.Globalization;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

// MongoDB: an app's own database and a user kept in it with readWrite on it alone, on a MongoDB server of this host
// (MongoServers), as a MySQL database is on a MySQL server. Its connection string goes in the app's variable (DATABASE_URL),
// with MONGODB_URI and MONGO_URL beside it; previews get their own, empty or a copy of production's; Import data copies
// another MongoDB's data in, from its connection string (mongodb:// or mongodb+srv://) or an uploaded mongodump archive.
// Apps on a server don't get one yet (refused, as MySQL is).
public sealed partial class DatabaseService
{
    private readonly MongoAdmin _mongoAdmin = new(home.Cli, () => home.Backup);

    /// <summary>
    /// The variables a MongoDB database gives its app besides its own (DATABASE_URL): its URL again under the names MongoDB's
    /// drivers and frameworks read. Only an app's first MongoDB database gives them, and never a name another of its
    /// databases' variables has.
    /// </summary>
    public static readonly IReadOnlyList<string> MongoVariableNames = ["MONGODB_URI", "MONGO_URL", "DATABASE_URL"];

    /// <summary>Why an app on a server gets no MongoDB database (yet).</summary>
    public const string MongoOnServerRefusal =
        "MongoDB databases are for apps on this host for now: an app on a server can't get one from here. Give it a MongoDB elsewhere in its variables.";

    /// <summary>What Add a database says when there's no MongoDB server to put it on.</summary>
    public const string NoMongoServer = "There's no MongoDB server for it yet. Create one in Settings › Databases, or choose one there.";

    // An app's first MongoDB database, which gives MongoVariableNames.
    private static ManagedDatabase? FirstMongo(IEnumerable<ManagedDatabase> rows) => rows.Where(r => r.Kind == DatabaseKind.MongoDb).OrderBy(r => r.Id).FirstOrDefault();

    // The names the row gives besides its variable: none unless it's the app's first MongoDB database, never another row's variable.
    private static IEnumerable<string> MongoPartNames(ManagedDatabase row, IReadOnlyCollection<ManagedDatabase> all) =>
        FirstMongo(all)?.Id != row.Id ? []
            : MongoVariableNames.Where(n => !string.Equals(n, row.Variable, StringComparison.OrdinalIgnoreCase)
                                            && !all.Any(r => r.Id != row.Id && string.Equals(r.Variable, n, StringComparison.OrdinalIgnoreCase)));

    // ---- Reading ----

    private async Task ListMongoAsync(string serverName, IReadOnlyList<ManagedDatabase> group, bool sizes, List<DatabaseView> views, CancellationToken ct)
    {
        if (mongoServers is null)
        {
            foreach (var r in group) views.Add(View(r, r.Server, null, "Gitberth can't reach MongoDB servers from here."));
            return;
        }
        var (server, login) = await mongoServers.LoginAsync(serverName, ct);
        var size = sizes && login is not null ? await _mongoAdmin.SizesAsync(login, group.Select(r => r.Name).ToList(), ct) : null;
        var problem = server is null ? $"There's no MongoDB server called {serverName} any more." : server.Problem;
        foreach (var r in group)
        {
            var known = size is not null && size.TryGetValue(r.Name, out var s) ? s : ((long, bool)?)null;
            views.Add(View(r, login?.Alias ?? server?.Alias ?? r.Server, known?.Item1,
                problem ?? (size is { Count: > 0 } && known is { Item2: false } ? $"{serverName} has no user {r.Role ?? r.Name} for {r.Name} any more." : null)));
        }
    }

    // A MongoDB database's connection string: the server's name on the shared network (its alias), its port, the database's
    // own user, password and name, the user kept in that database.
    private async Task<string> MongoUrlAsync(ManagedDatabase row, CancellationToken ct)
    {
        var (host, _) = await MySqlAddressAsync(row.Server, ct);
        return DatabaseUrls.Mongo(row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), host, MongoScripts.Port, row.Name);
    }

    /// <summary>What the app's first MongoDB database gives it besides its own variable: <see cref="MongoVariableNames"/>, less names taken.</summary>
    private async Task<IReadOnlyList<ProvidedVariable>> MongoValuesAsync(IReadOnlyList<ManagedDatabase> rows, IReadOnlyList<ProvidedVariable> given, CancellationToken ct,
        string? url = null)
    {
        if (FirstMongo(rows) is not { } first) return [];
        var taken = given.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(rows.Where(r => r.Id != first.Id).Select(r => r.Variable));
        url ??= given.FirstOrDefault(v => v.Key == first.Variable)?.Value ?? await MongoUrlAsync(first, ct);
        return MongoParts(url, From(first), taken);
    }

    /// <summary>MONGODB_URI, MONGO_URL and DATABASE_URL, each the whole mongodb:// URL, less <paramref name="taken"/>.</summary>
    internal static IReadOnlyList<ProvidedVariable> MongoParts(string url, string from, IReadOnlySet<string> taken)
    {
        var password = DatabaseUrls.ParseMongo(url)?.Password ?? "";
        return MongoVariableNames.Where(n => !taken.Contains(n)).Select(n => new ProvidedVariable(n, url, from, password)).ToList();
    }

    // ---- Adding ----

    private async Task<Made> MakeMongoAsync(AppDefinition app, string variable, string? serverName, CancellationToken ct, string? wanted = null)
    {
        if (mongoServers is null) return new Made(null, "Gitberth can't make MongoDB databases here.");
        var server = serverName is { Length: > 0 } ? serverName : (await mongoServers.DefaultAsync(null, ct))?.Container;
        if (server is null) return new Made(null, NoMongoServer);
        var (found, login) = await mongoServers.LoginAsync(server, ct);
        if (login is null) return new Made(null, found is null ? $"There's no MongoDB server called {server}." : $"Gitberth can't use {server}: {found.Problem}");
        await _createGate.WaitAsync(ct);
        try
        {
            var name = DatabaseNames.ForApp(wanted is { Length: > 0 } && !MongoScripts.SystemDatabases.Contains(wanted) ? wanted : app.Slug, await MongoTakenAsync(login, ct), MongoScripts.MaxName);
            var password = NewPassword();
            if (await _mongoAdmin.CreateAsync(login, name, name, password, CancellationToken.None) is { } error) return new Made(null, error);
            return new Made(new ManagedDatabase
            {
                AppId = app.Id, Kind = DatabaseKind.MongoDb, Server = server, Name = name, Role = name,
                ProtectedPassword = protector.Protect(password), Variable = variable, Created = true,
            }, null);
        }
        finally
        {
            _createGate.Release();
        }
    }

    // Every name a MongoDB server has (its databases, its users and the databases they're kept in), and every name Gitberth keeps for it.
    private async Task<IReadOnlySet<string>> MongoTakenAsync(MongoLogin login, CancellationToken ct)
    {
        var taken = await _mongoAdmin.NamesAsync(login, ct);
        taken.UnionWith(MongoScripts.SystemDatabases);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var r in await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MongoDb && d.Server == login.Container).ToListAsync(ct))
        {
            taken.Add(r.Name);
            if (r.Role is { } role) taken.Add(role);
        }
        return taken;
    }

    // ---- Removing ----

    // A MongoDB database let go of: dropped with its user (deleteData, one Gitberth made), else left as it is. Null when done.
    private async Task<string?> LetGoMongoAsync(ManagedDatabase row, bool deleteData, CancellationToken ct)
    {
        if (!deleteData || !row.Created) return null;
        if (mongoServers is null) return $"Gitberth can't reach {row.Server} from here.";
        var (server, login) = await mongoServers.LoginAsync(row.Server, ct);
        if (login is null)
            return server is null ? $"There's no MongoDB server called {row.Server}, so {row.Name} can't be dropped." : $"Gitberth can't use {row.Server} now: {server.Problem}";
        return await _mongoAdmin.DropAsync(login, row.Name, row.Role, ct);
    }

    // A preview's MongoDB database dropped with its user. Null when done, else why not.
    private async Task<string?> DropMongoForPreviewAsync(ManagedDatabase row)
    {
        if (mongoServers is null) return "Gitberth can't reach its server";
        var (_, login) = await mongoServers.LoginAsync(row.Server, CancellationToken.None);
        return login is null ? $"Gitberth can't use {row.Server}" : await _mongoAdmin.DropAsync(login, row.Name, row.Role, CancellationToken.None);
    }

    // ---- Previews ----

    /// <summary>
    /// A preview's own MongoDB database for one of production's (its own on the same server, with a user of its own), empty or
    /// a copy of production's: production dumped as its own user, restored as the preview's, never as the admin. Kept as soon
    /// as it's made; a copy that didn't finish is taken back.
    /// </summary>
    private async Task<ManagedDatabase> MakePreviewMongoAsync(AppDefinition preview, AppDefinition parent, Source source, IReadOnlyList<Source> members, bool fork,
        string password, IDatabaseLog log, CancellationToken ct)
    {
        if (mongoServers is null) throw new InvalidOperationException("The preview's own database couldn't be made: Gitberth can't reach MongoDB servers from here.");
        var (server, login) = await mongoServers.LoginAsync(source.Server, ct);
        if (login is null)
            throw new InvalidOperationException($"The preview's own database couldn't be made: Gitberth can't use {source.Server}{(server?.Problem is { } p ? $" ({p.TrimEnd('.')})" : "")}.");
        var variables = Audit.AuditText.Join(members.Select(m => m.Variable).ToList());
        var copy = parent.PreviewDatabases == PreviewDatabaseMode.CopyOfProduction;
        var notCopied = copy && fork ? "the pull request comes from a fork, and its preview gets none of the app's secrets (its Previews settings)" : null;
        copy &= !fork;
        var own = members.FirstOrDefault(m => m.Own is not null)?.Own;
        if (copy && own is null)
        {
            notCopied = "production's database isn't one Gitberth keeps for the app";
            copy = false;
        }
        var row = new ManagedDatabase
        {
            AppId = preview.Id, Kind = DatabaseKind.MongoDb, Server = source.Server, ProtectedPassword = protector.Protect(password), Variable = source.Variable,
        };
        await _createGate.WaitAsync(ct);
        try
        {
            row.Name = row.Role = DatabaseNames.ForPreview(source.Production, preview.Slug, parent.Slug, await MongoTakenAsync(login, ct), MongoScripts.MaxName);
            log.Step(copy
                ? $"Making the preview's own MongoDB database {row.Name} on {source.Server}, a copy of production's {source.Production}, for {variables}"
                : $"Making the preview's own MongoDB database {row.Name} on {source.Server}, empty, for {variables}");
            if (notCopied is not null) log.Line($"Not a copy of production's {source.Production}: {notCopied}. The preview's database starts empty.");
            if (await _mongoAdmin.CreateAsync(login, row.Name, row.Role, password, CancellationToken.None) is { } error)
                throw new InvalidOperationException($"The preview's own database couldn't be made: {error}");
            await KeepAsync(row, copying: copy, empty: !copy);
        }
        finally
        {
            _createGate.Release();
        }
        IReadOnlyList<string> warnings = [];
        if (copy)
        {
            CopyResult result;
            try
            {
                result = await _mongoAdmin.CopyAsync(login, (own!.Name, own.Role ?? own.Name, protector.TryUnprotect(own.ProtectedPassword)), (row.Name, row.Role!, password), ct);
            }
            catch (Exception)
            {
                await TakeBackMongoAsync(login, row);
                throw;
            }
            if (!result.Ok)
            {
                await TakeBackMongoAsync(login, row);
                throw new InvalidOperationException($"Production's data couldn't be copied into the preview's database: {result.Error}");
            }
            await CopiedAsync(row);
            warnings = result.Warnings;
            foreach (var warning in warnings) log.Line("warning: " + warning);
            log.Line(warnings.Count == 0 ? $"Copied production's data into {row.Name}." : $"Copied production's data into {row.Name}, with what's said above left out.");
        }
        Audited("preview.database.created", parent,
            $"Made the preview {preview.Name}'s own MongoDB database {row.Name} on {row.Server} for {variables}, {(copy ? $"a copy of production's {source.Production}" : "empty")}.",
            row, Audit.AuditOutcome.Succeeded,
            [
                new("Variable", null, variables),
                new("Data", null, copy ? (warnings.Count == 0 ? "copied from production" : "copied from production, some documents left out")
                    : fork && notCopied is not null ? "empty: a fork's preview gets none of production's" : notCopied is null ? "empty" : "empty: production's may not be copied"),
            ],
            target: preview.Name);
        return row;
    }

    // A preview's MongoDB database whose copy didn't finish: dropped, then forgotten; one that can't be dropped stays marked.
    private async Task TakeBackMongoAsync(MongoLogin login, ManagedDatabase row)
    {
        if (await _mongoAdmin.DropAsync(login, row.Name, row.Role, CancellationToken.None) is { } error)
        {
            logger.LogWarning("Couldn't take back the preview's database {Database}: {Error}", row.Name, error);
            return;
        }
        await UnkeepAsync(row);
    }

    // ---- Import data ----

    /// <summary>Whether one of the app's MongoDB databases holds no collection or view yet; null when it can't be told.</summary>
    private async Task<bool?> IsMongoEmptyAsync(ManagedDatabase row, CancellationToken ct)
    {
        if (mongoServers is null) return null;
        var (_, login) = await mongoServers.LoginAsync(row.Server, ct);
        if (login is null) return null;
        var (count, _) = await _mongoAdmin.CollectionsAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), ct);
        return count is null ? null : count == 0;
    }

    // "3 collections or views", "1 collection or view".
    private static string MongoThings(long count) =>
        count == 1 ? "1 collection or view" : $"{count.ToString(CultureInfo.InvariantCulture)} collections or views";

    /// <summary>
    /// Copies another MongoDB's data into one of the app's MongoDB databases, from its connection string
    /// (<see cref="DatabaseUrls.ReadMongoSource"/>), as MySQL's import does: the source asked first (one that can't be reached
    /// is refused before anything changes), into an empty database or with <paramref name="replace"/> one whose contents are
    /// kept first in a file; mongodump reads the source inside the server's container and mongorestore writes as the
    /// database's own user. Under the app's database gate and lock, refused while it's being deployed.
    /// </summary>
    private async Task<ImportResult> ImportMongoAsync(int appId, int databaseId, string sourceUrl, bool replace, CancellationToken ct)
    {
        var (source, refusal) = DatabaseUrls.ReadMongoSource(sourceUrl);
        if (source is null) return Refused(refusal ?? DatabaseUrls.NotMongo);
        return await UnderImportLocksAsync(appId, databaseId, replace, (app, row) => ImportMongoLockedAsync(app, row, source, replace, ct), ct, DatabaseKind.MongoDb);
    }

    private async Task<(MongoServer? Server, MongoLogin? Login, ImportResult? Refusal)> MongoLoginForImportAsync(ManagedDatabase row, CancellationToken ct)
    {
        if (mongoServers is null) return (null, null, Refused($"Gitberth can't reach {row.Server} from here."));
        var (server, login) = await mongoServers.LoginAsync(row.Server, ct);
        if (server is null || login is null)
            return (server, null, Refused(server is null ? $"There's no MongoDB server called {row.Server} any more." : $"Gitberth can't use {row.Server} now: {server.Problem}"));
        return (server, login, null);
    }

    private async Task<ImportResult> ImportMongoLockedAsync(AppDefinition app, ManagedDatabase row, MongoSource source, bool replace, CancellationToken ct)
    {
        var (server, login, refused) = await MongoLoginForImportAsync(row, ct);
        if (refused is not null) return refused;
        if (source.Database == row.Name && server!.Names.Contains(source.Host, StringComparer.OrdinalIgnoreCase))
            return Refused($"That's {row.Name}'s own connection string: give the one of the database to copy from.");
        if (!source.Srv && MongoServerItself(server!, source.Host))
            return Refused($"{source.Host} would be {row.Server} itself, where the copy runs: give the address the database is reached at from this host.");

        (string? Version, IReadOnlyList<string> Databases, long Collections, string? Error) probe;
        using (var ask = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ask.CancelAfter(SourceWait);
            try
            {
                probe = await _mongoAdmin.SourceVersionAsync(login!, source, ask.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                probe = (null, [], 0, $"it didn't answer within {SourceWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} seconds");
            }
        }
        if (probe.Version is null) return MongoFailed(app, row, source, replace, null, MongoReachText(source, probe.Error ?? "mongosh failed"));
        // A connection string that names no database copies the one its user has there.
        if (source.Database.Length == 0)
        {
            if (probe.Databases.Count != 1)
                return Refused(probe.Databases.Count == 0
                    ? $"Its connection string names no database, and its user has none to copy at {source.Host}: add the database after the host (…/shop)."
                    : $"Its connection string names no database, and its user has {probe.Databases.Count.ToString(CultureInfo.InvariantCulture)} at {source.Host} ({string.Join(", ", probe.Databases)}): add the one to copy after the host (…/{probe.Databases[0]}).");
            source = source with { Database = probe.Databases[0] };
        }

        var password = protector.TryUnprotect(row.ProtectedPassword);
        var (count, unread) = await _mongoAdmin.CollectionsAsync(login!, row.Name, row.Role ?? row.Name, password, ct);
        if (count is null) return MongoFailed(app, row, source, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {MongoThings(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");
        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyMongoForImportAsync(login!, row, ct);
            if (problem is not null) return MongoFailed(app, row, source, replace, keptIn, problem);
            kept = keptIn;
        }
        var result = await _mongoAdmin.ImportAsync(login!, source, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await _mongoAdmin.CollectionsAsync(login!, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return MongoFailed(app, row, source, replace, kept,
                $"The data couldn't be copied from {source.Host}: {(result.Error ?? "the restore failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var message = (replace ? $"Replaced what {row.Name} held with the data from {source.Host}" : $"Copied the data from {source.Host} into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : ", without what's said below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported data into {App}'s database {Database} on {Server} from {Host}", app.Slug, row.Name, row.Server, source.Host);
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from {source.Host}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some documents left out")}.",
            row, Audit.AuditOutcome.Succeeded, MongoImportChanges(source, replace, kept, result.Warnings.Count == 0 ? "copied" : "copied, some documents left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    // An uploaded mongodump archive into one of the app's MongoDB databases, as MySQL's uploaded dump goes into its database.
    private async Task<ImportResult> ImportMongoDumpLockedAsync(AppDefinition app, ManagedDatabase row, UploadedDump dump, bool replace, CancellationToken ct)
    {
        var (_, login, refused) = await MongoLoginForImportAsync(row, ct);
        if (refused is not null) return refused;
        var path = Path.Combine(DumpDir(dump.Id), DumpFile);
        var head = new byte[16];
        int read;
        await using (var peek = File.OpenRead(path)) read = await peek.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var format = MongoArchive.Sniff(head.AsSpan(0, read));
        if (format == MongoArchiveFormat.None) return Refused($"{dump.Name} isn't a mongodump archive: make one with mongodump --archive (add --gzip to make it smaller).");
        var gzip = format == MongoArchiveFormat.GzipArchive;
        List<string>? databases;
        await using (var file = File.OpenRead(path)) databases = MongoArchive.Databases(file, gzip);
        if (databases is null) return Refused($"{dump.Name} isn't a whole mongodump archive: its first part, which names its collections, can't be read.");
        var own = databases.Where(d => !MongoScripts.SystemDatabases.Contains(d)).ToList();
        if (own.Count == 0) return Refused($"{dump.Name} holds no database of its own (only the server's: {string.Join(", ", databases)}).");
        if (own.Count > 1)
            return Refused($"{dump.Name} holds {own.Count.ToString(CultureInfo.InvariantCulture)} databases ({string.Join(", ", own)}): upload one database's archive (mongodump --db <name> --archive).");
        var from = own[0];
        var password = protector.TryUnprotect(row.ProtectedPassword);
        var (count, unread) = await _mongoAdmin.CollectionsAsync(login!, row.Name, row.Role ?? row.Name, password, ct);
        if (count is null) return MongoDumpFailed(app, row, dump, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {MongoThings(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");
        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyMongoForImportAsync(login!, row, ct);
            if (problem is not null) return MongoDumpFailed(app, row, dump, replace, keptIn, problem);
            kept = keptIn;
        }
        CopyResult result;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            result = await _mongoAdmin.LoadArchiveAsync(login!, row.Name, row.Role ?? row.Name, password, from, gzip, file, CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await _mongoAdmin.CollectionsAsync(login!, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return MongoDumpFailed(app, row, dump, replace, kept,
                $"{dump.Name} couldn't be loaded: {(result.Error ?? "it failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var message = (replace ? $"Replaced what {row.Name} held with {dump.Name} (its database {from})" : $"Loaded {dump.Name} (its database {from}) into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : ", without what's said below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported an uploaded archive ({Size}) into {App}'s database {Database} on {Server}", DumpFiles.Size(dump.Size), app.Slug, row.Name, row.Server);
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from an uploaded file {dump.Name}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some documents left out")}.",
            row, Audit.AuditOutcome.Succeeded, MongoDumpChanges(dump, gzip, replace, kept, result.Warnings.Count == 0 ? "loaded" : "loaded, some documents left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    // Replace's first part for MongoDB: what the database holds kept in a file (as its own user), then the database dropped (its user stays).
    private async Task<(string? Kept, string? Problem)> EmptyMongoForImportAsync(MongoLogin login, ManagedDatabase row, CancellationToken ct)
    {
        var (kept, notKept) = await _mongoAdmin.KeepAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), KeptDumpPath(row, DateTime.UtcNow), ct);
        if (kept is null)
            return (null, $"Gitberth couldn't keep a copy of what {row.Name} holds, so nothing of it changed: {(notKept ?? "the dump failed").TrimEnd('.')}.");
        var remade = await _mongoAdmin.RemakeAsync(login, row.Name);
        return remade is null ? (kept, null) : (kept, $"{row.Name} couldn't be emptied: {remade.TrimEnd('.')}. What it held is {KeptIn(kept)}.");
    }

    // Whether an import's source host is the server the copy runs in: a loopback name or address, or one of its own names or addresses.
    private static bool MongoServerItself(MongoServer server, string host)
    {
        var name = host.TrimEnd('.');
        if (LoopbackNames.Contains(name) || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || server.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
            return true;
        if (!System.Net.IPAddress.TryParse(name, out var literal)) return false;
        var own = (server.Addresses ?? []).Select(a => System.Net.IPAddress.TryParse(a, out var ip) ? ip : null).OfType<System.Net.IPAddress>().ToList();
        return LoopbackOrUnspecified(literal) || own.Contains(literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal);
    }

    private static string MongoReachText(MongoSource source, string error) =>
        $"Gitberth couldn't reach the source at {source.Host}: {error.TrimEnd('.')}."
        + (error.Contains("TLS", StringComparison.OrdinalIgnoreCase) || error.Contains("SSL", StringComparison.OrdinalIgnoreCase) || error.Contains("certificate", StringComparison.OrdinalIgnoreCase)
            ? " If it has no TLS (on your own network, say), add ?tls=false to its connection string."
            : error.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
                ? " Check the user and password, and authSource= when the user is kept in another database (Atlas's are in admin)."
                : "");

    private ImportResult MongoFailed(AppDefinition app, ManagedDatabase row, MongoSource source, bool replace, string? kept, string message)
    {
        var clean = MongoAdmin.Scrub(message, source);
        if (source.User is { Length: >= 2 } user) clean = clean.Replace($"'{user}'", $"'{Security.Masking.Mask}'", StringComparison.Ordinal);
        logger.LogWarning("Importing data into {App}'s database {Database} from {Host}: {Error}", app.Slug, row.Name, source.Host, clean);
        Audited("app.database.imported", app, $"Couldn't import data into {app.Name}'s database {row.Name} from {source.Host}: {clean.TrimEnd('.')}.",
            row, Audit.AuditOutcome.Failed, MongoImportChanges(source, replace, kept, "not copied"));
        return new ImportResult(false, MongoAdmin.Scrub(message, source), []);
    }

    private ImportResult MongoDumpFailed(AppDefinition app, ManagedDatabase row, UploadedDump dump, bool replace, string? kept, string message)
    {
        logger.LogWarning("Importing an uploaded archive into {App}'s database {Database}: {Error}", app.Slug, row.Name, message);
        Audited("app.database.imported", app, $"Couldn't import data into {app.Name}'s database {row.Name} from an uploaded file {dump.Name}: {message.TrimEnd('.')}.",
            row, Audit.AuditOutcome.Failed, MongoDumpChanges(dump, false, replace, kept, "not loaded"));
        return new ImportResult(false, message, []);
    }

    private static IReadOnlyList<Audit.AuditChange> MongoImportChanges(MongoSource source, bool replace, string? kept, string data) =>
    [
        new("Source", null, source.Host), new("Replace", null, replace ? "yes" : "no"), new("Data", null, data),
        .. kept is not null ? new[] { new Audit.AuditChange("Kept", null, kept) } : [],
    ];

    private static IReadOnlyList<Audit.AuditChange> MongoDumpChanges(UploadedDump dump, bool gzip, bool replace, string? kept, string data) =>
    [
        new("File", null, dump.Name), new("Format", null, gzip ? "gzipped mongodump archive" : "mongodump archive"), new("Size", null, DumpFiles.Size(dump.Size)),
        new("Replace", null, replace ? "yes" : "no"), new("Data", null, data),
        .. kept is not null ? new[] { new Audit.AuditChange("Kept", null, kept) } : [],
    ];
}
