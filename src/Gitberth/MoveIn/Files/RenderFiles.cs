using System.Globalization;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.MoveIn.Hosts;
using Gitberth.Security;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// Render's files in a repo, in Move in's model: render.yaml (a Blueprint). Its services become apps (a web service with
/// the static runtime a site, pserv a private web app, worker a worker, cron a scheduled command), with their repo, branch
/// and root directory, their build, start and pre-deploy commands, health check path, build filters, disk (a volume, made
/// empty), domains, a site's routes and headers (its routing); its databases and Key Value services become new, empty
/// databases; its env groups Gitberth's shared variables, for the services that take them (fromGroup). A variable that takes
/// a database's address or part (fromDatabase) is that database's; one that takes another service's host (fromService) is
/// that app's name here; one Render generates (generateValue) is a new random secret; one the dashboard asks for (sync:
/// false) a box to type it in. Pure: the file's text in, <see cref="HostFiles"/> out. <see cref="RenderSource"/> makes its
/// apps by the same rules (<see cref="RoleOf"/>, <see cref="Filters"/>, <see cref="AutoDeploy"/>, <see cref="Dockerfile"/>,
/// <see cref="Disk"/>, <see cref="ScaleNote"/>).
/// </summary>
public static class RenderFiles
{
    // ---- what Render's API and render.yaml share ----

    /// <summary>A service's role by the API's type (static_site, web_service, private_service, background_worker, cron_job); null for any other.</summary>
    public static ServiceRole? RoleOf(string? type) => type switch
    {
        "static_site" => ServiceRole.Static,
        "web_service" => ServiceRole.Web,
        "private_service" => ServiceRole.Private,
        "background_worker" => ServiceRole.Worker,
        "cron_job" => ServiceRole.Cron,
        _ => null,
    };

    /// <summary>A service's role by render.yaml's type (web, pserv, worker, cron; a web service of the static runtime is a site); null for any other (keyvalue is a datastore).</summary>
    public static ServiceRole? RoleOfYaml(string? type, string? runtime) => type switch
    {
        "web" => runtime == "static" ? ServiceRole.Static : ServiceRole.Web,
        "pserv" => ServiceRole.Private,
        "worker" => ServiceRole.Worker,
        "cron" => ServiceRole.Cron,
        _ => null,
    };

    /// <summary>What Render calls the kind: static site, web service, private service, background worker, cron job.</summary>
    internal static string KindWords(ServiceRole role) => role switch
    {
        ServiceRole.Static => "static site",
        ServiceRole.Private => "private service",
        ServiceRole.Worker => "background worker",
        ServiceRole.Cron => "cron job",
        _ => "web service",
    };

    /// <summary>A runtime as the pick list shows it (node → Node, docker → Docker); null for none.</summary>
    internal static string? RuntimeName(string? runtime) => runtime switch
    {
        null or "" or "static" => null,
        "node" => "Node",
        "python" => "Python",
        "ruby" => "Ruby",
        "go" => "Go",
        "elixir" => "Elixir",
        "rust" => "Rust",
        "docker" => "Docker",
        "image" => "an image",
        _ => Title(runtime),
    };

    /// <summary>The repo as a plain https URL: GitHub, GitLab or Bitbucket's own (Render reaches those), else any https one as it is; null for none.</summary>
    internal static string? Repo(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo)) return null;
        if (HerokuFiles.RepoUrl(repo) is { } known) return known;
        var r = repo.Trim();
        return r.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(r, UriKind.Absolute, out var uri) && uri.AbsolutePath.Trim('/').Contains('/')
            ? $"https://{uri.Authority}/{uri.AbsolutePath.Trim('/').RemoveSuffix(".git")}"
            : null;
    }

    /// <summary>
    /// Render's build filters as the app's Watch paths and Ignored paths: its paths are globs from the repo's root (src/**,
    /// *.md), one per line here, anchored to the root as Render reads them (/src/**, /*.md). A root directory with no paths
    /// of its own watches that folder, as Render deployed only for changes in it.
    /// </summary>
    internal static (string? Watch, string? Ignored) Filters(IEnumerable<string> paths, IEnumerable<string> ignoredPaths, string? folder)
    {
        static string? Lines(IEnumerable<string> globs)
        {
            var lines = globs.Select(g => g.Trim().Replace('\\', '/')).Where(g => g.Length > 0).Select(Anchored).Distinct(StringComparer.Ordinal).ToList();
            return lines.Count == 0 ? null : string.Join('\n', lines);
        }
        var watch = Lines(paths) ?? (folder is null ? null : "/" + folder);
        return (watch, Lines(ignoredPaths));
    }

    // A glob from the repo's root as a gitignore-style pattern anchored there (a pattern with no slash matches at any depth in gitignore).
    private static string Anchored(string glob)
    {
        while (glob.StartsWith("./", StringComparison.Ordinal)) glob = glob[2..];
        return glob.StartsWith('/') || glob.StartsWith("**", StringComparison.Ordinal) ? glob : "/" + glob;
    }

    /// <summary>
    /// Whether new commits deploy by themselves: autoDeployTrigger commit or checksPass (after the repo's checks pass, a note:
    /// here a push deploys at once), off (no); or the older autoDeploy (yes, no; true, false in render.yaml).
    /// </summary>
    internal static bool AutoDeploy(string? trigger, string? legacy, List<MoveNote> notes)
    {
        switch (trigger)
        {
            case "off":
                notes.Add(Info("Render's automatic deploys were off, so new commits didn't deploy by themselves: the app's automatic deploys are off here too."));
                return false;
            case "checksPass":
                notes.Add(Info("Render deployed a new commit once the repo's checks passed: here a push deploys it at once."));
                return true;
            case "commit":
                return true;
        }
        if (legacy is "no" or "false")
        {
            notes.Add(Info("Render's automatic deploys were off, so new commits didn't deploy by themselves: the app's automatic deploys are off here too."));
            return false;
        }
        return true;
    }

    /// <summary>A Docker service's Dockerfile, relative to the app's folder (Render writes it from the repo's root or the root directory); null for the usual ./Dockerfile.</summary>
    internal static string? Dockerfile(string? path, string? folder)
    {
        var file = NetlifyFiles.Output(path, folder);
        return file is null or "Dockerfile" ? null : file;
    }

    /// <summary>A Docker service's build context and command, which Gitberth doesn't take from the build settings: notes.</summary>
    internal static void DockerNotes(string? context, string? command, string? folder, List<MoveNote> notes)
    {
        // From the root directory, as the Dockerfile's path is (or from the repo's root when it starts with the root directory).
        var dir = NetlifyFiles.Output(context, folder);
        if (dir is not null)
            notes.Add(Info($"Render built its Docker image with {dir} as the build context: here it's the app's folder ({(folder is null ? "the repo's root" : folder)}). If its Dockerfile copies files from elsewhere, give the app that folder."));
        if (!string.IsNullOrWhiteSpace(command))
            notes.Add(Step($"Render started it with `{command.Trim()}` in place of its Dockerfile's CMD: set that as the app's Command in its settings here, as the repo's Dockerfile says how it starts."));
    }

    /// <summary>A disk as the app's volume, made empty: a note says its files are copied by hand.</summary>
    internal static MoveVolume? Disk(string? name, string? mountPath, long? sizeGb, List<MoveNote> notes)
    {
        if (string.IsNullOrWhiteSpace(mountPath)) return null;
        var size = sizeGb is > 0 and <= int.MaxValue ? (int)sizeGb : (int?)null;
        notes.Add(Step($"Render's disk{(string.IsNullOrWhiteSpace(name) ? "" : " " + name.Trim())} at {mountPath.Trim()}{(size is null ? "" : $" ({size} GB)")} comes over as an empty volume: " +
            "its files don't. Copy them by hand (from the service's shell on Render, then into the app's volume here) before the app needs them."));
        return new MoveVolume(mountPath.Trim(), size, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    /// <summary>How Render ran it: how many instances (or between how many it scaled), its plan, its region. Here an app runs once.</summary>
    internal static MoveNote? ScaleNote(long? instances, (long? Min, long? Max)? scaling, string? plan, string? region)
    {
        var how = scaling is ({ } min, { } max) ? $"scaled it between {min} and {max} instances"
            : instances is > 1 ? $"ran {instances} instances of it"
            : "ran it";
        var on = string.IsNullOrWhiteSpace(plan) ? "" : $" on the {Title(plan)} plan";
        var at = string.IsNullOrWhiteSpace(region) ? "" : $" in {Title(region)}";
        if (how == "ran it" && on.Length == 0 && at.Length == 0) return null;
        return Info($"Render {how}{on}{at}{(how == "ran it" ? "." : ": it runs once here.")}");
    }

    /// <summary>The secret files of a service or an env group: they don't come over, as Gitberth's variables aren't files. Never their contents.</summary>
    internal static MoveNote SecretFilesNote(IReadOnlyList<string> names, string? group = null) =>
        Cant($"{(names.Count == 1 ? "The secret file" : "The secret files")} {Words(names)}{(group is null ? "" : $" of the env group {group}")} " +
             $"{(names.Count == 1 ? "doesn't" : "don't")} come over: Gitberth's variables aren't files. Put {(names.Count == 1 ? "its" : "their")} contents in variables, or in a file the app reads from a volume.");

    /// <summary>A word as a name: oregon → Oregon, pro_plus → Pro Plus.</summary>
    internal static string Title(string word) =>
        string.Join(' ', word.Trim().Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    // ---- render.yaml ----

    /// <summary>
    /// What a repo's render.yaml says (null when the repo hasn't it): its services (at the top, ungrouped, and in each of its
    /// projects' environments, a name brought once), its databases and Key Value services, its env groups, and notes.
    /// </summary>
    public static HostFiles Read(string? renderYaml)
    {
        var files = new HostFiles();
        if (string.IsNullOrWhiteSpace(renderYaml)) return files;
        YamlMappingNode? root;
        try
        {
            root = ComposeYaml.Load(renderYaml).Documents.FirstOrDefault()?.RootNode as YamlMappingNode;
        }
        catch (YamlException)
        {
            root = null;
        }
        if (root is null)
        {
            files.Notes.Add(Cant("render.yaml isn't a Blueprint Gitberth can read (YAML with services, databases and envVarGroups), so nothing in it comes over."));
            return files;
        }

        // Where a Blueprint keeps its parts: at the top, ungrouped, and in each project's environments.
        var parts = new List<YamlMappingNode> { root };
        if (Map(root, "ungrouped") is { } ungrouped) parts.Add(ungrouped);
        foreach (var project in Seq(root, "projects").OfType<YamlMappingNode>())
            foreach (var environment in Seq(project, "environments").OfType<YamlMappingNode>())
                parts.Add(environment);

        var serviceNodes = new List<YamlMappingNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in parts.SelectMany(p => Seq(p, "services")).OfType<YamlMappingNode>())
        {
            if (Str(node, "name") is not { Length: > 0 } name) continue;
            if (!seen.Add(name))
            {
                files.Notes.Add(Info($"render.yaml has a second service called {name} (another environment's): only the first comes over."));
                continue;
            }
            serviceNodes.Add(node);
        }
        var serviceNames = serviceNodes.Where(n => !IsKeyValue(n)).Select(n => Str(n, "name")!).ToHashSet(StringComparer.Ordinal);

        // Databases and Key Value services: new, empty ones (the file has no data).
        var stores = new Dictionary<string, MoveDatastore>(StringComparer.Ordinal);
        string StoreKey(string name) => serviceNames.Contains(name) ? name + "-db" : name;
        foreach (var db in parts.SelectMany(p => Seq(p, "databases")).OfType<YamlMappingNode>())
        {
            if (Str(db, "name") is not { Length: > 0 } name || stores.ContainsKey(name)) continue;
            stores[name] = new MoveDatastore { Key = StoreKey(name), Kind = DatastoreKind.Postgres, Name = name, Version = Str(db, "postgresMajorVersion"), Suggested = DataChoice.Empty };
            var extras = new List<string>();
            if (Str(Map(db, "highAvailability"), "enabled") == "true") extras.Add("high availability");
            if (Seq(db, "readReplicas").Count() is var replicas and > 0) extras.Add(Count(replicas, "read replica"));
            if (extras.Count > 0) files.Notes.Add(Info($"render.yaml runs the database {name} with {Words(extras)}: here it's one database."));
        }
        foreach (var kv in serviceNodes.Where(IsKeyValue))
        {
            var name = Str(kv, "name")!;
            if (!stores.ContainsKey(name)) stores[name] = new MoveDatastore { Key = StoreKey(name), Kind = DatastoreKind.Redis, Name = name, Suggested = DataChoice.Empty };
        }

        // Env groups: Gitberth's shared variables, for the services that take them.
        var groups = new Dictionary<string, List<MoveVariable>>(StringComparer.Ordinal);
        foreach (var group in parts.SelectMany(p => Seq(p, "envVarGroups")).OfType<YamlMappingNode>())
        {
            if (Str(group, "name") is not { Length: > 0 } name || groups.ContainsKey(name)) continue;
            var variables = new List<MoveVariable>();
            foreach (var ev in Seq(group, "envVars").OfType<YamlMappingNode>())
                if (Plain(ev, $"From render.yaml's env group {name}.") is { } v) variables.Add(v);
            groups[name] = variables;
        }

        var services = new Dictionary<string, (MoveService Service, YamlMappingNode Node)>(StringComparer.Ordinal);
        foreach (var node in serviceNodes.Where(n => !IsKeyValue(n)))
        {
            var name = Str(node, "name")!;
            var type = Str(node, "type");
            var runtime = Str(node, "runtime") ?? Str(node, "env");
            if (RoleOfYaml(type, runtime) is not { } role)
            {
                files.Notes.Add(Cant($"render.yaml's {name} ({type ?? "no type"}) doesn't come over: Gitberth makes web services, private services, workers, cron jobs and static sites."));
                continue;
            }
            services[name] = (Service(node, name, role, runtime), node);
        }

        // Variables, now that every database, Key Value and service is known: each service's own values first (one Render
        // generates is made once), so another service can copy one (envVarKey).
        var own = new Dictionary<(string Service, string Key), MoveVariable>();
        foreach (var (name, (service, node)) in services)
            foreach (var ev in Seq(node, "envVars").OfType<YamlMappingNode>())
                if (Plain(ev, null, service.Role == ServiceRole.Static) is { } v) own.TryAdd((name, v.Key), v);
        foreach (var (name, (service, node)) in services)
        {
            foreach (var ev in Seq(node, "envVars").OfType<YamlMappingNode>())
            {
                if (Str(ev, "fromGroup") is { Length: > 0 } groupName)
                {
                    if (groups.TryGetValue(groupName, out var shared)) foreach (var v in shared) v.UsedBy.Add(name);
                    else service.Notes.Add(Cant($"render.yaml gives it the env group {groupName}, which it doesn't describe: add those variables here."));
                    continue;
                }
                if (Str(ev, "key") is { Length: > 0 } key && own.TryGetValue((name, key), out var plain)) service.Variables.AddRange(Scoped(plain, ev));
                else if (Variable(ev, name, service.Role, stores, services, own) is { } variable) service.Variables.Add(variable);
            }
            if (service.Variables.FirstOrDefault(v => v.Key == "NODE_VERSION")?.Value is { } nodeVersion)
                service.Build = service.Build with { NodeVersion = NetlifyFiles.NodeMajor(nodeVersion) };
        }

        files.Services.AddRange(services.Values.Select(s => s.Service));
        files.Datastores.AddRange(stores.Values);
        foreach (var (name, variables) in groups)
        {
            // No users would mean every app's: a group no service takes is left out unless ticked.
            if (variables.Count > 0 && variables[0].UsedBy.Count == 0)
            {
                files.Notes.Add(Info($"render.yaml's env group {name} isn't taken by any service it describes: its variables are left out unless you tick them."));
                foreach (var v in variables) v.Include = false;
            }
            files.Shared.AddRange(variables);
        }
        if (Map(root, "previews") is { } previews && Str(previews, "generation") is "automatic" or "manual")
            files.Notes.Add(Info("render.yaml makes preview environments of pull requests: the apps' previews here can take their place."));
        return files;
    }

    private static bool IsKeyValue(YamlMappingNode service) => Str(service, "type") is "keyvalue" or "redis";

    // One service of render.yaml's, without its variables.
    private static MoveService Service(YamlMappingNode node, string name, ServiceRole role, string? runtime)
    {
        var notes = new List<MoveNote>();
        var folder = VercelSource.Folder(Str(node, "rootDir"));
        var image = Str(Map(node, "image"), "url");
        var repo = Repo(Str(node, "repo"));
        var docker = runtime == "docker";
        var command = docker ? Str(node, "dockerCommand") : Str(node, "startCommand");
        if (image is not null && Map(Map(node, "image"), "creds") is not null)
            notes.Add(Step($"render.yaml pulls {image} with a registry login: add that registry's login in Settings › Registries so Gitberth can pull it too."));
        // A cron job's command is its schedule's.
        if (docker) DockerNotes(Str(node, "dockerContext"), role == ServiceRole.Cron ? null : command, folder, notes);

        string? routing = null;
        if (role == ServiceRole.Static)
        {
            var rules = Seq(node, "routes").OfType<YamlMappingNode>()
                .Select(r => new RenderRouting.Rule(Str(r, "type") ?? "", Str(r, "source") ?? "", Str(r, "destination") ?? "")).ToList();
            var headers = Seq(node, "headers").OfType<YamlMappingNode>()
                .Select(h => new RenderRouting.Header(Str(h, "path") ?? "", Str(h, "name") ?? "", Str(h, "value") ?? "")).ToList();
            var converted = RenderRouting.Convert(rules, headers);
            notes.AddRange(converted.Notes);
            routing = converted.Json;
            if (routing is not null) notes.Add(Info(RoutingNote));
        }

        var (watch, ignored) = Filters(Seq(Map(node, "buildFilter"), "paths").Select(Scalar).OfType<string>(),
            Seq(Map(node, "buildFilter"), "ignoredPaths").Select(Scalar).OfType<string>(), folder);
        var service = new MoveService
        {
            Key = name,
            Name = name,
            Role = role,
            // Without a repo of its own, a Blueprint's service is built from the Blueprint's repo: the review gives it.
            Code = image is not null ? new MoveCode(null, Image: image) : new MoveCode(repo, Branch: Str(node, "branch"), Folder: folder),
            Build = new BuildSettings
            {
                BuildCommand = Str(node, "buildCommand"),
                StartCommand = role is ServiceRole.Static or ServiceRole.Cron || docker ? null : command,
                OutputDirectory = role == ServiceRole.Static ? NetlifyFiles.Output(Str(node, "staticPublishPath"), folder) : null,
                DockerfilePath = docker ? Dockerfile(Str(node, "dockerfilePath"), folder) : null,
                Routing = routing,
            }.Normalized(),
            HealthPath = Str(node, "healthCheckPath") is { Length: > 0 } health ? health : null,
            ReleaseCommand = Str(node, "preDeployCommand"),
            AutoDeploy = AutoDeploy(Str(node, "autoDeployTrigger"), Str(node, "autoDeploy"), notes),
            WatchPaths = watch,
            IgnoredPaths = ignored,
            Instances = Long(Str(node, "numInstances")) is { } n and > 0 and <= int.MaxValue ? (int)n : null,
            Region = Str(node, "region"),
            Notes = notes,
        };
        // Other services reach it by its name on Render's private network (fromService host).
        if (role is not (ServiceRole.Static or ServiceRole.Cron)) service.PrivateHosts.Add(name);
        if (role == ServiceRole.Cron)
        {
            if (Str(node, "schedule") is { Length: > 0 } cron) service.Schedules.Add(new MoveSchedule(name, cron, command ?? ""));
            else notes.Add(Cant("render.yaml gives the cron job no schedule: add it as a scheduled command here."));
        }
        if (Map(node, "disk") is { } disk && Disk(Str(disk, "name"), Str(disk, "mountPath"), Long(Str(disk, "sizeGB")), notes) is { } volume)
            service.Volumes.Add(volume);
        var scaling = Map(node, "scaling");
        if (ScaleNote(Long(Str(node, "numInstances")), scaling is null ? null : (Long(Str(scaling, "minInstances")), Long(Str(scaling, "maxInstances"))),
                Str(node, "plan"), Str(node, "region")) is { } scale)
            notes.Add(scale);
        if (Str(node, "initialDeployHook") is { Length: > 0 } hook)
            notes.Add(Step($"render.yaml runs `{hook}` once, after the service's first deploy: run it once here, after the first deploy."));
        if (Seq(node, "ipAllowList").Any())
            notes.Add(Cant("render.yaml lets only some addresses reach it (ipAllowList): that doesn't come over. Cloudflare Access or Cloudflare's firewall can limit who reaches the app here."));
        Domains(Seq(node, "domains").Select(Scalar).OfType<string>(), role, service, notes);
        return service;
    }

    // render.yaml's domains: the first is the main one; Render serves the www or apex twin of each, sent to it.
    private static void Domains(IEnumerable<string> names, ServiceRole role, MoveService service, List<MoveNote> notes)
    {
        var listed = names.Select(n => n.Trim().TrimEnd('.').ToLowerInvariant()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (listed.Count == 0) return;
        if (role is not (ServiceRole.Web or ServiceRole.Static))
        {
            notes.Add(Info($"render.yaml gives it {Words(listed)}, but only web services and static sites take domains."));
            return;
        }
        foreach (var name in listed)
        {
            if (name.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{name} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            service.Domains.Add(new MoveDomain { Hostname = name, Main = service.Domains.Count == 0 });
        }
        foreach (var d in service.Domains.ToList())
            if (NetlifySource.Twin(d.Hostname) is { } twin && service.Domains.All(x => x.Hostname != twin))
                service.Domains.Add(new MoveDomain { Hostname = twin, RedirectTo = d.Hostname, Note = $"Render sent it to {d.Hostname} by itself." });
    }

    /// <summary>What a site's routing comes over as: the app's, used while the repo has no vercel.json of its own.</summary>
    public const string RoutingNote =
        "Render's redirect and rewrite rules and headers come over as the app's routing: they're used while the repo has no vercel.json of its own. With one, copy these rules into it.";

    // A variable with its value as render.yaml writes it (value, generateValue, sync: false); null for one that takes it from
    // elsewhere, or has no key.
    private static MoveVariable? Plain(YamlMappingNode ev, string? note = null, bool buildTime = false)
    {
        if (Str(ev, "key") is not { Length: > 0 } key) return null;
        if (Str(ev, "generateValue") == "true")
            return MoveVariables.Make(key, HerokuFiles.NewSecret(), secret: true, note: "A new random secret, as render.yaml has Render generate one.", buildTime: buildTime);
        if (Str(ev, "sync") == "false")
            return new MoveVariable
            {
                Key = key,
                Unreadable = true,
                Secret = Masking.IsSecretName(key),
                BuildTime = buildTime || EnvRules.IsBuildTimePrefix(key),
                Note = "render.yaml leaves its value to Render's dashboard (sync: false): type it here.",
            };
        if (Get(ev, "value") is YamlScalarNode { Value: { } value })
            return MoveVariables.Make(key, value, note: note, buildTime: buildTime);
        return null;
    }

    // A value of its own for previews (previewValue): production's and previews' apart; else the one variable, for both.
    private static IEnumerable<MoveVariable> Scoped(MoveVariable v, YamlMappingNode ev)
    {
        if (v.Unreadable || Str(ev, "previewValue") is not { } preview || preview == v.Value) return [v];
        MoveVariable In(EnvScope scope, string? value) => new()
        {
            Key = v.Key, Value = value, Scope = scope, Secret = v.Secret || Masking.IsSecret(v.Key, value ?? ""), BuildTime = v.BuildTime, Note = v.Note,
        };
        return [In(EnvScope.Production, v.Value), In(EnvScope.Preview, preview)];
    }

    // A service's variable that takes its value from a database (fromDatabase) or another service (fromService): every
    // service's own values are in <paramref name="own"/>.
    private static MoveVariable? Variable(YamlMappingNode ev, string serviceKey, ServiceRole role, IReadOnlyDictionary<string, MoveDatastore> stores,
        IReadOnlyDictionary<string, (MoveService Service, YamlMappingNode Node)> services, IReadOnlyDictionary<(string Service, string Key), MoveVariable> own)
    {
        var buildTime = role == ServiceRole.Static;
        if (Str(ev, "key") is not { Length: > 0 } key) return null;

        if (Map(ev, "fromDatabase") is { } fromDatabase)
        {
            var name = Str(fromDatabase, "name") ?? "";
            var property = Str(fromDatabase, "property") ?? "connectionString";
            if (stores.TryGetValue(name, out var db) && db.Kind == DatastoreKind.Postgres && DatabasePart(property) is { } part)
            {
                db.UsedBy.Add(new DatastoreUse(serviceKey, key, part));
                return Taken(key, db.Key, $"render.yaml takes it from the database {name} ({property}).", part is DatastorePart.Url or DatastorePart.Password, buildTime);
            }
            return Box(key, $"render.yaml takes it from the database {name} ({property}), which it doesn't describe: type its value here.", buildTime);
        }

        if (Map(ev, "fromService") is { } fromService)
        {
            var name = Str(fromService, "name") ?? "";
            var property = Str(fromService, "property");
            if (stores.TryGetValue(name, out var kv) && kv.Kind == DatastoreKind.Redis)
            {
                DatastorePart? part = property switch
                {
                    "connectionString" => DatastorePart.Url,
                    "host" => DatastorePart.Host,
                    "port" => DatastorePart.Port,
                    _ => null,
                };
                if (part is { } p)
                {
                    kv.UsedBy.Add(new DatastoreUse(serviceKey, key, p));
                    return Taken(key, kv.Key, $"render.yaml takes it from the Key Value {name} ({property}).", p == DatastorePart.Url, buildTime);
                }
                return Box(key, $"render.yaml takes it from the Key Value {name} ({property ?? Str(fromService, "envVarKey")}): type its value here.", buildTime);
            }
            if (!services.TryGetValue(name, out var target))
                return Box(key, $"render.yaml takes it from the service {name}, which it doesn't describe: type its value here.", buildTime);
            if (Str(fromService, "envVarKey") is { Length: > 0 } other)
                return own.TryGetValue((name, other), out var copied) && copied.Value is { } value
                    ? MoveVariables.Make(key, value, secret: copied.Secret, note: $"render.yaml copies it from {name}'s {other}.", buildTime: buildTime)
                    : Box(key, $"render.yaml copies it from {name}'s {other}, whose value it doesn't give: type it here.", buildTime);
            var port = own.TryGetValue((name, "PORT"), out var given) && Long(given.Value) is > 0 and < 65536 ? given.Value! : DefaultPort;
            var portNote = port == DefaultPort ? $" Render's default port is {DefaultPort}: if {name} listens on another one here, change it." : "";
            return property switch
            {
                "host" or "slug" => MoveVariables.Make(key, name, pointsAt: name, note: $"render.yaml gives it {name}'s {property}: here that's the app's name.", buildTime: buildTime),
                "hostport" => MoveVariables.Make(key, $"{name}:{port}", pointsAt: name, note: $"render.yaml gives it {name}'s host and port.{portNote}", buildTime: buildTime),
                "port" => MoveVariables.Make(key, port, note: $"render.yaml gives it {name}'s port.{portNote}", buildTime: buildTime),
                _ => Box(key, $"render.yaml takes it from the service {name} ({property ?? "no property"}): type its value here.", buildTime),
            };
        }
        return null;
    }

    /// <summary>The port Render gives a service that sets none (PORT).</summary>
    internal const string DefaultPort = "10000";

    // fromDatabase's properties as the part of the database's address they are.
    private static DatastorePart? DatabasePart(string property) => property switch
    {
        "connectionString" or "connectionPoolString" => DatastorePart.Url,
        "host" => DatastorePart.Host,
        "port" => DatastorePart.Port,
        "user" => DatastorePart.User,
        "password" => DatastorePart.Password,
        "database" => DatastorePart.Database,
        _ => null,
    };

    // A variable a database moved here fills in: no value of its own.
    private static MoveVariable Taken(string key, string store, string note, bool secret, bool buildTime) => new()
    {
        Key = key,
        PointsAt = store,
        Secret = secret || Masking.IsSecretName(key),
        BuildTime = buildTime || EnvRules.IsBuildTimePrefix(key),
        Note = note,
    };

    // A box to type a value in.
    private static MoveVariable Box(string key, string note, bool buildTime) => new()
    {
        Key = key,
        Unreadable = true,
        Secret = Masking.IsSecretName(key),
        BuildTime = buildTime || EnvRules.IsBuildTimePrefix(key),
        Note = note,
    };

    // ---- reading YAML ----

    private static YamlNode? Get(YamlMappingNode? map, string key)
    {
        if (map is null) return null;
        foreach (var (k, v) in map.Children)
            if (k is YamlScalarNode { Value: { } name } && name == key) return v;
        return null;
    }

    private static string? Scalar(YamlNode? node) => node is YamlScalarNode { Value: { } v } ? v : null;

    private static string? Str(YamlMappingNode? map, string key) => Scalar(Get(map, key));

    private static YamlMappingNode? Map(YamlMappingNode? map, string key) => Get(map, key) as YamlMappingNode;

    private static IEnumerable<YamlNode> Seq(YamlMappingNode? map, string key) => Get(map, key) is YamlSequenceNode list ? list.Children : [];

    private static long? Long(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    internal static string Words(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
