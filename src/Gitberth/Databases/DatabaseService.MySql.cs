using System.Globalization;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

// MySQL and MariaDB: an app's own database and a user that reaches only it, on a MySQL or MariaDB server of this host
// (MySqlServers), as a Postgres database is on a Postgres server. Its connection string goes in the app's variable
// (DATABASE_URL), with MySQL's parts beside it (MYSQL_URL, MYSQL_HOST…); previews get their own, empty or a copy of
// production's; Import data copies another MySQL's data in, from its connection string or an uploaded dump. Apps on a
// server don't get one yet (refused, as file storage is).
public sealed partial class DatabaseService
{
    private readonly MySqlAdmin _mysqlAdmin = new(home.Cli, () => home.Backup);

    /// <summary>
    /// The variables a MySQL or MariaDB database gives its app besides its own (DATABASE_URL): its whole URL again and its
    /// parts, the names MySQL's images and many frameworks read. Only an app's first MySQL or MariaDB database gives them,
    /// and never a name another of its databases' variables has.
    /// </summary>
    public static readonly IReadOnlyList<string> MySqlVariableNames = ["MYSQL_URL", "MYSQL_HOST", "MYSQL_PORT", "MYSQL_USER", "MYSQL_PASSWORD", "MYSQL_DATABASE"];

    /// <summary>Why an app on a server gets no MySQL or MariaDB database (yet).</summary>
    public static string MySqlOnServerRefusal(DatabaseKind kind) =>
        $"{MySqlSql.Word(kind)} databases are for apps on this host for now: an app on a server can't get one from here. Give it a {MySqlSql.Word(kind)} elsewhere in its variables.";

    /// <summary>What Add a database says when there's no server of the kind to put it on.</summary>
    public static string NoMySqlServer(DatabaseKind kind) =>
        $"There's no {MySqlSql.Word(kind)} server for it yet. Create one in Settings › Databases, or choose one there.";

    // An app's first MySQL or MariaDB database, which gives MySqlVariableNames.
    private static ManagedDatabase? FirstMySql(IEnumerable<ManagedDatabase> rows) => rows.Where(r => MySqlSql.IsMySql(r.Kind)).OrderBy(r => r.Id).FirstOrDefault();

    // The names of MySQL's parts the row gives: none unless it's the app's first MySQL database, never another row's variable.
    private static IEnumerable<string> MySqlPartNames(ManagedDatabase row, IReadOnlyCollection<ManagedDatabase> all) =>
        FirstMySql(all)?.Id != row.Id ? []
            : MySqlVariableNames.Where(n => n != row.Variable && !all.Any(r => r.Id != row.Id && string.Equals(r.Variable, n, StringComparison.OrdinalIgnoreCase)));

    // ---- Reading ----

    private async Task ListMySqlAsync(DatabaseKind kind, string serverName, IReadOnlyList<ManagedDatabase> group, bool sizes, List<DatabaseView> views, CancellationToken ct)
    {
        if (mysqlServers is null)
        {
            foreach (var r in group) views.Add(View(r, r.Server, null, $"Gitberth can't reach {MySqlSql.Word(kind)} servers from here."));
            return;
        }
        var (server, login) = await mysqlServers.LoginAsync(serverName, ct);
        var size = sizes && login is not null ? await _mysqlAdmin.SizesAsync(login, group.Select(r => r.Name).ToList(), ct) : null;
        var problem = server is null ? $"There's no {MySqlSql.Word(kind)} server called {serverName} any more." : server.Problem;
        foreach (var r in group)
            views.Add(View(r, login?.Alias ?? server?.Alias ?? r.Server, size is not null && size.TryGetValue(r.Name, out var bytes) ? bytes : null,
                problem ?? (size is not null && !size.ContainsKey(r.Name) ? $"{serverName} has no database {r.Name} any more." : null)));
    }

    // A MySQL database's connection string: the server's name on the shared network (its alias), its port, the database's
    // own user, password and name.
    private async Task<string> MySqlUrlAsync(ManagedDatabase row, CancellationToken ct)
    {
        var (host, port) = await MySqlAddressAsync(row.Server, ct);
        return DatabaseUrls.MySql(row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), host, port, row.Name);
    }

    // Where apps reach a MySQL server: its alias on the shared network (its name when it has none there), and 3306.
    private async Task<(string Host, int Port)> MySqlAddressAsync(string container, CancellationToken ct)
    {
        var details = (await _docker.InspectContainersAsync([container], ct)).FirstOrDefault();
        if (details is null) return (container, MySqlSql.Port);
        var shared = details.Networks.FirstOrDefault(n => n.Name == options.Network);
        var alias = shared?.Aliases.FirstOrDefault(a => a.Length > 0 && a != details.Name && !(a.Length == 12 && a.All(char.IsAsciiHexDigitLower))) ?? details.Name;
        return (alias, MySqlSql.Port);
    }

    /// <summary>
    /// What the app's first MySQL or MariaDB database gives it besides its own variable: <see cref="MySqlVariableNames"/>, its
    /// URL and parts, less names another of its databases' variables has (or one given already).
    /// </summary>
    private async Task<IReadOnlyList<ProvidedVariable>> MySqlValuesAsync(IReadOnlyList<ManagedDatabase> rows, IReadOnlyList<ProvidedVariable> given, CancellationToken ct,
        string? url = null)
    {
        if (FirstMySql(rows) is not { } first) return [];
        var taken = given.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(rows.Where(r => r.Id != first.Id).Select(r => r.Variable));
        url ??= given.FirstOrDefault(v => v.Key == first.Variable)?.Value ?? await MySqlUrlAsync(first, ct);
        return MySqlParts(url, From(first), taken);
    }

    /// <summary>MYSQL_URL, MYSQL_HOST, MYSQL_PORT, MYSQL_USER, MYSQL_PASSWORD and MYSQL_DATABASE from a mysql:// URL, less <paramref name="taken"/>.</summary>
    internal static IReadOnlyList<ProvidedVariable> MySqlParts(string url, string from, IReadOnlySet<string> taken)
    {
        if (DatabaseUrls.ParseMySql(url) is not { } parts) return [];
        var password = parts.Password ?? "";
        var list = new List<ProvidedVariable>
        {
            new("MYSQL_URL", url, from, password),
            new("MYSQL_HOST", parts.Host, from, Secret: false),
            new("MYSQL_PORT", (parts.Port ?? MySqlSql.Port).ToString(CultureInfo.InvariantCulture), from, Secret: false),
            new("MYSQL_USER", parts.User ?? "", from, Secret: false),
            new("MYSQL_PASSWORD", password, from, password),
            new("MYSQL_DATABASE", parts.Database ?? "", from, Secret: false),
        };
        return list.Where(v => !taken.Contains(v.Key)).ToList();
    }

    /// <summary>
    /// Once after the update that escapes the names in grants (the security review of 2026-12-21): the users of every app's
    /// and preview's MySQL or MariaDB database on a server here whose grant names their database as a pattern (_ and % are
    /// wildcards in a grant, so `api_2`.* reached apiv2 too) get one on the name alone, and the pattern's goes. Each server
    /// changed is said in the log. How many servers are still to do (not running, or they refused): 0 when it's done.
    /// </summary>
    public async Task<int> EscapeMySqlGrantsAsync(CancellationToken ct)
    {
        if (mysqlServers is null) return 0;
        List<ManagedDatabase> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MySql || d.Kind == DatabaseKind.MariaDb).ToListAsync(ct);
        var left = 0;
        foreach (var group in rows.GroupBy(r => r.Server, StringComparer.Ordinal))
        {
            var (server, login) = await mysqlServers.LoginAsync(group.Key, ct);
            // A server that's gone has nothing left to change.
            if (server is null) continue;
            if (login is null)
            {
                left++;
                logger.LogInformation("The grants of the databases on {Server} are checked once Gitberth can use it: {Problem}", group.Key, server.Problem);
                continue;
            }
            var (changed, error) = await _mysqlAdmin.EscapeGrantsAsync(login, group.Select(r => (r.Name, r.Role ?? r.Name)).ToList(), ct);
            if (error is not null)
            {
                left++;
                logger.LogWarning("The grants of the databases on {Server} couldn't be checked: {Error}", group.Key, error);
                continue;
            }
            if (changed.Count > 0)
                logger.LogInformation("{Server}: the users of {Databases} now have their own database alone, not every database whose name fits it (_ and % are wildcards in a grant)",
                    group.Key, string.Join(", ", changed));
        }
        return left;
    }

    // ---- Adding ----

    private async Task<Made> MakeMySqlAsync(AppDefinition app, DatabaseKind kind, string variable, string? serverName, CancellationToken ct)
    {
        if (mysqlServers is null) return new Made(null, $"Gitberth can't make {MySqlSql.Word(kind)} databases here.");
        var server = serverName is { Length: > 0 } ? serverName : (await mysqlServers.DefaultAsync(kind, null, ct))?.Container;
        if (server is null) return new Made(null, NoMySqlServer(kind));
        var (found, login) = await mysqlServers.LoginAsync(server, ct);
        if (login is null) return new Made(null, found is null ? $"There's no {MySqlSql.Word(kind)} server called {server}." : $"Gitberth can't use {server}: {found.Problem}");
        if (login.Kind != kind) return new Made(null, $"{server} is a {MySqlSql.Word(login.Kind)} server, not a {MySqlSql.Word(kind)} one.");
        await _createGate.WaitAsync(ct);
        try
        {
            var name = DatabaseNames.ForApp(app.Slug, await MySqlTakenAsync(login, ct), MySqlSql.MaxName);
            var password = NewPassword();
            if (await _mysqlAdmin.CreateAsync(login, name, name, password, CancellationToken.None) is { } error) return new Made(null, error);
            return new Made(new ManagedDatabase
            {
                AppId = app.Id, Kind = kind, Server = server, Name = name, Role = name,
                ProtectedPassword = protector.Protect(password), Variable = variable, Created = true,
            }, null);
        }
        finally
        {
            _createGate.Release();
        }
    }

    // Every name a MySQL server has, and every name Gitberth keeps for it.
    private async Task<IReadOnlySet<string>> MySqlTakenAsync(MySqlLogin login, CancellationToken ct)
    {
        var taken = await _mysqlAdmin.NamesAsync(login, ct);
        taken.UnionWith(MySqlSql.SystemDatabases);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var r in await db.ManagedDatabases.AsNoTracking().Where(d => (d.Kind == DatabaseKind.MySql || d.Kind == DatabaseKind.MariaDb) && d.Server == login.Container).ToListAsync(ct))
        {
            taken.Add(r.Name);
            if (r.Role is { } role) taken.Add(role);
        }
        return taken;
    }

    // ---- Removing ----

    // A MySQL database let go of: dropped with its user (deleteData, one Gitberth made), else left as it is. Null when done.
    private async Task<string?> LetGoMySqlAsync(ManagedDatabase row, bool deleteData, CancellationToken ct)
    {
        if (!deleteData || !row.Created) return null;
        if (mysqlServers is null) return $"Gitberth can't reach {row.Server} from here.";
        var (server, login) = await mysqlServers.LoginAsync(row.Server, ct);
        if (login is null)
            return server is null ? $"There's no {MySqlSql.Word(row.Kind)} server called {row.Server}, so {row.Name} can't be dropped." : $"Gitberth can't use {row.Server} now: {server.Problem}";
        return await _mysqlAdmin.DropAsync(login, row.Name, row.Role, ct);
    }

    // A preview's database dropped with its user or role, whatever its kind. Null when done, else why not.
    private async Task<string?> DropForPreviewAsync(ManagedDatabase row)
    {
        if (row.Kind == DatabaseKind.MongoDb) return await DropMongoForPreviewAsync(row);
        if (MySqlSql.IsMySql(row.Kind))
        {
            if (mysqlServers is null) return "Gitberth can't reach its server";
            var (_, my) = await mysqlServers.LoginAsync(row.Server, CancellationToken.None);
            return my is null ? $"Gitberth can't use {row.Server}" : await _mysqlAdmin.DropAsync(my, row.Name, row.Role, CancellationToken.None);
        }
        var (_, login) = await servers.LoginAsync(row.Server, CancellationToken.None);
        return login is null ? $"Gitberth can't use {row.Server}" : await _admin.DropAsync(login, row.Name, row.Role, CancellationToken.None);
    }

    // ---- Previews ----

    /// <summary>
    /// A preview's own MySQL or MariaDB database for one of production's (its own on the same server, with a user of its
    /// own), empty or a copy of production's: production read as its own user, the copy written as the preview's, never as
    /// root, its DEFINER clauses out so what it made is the preview's user's. Kept as soon as it's made; a copy that didn't
    /// finish is taken back.
    /// </summary>
    private async Task<ManagedDatabase> MakePreviewMySqlAsync(AppDefinition preview, AppDefinition parent, Source source, IReadOnlyList<Source> members, bool fork,
        string password, IDatabaseLog log, CancellationToken ct)
    {
        var word = MySqlSql.Word(source.Kind);
        if (mysqlServers is null) throw new InvalidOperationException($"The preview's own database couldn't be made: Gitberth can't reach {word} servers from here.");
        var (server, login) = await mysqlServers.LoginAsync(source.Server, ct);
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
            AppId = preview.Id, Kind = source.Kind, Server = source.Server, ProtectedPassword = protector.Protect(password), Variable = source.Variable,
        };
        await _createGate.WaitAsync(ct);
        try
        {
            row.Name = row.Role = DatabaseNames.ForPreview(source.Production, preview.Slug, parent.Slug, await MySqlTakenAsync(login, ct), MySqlSql.MaxName);
            log.Step(copy
                ? $"Making the preview's own {word} database {row.Name} on {source.Server}, a copy of production's {source.Production}, for {variables}"
                : $"Making the preview's own {word} database {row.Name} on {source.Server}, empty, for {variables}");
            if (notCopied is not null) log.Line($"Not a copy of production's {source.Production}: {notCopied}. The preview's database starts empty.");
            if (await _mysqlAdmin.CreateAsync(login, row.Name, row.Role, password, CancellationToken.None) is { } error)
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
                result = await _mysqlAdmin.CopyAsync(login, (own!.Name, own.Role ?? own.Name, protector.TryUnprotect(own.ProtectedPassword)), (row.Name, row.Role!, password), ct);
            }
            catch (Exception)
            {
                await TakeBackMySqlAsync(login, row);
                throw;
            }
            if (!result.Ok)
            {
                await TakeBackMySqlAsync(login, row);
                throw new InvalidOperationException($"Production's data couldn't be copied into the preview's database: {result.Error}");
            }
            await CopiedAsync(row);
            warnings = result.Warnings;
            foreach (var warning in warnings) log.Line("warning: " + warning);
            log.Line(warnings.Count == 0 ? $"Copied production's data into {row.Name}." : $"Copied production's data into {row.Name}, with what's said above left out.");
        }
        Audited("preview.database.created", parent,
            $"Made the preview {preview.Name}'s own {word} database {row.Name} on {row.Server} for {variables}, {(copy ? $"a copy of production's {source.Production}" : "empty")}.",
            row, Audit.AuditOutcome.Succeeded,
            [
                new("Variable", null, variables),
                new("Data", null, copy ? (warnings.Count == 0 ? "copied from production" : "copied from production, some objects left out")
                    : fork && notCopied is not null ? "empty: a fork's preview gets none of production's" : notCopied is null ? "empty" : "empty: production's may not be copied"),
            ],
            target: preview.Name);
        return row;
    }

    // A preview's MySQL database whose copy didn't finish: dropped, then forgotten; one that can't be dropped stays marked.
    private async Task TakeBackMySqlAsync(MySqlLogin login, ManagedDatabase row)
    {
        if (await _mysqlAdmin.DropAsync(login, row.Name, row.Role, CancellationToken.None) is { } error)
        {
            logger.LogWarning("Couldn't take back the preview's database {Database}: {Error}", row.Name, error);
            return;
        }
        await UnkeepAsync(row);
    }

    // ---- Import data ----

    /// <summary>Whether one of the app's MySQL databases holds no table or view yet; null when it can't be told.</summary>
    private async Task<bool?> IsMySqlEmptyAsync(ManagedDatabase row, CancellationToken ct)
    {
        if (mysqlServers is null) return null;
        var (_, login) = await mysqlServers.LoginAsync(row.Server, ct);
        if (login is null) return null;
        var (count, _) = await _mysqlAdmin.TablesAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), ct);
        return count is null ? null : count == 0;
    }

    // "3 tables or views", "1 table or view".
    private static string MySqlThings(long count) =>
        count == 1 ? "1 table or view" : $"{count.ToString(CultureInfo.InvariantCulture)} tables or views";

    /// <summary>
    /// Copies another MySQL's data into one of the app's MySQL or MariaDB databases, from its connection string
    /// (<see cref="DatabaseUrls.ReadMySqlSource"/>), as Postgres's import does: the source asked its version first (one that
    /// can't be reached is refused before anything changes), into an empty database or with <paramref name="replace"/> one
    /// whose contents are kept first in a file; the dump read inside the server's container and loaded as the database's own
    /// user, through <see cref="MySqlDumpFilter"/>. Under the app's database gate and lock, refused while it's being deployed.
    /// </summary>
    private async Task<ImportResult> ImportMySqlAsync(int appId, int databaseId, string sourceUrl, bool replace, CancellationToken ct)
    {
        var (source, refusal) = DatabaseUrls.ReadMySqlSource(sourceUrl);
        if (source is null) return Refused(refusal ?? DatabaseUrls.NotMySql);
        return await UnderImportLocksAsync(appId, databaseId, replace, (app, row) => ImportMySqlLockedAsync(app, row, source, replace, ct), ct);
    }

    // The app's gate and lock, the row checked: what an import of either kind runs under.
    private async Task<ImportResult> UnderImportLocksAsync(int appId, int databaseId, bool replace, Func<AppDefinition, ManagedDatabase, Task<ImportResult>> run, CancellationToken ct,
        DatabaseKind? kind = null)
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
            if (kind == DatabaseKind.MongoDb ? row.Kind != DatabaseKind.MongoDb : !MySqlSql.IsMySql(row.Kind))
                return Refused($"{row.Name} isn't a {(kind == DatabaseKind.MongoDb ? "MongoDB" : "MySQL or MariaDB")} database.");
            if (app.OnServer) return Refused($"{row.Name} runs on {ServerNameOf(app)}: data is imported into a database on this host's servers.");
            if (replace && !row.Created) return Refused($"Gitberth didn't make {row.Name}, so it never empties it: data goes into it only while it's empty.");
            using (appLocks is null ? null : await appLocks.AcquireAsync(app.Id, ct))
            {
                if (await DeployingAsync(app.Id, ct))
                    return Refused($"{app.Name} is being deployed: import the data once its deploy is done, so its release command can't reach the database meanwhile.");
                return await run(app, row);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(MySqlServer? Server, MySqlLogin? Login, ImportResult? Refusal)> MySqlLoginForImportAsync(ManagedDatabase row, CancellationToken ct)
    {
        if (mysqlServers is null) return (null, null, Refused($"Gitberth can't reach {row.Server} from here."));
        var (server, login) = await mysqlServers.LoginAsync(row.Server, ct);
        if (server is null || login is null)
            return (server, null, Refused(server is null ? $"There's no {MySqlSql.Word(row.Kind)} server called {row.Server} any more." : $"Gitberth can't use {row.Server} now: {server.Problem}"));
        return (server, login, null);
    }

    private async Task<ImportResult> ImportMySqlLockedAsync(AppDefinition app, ManagedDatabase row, MySqlSource source, bool replace, CancellationToken ct)
    {
        var (server, login, refused) = await MySqlLoginForImportAsync(row, ct);
        if (refused is not null) return refused;
        if (source.Database == row.Name && server!.Names.Contains(source.Host, StringComparer.OrdinalIgnoreCase))
            return Refused($"That's {row.Name}'s own connection string: give the one of the database to copy from.");
        if (await MySqlServerItselfAsync(server!, source.Host))
            return Refused($"{source.Host} would be {row.Server} itself, where the copy runs: give the address the database is reached at from this host.");

        (string? Version, string? Error) probe;
        using (var ask = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ask.CancelAfter(SourceWait);
            try
            {
                probe = await _mysqlAdmin.SourceVersionAsync(login!, source, ask.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                probe = (null, $"it didn't answer within {SourceWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} seconds");
            }
        }
        if (probe.Version is null) return MySqlFailed(app, row, source, replace, null, MySqlReachText(source, probe.Error ?? "the client failed"));

        var password = protector.TryUnprotect(row.ProtectedPassword);
        var (count, unread) = await _mysqlAdmin.TablesAsync(login!, row.Name, row.Role ?? row.Name, password, ct);
        if (count is null) return MySqlFailed(app, row, source, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {MySqlThings(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");
        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyMySqlForImportAsync(login!, row, ct);
            if (problem is not null) return MySqlFailed(app, row, source, replace, keptIn, problem);
            kept = keptIn;
        }
        var result = await _mysqlAdmin.ImportAsync(login!, source, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await _mysqlAdmin.TablesAsync(login!, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return MySqlFailed(app, row, source, replace, kept,
                $"The data couldn't be copied from {source.Host}: {(result.Error ?? "the load failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var message = (replace ? $"Replaced what {row.Name} held with the data from {source.Host}" : $"Copied the data from {source.Host} into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : ", without what's said below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported data into {App}'s database {Database} on {Server} from {Host}", app.Slug, row.Name, row.Server, source.Host);
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from {source.Host}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some objects left out")}.",
            row, Audit.AuditOutcome.Succeeded, MySqlImportChanges(source, replace, kept, result.Warnings.Count == 0 ? "copied" : "copied, some objects left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    // An uploaded dump into one of the app's MySQL databases, as ImportDumpLockedAsync loads one into a Postgres.
    private async Task<ImportResult> ImportMySqlDumpLockedAsync(AppDefinition app, ManagedDatabase row, UploadedDump dump, bool replace, CancellationToken ct)
    {
        var (_, login, refused) = await MySqlLoginForImportAsync(row, ct);
        if (refused is not null) return refused;
        var path = Path.Combine(DumpDir(dump.Id), DumpFile);
        var head = new byte[512];
        int read;
        await using (var peek = File.OpenRead(path)) read = await peek.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var format = DumpFiles.Sniff(head.AsSpan(0, read));
        if (format is DumpFormat.Custom or DumpFormat.Tar)
            return Refused($"{dump.Name} is {DumpFiles.Words(format)}, which only Postgres reads: upload {MySqlSql.DumpTool(row.Kind)}'s SQL (.sql or .sql.gz).");
        var password = protector.TryUnprotect(row.ProtectedPassword);
        var (count, unread) = await _mysqlAdmin.TablesAsync(login!, row.Name, row.Role ?? row.Name, password, ct);
        if (count is null) return DumpFailed(app, row, dump, format, replace, null, $"Gitberth couldn't look into {row.Name}: {unread}.");
        if (count > 0 && !replace)
            return Refused($"{row.Name} isn't empty: it holds {MySqlThings(count.Value)}. Choose Replace what's there to empty it first (a copy of what it holds is kept).");
        string? kept = null;
        if (replace)
        {
            var (keptIn, problem) = await EmptyMySqlForImportAsync(login!, row, ct);
            if (problem is not null) return DumpFailed(app, row, dump, format, replace, keptIn, problem);
            kept = keptIn;
        }
        CopyResult result;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            result = await _mysqlAdmin.LoadDumpAsync(login!, row.Name, row.Role ?? row.Name, password, format, file, CancellationToken.None);
        if (!result.Ok)
        {
            var (now, _) = await _mysqlAdmin.TablesAsync(login!, row.Name, row.Role ?? row.Name, password, CancellationToken.None);
            var part = now is > 0 ? $" {row.Name} holds part of it now: import again with Replace what's there to start over." : "";
            return DumpFailed(app, row, dump, format, replace, kept,
                $"{dump.Name} couldn't be loaded: {(result.Error ?? "it failed").TrimEnd('.')}.{part}{(kept is null ? "" : $" What it held before is {KeptIn(kept)}.")}");
        }
        var message = (replace ? $"Replaced what {row.Name} held with {dump.Name}" : $"Loaded {dump.Name} into {row.Name}")
            + (result.Warnings.Count == 0 ? "." : ", without what's said below.")
            + (kept is null ? "" : $" What it held before is {KeptIn(kept)}.");
        logger.LogInformation("Imported an uploaded dump ({Format}, {Size}) into {App}'s database {Database} on {Server}", DumpFiles.Words(format), DumpFiles.Size(dump.Size), app.Slug, row.Name, row.Server);
        Audited("app.database.imported", app,
            $"Imported data into {app.Name}'s database {row.Name} from an uploaded file {dump.Name}{(replace ? ", replacing what it held" : "")}{(result.Warnings.Count == 0 ? "" : ", some objects left out")}.",
            row, Audit.AuditOutcome.Succeeded, DumpChanges(dump, format, replace, kept, result.Warnings.Count == 0 ? "loaded" : "loaded, some objects left out"));
        return new ImportResult(true, message, result.Warnings);
    }

    // Replace's first part for MySQL: what the database holds kept in a file (as its own user), then the database made again, empty.
    private async Task<(string? Kept, string? Problem)> EmptyMySqlForImportAsync(MySqlLogin login, ManagedDatabase row, CancellationToken ct)
    {
        var (kept, notKept) = await _mysqlAdmin.KeepAsync(login, row.Name, row.Role ?? row.Name, protector.TryUnprotect(row.ProtectedPassword), KeptDumpPath(row, DateTime.UtcNow), ct);
        if (kept is null)
            return (null, $"Gitberth couldn't keep a copy of what {row.Name} holds, so nothing of it changed: {(notKept ?? "the dump failed").TrimEnd('.')}.");
        var remade = await _mysqlAdmin.RemakeAsync(login, row.Name, row.Role);
        return remade is null ? (kept, null) : (kept, $"{row.Name} couldn't be emptied: {remade.TrimEnd('.')}. What it held is {KeptIn(kept)}.");
    }

    // Whether an import's source host is the server the copy runs in: a loopback name or address, or one of its own names or addresses.
    private static Task<bool> MySqlServerItselfAsync(MySqlServer server, string host)
    {
        var name = host.TrimEnd('.');
        if (LoopbackNames.Contains(name) || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || server.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
            return Task.FromResult(true);
        if (!System.Net.IPAddress.TryParse(name, out var literal)) return Task.FromResult(false);
        var own = (server.Addresses ?? []).Select(a => System.Net.IPAddress.TryParse(a, out var ip) ? ip : null).OfType<System.Net.IPAddress>().ToList();
        return Task.FromResult(LoopbackOrUnspecified(literal) || own.Contains(literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal));
    }

    private static string MySqlReachText(MySqlSource source, string error) =>
        $"Gitberth couldn't reach the source at {source.Host}: {error.TrimEnd('.')}."
        + (error.Contains("SSL", StringComparison.OrdinalIgnoreCase) || error.Contains("TLS", StringComparison.OrdinalIgnoreCase)
            ? " If it has no TLS (on your own network, say), add ?ssl-mode=DISABLED to its connection string."
            : "");

    private ImportResult MySqlFailed(AppDefinition app, ManagedDatabase row, MySqlSource source, bool replace, string? kept, string message)
    {
        logger.LogWarning("Importing data into {App}'s database {Database} from {Host}: {Error}", app.Slug, row.Name, source.Host, MySqlAdmin.Scrub(message, source, user: true));
        Audited("app.database.imported", app,
            $"Couldn't import data into {app.Name}'s database {row.Name} from {source.Host}: {MySqlAdmin.Scrub(message, source, user: true).TrimEnd('.')}.",
            row, Audit.AuditOutcome.Failed, MySqlImportChanges(source, replace, kept, "not copied"));
        return new ImportResult(false, message, []);
    }

    private static IReadOnlyList<Audit.AuditChange> MySqlImportChanges(MySqlSource source, bool replace, string? kept, string data) =>
    [
        new("Source", null, source.Host), new("Replace", null, replace ? "yes" : "no"), new("Data", null, data),
        .. kept is not null ? new[] { new Audit.AuditChange("Kept", null, kept) } : [],
    ];
}
