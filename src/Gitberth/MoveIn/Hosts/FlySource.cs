using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.MoveIn.Files;
using Gitberth.Security;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Fly.io's apps, read through its Machines API (api.machines.dev) with a token the owner pastes (an organization token:
/// fly tokens create org), and two things only Fly's GraphQL API (api.fly.io) says: the organizations a personal token
/// reaches, and the config the app was last deployed with (its fly.toml as Fly keeps it: the release command, the process
/// groups' commands as written). A Fly app is one project, and each of its process groups one Gitberth app, made from its
/// machines' config: the group's command, its environment (the plain values), the port its services send traffic to, its
/// HTTP check's path, its volumes; its regions and machine sizes are notes. A group with services is a web app (a private
/// one when the app has no public address: other apps reached it by app.internal or app.flycast), one without a worker, a
/// machine that runs on a schedule a scheduled command. Fly shows a secret's value only inside the app's machines, so env
/// runs once in one of them through the Machines API's exec (one Gitberth starts, and stops again, when none is running);
/// a token that may not run it (a read-only one) brings the secrets by name, for the owner to type. Certificates are its
/// domains. Fly doesn't know which repo the code is in (flyctl builds an image from a folder), so the review asks for it;
/// the processes, their commands and the release command come from the config Fly ran (a move with no token, A repository,
/// reads the repo's fly.toml instead). Fly's Postgres (a Fly Postgres app, or Managed Postgres) takes connections only from
/// Fly's private network: it becomes an empty database here, with the step to dump it through fly proxy and load it with
/// Import data.
/// </summary>
public sealed class FlySource(HttpClient http) : IMoveSource
{
    /// <summary>Fly's Machines API: the typed client's base address.</summary>
    public const string ApiBase = "https://api.machines.dev/";

    /// <summary>Fly's GraphQL API, on its own host: what the Machines API doesn't say (organizations, the deployed config).</summary>
    internal const string GraphUrl = "https://api.fly.io/graphql";

    /// <summary>How many apps, machines, certificates or volumes a page asks for.</summary>
    internal const int PageSize = 500;

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    internal HostApi Api { get; } = new(http, "Fly.io", Authorize);

    /// <summary>How a wait between runs in a machine (Fly takes about one a second) or for one to start is waited: tests record it.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Pause { get; set; } = (time, ct) => Task.Delay(time, ct);

    public HostKind Host => HostKind.Fly;
    public string Name => "Fly.io";
    // Fly makes organization tokens on its command line: its guide to them.
    public string? TokenPage => "https://fly.io/docs/flyctl/tokens-create-org/";
    public string TokenHelp =>
        "An organization token for the organization the apps are in: run fly tokens create org <organization> --expiry 1h (flyctl) and paste the whole line " +
        "it prints, FlyV1 and all. Fly shows secrets' values only inside the apps' machines, so Gitberth runs env once in one of each app's machines to bring " +
        "them over; it uses the token for this move only and forgets it. A read-only token (fly tokens create readonly) brings everything but the secrets' values.";

    /// <summary>What a secret whose value came from a machine says on the review.</summary>
    internal const string ReadNote = "Read inside one of the app's machines on Fly.io.";

    /// <summary>What a secret says when the token may not run a command in a machine (a read-only one).</summary>
    internal const string TokenNote = "Fly didn't let this token run a command in a machine: make an org token (How to get one, step 2) to bring secrets over.";

    /// <summary>How long to wait between runs in the same machine: Fly takes about one a second.</summary>
    internal static readonly TimeSpan ExecGap = TimeSpan.FromSeconds(1);

    private const string Gone = "The app is gone from Fly.io: it was deleted, or the token can't see it any more.";

    /// <summary>The machines Fly makes for a moment (a release command's, a console's, a test's): not part of the app.</summary>
    private static readonly HashSet<string> PassingGroups = new(StringComparer.Ordinal) { "fly_app_release_command", "fly_app_console", "fly_app_test_machine_command" };

    private const string OrganizationsQuery =
        "query Organizations($after: String) { organizations(first: 100, after: $after) { nodes { slug name type } pageInfo { hasNextPage endCursor } } }";

    private const string DeployedConfigQuery =
        "query DeployedConfig($appName: String!) { app(name: $appName) { currentReleaseUnprocessed { configDefinition } } }";

    /// <summary>
    /// A token as Fly takes it: one fly tokens create printed ("FlyV1 fm2_…", the prefix part of it; a macaroon pasted without
    /// it gets it back) under the FlyV1 scheme, anything else (fly auth token's) as a Bearer token.
    /// </summary>
    internal static void Authorize(HttpRequestMessage request, string token)
    {
        var t = token.Trim();
        if (t.StartsWith("FlyV1 ", StringComparison.OrdinalIgnoreCase)) t = t[6..].Trim();
        else if (!t.StartsWith("fm1", StringComparison.Ordinal) && !t.StartsWith("fm2", StringComparison.Ordinal))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
            return;
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("FlyV1", t);
    }

    // ---- organizations and apps ----

    /// <summary>An organization the token reaches: its slug (what the API takes), its name, whether it's the user's personal one.</summary>
    internal sealed record Org(string Slug, string Name, bool Personal);

    /// <summary>The organizations the token reaches, personal first; none to pick when it reaches one (an organization token's).</summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var orgs = await OrgsAsync(access, ct);
        if (orgs.Count < 2) return [];
        return orgs.OrderBy(o => o.Personal ? 0 : 1).ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .Select(o => new HostTeam(o.Slug, o.Personal ? $"{o.Name} (your personal organization)" : o.Name)).ToList();
    }

    /// <summary>
    /// The organizations a token reaches: an organization token names its own (Machines API, tokens/current); any other
    /// token's come from the GraphQL API. Neither answering is no refusal here: the apps' list says whether the token works.
    /// </summary>
    internal async Task<List<Org>> OrgsAsync(HostAccess access, CancellationToken ct)
    {
        var orgs = new List<Org>();
        var current = await QuietlyAsync(() => Api.GetOptionalAsync("v1/tokens/current", access.Token, ct));
        foreach (var t in current?.Items("tokens") ?? [])
            if (t.Text("org_slug") is { Length: > 0 } slug && orgs.All(o => o.Slug != slug))
                orgs.Add(new Org(slug, t.Text("organization") is { Length: > 0 } name ? name : slug, slug == "personal"));
        if (orgs.Count > 0) return orgs;

        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            if ((await GraphAsync(OrganizationsQuery, new JsonObject { ["after"] = after }, access, ct))?.Child("organizations") is not { } connection) break;
            foreach (var o in connection.Items("nodes"))
                if (o.Text("slug") is { Length: > 0 } slug && orgs.All(x => x.Slug != slug))
                    orgs.Add(new Org(slug, o.Text("name") is { Length: > 0 } name ? name : slug, o.Text("type") == "PERSONAL"));
            if (connection.Child("pageInfo") is not { } info || info.Flag("hasNextPage") != true || info.Text("endCursor") is not { Length: > 0 } cursor || cursor == after) break;
            after = cursor;
        }
        return orgs;
    }

    /// <summary>
    /// Every app of the organization picked, or of each one the token reaches when none is (its personal one when it says
    /// none), by name. Fly doesn't know an app's repo; the row says how many machines and volumes it has.
    /// </summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        List<string> slugs = access.Team is { Length: > 0 } team ? [team] : (await OrgsAsync(access, ct)).Select(o => o.Slug).ToList();
        if (slugs.Count == 0) slugs.Add("personal");
        var rows = new List<RemoteProject>();
        foreach (var slug in slugs)
        {
            string? cursor = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var path = $"v1/apps?org_slug={Uri.EscapeDataString(slug)}&limit={PageSize}" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
                var answer = await Api.GetAsync(path, access.Token, ct: ct);
                foreach (var a in answer.Items("apps"))
                    if (a.Text("name") is { Length: > 0 } name && rows.All(r => r.Id != name))
                        rows.Add(new RemoteProject(name, name, null, Detail(a)));
                if (answer.Text("next_cursor") is not { Length: > 0 } next || next == cursor) break;
                cursor = next;
            }
        }
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What the pick list says of an app: 2 machines, 1 volume; Suspended; Not deployed yet.</summary>
    internal static string Detail(JsonElement app)
    {
        var machines = app.Number("machine_count") ?? 0;
        var volumes = app.Number("volume_count") ?? 0;
        var what = machines == 0 ? "No machines" : Count(machines, "machine") + (volumes > 0 ? ", " + Count(volumes, "volume") : "");
        return app.Text("status") switch
        {
            "suspended" => "Suspended: " + what.ToLowerInvariant(),
            "pending" when machines == 0 => "Not deployed yet",
            _ => what,
        };
    }

    // ---- one app ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var key = Uri.EscapeDataString(projectId);
        var app = await Api.GetAsync($"v1/apps/{key}", access.Token, Gone, ct);
        var name = app.Text("name") ?? projectId;
        var org = app.Child("organization")?.Text("slug") ?? access.Team;
        var project = new MoveProject { Host = HostKind.Fly, Id = name, Name = name };

        var machines = (await PagesAsync($"v1/apps/{key}/machines", access, Gone, ct)).Where(Live).ToList();
        var deployed = (await GraphAsync(DeployedConfigQuery, new JsonObject { ["appName"] = name }, access, ct))
            ?.Child("app")?.Child("currentReleaseUnprocessed")?.Child("configDefinition") is { } definition ? FlyFiles.FromJson(definition) : null;
        var secrets = (await Api.GetOptionalAsync($"v1/apps/{key}/secrets", access.Token, ct))?.Items("secrets")
            .Select(s => s.Text("name")).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var ips = (await Api.GetOptionalAsync($"v1/apps/{key}/ip_assignments", access.Token, ct))?.Items("ips").ToList();
        var certificates = await CertificatesAsync(key, access, ct);
        var volumes = await QuietlyAsync(async () => await PagesAsync($"v1/apps/{key}/volumes", access, null, ct, optional: true)) ?? [];

        if (machines.Any(IsPostgres)) return PostgresApp(project, machines);

        // Where the code is: Fly doesn't say.
        var code = CodeOf(machines, project.Notes);

        // An app for each process group (its scheduled machines apart), from its machines' config.
        var groups = machines.Where(m => Schedule(m) is null).GroupBy(GroupOf).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var defaultGroup = FlyFiles.DefaultGroupOf(groups.Keys);
        bool Served(string g) => ConfigOf(Newest(groups[g])).Items("services").Any();
        var main = groups.Count == 0 ? null : groups.ContainsKey(defaultGroup) && Served(defaultGroup) ? defaultGroup : groups.Keys.Order(StringComparer.Ordinal).FirstOrDefault(Served) ?? defaultGroup;
        var commands = FlyFiles.Processes(deployed);
        var publicAddress = ips is null ? (bool?)null : ips.Any(IsPublic);
        var ownEnv = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (group, members) in groups.OrderBy(g => g.Key == main ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal))
            project.Services.Add(Service(name, group, group == main, groups.Count > 1, members, commands, publicAddress, code, volumes, ownEnv));
        foreach (var cron in Scheduled(name, machines.Where(m => Schedule(m) is not null).ToList(), groups.Keys, commands, code, ownEnv))
            project.Services.Add(cron);
        if (project.Services.Count == 0) NoMachines(project, name, deployed, code);

        // What only the deployed config says: the release command, the Dockerfile.
        var mainService = project.Services.FirstOrDefault(s => s.Role != ServiceRole.Cron);
        if (deployed is not null)
        {
            if (FlyFiles.ReleaseCommand(deployed) is { } release && mainService is not null && mainService.ReleaseCommand is null) mainService.ReleaseCommand = release;
            if (FlyFiles.Dockerfile(deployed) is { } dockerfile)
                foreach (var s in project.Services.Where(s => s.Code.Image is null)) s.Build = s.Build with { DockerfilePath = dockerfile };
        }
        else project.Notes.Add(Info("Fly didn't give the config the app was deployed with, so its release command (fly.toml's [deploy] release_command) isn't known here: the repo's fly.toml says it."));
        if (ownEnv.Count > 0)
            project.Notes.Add(Info($"Fly's own variables ({RenderFiles.Words(ownEnv.ToList())}) are left out: they say how it ran on Fly."));

        // Its databases, then every app's variables: the plain values and the secrets, their values read inside a machine.
        var clusters = org is null ? new List<Cluster>() : await ClustersAsync(org, name, access, ct);
        var values = secrets is { Count: > 0 } ? await SecretValuesAsync(name, machines, secrets, access, project.Notes, ct) : SecretValues.None;
        Variables(project, name, secrets ?? [], clusters, values);
        if (secrets is null) project.Notes.Add(Info("Fly didn't list the app's secrets to this token: add the ones the app needs to each app here."));

        Domains(project, name, certificates, publicAddress, mainService);
        return project;
    }

    // ---- process groups ----

    // A machine that's there (not one going or gone, nor one Fly made for a moment).
    private static bool Live(JsonElement machine) =>
        machine.Text("state") is not ("destroyed" or "destroying") && !PassingGroups.Contains(GroupOf(machine));

    /// <summary>The process group a machine runs (its fly_process_group metadata); app when it says none.</summary>
    internal static string GroupOf(JsonElement machine) =>
        ConfigOf(machine).Child("metadata")?.Text("fly_process_group") is { Length: > 0 } group ? group : FlyFiles.DefaultGroup;

    // A machine's config: as last made or updated, or the last one known when its host can't be reached.
    private static JsonElement ConfigOf(JsonElement machine) =>
        machine.Child("config") ?? machine.Child("incomplete_config") ?? default;

    // The machine a group's config is read from: the one changed last.
    private static JsonElement Newest(IReadOnlyList<JsonElement> machines) =>
        machines.OrderByDescending(m => m.Time("updated_at") ?? m.Time("created_at") ?? DateTime.MinValue).First();

    // How often a machine runs on its own (hourly, daily, weekly, monthly); null for one that runs all the time.
    private static string? Schedule(JsonElement machine) => ConfigOf(machine).Text("schedule") is { Length: > 0 } s ? s.Trim().ToLowerInvariant() : null;

    /// <summary>
    /// One process group as an app: web (private without a public address) when its machines have services, a worker when
    /// they haven't; its command (the deployed config's line for it, else its machines' own), port, health path, volumes,
    /// how many machines of it ran where and how big (a note).
    /// </summary>
    private static MoveService Service(string app, string group, bool main, bool several, IReadOnlyList<JsonElement> machines, IReadOnlyDictionary<string, string> commands,
        bool? publicAddress, MoveCode code, IReadOnlyList<JsonElement> volumes, SortedSet<string> ownEnv)
    {
        var config = ConfigOf(Newest(machines));
        var services = config.Items("services").ToList();
        var web = services.Count > 0;
        var notes = new List<MoveNote>();
        var command = commands.GetValueOrDefault(group) ?? CommandOf(config);
        var service = new MoveService
        {
            Key = group,
            Name = FlyFiles.AppName(app, group, main),
            Role = !web ? ServiceRole.Worker : publicAddress == false ? ServiceRole.Private : ServiceRole.Web,
            Code = code,
            Build = new BuildSettings { StartCommand = command, Process = command is null ? null : group }.Normalized(),
            Port = web ? WebPort(services) : null,
            HealthPath = web ? HealthPath(services, config) : null,
            Instances = machines.Count,
            Region = Regions(machines).FirstOrDefault(),
            Notes = notes,
        };
        if (web) service.PrivateHosts.AddRange(FlyFiles.PrivateHosts(app, group, several, main));
        if (service.Role == ServiceRole.Private)
            notes.Add(Info($"The app has no public address on Fly: other apps reached it by {RenderFiles.Words(service.PrivateHosts)}. Here it's a private app, which other apps reach by its name."));
        if (ScaleNote(machines) is { } scale) notes.Add(scale);
        foreach (var mount in config.Items("mounts"))
        {
            // The volume's own record has its size and name when the mount doesn't say them.
            var listed = volumes.FirstOrDefault(v => v.Text("id") is { Length: > 0 } id && id == mount.Text("volume"));
            var size = mount.Number("size_gb") ?? (listed.ValueKind == JsonValueKind.Object ? listed.Number("size_gb") : null);
            var volumeName = mount.Text("name") ?? (listed.ValueKind == JsonValueKind.Object ? listed.Text("name") : null) ?? mount.Text("volume");
            if (FlyFiles.Volume(mount.Text("path"), (int?)size, volumeName, notes) is { } volume) service.Volumes.Add(volume);
        }
        if (web && services.Any(s => s.Text("autostop") is "stop" or "suspend" || s.Flag("autostop") == true)) notes.Add(Info(FlyFiles.AutoStopNote));
        foreach (var other in services.Where(s => !IsHttp(s)))
            notes.Add(Cant($"Fly took traffic on {PortsWords(other)} for it ({other.Text("protocol") ?? "tcp"}): an app here takes web traffic from the internet, so that doesn't come over. Open the port in the app's settings for the LAN if it's needed."));
        notes.AddRange(MachineNotes(config));
        foreach (var (k, v) in EnvOf(config, ownEnv)) service.Variables.Add(MoveVariables.Make(k, v));
        return service;
    }

    // The command a machine runs in place of its image's: init's exec, or its entrypoint and cmd; null for the image's own.
    private static string? CommandOf(JsonElement config)
    {
        var init = config.Child("init");
        if (init is null) return null;
        var exec = init.Value.Texts("exec");
        if (exec.Count > 0) return FlyFiles.Shell(exec);
        var words = init.Value.Texts("entrypoint").Concat(init.Value.Texts("cmd")).ToList();
        return words.Count > 0 ? FlyFiles.Shell(words) : null;
    }

    // The port a group's services send traffic to: the one that takes web traffic (an http or tls handler), else the first.
    private static int? WebPort(IReadOnlyList<JsonElement> services) =>
        services.Where(IsHttp).Concat(services).Select(s => s.Number("internal_port")).Where(p => p is > 0 and < 65536).Select(p => (int?)p).FirstOrDefault()
        ?? FlyFiles.DefaultPort;

    // A service that takes web traffic: one of its ports has an http or tls handler.
    private static bool IsHttp(JsonElement service) =>
        service.Text("protocol") is null or "tcp" && service.Items("ports").Any(p => p.Texts("handlers").Any(h => h is "http" or "tls"));

    private static string PortsWords(JsonElement service)
    {
        var ports = service.Items("ports").Select(p => p.Number("port") is { } port ? port.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : p.Number("start_port") is { } start ? $"{start}-{p.Number("end_port")}" : null).OfType<string>().ToList();
        return ports.Count == 0 ? $"its port {service.Number("internal_port")}" : ports.Count == 1 ? $"port {ports[0]}" : $"ports {RenderFiles.Words(ports)}";
    }

    // The path of the first HTTP check: its services' checks, else the machine's own checks.
    private static string? HealthPath(IReadOnlyList<JsonElement> services, JsonElement config)
    {
        var checks = services.Where(IsHttp).Concat(services).SelectMany(s => s.Items("checks"))
            .Concat(config.Child("checks") is { } named ? named.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Object) : Enumerable.Empty<JsonElement>());
        return checks.Where(c => c.Text("type") == "http").Select(c => c.Text("path")).FirstOrDefault(p => p is not null && p.StartsWith('/'));
    }

    // The regions machines ran in, most machines first.
    private static List<string> Regions(IEnumerable<JsonElement> machines) =>
        machines.Select(m => m.Text("region")).OfType<string>().Where(r => r.Length > 0).GroupBy(r => r)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).ToList();

    /// <summary>How many machines of it Fly ran, where, and how big (shared-cpu-1x, 512 MB): here an app runs once.</summary>
    private static MoveNote? ScaleNote(IReadOnlyList<JsonElement> machines)
    {
        var regions = Regions(machines);
        var guest = ConfigOf(Newest(machines)).Child("guest");
        var size = guest?.Number("cpus") is { } cpus ? $"{guest.Value.Text("cpu_kind") ?? "shared"}-cpu-{cpus}x" : null;
        var memory = guest?.Number("memory_mb") is { } mb ? $"{mb} MB" : null;
        var sized = size is null && memory is null ? "" : $" ({string.Join(", ", new[] { size, memory }.OfType<string>())})";
        var where = regions.Count == 0 ? "" : $" in {RenderFiles.Words(regions)}";
        var how = machines.Count == 1 ? "one machine" : $"{machines.Count} machines";
        return sized.Length == 0 && where.Length == 0 && machines.Count == 1 ? null
            : Info($"Fly ran {how} of it{where}{sized}{(machines.Count > 1 ? ": it runs once here." : ".")}");
    }

    // What a machine's config holds that doesn't come over: files Fly served itself, files written in, other containers.
    private static IEnumerable<MoveNote> MachineNotes(JsonElement config)
    {
        foreach (var s in config.Items("statics"))
            if (s.Text("url_prefix") is { Length: > 0 } prefix) yield return Cant(FlyFiles.StaticsNote(s.Text("guest_path"), prefix, "Fly's config"));
        var files = config.Items("files").Select(f => f.Text("guest_path")).OfType<string>().ToList();
        if (files.Count > 0) yield return Cant(FlyFiles.FilesNote(files, "Fly's config"));
        var containers = config.Items("containers").Select(c => c.Text("name")).OfType<string>().ToList();
        if (containers.Count > 1)
            yield return Cant($"Fly ran several containers in each machine ({RenderFiles.Words(containers)}): an app here is one container, so only the machine's own image comes over.");
    }

    // A machine's plain environment, without Fly's own variables (FLY_PROCESS_GROUP, PRIMARY_REGION), which are listed.
    private static List<(string Key, string Value)> EnvOf(JsonElement config, SortedSet<string> ownEnv)
    {
        var list = new List<(string, string)>();
        if (config.Child("env") is not { } env) return list;
        foreach (var p in env.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String) continue;
            if (p.Name.StartsWith("FLY_", StringComparison.Ordinal) || p.Name == "PRIMARY_REGION")
            {
                ownEnv.Add(p.Name);
                continue;
            }
            list.Add((p.Name, p.Value.GetString()!));
        }
        return list;
    }

    /// <summary>
    /// The machines that run on a schedule (fly machine run --schedule): each group, interval and command a scheduled
    /// command. Fly's intervals count from when the machine was made, so here they run at the start of the hour, day, week
    /// or month (UTC).
    /// </summary>
    private static List<MoveService> Scheduled(string app, IReadOnlyList<JsonElement> machines, IEnumerable<string> groupKeys, IReadOnlyDictionary<string, string> commands,
        MoveCode code, SortedSet<string> ownEnv)
    {
        var taken = groupKeys.ToHashSet(StringComparer.Ordinal);
        var services = new List<MoveService>();
        foreach (var set in machines.GroupBy(m => (Group: GroupOf(m), Every: Schedule(m)!, Command: CommandOf(ConfigOf(m)))))
        {
            var (group, every, command) = set.Key;
            var key = group == FlyFiles.DefaultGroup ? every : $"{group}-{every}";
            for (var n = 2; !taken.Add(key); n++) key = $"{(group == FlyFiles.DefaultGroup ? every : $"{group}-{every}")}-{n}";
            command ??= commands.GetValueOrDefault(group);
            var notes = new List<MoveNote>();
            var cron = every switch
            {
                "hourly" => "0 * * * *",
                "daily" => "0 0 * * *",
                "weekly" => "0 0 * * 0",
                "monthly" => "0 0 1 * *",
                _ => null,
            };
            var service = new MoveService
            {
                Key = key,
                Name = $"{app}-{key}",
                Role = ServiceRole.Cron,
                Code = code,
                Instances = set.Count(),
                Region = Regions(set).FirstOrDefault(),
                Notes = notes,
            };
            if (cron is null)
                notes.Add(Cant($"Fly ran it on a schedule it calls {every}, which Gitberth doesn't know: add it as a scheduled command here."));
            else
            {
                service.Schedules.Add(new MoveSchedule(key, cron, command ?? ""));
                notes.Add(Info($"Fly ran it {every}, counting from when its machine was made: here it runs at {CronWords(every)} (UTC). Change the time on the review if it matters."));
            }
            if (command is null) notes.Add(Step("Fly ran its image's own command on the schedule: give that command here, as a scheduled command runs one."));
            foreach (var (k, v) in EnvOf(ConfigOf(Newest(set.ToList())), ownEnv)) service.Variables.Add(MoveVariables.Make(k, v));
            services.Add(service);
        }
        return services;
    }

    private static string CronWords(string every) => every switch
    {
        "hourly" => "the start of every hour",
        "daily" => "midnight every day",
        "weekly" => "midnight every Sunday",
        _ => "midnight on the first of every month",
    };

    // An app with no machines (never deployed, or every machine gone): what its deployed config says, else one web app.
    private static void NoMachines(MoveProject project, string name, Dictionary<string, object?>? deployed, MoveCode code)
    {
        project.Notes.Add(Info("Fly has no machines for the app (it was never deployed, or they were all destroyed): it comes over as its deployed config describes it."));
        var files = deployed is null ? null : FlyFiles.FromConfig(deployed, name, "Fly's deployed config");
        if (files is null || files.Services.Count == 0)
        {
            project.Services.Add(new MoveService { Key = FlyFiles.DefaultGroup, Name = name, Code = code });
            return;
        }
        foreach (var s in files.Services)
        {
            if (s.Code.Image is null) s.Code = code;
            project.Services.Add(s);
        }
        project.Notes.AddRange(files.Notes);
    }

    // ---- where the code is ----

    /// <summary>
    /// The code: an image from Fly's own registry was built by flyctl from a folder, so the review asks for the repo (built as
    /// New app builds it); any other image (Docker Hub's, GHCR's) comes over as an image app.
    /// </summary>
    private static MoveCode CodeOf(IReadOnlyList<JsonElement> machines, List<MoveNote> notes)
    {
        var newest = machines.Count == 0 ? (JsonElement?)null : Newest(machines);
        var image = newest is { } m ? ConfigOf(m).Text("image") : null;
        var source = newest?.Child("image_ref")?.Child("labels")?.Text("org.opencontainers.image.source");
        if (image is not null && !IsFlys(image, newest!.Value))
        {
            notes.Add(Info($"Fly ran the image {image}: it comes over as an image app. Give it a repo instead to build it from code."));
            return new MoveCode(null, Image: image);
        }
        notes.Add(Info("Fly.io doesn't know which repo the code is in: flyctl built " + (image is null ? "the app's image" : $"its image ({image})") +
            " from a folder and pushed it. Give each app the repo it's built from: it's built as New app would (with the repo's Dockerfile when it has one), and its processes and release command come from the config Fly ran." +
            (HerokuFiles.RepoUrl(source) is { } repo ? $" The image's label names {repo}: if the code is there, give that." : "")));
        return new MoveCode(null);
    }

    // An image in Fly's own registry (registry.fly.io), which only Fly's tokens pull.
    private static bool IsFlys(string image, JsonElement machine)
    {
        if (machine.Child("image_ref")?.Text("registry") is { Length: > 0 } registry) return IsFlyHost(registry);
        var first = image.Split('/')[0];
        return image.Contains('/') && (first.Contains('.') || first.Contains(':')) && IsFlyHost(first);
    }

    private static bool IsFlyHost(string host) =>
        host.Equals("registry.fly.io", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".fly.io", StringComparison.OrdinalIgnoreCase);

    // ---- Postgres ----

    /// <summary>A machine of a Fly Postgres app (flyctl's postgres images, or Fly's own mark on them).</summary>
    private static bool IsPostgres(JsonElement machine)
    {
        if (ConfigOf(machine).Child("metadata")?.Text("fly-managed-postgres") == "true") return true;
        var repository = machine.Child("image_ref")?.Text("repository") ?? ConfigOf(machine).Text("image") ?? "";
        return repository.Contains("flyio/postgres", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What can't be copied from Fly's Postgres: it's on Fly's private network only.</summary>
    internal const string PrivatePostgres =
        "Fly's Postgres takes connections only from Fly's private network, so Gitberth can't copy the data from here: it's made empty, and the step says how to load a dump of it.";

    /// <summary>The step that copies a Fly Postgres by hand: a tunnel, pg_dump through it, the dump into Import data.</summary>
    internal static string DumpStep(string what, string tunnel, string? urlFrom) =>
        $"Copy {what}'s data by hand: on a computer with flyctl, open a tunnel to it ({tunnel}), then run pg_dump --format=custom --no-owner --no-acl " +
        "against localhost through that port, with the database's user and password" + (urlFrom is null ? "" : $" ({urlFrom})") +
        ". Then upload the dump with Import data on the new database here, before the app's first deploy needs it.";

    // A Fly Postgres app itself: one database, made empty, with the step to copy its data.
    private static MoveProject PostgresApp(MoveProject project, IReadOnlyList<JsonElement> machines)
    {
        var tag = machines.Select(m => m.Child("image_ref")?.Text("tag") ?? Tag(ConfigOf(m).Text("image"))).FirstOrDefault(t => t is not null);
        project.Datastores.Add(new MoveDatastore
        {
            Key = project.Name,
            Kind = DatastoreKind.Postgres,
            Name = project.Name,
            Version = Major(tag),
            Unreachable = PrivatePostgres,
            Suggested = DataChoice.Empty,
        });
        project.Notes.Add(Info($"{project.Name} is a Fly Postgres app: it comes over as a database, not as an app. An app that used it brings its own database " +
            "over when it moves in (its DATABASE_URL): if you move that one in too, leave this one out."));
        project.Notes.Add(Step(DumpStep(project.Name, $"fly proxy 15432:5432 -a {project.Name}", "the ones in an app's DATABASE_URL that used it")));
        if (machines.Count > 1) project.Notes.Add(Info($"Fly ran it on {machines.Count} machines (a primary and its replicas): here it's one database."));
        return project;
    }

    private static string? Tag(string? image)
    {
        if (image is null) return null;
        var at = image.IndexOf('@');
        var name = at < 0 ? image : image[..at];
        var colon = name.LastIndexOf(':');
        return colon > name.LastIndexOf('/') ? name[(colon + 1)..] : null;
    }

    // A tag's major version: 15.6 → 15, 16 → 16; null for one that isn't a version.
    private static string? Major(string? tag)
    {
        var t = (tag ?? "").TrimStart('v');
        var end = 0;
        while (end < t.Length && char.IsAsciiDigit(t[end])) end++;
        return end is > 0 and <= 3 ? t[..end] : null;
    }

    /// <summary>A Managed Postgres cluster an app is attached to, with its major version when Fly says it.</summary>
    internal sealed record Cluster(string Id, string Name, string? Version);

    // The organization's Managed Postgres clusters this app is attached to.
    private async Task<List<Cluster>> ClustersAsync(string org, string app, HostAccess access, CancellationToken ct)
    {
        var answer = await Api.GetOptionalAsync($"v1/postgres?org_slug={Uri.EscapeDataString(org)}", access.Token, ct);
        var clusters = new List<Cluster>();
        foreach (var c in answer?.Items("data") ?? [])
        {
            if (c.Text("id") is not { Length: > 0 } id || c.Text("deleted_at") is { Length: > 0 } || c.Text("status") is "deleting" or "deleted") continue;
            if (!c.Items("attached_apps").Any(a => string.Equals(a.Text("name"), app, StringComparison.Ordinal))) continue;
            var detail = await Api.GetOptionalAsync($"v1/postgres/{Uri.EscapeDataString(id)}", access.Token, ct);
            clusters.Add(new Cluster(id, c.Text("name") ?? id, detail?.Child("data")?.Text("pg_major_version")));
        }
        return clusters;
    }

    // ---- secrets' values, read inside a machine ----

    /// <summary>
    /// The secrets' values read inside one of the app's machines, and why the others weren't: <see cref="Failure"/> when the
    /// read itself didn't go (the start of each one's note; <see cref="TokenNote"/> whole), else a secret missing from the
    /// machine's environment.
    /// </summary>
    internal sealed record SecretValues(IReadOnlyDictionary<string, string> Values, string? Failure)
    {
        public static SecretValues None { get; } = new(new Dictionary<string, string>(), null);

        public static SecretValues Failed(string why) => new(new Dictionary<string, string>(), why);

        /// <summary>Why a secret's value isn't here, as its note starts.</summary>
        public string Why(string secret) =>
            Failure ?? "The app's machine on Fly.io didn't have it in its environment (a secret set after the machine started, or one only staged)";
    }

    // How a secret's missing note starts when the read didn't go.
    private const string OnlyInside = "Fly shows a secret's value only inside the app's machines, and ";

    /// <summary>
    /// The secrets' values, from inside one of the app's machines that's already running (Machines API exec): env -0 there
    /// (NUL between entries, so a value may hold = or a new line), else printenv for each secret; only the secrets' names
    /// are kept. A machine that takes web traffic is asked first. Gitberth never starts, stops or changes a machine (the
    /// owner: copying a project out never builds or changes anything on the old host): with none running, the secrets are
    /// left to paste or type, and the note says so. A token that may not run a command (a read-only one) leaves them too.
    /// </summary>
    private async Task<SecretValues> SecretValuesAsync(string app, IReadOnlyList<JsonElement> machines, IReadOnlyList<string> secrets, HostAccess access,
        List<MoveNote> notes, CancellationToken ct)
    {
        var appKey = Uri.EscapeDataString(app);
        static bool Web(JsonElement m) => ConfigOf(m).Items("services").Any();
        var always = machines.Where(m => Schedule(m) is null && m.Text("id") is { Length: > 0 }).OrderByDescending(Web).ToList();
        if (always.Count == 0) return SecretValues.Failed(OnlyInside + "the app has no machine to read them in");
        var running = always.FirstOrDefault(m => m.Text("state") == "started");
        if (running.ValueKind != JsonValueKind.Object)
            return SecretValues.Failed(OnlyInside + "none is running (Gitberth never starts or changes one)");
        var path = $"v1/apps/{appKey}/machines/{Uri.EscapeDataString(running.Text("id")!)}";
        try
        {
            return await EnvAsync(path, secrets, access, ct);
        }
        catch (HostRefusedException ex)
        {
            return SecretValues.Failed(OnlyInside + $"running env in one failed ({ex.Message.Trim().TrimEnd('.')})");
        }
    }

    // env -0 in the machine; when that isn't taken (an env without -0, an answer too big for Fly), printenv for each secret.
    private async Task<SecretValues> EnvAsync(string path, IReadOnlyList<string> secrets, HostAccess access, CancellationToken ct)
    {
        var env = await ExecAsync(path, ["env", "-0"], access, ct);
        if (env.Status is 401 or 403) return SecretValues.Failed(TokenNote);
        if (env.Ok && env.Exit == 0 && EnvZero(env.Stdout, secrets) is { } all) return new SecretValues(all, null);
        // An env that didn't take -0, or an answer too big for Fly (413): printenv, one secret at a time. Anything else failed.
        if (!env.Ok && env.Status != 413) return SecretValues.Failed(OnlyInside + $"running env in one failed ({Said(env.Answer)})");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var secret in secrets)
        {
            // Fly takes about one command a second in a machine.
            await Pause(ExecGap, ct);
            var one = await ExecAsync(path, ["printenv", secret], access, ct);
            if (one.Status is 401 or 403) return new SecretValues(values, TokenNote);
            if (!one.Ok) return new SecretValues(values, OnlyInside + $"running printenv in one failed ({Said(one.Answer)})");
            if (one.Exit is 126 or 127) return new SecretValues(values, OnlyInside + "its machine has no env or printenv command to read them with");
            // printenv ends the value with a new line of its own; 1 is a name it doesn't have.
            if (one.Exit == 0) values[secret] = one.Stdout.EndsWith('\n') ? one.Stdout[..^1] : one.Stdout;
        }
        return new SecretValues(values, null);
    }

    /// <summary>
    /// The secrets' values in env -0's output: NAME=value entries with a NUL after each, the value everything after the first
    /// = (an = or a new line in it is its own); only the names asked. Null when there's no NUL in it (an env that didn't take
    /// -0 prints lines, which a value with a new line would break).
    /// </summary>
    internal static Dictionary<string, string>? EnvZero(string stdout, IReadOnlyCollection<string> secrets)
    {
        if (!stdout.Contains('\0')) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in stdout.Split('\0'))
        {
            var eq = entry.IndexOf('=');
            if (eq > 0 && secrets.Contains(entry[..eq])) values[entry[..eq]] = entry[(eq + 1)..];
        }
        return values;
    }

    /// <summary>A command run in a machine: Fly's answer's status, and for a 2xx, the command's exit code and output.</summary>
    private sealed record Ran(HostAnswer Answer, int Exit, string Stdout)
    {
        public int Status => Answer.Status;
        public bool Ok => Answer.Status is >= 200 and < 300;
    }

    // POST .../exec with the command as its words (run as it is, no shell), the way the Machines API takes it.
    private async Task<Ran> ExecAsync(string path, string[] command, HostAccess access, CancellationToken ct)
    {
        var body = new JsonObject { ["command"] = new JsonArray(command.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()) }.ToJsonString();
        var answer = await Api.AnswerAsync(HttpMethod.Post, path + "/exec", access.Token, () => new StringContent(body, Encoding.UTF8, "application/json"), ct);
        if (answer.Status is < 200 or >= 300) return new Ran(answer, -1, "");
        // Fly leaves exit_code out when it's 0; a command a signal ended has its signal instead.
        var exit = answer.Body.Number("exit_code") ?? (answer.Body.Number("exit_signal") is > 0 ? -1 : 0);
        return new Ran(answer, (int)exit, answer.Body.Text("stdout") ?? "");
    }

    // Fly's own words for a refusal (its error), with any secret in them hidden; else its status.
    private static string Said(HostAnswer answer)
    {
        var message = answer.Body.Text("error") ?? answer.Body.Text("message");
        if (message is not { Length: > 0 } m) return $"it answered {answer.Status}";
        var masked = Masking.Text(m.Trim());
        return masked.Length <= 200 ? masked : masked[..200] + "…";
    }

    // ---- variables ----

    /// <summary>
    /// The app's databases, then each app's variables: its plain values and the secrets read inside a machine (one naming a
    /// database's or another app's private address points at it), and the secrets that couldn't be read, by name, for the
    /// owner to type (one that holds a database's address it's given by the database made here). A Managed Postgres the app
    /// is attached to is its DATABASE_URL's; with no such cluster, a DATABASE_URL secret that couldn't be read is taken as a
    /// Fly Postgres's (Fly's usual), made empty here too.
    /// </summary>
    private static void Variables(MoveProject project, string app, IReadOnlyList<string> secrets, IReadOnlyList<Cluster> clusters, SecretValues read)
    {
        var keys = project.Services.Select(s => s.Key).ToList();
        var urlSecrets = secrets.Where(s => MoveVariables.PostgresPart(s) == DatastorePart.Url).ToList();
        var stores = project.Datastores;

        // Managed Postgres: Fly attaches a cluster under DATABASE_URL.
        foreach (var cluster in clusters)
        {
            var store = new MoveDatastore
            {
                Key = "mpg-" + cluster.Id, Kind = DatastoreKind.Postgres, Name = cluster.Name, Version = cluster.Version, Unreachable = PrivatePostgres, Suggested = DataChoice.Empty,
            };
            var variable = stores.Count == 0 ? urlSecrets.FirstOrDefault(s => s == "DATABASE_URL") ?? urlSecrets.FirstOrDefault() : null;
            if (variable is not null) store.UsedBy.AddRange(keys.Select(k => new DatastoreUse(k, variable)));
            stores.Add(store);
            project.Notes.Add(Step(DumpStep($"the Managed Postgres {cluster.Name}", $"fly mpg proxy {cluster.Name}", variable is null ? null : $"the ones in {variable}: fly ssh console -a {app} -C \"printenv {variable}\" shows it")));
        }

        // Plain values and the secrets read, each app's (a secret wins over a plain value of its name, as on Fly), but the ones
        // a cluster above took. One with a Postgres address: Fly's private one (made empty here, with the same step) or one
        // Gitberth reaches (copied).
        var clustered = stores.SelectMany(s => s.UsedBy).Select(u => (u.ServiceKey, u.Variable)).ToHashSet();
        var plain = project.Services.SelectMany(s => s.Variables.Where(v => !secrets.Contains(v.Key)).Select(v => (Service: s.Key, v.Key, v.Value))
                .Concat(secrets.Where(read.Values.ContainsKey).Select(k => (Service: s.Key, Key: k, Value: (string?)read.Values[k]))))
            .Where(v => !clustered.Contains((v.Service, v.Key)))
            .ToList();
        foreach (var url in plain.Where(v => MoveVariables.KindOfUrl(v.Value) == DatastoreKind.Postgres).GroupBy(v => v.Value!.Trim()))
        {
            var host = MoveVariables.HostIn(url.Key);
            var flys = host is not null && IsPrivateName(host);
            var store = new MoveDatastore
            {
                Key = "postgres-" + url.First().Key.ToLowerInvariant().Replace('_', '-'),
                Kind = DatastoreKind.Postgres,
                Name = flys ? AppOf(host!) : MoveVariables.DatabaseName(url.Key) ?? url.First().Key,
                Url = flys ? null : url.Key,
                Unreachable = flys ? PrivatePostgres : null,
                Suggested = flys ? DataChoice.Empty : DataChoice.Copy,
            };
            store.UsedBy.AddRange(url.Select(u => new DatastoreUse(u.Service, u.Key)).Distinct());
            stores.Add(store);
            if (flys) project.Notes.Add(Step(DumpStep(store.Name, $"fly proxy 15432:5432 -a {store.Name}", $"the ones in {url.First().Key}")));
        }

        // A DATABASE_URL secret that couldn't be read, with no database known: Fly's usual, a Fly Postgres attached to the app.
        var bound = stores.SelectMany(s => s.UsedBy).Select(u => u.Variable).ToHashSet(StringComparer.Ordinal);
        if (stores.All(s => s.Kind != DatastoreKind.Postgres) && urlSecrets.FirstOrDefault(s => !bound.Contains(s) && !read.Values.ContainsKey(s)) is { } secretUrl
            && keys.Count > 0)
        {
            var store = new MoveDatastore
            {
                Key = "postgres",
                Kind = DatastoreKind.Postgres,
                Name = $"{app}'s Postgres",
                Unreachable = $"Fly keeps {secretUrl} secret and Gitberth couldn't read it in the app's machines, so it can't tell which database it names or copy from it. " +
                              $"If it's a Fly Postgres (on Fly's private network), it's made empty here: load a dump of it (the step says how). If it's a database Gitberth " +
                              $"can reach, keep it and type {secretUrl}.",
                Suggested = DataChoice.Empty,
            };
            store.UsedBy.AddRange(keys.Select(k => new DatastoreUse(k, secretUrl)));
            stores.Add(store);
            project.Notes.Add(Step(DumpStep($"the Postgres {secretUrl} names", "fly proxy 15432:5432 -a <its Postgres app>, or fly mpg proxy <cluster> for Managed Postgres",
                $"the ones in {secretUrl}: fly ssh console -a {app} -C \"printenv {secretUrl}\" shows it")));
        }

        // A MySQL or MongoDB its variables name is copied from that address.
        stores.AddRange(MoveVariables.Kept(plain.Select(v => (v.Service, v.Key, v.Value)), project.Notes));

        // Each app's variables: plain values pointing at what they name, then the secrets (read ones the same way).
        foreach (var service in project.Services)
        {
            var own = service.Variables.ToList();
            service.Variables.Clear();
            foreach (var v in own.Where(v => !secrets.Contains(v.Key)))
                service.Variables.Add(Pointed(v, service, project, app));
            foreach (var secret in secrets)
            {
                if (read.Values.TryGetValue(secret, out var value))
                {
                    service.Variables.Add(Pointed(MoveVariables.Make(secret, value, secret: true, note: ReadNote), service, project, app));
                    continue;
                }
                var store = stores.FirstOrDefault(d => d.UsedBy.Any(u => u.ServiceKey == service.Key && u.Variable == secret));
                var why = read.Why(secret);
                service.Variables.Add(MoveVariables.Make(secret, null, unreadable: true, pointsAt: store?.Key,
                    note: why == TokenNote ? TokenNote + (store is null ? "" : $" Until then, it's the address of the database made for {store.Name}.")
                        : store is null ? $"{why}: type it here."
                        : $"{why}: here it's the address of the database made for {store.Name}. To keep that database where it is instead, type its value."));
            }
        }
    }

    // A value as it comes over: one naming a database here points at it; one naming a process group of this app by its private
    // name points at that app; one naming another Fly app's private address says so. A secret stays one, with its note.
    private static MoveVariable Pointed(MoveVariable v, MoveService service, MoveProject project, string app)
    {
        static string? Join(string? a, string? b) => a is null ? b : b is null ? a : a + " " + b;
        if (project.Datastores.FirstOrDefault(d => d.UsedBy.Any(u => u.ServiceKey == service.Key && u.Variable == v.Key)) is { } store)
            return MoveVariables.Make(v.Key, v.Value, v.Scope, v.Secret, pointsAt: store.Key,
                note: Join(v.Note, store.Unreachable is null ? null : "It named Fly's private address: here it's the address of the database made for it."));
        if (MoveVariables.HostIn(v.Value) is not { } host || !IsPrivateName(host)) return v;
        if (project.Services.FirstOrDefault(s => s.Key != service.Key && s.PrivateHosts.Contains(host)) is { } target)
            return MoveVariables.Make(v.Key, v.Value, v.Scope, v.Secret, pointsAt: target.Key, note: v.Note);
        var other = AppOf(host);
        return other == app.ToLowerInvariant() ? v
            : MoveVariables.Make(v.Key, v.Value, v.Scope, v.Secret,
                note: Join(v.Note, $"It names the Fly app {other} on Fly's private network ({host}): if {other} moves in too, change it to that app's name here."));
    }

    // A name on Fly's private network: app.internal (its machines), app.flycast (its proxy).
    private static bool IsPrivateName(string host) => host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".flycast", StringComparison.Ordinal);

    // The Fly app a private name is of: shop-db.flycast, worker.process.shop.internal, iad.shop.internal → shop-db, shop.
    private static string AppOf(string host)
    {
        var labels = host.Split('.');
        return labels.Length >= 2 ? labels[^2] : host;
    }

    // ---- domains ----

    /// <summary>
    /// The certificates' hostnames, oldest first (the main one), on the main web app: a wildcard doesn't come over, the app's
    /// own app.fly.dev stays on Fly, and an app with no public address (a private one) never served them.
    /// </summary>
    private static void Domains(MoveProject project, string app, IReadOnlyList<JsonElement> certificates, bool? publicAddress, MoveService? main)
    {
        var serves = main is { Role: ServiceRole.Web };
        var notes = serves ? main!.Notes : project.Notes;
        if (serves && publicAddress != false) notes.Add(Info($"{app.ToLowerInvariant()}.fly.dev is Fly's own address: it stays there."));
        var domains = new List<MoveDomain>();
        foreach (var c in certificates.OrderBy(c => c.Time("created_at") ?? DateTime.MaxValue))
        {
            if (c.Text("hostname") is not { Length: > 0 } hostname) continue;
            var host = hostname.Trim().TrimEnd('.').ToLowerInvariant();
            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{host} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            if (host.EndsWith(".fly.dev", StringComparison.Ordinal) || domains.Any(d => d.Hostname == host)) continue;
            var ready = c.Flag("configured") != false && c.Text("status") is null or "Ready";
            domains.Add(new MoveDomain
            {
                Hostname = host,
                Main = domains.Count == 0,
                Note = ready ? null : $"Fly's certificate for it wasn't ready ({c.Text("status") ?? "not configured"}): its DNS may not point at Fly yet.",
            });
        }
        if (domains.Count == 0) return;
        if (serves) main!.Domains.AddRange(domains);
        else
            foreach (var d in domains)
                project.Notes.Add(Info(main is { Role: ServiceRole.Private }
                    ? $"{d.Hostname} isn't brought over: the app has no public address on Fly, so nothing reached it there."
                    : $"{d.Hostname} isn't brought over: the app has no process that serves web traffic."));
    }

    // An address the app takes requests on from the internet: not an egress one, not a private (Flycast) one.
    private static bool IsPublic(JsonElement ip)
    {
        if (ip.Flag("egress") == true) return false;
        if (ip.Flag("shared") == true) return true;
        if (!IPAddress.TryParse(ip.Text("ip") ?? "", out var address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (address.GetAddressBytes()[0] & 0xFE) != 0xFC;
        var b = address.GetAddressBytes();
        return !(b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] >= 64 && b[1] < 128));
    }

    // ---- lists ----

    // Every page of a list the Machines API pages by the fly-next-cursor header (machines, volumes).
    private async Task<List<JsonElement>> PagesAsync(string path, HostAccess access, string? gone, CancellationToken ct, bool optional = false)
    {
        var items = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"{path}?limit={PageSize}" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var answer = optional ? await Api.GetOptionalPageAsync(url, access.Token, null, ct) : await Api.GetPageAsync(url, access.Token, null, gone, ct);
            if (answer is null) break;
            if (answer.Body.ValueKind == JsonValueKind.Array) items.AddRange(answer.Body.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object));
            if (answer.Header("fly-next-cursor") is not { Length: > 0 } next || next == cursor) break;
            cursor = next;
        }
        return items;
    }

    // Every page of the app's certificates (next_cursor in the answer); none when the token can't read them.
    private async Task<List<JsonElement>> CertificatesAsync(string app, HostAccess access, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var path = $"v1/apps/{app}/certificates?limit={PageSize}" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            if (await Api.GetOptionalAsync(path, access.Token, ct) is not { } answer) break;
            items.AddRange(answer.Items("certificates"));
            if (answer.Text("next_cursor") is not { Length: > 0 } next || next == cursor) break;
            cursor = next;
        }
        return items;
    }

    /// <summary>
    /// A GraphQL query's data, for what only Fly's GraphQL API says; null when it refuses or answers errors, as neither is
    /// needed to read an app (the Machines API's answers say whether the token works).
    /// </summary>
    private async Task<JsonElement?> GraphAsync(string query, JsonObject variables, HostAccess access, CancellationToken ct)
    {
        var body = new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString();
        var answer = await QuietlyAsync(async () => (JsonElement?)await Api.SendAsync(HttpMethod.Post, GraphUrl, access.Token,
            () => new StringContent(body, Encoding.UTF8, "application/json"), null, ct));
        return answer is { } a && !a.Items("errors").Any() ? a.Child("data") : null;
    }

    // What a read that's only nice to have gives: nothing when Fly refuses it.
    private static async Task<T?> QuietlyAsync<T>(Func<Task<T?>> read)
    {
        try
        {
            return await read();
        }
        catch (HostRefusedException)
        {
            return default;
        }
    }

    private static string Count(long n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
