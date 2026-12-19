using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.MoveIn.Files;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Render's services, read through its API (api.render.com/v1) with an API key the owner pastes: one workspace's. The
/// services of a Render project's environment, or of a Blueprint, come over as one project, with their databases and env
/// groups; any other service on its own. Each service is one app: a static site, a web service (a web app), a private
/// service (a web app only the others reach), a background worker, a cron job (a scheduled command), from its repo, branch
/// and root directory (or the image it ran), with its build, start and pre-deploy commands (the release command), health
/// check path, build filters, disk (a volume, made empty) and custom domains, www and apex redirects too; a static site's
/// redirect and rewrite rules and headers are its routing. Its variables come with their values (a Read only key reads
/// them); its env groups as Gitberth's shared variables, for the apps that linked them; another service's private name
/// (its internal host) in a value becomes that app's name here. Its Render Postgres is copied from its external address
/// (TLS only); its Key Value, which takes no connections from outside by default, is a new, empty Redis. What doesn't come
/// over (secret files, instance counts, plans and regions, preview environments, a Docker command) is a note.
/// </summary>
public sealed class RenderSource(HttpClient http) : IMoveSource
{
    /// <summary>Render's API: the typed client's base address.</summary>
    public const string ApiBase = "https://api.render.com/v1/";

    /// <summary>The most a page of a list has (Render's most).</summary>
    internal const int PageSize = 100;

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    /// <summary>A Render project's environment's ID starts so: its services come over together.</summary>
    internal const string EnvironmentPrefix = "evm-";

    /// <summary>A Blueprint's ID starts so: the services it made come over together.</summary>
    internal const string BlueprintPrefix = "exs-";

    internal HostApi Api { get; } = new(http, "Render");

    public HostKind Host => HostKind.Render;
    public string Name => "Render";
    public string? TokenPage => "https://dashboard.render.com/u/settings?add-api-key";
    public string TokenHelp =>
        "An API key with the Read only preset (Create API key on this page), for the workspace the services are in: a key reads one " +
        "workspace, so services in several move in one workspace at a time, each with its own key. Read only covers the variables, " +
        "secret files and database connection details the move needs. Gitberth uses it once and forgets it.";

    private const string Gone = "The service is gone from Render: it was deleted, or the key can't see it any more.";
    private const string GoneEnvironment = "The project's environment is gone from Render: it was deleted, or the key can't see it any more.";
    private const string GoneBlueprint = "The Blueprint is gone from Render: it was deleted, or the key can't see it any more.";

    // ---- workspaces and services ----

    /// <summary>The workspaces the key reaches (Render's owners); none when it's one (a key of the newer kind always is): nothing to pick.</summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var teams = new List<HostTeam>();
        foreach (var o in await ListAsync("owners", "owner", access, null, ct))
        {
            if (o.Text("id") is not { Length: > 0 } id || teams.Any(t => t.Id == id)) continue;
            var name = o.Text("name") is { Length: > 0 } n ? n : o.Text("email") ?? id;
            teams.Add(new HostTeam(id, o.Text("type") == "user" ? $"{name} (your own workspace)" : name));
        }
        return teams.Count <= 1 ? [] : teams;
    }

    /// <summary>
    /// What can move in from the workspace picked (or every one the key reaches): each project environment's services as one,
    /// each Blueprint's as one (the services no environment has), and every other service on its own; by name.
    /// </summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        var owner = OwnerQuery(access.Team);
        var services = (await ListAsync(VercelSource.Query("services", "includePreviews=false", owner), "service", access, null, ct))
            .Where(s => s.Text("id") is { Length: > 0 }).ToList();
        var rows = new List<RemoteProject>();
        var grouped = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in await OptionalListAsync(VercelSource.Query("projects", owner), "project", access, ct) ?? [])
        {
            if (p.Text("id") is not { Length: > 0 } projectId) continue;
            var environments = await OptionalListAsync($"environments?projectId={Uri.EscapeDataString(projectId)}", "environment", access, ct) ?? [];
            foreach (var env in environments)
            {
                if (env.Text("id") is not { Length: > 0 } envId) continue;
                var ids = env.Texts("serviceIds");
                var members = services.Where(s => s.Text("environmentId") == envId || ids.Contains(s.Text("id")!)).ToList();
                if (members.Count == 0) continue;
                grouped.UnionWith(members.Select(s => s.Text("id")!));
                var name = p.Text("name") ?? projectId;
                rows.Add(Row(envId, environments.Count > 1 ? $"{name} ({env.Text("name") ?? envId})" : name, members));
            }
        }
        foreach (var b in await OptionalListAsync(VercelSource.Query("blueprints", owner), "blueprint", access, ct) ?? [])
        {
            if (b.Text("id") is not { Length: > 0 } blueprintId) continue;
            var detail = await Api.GetOptionalAsync($"blueprints/{Uri.EscapeDataString(blueprintId)}", access.Token, ct);
            var ids = detail?.Items("resources").Select(r => r.Text("id")).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
            var members = services.Where(s => ids.Contains(s.Text("id")!) && !grouped.Contains(s.Text("id")!)).ToList();
            if (members.Count == 0) continue;
            grouped.UnionWith(members.Select(s => s.Text("id")!));
            rows.Add(Row(blueprintId, b.Text("name") ?? blueprintId, members, RenderFiles.Repo(b.Text("repo"))));
        }
        foreach (var s in services.Where(s => !grouped.Contains(s.Text("id")!)))
            rows.Add(Row(s.Text("id")!, s.Text("name") ?? s.Text("id")!, [s]));
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static RemoteProject Row(string id, string name, IReadOnlyList<JsonElement> members, string? repo = null) =>
        new(id, name, repo ?? members.Select(s => RenderFiles.Repo(s.Text("repo"))).FirstOrDefault(r => r is not null), Detail(members),
            members.Max(s => s.Time("updatedAt")));

    /// <summary>What the pick list shows a row runs: one service's kind and runtime ("Web service (Node)"), several services' kinds ("2 web services and a cron job").</summary>
    internal static string? Detail(IReadOnlyList<JsonElement> services)
    {
        var roles = services.Select(s => RenderFiles.RoleOf(s.Text("type"))).OfType<ServiceRole>().ToList();
        if (roles.Count == 0) return null;
        if (services.Count == 1)
        {
            var details = services[0].Child("serviceDetails");
            var runtime = RenderFiles.RuntimeName(details?.Text("runtime") ?? details?.Text("env"));
            var kind = RenderFiles.KindWords(roles[0]);
            return char.ToUpperInvariant(kind[0]) + kind[1..] + (runtime is null ? "" : $" ({runtime})");
        }
        return RenderFiles.Words(roles.GroupBy(r => r).Select(g => $"{g.Count()} {RenderFiles.KindWords(g.Key)}{(g.Count() == 1 ? "" : "s")}").ToList());
    }

    // ---- one project: an environment's services, a Blueprint's, or one service ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var notes = new List<MoveNote>();
        var services = new List<JsonElement>();
        var storeIds = new HashSet<string>(StringComparer.Ordinal);
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        string name;
        if (projectId.StartsWith(EnvironmentPrefix, StringComparison.Ordinal))
        {
            var env = await Api.GetAsync($"environments/{Uri.EscapeDataString(projectId)}", access.Token, GoneEnvironment, ct);
            var parent = env.Text("projectId") is { Length: > 0 } pid ? await Api.GetOptionalAsync($"projects/{Uri.EscapeDataString(pid)}", access.Token, ct) : null;
            name = parent?.Text("name") ?? env.Text("name") ?? projectId;
            if (parent?.Texts("environmentIds").Count > 1) name += $" ({env.Text("name") ?? projectId})";
            // Only the environment's own, should the filter ever be ignored.
            var ids = env.Texts("serviceIds");
            services.AddRange((await ListAsync($"services?environmentId={Uri.EscapeDataString(projectId)}&includePreviews=false", "service", access, GoneEnvironment, ct))
                .Where(s => s.Text("environmentId") == projectId || ids.Contains(s.Text("id") ?? "")));
            storeIds.UnionWith(env.Texts("databasesIds").Concat(env.Texts("redisIds")).Concat(env.Texts("keyValueIds")));
            groupIds.UnionWith(env.Texts("envGroupIds"));
        }
        else if (projectId.StartsWith(BlueprintPrefix, StringComparison.Ordinal))
        {
            var blueprint = await Api.GetAsync($"blueprints/{Uri.EscapeDataString(projectId)}", access.Token, GoneBlueprint, ct);
            name = blueprint.Text("name") ?? projectId;
            foreach (var r in blueprint.Items("resources"))
            {
                if (r.Text("id") is not { Length: > 0 } rid) continue;
                var type = r.Text("type") ?? "";
                if (type is "postgres" or "redis" or "key_value" or "keyvalue" || rid.StartsWith("dpg-", StringComparison.Ordinal) || rid.StartsWith("red-", StringComparison.Ordinal))
                    storeIds.Add(rid);
                else if (type is "env_group" or "envGroup" || rid.StartsWith("evg-", StringComparison.Ordinal))
                    groupIds.Add(rid);
                else if (await Api.GetOptionalAsync($"services/{Uri.EscapeDataString(rid)}", access.Token, ct) is { } s)
                    services.Add(s);
                else notes.Add(Info($"The Blueprint's {r.Text("name") ?? rid} is gone from Render: it isn't brought over."));
            }
            notes.Add(Info("Render made these from the repo's render.yaml (a Blueprint): Gitberth doesn't read render.yaml at each deploy, so each app keeps the settings Render had. Change them in its settings here."));
        }
        else
        {
            var service = await Api.GetAsync($"services/{Uri.EscapeDataString(projectId)}", access.Token, Gone, ct);
            services.Add(service);
            name = service.Text("name") ?? projectId;
        }

        var project = new MoveProject { Host = HostKind.Render, Id = projectId, Name = name, Notes = notes };
        var reads = new List<ServiceRead>();
        foreach (var s in services.Where(s => s.Text("id") is { Length: > 0 }).DistinctBy(s => s.Text("id")))
            if (await ServiceAsync(s, access, project.Notes, ct) is { } read) reads.Add(read);

        var owner = OwnerQuery(access.Team is { Length: > 0 } t ? t : services.Select(s => s.Text("ownerId")).FirstOrDefault(o => o is { Length: > 0 }));
        var groups = await GroupsAsync(owner, groupIds, reads, access, project.Notes, ct);
        var stores = await StoresAsync(owner, storeIds, reads, groups, access, project.Notes, ct);
        Variables(reads, groups, stores, project);
        project.Services.AddRange(reads.Select(r => r.Service));
        project.Datastores.AddRange(stores.Select(s => s.Store));
        return project;
    }

    /// <summary>A service as read: what it becomes, and its variables as Render has them.</summary>
    internal sealed record ServiceRead(MoveService Service, IReadOnlyList<KeyValuePair<string, string>> Env);

    private async Task<ServiceRead?> ServiceAsync(JsonElement s, HostAccess access, List<MoveNote> projectNotes, CancellationToken ct)
    {
        var id = s.Text("id")!;
        var key = Uri.EscapeDataString(id);
        var name = s.Text("name") ?? id;
        if (RenderFiles.RoleOf(s.Text("type")) is not { } role)
        {
            projectNotes.Add(Cant($"Render's {name} ({s.Text("type") ?? "no type"}) doesn't come over: Gitberth makes web services, private services, background workers, cron jobs and static sites."));
            return null;
        }
        var env = (await ListAsync($"services/{key}/env-vars", "envVar", access, Gone, ct))
            .Where(e => e.Text("key") is { Length: > 0 }).Select(e => new KeyValuePair<string, string>(e.Text("key")!, e.Text("value") ?? "")).ToList();
        var notes = new List<MoveNote>();
        var secretFiles = (await OptionalListAsync($"services/{key}/secret-files", "secretFile", access, ct) ?? [])
            .Select(f => f.Text("name")).OfType<string>().Where(n => n.Length > 0).ToList();
        if (secretFiles.Count > 0) notes.Add(RenderFiles.SecretFilesNote(secretFiles));
        var domains = role is ServiceRole.Web or ServiceRole.Static
            ? Domains(await OptionalListAsync($"services/{key}/custom-domains", "customDomain", access, ct) ?? [], notes)
            : [];
        string? routing = null;
        if (role == ServiceRole.Static)
        {
            var rules = (await OptionalListAsync($"services/{key}/routes", "route", access, ct) ?? [])
                .Select(r => new RenderRouting.Rule(r.Text("type") ?? "", r.Text("source") ?? "", r.Text("destination") ?? "", (int)(r.Number("priority") ?? 0))).ToList();
            var headers = (await OptionalListAsync($"services/{key}/headers", "header", access, ct) ?? [])
                .Select(h => new RenderRouting.Header(h.Text("path") ?? "", h.Text("name") ?? "", h.Text("value") ?? "")).ToList();
            var converted = RenderRouting.Convert(rules, headers);
            notes.AddRange(converted.Notes);
            routing = converted.Json;
            if (routing is not null) notes.Add(Info(RenderFiles.RoutingNote));
        }
        return new ServiceRead(Service(s, role, env, domains, routing, notes), env);
    }

    /// <summary>What a service becomes, but its variables: its code, build, commands, schedule, disk, domains and notes.</summary>
    internal static MoveService Service(JsonElement s, ServiceRole role, IReadOnlyList<KeyValuePair<string, string>> env, List<MoveDomain> domains, string? routing, List<MoveNote> notes)
    {
        var id = s.Text("id")!;
        var name = s.Text("name") ?? id;
        var details = s.Child("serviceDetails");
        var specific = details?.Child("envSpecificDetails");
        var runtime = details?.Text("runtime") ?? details?.Text("env");
        var docker = runtime == "docker" || specific?.Text("dockerfilePath") is not null;
        var folder = VercelSource.Folder(s.Text("rootDir"));

        // Where the code is: a repo, or the image it ran (a service of the image runtime has no repo).
        var fromImage = runtime == "image" || s.Text("repo") is not { Length: > 0 };
        var image = fromImage && s.Text("imagePath") is { Length: > 0 } path ? path.Trim() : null;
        var code = image is not null ? new MoveCode(null, Image: image) : new MoveCode(RenderFiles.Repo(s.Text("repo")), Branch: s.Text("branch"), Folder: folder);
        if (code.NeedsRepo) notes.Add(Step("Render doesn't say which repo it's built from: give the repo here."));
        if (image is not null && (s.Child("registryCredential") ?? specific?.Child("registryCredential")) is { } credential)
        {
            var login = credential.Text("name") is { Length: > 0 } credentialName ? $" ({credentialName})" : "";
            notes.Add(Step($"Render pulled {image} with a registry login{login}: add that registry's login in Settings › Registries so Gitberth can pull it too."));
        }

        // How it's built and started.
        var command = docker ? specific?.Text("dockerCommand") : specific?.Text("startCommand");
        if (docker) RenderFiles.DockerNotes(specific?.Text("dockerContext"), role == ServiceRole.Cron ? null : command, folder, notes);
        var build = new BuildSettings
        {
            BuildCommand = role == ServiceRole.Static ? details?.Text("buildCommand") : specific?.Text("buildCommand"),
            StartCommand = role is ServiceRole.Static or ServiceRole.Cron || docker ? null : command,
            OutputDirectory = role == ServiceRole.Static ? NetlifyFiles.Output(details?.Text("publishPath"), folder) : null,
            DockerfilePath = docker ? RenderFiles.Dockerfile(specific?.Text("dockerfilePath"), folder) : null,
            NodeVersion = NetlifyFiles.NodeMajor(env.FirstOrDefault(e => e.Key == "NODE_VERSION").Value),
            Routing = routing,
        }.Normalized();

        var buildFilter = s.Child("buildFilter");
        var (watch, ignored) = RenderFiles.Filters(buildFilter?.Texts("paths") ?? [], buildFilter?.Texts("ignoredPaths") ?? [], folder);
        var autoDeploy = RenderFiles.AutoDeploy(s.Text("autoDeployTrigger"), s.Text("autoDeploy"), notes);
        var scaling = details?.Child("autoscaling") is { } auto && auto.Flag("enabled") == true ? (auto.Number("min"), auto.Number("max")) : ((long?, long?)?)null;
        if (RenderFiles.ScaleNote(details?.Number("numInstances"), scaling, details?.Text("plan"), details?.Text("region")) is { } scale) notes.Add(scale);
        ServiceNotes(s, details, role, notes);

        var service = new MoveService
        {
            Key = id,
            Name = name,
            Role = role,
            Code = code,
            Build = build,
            Port = role is ServiceRole.Web or ServiceRole.Private ? PortOf(env, details) : null,
            HealthPath = details?.Text("healthCheckPath") is { Length: > 0 } health ? health : null,
            ReleaseCommand = specific?.Text("preDeployCommand") is { Length: > 0 } release ? release : null,
            AutoDeploy = autoDeploy,
            WatchPaths = watch,
            IgnoredPaths = ignored,
            Instances = details?.Number("numInstances") is { } n and > 0 and <= int.MaxValue ? (int)n : null,
            Region = details?.Text("region"),
            Domains = domains,
            Notes = notes,
            Include = s.Text("suspended") != "suspended",
        };
        if (role == ServiceRole.Cron)
        {
            if (details?.Text("schedule") is { Length: > 0 } cron) service.Schedules.Add(new MoveSchedule(name, cron, command ?? ""));
            else notes.Add(Cant("Render gives the cron job no schedule: add it as a scheduled command here."));
            if (string.IsNullOrWhiteSpace(command))
                notes.Add(Step("Render ran the image's own command on the schedule: give that command here, as a scheduled command runs the command it's given."));
        }
        if (details?.Child("disk") is { } disk && RenderFiles.Disk(disk.Text("name"), disk.Text("mountPath"), disk.Number("sizeGB"), notes) is { } volume)
            service.Volumes.Add(volume);
        // Other services reach it on Render's private network by its internal host, its slug.
        if (role is not (ServiceRole.Static or ServiceRole.Cron) && s.Text("slug") is { Length: > 0 } slug) service.PrivateHosts.Add(slug.ToLowerInvariant());
        if (role is ServiceRole.Web or ServiceRole.Static && details?.Text("url") is { } url && HostOf(url) is { } own && IsRenders(own))
            notes.Add(Info($"{own} is Render's own address: it stays there."));
        return service;
    }

    // The port Render sent traffic to: PORT when it's set, else the one port Render found open.
    private static int? PortOf(IReadOnlyList<KeyValuePair<string, string>> env, JsonElement? details)
    {
        if (int.TryParse(env.FirstOrDefault(e => e.Key == "PORT").Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
            && port is > 0 and < 65536)
            return port;
        var open = details?.Items("openPorts").Where(p => p.Text("protocol") is null or "TCP" or "tcp").Select(p => p.Number("port")).OfType<long>().Distinct().ToList() ?? [];
        return open.Count == 1 && open[0] is > 0 and < 65536 ? (int)open[0] : null;
    }

    private static void ServiceNotes(JsonElement s, JsonElement? details, ServiceRole role, List<MoveNote> notes)
    {
        if (s.Text("suspended") == "suspended")
            notes.Add(Info("It was suspended on Render: it's left out unless you tick it."));
        if (details?.Child("previews")?.Text("generation") is "automatic" or "manual" || details?.Text("pullRequestPreviewsEnabled") == "yes")
            notes.Add(Info("Render made previews of its pull requests: the app's previews here can take their place."));
        if (details?.Child("maintenanceMode")?.Flag("enabled") == true)
            notes.Add(Info("It was in maintenance mode on Render: here it runs as usual."));
        if (details?.Items("ipAllowList").Select(a => a.Text("cidrBlock")).OfType<string>().ToList() is { Count: > 0 } allowed && !allowed.Contains("0.0.0.0/0"))
            notes.Add(Cant("Render let only some addresses reach it (its inbound IP rules): that doesn't come over. Cloudflare Access or Cloudflare's firewall can limit who reaches the app here."));
        if (role == ServiceRole.Static && details?.Text("buildPlan") is "performance")
            notes.Add(Info("Render built it on its Performance build plan: here it builds on this machine."));
    }

    // ---- custom domains ----

    /// <summary>
    /// A service's custom domains, oldest first: the one the others redirect to is the main one (else the oldest), a www or
    /// apex partner Render redirected becomes that domain's redirect twin. Its *.onrender.com address stays Render's; a
    /// wildcard doesn't come over, as a domain here is one name.
    /// </summary>
    internal static List<MoveDomain> Domains(IReadOnlyList<JsonElement> all, List<MoveNote> notes)
    {
        var kept = new List<(string Host, string? RedirectTo, bool Verified)>();
        foreach (var d in all.OrderBy(d => d.Time("createdAt") ?? DateTime.MaxValue))
        {
            if (HostOf(d.Text("name")) is not { } host) continue;
            if (IsRenders(host))
            {
                notes.Add(Info($"{host} is Render's own address: it stays there."));
                continue;
            }
            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{host} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            if (kept.Any(k => k.Host == host)) continue;
            kept.Add((host, HostOf(d.Text("redirectForName")), d.Text("verificationStatus") != "unverified"));
        }
        var names = kept.Select(k => k.Host).ToList();
        var main = kept.Where(k => k.RedirectTo is null).OrderByDescending(k => kept.Count(o => o.RedirectTo == k.Host)).Select(k => k.Host).FirstOrDefault();
        return kept.Select(k => new MoveDomain
        {
            Hostname = k.Host,
            Main = k.Host == main,
            RedirectTo = k.RedirectTo,
            Note = k.RedirectTo is { } to && !names.Contains(to) ? $"Render sent it to {to}, which isn't one of this service's domains."
                : !k.Verified ? "Not verified on Render yet." : null,
        }).ToList();
    }

    // A host name as written (a domain's name, a URL): lower case, no scheme, no path, no final dot.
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

    private static bool IsRenders(string host) => host.EndsWith(".onrender.com", StringComparison.Ordinal);

    // ---- env groups ----

    /// <summary>An env group: its variables (null when Render didn't show them to the key) and secret files, and the services here that linked it.</summary>
    internal sealed record EnvGroup(string Id, string Name, IReadOnlyList<KeyValuePair<string, string>>? Env, IReadOnlyList<string> SecretFiles, IReadOnlyList<string> Users);

    // The env groups the project's own (an environment's, a Blueprint's) and those any of its services linked.
    private async Task<List<EnvGroup>> GroupsAsync(string? owner, IReadOnlySet<string> ids, IReadOnlyList<ServiceRead> reads, HostAccess access, List<MoveNote> notes,
        CancellationToken ct)
    {
        var ours = reads.Select(r => r.Service.Key).ToHashSet(StringComparer.Ordinal);
        var listed = await OptionalListAsync(VercelSource.Query("env-groups", owner), "envGroup", access, ct);
        var wanted = new List<(string Id, IReadOnlyList<string> Users)>();
        foreach (var g in listed ?? [])
        {
            if (g.Text("id") is not { Length: > 0 } id || wanted.Any(w => w.Id == id)) continue;
            var users = g.Items("serviceLinks").Select(l => l.Text("id")).OfType<string>().Where(ours.Contains).Distinct().ToList();
            if (users.Count > 0 || ids.Contains(id)) wanted.Add((id, users));
        }
        foreach (var id in ids.Where(id => wanted.All(w => w.Id != id))) wanted.Add((id, []));
        if (listed is null && wanted.Count == 0 && reads.Count > 0)
            notes.Add(Info("Render didn't list the workspace's env groups to this key: if the services used any, add those variables here."));

        var groups = new List<EnvGroup>();
        foreach (var (id, linked) in wanted)
        {
            if (await Api.GetOptionalAsync($"env-groups/{Uri.EscapeDataString(id)}", access.Token, ct) is not { } g) continue;
            var users = linked.Count > 0 ? linked
                : g.Items("serviceLinks").Select(l => l.Text("id")).OfType<string>().Where(ours.Contains).Distinct().ToList();
            var env = g.TryGetProperty("envVars", out var vars) && vars.ValueKind == JsonValueKind.Array
                ? g.Items("envVars").Where(e => e.Text("key") is { Length: > 0 }).Select(e => new KeyValuePair<string, string>(e.Text("key")!, e.Text("value") ?? "")).ToList()
                : null;
            var files = g.Items("secretFiles").Select(f => f.Text("name")).OfType<string>().Where(n => n.Length > 0).ToList();
            groups.Add(new EnvGroup(id, g.Text("name") ?? id, env, files, users));
        }
        return groups;
    }

    // ---- databases ----

    /// <summary>A Render Postgres or Key Value as matched against values: its ID, the hosts that reach it, its user, password and database.</summary>
    internal sealed record RenderStore(MoveDatastore Store, string Id, IReadOnlyList<string> Hosts, string? User = null, string? Password = null, string? Database = null);

    // The workspace's Postgres and Key Value the project has (an environment's, a Blueprint's) or its values name.
    private async Task<List<RenderStore>> StoresAsync(string? owner, IReadOnlySet<string> ids, IReadOnlyList<ServiceRead> reads, IReadOnlyList<EnvGroup> groups,
        HostAccess access, List<MoveNote> notes, CancellationToken ct)
    {
        var values = reads.SelectMany(r => r.Env.Select(e => e.Value)).Concat(groups.SelectMany(g => g.Env ?? []).Select(e => e.Value)).Where(v => v.Length > 0).ToList();
        bool Wanted(string id) => ids.Contains(id) || values.Any(v => v.Contains(id, StringComparison.OrdinalIgnoreCase));

        var stores = new List<RenderStore>();
        foreach (var pg in await OptionalListAsync(VercelSource.Query("postgres", owner), "postgres", access, ct) ?? [])
        {
            if (pg.Text("id") is not { Length: > 0 } id || !Wanted(id) || stores.Any(s => s.Id == id)) continue;
            var info = await Api.GetOptionalAsync($"postgres/{Uri.EscapeDataString(id)}/connection-info", access.Token, ct);
            stores.Add(Postgres(pg, info, notes));
        }
        var keyValues = await OptionalListAsync(VercelSource.Query("key-value", owner), "keyValue", access, ct)
            ?? await OptionalListAsync(VercelSource.Query("redis", owner), "redis", access, ct) ?? [];
        foreach (var kv in keyValues)
        {
            if (kv.Text("id") is not { Length: > 0 } id || !Wanted(id) || stores.Any(s => s.Id == id)) continue;
            var name = kv.Text("name") ?? id;
            stores.Add(new RenderStore(new MoveDatastore
            {
                Key = id,
                Kind = DatastoreKind.Redis,
                Name = name,
                Version = kv.Text("version"),
                Unreachable = $"Render's Key Value {name} takes no connections from outside unless its access control lets them in, and a Redis here starts empty anyway: the apps get a new, empty one.",
                Suggested = DataChoice.Empty,
            }, id, [id.ToLowerInvariant()]));
        }
        foreach (var id in ids.Where(id => stores.All(s => s.Id != id)))
            notes.Add(Info($"Render didn't show the database {id} to this key: if the services used it, give them a database here."));
        return stores;
    }

    /// <summary>
    /// A Render Postgres: copied from its external connection string (TLS only, so sslmode=require), unless its access control
    /// list is empty (no connections from outside: kept, with the way to bring it by hand); one that lets in only some
    /// addresses is a step (add Gitberth's). High availability, read replicas and a free database's end are notes.
    /// </summary>
    internal static RenderStore Postgres(JsonElement pg, JsonElement? info, List<MoveNote> notes)
    {
        var id = pg.Text("id")!;
        var name = pg.Text("name") ?? id;
        var external = info?.Text("externalConnectionString") is { Length: > 0 } e ? e : null;
        var internalUrl = info?.Text("internalConnectionString");
        var listed = pg.TryGetProperty("ipAllowList", out var list) && list.ValueKind == JsonValueKind.Array;
        var allowed = pg.Items("ipAllowList").Select(a => a.Text("cidrBlock")).OfType<string>().ToList();
        var closed = listed && allowed.Count == 0;
        if (listed && allowed.Count > 0 && !allowed.Contains("0.0.0.0/0") && external is not null)
            notes.Add(Step($"Render's Postgres {name} lets in only the addresses on its access control list: add Gitberth's public address there (its Info › Networking on Render) before the move, or copying the data is refused."));
        var extras = new List<string>();
        if (pg.Flag("highAvailabilityEnabled") == true) extras.Add("high availability");
        if (pg.Items("readReplicas").Count() is var replicas and > 0) extras.Add($"{replicas} read replica{(replicas == 1 ? "" : "s")}");
        if (extras.Count > 0) notes.Add(Info($"Render ran {name} with {RenderFiles.Words(extras)}: here it's one database."));
        if (pg.Time("expiresAt") is { } expires)
            notes.Add(Info($"Render's free Postgres {name} expires on {expires.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}: move it in before then."));
        var url = closed || external is null ? null : MoveVariables.RequireSsl(external);
        var store = new MoveDatastore
        {
            Key = id,
            Kind = DatastoreKind.Postgres,
            Name = name,
            Version = pg.Text("version"),
            Url = url,
            Unreachable = closed
                ? $"Render's Postgres {name} takes no connections from outside (its access control list is empty), so Gitberth can't copy the data from here, and the apps here can't reach it either. " +
                  "Let Gitberth's public address in (its Info › Networking on Render) and read the project again, or make an empty database here and restore a backup into it by hand."
                : url is null ? $"Render didn't give {name}'s connection details to this key: type its external connection string here to copy the data, or keep it where it is."
                : null,
            Suggested = url is null ? DataChoice.Keep : DataChoice.Copy,
        };
        var hosts = new[] { MoveVariables.HostIn(external), MoveVariables.HostIn(internalUrl), (id + "-a").ToLowerInvariant() }.OfType<string>().Distinct().ToList();
        return new RenderStore(store, id, hosts, pg.Text("databaseUser") ?? UserOf(external ?? internalUrl), info?.Text("password"), pg.Text("databaseName") ?? MoveVariables.DatabaseName(external));
    }

    private static string? UserOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Split(':')[0] is { Length: > 0 } user ? Uri.UnescapeDataString(user) : null;

    /// <summary>
    /// The part of a Render Postgres or Key Value a variable holds: a connection string that names it (its internal or
    /// external host; a Key Value's ID), its host, or its password. Its user, database and port only by a well-known name
    /// (PGUSER, PGDATABASE, PGPORT…) and only when <paramref name="weak"/>: the caller asks those of the stores a service
    /// already uses.
    /// </summary>
    internal static DatastorePart? PartOf(RenderStore store, string key, string value, bool weak = false)
    {
        var v = value.Trim();
        if (v.Length == 0) return null;
        if (!weak)
        {
            if (MoveVariables.KindOfUrl(v) is { } kind)
                return kind == store.Store.Kind && (v.Contains(store.Id, StringComparison.OrdinalIgnoreCase)
                    || (MoveVariables.HostIn(v) is { } urlHost && store.Store.Kind == DatastoreKind.Postgres && store.Hosts.Contains(urlHost))) ? DatastorePart.Url : null;
            if (!v.Contains("://", StringComparison.Ordinal) && MoveVariables.HostIn(v) is { } host && v.Equals(host, StringComparison.OrdinalIgnoreCase) && store.Hosts.Contains(host))
                return DatastorePart.Host;
            if (store.Password is { Length: >= 8 } password && v == password) return DatastorePart.Password;
            return null;
        }
        if (store.Store.Kind != DatastoreKind.Postgres) return null;
        return MoveVariables.PostgresPart(key) switch
        {
            DatastorePart.User when v == store.User => DatastorePart.User,
            DatastorePart.Database when v == store.Database => DatastorePart.Database,
            // Render's Postgres listens on Postgres's own port, inside and out.
            DatastorePart.Port when v == "5432" => DatastorePart.Port,
            _ => null,
        };
    }

    // ---- variables ----

    /// <summary>
    /// Every service's variables: a value naming one of the databases is that database's (its part), one naming another
    /// service's private host is that service's; the env groups as shared variables, for the services that linked them.
    /// A static site's go to its build, which is where a site of files uses them.
    /// </summary>
    internal static void Variables(IReadOnlyList<ServiceRead> reads, IReadOnlyList<EnvGroup> groups, IReadOnlyList<RenderStore> stores, MoveProject project)
    {
        var hosts = reads.SelectMany(r => r.Service.PrivateHosts.Select(h => (Host: h, r.Service.Key))).ToList();

        // What a service's variable points at. Strong: a connection string, a host or a password of a database. Weak, once
        // every strong one is known: a user, database or port by its name, of a database the service already uses (or of
        // the only Postgres there is), else another service's private host.
        string? PointsAt(string serviceKey, string key, string value, bool weak)
        {
            var candidates = stores;
            if (weak)
            {
                var used = stores.Where(s => s.Store.UsedBy.Any(u => u.ServiceKey == serviceKey)).ToList();
                var postgres = stores.Where(s => s.Store.Kind == DatastoreKind.Postgres).ToList();
                candidates = used.Count > 0 ? used : postgres.Count == 1 ? postgres : [];
            }
            foreach (var store in candidates)
                if (PartOf(store, key, value, weak) is { } part)
                {
                    var use = new DatastoreUse(serviceKey, key, part);
                    if (!store.Store.UsedBy.Contains(use)) store.Store.UsedBy.Add(use);
                    return store.Store.Key;
                }
            return weak && MoveVariables.HostIn(value) is { } host && hosts.FirstOrDefault(h => h.Host == host && h.Key != serviceKey) is { Key: { } other } ? other : null;
        }

        // A database's address or password is secret, whatever its name (REDIS_URL with no password in it).
        bool Secret(string serviceKey, string key) =>
            stores.Any(s => s.Store.UsedBy.Any(u => u.ServiceKey == serviceKey && u.Variable == key && u.Part is DatastorePart.Url or DatastorePart.Password));

        foreach (var read in reads)
        {
            var key = read.Service.Key;
            var strong = read.Env.Select(e => PointsAt(key, e.Key, e.Value, weak: false)).ToList();
            var site = read.Service.Role == ServiceRole.Static;
            read.Service.Variables.AddRange(read.Env.Select((e, i) =>
            {
                var pointsAt = strong[i] ?? PointsAt(key, e.Key, e.Value, weak: true);
                return MoveVariables.Make(e.Key, e.Value, EnvScope.All, secret: Secret(key, e.Key), pointsAt: pointsAt, buildTime: site);
            }));
        }

        // The env groups: shared variables for the services that linked them; a service's own variable of the same name wins.
        var names = reads.ToDictionary(r => r.Service.Key, r => r.Service.Name, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group.SecretFiles.Count > 0) project.Notes.Add(RenderFiles.SecretFilesNote(group.SecretFiles, group.Name));
            if (group.Env is null)
            {
                project.Notes.Add(Info($"Render didn't show the env group {group.Name}'s variables to this key: if the apps need them, add them here."));
                continue;
            }
            var users = group.Users.Where(names.ContainsKey).ToList();
            var linked = users.Count == 0 ? "no service here linked" : $"{RenderFiles.Words(users.Select(u => names[u]).ToList())} linked";
            foreach (var (key, value) in group.Env)
            {
                // Each app that linked it uses what it names (a database it gets the new address of as its own variable).
                string? pointsAt = null;
                foreach (var user in users) pointsAt = PointsAt(user, key, value, weak: false) ?? PointsAt(user, key, value, weak: true) ?? pointsAt;
                var own = users.Where(u => reads.First(r => r.Service.Key == u).Env.Any(e => e.Key == key)).Select(u => names[u]).ToList();
                var note = $"From Render's env group {group.Name}, which {linked}." +
                    (own.Count > 0 ? $" {RenderFiles.Words(own)}'s own variable of this name wins over it, as on Render." : "");
                var shared = MoveVariables.Make(key, value, EnvScope.All, secret: users.Any(u => Secret(u, key)), pointsAt: pointsAt,
                    note: users.Count == 0 ? note + " It's left out unless you tick it." : note,
                    buildTime: users.Count > 0 && users.All(u => reads.First(r => r.Service.Key == u).Service.Role == ServiceRole.Static));
                shared.UsedBy.AddRange(users);
                // No users would mean every app's: one nothing linked is left out unless ticked.
                shared.Include = users.Count > 0;
                project.Shared.Add(shared);
            }
        }
        var brought = groups.Where(g => g.Env is { Count: > 0 }).Select(g => g.Name).ToList();
        if (brought.Count > 0)
            project.Notes.Add(Info($"Render's env {(brought.Count == 1 ? "group" : "groups")} {RenderFiles.Words(brought)} come{(brought.Count == 1 ? "s" : "")} over as Gitberth's shared variables, for the apps that linked {(brought.Count == 1 ? "it" : "them")}."));
        foreach (var store in stores.Where(s => s.Store.UsedBy.Count == 0))
            project.Notes.Add(Info($"No service here names {store.Store.Name} in its variables: it's made here only for an app you give it to."));
    }

    // ---- paging, queries, notes ----

    // Every page of a list: limit=100, then the last item's cursor, while pages come back full.
    private async Task<List<JsonElement>> ListAsync(string path, string wrapper, HostAccess access, string? gone, CancellationToken ct) =>
        await PagesAsync(path, wrapper, access, gone, optional: false, ct) ?? [];

    // A list not every workspace or key has: null when Render answers 400, 403 or 404.
    private Task<List<JsonElement>?> OptionalListAsync(string path, string wrapper, HostAccess access, CancellationToken ct) =>
        PagesAsync(path, wrapper, access, null, optional: true, ct);

    private async Task<List<JsonElement>?> PagesAsync(string path, string wrapper, HostAccess access, string? gone, bool optional, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var target = VercelSource.Query(path, $"limit={PageSize}", cursor is null ? null : "cursor=" + Uri.EscapeDataString(cursor));
            JsonElement answer;
            if (!optional) answer = await Api.GetAsync(target, access.Token, gone, ct);
            else if (await Api.GetOptionalAsync(target, access.Token, ct) is { } found) answer = found;
            else return page == 0 ? null : items;
            var list = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList() : [];
            items.AddRange(list.Select(e => Unwrap(e, wrapper)));
            cursor = list.Count > 0 ? list[^1].Text("cursor") : null;
            if (list.Count < PageSize || cursor is not { Length: > 0 } || !seen.Add(cursor)) break;
        }
        return items;
    }

    /// <summary>A list's item: Render wraps each in its kind ({"service": {…}, "cursor": "…"}); one that isn't wrapped as it is.</summary>
    internal static JsonElement Unwrap(JsonElement item, string wrapper) => item.Child(wrapper) ?? item;

    /// <summary>ownerId=… for the workspace picked; null for none (every one the key reaches).</summary>
    internal static string? OwnerQuery(string? owner) => owner is { Length: > 0 } o ? "ownerId=" + Uri.EscapeDataString(o) : null;

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
