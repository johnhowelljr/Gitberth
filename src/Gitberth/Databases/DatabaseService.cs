using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

/// <summary>One of an app's databases, as its Databases section lists it.</summary>
/// <param name="Server">Postgres: the server's container; Redis: the app's Redis container.</param>
/// <param name="Name">Postgres: the database; Redis: the name apps reach it by.</param>
/// <param name="Host">Where the app reaches it: the server's name on the shared network, or the Redis's.</param>
/// <param name="SizeBytes">Postgres's pg_database_size, Redis's used_memory, file storage's files; null when it couldn't be read.</param>
/// <param name="Problem">Why it can't be reached now (its server stopped, say); null when it can.</param>
/// <param name="Files">File storage: how many files its bucket holds; null for a database, or when it couldn't be read.</param>
/// <param name="Public">File storage: whether anyone can read its files.</param>
/// <param name="PublicUrl">File storage: where anyone reads its files (the bucket's address, a file's key after it).</param>
public sealed record DatabaseView(int Id, DatabaseKind Kind, string Server, string Name, string? Role, string Variable, bool Created, DateTime CreatedAt,
    string Host, long? SizeBytes, string? Problem, long? Files = null, bool Public = false, string? PublicUrl = null)
{
    /// <summary>Postgres, Redis or File storage.</summary>
    public string KindText => DatabaseService.KindText(Kind);
}

/// <summary>What Add a database asks for.</summary>
/// <param name="Server">The Postgres server's container; null for the default one.</param>
/// <param name="Options">
/// A Postgres connection string's options, as a URL query without its ? (sslmode=disable&amp;schema=shop): what an app moved in
/// asked of its connection, kept with the database and added to its connection string wherever Gitberth gives it. Null: none.
/// </param>
/// <param name="Name">The name a MongoDB database would like (Move in: the old database's, so code that names it finds it), used when it's free.</param>
/// <param name="Later">An app Gitberth deploys takes it with its next deploy, which whoever asked starts itself, rather than with one of its own now.</param>
public sealed record DatabaseRequest(DatabaseKind Kind, string Variable, string? Server = null, string? Options = null, string? Name = null, bool Later = false);

/// <summary>What adding or removing a database did.</summary>
/// <param name="AppId">The app's row (made just now for a container that had none).</param>
/// <param name="DeploymentId">The deploy that makes the change live, for a Git app.</param>
/// <param name="Job">The change engine's recreate that makes it live, for any other app.</param>
public sealed record DatabaseDone(bool Ok, string Message, int? AppId = null, int? DatabaseId = null, int? DeploymentId = null, PortChangeJob? Job = null);

/// <summary>A variable Gitberth sets for an app: one of its databases' connection strings.</summary>
/// <param name="From">What it comes from, as the Environment tab and the deploy log say it ("the Postgres database shop on postgres").</param>
/// <param name="Password">The password in it, masked on its own too wherever the value could be echoed (a log, a build's output).</param>
/// <param name="Secret">Whether it's a secret (a connection string, a token); false for an address alone (KV_REST_API_URL).</param>
public sealed record ProvidedVariable(string Key, string Value, string From, string? Password = null, bool Secret = true)
{
    /// <summary>What must never show in a log: the value, and the password in it on its own.</summary>
    public IEnumerable<string> Secrets => !Secret ? [] : Password is { Length: > 0 } password ? [Value, password] : [Value];
}

/// <summary>Where an app's variable of the same name was set before Gitberth set it from a database.</summary>
/// <param name="GitHub">The repo's variables on its host have it (GitHub's, GitLab's, Forgejo's, Gitea's or Bitbucket's).</param>
/// <param name="Host">That host's name, as the text says it.</param>
public sealed record VariableReplaces(bool Environment, bool GitHub, string Host = "GitHub")
{
    public static readonly VariableReplaces Nothing = new(false, false);

    public bool Any => Environment || GitHub;

    /// <summary>"It replaces the value set on the Environment tab and the repo's GitHub variable." or "".</summary>
    public string Text(string variable) => (Environment, GitHub) switch
    {
        (true, true) => $"It replaces the {variable} set on the Environment tab and the repo's {Host} variable.",
        (true, false) => $"It replaces the {variable} set on the Environment tab.",
        (false, true) => $"It replaces the repo's {Host} variable {variable}.",
        _ => "",
    };
}

/// <summary>What a deploy writes to its log as it makes a preview's databases.</summary>
public interface IDatabaseLog
{
    void Step(string text);
    void Line(string text);
    /// <summary>Values that must never show in the log from here on.</summary>
    void Mask(IEnumerable<string> secrets);
}

/// <summary>
/// An app's databases, from its Settings tab: a Postgres database and a role of its own on a Postgres server
/// (<see cref="DatabaseServers"/>), or a Redis container of its own; the connection string goes in a variable of the
/// app's (DATABASE_URL, REDIS_URL), which Gitberth sets. For a Git app the deploy sets it (<see cref="ValuesAsync"/>: it wins
/// over GitHub's variables, is masked in the log, and reaches the build as a secret), for any other app the change engine
/// puts it in the container's environment; either way the app takes it the way any settings change does. Each preview of
/// a Git app gets its own (<see cref="ForPreviewAsync"/>), empty or a copy of production's, dropped with the preview.
/// Gitberth never touches a database or role it didn't make: its names never clash with what a server has, and only a
/// database it made is ever dropped.
/// </summary>
/// <param name="actions">A Git app's deploy that makes a change live; null in tests that don't deploy.</param>
/// <param name="settings">Any other app's settings flow (the change engine); null in tests that don't change containers.</param>
/// <param name="catalog">Adopts a container that has no row yet, so its databases have an app to belong to.</param>
/// <param name="repoVariables">The repo's GitHub variables, to say when Gitberth's value replaces one.</param>
/// <param name="changer">The change engine's jobs: a change of any other app's environment waits for the one under way to end.</param>
/// <param name="locks">Whether something is changing a container right now: waited for the same way.</param>
/// <param name="home">This host's engine: an app's databases and Redis run there (an app on a server has its own there instead).</param>
/// <param name="appLocks">The apps' locks: an import holds its app's, so no deploy's swap, start, stop or removal runs meanwhile.</param>
/// <param name="serverApps">
/// Apps on servers: an app on a server gets a Postgres or a Redis of its own there, a container of its own beside the app's
/// (made by the app's next deploy, <see cref="Deploy.DeployPipeline"/>), reached at its own address on the LAN.
/// </param>
/// <param name="neon">
/// The Neon stand-ins: a database a move marked as going through its server's stand-in (an app that uses Neon's own driver)
/// gets the stand-in's name in its URL (<see cref="NeonStandIn.HostForAsync"/>).
/// </param>
/// <param name="kv">
/// The KV stand-in: an app's Redis on this host also gives it Upstash's REST API (KV_REST_API_URL, KV_REST_API_TOKEN…,
/// <see cref="KvStandIn.VariablesAsync"/>), so Vercel KV's code runs unchanged.
/// </param>
/// <param name="storage">
/// The file storage server: an app's file storage is a bucket of its own on it, with a key that reaches only that bucket
/// (<see cref="StorageServer"/>); the app gets S3's variables instead of a connection string.
/// </param>
public sealed partial class DatabaseService(
    IDbContextFactory<GitberthDb> dbFactory,
    Engines.HomeEngine home,
    SecretProtector protector,
    DatabaseServers servers,
    GitberthOptions options,
    ILogger<DatabaseService> logger,
    Lazy<AppActions>? actions = null,
    Lazy<AppSettingsService>? settings = null,
    AppCatalog? catalog = null,
    RepoVariables? repoVariables = null,
    NetworkService? network = null,
    Audit.AuditLog? audit = null,
    Lazy<PortChanger>? changer = null,
    ContainerLocks? locks = null,
    Workbench.AppFiles? appFiles = null,
    Deploy.ServerApps? serverApps = null,
    Deploy.AppLocks? appLocks = null,
    NeonStandIn? neon = null,
    KvStandIn? kv = null,
    StorageServer? storage = null,
    MySqlServers? mysqlServers = null,
    MongoServers? mongoServers = null)
{
    /// <summary>How long a change of an app's environment waits for the change engine's change of it under way.</summary>
    internal TimeSpan ChangeWait { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The image an app's Redis runs.</summary>
    public const string RedisImage = "redis:8-alpine";

    /// <summary>Where an app's Redis listens.</summary>
    public const int RedisPort = 6379;

    private readonly IDockerCli _docker = home.Cli;
    private readonly PostgresAdmin _admin = new(home.Cli, () => home.Backup);
    // One change to an app's databases at a time; one create on the servers at a time, so two never pick the same name.
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _appGates = new();
    private readonly SemaphoreSlim _createGate = new(1, 1);

    /// <summary>"Postgres", "Redis" or "File storage".</summary>
    public static string KindText(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Redis => "Redis", DatabaseKind.Storage => "File storage", DatabaseKind.MySql => "MySQL", DatabaseKind.MariaDb => "MariaDB",
        DatabaseKind.MongoDb => "MongoDB", _ => "Postgres",
    };

    /// <summary>The variable a kind's connection string goes in unless chosen otherwise (file storage's is always S3_BUCKET, with the rest of S3's).</summary>
    public static string DefaultVariable(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Redis => DatabaseNames.RedisVariable, DatabaseKind.Storage => StorageServer.Variable, _ => DatabaseNames.PostgresVariable,
    };

    /// <summary>A new password: 32 letters and digits, safe in a URL and a shell, and as SCRAM's input as it is.</summary>
    internal static string NewPassword() => RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789", 32);

    // ---- Reading ----

    /// <summary>The app's databases, oldest first, with their sizes when <paramref name="sizes"/> (each a docker exec).</summary>
    public async Task<IReadOnlyList<DatabaseView>> ListAsync(int appId, bool sizes = true, CancellationToken ct = default)
    {
        var rows = await RowsAsync(appId, ct);
        if (rows.Count > 0 && await ServerAppAsync(appId, ct) is { } onServer) return await ListOnServerAsync(onServer, rows, ct);
        var views = new List<DatabaseView>();
        foreach (var group in rows.GroupBy(r => (r.Kind, r.Server)))
        {
            if (group.Key.Kind == DatabaseKind.Postgres)
            {
                var (server, login) = await servers.LoginAsync(group.Key.Server, ct);
                var size = sizes && login is not null ? await _admin.SizesAsync(login, group.Select(r => r.Name).ToList(), ct) : null;
                var problem = server is null ? $"There's no Postgres server called {group.Key.Server} any more." : server.Problem;
                foreach (var r in group)
                    views.Add(View(r, login?.Alias ?? server?.Alias ?? r.Server, size is not null && size.TryGetValue(r.Name, out var bytes) ? bytes : null,
                        problem ?? (size is not null && !size.ContainsKey(r.Name) ? $"{group.Key.Server} has no database {r.Name} any more." : null)));
            }
            else if (group.Key.Kind == DatabaseKind.Storage)
            {
                foreach (var r in group) views.Add(await StorageViewAsync(r, sizes, ct));
            }
            else if (MySqlSql.IsMySql(group.Key.Kind)) await ListMySqlAsync(group.Key.Kind, group.Key.Server, group.ToList(), sizes, views, ct);
            else if (group.Key.Kind == DatabaseKind.MongoDb) await ListMongoAsync(group.Key.Server, group.ToList(), sizes, views, ct);
            else
            {
                foreach (var r in group)
                {
                    var (running, used) = sizes ? await RedisMemoryAsync(r, ct) : (true, null);
                    views.Add(View(r, r.Name, used, running ? null : $"Its container {r.Server} isn't running."));
                }
            }
        }
        return views.OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).ToList();
    }

    private static DatabaseView View(ManagedDatabase r, string host, long? size, string? problem) =>
        new(r.Id, r.Kind, r.Server, r.Name, r.Role, r.Variable, r.Created, r.CreatedAt, host, size, problem);

    // An app's file storage as its Databases section shows it: the server's address, what its bucket holds (one docker exec
    // with sizes), whether anyone can read its files and where.
    private async Task<DatabaseView> StorageViewAsync(ManagedDatabase r, bool sizes, CancellationToken ct)
    {
        if (storage is null) return View(r, "", null, "Gitberth can't reach its file storage server from here.");
        var endpoint = await storage.EndpointAsync(ct) ?? "";
        var usage = sizes ? await storage.UsageAsync(ct) : null;
        var problem = sizes && usage is null ? $"The file storage server ({StorageServer.Container}) isn't running."
            : usage is not null && !usage.ContainsKey(r.Name) ? $"The file storage server has no bucket {r.Name} any more." : null;
        var used = usage?.GetValueOrDefault(r.Name);
        var open = await storage.IsPublicAsync(r.Id, ct);
        return new DatabaseView(r.Id, r.Kind, r.Server, r.Name, r.Role, r.Variable, r.Created, r.CreatedAt, endpoint, used?.Bytes, problem, used?.Files,
            open, endpoint.Length > 0 ? $"{endpoint}/{r.Name}/" : null);
    }

    /// <summary>The app's own databases' rows (a preview's are its own too), oldest first.</summary>
    public async Task<List<ManagedDatabase>> RowsAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == appId).OrderBy(d => d.Id).ToListAsync(ct);
    }

    /// <summary>
    /// What a deploy of the app sets from its databases (its own, not a preview's: <see cref="ForPreviewAsync"/>): each
    /// variable with its connection string.
    /// </summary>
    /// <param name="server">Whether the app's deploy is to a server (null: as its row says): a move's deploy is, before its row says so.</param>
    public async Task<IReadOnlyList<ProvidedVariable>> ValuesAsync(int appId, CancellationToken ct = default, bool? server = null)
    {
        var list = new List<ProvidedVariable>();
        var rows = await RowsAsync(appId, ct);
        var onServer = rows.Count > 0 && (server ?? await ServerAppAsync(appId, ct) is not null);
        foreach (var row in rows.Where(r => r.Kind != DatabaseKind.Storage))
            list.Add(new ProvidedVariable(row.Variable, await UrlAsync(row, null, ct, onServer), onServer ? FromServer(row) : From(row), protector.TryUnprotect(row.ProtectedPassword)));
        // A Redis here answers Upstash's REST API too, through the KV stand-in (an app on a server has only its REDIS_URL).
        if (!onServer) list.AddRange(await KvValuesAsync(rows, list, ct));
        // File storage gives S3's variables: the server's address, the bucket and its key.
        list.AddRange(await StorageValuesAsync(rows, list, ct));
        // The first MySQL or MariaDB database gives MySQL's parts too (MYSQL_HOST, MYSQL_USER…).
        list.AddRange(await MySqlValuesAsync(rows, list, ct));
        // The first MongoDB database gives its URL under MongoDB's names too (MONGODB_URI, MONGO_URL).
        list.AddRange(await MongoValuesAsync(rows, list, ct));
        return list;
    }

    /// <summary>
    /// What the app's file storage gives it (<see cref="StorageServer.VariablesAsync"/>): S3's and the AWS SDK's variables for
    /// its bucket, less names another of its databases' variables has.
    /// </summary>
    private async Task<IReadOnlyList<ProvidedVariable>> StorageValuesAsync(IReadOnlyList<ManagedDatabase> rows, IReadOnlyList<ProvidedVariable> given, CancellationToken ct)
    {
        if (storage is null || rows.FirstOrDefault(r => r.Kind == DatabaseKind.Storage) is not { } files) return [];
        var taken = given.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return await storage.VariablesAsync(files, taken, ct);
    }

    /// <summary>
    /// What the app's Redis on this host gives it besides its own variable (<see cref="KvStandIn.VariablesAsync"/>): the REST
    /// API's address and tokens, and KV_URL. None for a name one of its databases' variables has already.
    /// </summary>
    private async Task<IReadOnlyList<ProvidedVariable>> KvValuesAsync(IReadOnlyList<ManagedDatabase> rows, IReadOnlyList<ProvidedVariable> given, CancellationToken ct)
    {
        if (kv is null || rows.FirstOrDefault(r => r.Kind == DatabaseKind.Redis) is not { } redis) return [];
        var taken = given.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var url = given.FirstOrDefault(v => v.Key == redis.Variable)?.Value ?? await UrlAsync(redis, null, ct);
        return await kv.VariablesAsync(redis, url, taken, ct);
    }

    /// <summary>
    /// The variables a database gives its app, by name, as the Environment tab and the Databases section list them: its own,
    /// and for a Redis on this host Upstash's REST API's (<see cref="KvStandIn.VariableNames"/>), less names another of its
    /// databases' variables has.
    /// </summary>
    public static IReadOnlyList<string> VariablesOf(ManagedDatabase row, IReadOnlyCollection<ManagedDatabase> all, bool onServer) =>
        row.Kind == DatabaseKind.Storage
            ? [.. StorageServer.VariableNames.Where(n => n == row.Variable || !all.Any(r => r.Id != row.Id && string.Equals(r.Variable, n, StringComparison.OrdinalIgnoreCase)))]
        : MySqlSql.IsMySql(row.Kind)
            ? [row.Variable, .. MySqlPartNames(row, all)]
        : row.Kind == DatabaseKind.MongoDb
            ? [row.Variable, .. MongoPartNames(row, all)]
        : row.Kind == DatabaseKind.Redis && !onServer
            ? [row.Variable, .. KvStandIn.VariableNames.Where(n => !all.Any(r => string.Equals(r.Variable, n, StringComparison.OrdinalIgnoreCase)))]
            : [row.Variable];

    /// <summary>
    /// A stamp of the app's databases (which, in which variables), so a deploy can tell a database added or removed while it
    /// ran: the change is then still to be made live.
    /// </summary>
    public async Task<string> StampAsync(int appId, CancellationToken ct = default) =>
        string.Join(',', (await RowsAsync(appId, ct)).Select(r => $"{r.Id.ToString(CultureInfo.InvariantCulture)}:{r.Variable}"));

    /// <summary>A database's connection string, for Copy connection string; null when there's no such database of the app's.</summary>
    public async Task<string?> ConnectionStringAsync(int appId, int databaseId, CancellationToken ct = default)
    {
        var row = (await RowsAsync(appId, ct)).FirstOrDefault(r => r.Id == databaseId);
        if (row is { Kind: DatabaseKind.Storage })
            // File storage has no connection string: its variables, as a .env file has them.
            return storage is null ? null : string.Join('\n', (await storage.VariablesAsync(row, new HashSet<string>(), ct)).Select(v => $"{v.Key}={v.Value}"));
        return row is null ? null : await UrlAsync(row, null, ct, await ServerAppAsync(appId, ct) is not null);
    }

    /// <summary>
    /// Turns "Anyone can read its files" on or off for the app's file storage: anyone can then GET its files at the server's
    /// address on the LAN (never list or write them). Nothing about the app changes, so it isn't deployed.
    /// </summary>
    public async Task<DatabaseDone> SetPublicAsync(int appId, int databaseId, bool on, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        AppDefinition? app;
        ManagedDatabase? row;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
            row = await db.ManagedDatabases.AsNoTracking().FirstOrDefaultAsync(d => d.Id == databaseId && d.AppId == appId, ct);
        }
        if (app is null || row is null) return new DatabaseDone(false, "That file storage isn't the app's any more.");
        if (row.Kind != DatabaseKind.Storage) return new DatabaseDone(false, $"{row.Name} isn't file storage: only file storage has public files.", appId);
        if (storage is null) return new DatabaseDone(false, "Gitberth can't reach its file storage server from here.", appId);
        if (await storage.SetPublicAsync(row, on, ct) is { } error)
        {
            Audited("app.database.public", app, $"Couldn't {(on ? "open" : "close")} {app.Name}'s files ({row.Name}) to anyone: {error.TrimEnd('.')}.", row, Audit.AuditOutcome.Failed,
                [new("Anyone can read its files", on ? "no" : "yes", on ? "yes" : "no")]);
            return new DatabaseDone(false, error, appId, row.Id);
        }
        var at = await storage.PublicUrlAsync(row.Name, ct);
        Audited("app.database.public", app, on
                ? $"Anyone can read {app.Name}'s files now (the bucket {row.Name}), at {at}<file>."
                : $"Only {app.Name} reads its files now (the bucket {row.Name}): anyone's reads are refused.",
            row, Audit.AuditOutcome.Succeeded, [new("Anyone can read its files", on ? "no" : "yes", on ? "yes" : "no")]);
        return new DatabaseDone(true, on ? $"Anyone can read its files now, at {at} and the file's name." : "Only the app reads its files now.", appId, row.Id);
    }

    /// <summary>"the Postgres database shop on postgres", "its Redis, shop-redis", "its file storage, shop-files".</summary>
    public static string From(ManagedDatabase row) => row.Kind switch
    {
        DatabaseKind.Redis => $"its Redis, {row.Name}",
        DatabaseKind.Storage => $"its file storage, {row.Name}",
        DatabaseKind.MySql or DatabaseKind.MariaDb or DatabaseKind.MongoDb => $"the {KindText(row.Kind)} database {row.Name} on {row.Server}",
        _ => $"the Postgres database {row.Name} on {row.Server}",
    };

    // The connection string: the server's name on the shared network, or (for a preview's made from production's URL) that
    // URL with the preview's own role, password and database. On a server: its container's address on the LAN, as its app
    // was last given it (its container's name until its first deploy has made it). A Postgres's options (an app moved in
    // with them: OptionsKey) follow its address: <paramref name="optionsOf"/>'s, for a preview's own database made for one of
    // its parent's.
    private async Task<string> UrlAsync(ManagedDatabase row, PostgresUrl? production, CancellationToken ct, bool onServer = false, ManagedDatabase? optionsOf = null)
    {
        // A MySQL or MariaDB database is always on a server of this host's.
        if (MySqlSql.IsMySql(row.Kind)) return await MySqlUrlAsync(row, ct);
        if (row.Kind == DatabaseKind.MongoDb) return await MongoUrlAsync(row, ct);
        var password = protector.TryUnprotect(row.ProtectedPassword);
        if (onServer)
        {
            var address = await AddressAsync(row.Id, ct) ?? row.Server;
            return row.Kind == DatabaseKind.Redis ? DatabaseUrls.Redis(password, address, RedisPort)
                : DatabaseUrls.Postgres(row.Role ?? row.Name, password, address, 5432, row.Name) + await QueryAsync(optionsOf ?? row, ct);
        }
        if (row.Kind == DatabaseKind.Redis) return DatabaseUrls.Redis(password, row.Name, RedisPort);
        var user = row.Role ?? row.Name;
        if (production is not null) return DatabaseUrls.ForPreview(production, user, password, row.Name);
        // Through its server's Neon stand-in (a move marked it): the stand-in's name, which Neon's own driver reaches, with
        // the options it moved in with all the same.
        if (neon is not null && await neon.HostForAsync(row, ct) is { } standIn)
            return DatabaseUrls.Postgres(user, password, standIn, NeonStandIn.PostgresPort, row.Name) + await QueryAsync(optionsOf ?? row, ct);
        var (host, port) = await ServerAddressAsync(row.Server, ct);
        return DatabaseUrls.Postgres(user, password, host, port, row.Name) + await QueryAsync(optionsOf ?? row, ct);
    }

    /// <summary>The setting that keeps a Postgres's connection options (a query without its ?), for an app moved in with them.</summary>
    internal static string OptionsKey(int databaseId) => "databases.options." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>A Postgres's connection options as its connection string ends ("?sslmode=disable"), or "" for none.</summary>
    private async Task<string> QueryAsync(ManagedDatabase row, CancellationToken ct)
    {
        if (row.Id == 0) return "";
        var key = OptionsKey(row.Id);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) is { Length: > 0 } query ? "?" + query : "";
    }

    // Where apps reach a Postgres server: its alias on the shared network (its name when it has none there), and its port.
    private async Task<(string Host, int Port)> ServerAddressAsync(string container, CancellationToken ct)
    {
        var details = (await _docker.InspectContainersAsync([container], ct)).FirstOrDefault();
        if (details is null) return (container, 5432);
        var shared = details.Networks.FirstOrDefault(n => n.Name == options.Network);
        var alias = shared?.Aliases.FirstOrDefault(a => a.Length > 0 && a != details.Name && !(a.Length == 12 && a.All(char.IsAsciiHexDigitLower))) ?? details.Name;
        return (alias, ConnectionDetails.For(details, alias)?.Port ?? 5432);
    }

    /// <summary>
    /// Whether the app has a value of its own by that name that Gitberth's would replace: on its Environment tab (for every
    /// deploy or for production; any other app's container's own), or in its repo's GitHub variables.
    /// </summary>
    public async Task<VariableReplaces> ReplacesAsync(int appId, string variable, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null || variable.Length == 0) return VariableReplaces.Nothing;
        var own = app.Deployed
            ? EnvScopes.ForDeploy(app.EnvVars, preview: false).Any(v => v.Key == variable && protector.TryUnprotect(v.ProtectedValue).Length > 0)
            : await ContainerHasAsync(app, variable, ct);
        // An inline Compose app is deployed too, but from no repo: it has no GitHub variables.
        var github = app.FromRepo && (await GitHubNamesAsync(app, ct)).Contains(variable);
        return new VariableReplaces(own, github, Git.GitHostWords.NameOf(app.Owner));
    }

    // The repo's GitHub variables' names, read at most once a minute: the Databases section asks as it's typed in.
    private readonly ConcurrentDictionary<string, (DateTime At, IReadOnlySet<string> Names)> _github = new(StringComparer.OrdinalIgnoreCase);

    private async Task<IReadOnlySet<string>> GitHubNamesAsync(AppDefinition app, CancellationToken ct)
    {
        if (repoVariables is null) return new HashSet<string>();
        // By Owner and Repo, as stored: a GitLab project's (gitlab:group/project) is never a GitHub repo's (group/project).
        var key = $"{app.Owner}/{app.Repo}";
        if (_github.TryGetValue(key, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1)) return known.Names;
        try
        {
            var names = (await repoVariables.ForDeployAsync(app.Owner, app.Repo, ct)).Variables.Where(v => v.Value.Length > 0).Select(v => v.Name)
                .ToHashSet(StringComparer.Ordinal);
            _github[key] = (DateTime.UtcNow, names);
            return names;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't read {Repo}'s GitHub variables", app.RepoFullName);
            return new HashSet<string>();
        }
    }

    // Whether a container's own environment (not its image's) has the variable, other than as Gitberth's own value.
    private async Task<bool> ContainerHasAsync(AppDefinition app, string variable, CancellationToken ct)
    {
        if (settings is null) return false;
        try
        {
            var view = await settings.Value.LoadAsync(app.ContainerName, ct);
            var mine = (await RowsAsync(app.Id, ct)).Any(r => r.Variable == variable);
            return !mine && view?.Container.Env.Any(e => e.Key == variable && !e.FromImage && e.Value.Length > 0) == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't read {Container}'s environment", app.ContainerName);
            return false;
        }
    }

    // ---- Adding ----

    /// <summary>
    /// Adds a database to the app (adopting a container that has no row yet): makes it, keeps it, and has the app take its
    /// connection string as any settings change does (a Git app by a deploy, any other app through the change engine).
    /// </summary>
    public async Task<DatabaseDone> AddAsync(string key, DatabaseRequest request, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        var files = request.Kind == DatabaseKind.Storage;
        // File storage's variables are always S3's (its bucket in S3_BUCKET): what's asked for is the kind alone.
        var variable = files ? StorageServer.Variable : request.Variable.Trim();
        if (variable.Length == 0) return new DatabaseDone(false, "Give the variable its connection string goes in, like " + DefaultVariable(request.Kind) + ".");
        if (!EnvRules.IsValidKey(variable)) return new DatabaseDone(false, $"'{variable}' isn't a valid variable name (letters, digits and _; it can't start with a digit).");
        var app = await AppAsync(key, ct);
        if (app is null) return new DatabaseDone(false, $"There's no app called {key}.");
        if (app.IsPreview) return new DatabaseDone(false, "A preview's databases follow its parent's: they're chosen in the parent's Settings › Previews.");
        var gate = _appGates.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var rows = await RowsAsync(app.Id, ct);
            if (files && rows.FirstOrDefault(r => r.Kind == DatabaseKind.Storage) is { } bucket)
                return new DatabaseDone(false, $"It has file storage already, the bucket {bucket.Name}.", app.Id);
            if (files && app.OnServer) return new DatabaseDone(false, StorageOnServerRefusal, app.Id);
            if (MySqlSql.IsMySql(request.Kind) && app.OnServer) return new DatabaseDone(false, MySqlOnServerRefusal(request.Kind), app.Id);
            if (request.Kind == DatabaseKind.MongoDb && app.OnServer) return new DatabaseDone(false, MongoOnServerRefusal, app.Id);
            if (rows.FirstOrDefault(r => r.Variable == variable) is { } same)
                return new DatabaseDone(false, $"{variable} is set from {(app.OnServer ? FromServer(same) : From(same))} already. Give this one another variable.", app.Id);
            if (request.Kind == DatabaseKind.Redis && rows.FirstOrDefault(r => r.Kind == DatabaseKind.Redis) is { } redis)
                return new DatabaseDone(false, $"It has a Redis already, in {redis.Variable}.", app.Id);
            if (app.OnServer) return await AddOnServerAsync(app, request.Kind, variable, rows, ct);
            // Any other app takes it through the change engine: what the engine won't change is said before anything's made.
            if (!app.Deployed && await EnvRefusalAsync(app, ct) is { } refused) return new DatabaseDone(false, refused, app.Id);

            var made = request.Kind switch
            {
                DatabaseKind.Redis => await MakeRedisAsync(app, variable, ct),
                DatabaseKind.Storage => await MakeStorageAsync(app),
                DatabaseKind.MySql or DatabaseKind.MariaDb => await MakeMySqlAsync(app, request.Kind, variable, request.Server, ct),
                DatabaseKind.MongoDb => await MakeMongoAsync(app, variable, request.Server, ct, request.Name),
                _ => await MakePostgresAsync(app, variable, request.Server, ct),
            };
            if (made.Error is not null || made.Row is null)
            {
                Audited("app.database.added", app, files ? $"Couldn't add file storage to {app.Name}: {made.Error?.TrimEnd('.')}."
                    : $"Couldn't add a {KindText(request.Kind)} database to {app.Name}: {made.Error?.TrimEnd('.')}.", made.Row, Audit.AuditOutcome.Failed,
                    [new("Variable", null, variable)]);
                return new DatabaseDone(false, made.Error ?? "It couldn't be made.", app.Id);
            }
            // Kept at once, whatever happens to the request from here (nothing waits on it any more): what's made is always
            // someone's. What it replaces is read first, while the app's own value is still the only one by that name.
            var row = made.Row;
            VariableReplaces replaces;
            try
            {
                replaces = await ReplacesAsync(app.Id, variable, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Couldn't tell what {Variable} replaces for {App}", variable, app.Slug);
                replaces = VariableReplaces.Nothing;
            }
            await KeepAsync(row, options: row.Kind == DatabaseKind.Postgres && request.Options?.Trim().TrimStart('?') is { Length: > 0 } options ? options : null);
            Audited("app.database.added",
                app, row.Kind switch
                {
                    DatabaseKind.Redis => $"Added a Redis ({row.Name}) to {app.Name}: its connection string is in {variable}.",
                    DatabaseKind.Storage => $"Added file storage (the bucket {row.Name}) to {app.Name}: its address, bucket and key are in S3's variables ({string.Join(", ", StorageServer.VariableNames)}).",
                    DatabaseKind.MySql or DatabaseKind.MariaDb or DatabaseKind.MongoDb => $"Added the {KindText(row.Kind)} database {row.Name} on {row.Server} to {app.Name}: its connection string is in {variable}.",
                    _ => $"Added the Postgres database {row.Name} on {row.Server} to {app.Name}: its connection string is in {variable}.",
                },
                row, Audit.AuditOutcome.Succeeded,
                [
                    new("Kind", null, KindText(row.Kind)), new(row.Kind is DatabaseKind.Postgres or DatabaseKind.MySql or DatabaseKind.MariaDb or DatabaseKind.MongoDb ? "Server" : "Container", null, row.Server),
                    new(row.Kind switch { DatabaseKind.Redis => "Name", DatabaseKind.Storage => "Bucket", _ => "Database" }, null, row.Name), new("Variable", null, variable),
                    .. replaces.Any ? new[] { new Audit.AuditChange("Replaces", null, replaces.Environment && replaces.GitHub ? $"the Environment tab's and {replaces.Host}'s value" : replaces.Environment ? "the Environment tab's value" : $"{replaces.Host}'s value") } : [],
                ]);

            // The app takes it.
            var what = row.Kind switch
            {
                DatabaseKind.Redis => $"Added a Redis, {row.Name}",
                DatabaseKind.Storage => $"Added file storage, the bucket {row.Name}",
                _ => $"Added the database {row.Name} on {row.Server}",
            };
            if (app.Deployed)
            {
                if (request.Later) return new DatabaseDone(true, $"{what}. {app.Name} takes it with its next deploy.", app.Id, row.Id);
                var deployment = await ApplyGitAsync(app, ct);
                return new DatabaseDone(true, $"{what}. {Taking(app, deployment)}", app.Id, row.Id, deployment);
            }
            Dictionary<string, string?> changes;
            var joined = "";
            if (files)
            {
                // Reached at this host's LAN address, from any network: S3's variables go in.
                changes = (await StorageValuesAsync([row], [], ct)).ToDictionary(v => v.Key, v => (string?)v.Value, StringComparer.Ordinal);
            }
            else
            {
                // It reaches the server or its Redis by name on the shared network: joined to it first when it isn't there.
                joined = await JoinSharedAsync(app, ct);
                var url = await UrlAsync(row, null, ct);
                var given = new List<ProvidedVariable> { new(variable, url, From(row)) };
                changes = new Dictionary<string, string?>(StringComparer.Ordinal) { [variable] = url };
                // A Redis's REST API's variables (Vercel KV's, Upstash's) go in with it; MySQL's parts with an app's first MySQL database.
                foreach (var extra in await KvValuesAsync([row], given, ct)) changes[extra.Key] = extra.Value;
                foreach (var extra in await MySqlValuesAsync([.. rows, row], given, ct, url)) changes[extra.Key] = extra.Value;
                foreach (var extra in await MongoValuesAsync([.. rows, row], given, ct, url)) changes[extra.Key] = extra.Value;
            }
            var named = files ? "S3's variables" : variable;
            var (ok, message, job) = await ApplyEnvAsync(app, changes, ct);
            return ok
                ? new DatabaseDone(true, $"{what}. {(job is null ? message : $"{app.Name} is recreated with {named}.")}{joined}", app.Id, row.Id, Job: job)
                : new DatabaseDone(true, $"{what}, but {app.Name} didn't take {named}: {message.TrimEnd('.')}.{joined}", app.Id, row.Id);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Why an app on a server gets no file storage (yet).</summary>
    public const string StorageOnServerRefusal =
        "File storage is for apps on this host for now: an app on a server can't get it from here. Give it an S3 bucket elsewhere in its variables.";

    // A bucket of the app's own and a key that reaches only it, on the file storage server (made first when it isn't there).
    // Never cut off halfway: a bucket made and not kept would be no one's.
    private async Task<Made> MakeStorageAsync(AppDefinition app)
    {
        if (storage is null) return new Made(null, "Gitberth can't make file storage here.");
        try
        {
            var bucket = await storage.MakeBucketAsync(app.Slug, CancellationToken.None);
            return new Made(StorageRow(app.Id, bucket), null);
        }
        catch (StorageServerException ex)
        {
            return new Made(null, ex.Message);
        }
    }

    // An app's file storage as a row: its bucket in Name, its key's ID in Role and its secret protected, as a password is.
    private ManagedDatabase StorageRow(int appId, StorageBucket bucket) => new()
    {
        AppId = appId, Kind = DatabaseKind.Storage, Server = StorageServer.Container, Name = bucket.Bucket, Role = bucket.AccessKey,
        ProtectedPassword = protector.Protect(bucket.SecretKey), Variable = StorageServer.Variable, Created = true,
    };

    /// <summary>
    /// Joins any other app's container to the shared network, where it reaches its database by name, when it isn't on it
    /// (a container started by hand on Docker's own bridge, say); nothing restarts, and the network is kept for every later
    /// recreate. What came of it, as a sentence that follows the add's (" It joined gitberth…"), or "" when it was there.
    /// </summary>
    private async Task<string> JoinSharedAsync(AppDefinition app, CancellationToken ct)
    {
        if (network is null) return "";
        try
        {
            var details = (await _docker.InspectContainersAsync([app.ContainerName], ct)).FirstOrDefault();
            if (details is null || details.Networks.Any(n => n.Name == options.Network)) return "";
            await WaitForChangeAsync(app.ContainerName, ct);
            var change = await network.JoinAsync(app.ContainerName, options.Network, ct: ct);
            return change.Ok
                ? $" It joined {options.Network}, where it reaches the database by name."
                : $" It isn't on {options.Network}, where it would reach the database by name: {change.Error!.TrimEnd('.')}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't join {Container} to {Network} for its database", app.ContainerName, options.Network);
            return $" It isn't on {options.Network}, where it would reach the database by name.";
        }
    }

    // What a Git app's change means for it now.
    private static string Taking(AppDefinition app, int? deployment) =>
        deployment is not null ? $"A deploy without a build makes {app.Name} take it; its next build gets it too."
        : app.CurrentImage is null ? "Its first deploy gets it."
        : $"{app.Name} takes it when it starts again.";

    private sealed record Made(ManagedDatabase? Row, string? Error);

    private async Task<Made> MakePostgresAsync(AppDefinition app, string variable, string? serverName, CancellationToken ct)
    {
        var server = serverName is { Length: > 0 } ? serverName : (await servers.DefaultAsync(null, ct))?.Container;
        if (server is null) return new Made(null, NoServer);
        var (found, login) = await servers.LoginAsync(server, ct);
        if (login is null) return new Made(null, found is null ? $"There's no Postgres server called {server}." : $"Gitberth can't use {server}: {found.Problem}");
        await _createGate.WaitAsync(ct);
        try
        {
            var taken = await TakenOnAsync(login, ct);
            var name = DatabaseNames.ForApp(app.Slug, taken);
            var password = NewPassword();
            // Never cut off halfway (it takes a moment): a cancelled create would leave a role and a database no one keeps.
            if (await _admin.CreateAsync(login, name, name, password, CancellationToken.None) is { } error) return new Made(null, error);
            return new Made(new ManagedDatabase
            {
                AppId = app.Id, Kind = DatabaseKind.Postgres, Server = server, Name = name, Role = name,
                ProtectedPassword = protector.Protect(password), Variable = variable, Created = true,
            }, null);
        }
        finally
        {
            _createGate.Release();
        }
    }

    /// <summary>What Add a database says when there's no server to put a Postgres database on.</summary>
    public const string NoServer = "There's no Postgres server for it yet. Create one in Settings › Databases, or choose one there.";

    // Every name the server has, and every name Gitberth keeps for it (a database dropped outside Gitberth still has its row).
    private async Task<IReadOnlySet<string>> TakenOnAsync(ServerLogin login, CancellationToken ct)
    {
        var taken = await _admin.NamesAsync(login, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var r in await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Postgres && d.Server == login.Container).ToListAsync(ct))
        {
            taken.Add(r.Name);
            if (r.Role is { } role) taken.Add(role);
        }
        return taken;
    }

    private async Task<Made> MakeRedisAsync(AppDefinition app, string variable, CancellationToken ct)
    {
        var alias = await RedisAliasAsync(app.Slug, ct);
        var container = DatabaseNames.RedisContainer(app.ContainerName);
        var password = NewPassword();
        if (await StartRedisAsync(container, DatabaseNames.RedisVolume(app.ContainerName), alias, app.Slug, password, ct) is { } error) return new Made(null, error);
        return new Made(new ManagedDatabase
        {
            AppId = app.Id, Kind = DatabaseKind.Redis, Server = container, Name = alias, Role = null,
            ProtectedPassword = protector.Protect(password), Variable = variable, Created = true,
        }, null);
    }

    // <slug>-redis, or the first free variant: never an app's slug, a name on the shared network, or another Redis's.
    private async Task<string> RedisAliasAsync(string slug, CancellationToken ct)
    {
        HashSet<string> taken;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var rows = await db.Apps.AsNoTracking().Select(a => new { a.Slug, a.Container }).ToListAsync(ct);
            taken = rows.Select(a => a.Slug).Concat(rows.Where(a => a.Container is not null).Select(a => a.Container!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            taken.UnionWith(await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Redis).Select(d => d.Name).ToListAsync(ct));
        }
        if (network is not null) taken.UnionWith(await network.TakenNamesAsync(options.Network, ct));
        return DatabaseNames.RedisAlias(slug, name => taken.Contains(name) || taken.Contains(AppDefinition.ContainerNameFor(name)));
    }

    /// <summary>
    /// The Redis container: redis:8-alpine with its password (passed through the docker CLI's environment, never its
    /// command line) and appendonly on its own named volume, on the shared network by its alias, restarting unless stopped,
    /// labelled as the app's (hidden among its app's, as a deploy's temporaries are). Null once it answers, else why not.
    /// Once Docker has made it, anything but its answer (none in time, an error, the deploy or request cancelled) removes it
    /// again, so nothing is left half made that no one keeps.
    /// </summary>
    /// <param name="started">Called once it's made, before it's waited for: a preview keeps its row from then on.</param>
    private async Task<string?> StartRedisAsync(string container, string volume, string alias, string slug, string password, CancellationToken ct,
        Func<Task>? started = null)
    {
        if (await _docker.ContainerExistsAsync(container, ct))
        {
            // One this app's (or preview's) Redis left behind with no row keeping it is taken away; anything else is never touched.
            if (!await LeftOverAsync(container, slug, ct)) return $"There's a container called {container} already.";
            await _docker.RemoveAsync(container, CancellationToken.None);
        }
        await _docker.EnsureNetworkAsync(ct);
        var args = RedisRunArgs(container, volume, alias, slug, options.Network, await _docker.GetLogOptionsAsync(ct));
        // docker run -d returns at once; never cut off, so a container it made is always known to be there.
        var r = await _docker.RunContainerAsync(args, new ProcessOptions { Environment = new Dictionary<string, string> { ["REDIS_PASSWORD"] = password }, MaxCapture = 64 * 1024 },
            CancellationToken.None);
        if (!r.Ok)
        {
            // A run that failed after its create (its start refused) leaves the container behind.
            if (await _docker.ContainerExistsAsync(container, CancellationToken.None)) await _docker.RemoveAsync(container, CancellationToken.None);
            return $"Docker didn't start {container}: {PostgresAdmin.FirstLine(r.ErrorText) ?? "docker run failed"}.";
        }
        var answered = false;
        try
        {
            if (started is not null) await started();
            // It answers within seconds.
            for (var i = 0; i < 40 && !answered; i++)
            {
                var ping = await _docker.ExecAsync(container, ["redis-cli", "ping"], null, new Dictionary<string, string> { ["REDISCLI_AUTH"] = password }, ct);
                answered = ping.Ok && ping.StdOut.Contains("PONG", StringComparison.Ordinal);
                if (!answered) await Task.Delay(500, ct);
            }
            if (answered) return null;
            var logs = await _docker.LogsTailAsync(container, 5, CancellationToken.None);
            return $"{container} didn't answer: {PostgresAdmin.FirstLine(logs.StdOut + logs.StdErr) ?? "it didn't start"}.";
        }
        finally
        {
            if (!answered) await _docker.RemoveAsync(container, CancellationToken.None);
        }
    }

    // Whether the container is a Redis Gitberth made for this app (its labels say so) that no row keeps any more.
    private async Task<bool> LeftOverAsync(string container, string slug, CancellationToken ct)
    {
        var details = (await _docker.InspectContainersAsync([container], ct)).FirstOrDefault();
        if (details is null || !DatabaseNames.IsMember(details.Labels) || details.Labels.GetValueOrDefault("gitberth.app") != slug) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return !await db.ManagedDatabases.AsNoTracking().AnyAsync(d => d.Kind == DatabaseKind.Redis && d.Server == container, ct);
    }

    /// <summary>`docker run` for an app's Redis: its password is named (-e REDIS_PASSWORD) but its value isn't in it.</summary>
    internal static List<string> RedisRunArgs(string container, string volume, string alias, string slug, string network, IReadOnlyList<string> logOptions)
    {
        var args = new List<string>
        {
            "run", "-d", "--name", container,
            "--label", "gitberth.managed=true", "--label", $"gitberth.app={slug}", "--label", $"{DatabaseNames.MemberLabel}=redis",
            "--network", network, "--network-alias", alias,
            "--restart", "unless-stopped",
            "-v", $"{volume}:/data",
            "-e", "REDIS_PASSWORD",
        };
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        // The image's own entrypoint still runs (it gives /data to the redis user and drops root); the password is read
        // from the environment, so it's on no command line Docker keeps.
        args.AddRange(["--entrypoint", "sh", RedisImage, "-c", "exec docker-entrypoint.sh redis-server --appendonly yes --requirepass \"$REDIS_PASSWORD\""]);
        return args;
    }

    // Whether the Redis runs, and how much memory it holds (used_memory).
    private async Task<(bool Running, long? Used)> RedisMemoryAsync(ManagedDatabase row, CancellationToken ct)
    {
        var r = await _docker.ExecAsync(row.Server, ["redis-cli", "info", "memory"], null,
            new Dictionary<string, string> { ["REDISCLI_AUTH"] = protector.TryUnprotect(row.ProtectedPassword) }, ct, maxCapture: 16 * 1024);
        if (!r.Ok) return (await _docker.InspectStateAsync(row.Server, ct) is { Running: true }, null);
        var line = r.StdOut.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("used_memory:", StringComparison.Ordinal));
        return (true, line is not null && long.TryParse(line["used_memory:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var used) ? used : null);
    }

    // ---- Removing ----

    /// <summary>
    /// Takes a database off the app: its variable goes (the app takes that as any settings change), and with
    /// <paramref name="deleteData"/> its data too (a Postgres database and its role dropped; a Redis's volume removed).
    /// Without it, a Postgres database stays on its server as it is, and a Redis's container goes while its volume stays.
    /// A database Gitberth didn't make is never dropped.
    /// </summary>
    public async Task<DatabaseDone> RemoveAsync(int appId, int databaseId, bool deleteData, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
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
            if (app is null || row is null) return new DatabaseDone(false, "That database isn't the app's any more.");
            if (deleteData && !row.Created)
                return new DatabaseDone(false, $"Gitberth didn't make {row.Name}, so it never deletes its data. Remove it and keep the data.", appId);
            if (app.OnServer && !deleteData) return new DatabaseDone(false, KeptOnServerRefusal(app, row), appId);

            // On a server, under the app's lock, as its swap and its deploy's database step are: a deploy at that step
            // meanwhile reads the app's databases once this is done, so it never makes this one again.
            using (app.OnServer && serverApps is not null ? await serverApps.LockAsync(app.Id, ct) : null)
            {
                // The data first: a database that can't be dropped stays the app's, so nothing is left that no one keeps.
                if (await (app.OnServer ? LetGoOnServerAsync(app, row, ct) : LetGoAsync(row, deleteData, ct)) is { } error)
                {
                    Audited("app.database.removed", app, $"Couldn't delete {Describe(row)} of {app.Name}: {error.TrimEnd('.')}.", row, Audit.AuditOutcome.Failed,
                        [new("Variable", row.Variable, row.Variable), new("Data", null, "kept")]);
                    return new DatabaseDone(false, error, appId);
                }
                var options = OptionsKey(row.Id);
                await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
                {
                    await db.ManagedDatabases.Where(d => d.Id == row.Id).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
                    // Its options go with it; and it no longer goes through a Neon stand-in: the keeper removes one no database needs.
                    var neonMark = NeonStandIn.MarkKey(row.Id);
                    await db.Settings.Where(s => s.Key == options || s.Key == neonMark).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
                }
                // A Redis's REST API tokens go with it: the KV stand-in stops taking them. File storage's public read choice goes too.
                if (row.Kind == DatabaseKind.Redis && kv is not null) await kv.ForgetAsync([row.Id], CancellationToken.None);
                if (row.Kind == DatabaseKind.Storage && storage is not null) await storage.ForgetAsync([row.Id], CancellationToken.None);
            }
            var variables = row.Kind == DatabaseKind.Storage ? "S3's variables are" : $"{row.Variable} is";
            Audited("app.database.removed", app, deleteData
                    ? $"Deleted {Describe(row)} of {app.Name} with its data; {variables} no longer set."
                    : $"Took {Describe(row)} off {app.Name}: {KeptText(row)}, and {variables} no longer set.",
                row, Audit.AuditOutcome.Succeeded, [new("Variable", row.Variable, null), new("Data", null, deleteData ? "deleted" : "kept")]);

            var what = deleteData ? $"Deleted {Describe(row)} and its {(row.Kind == DatabaseKind.Storage ? "files" : "data")}" : $"Removed {Describe(row)}: {KeptText(row)}";
            var named = row.Kind == DatabaseKind.Storage ? "S3's variables" : row.Variable;
            if (app.Deployed)
            {
                var deployment = await ApplyGitAsync(app, ct);
                return new DatabaseDone(true, $"{what}. {Untaking(app, named, deployment)}", appId, row.Id, deployment);
            }
            var gone = new Dictionary<string, string?>(StringComparer.Ordinal) { [row.Variable] = null };
            if (row.Kind == DatabaseKind.Redis && kv is not null || row.Kind == DatabaseKind.Storage || MySqlSql.IsMySql(row.Kind) || row.Kind == DatabaseKind.MongoDb)
                foreach (var name in VariablesOf(row, await RowsAsync(appId, ct), onServer: false).Where(n => n != row.Variable)) gone[name] = null;
            var (ok, message, job) = await ApplyEnvAsync(app, gone, ct);
            return ok
                ? new DatabaseDone(true, $"{what}. {(job is null ? message : $"{app.Name} is recreated without {named}.")}", appId, row.Id, Job: job)
                : new DatabaseDone(true, $"{what}, but {named} {(row.Kind == DatabaseKind.Storage ? "are" : "is")} still in {app.Name}'s container: {message.TrimEnd('.')}.", appId, row.Id);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Untaking(AppDefinition app, string variable, int? deployment) =>
        deployment is not null ? $"A deploy without a build takes {variable} out of {app.Name}."
        : app.CurrentImage is null ? $"Its first deploy doesn't get {variable}."
        : $"{app.Name} goes without {variable} when it starts again.";

    private static string Describe(ManagedDatabase row) => row.Kind switch
    {
        DatabaseKind.Redis => $"its Redis ({row.Name})",
        DatabaseKind.Storage => $"its file storage ({row.Name})",
        DatabaseKind.MySql or DatabaseKind.MariaDb or DatabaseKind.MongoDb => $"the {KindText(row.Kind)} database {row.Name}",
        _ => $"the Postgres database {row.Name}",
    };

    private static string KeptText(ManagedDatabase row) => row.Kind switch
    {
        DatabaseKind.Redis => $"its data stays in the volume {RedisVolumeOf(row)}",
        DatabaseKind.Storage => $"its files stay in the bucket {row.Name} on the file storage server (Settings › Databases), and its key no longer works",
        _ => $"its data stays on {row.Server}",
    };

    private static string RedisVolumeOf(ManagedDatabase row) =>
        row.Server.EndsWith("_redis", StringComparison.Ordinal) ? row.Server + "-data" : row.Server + "_redis-data";

    // ---- A move to a server (ServerMove) ----

    /// <summary>Who reads a database of this host's for a move: its Postgres server's own login (its container, superuser and password); null when it can't be used now.</summary>
    internal async Task<ServerLogin?> HereLoginAsync(ManagedDatabase row, CancellationToken ct = default) => (await servers.LoginAsync(row.Server, ct)).Login;

    /// <summary>A database of this host's let go of with its data, once its app works on the server it moved to: null when done, else why not.</summary>
    internal Task<string?> LetGoHereAsync(ManagedDatabase row, CancellationToken ct = default) => LetGoAsync(row, deleteData: true, ct);

    /// <summary>
    /// The app's databases' rows once it works on a server it moved to: each its own container there now (gb-&lt;slug&gt;--postgres,
    /// --redis), its database, role and password kept, as its container there was made with them.
    /// </summary>
    internal async Task MovedToServerAsync(int appId, string slug, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var row in await db.ManagedDatabases.Where(d => d.AppId == appId).ToListAsync(ct))
        {
            row.Server = Engines.ServerNames.Member(slug, MemberOf(row.Kind));
            if (row.Kind == DatabaseKind.Redis) row.Name = row.Server;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The addresses on a server a move's deploy kept for the app's databases, forgotten: the move didn't work, so they stay this host's.</summary>
    internal async Task ForgetAddressesAsync(IEnumerable<int> databaseIds, CancellationToken ct = default)
    {
        var keys = databaseIds.Select(AddressKey).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Settings.Where(s => keys.Contains(s.Key)).ExecuteDeleteAsync(ct).InPlainWords();
    }

    // ---- A move to this host (ServerMove) ----

    /// <summary>
    /// Why an app's Postgres database can't be made on this host for a move now, in a sentence that says how to make it
    /// possible; null when this host's Postgres server for new databases (Settings › Databases) can take one.
    /// </summary>
    internal async Task<string?> HerePostgresProblemAsync(CancellationToken ct = default)
    {
        string? server;
        try
        {
            server = (await servers.DefaultAsync(null, ct))?.Container;
        }
        catch (InvalidOperationException ex)
        {
            return $"There's no Postgres server on this host that Gitberth can use for its database now ({ex.Message.TrimEnd('.')}): create one in Settings › Databases (or choose one there for new databases), then move it.";
        }
        if (server is null)
            return "There's no Postgres server on this host that Gitberth can use for its database: create one in Settings › Databases (or choose one there for new databases), then move it.";
        var (found, login) = await servers.LoginAsync(server, ct);
        return login is not null ? null
            : $"Gitberth can't use {server}, this host's Postgres server for new databases, now{(found?.Problem is { Length: > 0 } why ? ": " + why.TrimEnd('.') : "")}. Fix it in Settings › Databases (or choose another there), then move it.";
    }

    /// <summary>
    /// A Postgres database of the app's own for a move to this host, made on this host's Postgres server for new databases as
    /// Add a database makes one (its own name, role and password), its variable the one it had: the row it gets at the switch
    /// (not kept yet), and that server's container, where its data is loaded.
    /// </summary>
    internal async Task<(ManagedDatabase Row, string Container)> MakeHereForMoveAsync(AppDefinition app, ManagedDatabase was, CancellationToken ct = default)
    {
        var made = await MakePostgresAsync(app, was.Variable, null, ct);
        if (made.Error is not null || made.Row is not { } row) throw new InvalidOperationException(made.Error ?? "Its database couldn't be made on this host.");
        return (row, row.Server);
    }

    /// <summary>
    /// An app's Redis on this host for a move, as Add a database makes one (a container and a volume of its own, its alias on
    /// the shared network), with the password it had: its volume is filled first (<paramref name="fill"/>, given its name), so
    /// it starts with its data. The row it gets at the switch (not kept yet).
    /// </summary>
    internal async Task<ManagedDatabase> MakeRedisHereForMoveAsync(AppDefinition app, ManagedDatabase was, Func<string, Task> fill, CancellationToken ct = default)
    {
        var alias = await RedisAliasAsync(app.Slug, ct);
        var container = DatabaseNames.RedisContainer(app.ContainerName);
        var volume = DatabaseNames.RedisVolume(app.ContainerName);
        var password = protector.TryUnprotect(was.ProtectedPassword);
        if (password.Length == 0) password = NewPassword();
        await fill(volume);
        if (await StartRedisAsync(container, volume, alias, app.Slug, password, ct) is { } error) throw new InvalidOperationException(error);
        return new ManagedDatabase
        {
            AppId = app.Id, Kind = DatabaseKind.Redis, Server = container, Name = alias, Role = null,
            ProtectedPassword = protector.Protect(password), Variable = was.Variable, Created = true,
        };
    }

    /// <summary>What a deploy on this host sets from databases a move made here, before the app's rows say so (its variables, their connection strings).</summary>
    internal async Task<IReadOnlyList<ProvidedVariable>> HereValuesAsync(IEnumerable<ManagedDatabase> rows, CancellationToken ct = default)
    {
        var list = new List<ProvidedVariable>();
        foreach (var row in rows) list.Add(new ProvidedVariable(row.Variable, await UrlAsync(row, null, ct), From(row), protector.TryUnprotect(row.ProtectedPassword)));
        return list;
    }

    /// <summary>
    /// The app's databases' rows once it works where a move from a server took it: each the one made for it (by its ID), its
    /// server, name, role and password; its variable kept. The addresses its server's containers had are forgotten.
    /// </summary>
    internal async Task MovedFromServerAsync(IReadOnlyDictionary<int, ManagedDatabase> made, CancellationToken ct = default)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            foreach (var row in await db.ManagedDatabases.Where(d => made.Keys.Contains(d.Id)).ToListAsync(ct))
            {
                var now = made[row.Id];
                (row.Server, row.Name, row.Role, row.ProtectedPassword, row.Created) = (now.Server, now.Name, now.Role, now.ProtectedPassword, true);
            }
            await db.SaveChangesAsync(ct);
        }
        await ForgetAddressesAsync(made.Keys, ct);
    }

    // What letting go of a database does: a Postgres database dropped (with deleteData) or left as it is; a Redis's container
    // removed, and its volume with deleteData. Null when done, else why not.
    private async Task<string?> LetGoAsync(ManagedDatabase row, bool deleteData, CancellationToken ct)
    {
        // File storage: its key deleted (and its public read taken back); its files with deleteData, else they stay in its bucket.
        if (row.Kind == DatabaseKind.Storage)
            return storage is null ? "Gitberth can't reach its file storage server from here." : await storage.DeleteBucketAsync(row.Name, row.Role ?? "", deleteData && row.Created, ct);
        // MySQL and MariaDB: the database and its user dropped (with deleteData), else left as they are.
        if (MySqlSql.IsMySql(row.Kind)) return await LetGoMySqlAsync(row, deleteData, ct);
        // MongoDB: the database and its user dropped (with deleteData), else left as they are.
        if (row.Kind == DatabaseKind.MongoDb) return await LetGoMongoAsync(row, deleteData, ct);
        if (row.Kind == DatabaseKind.Redis)
        {
            var rm = await _docker.RemoveAsync(row.Server, ct);
            if (!rm.Ok && await _docker.ContainerExistsAsync(row.Server, ct)) return $"Docker didn't remove {row.Server}: {PostgresAdmin.FirstLine(rm.ErrorText)}.";
            if (deleteData)
            {
                var volume = RedisVolumeOf(row);
                // A Files tab's helper holds the Redis's volume while the tab is open: it goes first, or it'd stay "in use".
                if (appFiles is not null) await appFiles.LetGoOfContainersAsync([row.Server]);
                var v = await _docker.RemoveVolumeAsync(volume, ct);
                if (!v.Ok && !v.ErrorText.Contains("no such volume", StringComparison.OrdinalIgnoreCase)) return $"Docker didn't remove the volume {volume}: {PostgresAdmin.FirstLine(v.ErrorText)}.";
            }
            return null;
        }
        if (!deleteData || !row.Created) return null;
        var (server, login) = await servers.LoginAsync(row.Server, ct);
        if (login is null)
            return server is null ? $"There's no Postgres server called {row.Server}, so {row.Name} can't be dropped." : $"Gitberth can't use {row.Server} now: {server.Problem}";
        return await _admin.DropAsync(login, row.Name, row.Role, ct);
    }

    /// <summary>
    /// An app that's being deleted: each of its databases is let go of before its row goes (the rows go with it). With
    /// <paramref name="deleteData"/> (always for a preview) the data goes too; a Redis's container goes either way. What
    /// can't be dropped is logged and recorded, never a reason to keep the app.
    /// </summary>
    public async Task DeleteWithAppAsync(int appId, bool deleteData, CancellationToken ct = default)
    {
        var rows = await RowsAsync(appId, ct);
        if (rows.Count == 0) return;
        AppDefinition? app, parent = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app?.ParentAppId is int parentId) parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == parentId, ct);
        }
        if (app is null) return;
        // On a server a database's data is in its container's volume, which goes with it, as the app's own volumes do there
        // (its deletion is asked for with them: AppActions.KeepsDataOnServerAsync).
        var drop = deleteData || app.IsPreview || app.OnServer;
        foreach (var row in rows)
        {
            string? error;
            try
            {
                error = app.OnServer ? await LetGoOnServerAsync(app, row, ct) : await LetGoAsync(row, drop, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
            }
            if (error is not null) logger.LogWarning("Letting go of {Database} of {App}: {Error}", row.Name, app.Slug, error);
            var owner = parent ?? app;
            var whose = app.IsPreview ? $"the preview {app.Name}" : app.Name;
            Audited(app.IsPreview ? "preview.database.removed" : "app.database.removed", owner,
                error is not null ? $"Couldn't delete {Describe(row)} of {whose}: {error.TrimEnd('.')}."
                : drop && row.Created ? $"Deleted {Describe(row)} of {whose} with it."
                : $"Let go of {Describe(row)} of {whose} with it: {KeptText(row)}.",
                row, error is null ? Audit.AuditOutcome.Succeeded : Audit.AuditOutcome.Failed,
                [new("Data", null, error is null && drop && row.Created ? "deleted" : "kept")], target: app.IsPreview ? app.Name : null);
        }
        // The rows go with the app's; their marks (a copy that never finished, made empty, an address on a server, the
        // options an app moved in with, going through a Neon stand-in) go now.
        var marks = rows.SelectMany(r => new[] { CopyingKey(r.Id), EmptyKey(r.Id), AddressKey(r.Id), OptionsKey(r.Id), NeonStandIn.MarkKey(r.Id) }).ToList();
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            await db.Settings.Where(s => marks.Contains(s.Key)).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
        // A Redis's REST API tokens go too (its row goes with the app's), and file storage's public read choice.
        if (kv is not null && rows.Where(r => r.Kind == DatabaseKind.Redis).Select(r => r.Id).ToList() is { Count: > 0 } redis)
            await kv.ForgetAsync(redis, CancellationToken.None);
        if (storage is not null && rows.Where(r => r.Kind == DatabaseKind.Storage).Select(r => r.Id).ToList() is { Count: > 0 } files)
            await storage.ForgetAsync(files, CancellationToken.None);
    }

    // ---- How the app takes a change ----

    /// <summary>
    /// A Git app takes a change of its databases as a change of its variables: a deploy without a build when it runs (one
    /// under way is followed instead), else when it starts again. Builds get it from the next one on. The deploy, when one
    /// started.
    /// </summary>
    private async Task<int?> ApplyGitAsync(AppDefinition app, CancellationToken ct)
    {
        if (app.CurrentImage is null) return null;
        int? deployment = null;
        if (actions is not null)
        {
            try
            {
                deployment = await actions.Value.ApplyIfRunningAsync(app.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't deploy {App} after its databases changed", app.Slug);
            }
        }
        if (deployment is not null) return deployment;
        // Not running now: its next start makes its container again, with the change, rather than starting the old one.
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.ConfigChangePending, true)
            .SetProperty(a => a.UpdatedAt, DateTime.UtcNow), CancellationToken.None).InPlainWords();
        return null;
    }

    // Why the change engine won't change the app's environment, said before anything's made; null when it will.
    private async Task<string?> EnvRefusalAsync(AppDefinition app, CancellationToken ct)
    {
        if (settings is null) return $"Gitberth can't change {app.Name}'s environment from here.";
        var view = await settings.Value.LoadAsync(app.ContainerName, ct);
        if (view is null) return $"There's no app called {app.ContainerName}.";
        if (view.Access.Compose is { } compose)
            return $"Compose made {app.ContainerName} (project {compose.Project}): Compose would undo a change Gitberth made to it, so it can't get a database from here.";
        if (view.Access.ReadOnly.Contains(SettingField.Env)) return view.Access.Recreate ?? $"Gitberth doesn't change {app.Name}'s environment.";
        return view.Access.Recreate is { } why ? $"Gitberth won't recreate {app.Name} now: {why.TrimEnd('.')}." : null;
    }

    /// <summary>
    /// Any other app takes a change of its databases through its settings: the variable set (or taken out) of its
    /// container's environment by the change engine, which recreates it with its checks, as an edit on its Environment tab
    /// would. (ok, what it said, the engine's job when one runs).
    /// </summary>
    private async Task<(bool Ok, string Message, PortChangeJob? Job)> ApplyEnvAsync(AppDefinition app, IReadOnlyDictionary<string, string?> changes, CancellationToken ct)
    {
        if (settings is null) return (false, $"Gitberth can't change {app.Name}'s environment from here.", null);
        var variable = changes.Keys.First();
        try
        {
            await WaitForChangeAsync(app.ContainerName, ct);
            var view = await settings.Value.LoadAsync(app.ContainerName, ct);
            if (view is null) return (false, $"There's no app called {app.ContainerName}.", null);
            var env = view.Container.Env.Where(e => !changes.ContainsKey(e.Key)).ToList();
            foreach (var (key, value) in changes)
            {
                if (value is not null) env.Add(new EnvSetting(key, value, FromImage: false, Secret: true));
                // The image's own value of that name, when it has one, is the container's again.
                else if (view.Container.Env.FirstOrDefault(e => e.Key == key && e.FromImage) is { } image) env.Add(image);
            }
            var edit = new SettingsEdit(view.ContainerId, view.Container, view.Container with { Env = env }, view.Options, view.Options);
            var plan = await settings.Value.PlanAsync(app.ContainerName, edit, ct);
            if (plan.Lines.Count == 0) return (true, changes[variable] is null ? $"{app.Name} didn't have {variable}." : $"{app.Name} has it already.", null);
            if (plan.Blocked is { } blocked) return (false, blocked, null);
            if (plan.Problems.Count > 0) return (false, plan.Problems[0].Message, null);
            if (plan.ComposeSnippet is not null) return (false, "Compose manages its container, so the change would be its file's", null);
            var outcome = await settings.Value.ApplyAsync(plan, ApplyTiming.Now, ct);
            return (outcome.Ok, outcome.Message, outcome.Job);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't change {Container}'s environment for its database", app.ContainerName);
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// A change the engine is making to the container now (the recreate a database's add just started, say) ends first, for
    /// <see cref="ChangeWait"/> at most: this one is made on what that leaves, rather than refused for it.
    /// </summary>
    private async Task WaitForChangeAsync(string container, CancellationToken ct)
    {
        var until = DateTime.UtcNow + ChangeWait;
        while (DateTime.UtcNow < until)
        {
            if (changer?.Value.JobFor(container) is { Completion.IsCompleted: false } job)
            {
                try
                {
                    await job.Completion.WaitAsync(until - DateTime.UtcNow, ct);
                }
                catch (TimeoutException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // However it ended, it's over: the plan is made on what it left.
                }
                continue;
            }
            if (locks?.IsHeld(container) != true) return;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    // ---- On a server ----
    //
    // An app on a server (AppDefinition.EngineId) gets a Postgres or a Redis of its own there: a container of its own beside
    // the app's (gb-<slug>--postgres, gb-<slug>--redis), made from the image this host's run, with Gitberth's agent added,
    // at its own address on the LAN and with its data in a volume of its own. Adding one keeps its row (its password, as
    // every database's, only in the app's protected settings) and has the app deployed without a build: that deploy makes
    // the container first, then gives the app the variable, pointing at the container's address (DeployPipeline). Its data
    // goes with its container, as the app's own volumes do there: removing it deletes it, and so does the app's deletion.

    /// <summary>What one of an app's databases on its server is to the app's containers there: its member name, postgres or redis.</summary>
    public static string MemberOf(DatabaseKind kind) => kind == DatabaseKind.Redis ? "redis" : "postgres";

    /// <summary>The image a database on a server runs: the one this host's run (its Postgres servers', its apps' Redis).</summary>
    public static string ServerImageOf(DatabaseKind kind) => kind == DatabaseKind.Redis ? RedisImage : DatabaseServers.ServerImage;

    /// <summary>Where a database on a server listens.</summary>
    public static int PortOf(DatabaseKind kind) => kind == DatabaseKind.Redis ? RedisPort : 5432;

    /// <summary>
    /// What an app's Redis runs, through sh, its password read from its environment (REDIS_PASSWORD), never a command line:
    /// the image's own entrypoint still runs, gives /data to the redis user and drops root.
    /// </summary>
    public const string RedisCommand = "exec docker-entrypoint.sh redis-server --appendonly yes --requirepass \"$REDIS_PASSWORD\"";

    /// <summary>
    /// The database and its user in an app's own Postgres on a server: the slug as an identifier (my_shop), never one Postgres
    /// keeps for itself (pg_…).
    /// </summary>
    public static string ServerDatabaseName(string slug)
    {
        var name = DatabaseNames.Identifier(slug);
        return DatabaseNames.Shorten(name.StartsWith("pg_", StringComparison.Ordinal) || name == "pg" ? "app_" + name : name);
    }

    /// <summary>The setting that keeps the address on the LAN a database on a server was last given to its app at.</summary>
    internal static string AddressKey(int databaseId) => "databases.address." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The address on the LAN its app was last given a database on a server at; null before its first deploy made its container.</summary>
    public async Task<string?> AddressAsync(int databaseId, CancellationToken ct = default)
    {
        var key = AddressKey(databaseId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) is { Length: > 0 } address ? address : null;
    }

    /// <summary>Keeps the address on the LAN a deploy gives the app a database on a server at.</summary>
    public async Task KeepAddressAsync(int databaseId, string address)
    {
        var key = AddressKey(databaseId);
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        if (await db.Settings.FirstOrDefaultAsync(s => s.Key == key, CancellationToken.None) is { } kept) kept.Value = address;
        else db.Settings.Add(new Setting { Key = key, Value = address });
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>"its own Postgres (gb-shop--postgres)", "its own Redis (gb-shop--redis)": what a server app's variable is set from.</summary>
    public static string FromServer(ManagedDatabase row) => $"its own {KindText(row.Kind)} ({row.Server})";

    // The app when it's on a server; null for an app on this host.
    private async Task<AppDefinition?> ServerAppAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId && a.EngineId != null, ct);
    }

    // The server an app runs on, as Settings › Engines names it (its ID when it isn't there any more).
    private string ServerNameOf(AppDefinition app)
    {
        try
        {
            return serverApps?.Of(app)?.Deploys.Name ?? app.EngineId ?? "its server";
        }
        catch (InvalidOperationException)
        {
            return app.EngineId ?? "its server";
        }
    }

    // Adds a Postgres or a Redis of its own on the app's server: its row now, its container by the deploy that follows.
    private async Task<DatabaseDone> AddOnServerAsync(AppDefinition app, DatabaseKind kind, string variable, IReadOnlyList<ManagedDatabase> rows, CancellationToken ct)
    {
        var on = ServerNameOf(app);
        if (kind == DatabaseKind.Postgres && rows.FirstOrDefault(r => r.Kind == DatabaseKind.Postgres) is { } postgres)
            return new DatabaseDone(false, $"It has a Postgres of its own on {on} already, in {postgres.Variable}: give its other variables the same connection string.", app.Id);
        var container = Engines.ServerNames.Member(app.Slug, MemberOf(kind));
        var name = ServerDatabaseName(app.Slug);
        var row = new ManagedDatabase
        {
            AppId = app.Id, Kind = kind, Server = container, Name = kind == DatabaseKind.Redis ? container : name, Role = kind == DatabaseKind.Redis ? null : name,
            ProtectedPassword = protector.Protect(NewPassword()), Variable = variable, Created = true,
        };
        VariableReplaces replaces;
        try
        {
            replaces = await ReplacesAsync(app.Id, variable, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Couldn't tell what {Variable} replaces for {App}", variable, app.Slug);
            replaces = VariableReplaces.Nothing;
        }
        await KeepAsync(row);
        Audited("app.database.added", app,
            $"Added a {KindText(kind)} of its own on {on} to {app.Name}: its container there, {container}, is made by its next deploy, and its connection string is in {variable}.",
            row, Audit.AuditOutcome.Succeeded,
            [
                new("Kind", null, KindText(kind)), new("Server", null, on), new("Container", null, container), new("Variable", null, variable),
                .. replaces.Any ? new[] { new Audit.AuditChange("Replaces", null, replaces.Environment && replaces.GitHub ? $"the Environment tab's and {replaces.Host}'s value" : replaces.Environment ? "the Environment tab's value" : $"{replaces.Host}'s value") } : [],
            ]);
        var deployment = await ApplyGitAsync(app, ct);
        var taking = deployment is not null ? $"A deploy without a build makes its container on {on} first, then gives {app.Name} {variable}."
            : app.CurrentImage is null ? $"Its first deploy makes its container on {on} first, and gives it {variable}."
            : $"Its container on {on} is made when {app.Name} is deployed or started again, which gives it {variable}.";
        return new DatabaseDone(true, $"Added a {KindText(kind)} of its own on {on}. {taking}", app.Id, row.Id, deployment);
    }

    // A server app's databases as its Databases section shows them: where each is reached (its address, once its container
    // is made), and whether its container runs, from the server's list kept while its events are followed (no call). Their
    // sizes aren't read there.
    private async Task<IReadOnlyList<DatabaseView>> ListOnServerAsync(AppDefinition app, IReadOnlyList<ManagedDatabase> rows, CancellationToken ct)
    {
        var on = ServerNameOf(app);
        IReadOnlyList<NetworkContainer> seen;
        try
        {
            seen = serverApps is null ? [] : await serverApps.DatabasesAsync(app, ct);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or DockerApiException)
        {
            seen = [];
        }
        var views = new List<DatabaseView>();
        foreach (var r in rows)
        {
            var address = await AddressAsync(r.Id, ct);
            var container = seen.FirstOrDefault(c => c.Name == r.Server);
            var problem = address is null ? $"Its container on {on} is made by {app.Name}'s next deploy."
                : container is null ? $"Its container {r.Server} isn't on {on} any more: {app.Name}'s next deploy makes it again, empty."
                : !container.Running ? $"Its container {r.Server} on {on} isn't running." : null;
            views.Add(View(r, address ?? "", null, problem));
        }
        return views.OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).ToList();
    }

    // Why a database on a server isn't removed with its data kept: there, its data is its container's volume, which goes with it.
    private string KeptOnServerRefusal(AppDefinition app, ManagedDatabase row) =>
        $"On {ServerNameOf(app)} the data of {Describe(row)} is in its container's volume, which goes with the container: it's removed only with its data.";

    /// <summary>Why a database on a server keeps no data once it's removed, for its Remove dialog: its data goes with its container.</summary>
    public static string OnServerRemoves(string server) =>
        $"On {server} its data is in its container's volume, which goes with the container: removing it deletes its data.";

    // A database on a server let go of: its container there destroyed with its volume (its data), and any template of it
    // left there deleted. A server gone from Settings › Engines can't be reached: what's on it stays, and the log says so.
    private async Task<string?> LetGoOnServerAsync(AppDefinition app, ManagedDatabase row, CancellationToken ct)
    {
        if (serverApps is null) return $"Gitberth can't reach {ServerNameOf(app)} from here.";
        try
        {
            if (serverApps.Of(app) is { Deploys: var deploys })
            {
                var mine = (await serverApps.RefAsync(app, ct)) with { Member = MemberOf(row.Kind) };
                foreach (var c in await deploys.ContainersAsync(mine, ct)) await deploys.DestroyAsync(mine, c.Vmid, withVolumes: true, ct);
                foreach (var template in await deploys.TemplatesAsync(mine, ct)) await deploys.DeleteTemplateAsync(mine, template, ct);
            }
        }
        catch (Engines.EngineMissingException ex)
        {
            logger.LogWarning("Letting go of {Database} of {App}: {Why} Its container there stays as it is.", row.Name, app.Slug, ex.Message);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            return $"{ServerNameOf(app)} didn't remove its container {row.Server}: {ex.Message.TrimEnd('.')}.";
        }
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            var key = AddressKey(row.Id);
            await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
        }
        return null;
    }

    /// <summary>
    /// A server app's databases whose containers' addresses there changed (DHCP), from the server's list kept while its
    /// events are followed (<paramref name="seen"/>, no call): each one's new address is kept, said in the app's Activity,
    /// and the app is deployed without a build, which gives it the new address (one under way is followed; a stopped app
    /// takes it when it starts). Whether any moved. Nothing for an app on this host, or a container that has no address now.
    /// </summary>
    public async Task<bool> FollowAddressesAsync(AppDefinition app, IReadOnlyList<NetworkContainer> seen, CancellationToken ct = default)
    {
        if (!app.OnServer || seen.Count == 0) return false;
        var moved = new List<(ManagedDatabase Row, string Was, string Now)>();
        foreach (var row in await RowsAsync(app.Id, ct))
        {
            if (seen.FirstOrDefault(c => c.Name == row.Server && c.Running) is not { } container || Deploy.ServerApps.AddressOf(container) is not { } now) continue;
            var was = await AddressAsync(row.Id, ct);
            // Never given to the app yet: its deploy reads it, and keeps it then.
            if (was is null || was == now) continue;
            await KeepAddressAsync(row.Id, now);
            moved.Add((row, was, now));
        }
        if (moved.Count == 0) return false;
        var deployment = await ApplyGitAsync(app, ct);
        var on = ServerNameOf(app);
        foreach (var (row, was, now) in moved)
            Audited("app.database.moved", app,
                $"{app.Name}'s {KindText(row.Kind)} on {on} ({row.Server}) is at {now} now, not {was} (its address on the LAN changed): "
                + (deployment is not null ? $"a deploy without a build gives {app.Name} the new address in {row.Variable}." : $"{app.Name} gets it in {row.Variable} when it's deployed or started again."),
                row, Audit.AuditOutcome.Succeeded, [new("Address", was, now), new("Variable", null, row.Variable)]);
        logger.LogInformation("{App}'s databases on its server moved ({Moved}): {What}", app.Slug, string.Join(", ", moved.Select(m => $"{m.Row.Server} {m.Was} -> {m.Now}")),
            deployment is not null ? $"deploy {deployment} gives the app the new addresses" : "the app takes them at its next deploy or start");
        return true;
    }

    // ---- Previews ----

    /// <summary>
    /// The databases of a preview of an app on a server, kept as rows of the preview's own: a Postgres or a Redis of its own
    /// on the same server for each of its parent's own (<see cref="RowsAsync"/>) whose variable the parent gives previews no
    /// value of its own for, each in a container of its own there (gb-&lt;preview&gt;--postgres), which the preview's deploy
    /// makes as an app's (<see cref="AddOnServerAsync"/>'s row, made once and kept; its container and data go with the
    /// preview). They start empty, or, for a parent whose previews get a copy of production's, its Postgres is marked to take
    /// one (<see cref="CopiesDueAsync"/>: the deploy copies it once the container answers); a Redis always starts empty, and a
    /// fork's preview that gets none of the app's secrets gets no copy either. Whether the preview gets databases of its own:
    /// false when the parent's previews get none (<see cref="PreviewDatabaseMode.Off"/>), whose rows made before then aren't used.
    /// </summary>
    public async Task<bool> ForServerPreviewAsync(AppDefinition preview, AppDefinition parent, IReadOnlySet<string> forPreviews, string server, IDatabaseLog log,
        CancellationToken ct = default)
    {
        var mine = await RowsAsync(preview.Id, ct);
        if (parent.PreviewDatabases == PreviewDatabaseMode.Off)
        {
            if (mine.Count > 0) log.Line($"{parent.Name}'s previews get no database of their own (Settings › Previews), so the ones made for this preview before aren't used.");
            return false;
        }
        var wanted = (await RowsAsync(parent.Id, ct)).Where(r => !forPreviews.Contains(r.Variable)).ToList();
        var copy = parent.PreviewDatabases == PreviewDatabaseMode.CopyOfProduction;
        var fork = copy && await ForkWithoutSecretsAsync(preview, parent, ct);
        foreach (var production in wanted)
        {
            if (mine.Any(r => r.Kind == production.Kind)) continue;
            var container = Engines.ServerNames.Member(preview.Slug, MemberOf(production.Kind));
            var name = ServerDatabaseName(preview.Slug);
            var row = new ManagedDatabase
            {
                AppId = preview.Id, Kind = production.Kind, Server = container, Name = production.Kind == DatabaseKind.Redis ? container : name,
                Role = production.Kind == DatabaseKind.Redis ? null : name, ProtectedPassword = protector.Protect(NewPassword()), Variable = production.Variable, Created = true,
            };
            var copying = copy && !fork && production.Kind == DatabaseKind.Postgres;
            log.Step($"The preview gets a {KindText(production.Kind)} of its own on {server}, {(copying ? "a copy of production's" : "empty")}, for {production.Variable}: {container}");
            if (copy && fork && production.Kind == DatabaseKind.Postgres)
                log.Line("Not a copy of production's: the pull request comes from a fork, and its preview gets none of the app's secrets (its Previews settings). The preview's database starts empty.");
            await KeepAsync(row, copying: copying, empty: !copying && production.Kind == DatabaseKind.Postgres);
            mine.Add(row);
            Audited("preview.database.created", parent,
                $"Made the preview {preview.Name}'s own {KindText(production.Kind)} on {server} for {production.Variable}, {(copying ? "a copy of production's" : "empty")}, in a container of its own ({container}).",
                row, Audit.AuditOutcome.Succeeded, [new("Variable", null, production.Variable), new("Data", null, copying ? "copied from production" : "empty")], target: preview.Name);
        }
        return true;
    }

    /// <summary>
    /// A preview on a server's own Postgres databases whose copy of production's data isn't done yet (their mark is still
    /// there, <see cref="ForServerPreviewAsync"/>), each with its parent's it copies (the one for the same variable).
    /// </summary>
    public async Task<IReadOnlyList<(ManagedDatabase Mine, ManagedDatabase Production)>> CopiesDueAsync(AppDefinition preview, AppDefinition parent, CancellationToken ct = default)
    {
        var mine = (await RowsAsync(preview.Id, ct)).Where(r => r.Kind == DatabaseKind.Postgres).ToList();
        if (mine.Count == 0) return [];
        var marks = mine.Select(r => CopyingKey(r.Id)).ToList();
        HashSet<string> due;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            due = (await db.Settings.AsNoTracking().Where(s => marks.Contains(s.Key)).Select(s => s.Key).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var production = (await RowsAsync(parent.Id, ct)).Where(r => r.Kind == DatabaseKind.Postgres).ToList();
        return [.. mine.Where(r => due.Contains(CopyingKey(r.Id)))
            .Select(r => (r, production.FirstOrDefault(p => string.Equals(p.Variable, r.Variable, StringComparison.OrdinalIgnoreCase)) ?? production.FirstOrDefault()))
            .Where(p => p.Item2 is not null).Select(p => (p.r, p.Item2!))];
    }

    /// <summary>A preview's database's copy of production's data is done: its mark goes.</summary>
    public Task CopyDoneAsync(ManagedDatabase row) => CopiedAsync(row);

    // Where a preview's database comes from: one of the parent's own databases (Own: its role and password read it for a
    // copy), or production's variable pointing at a Postgres server on this host that Gitberth can use (Url: its role and
    // password read it, once they're checked to).
    private sealed record Source(string Variable, DatabaseKind Kind, string Server, string Production, PostgresUrl? Url, ManagedDatabase? Own);

    /// <summary>
    /// The databases a preview gets before its build (each preview its own: <c>&lt;production's database&gt;_&lt;preview&gt;</c>
    /// and its role on the same server, empty or a copy of production's, and a Redis of its own for a parent with one), with
    /// their variables: the same names as production's, pointing at the preview's own. A database is the preview's own when
    /// its parent has one of its own on a server (<see cref="RowsAsync"/>), or when production's variable is a postgres://
    /// URL whose host is a Postgres container on this host Gitberth can use. Made once, at its first deploy; dropped with it.
    /// Nothing when the parent's previews get no database of their own (<see cref="PreviewDatabaseMode.Off"/>). A preview of
    /// a pull request from a fork that gets none of the app's secrets gets no copy of production's data either.
    /// </summary>
    /// <param name="production">What production's deploy gets, by name: the parent's own values for every deploy and for production, and the repo's GitHub variables it doesn't set itself.</param>
    /// <param name="forPreviews">Names the parent has a value for previews of its own: the owner's choice, never replaced.</param>
    /// <exception cref="InvalidOperationException">A database the preview should get couldn't be made: its deploy stops, and the next one tries again.</exception>
    public async Task<IReadOnlyList<ProvidedVariable>> ForPreviewAsync(AppDefinition preview, AppDefinition parent, IReadOnlyDictionary<string, string> production,
        IReadOnlySet<string> forPreviews, IDatabaseLog log, CancellationToken ct = default)
    {
        var mine = await RowsAsync(preview.Id, ct);
        if (parent.PreviewDatabases == PreviewDatabaseMode.Off)
        {
            if (mine.Count > 0) log.Line($"{parent.Name}'s previews get no database of their own (Settings › Previews), so the ones made for this preview before aren't used.");
            return [];
        }
        // A copy of production's data that Gitberth stopped before it finished (it was restarted, or killed) is no copy: it
        // goes, and is made again below.
        mine = await TakeBackUnfinishedAsync(mine, log);
        // A fork's preview gets none of the app's secrets unless the app gives them (its Previews settings), and production's
        // data is no less secret: its databases start empty, and one it has that may hold production's data (made while the
        // app gave forks' previews secrets, or before Gitberth marked the empty ones) is made again, empty.
        var fork = await ForkWithoutSecretsAsync(preview, parent, ct);
        if (fork) mine = await TakeBackCopiesAsync(mine, preview, parent, log);
        var sources = await SourcesAsync(parent, production, forPreviews, ct);
        var provided = new List<ProvidedVariable>();
        // One database of the preview's own for each of production's: variables that name the same one (Prisma's
        // DATABASE_URL and DIRECT_URL) point at the same preview database, each with its own URL's query.
        ManagedDatabase? files = null;
        foreach (var group in sources.GroupBy(s => s.Kind == DatabaseKind.Redis ? (s.Kind, Server: "", Production: s.Variable) : (s.Kind, s.Server, s.Production)))
        {
            var members = group.ToList();
            // File storage: a bucket of the preview's own, empty, with a key of its own; its variables are S3's, added below.
            if (members[0].Kind == DatabaseKind.Storage)
            {
                files = mine.FirstOrDefault(r => r.Kind == DatabaseKind.Storage) ?? await MakePreviewStorageAsync(preview, parent, log);
                if (!mine.Contains(files)) mine.Add(files);
                continue;
            }
            var row = members[0].Kind == DatabaseKind.Redis
                ? mine.FirstOrDefault(r => r.Kind == DatabaseKind.Redis && r.Variable == members[0].Variable)
                : mine.FirstOrDefault(r => r.Kind == members[0].Kind && r.Server == members[0].Server && members.Any(m => m.Variable == r.Variable));
            if (row is null)
            {
                row = await MakeForPreviewAsync(preview, parent, members, fork, log, ct);
                mine.Add(row);
            }
            var password = protector.TryUnprotect(row.ProtectedPassword);
            foreach (var source in members)
            {
                // A copy of one of the parent's own takes its connection options along (a parent moved in with them).
                var value = await UrlAsync(row, row.Kind == DatabaseKind.Postgres && row.Server == source.Server ? source.Url : null, ct, optionsOf: source.Own);
                log.Mask([value, password]);
                provided.Add(new ProvidedVariable(source.Variable, value,
                    row.Kind == DatabaseKind.Redis ? $"its own Redis, {row.Name}" : $"its own {KindText(row.Kind)} database {row.Name} on {row.Server}", password));
            }
        }
        // The preview's own Redis answers Upstash's REST API too, with tokens of its own; its own MySQL gives MySQL's parts.
        var extras = (await KvValuesAsync(mine.Where(r => r.Kind == DatabaseKind.Redis && provided.Any(p => p.Key == r.Variable)).ToList(), provided, ct))
            .Concat(await MySqlValuesAsync(mine.Where(r => MySqlSql.IsMySql(r.Kind) && provided.Any(p => p.Key == r.Variable)).ToList(), provided, ct))
            .Concat(await MongoValuesAsync(mine.Where(r => r.Kind == DatabaseKind.MongoDb && provided.Any(p => p.Key == r.Variable)).ToList(), provided, ct)).ToList();
        log.Mask(extras.SelectMany(e => e.Secrets));
        provided.AddRange(extras);
        if (files is not null)
        {
            var s3 = await StorageValuesAsync([files], provided, ct);
            log.Mask(s3.SelectMany(e => e.Secrets));
            provided.AddRange(s3);
        }
        return provided;
    }

    // A preview's own file storage: an empty bucket and a key of its own on the file storage server, kept at once (it goes
    // with the preview).
    private async Task<ManagedDatabase> MakePreviewStorageAsync(AppDefinition preview, AppDefinition parent, IDatabaseLog log)
    {
        if (storage is null) throw new InvalidOperationException("The preview's own file storage couldn't be made: Gitberth can't reach its file storage server from here.");
        log.Step("Making the preview's own file storage, an empty bucket");
        StorageBucket bucket;
        try
        {
            bucket = await storage.MakeBucketAsync(preview.Slug, CancellationToken.None);
        }
        catch (StorageServerException ex)
        {
            throw new InvalidOperationException($"The preview's own file storage couldn't be made: {ex.Message}");
        }
        log.Mask([bucket.SecretKey]);
        var row = StorageRow(preview.Id, bucket);
        await KeepAsync(row);
        Audited("preview.database.created", parent, $"Made the preview {preview.Name}'s own file storage, the bucket {row.Name}, empty.", row, Audit.AuditOutcome.Succeeded,
            [new("Bucket", null, row.Name), new("Data", null, "empty")], target: preview.Name);
        return row;
    }

    // A preview's databases, less those whose copy of production's data never finished (its mark is still there): each is
    // dropped and forgotten, so its deploy makes it again rather than run on half a copy.
    private async Task<List<ManagedDatabase>> TakeBackUnfinishedAsync(List<ManagedDatabase> rows, IDatabaseLog log)
    {
        if (rows.Count == 0) return rows;
        var marks = rows.Select(r => CopyingKey(r.Id)).ToList();
        HashSet<string> unfinished;
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            unfinished = (await db.Settings.AsNoTracking().Where(s => marks.Contains(s.Key)).Select(s => s.Key).ToListAsync(CancellationToken.None)).ToHashSet(StringComparer.Ordinal);
        if (unfinished.Count == 0) return rows;
        var kept = new List<ManagedDatabase>();
        foreach (var row in rows)
        {
            if (!unfinished.Contains(CopyingKey(row.Id)))
            {
                kept.Add(row);
                continue;
            }
            log.Line($"The copy of production's data into {row.Name} didn't finish (Gitberth stopped meanwhile): it's made again.");
            if (await DropForPreviewAsync(row) is not null)
                throw new InvalidOperationException($"The preview's database {row.Name}, whose copy of production's data didn't finish, couldn't be dropped to be made again.");
            await UnkeepAsync(row);
        }
        return kept;
    }

    // A preview of a pull request from a fork whose app doesn't give forks' previews secrets (Previews.PreviewCopy.WithoutSecrets).
    private async Task<bool> ForkWithoutSecretsAsync(AppDefinition preview, AppDefinition parent, CancellationToken ct)
    {
        if (parent.PreviewForkSecrets) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Previews.AsNoTracking().AnyAsync(p => p.AppId == preview.Id && p.FromFork, ct);
    }

    // A fork's preview's databases, less those that may hold production's data: each is dropped and forgotten, so its deploy
    // makes it again, empty. One Gitberth made empty (marked so) stays, and so does a Redis, which always starts empty.
    private async Task<List<ManagedDatabase>> TakeBackCopiesAsync(List<ManagedDatabase> rows, AppDefinition preview, AppDefinition parent, IDatabaseLog log)
    {
        var postgres = rows.Where(r => (r.Kind == DatabaseKind.Postgres || MySqlSql.IsMySql(r.Kind) || r.Kind == DatabaseKind.MongoDb) && r.Created).ToList();
        if (postgres.Count == 0) return rows;
        var marks = postgres.Select(r => EmptyKey(r.Id)).ToList();
        HashSet<string> empty;
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            empty = (await db.Settings.AsNoTracking().Where(s => marks.Contains(s.Key)).Select(s => s.Key).ToListAsync(CancellationToken.None)).ToHashSet(StringComparer.Ordinal);
        var kept = new List<ManagedDatabase>();
        foreach (var row in rows)
        {
            if (!postgres.Contains(row) || empty.Contains(EmptyKey(row.Id)))
            {
                kept.Add(row);
                continue;
            }
            log.Line($"{row.Name} may hold production's data, and a preview of a pull request from a fork gets none of it: it's made again, empty.");
            if (await DropForPreviewAsync(row) is not null)
                throw new InvalidOperationException($"The preview's database {row.Name} may hold production's data, and it couldn't be dropped to be made again empty, so the preview isn't deployed.");
            await UnkeepAsync(row);
            Audited("preview.database.removed", parent,
                $"Deleted the preview {preview.Name}'s database {row.Name}: it may hold production's data, and a preview of a pull request from a fork gets none of it. It's made again, empty.",
                row, Audit.AuditOutcome.Succeeded, [new("Data", null, "deleted: a fork's preview gets none of production's")], target: preview.Name);
        }
        return kept;
    }

    /// <summary>
    /// The variables each preview of the parent gets a database of its own for with <paramref name="mode"/>, as they'd be
    /// found now (for its Previews section), each with where its database goes ("DATABASE_URL", "postgres").
    /// </summary>
    public async Task<IReadOnlyList<(string Variable, DatabaseKind Kind, string Server)>> PreviewVariablesAsync(AppDefinition parent, PreviewDatabaseMode mode,
        IReadOnlyDictionary<string, string> production, IReadOnlySet<string> forPreviews, CancellationToken ct = default) =>
        mode == PreviewDatabaseMode.Off ? [] : (await SourcesAsync(parent, production, forPreviews, ct)).Select(s => (s.Variable, s.Kind, s.Server)).ToList();

    private async Task<List<Source>> SourcesAsync(AppDefinition parent, IReadOnlyDictionary<string, string> production, IReadOnlySet<string> forPreviews, CancellationToken ct)
    {
        var sources = new List<Source>();
        foreach (var row in await RowsAsync(parent.Id, ct))
            if (!forPreviews.Contains(row.Variable)) sources.Add(new Source(row.Variable, row.Kind, row.Server, row.Name, null, row));
        IReadOnlyList<PostgresServer>? list = null;
        foreach (var (name, value) in production.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (forPreviews.Contains(name) || sources.Any(s => s.Variable == name)) continue;
            if (DatabaseUrls.ParsePostgres(value) is not { Database: { } database } url) continue;
            try
            {
                list ??= await servers.ListAsync(ct);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogInformation(ex, "Couldn't list the Postgres servers for {App}'s previews", parent.Slug);
                return sources;
            }
            if (list.FirstOrDefault(s => s.Names.Contains(url.Host, StringComparer.OrdinalIgnoreCase)) is { Usable: true } server)
                sources.Add(new Source(name, DatabaseKind.Postgres, server.Container, database, url, null));
        }
        return sources;
    }

    /// <summary>
    /// A preview's own database for one of production's (<paramref name="members"/>: the variables that name it), or its own
    /// Redis. It's kept (its row saved) as soon as it exists, so nothing the deploy stops for from then on (a cancel when its
    /// pull request closes or it's removed, Gitberth stopping, an error) leaves anything no one keeps: what didn't come to be
    /// is taken back at once, and whatever is kept goes with the preview.
    /// </summary>
    /// <param name="fork">A fork's preview without the app's secrets: its database starts empty, whatever the app's choice.</param>
    private async Task<ManagedDatabase> MakeForPreviewAsync(AppDefinition preview, AppDefinition parent, IReadOnlyList<Source> members, bool fork, IDatabaseLog log,
        CancellationToken ct)
    {
        var source = members[0];
        var password = NewPassword();
        log.Mask([password]);
        if (source.Kind == DatabaseKind.Redis) return await MakePreviewRedisAsync(preview, parent, source, password, log, ct);
        if (MySqlSql.IsMySql(source.Kind)) return await MakePreviewMySqlAsync(preview, parent, source, members, fork, password, log, ct);
        if (source.Kind == DatabaseKind.MongoDb) return await MakePreviewMongoAsync(preview, parent, source, members, fork, password, log, ct);

        var (server, login) = await servers.LoginAsync(source.Server, ct);
        if (login is null)
            throw new InvalidOperationException($"The preview's own database couldn't be made: Gitberth can't use {source.Server}{(server?.Problem is { } p ? $" ({p.TrimEnd('.')})" : "")}.");
        var variables = Audit.AuditText.Join(members.Select(m => m.Variable).ToList());
        // Production's data is read as its own role, never as the server's superuser: a database Gitberth keeps for the app
        // itself as its role, or one named by a URL as the URL's own role, whose password must sign in to it and which may
        // read it. Anyone who can set the app's variables (a repo's GitHub variables) could otherwise have another app's
        // database copied into a preview that runs their code. Never into a fork's preview that gets no secrets.
        var copy = parent.PreviewDatabases == PreviewDatabaseMode.CopyOfProduction;
        string? notCopied = copy && fork ? "the pull request comes from a fork, and its preview gets none of the app's secrets (its Previews settings)" : null;
        copy &= !fork;
        (string Role, string Password) reader = ("", "");
        if (copy && members.FirstOrDefault(m => m.Own is not null)?.Own is { } own) reader = (own.Role ?? own.Name, protector.TryUnprotect(own.ProtectedPassword));
        else if (copy)
        {
            foreach (var m in members)
                if ((notCopied = await _admin.CopyRefusalAsync(login, m.Url!, source.Production, ct)) is null)
                {
                    reader = (m.Url!.User!, m.Url.Password!);
                    break;
                }
            copy = notCopied is null;
        }
        var row = new ManagedDatabase
        {
            AppId = preview.Id, Kind = DatabaseKind.Postgres, Server = source.Server, ProtectedPassword = protector.Protect(password), Variable = source.Variable,
        };
        await _createGate.WaitAsync(ct);
        try
        {
            row.Name = row.Role = DatabaseNames.ForPreview(source.Production, preview.Slug, parent.Slug, await TakenOnAsync(login, ct));
            log.Step(copy
                ? $"Making the preview's own database {row.Name} on {source.Server}, a copy of production's {source.Production}, for {variables}"
                : $"Making the preview's own database {row.Name} on {source.Server}, empty, for {variables}");
            if (notCopied is not null) log.Line($"Not a copy of production's {source.Production}: {notCopied}. The preview's database starts empty.");
            // Made in one go (never cut off halfway), then kept at once, marked while its copy isn't finished, or as empty.
            if (await _admin.CreateAsync(login, row.Name, row.Role, password, CancellationToken.None) is { } error)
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
                result = await _admin.CopyAsync(login, (source.Production, reader.Role, reader.Password), (row.Name, row.Role!, password), ct);
            }
            catch (Exception)
            {
                // Cancelled (the preview is going, Gitberth is stopping) or broken: half a copy is no copy. docker exec's own
                // end doesn't stop the copy inside the container; dropping the database (WITH FORCE) does.
                await TakeBackAsync(login, row);
                throw;
            }
            if (!result.Ok)
            {
                await TakeBackAsync(login, row);
                throw new InvalidOperationException($"Production's data couldn't be copied into the preview's database: {result.Error}");
            }
            await CopiedAsync(row);
            warnings = result.Warnings;
            foreach (var warning in warnings) log.Line("warning: " + warning);
            log.Line(warnings.Count == 0 ? $"Copied production's data into {row.Name}." : $"Copied production's data into {row.Name}, with the errors above left out.");
        }
        Audited("preview.database.created", parent,
            $"Made the preview {preview.Name}'s own database {row.Name} on {row.Server} for {variables}, {(copy ? $"a copy of production's {source.Production}" : "empty")}.",
            row, Audit.AuditOutcome.Succeeded,
            [
                new("Variable", null, variables),
                new("Data", null, copy ? (warnings.Count == 0 ? "copied from production" : "copied from production, some objects left out")
                    : fork && notCopied is not null ? "empty: a fork's preview gets none of production's"
                    : notCopied is null ? "empty" : "empty: production's may not be copied"),
            ],
            target: preview.Name);
        return row;
    }

    // A preview's own Redis: kept as soon as Docker has made it; one that doesn't answer, or whose deploy is cancelled
    // meanwhile, is removed again with its volume and forgotten.
    private async Task<ManagedDatabase> MakePreviewRedisAsync(AppDefinition preview, AppDefinition parent, Source source, string password, IDatabaseLog log, CancellationToken ct)
    {
        var alias = await RedisAliasAsync(preview.Slug, ct);
        var container = DatabaseNames.RedisContainer(preview.ContainerName);
        var volume = DatabaseNames.RedisVolume(preview.ContainerName);
        var row = new ManagedDatabase
        {
            AppId = preview.Id, Kind = DatabaseKind.Redis, Server = container, Name = alias, ProtectedPassword = protector.Protect(password), Variable = source.Variable,
        };
        log.Step($"Starting the preview's own Redis, {alias}, for {source.Variable}");
        string? error;
        try
        {
            error = await StartRedisAsync(container, volume, alias, preview.Slug, password, ct, started: () => KeepAsync(row));
        }
        catch (Exception)
        {
            await ForgetPreviewRedisAsync(row, volume);
            throw;
        }
        if (error is not null)
        {
            await ForgetPreviewRedisAsync(row, volume);
            throw new InvalidOperationException($"The preview's own Redis couldn't be started: {error}");
        }
        Audited("preview.database.created", parent, $"Started the preview {preview.Name}'s own Redis, {row.Name}, for {row.Variable}.", row, Audit.AuditOutcome.Succeeded,
            [new("Variable", null, row.Variable), new("Data", null, "empty")], target: preview.Name);
        return row;
    }

    // A preview's Redis that didn't come to be: once Docker had made it (its row is kept then), its row and its new volume go
    // too; the container StartRedisAsync removed itself.
    private async Task ForgetPreviewRedisAsync(ManagedDatabase row, string volume)
    {
        if (row.Id == 0) return;
        await UnkeepAsync(row);
        await _docker.RemoveVolumeAsync(volume, CancellationToken.None);
    }

    // A preview's database whose copy didn't finish: dropped, then forgotten. One that can't be dropped now stays kept and
    // marked, so its next deploy tries again and the preview's removal drops it.
    private async Task TakeBackAsync(ServerLogin login, ManagedDatabase row)
    {
        if (await _admin.DropAsync(login, row.Name, row.Role, CancellationToken.None) is { } error)
        {
            logger.LogWarning("Couldn't take back the preview's database {Database}: {Error}", row.Name, error);
            return;
        }
        await UnkeepAsync(row);
    }

    // Saved at once, whatever happens to the request or deploy that made it from here; with copying, marked until its copy
    // of production's data is finished (CopiedAsync), in the same transaction; with empty, marked as made empty (a fork's
    // preview keeps only such a one: TakeBackCopiesAsync); with options, its connection options (OptionsKey) with it.
    private async Task KeepAsync(ManagedDatabase row, bool copying = false, bool empty = false, string? options = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        db.ManagedDatabases.Add(row);
        await db.SaveChangesAsync(CancellationToken.None);
        if (copying || empty)
            db.Settings.Add(new Setting { Key = copying ? CopyingKey(row.Id) : EmptyKey(row.Id), Value = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) });
        if (options is not null) db.Settings.Add(new Setting { Key = OptionsKey(row.Id), Value = options });
        if (copying || empty || options is not null) await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }

    private async Task CopiedAsync(ManagedDatabase row)
    {
        var mark = CopyingKey(row.Id);
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await db.Settings.Where(s => s.Key == mark).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
    }

    // A row that didn't come to be (or is gone), and its marks.
    private async Task UnkeepAsync(ManagedDatabase row)
    {
        if (row.Id == 0) return;
        string[] marks = [CopyingKey(row.Id), EmptyKey(row.Id), AddressKey(row.Id), OptionsKey(row.Id), NeonStandIn.MarkKey(row.Id)];
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await db.ManagedDatabases.Where(d => d.Id == row.Id).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
        await db.Settings.Where(s => marks.Contains(s.Key)).ExecuteDeleteAsync(CancellationToken.None).InPlainWords();
    }

    /// <summary>The setting that marks a preview's database whose copy of production's data hasn't finished.</summary>
    internal static string CopyingKey(int databaseId) => "databases.copying." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The setting that marks a preview's database Gitberth made empty: it never held production's data.</summary>
    internal static string EmptyKey(int databaseId) => "databases.empty." + databaseId.ToString(CultureInfo.InvariantCulture);

    // ---- Shared ----

    private async Task<AppDefinition?> AppAsync(string key, CancellationToken ct)
    {
        var slug = key.StartsWith("gb-", StringComparison.Ordinal) ? key["gb-".Length..] : null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var row = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Container == key || (a.Container == null && slug != null && a.Slug == slug), ct);
            if (row is not null) return row;
        }
        if (catalog is null) return null;
        try
        {
            return await catalog.AdoptAsync(key, ct);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void Audited(string action, AppDefinition app, string summary, ManagedDatabase? row, Audit.AuditOutcome outcome, IReadOnlyList<Audit.AuditChange> changes,
        string? target = null) =>
        audit?.Record(new Audit.AuditEntry(action, summary)
        {
            Outcome = outcome, AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Target = target ?? (row is null ? "Databases" : row.Kind is DatabaseKind.Redis or DatabaseKind.Storage ? row.Name : $"{row.Name} on {row.Server}"),
            Changes = changes,
        });
}
