using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.MoveIn.Files;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Railway's projects, read through its GraphQL API (backboard.railway.com/graphql/v2) with an account or workspace token
/// the owner pastes. A project's production environment comes over, read whole through the environment's config: each
/// service one app (a web app with its domains, a private one the others reach by its private name, a worker, a cron job as
/// a scheduled command), from its GitHub repo, branch and root directory or the image it ran, with its build, start and
/// pre-deploy commands (the release command), health check path, watch paths, resource limits and volumes (made empty),
/// and its custom domains. Its variables come with their values as Railway resolves them; a reference to a database
/// (${{Postgres.DATABASE_URL}}, ${{Postgres.PGHOST}}) points at that database and the part it holds, one to another
/// service's private name (api.railway.internal) at that app; a sealed one is a box to type it in. The project's shared
/// variables become Gitberth's shared variables, for the services that reference them. Its Postgres is copied through its
/// public address when Public Access is on (else a step says to turn it on), and so is a MySQL or a MongoDB; its Redis
/// is a new, empty one. No file in the repo is read: Railway stops reading railway.json and railway.toml on
/// 1 January 2027, and the environment's config has everything. Other environments, replicas and regions, TCP proxies and
/// storage buckets are notes.
/// </summary>
public sealed class RailwaySource(HttpClient http) : IMoveSource
{
    /// <summary>Railway's API host: the typed client's base address (its GraphQL API is at <see cref="GraphPath"/>).</summary>
    public const string ApiBase = "https://backboard.railway.com/";

    /// <summary>Railway's public GraphQL API, from <see cref="ApiBase"/>.</summary>
    internal const string GraphPath = "graphql/v2";

    /// <summary>The projects one page asks for.</summary>
    internal const int PageSize = 50;

    /// <summary>The services whose variables one request asks for.</summary>
    internal const int VariablesBatch = 20;

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    internal HostApi Api { get; } = new(http, "Railway");

    public HostKind Host => HostKind.Railway;
    public string Name => "Railway";
    public string? TokenPage => "https://railway.com/account/tokens";
    public string TokenHelp =>
        "An account token (its workspace left as No workspace, to reach every workspace) or a workspace token, made on this page. " +
        "Railway's tokens have full access (there are no read-only ones): Gitberth only reads with it, uses it once and forgets it.";

    private const string Gone = "The project is gone from Railway: it was deleted, or the token can't see it any more.";
    private const string GoneEnvironment = "The project's production environment is gone from Railway: it was deleted, or the token can't see it any more.";

    // ---- the queries ----

    internal const string WorkspacesQuery = "query Workspaces { apiToken { workspaces { id name } } }";

    internal const string MeQuery = "query Me { me { workspaces { id name } } }";

    internal static readonly string ProjectsQuery = $$"""
        query Projects($workspaceId: String, $after: String) {
          projects(workspaceId: $workspaceId, first: {{PageSize}}, after: $after) {
            edges { node { id name updatedAt
              services(first: 100) { edges { node { id name } } }
              environments(first: 100) { edges { node { id name isEphemeral
                serviceInstances(first: 100) { edges { node { serviceId source { repo image } } } } } } } } }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    internal const string ProjectQuery = """
        query Project($id: String!) {
          project(id: $id) {
            id name workspaceId baseEnvironmentId updatedAt
            services(first: 100) { edges { node { id name } } }
            environments(first: 100) { edges { node { id name isEphemeral } } }
            volumes(first: 100) { edges { node { id name } } }
          }
        }
        """;

    internal const string EnvironmentQuery = """
        query Environment($id: String!, $projectId: String) {
          environment(id: $id, projectId: $projectId) { id name config(decryptVariables: true) }
        }
        """;

    /// <summary>
    /// Several services' variables in one request ($s0, $s1… their IDs): each as Railway resolves them (s0) and as written,
    /// with their ${{…}} references (r0); with <paramref name="shared"/>, the shared variables both ways too.
    /// </summary>
    internal static string VariablesQuery(int services, bool shared)
    {
        var q = new StringBuilder("query Variables($projectId: String!, $environmentId: String!");
        for (var i = 0; i < services; i++) q.Append($", $s{i}: String!");
        q.Append(") {");
        if (shared)
            q.Append(" shared: variables(projectId: $projectId, environmentId: $environmentId)")
             .Append(" sharedRaw: variables(projectId: $projectId, environmentId: $environmentId, unrendered: true)");
        for (var i = 0; i < services; i++)
            q.Append($" s{i}: variables(projectId: $projectId, environmentId: $environmentId, serviceId: $s{i})")
             .Append($" r{i}: variables(projectId: $projectId, environmentId: $environmentId, serviceId: $s{i}, unrendered: true)");
        return q.Append(" }").ToString();
    }

    // ---- workspaces and projects ----

    /// <summary>The workspaces the token reaches; none when it's one (a workspace token always is): nothing to pick.</summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var workspaces = await WorkspacesAsync(access, ct);
        return workspaces.Count <= 1 ? [] : workspaces;
    }

    // What apiToken says the token reaches (any token), else me's workspaces (an account token's), should that be refused.
    private async Task<List<HostTeam>> WorkspacesAsync(HostAccess access, CancellationToken ct)
    {
        IEnumerable<JsonElement> found;
        try
        {
            found = (await QueryAsync(WorkspacesQuery, null, access, null, ct)).Data.Child("apiToken")?.Items("workspaces") ?? [];
        }
        catch (HostRefusedException e) when (!e.TokenProblem)
        {
            found = (await QueryAsync(MeQuery, null, access, null, ct)).Data.Child("me")?.Items("workspaces") ?? [];
        }
        var teams = new List<HostTeam>();
        foreach (var w in found)
            if (w.Text("id") is { Length: > 0 } id && teams.All(t => t.Id != id)) teams.Add(new HostTeam(id, w.Text("name") is { Length: > 0 } name ? name : id));
        return teams;
    }

    /// <summary>Every project in the workspace picked (or in each one the token reaches, when none is), by name.</summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        List<string?> workspaces = access.Team is { Length: > 0 } team ? [team] : [.. (await WorkspacesAsync(access, ct)).Select(w => (string?)w.Id)];
        if (workspaces.Count == 0) workspaces.Add(null);
        var rows = new List<RemoteProject>();
        foreach (var workspace in workspaces)
        {
            string? after = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var projects = (await QueryAsync(ProjectsQuery, new JsonObject { ["workspaceId"] = workspace, ["after"] = after }, access, null, ct)).Data.Child("projects");
                foreach (var p in Nodes(projects))
                    if (p.Text("id") is { Length: > 0 } id && rows.All(r => r.Id != id)) rows.Add(Row(p));
                var info = projects?.Child("pageInfo");
                if (info?.Flag("hasNextPage") != true || info?.Text("endCursor") is not { Length: > 0 } next || next == after) break;
                after = next;
            }
        }
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A project as the pick list shows it: its name, the repo its production services are built from, its services' names.</summary>
    internal static RemoteProject Row(JsonElement p)
    {
        var id = p.Text("id")!;
        var production = Production(Nodes(p.Child("environments")), null);
        var repo = production is { } env
            ? Nodes(env.Child("serviceInstances")).Select(i => RepoUrl(i.Child("source")?.Text("repo"))).FirstOrDefault(r => r is not null)
            : null;
        var names = Nodes(p.Child("services")).Select(s => s.Text("name")).OfType<string>().Where(n => n.Length > 0).ToList();
        return new RemoteProject(id, p.Text("name") ?? id, repo, Detail(names), p.Time("updatedAt"));
    }

    /// <summary>What the pick list shows a project runs: its services' names ("web, api and Postgres"), or how many when there are more than four.</summary>
    internal static string? Detail(IReadOnlyList<string> names) =>
        names.Count == 0 ? null : names.Count <= 4 ? RenderFiles.Words(names) : $"{names.Count} services";

    /// <summary>The environment that comes over: production (by its name), else the project's base one, else its first lasting one; null for none.</summary>
    internal static JsonElement? Production(IReadOnlyList<JsonElement> environments, string? baseId)
    {
        var lasting = environments.Where(e => e.Flag("isEphemeral") != true && e.Text("id") is { Length: > 0 }).ToList();
        if (lasting.FirstOrDefault(e => string.Equals(e.Text("name"), "production", StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } named)
            return named;
        if (baseId is { Length: > 0 } && lasting.FirstOrDefault(e => e.Text("id") == baseId) is { ValueKind: JsonValueKind.Object } first)
            return first;
        return lasting.Count > 0 ? lasting[0] : null;
    }

    /// <summary>A service's repo as Railway names it (owner/repo: always GitHub's) as a plain https URL; null for none.</summary>
    internal static string? RepoUrl(string? repo)
    {
        var r = (repo ?? "").Trim();
        if (r.Length == 0) return null;
        if (r.Contains("://", StringComparison.Ordinal)) return RenderFiles.Repo(r);
        var parts = r.Trim('/').RemoveSuffix(".git").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? $"https://github.com/{parts[0]}/{parts[1]}" : null;
    }

    // ---- one project: its production environment, read whole ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var p = (await QueryAsync(ProjectQuery, new JsonObject { ["id"] = projectId }, access, Gone, ct)).Data.Child("project")
            ?? throw new HostRefusedException(Gone);
        var id = p.Text("id") ?? projectId;
        var project = new MoveProject { Host = HostKind.Railway, Id = id, Name = p.Text("name") ?? id };
        var environments = Nodes(p.Child("environments"));
        if (Production(environments, p.Text("baseEnvironmentId")) is not { } env)
        {
            project.Notes.Add(Info("The project has no environment on Railway: there's nothing in it to bring."));
            return project;
        }
        var envId = env.Text("id")!;
        var envName = env.Text("name") ?? "production";
        EnvironmentNotes(environments, envId, envName, project.Notes);

        var environment = (await QueryAsync(EnvironmentQuery, new JsonObject { ["id"] = envId, ["projectId"] = id }, access, GoneEnvironment, ct)).Data.Child("environment")
            ?? throw new HostRefusedException(GoneEnvironment);
        var config = ConfigOf(environment);
        var serviceIds = Entries(config.Child("services")).Where(s => s.Value.ValueKind == JsonValueKind.Object && s.Value.Flag("isDeleted") != true).Select(s => s.Name).ToList();
        var (shared, variables) = await VariablesAsync(id, envId, serviceIds, access, ct);
        Fill(project, envName, config, NamesOf(p.Child("services")), NamesOf(p.Child("volumes")), shared, variables);
        return project;
    }

    /// <summary>The environment's config (Railway's EnvironmentConfig, JSON; written out as text by an older API).</summary>
    internal static JsonElement ConfigOf(JsonElement environment)
    {
        if (environment.TryGetProperty("config", out var config))
        {
            if (config.ValueKind == JsonValueKind.Object) return config;
            if (config.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var doc = JsonDocument.Parse(config.GetString()!);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // Not JSON: as if it weren't there.
                }
            }
        }
        throw new HostRefusedException("Railway didn't give the environment's settings: try again in a minute.");
    }

    // A connection's nodes by ID: their names.
    private static Dictionary<string, string> NamesOf(JsonElement? connection)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in Nodes(connection))
            if (n.Text("id") is { Length: > 0 } id) names.TryAdd(id, n.Text("name") is { Length: > 0 } name ? name : id);
        return names;
    }

    private static void EnvironmentNotes(IReadOnlyList<JsonElement> environments, string id, string name, List<MoveNote> notes)
    {
        var others = environments.Where(e => e.Text("id") != id && e.Flag("isEphemeral") != true)
            .Select(e => e.Text("name") ?? e.Text("id") ?? "").Where(n => n.Length > 0).ToList();
        if (others.Count > 0)
            notes.Add(Info($"Railway's {RenderFiles.Words(others)} {(others.Count == 1 ? "environment doesn't" : "environments don't")} come over: only {name}'s services, " +
                $"variables and domains do. A preview of a branch here can take {(others.Count == 1 ? "its" : "their")} place."));
        if (environments.Any(e => e.Flag("isEphemeral") == true))
            notes.Add(Info("Railway made an environment for each pull request: the apps' previews here can take their place."));
    }

    // ---- variables ----

    /// <summary>A service's variables (or the shared ones): as Railway resolves them, and as written, with their ${{…}} references.</summary>
    internal sealed record Variables(IReadOnlyDictionary<string, string> Rendered, IReadOnlyDictionary<string, string> Raw, bool Read = true)
    {
        /// <summary>None: Railway didn't give them.</summary>
        public static Variables None { get; } = new(new Dictionary<string, string>(), new Dictionary<string, string>(), Read: false);
    }

    // Every service's variables and the shared ones, VariablesBatch services to a request.
    private async Task<(Variables Shared, Dictionary<string, Variables> Services)> VariablesAsync(string projectId, string environmentId, IReadOnlyList<string> serviceIds,
        HostAccess access, CancellationToken ct)
    {
        var shared = Variables.None;
        var services = new Dictionary<string, Variables>(StringComparer.Ordinal);
        var first = true;
        foreach (var chunk in serviceIds.Chunk(VariablesBatch).DefaultIfEmpty([]))
        {
            var vars = new JsonObject { ["projectId"] = projectId, ["environmentId"] = environmentId };
            for (var i = 0; i < chunk.Length; i++) vars[$"s{i}"] = chunk[i];
            var data = (await QueryAsync(VariablesQuery(chunk.Length, first), vars, access, Gone, ct, partial: true)).Data;
            if (first) shared = new Variables(Map(data, "shared"), Map(data, "sharedRaw"), IsMap(data, "shared"));
            for (var i = 0; i < chunk.Length; i++) services[chunk[i]] = new Variables(Map(data, $"s{i}"), Map(data, $"r{i}"), IsMap(data, $"s{i}"));
            first = false;
        }
        return (shared, services);
    }

    private static bool IsMap(JsonElement data, string field) => data.TryGetProperty(field, out var m) && m.ValueKind == JsonValueKind.Object;

    // A variables answer (Railway's EnvironmentVariables: names to values) as a map; empty when it's missing.
    private static Dictionary<string, string> Map(JsonElement data, string field)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data.TryGetProperty(field, out var m) && m.ValueKind == JsonValueKind.Object)
            foreach (var p in m.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) map[p.Name] = p.Value.GetString()!;
        return map;
    }

    /// <summary>One ${{…}} reference in a variable's value: to a service's variable (Postgres.DATABASE_URL), a shared one (shared.KEY), or the service's own or Railway's (no target).</summary>
    internal sealed record Reference(string? Target, string Name);

    /// <summary>The references in a value as written, in order: ${{Postgres.DATABASE_URL}}, ${{ shared.KEY }}, ${{PORT}}.</summary>
    internal static List<Reference> References(string? raw)
    {
        var refs = new List<Reference>();
        var text = raw ?? "";
        var at = 0;
        while ((at = text.IndexOf("${{", at, StringComparison.Ordinal)) >= 0)
        {
            var end = text.IndexOf("}}", at + 3, StringComparison.Ordinal);
            if (end < 0) break;
            var inner = text[(at + 3)..end].Trim();
            // A service's name may hold a dot; a variable's never does.
            var dot = inner.LastIndexOf('.');
            if (inner.Length > 0) refs.Add(dot < 0 ? new Reference(null, inner) : new Reference(inner[..dot].Trim(), inner[(dot + 1)..].Trim()));
            at = end + 2;
        }
        return refs;
    }

    /// <summary>Whether the value is one reference and nothing else (${{Postgres.PGHOST}}), not one with text around it.</summary>
    internal static bool IsOnlyReference(string? raw)
    {
        var t = (raw ?? "").Trim();
        return t.StartsWith("${{", StringComparison.Ordinal) && t.EndsWith("}}", StringComparison.Ordinal) && t.IndexOf("${{", 3, StringComparison.Ordinal) < 0
            && t.IndexOf("}}", StringComparison.Ordinal) == t.Length - 2;
    }

    /// <summary>
    /// The part of a database's address a variable Railway's database templates set holds: the whole URL (DATABASE_URL,
    /// DATABASE_PUBLIC_URL, REDIS_URL, MYSQL_URL, MONGO_URL…), its host (PGHOST, REDISHOST…, RAILWAY_PRIVATE_DOMAIN), port,
    /// user, password or database. Null for any other name.
    /// </summary>
    internal static DatastorePart? PartOf(string variable) => variable switch
    {
        "DATABASE_URL" or "DATABASE_PUBLIC_URL" or "DATABASE_PRIVATE_URL" or "READONLY_DATABASE_URL" or "READONLY_DATABASE_PUBLIC_URL"
            or "REDIS_URL" or "REDIS_PUBLIC_URL" or "REDIS_PRIVATE_URL" or "MYSQL_URL" or "MYSQL_PUBLIC_URL" or "MYSQL_PRIVATE_URL"
            or "MONGO_URL" or "MONGO_PUBLIC_URL" or "MONGO_PRIVATE_URL" => DatastorePart.Url,
        "PGHOST" or "REDISHOST" or "MYSQLHOST" or "MONGOHOST" or "RAILWAY_PRIVATE_DOMAIN" or "RAILWAY_TCP_PROXY_DOMAIN" => DatastorePart.Host,
        "PGPORT" or "REDISPORT" or "MYSQLPORT" or "MONGOPORT" or "RAILWAY_TCP_PROXY_PORT" => DatastorePart.Port,
        "PGUSER" or "POSTGRES_USER" or "REDISUSER" or "MYSQLUSER" or "MONGOUSER" or "MONGO_INITDB_ROOT_USERNAME" => DatastorePart.User,
        "PGPASSWORD" or "POSTGRES_PASSWORD" or "REDISPASSWORD" or "REDIS_PASSWORD" or "MYSQLPASSWORD" or "MYSQL_ROOT_PASSWORD" or "MONGOPASSWORD"
            or "MONGO_INITDB_ROOT_PASSWORD" => DatastorePart.Password,
        "PGDATABASE" or "POSTGRES_DB" or "MYSQLDATABASE" or "MYSQL_DATABASE" => DatastorePart.Database,
        _ => MoveVariables.PostgresPart(variable),
    };

    // ---- the environment's services ----

    /// <summary>One service of the environment as Railway has it: its config, its variables, and the database it is, when it's one.</summary>
    internal sealed class ServiceRead(string id, string name, JsonElement config, Variables vars, DatastoreKind? store)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public JsonElement Config { get; } = config;
        public Variables Vars { get; } = vars;
        public DatastoreKind? Store { get; } = store;

        /// <summary>Its names on Railway's private network (api.railway.internal), lower case.</summary>
        public List<string> PrivateHosts { get; } = [];

        /// <summary>
        /// The variables written for it, in the config's order, then any only the API lists as written. Railway's own
        /// (RAILWAY_…, and the PORT it sets) aren't among them, unless nothing says which are written: then every one but RAILWAY_….
        /// </summary>
        public List<string> UserKeys()
        {
            var keys = new List<string>();
            foreach (var (key, _) in Entries(Config.Child("variables"))) if (!keys.Contains(key)) keys.Add(key);
            foreach (var key in Vars.Raw.Keys) if (!keys.Contains(key)) keys.Add(key);
            if (keys.Count == 0)
                foreach (var key in Vars.Rendered.Keys) if (!IsRailways(key)) keys.Add(key);
            return keys;
        }

        /// <summary>The variable's setting in the config ({value, isSealed…}); null when there's none.</summary>
        public JsonElement? Setting(string key) => Config.Child("variables")?.Child(key);
    }

    private static bool IsRailways(string key) => key.StartsWith("RAILWAY_", StringComparison.Ordinal);

    /// <summary>
    /// The project's services from its environment's config: the database ones become its datastores, the others its apps,
    /// with their variables, domains, volumes and notes; its shared variables, for the apps that reference them.
    /// </summary>
    internal static void Fill(MoveProject project, string environment, JsonElement config, IReadOnlyDictionary<string, string> names,
        IReadOnlyDictionary<string, string> volumeNames, Variables shared, IReadOnlyDictionary<string, Variables> variables)
    {
        var reads = new List<ServiceRead>();
        foreach (var (id, c) in Entries(config.Child("services")))
        {
            if (c.ValueKind != JsonValueKind.Object || c.Flag("isDeleted") == true) continue;
            reads.Add(new ServiceRead(id, names.TryGetValue(id, out var name) ? name : id, c, variables.TryGetValue(id, out var v) ? v : Variables.None, StoreKind(c)));
        }
        foreach (var (id, name) in names)
            if (reads.All(r => r.Id != id)) project.Notes.Add(Info($"{name} isn't in Railway's {environment} environment: it doesn't come over."));
        foreach (var r in reads) r.PrivateHosts.AddRange(PrivateHostsOf(r));

        var stores = reads.Where(r => r.Store is not null).Select(r => Store(r, project.Notes)).ToList();
        var apps = reads.Where(r => r.Store is null).ToList();
        var mapping = new Mapping(stores, apps, shared);

        // Every app's variables first, and the shared ones they take: whether another app reaches one by its private name
        // decides whether it's private or a worker.
        var read = apps.ToDictionary(a => a.Id, a => mapping.VariablesOf(a));
        project.Shared.AddRange(mapping.SharedVariables(config, project.Notes));
        var reached = read.SelectMany(kv => kv.Value.Variables.Where(v => v.PointsAt != kv.Key).Select(v => v.PointsAt))
            .Concat(project.Shared.Where(v => v.UsedBy.Any(user => user != v.PointsAt)).Select(v => v.PointsAt))
            .OfType<string>().Where(read.ContainsKey).ToHashSet(StringComparer.Ordinal);
        foreach (var app in apps)
        {
            var (vars, notes) = read[app.Id];
            project.Services.Add(Service(app, RoleOf(app.Config, reached.Contains(app.Id)), vars, volumeNames, config, notes));
        }
        project.Datastores.AddRange(stores.Select(s => s.Store));

        var own = apps.SelectMany(a => a.Vars.Rendered.Keys.Where(IsRailways).Except(a.UserKeys())).Distinct().Order(StringComparer.Ordinal).ToList();
        if (own.Count > 0)
            project.Notes.Add(Info($"Railway's own variables ({string.Join(", ", own.Take(4))}{(own.Count > 4 ? "…" : "")}) don't come over: Gitberth doesn't set them. " +
                "If an app reads one, add it here with the value it should have now."));
        foreach (var store in stores.Where(s => s.Moves && s.Store.UsedBy.Count == 0))
            project.Notes.Add(Info($"No service here names {store.Store.Name} in its variables: it's made here only for an app you give it to."));
        var buckets = Entries(config.Child("buckets")).Count(b => b.Value.ValueKind != JsonValueKind.Object || b.Value.Flag("isDeleted") != true);
        if (buckets > 0)
            project.Notes.Add(Cant($"The project's {(buckets == 1 ? "storage bucket doesn't" : $"{buckets} storage buckets don't")} come over: Gitberth has no buckets. " +
                $"Copy {(buckets == 1 ? "its" : "their")} files to S3-compatible storage the apps reach from here, and give them its address."));
    }

    /// <summary>A database service's kind: its database spec's protocol, else (for a service of an image, not a repo) its image's name; null for an app.</summary>
    internal static DatastoreKind? StoreKind(JsonElement service)
    {
        switch (service.Child("databaseSpec")?.Text("protocol"))
        {
            case "postgres": return DatastoreKind.Postgres;
            case "redis": return DatastoreKind.Redis;
            case "mysql": return DatastoreKind.MySql;
            case "mongo": return DatastoreKind.Mongo;
            case { Length: > 0 }: return DatastoreKind.Other;
        }
        var source = service.Child("source");
        return source?.Text("repo") is { Length: > 0 } ? null : KindOfImage(source?.Text("image"));
    }

    /// <summary>
    /// The database an image runs, by its name (Railway's templates: ghcr.io/railwayapp-templates/postgres-ssl, redis,
    /// mysql, mongo; and postgis, timescaledb, pgvector, valkey, mariadb); null for any other (a web UI for one included).
    /// </summary>
    internal static DatastoreKind? KindOfImage(string? image)
    {
        if (ImageName(image) is not { } name) return null;
        return name switch
        {
            "postgres" or "postgresql" or "postgis" or "pgvector" or "postgres-ssl" or "postgres-ha" => DatastoreKind.Postgres,
            _ when name.StartsWith("timescaledb", StringComparison.Ordinal) => DatastoreKind.Postgres,
            "redis" or "valkey" or "keydb" => DatastoreKind.Redis,
            _ when name.StartsWith("redis-stack", StringComparison.Ordinal) => DatastoreKind.Redis,
            "mysql" or "mysql-server" or "mariadb" => DatastoreKind.MySql,
            "mongo" or "mongodb" or "mongodb-community-server" => DatastoreKind.Mongo,
            _ => null,
        };
    }

    // An image's own name, lower case: ghcr.io/railwayapp-templates/postgres-ssl:17 → postgres-ssl.
    private static string? ImageName(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        var i = image.Trim().ToLowerInvariant();
        var at = i.IndexOf('@');
        if (at >= 0) i = i[..at];
        var slash = i.LastIndexOf('/');
        var colon = i.LastIndexOf(':');
        if (colon > slash) i = i[..colon];
        return i[(slash + 1)..] is { Length: > 0 } name ? name : null;
    }

    /// <summary>The major version an image's tag names (postgres-ssl:17 → 17, postgres:16-alpine → 16, pgvector:pg16 → 16); null for latest or none.</summary>
    internal static string? VersionOf(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        var i = image.Trim();
        var at = i.IndexOf('@');
        if (at >= 0) i = i[..at];
        var colon = i.LastIndexOf(':');
        if (colon <= i.LastIndexOf('/')) return null;
        var tag = i[(colon + 1)..];
        if (tag.StartsWith("pg", StringComparison.OrdinalIgnoreCase)) tag = tag[2..];
        else if (tag.StartsWith('v')) tag = tag[1..];
        var end = 0;
        while (end < tag.Length && char.IsAsciiDigit(tag[end])) end++;
        return end is > 0 and <= 3 ? tag[..end] : null;
    }

    /// <summary>
    /// A service's names on Railway's private network: its private endpoint's (api → api.railway.internal), the
    /// RAILWAY_PRIVATE_DOMAIN Railway gave it; else the one Railway makes from its name.
    /// </summary>
    internal static List<string> PrivateHostsOf(ServiceRead r)
    {
        var hosts = new List<string>();
        void Add(string? value)
        {
            if (MoveVariables.HostIn(value) is { } host && !hosts.Contains(host)) hosts.Add(host);
        }
        if (r.Config.Child("networking")?.Text("privateNetworkEndpoint") is { Length: > 0 } endpoint)
            Add(endpoint.Contains('.') ? endpoint : endpoint + ".railway.internal");
        Add(r.Vars.Rendered.TryGetValue("RAILWAY_PRIVATE_DOMAIN", out var own) ? own : null);
        if (hosts.Count == 0 && Slug(r.Name) is { Length: > 0 } slug) Add(slug + ".railway.internal");
        return hosts;
    }

    // A service's name as Railway's private network spells it: lower case, a dash for anything but a letter or digit.
    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// What a service is: a cron job when it has a schedule, a site when Railway served its files (a Website), a web app
    /// when it has a domain; else a private web app when another service reached it by its private name (or it has a
    /// health check, so it answers HTTP), and a worker when nothing did.
    /// </summary>
    internal static ServiceRole RoleOf(JsonElement service, bool reached)
    {
        var deploy = service.Child("deploy");
        if (deploy?.Text("cronSchedule") is { Length: > 0 }) return ServiceRole.Cron;
        if (StaticDir(service) is not null) return ServiceRole.Static;
        var networking = service.Child("networking");
        if (Entries(networking?.Child("customDomains")).Any() || Entries(networking?.Child("serviceDomains")).Any()) return ServiceRole.Web;
        return reached || deploy?.Text("healthcheckPath") is { Length: > 0 } ? ServiceRole.Private : ServiceRole.Worker;
    }

    // A Website's folder of files (website.static: a folder, or false for a server); null when it runs a server.
    private static string? StaticDir(JsonElement service) =>
        service.Child("website")?.Text("static") is { } dir && !string.IsNullOrWhiteSpace(dir) ? dir.Trim() : null;

    /// <summary>
    /// What an app service becomes, its variables given: its code, its build and start, release command, health check,
    /// watch paths, limits, replicas, volumes, domains, schedule, private names and notes.
    /// </summary>
    internal static MoveService Service(ServiceRead r, ServiceRole role, List<MoveVariable> variables, IReadOnlyDictionary<string, string> volumeNames,
        JsonElement config, List<MoveNote> notes)
    {
        var c = r.Config;
        var source = c.Child("source");
        var build = c.Child("build");
        var deploy = c.Child("deploy");
        var networking = c.Child("networking");
        var folder = VercelSource.Folder(source?.Text("rootDirectory"));

        // Where the code is: a GitHub repo (its branch and root directory), else the image it ran.
        var repo = RepoUrl(source?.Text("repo"));
        var image = repo is null ? Clean(source?.Text("image")) : null;
        var code = repo is not null ? new MoveCode(repo, Branch: Clean(source?.Text("branch")), Folder: folder)
            : image is not null ? new MoveCode(null, Image: image)
            : new MoveCode(null, Folder: folder);
        if (code.NeedsRepo)
            notes.Add(Step("Railway deployed it from the command line (railway up), so it doesn't say which repo it's built from: give the repo here."));
        if (image is not null && deploy?.Child("registryCredentials") is not null)
            notes.Add(Step($"Railway pulled {image} with a registry login: add that registry's login in Settings › Registries so Gitberth can pull it too."));

        // How it's built and started: Railway's settings, then the build variables Railpack and Nixpacks read.
        string? Var(string key) => Clean(variables.FirstOrDefault(v => v.Key == key && !v.Unreadable)?.Value);
        var dockerfile = Clean(build?.Text("dockerfilePath")) ?? Var("RAILWAY_DOCKERFILE_PATH");
        var docker = build?.Text("builder") == "DOCKERFILE" || dockerfile is not null;
        var start = Clean(deploy?.Text("startCommand"));
        var staticDir = StaticDir(c);
        var routing = role == ServiceRole.Static ? FallbackRouting(c.Child("website")?.Text("fallback")) : null;
        var settings = new BuildSettings
        {
            InstallCommand = docker ? null : Var("RAILPACK_INSTALL_CMD") ?? Var("NIXPACKS_INSTALL_CMD"),
            BuildCommand = docker ? null : Clean(build?.Text("buildCommand")) ?? Var("RAILPACK_BUILD_CMD") ?? Var("NIXPACKS_BUILD_CMD"),
            StartCommand = role is ServiceRole.Cron or ServiceRole.Static || docker ? null : start ?? Var("RAILPACK_START_CMD") ?? Var("NIXPACKS_START_CMD"),
            OutputDirectory = staticDir is null ? null : VercelSource.Folder(staticDir),
            DockerfilePath = docker ? RenderFiles.Dockerfile(dockerfile, folder) : null,
            NodeVersion = NetlifyFiles.NodeMajor(Var("NODE_VERSION") ?? Var("RAILPACK_NODE_VERSION") ?? Var("NIXPACKS_NODE_VERSION")),
            Routing = routing,
        }.Normalized();
        if (docker && start is not null && role != ServiceRole.Cron)
            notes.Add(Step($"Railway started it with `{start}` in place of its Dockerfile's CMD: set that as the app's Command in its settings here, as the repo's Dockerfile says how it starts."));
        if (routing is not null)
            notes.Add(Info("Railway served its fallback file for every address that matched no file: that comes over as the app's routing, used while the repo has no vercel.json of its own."));

        var (watch, ignored) = WatchPaths(build?.Texts("watchPatterns") ?? []);
        var regions = Regions(deploy);
        var replicas = regions.Sum(x => x.Replicas);
        if (replicas > 1 || regions.Count > 1)
            notes.Add(Info($"Railway ran {Count((int)Math.Min(replicas, int.MaxValue), "replica")} of it ({RenderFiles.Words(regions.Select(x => $"{x.Replicas} in {x.Region}").ToList())}): here it runs once."));
        ServiceNotes(c, notes);

        var limits = deploy?.Child("limitOverride")?.Child("containers");
        var domains = role is ServiceRole.Web or ServiceRole.Static ? Domains(networking, notes) : [];
        var service = new MoveService
        {
            Key = r.Id,
            Name = r.Name,
            Role = role,
            Code = code,
            Build = settings,
            Port = role is ServiceRole.Web or ServiceRole.Private ? PortOf(networking, variables) : null,
            HealthPath = deploy?.Text("healthcheckType") is null or "HTTP" ? Clean(deploy?.Text("healthcheckPath")) : null,
            ReleaseCommand = PreDeploy(deploy),
            WatchPaths = watch,
            IgnoredPaths = ignored,
            MemoryMb = limits?.Number("memoryBytes") is long bytes and > 0 ? (int)Math.Clamp(bytes / (1024 * 1024), 1, int.MaxValue) : null,
            Cpus = limits is { } l && l.TryGetProperty("cpu", out var cpu) && cpu.ValueKind == JsonValueKind.Number && cpu.GetDouble() > 0 ? cpu.GetDouble() : null,
            Instances = replicas > 0 ? (int)Math.Min(replicas, int.MaxValue) : null,
            Region = regions.OrderByDescending(x => x.Replicas).Select(x => x.Region).FirstOrDefault(),
            Domains = domains,
            Notes = notes,
        };
        service.Variables.AddRange(variables);
        if (role == ServiceRole.Cron)
        {
            var command = start ?? Var("RAILPACK_START_CMD") ?? Var("NIXPACKS_START_CMD");
            service.Schedules.Add(new MoveSchedule(r.Name, deploy!.Value.Text("cronSchedule")!.Trim(), command ?? ""));
            if (command is null)
                notes.Add(Step("Railway ran its start command as it found it on the schedule: give that command here, as a scheduled command runs the command it's given."));
        }
        foreach (var (volumeId, mount) in Entries(c.Child("volumeMounts")))
        {
            if (Clean(mount.Text("mountPath")) is not { } path) continue;
            var mb = mount.Number("sizeMB") ?? config.Child("volumes")?.Child(volumeId)?.Number("sizeMB");
            var gb = mb is > 0 ? (int)Math.Min(int.MaxValue, Math.Ceiling(mb.Value / 1024.0)) : (int?)null;
            var name = volumeNames.TryGetValue(volumeId, out var n) ? n : null;
            notes.Add(Step($"Railway's volume{(name is null ? "" : " " + name)} at {path}{(gb is null ? "" : $" ({gb} GB)")} comes over as an empty volume: its files don't. " +
                "Copy them by hand (from the service on Railway, then into the app's volume here) before the app needs them."));
            service.Volumes.Add(new MoveVolume(path, gb, name));
        }
        // Others reach it on Railway's private network by its private name.
        if (role is not (ServiceRole.Static or ServiceRole.Cron)) service.PrivateHosts.AddRange(r.PrivateHosts);
        return service;
    }

    private static void ServiceNotes(JsonElement c, List<MoveNote> notes)
    {
        var source = c.Child("source");
        var build = c.Child("build");
        var deploy = c.Child("deploy");
        if (source?.Flag("checkSuites") == true)
            notes.Add(Info("Railway waited for the repo's GitHub checks to pass before it deployed a commit: here a push deploys it at once."));
        if (source?.Child("autoUpdates")?.Text("type") is { Length: > 0 } updates && updates != "disabled")
            notes.Add(Info($"Railway updated its image by itself ({updates} updates): here it runs the image given until you change it."));
        if (Clean(c.Text("configFile")) is { } file)
            notes.Add(Info($"Railway read its settings from {file} in the repo: Gitberth doesn't read that file (Railway stops reading it on 1 January 2027 too), so the settings here are the environment's. Check them against it."));
        switch (build?.Text("builder"))
        {
            case "NIXPACKS":
                notes.Add(Info("Railway built it with Nixpacks: here Gitberth works out how to build it (Railpack for what it doesn't know), with the commands above."));
                break;
            case "HEROKU" or "PAKETO":
                notes.Add(Info("Railway built it with Cloud Native Buildpacks: here Gitberth works out how to build it, with the commands above."));
                break;
        }
        if (build?.Child("nixpacksPlan") is not null || Clean(build?.Text("nixpacksConfigPath")) is not null)
            notes.Add(Cant("Its Nixpacks plan (packages and steps Railway added to the build) doesn't come over: Gitberth doesn't use Nixpacks. If the build needs them, give the app a Dockerfile."));
        if (deploy?.Flag("sleepApplication") == true)
            notes.Add(Info("Railway let it sleep when no one used it: here it runs all the time."));
        if (deploy?.Text("healthcheckType") is "TCP" or "EXEC")
            notes.Add(Info($"Railway checked its health {(deploy?.Text("healthcheckType") == "TCP" ? "by connecting to its port" : "by running a command in it")}: give it a health path here if it answers on one."));
        if (c.Child("cdn")?.Flag("enabled") == true)
            notes.Add(Info("Railway cached its responses at its edge: here they come from the app itself. Cloudflare can cache in front of it."));
        var proxies = Entries(c.Child("networking")?.Child("tcpProxies")).Select(e => e.Name).ToList();
        if (proxies.Count > 0)
            notes.Add(Cant($"Railway's TCP proxy to its port {RenderFiles.Words(proxies)} doesn't come over: here an app is reached through its domains and on the LAN."));
    }

    /// <summary>
    /// Railway's watch paths as the app's build filters: its gitignore-style patterns (from the repo's root, as Railway
    /// reads them) are Watch paths, and one written !pattern, which Railway leaves out, an Ignored path.
    /// </summary>
    internal static (string? Watch, string? Ignored) WatchPaths(IReadOnlyList<string> patterns)
    {
        var watch = new List<string>();
        var ignored = new List<string>();
        foreach (var raw in patterns)
        {
            var p = raw.Trim();
            if (p.Length == 0 || p.StartsWith('#')) continue;
            if (p.StartsWith('!'))
            {
                if (p[1..].Trim() is { Length: > 0 } left && !ignored.Contains(left)) ignored.Add(left);
            }
            else if (!watch.Contains(p)) watch.Add(p);
        }
        return (watch.Count == 0 ? null : string.Join('\n', watch), ignored.Count == 0 ? null : string.Join('\n', ignored));
    }

    // The regions Railway ran it in, with the replicas in each (multiRegionConfig).
    private static List<(string Region, long Replicas)> Regions(JsonElement? deploy) =>
        Entries(deploy?.Child("multiRegionConfig"))
            .Select(e => (Region: e.Name, Replicas: e.Value.ValueKind == JsonValueKind.Object ? e.Value.Number("numReplicas") ?? 1 : 1))
            .Where(x => x.Replicas > 0).ToList();

    /// <summary>The pre-deploy command (one, or several run in turn) as the release command; null for none.</summary>
    internal static string? PreDeploy(JsonElement? deploy)
    {
        var commands = (deploy?.Texts("preDeployCommand") ?? []).Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
        return commands.Count == 0 ? null : string.Join(" && ", commands);
    }

    /// <summary>The port Railway sent a domain's traffic to (its target port), else the PORT the service set itself; null: Gitberth's.</summary>
    internal static int? PortOf(JsonElement? networking, IReadOnlyList<MoveVariable> variables)
    {
        foreach (var kind in new[] { "customDomains", "serviceDomains" })
            foreach (var (_, d) in Entries(networking?.Child(kind)))
                if (d.Number("port") is { } port and > 0 and < 65536) return (int)port;
        return int.TryParse(variables.FirstOrDefault(v => v.Key == "PORT" && !v.Unreadable)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p)
            && p is > 0 and < 65536 ? p : null;
    }

    /// <summary>A Website's fallback file (index.html for a single-page app) as routing, in vercel.json's own words: a rewrite of every address, after the files.</summary>
    internal static string? FallbackRouting(string? fallback)
    {
        if (VercelSource.Folder(fallback) is not { } file) return null;
        return new JsonObject { ["rewrites"] = new JsonArray(new JsonObject { ["source"] = "/(.*)", ["destination"] = "/" + file }) }.ToJsonString();
    }

    /// <summary>
    /// A service's custom domains (the first that isn't a www name is the main one); its *.up.railway.app addresses stay
    /// Railway's, and a wildcard doesn't come over, as a domain here is one name.
    /// </summary>
    internal static List<MoveDomain> Domains(JsonElement? networking, List<MoveNote> notes)
    {
        foreach (var (name, _) in Entries(networking?.Child("serviceDomains")))
            if (HostOf(name) is { } own) notes.Add(Info($"{own} is Railway's own address: it stays there."));
        var custom = new List<string>();
        foreach (var (name, _) in Entries(networking?.Child("customDomains")))
        {
            if (HostOf(name) is not { } host || custom.Contains(host)) continue;
            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{host} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            custom.Add(host);
        }
        var main = custom.FirstOrDefault(h => !h.StartsWith("www.", StringComparison.Ordinal)) ?? custom.FirstOrDefault();
        return custom.Select(h => new MoveDomain { Hostname = h, Main = h == main }).ToList();
    }

    // A host name as written (a domain, a URL): lower case, no scheme, no path, no final dot.
    private static string? HostOf(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        var scheme = t.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) t = t[(scheme + 3)..];
        var slash = t.IndexOf('/');
        if (slash >= 0) t = t[..slash];
        t = t.TrimEnd('.');
        return t.Length == 0 ? null : t;
    }

    // ---- databases ----

    /// <summary>A database service as it comes over: its datastore, the names it's reached by, and its public address when Public Access is on.</summary>
    internal sealed record RailwayStore(MoveDatastore Store, ServiceRead Read, IReadOnlyList<string> Hosts, string? PublicUrl, string? ProxyHost, string? ProxyPort)
    {
        /// <summary>Gitberth makes one of its kind (Postgres, Redis); any other stays on Railway.</summary>
        public bool Moves => Store.Kind is DatastoreKind.Postgres or DatastoreKind.Redis;

        /// <summary>The public counterpart of a part of its private address (its TCP proxy's), for a database that stays on Railway; null when there's none.</summary>
        public string? Public(DatastorePart? part) => part switch
        {
            DatastorePart.Url => PublicUrl,
            DatastorePart.Host => ProxyHost,
            DatastorePart.Port => ProxyPort,
            _ => null,
        };
    }

    /// <summary>
    /// A database service as a datastore: a Postgres copied through its public address (DATABASE_PUBLIC_URL) when Public
    /// Access is on, else kept with a step to turn it on (a MySQL and a MongoDB too, through theirs); a Redis a new, empty one;
    /// another kind kept on Railway (with a step when the apps reached it only on Railway's private network).
    /// </summary>
    internal static RailwayStore Store(ServiceRead r, List<MoveNote> notes)
    {
        var kind = r.Store ?? DatastoreKind.Other;
        var c = r.Config;
        var image = c.Child("source")?.Text("image");
        var rendered = r.Vars.Rendered;
        var proxied = Entries(c.Child("networking")?.Child("tcpProxies")).Any();
        string? Rendered(string? key) => proxied && key is not null && rendered.TryGetValue(key, out var value) && value.Trim().Length > 0 ? value.Trim() : null;
        var publicUrl = Rendered(PublicUrlName(kind)) is { } u && Reachable(u) ? u : null;
        var proxyHost = Rendered("RAILWAY_TCP_PROXY_DOMAIN");
        var proxyPort = Rendered("RAILWAY_TCP_PROXY_PORT");
        var label = Label(kind, c.Child("databaseSpec")?.Text("protocol"));

        string? url = null;
        string? unreachable = null;
        var choice = DataChoice.Copy;
        switch (kind)
        {
            case DatastoreKind.Postgres when publicUrl is not null:
                url = SslMode(publicUrl, image);
                break;
            case DatastoreKind.Postgres:
                unreachable = $"{r.Name} has Public Access off on Railway, so Gitberth can't reach it to copy the data (and the apps here couldn't reach it either).";
                choice = DataChoice.Keep;
                notes.Add(Step($"Turn on Public Access for {r.Name} on Railway (its Settings › Networking › TCP Proxy), then read the project again: Gitberth copies the data through that address. " +
                    "Or make an empty database here and restore a backup into it by hand."));
                break;
            case DatastoreKind.MySql or DatastoreKind.Mongo when publicUrl is not null:
                url = publicUrl;
                break;
            case DatastoreKind.Mongo:
                unreachable = $"{r.Name} has Public Access off on Railway, so Gitberth can't reach it to copy the data (and the apps here couldn't reach it either).";
                choice = DataChoice.Keep;
                notes.Add(Step($"Turn on Public Access for {r.Name} on Railway (its Settings › Networking › TCP Proxy), then read the project again: Gitberth copies the data through that address. " +
                    "Or make an empty database here and restore a mongodump archive into it with Import data."));
                break;
            case DatastoreKind.MySql:
                unreachable = $"{r.Name} has Public Access off on Railway, so Gitberth can't reach it to copy the data (and the apps here couldn't reach it either).";
                choice = DataChoice.Keep;
                notes.Add(Step($"Turn on Public Access for {r.Name} on Railway (its Settings › Networking › TCP Proxy), then read the project again: Gitberth copies the data through that address. " +
                    "Or make an empty database here and load a dump into it with Import data."));
                break;
            case DatastoreKind.Redis:
                choice = DataChoice.Empty;
                notes.Add(Info($"{Called(r.Name, label)} comes over as a new, empty Redis: its data stays on Railway."));
                break;
            default:
                unreachable = $"Gitberth doesn't make {label} databases yet: {r.Name} stays on Railway.";
                choice = DataChoice.Keep;
                notes.Add(Info($"{Called(r.Name, label)} stays on Railway: Gitberth doesn't make {label} databases yet."));
                if (publicUrl is null && proxyHost is null)
                    notes.Add(Step($"The apps reached {r.Name} on Railway's private network, which they can't from here: turn on its Public Access on Railway " +
                        "(its Settings › Networking › TCP Proxy) and read the project again, so they get its public address."));
                break;
        }
        var store = new MoveDatastore
        {
            Key = r.Id,
            Kind = kind,
            Name = r.Name,
            Version = VersionOf(image),
            Url = url,
            Unreachable = unreachable,
            Suggested = choice,
        };
        // The names the apps reach it by: its private ones, and the hosts its own private address names.
        var hosts = new List<string>(r.PrivateHosts);
        foreach (var key in new[] { "PGHOST", "REDISHOST", "MYSQLHOST", "MONGOHOST", "DATABASE_URL", "REDIS_URL", "MYSQL_URL", "MONGO_URL" })
            if (rendered.TryGetValue(key, out var value) && MoveVariables.HostIn(value) is { } host && host != proxyHost?.ToLowerInvariant() && !hosts.Contains(host))
                hosts.Add(host);
        return new RailwayStore(store, r, hosts, publicUrl, proxyHost, proxyPort);
    }

    // The variable Railway's template gives a database's address from outside (through its TCP proxy).
    private static string? PublicUrlName(DatastoreKind kind) => kind switch
    {
        DatastoreKind.Postgres => "DATABASE_PUBLIC_URL",
        DatastoreKind.Redis => "REDIS_PUBLIC_URL",
        DatastoreKind.MySql => "MYSQL_PUBLIC_URL",
        DatastoreKind.Mongo => "MONGO_PUBLIC_URL",
        _ => null,
    };

    // A database service's name with its kind, unless the name says it already: Redis; cache (Redis).
    private static string Called(string name, string label) => name.Contains(label, StringComparison.OrdinalIgnoreCase) ? name : $"{name} ({label})";

    private static string Label(DatastoreKind kind, string? protocol) => kind switch
    {
        DatastoreKind.Postgres => "Postgres",
        DatastoreKind.Redis => "Redis",
        DatastoreKind.MySql => "MySQL",
        DatastoreKind.Mongo => "MongoDB",
        _ => protocol is "clickhouse" ? "ClickHouse" : protocol is { Length: > 0 } p ? RenderFiles.Title(p) : "other",
    };

    // A connection string with a host and a port (with Public Access off, Railway's template leaves both empty).
    private static bool Reachable(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.Port > 0;

    /// <summary>
    /// The public address with the TLS it takes: Railway's own Postgres (postgres-ssl) takes TLS, so sslmode=require; any
    /// other image may not have it on, so sslmode=prefer. An address that says its own sslmode keeps it.
    /// </summary>
    internal static string SslMode(string url, string? image)
    {
        if (url.Contains("sslmode=", StringComparison.OrdinalIgnoreCase)) return url;
        return ImageName(image) == "postgres-ssl" ? MoveVariables.RequireSsl(url) : url + (url.Contains('?') ? "&" : "?") + "sslmode=prefer";
    }

    // ---- what a variable's references reach ----

    private const string SealedNote = "Railway sealed it, so its value is never shown again: type it here, or leave it out.";
    private const string UnresolvedNote = "Railway didn't give its value: type it here, or leave it out.";

    /// <summary>What a variable's value reaches: a database (the part it holds) or another app; and a note or step on it.</summary>
    private sealed record Reach(string? PointsAt = null, DatastorePart? Part = null, RailwayStore? Store = null, string? Note = null, MoveNote? Step = null)
    {
        public bool Secret => Part is DatastorePart.Url or DatastorePart.Password;
    }

    /// <summary>The environment's databases, apps and shared variables, and what each app's variables reach among them.</summary>
    private sealed class Mapping(IReadOnlyList<RailwayStore> stores, IReadOnlyList<ServiceRead> apps, Variables shared)
    {
        // Each shared variable: the apps that take it under its own name (${{shared.KEY}} as KEY), and those that copy it under another.
        private readonly Dictionary<string, List<string>> _takers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _copiers = new(StringComparer.Ordinal);

        /// <summary>An app's variables (but the shared ones it takes as they are) and the notes they make.</summary>
        public (List<MoveVariable> Variables, List<MoveNote> Notes) VariablesOf(ServiceRead app)
        {
            var list = new List<MoveVariable>();
            var notes = new List<MoveNote>();
            // A Website's are its build's: it has no runtime.
            var site = RoleOf(app.Config, reached: false) == ServiceRole.Static;
            if (!app.Vars.Read && app.UserKeys().Count > 0)
                notes.Add(Info("Railway didn't give its variables' values: those made from references are left for you to type."));
            foreach (var key in app.UserKeys())
            {
                var setting = app.Setting(key);
                var raw = app.Vars.Raw.TryGetValue(key, out var written) ? written : setting?.Text("value");
                var rendered = app.Vars.Rendered.TryGetValue(key, out var value) ? value : null;
                var refs = References(raw);
                if (refs.Count == 1 && refs[0] is { Target: { } t, Name: var n } && IsShared(t) && n == key && IsOnlyReference(raw))
                {
                    // The shared variable itself, which the app takes from Gitberth's shared variables.
                    Add(_takers, key, app.Id);
                    continue;
                }
                foreach (var copied in refs.Where(x => x.Target is { } target && IsShared(target))) Add(_copiers, copied.Name, app.Name);
                var isSealed = setting?.Flag("isSealed") == true;
                var reach = ReachOf(app, key, raw, rendered);
                var resolved = rendered ?? (refs.Count == 0 ? raw : null);
                var note = isSealed ? SealedNote : resolved is null ? UnresolvedNote : reach.Note;
                // A database that stays on Railway: the apps here reach it only by its public address.
                if (!isSealed && resolved is not null && reach.Store is { Moves: false } kept && kept.Public(reach.Part) is { } outside && outside != resolved)
                {
                    resolved = outside;
                    note = $"Railway's private address for {kept.Store.Name} doesn't reach it from here: this is its public one (Public Access is on).";
                }
                list.Add(MoveVariables.Make(key, resolved, EnvScope.All, secret: reach.Secret, unreadable: isSealed || resolved is null, pointsAt: reach.PointsAt, note: note,
                    buildTime: site));
                if (reach.Step is { } step) notes.Add(step);
            }
            return (list, notes);
        }

        /// <summary>
        /// The shared variables, for the apps that reference them by their own name; one no app takes so is left out unless
        /// ticked (no users would mean every app's).
        /// </summary>
        public List<MoveVariable> SharedVariables(JsonElement config, List<MoveNote> notes)
        {
            var settings = config.Child("sharedVariables");
            var keys = new List<string>();
            foreach (var (key, _) in Entries(settings)) if (!keys.Contains(key)) keys.Add(key);
            foreach (var key in shared.Raw.Keys.Concat(shared.Rendered.Keys)) if (!keys.Contains(key)) keys.Add(key);
            var list = new List<MoveVariable>();
            foreach (var key in keys)
            {
                var setting = settings?.Child(key);
                var raw = shared.Raw.TryGetValue(key, out var written) ? written : setting?.Text("value");
                var rendered = shared.Rendered.TryGetValue(key, out var value) ? value : null;
                var isSealed = setting?.Flag("isSealed") == true;
                var takers = _takers.TryGetValue(key, out var t) ? t : [];
                var copiers = _copiers.TryGetValue(key, out var c) ? c : [];
                // What it reaches, for each app that takes it (a database each gets the new address of).
                string? pointsAt = null;
                var secret = false;
                foreach (var app in takers.Select(id => apps.First(a => a.Id == id)))
                {
                    var reach = ReachOf(app, key, raw, rendered);
                    pointsAt ??= reach.PointsAt;
                    secret |= reach.Secret;
                }
                var resolved = rendered ?? (References(raw).Count == 0 ? raw : null);
                var names = takers.Select(id => apps.First(a => a.Id == id).Name).ToList();
                var note = takers.Count > 0 ? $"From Railway's shared variables, which {RenderFiles.Words(names)} reference{(names.Count == 1 ? "s" : "")}."
                    : copiers.Count > 0 ? $"From Railway's shared variables: {RenderFiles.Words(copiers.Distinct().ToList())} take its value under another name, so it's left out unless you tick it."
                    : "From Railway's shared variables: no service here references it, so it's left out unless you tick it.";
                var variable = MoveVariables.Make(key, resolved, EnvScope.All, secret: secret, unreadable: isSealed || resolved is null, pointsAt: pointsAt,
                    note: isSealed ? SealedNote + " " + note : resolved is null ? UnresolvedNote + " " + note : note);
                variable.UsedBy.AddRange(takers);
                variable.Include = takers.Count > 0;
                list.Add(variable);
            }
            if (list.Count > 0)
                notes.Add(Info("Railway's shared variables come over as Gitberth's shared variables, for the apps that referenced them."));
            return list;
        }

        // What a value reaches. Its references first (a shared one's own references followed): all of them to one database,
        // that database, the part a single reference names (or the whole URL when the value is one of its kind); one to another
        // service's private name, that app; one to an address on Railway, a step. Without references, a value naming a
        // database's or another service's private name outright.
        private Reach ReachOf(ServiceRead app, string key, string? raw, string? rendered)
        {
            var direct = References(raw);
            var single = direct.Count == 1 && IsOnlyReference(raw);
            var refs = new List<Reference>();
            foreach (var r in direct)
            {
                if (r.Target is { } target && IsShared(target) && shared.Raw.TryGetValue(r.Name, out var inner) && References(inner) is { Count: > 0 } innerRefs)
                {
                    refs.AddRange(innerRefs);
                    single = single && innerRefs.Count == 1 && IsOnlyReference(inner);
                }
                else refs.Add(r);
            }
            var others = refs.Where(r => r.Target is { } target && !IsShared(target)).ToList();

            var toStores = others.Select(r => (Ref: r, Store: stores.FirstOrDefault(s => Named(s.Read, r.Target!)))).Where(x => x.Store is not null).ToList();
            if (toStores.Count > 0 && toStores.Count == others.Count && toStores.Select(x => x.Store).Distinct().Count() == 1)
            {
                var store = toStores[0].Store!;
                var part = single ? PartOf(toStores[0].Ref.Name) : null;
                // A URL of its kind (or any URL, for a kind Gitberth has no scheme for: ClickHouse's http://) is its address.
                part ??= MoveVariables.KindOfUrl(rendered) == store.Store.Kind
                    || (store.Store.Kind == DatastoreKind.Other && rendered?.Contains("://", StringComparison.Ordinal) == true) ? DatastorePart.Url : null;
                if (part is { } p) return Use(store, app, key, p);
            }

            foreach (var r in others)
            {
                if (apps.FirstOrDefault(a => a != app && Named(a, r.Target!)) is not { } other) continue;
                if (IsPublicAddress(r.Name))
                    return new Reach(Step: Step($"{key} names {other.Name}'s address on Railway ({Shown(rendered)}), which stays there: once {other.Name} runs here, give {key} its address here."));
                if (r.Name == "RAILWAY_PRIVATE_DOMAIN" || (MoveVariables.HostIn(rendered) is { } host && other.PrivateHosts.Contains(host)))
                {
                    if (MoveVariables.HostIn(rendered) is { } named && named.EndsWith(".railway.internal", StringComparison.Ordinal) && !other.PrivateHosts.Contains(named))
                        other.PrivateHosts.Add(named);
                    return new Reach(PointsAt: other.Id);
                }
            }

            if (direct.Count == 0 && rendered is not null && MoveVariables.HostIn(rendered) is { } valueHost)
            {
                var kind = MoveVariables.KindOfUrl(rendered);
                var bare = !rendered.Contains("://", StringComparison.Ordinal) && rendered.Trim().Equals(valueHost, StringComparison.OrdinalIgnoreCase);
                foreach (var store in stores.Where(s => s.Hosts.Contains(valueHost)))
                {
                    var part = kind == store.Store.Kind ? DatastorePart.Url : kind is null && bare ? DatastorePart.Host : (DatastorePart?)null;
                    if (part is { } p) return Use(store, app, key, p);
                }
                if (apps.FirstOrDefault(a => a != app && a.PrivateHosts.Contains(valueHost)) is { } other) return new Reach(PointsAt: other.Id);
            }

            if (refs.Any(r => r.Target is null && IsPublicAddress(r.Name)))
                return new Reach(Step: Step($"{key} is made from its address on Railway ({Shown(rendered)}), which stays there: once it runs here, give {key} its address here."));
            if (direct.Count == 1 && single && others.Count == 1 && apps.FirstOrDefault(a => a != app && Named(a, others[0].Target!)) is { } copiedFrom)
                return new Reach(Note: $"From {copiedFrom.Name}'s {others[0].Name} on Railway.");
            if (direct.Count == 1 && single && direct[0].Target is { } sharedTarget && IsShared(sharedTarget))
                return new Reach(Note: $"From Railway's shared variable {direct[0].Name}.");
            return new Reach();
        }

        // A use of a database's part by an app's variable: the datastore's UsedBy, and the variable's PointsAt.
        private static Reach Use(RailwayStore store, ServiceRead app, string key, DatastorePart part)
        {
            var use = new DatastoreUse(app.Id, key, part);
            if (!store.Store.UsedBy.Contains(use)) store.Store.UsedBy.Add(use);
            return new Reach(PointsAt: store.Store.Key, Part: part, Store: store);
        }

        private static bool Named(ServiceRead service, string target) => string.Equals(service.Name, target, StringComparison.OrdinalIgnoreCase) || service.Id == target;

        private static bool IsShared(string target) => target.Equals("shared", StringComparison.OrdinalIgnoreCase);

        // Railway's public address of a service: its domain, its static URL, a RAILWAY_SERVICE_<NAME>_URL.
        private static bool IsPublicAddress(string name) =>
            name is "RAILWAY_PUBLIC_DOMAIN" or "RAILWAY_STATIC_URL" || (name.StartsWith("RAILWAY_SERVICE_", StringComparison.Ordinal) && name.EndsWith("_URL", StringComparison.Ordinal));

        // A value as a note shows it: its host when it names one, never more.
        private static string Shown(string? value) => MoveVariables.HostIn(value) ?? "its Railway address";

        private static void Add(Dictionary<string, List<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            if (!list.Contains(value)) list.Add(value);
        }
    }

    // ---- GraphQL, lists, notes ----

    /// <summary>
    /// A GraphQL query's data. Railway can answer a refusal inside a 200 too, as errors: one about the token is the token's
    /// problem, one saying the project isn't found is <paramref name="gone"/>, anything else a plain message; never Railway's
    /// own words. With <paramref name="partial"/>, an answer with data and errors about some of its fields is taken (each
    /// missing field is the caller's to note), unless an error is the token's.
    /// </summary>
    private async Task<(JsonElement Data, IReadOnlyList<JsonElement> Errors)> QueryAsync(string query, JsonObject? variables, HostAccess access, string? gone,
        CancellationToken ct, bool partial = false)
    {
        var body = new JsonObject { ["query"] = query, ["variables"] = variables ?? new JsonObject() }.ToJsonString();
        var answer = await Api.SendAsync(HttpMethod.Post, GraphPath, access.Token, () => new StringContent(body, Encoding.UTF8, "application/json"), gone, ct);
        var errors = answer.Items("errors").ToList();
        var data = answer.Child("data");
        if (errors.Count > 0 && (data is null || !partial || errors.Any(IsTokenError))) throw Refused(errors, gone);
        if (data is null) throw new HostRefusedException("Railway answered without any data: try again in a minute.");
        return (data.Value, errors);
    }

    /// <summary>What Railway's GraphQL errors mean for the owner: the token, a project that's gone, too many requests, or a plain message.</summary>
    internal static HostRefusedException Refused(IReadOnlyList<JsonElement> errors, string? gone)
    {
        if (errors.Any(IsTokenError))
            return new HostRefusedException("Railway didn't accept the token, or it isn't allowed to read this: it may be mistyped, expired or revoked. " +
                "Make a new one (an account token reaches every workspace) and paste it here.", tokenProblem: true);
        if (gone is not null && errors.Any(e => Says(e, "not found")))
            return new HostRefusedException(gone);
        if (errors.Any(e => Says(e, "rate limit") || Says(e, "too many requests")))
            return new HostRefusedException("Railway says there have been too many requests: wait a minute, then try again.");
        return new HostRefusedException("Railway couldn't answer the request: try again in a few minutes.");
    }

    private static bool IsTokenError(JsonElement error) =>
        Says(error, "not authorized") || Says(error, "unauthorized") || Says(error, "unauthenticated") || Says(error, "invalid token")
        || error.Child("extensions")?.Text("code") is "UNAUTHENTICATED" or "FORBIDDEN";

    private static bool Says(JsonElement error, string words) => error.Text("message")?.Contains(words, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A connection's nodes ({edges: [{node: …}]}), in order.</summary>
    internal static List<JsonElement> Nodes(JsonElement? connection) =>
        connection?.Items("edges").Select(e => e.Child("node")).Where(n => n is not null).Select(n => n!.Value).ToList() ?? [];

    /// <summary>A map's entries (the config keys services, variables, domains and volumes by their ID or name); none when it isn't one.</summary>
    internal static List<(string Name, JsonElement Value)> Entries(JsonElement? map) =>
        map is { ValueKind: JsonValueKind.Object } m ? m.EnumerateObject().Select(p => (p.Name, p.Value)).ToList() : [];

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
