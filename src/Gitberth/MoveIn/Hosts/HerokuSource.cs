using System.Net.Http.Headers;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.MoveIn.Files;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Heroku's apps, read through its Platform API (api.heroku.com, version 3) with a token the owner pastes. A Heroku app is
/// one project, and each process type of its formation one Gitberth app: web a web app, any other a worker, each running its
/// line of the repo's Procfile (BuildSettings.Process); the release phase's command (from the current release's slug) is
/// the web app's release command. Its config vars come over whole (Heroku shows them all to a token with the
/// read-protected scope), on every app; its custom domains on the web app; its Heroku Postgres as a database copied from its
/// URL (not from a Private or Shield plan: those take no connections from outside), its Heroku Key-Value Store as a Redis.
/// Heroku never says which repo the code is in, so the review asks for it. What doesn't come over (Scheduler's jobs, other
/// add-ons, buildpacks beyond the language's, pipelines and review apps) is a note.
/// </summary>
public sealed class HerokuSource(HttpClient http) : IMoveSource
{
    /// <summary>Heroku's Platform API: the typed client's base address.</summary>
    public const string ApiBase = "https://api.heroku.com/";

    /// <summary>What every request asks for: version 3 of the Platform API (Heroku answers 406 without it).</summary>
    internal const string Accept = "application/vnd.heroku+json; version=3";

    /// <summary>The first page of teams or apps: by ID, Heroku's most to a page. Heroku says the next one in Next-Range.</summary>
    internal const string FirstRange = "id ..; max=1000";

    /// <summary>The newest releases first, a few: the current one is among them.</summary>
    internal const string NewestReleases = "version ..; order=desc, max=10";

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    internal HostApi Api { get; } = new(http, "Heroku", Authorize);

    public HostKind Host => HostKind.Heroku;
    public string Name => "Heroku";
    public string? TokenPage => "https://dashboard.heroku.com/account/applications";
    public string TokenHelp =>
        "An authorization with the read-protected or global scope (Create authorization on this page, or heroku authorizations:create " +
        "--scope read-protected), or the CLI's own token (heroku auth:token): without that scope Heroku hides config vars and database " +
        "URLs. Gitberth only reads with it, uses it once and forgets it.";

    private const string Gone = "The app is gone from Heroku: it was deleted, or the token can't see it any more.";

    private const string NoConfigVars =
        "Heroku didn't show the app's config vars to this token: it needs the read-protected scope. Make one with heroku authorizations:create " +
        "--scope read-protected (or use heroku auth:token), then paste it here.";

    // Bearer, and the Platform API's version.
    private static void Authorize(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd(Accept);
    }

    // ---- teams and apps ----

    /// <summary>
    /// The token's teams, after its own account (an empty Id: the apps it owns or collaborates on). None when it reaches no
    /// team: its own account is all there is.
    /// </summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var teams = new List<HostTeam>();
        foreach (var t in await ListAsync("teams", access, null, ct))
            if (t.Text("id") is { Length: > 0 } id && teams.All(x => x.Id != id))
                teams.Add(new HostTeam(id, t.Text("name") ?? id));
        if (teams.Count == 0) return [];
        // Its name needs the identity scope, which a read-protected token may not have: then the account goes unnamed.
        var me = await Api.GetOptionalAsync("account", access.Token, ct);
        var name = me?.Text("name") is { Length: > 0 } n ? n : me?.Text("email") is { Length: > 0 } email ? email : "Your account";
        return [new HostTeam("", $"{name} (your own account)"), .. teams.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Every app of the team picked, or the token's own (owned and collaborated on) for none: by name, as Heroku's dashboard lists them.</summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        var path = access.Team is { Length: > 0 } team ? $"teams/{Uri.EscapeDataString(team)}/apps" : "users/~/apps";
        var rows = new List<RemoteProject>();
        foreach (var a in await ListAsync(path, access, null, ct))
        {
            if (a.Text("id") is not { Length: > 0 } id || rows.Any(r => r.Id == id)) continue;
            rows.Add(new RemoteProject(id, a.Text("name") ?? id, null, Runs(a), a.Time("released_at") ?? a.Time("updated_at")));
        }
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What the pick list shows an app runs: Docker, or what its buildpacks said (Ruby/Rack, Node.js).</summary>
    internal static string? Runs(JsonElement app) =>
        app.Child("stack")?.Text("name") == "container" ? "Docker" : app.Text("buildpack_provided_description") is { Length: > 0 } d ? d : null;

    // ---- one app ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var app = await Api.GetAsync($"apps/{Uri.EscapeDataString(projectId)}", access.Token, Gone, ct);
        var id = app.Text("id") ?? projectId;
        var name = app.Text("name") ?? id;
        var key = Uri.EscapeDataString(id);
        var project = new MoveProject { Host = HostKind.Heroku, Id = id, Name = name };

        var formation = await ListAsync($"apps/{key}/formation", access, Gone, ct);
        var config = await Api.GetOptionalAsync($"apps/{key}/config-vars", access.Token, ct) ?? throw new HostRefusedException(NoConfigVars, tokenProblem: true);
        var vars = config.ValueKind == JsonValueKind.Object
            ? config.EnumerateObject().Select(p => new KeyValuePair<string, string>(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : "")).ToList()
            : [];
        var domains = await ListAsync($"apps/{key}/domains", access, Gone, ct);
        var addons = (await OptionalListAsync($"apps/{key}/addons", access, ct) ?? []).Where(Live).ToList();
        var attachments = await OptionalListAsync($"apps/{key}/addon-attachments", access, ct);
        var buildpacks = await OptionalListAsync($"apps/{key}/buildpack-installations", access, ct) ?? [];
        var slug = await CurrentSlugAsync(key, access, ct);

        // Where the code is: Heroku doesn't say.
        project.Notes.Add(Info($"Heroku's API doesn't say which repo the code is in: give each app the repo it's pushed from (GitHub, GitLab or Bitbucket)" +
            (slug?.Commit is { Length: >= 7 } commit ? $"; Heroku runs its commit {commit[..7]}" : "") +
            $". Copying the code from Heroku's own Git ({app.Text("git_url") ?? $"https://git.heroku.com/{name}.git"}) comes later."));

        // An app for each process type.
        var services = Services(name, app, formation, slug?.Processes ?? new Dictionary<string, string>(), project.Notes);
        project.Services.AddRange(services);

        // Its databases, then every app's variables (the config vars are the app's, so each process type's).
        var addonVars = addons.SelectMany(a => VarsOf(a, attachments, id, name, vars)).ToHashSet(StringComparer.Ordinal);
        var datastores = Datastores(id, name, addons, attachments, vars, services.Select(s => s.Key).ToList(), project.Notes);
        project.Datastores.AddRange(datastores);
        foreach (var service in services)
            foreach (var (k, v) in vars)
                service.Variables.Add(MoveVariables.Make(k, v, EnvScope.All, secret: addonVars.Contains(k),
                    pointsAt: datastores.FirstOrDefault(d => d.UsedBy.Any(u => u.ServiceKey == service.Key && u.Variable == k))?.Key));
        AddOnNotes(id, name, addons, attachments, vars, project.Notes);

        // Domains: the web app's.
        var domainNotes = new List<MoveNote>();
        var custom = Domains(domains, domainNotes);
        if (services.FirstOrDefault(s => s.Key == "web") is { } web)
        {
            web.Domains.AddRange(custom);
            web.Notes.AddRange(domainNotes);
        }
        else
        {
            project.Notes.AddRange(domainNotes);
            foreach (var d in custom) project.Notes.Add(Info($"{d.Hostname} isn't brought over: the app has no web process to serve it."));
        }

        // How Heroku built and ran it.
        project.Notes.AddRange(HerokuFiles.BuildpackNotes(buildpacks.Select(b => b.Child("buildpack") is { } bp ? bp.Text("name") ?? bp.Text("url") ?? "" : "")));
        if (app.Child("stack")?.Text("name") == "container") project.Notes.Add(Info(HerokuFiles.DockerNote));
        if (app.Child("space") is { } space && space.Text("name") is { Length: > 0 } spaceName)
            project.Notes.Add(Info($"Heroku ran it in the Private Space {spaceName}{(space.Flag("shield") == true ? " (Shield)" : "")}: what lets in only the Space's addresses (its databases, trusted IP ranges) won't let Gitberth in."));
        await PipelineNotesAsync(key, access, project.Notes, ct);
        return project;
    }

    // ---- process types ----

    /// <summary>
    /// The formation's process types as apps, web first: web a web app (a private one when Heroku routed it only inside its
    /// Space), any other a worker, each running its own Procfile line; one Heroku ran no dynos of is left out unless ticked.
    /// The release command (the current slug's release line, else a release entry of the formation's) goes on the web app,
    /// else the first. An app with no formation yet comes over as one web app.
    /// </summary>
    internal static List<MoveService> Services(string name, JsonElement app, IReadOnlyList<JsonElement> formation, IReadOnlyDictionary<string, string> processes,
        List<MoveNote> projectNotes)
    {
        var internalOnly = app.Flag("internal_routing") == true;
        var region = app.Child("region")?.Text("name");
        var release = processes.GetValueOrDefault("release");
        var services = new List<MoveService>();
        foreach (var f in formation.OrderBy(f => f.Text("type") == "web" ? 0 : 1).ThenBy(f => f.Text("type"), StringComparer.Ordinal))
        {
            if (f.Text("type") is not { Length: > 0 } type || services.Any(s => s.Key == type)) continue;
            var command = f.Text("command") is { Length: > 0 } c ? c : processes.GetValueOrDefault(type);
            if (type == "release")
            {
                release ??= command;
                continue;
            }
            var quantity = f.Number("quantity") is { } q ? (int)q : (int?)null;
            var size = f.Child("dyno_size")?.Text("name") is { Length: > 0 } dyno ? dyno : f.Text("size");
            var notes = new List<MoveNote>();
            if (quantity == 0) notes.Add(Info("Heroku ran no dynos of it (0): it's left out unless you tick it."));
            else if (size is not null) notes.Add(Info($"Heroku ran {HerokuFiles.Dynos(quantity ?? 1, size)}{(quantity > 1 ? ": it runs once here" : "")}."));
            if (type == "web" && command is not null)
                notes.Add(Info($"Heroku started it with `{command}`. Here the Procfile's web line starts it, or with no Procfile the start Gitberth detects: if Heroku's buildpack chose another command, set that one as its start command."));
            services.Add(new MoveService
            {
                Key = type,
                Name = HerokuFiles.AppName(name, type),
                Role = HerokuFiles.Role(type, internalOnly),
                Code = new MoveCode(null),
                Build = new BuildSettings { Process = type },
                Instances = quantity,
                Region = region,
                Include = quantity != 0,
                Notes = notes,
            });
        }
        if (services.Count == 0)
        {
            projectNotes.Add(Info("Heroku lists no processes for the app (it may never have been deployed): it comes over as one web app."));
            services.Add(new MoveService { Key = "web", Name = name, Role = HerokuFiles.Role("web", internalOnly), Code = new MoveCode(null), Region = region });
        }
        if (release is not null) (services.FirstOrDefault(s => s.Key == "web") ?? services[0]).ReleaseCommand = release;
        return services;
    }

    /// <summary>The current release's slug: its process types (the Procfile's lines, release too) and its commit.</summary>
    internal sealed record Slug(IReadOnlyDictionary<string, string> Processes, string? Commit);

    private async Task<Slug?> CurrentSlugAsync(string app, HostAccess access, CancellationToken ct)
    {
        var answer = await Api.GetOptionalPageAsync($"apps/{app}/releases", access.Token, new Dictionary<string, string> { ["Range"] = NewestReleases }, ct);
        var releases = answer?.Body.ValueKind == JsonValueKind.Array ? answer.Body.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).ToList() : [];
        var current = releases.Where(r => r.Flag("current") == true).Cast<JsonElement?>().FirstOrDefault()
            ?? releases.Where(r => r.Text("status") is null or "succeeded").OrderByDescending(r => r.Number("version") ?? 0).Cast<JsonElement?>().FirstOrDefault();
        // A Docker-built release has no slug.
        if (current?.Child("slug")?.Text("id") is not { Length: > 0 } slugId) return null;
        if (await Api.GetOptionalAsync($"apps/{app}/slugs/{Uri.EscapeDataString(slugId)}", access.Token, ct) is not { } slug) return null;
        var processes = slug.Child("process_types") is { } types
            ? types.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return new Slug(processes, slug.Text("commit"));
    }

    // ---- add-ons: databases and notes ----

    // An add-on that's there (not one going or gone).
    private static bool Live(JsonElement addon) => addon.Text("state") is not ("deprovisioned" or "deprovisioning");

    private static string? ServiceOf(JsonElement addon) => addon.Child("addon_service")?.Text("name");

    // The Heroku app an add-on belongs to, when it's another app's (shared with this one); null when it's this app's.
    private static string? OwnerOf(JsonElement addon, string appId, string appName) =>
        addon.Child("app") is { } owner && owner.Text("id") != appId && owner.Text("name") != appName ? owner.Text("name") ?? owner.Text("id") : null;

    /// <summary>
    /// The config vars an add-on gave this app: its attachments' here (DATABASE → DATABASE_URL; a Redis's _TLS_URL too), and,
    /// when it's this app's own, the add-on's own list. The default credential's come first (not a named credential's or
    /// the connection pooler's), DATABASE_URL before any other.
    /// </summary>
    internal static List<string> VarsOf(JsonElement addon, IReadOnlyList<JsonElement>? attachments, string appId, string appName,
        IReadOnlyList<KeyValuePair<string, string>> vars)
    {
        var id = addon.Text("id");
        var found = new List<(string Var, int Rank)>();
        foreach (var a in attachments ?? [])
        {
            if (a.Child("addon")?.Text("id") != id || a.Text("name") is not { Length: > 0 } attachment) continue;
            var rank = a.Text("namespace") is { Length: > 0 } ? 1 : 0;
            found.Add((attachment + "_URL", rank));
            found.Add((attachment + "_TLS_URL", rank));
        }
        if (attachments is null || OwnerOf(addon, appId, appName) is null)
            foreach (var v in addon.Texts("config_vars")) found.Add((v, 2));
        return found.Where(f => vars.Any(v => v.Key == f.Var))
            .OrderBy(f => f.Rank).ThenBy(f => f.Var == "DATABASE_URL" ? 0 : 1)
            .Select(f => f.Var).Distinct().ToList();
    }

    /// <summary>
    /// The app's databases: each Heroku Postgres add-on, copied from its URL (with sslmode=require: Heroku Postgres takes only
    /// TLS) unless its plan is a Private or Shield one, which takes connections only inside its Space; each Heroku Key-Value
    /// Store as a Redis; any other postgres:// URL in the config vars (a database outside Heroku, another add-on's) copied
    /// from it too; a MySQL or MongoDB URL copied from its address. Every app uses each, under the same variables.
    /// </summary>
    internal static List<MoveDatastore> Datastores(string appId, string appName, IReadOnlyList<JsonElement> addons, IReadOnlyList<JsonElement>? attachments,
        IReadOnlyList<KeyValuePair<string, string>> vars, IReadOnlyList<string> serviceKeys, List<MoveNote> notes)
    {
        var stores = new List<MoveDatastore>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        string Value(string key) => vars.First(v => v.Key == key).Value;
        foreach (var addon in addons)
        {
            if (HerokuFiles.DatastoreOf(ServiceOf(addon)) is not { } kind) continue;
            var used = VarsOf(addon, attachments, appId, appName, vars).Where(v => !taken.Contains(v)).ToList();
            var addonName = addon.Text("name") ?? ServiceOf(addon)!;
            var tier = addon.Child("plan")?.Text("name")?.Split(':').ElementAtOrDefault(1) ?? "";
            var label = kind == DatastoreKind.Postgres ? "Heroku Postgres" : "Heroku Key-Value Store";
            var closed = kind == DatastoreKind.Postgres && (tier.StartsWith("private", StringComparison.Ordinal) || tier.StartsWith("shield", StringComparison.Ordinal));
            var url = used.Select(Value).FirstOrDefault(v => MoveVariables.KindOfUrl(v) == kind);
            var store = new MoveDatastore
            {
                Key = addonName,
                Kind = kind,
                Name = addonName,
                Url = closed || url is null ? null : kind == DatastoreKind.Postgres ? MoveVariables.RequireSsl(url) : url,
                Unreachable = closed
                    ? $"{label} on the {tier} plan takes connections only from inside its Private Space, so Gitberth can't copy the data from here " +
                      "(and the app here can't reach it either): make an empty database here and restore a backup into it by hand (heroku " +
                      "pg:backups:capture, then heroku pg:backups:download)."
                    : url is null ? $"Heroku didn't give {addonName}'s URL ({label}) in the config vars: type it here to copy the data, or keep it where it is." : null,
                Suggested = closed || url is null ? DataChoice.Keep : DataChoice.Copy,
            };
            store.UsedBy.AddRange(serviceKeys.SelectMany(s => used.Select(v => new DatastoreUse(s, v))));
            taken.UnionWith(used);
            stores.Add(store);
            if (OwnerOf(addon, appId, appName) is { } owner)
                notes.Add(Info($"The database {addonName} belongs to the Heroku app {owner}, which shares it with this one: if {owner} moves in too, copy the data once."));
        }
        // Postgres anywhere else, by its URL: copied from it too.
        foreach (var group in vars.Where(v => !taken.Contains(v.Key) && MoveVariables.KindOfUrl(v.Value) == DatastoreKind.Postgres).GroupBy(v => v.Value.Trim()))
        {
            var keys = group.Select(v => v.Key).ToList();
            var store = new MoveDatastore
            {
                Key = "postgres-" + keys[0].ToLowerInvariant().Replace('_', '-'),
                Kind = DatastoreKind.Postgres,
                Name = MoveVariables.DatabaseName(group.Key) ?? keys[0],
                Url = group.Key,
            };
            store.UsedBy.AddRange(serviceKeys.SelectMany(s => keys.Select(k => new DatastoreUse(s, k))));
            taken.UnionWith(keys);
            stores.Add(store);
        }
        stores.AddRange(MoveVariables.Kept(serviceKeys.SelectMany(s => vars.Where(v => !taken.Contains(v.Key)).Select(v => (s, v.Key, (string?)v.Value))), notes));
        return stores;
    }

    // Scheduler is a step (it has no API); any other add-on but Postgres and Redis stays with the Heroku app.
    private static void AddOnNotes(string appId, string appName, IReadOnlyList<JsonElement> addons, IReadOnlyList<JsonElement>? attachments,
        IReadOnlyList<KeyValuePair<string, string>> vars, List<MoveNote> notes)
    {
        foreach (var addon in addons)
        {
            var service = ServiceOf(addon);
            if (HerokuFiles.DatastoreOf(service) is not null) continue;
            if (service == "scheduler")
            {
                notes.Add(Step(HerokuFiles.SchedulerStep));
                continue;
            }
            var label = addon.Child("plan")?.Text("name") ?? service ?? addon.Text("name") ?? "an add-on";
            var owner = OwnerOf(addon, appId, appName);
            var used = VarsOf(addon, attachments, appId, appName, vars);
            notes.Add(Cant($"The add-on {label} doesn't come over: it belongs to the Heroku app{(owner is null ? "" : " " + owner)} and goes when that app is deleted." +
                (used.Count == 0 ? "" : $" Its config vars ({string.Join(", ", used)}) come over as they are, so it keeps working until then: to keep it for good, sign up with its provider and change them here.")));
        }
    }

    // ---- domains ----

    /// <summary>
    /// The app's custom domains, oldest first (the main one): Heroku's own *.herokuapp.com address stays there, and a
    /// wildcard (*.example.com) doesn't come over, as an app's domain here is one name.
    /// </summary>
    internal static List<MoveDomain> Domains(IReadOnlyList<JsonElement> all, List<MoveNote> notes)
    {
        var kept = new List<MoveDomain>();
        foreach (var d in all.OrderBy(d => d.Time("created_at") ?? DateTime.MaxValue))
        {
            if (d.Text("hostname") is not { Length: > 0 } host) continue;
            if (d.Text("kind") == "heroku" || host.EndsWith(".herokuapp.com", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add(Info($"{host} is Heroku's own address: it stays there."));
                continue;
            }
            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{host} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            if (kept.Any(k => string.Equals(k.Hostname, host, StringComparison.OrdinalIgnoreCase))) continue;
            kept.Add(new MoveDomain { Hostname = host.ToLowerInvariant(), Main = kept.Count == 0 });
        }
        return kept;
    }

    // ---- pipelines and review apps ----

    private async Task PipelineNotesAsync(string app, HostAccess access, List<MoveNote> notes, CancellationToken ct)
    {
        if (await Api.GetOptionalAsync($"apps/{app}/pipeline-couplings", access.Token, ct) is not { } answer) return;
        var coupling = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).Cast<JsonElement?>().FirstOrDefault() : answer;
        if (coupling?.Child("pipeline") is not { } pipeline) return;
        var stage = coupling.Value.Text("stage") ?? "an";
        notes.Add(Info($"On Heroku it's the {stage} app of the pipeline {pipeline.Text("name") ?? pipeline.Text("id")}: promoting between the pipeline's apps doesn't come over, so each app moves in on its own."));
        if (pipeline.Text("id") is { Length: > 0 } pipelineId
            && await Api.GetOptionalAsync($"pipelines/{Uri.EscapeDataString(pipelineId)}/review-app-config", access.Token, ct) is not null)
            notes.Add(Info("The pipeline made review apps of pull requests: they don't come over. The app's previews here can take their place."));
    }

    // ---- paging ----

    // Every page of a list: Heroku answers a part (206) with Next-Range, sent back as the next request's Range. Teams and
    // apps start at Heroku's most to a page, by ID; any other list (an app's own: a few items) at Heroku's default page,
    // whatever fields it ranges by.
    private async Task<List<JsonElement>> ListAsync(string path, HostAccess access, string? gone, CancellationToken ct) =>
        await PagesAsync(path, access, gone, optional: false, ct) ?? [];

    // A list not every app or token has: null when Heroku answers 400, 403 or 404.
    private Task<List<JsonElement>?> OptionalListAsync(string path, HostAccess access, CancellationToken ct) => PagesAsync(path, access, null, optional: true, ct);

    private async Task<List<JsonElement>?> PagesAsync(string path, HostAccess access, string? gone, bool optional, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        string? range = path == "teams" || path.EndsWith("/apps", StringComparison.Ordinal) ? FirstRange : null;
        var asked = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < MaxPages; page++)
        {
            var headers = range is null ? null : new Dictionary<string, string> { ["Range"] = range };
            var answer = optional ? await Api.GetOptionalPageAsync(path, access.Token, headers, ct) : await Api.GetPageAsync(path, access.Token, headers, gone, ct);
            if (answer is null) return page == 0 ? null : items;
            if (answer.Body.ValueKind == JsonValueKind.Array) items.AddRange(answer.Body.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object));
            if (answer.Header("Next-Range") is not { Length: > 0 } next || !asked.Add(next)) break;
            range = next;
        }
        return items;
    }

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
