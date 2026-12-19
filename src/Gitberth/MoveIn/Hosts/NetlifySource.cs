using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.MoveIn.Files;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Netlify's sites, read through its API (api.netlify.com/api/v1) with a personal access token the owner pastes. A site is
/// one app: a site of files (a web app when a server framework builds it), from its repo (GitHub, GitLab, Bitbucket),
/// production branch and base folder, built with its build command into its publish folder. Its variables come by deploy
/// context (production, deploy previews, all); the secret ones, whose values Netlify shows only to its own builds, are
/// boxes on the review; the team's shared variables come as Gitberth's shared ones. Its custom domain is the main one, its
/// aliases come too, and the www or apex twin Netlify redirected by itself redirects here as well. Its Netlify DB (Neon)
/// is a Postgres copied from its URL. Its redirects and headers stay in its repo, read at each deploy (NetlifyRouting).
/// What doesn't come over (Netlify Functions, scheduled and edge functions, forms, Identity, split tests, Large Media,
/// password protection, build plugins) is a note.
/// </summary>
public sealed class NetlifySource(HttpClient http) : IMoveSource
{
    /// <summary>Netlify's API: the typed client's base address.</summary>
    public const string ApiBase = "https://api.netlify.com/api/v1/";

    /// <summary>The most sites a page has (Netlify's most).</summary>
    internal const int PageSize = 100;

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    internal HostApi Api { get; } = new(http, "Netlify");

    public HostKind Host => HostKind.Netlify;
    public string Name => "Netlify";
    public string? TokenPage => "https://app.netlify.com/user/applications#personal-access-tokens";
    public string TokenHelp =>
        "A personal access token (New access token on this page; for a team with SAML single sign-on, tick its box). Netlify's tokens " +
        "can do everything the account can, as there are no read-only ones: Gitberth only reads with it, uses it once and forgets it.";

    private const string Gone = "The site is gone from Netlify: it was deleted, or the token can't see it any more.";

    /// <summary>What a secret variable comes over as: a box to type its value in.</summary>
    internal const string SecretNote = "Netlify shows a secret variable's value only to its own builds: type it here, or leave it out.";

    // ---- teams and sites ----

    /// <summary>
    /// The token's teams (Netlify's accounts), by slug. None when it reaches one: every site the token sees is that
    /// team's, so there's nothing to pick.
    /// </summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var teams = new List<HostTeam>();
        foreach (var a in List(await Api.GetAsync("accounts", access.Token, null, ct)))
        {
            var id = a.Text("slug") is { Length: > 0 } slug ? slug : a.Text("id");
            if (id is not { Length: > 0 } || teams.Any(t => t.Id == id)) continue;
            teams.Add(new HostTeam(id, a.Text("name") ?? id));
        }
        return teams.Count <= 1 ? [] : teams;
    }

    /// <summary>Every site of the team picked (by its slug), or every site the token sees for none; by name.</summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        var path = access.Team is { Length: > 0 } team ? $"{Uri.EscapeDataString(team)}/sites" : "sites?filter=all";
        var rows = new List<RemoteProject>();
        foreach (var s in await PagesAsync(path, access, ct))
        {
            if (s.Text("id") is not { Length: > 0 } id || rows.Any(r => r.Id == id)) continue;
            var framework = NetlifyFiles.Framework(s.Child("published_deploy")?.Text("framework"));
            rows.Add(new RemoteProject(id, s.Text("name") ?? id, Repo(s.Child("build_settings")).Url,
                framework is null ? null : VercelSource.FrameworkName(framework), s.Time("updated_at")));
        }
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Every page of a list: page=1, 2… while Netlify's Link header names a next one (without a Link header, while pages are full).
    private async Task<List<JsonElement>> PagesAsync(string path, HostAccess access, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var answer = await Api.GetPageAsync(VercelSource.Query(path, $"page={page}", $"per_page={PageSize}"), access.Token, null, null, ct);
            var list = List(answer.Body);
            items.AddRange(list);
            if (list.Count == 0 || (answer.Header("Link") is { } link ? !HasNext(link) : list.Count < PageSize)) break;
        }
        return items;
    }

    /// <summary>Whether a Link header (&lt;…?page=2&gt;; rel="next", &lt;…&gt;; rel="last") names a next page.</summary>
    internal static bool HasNext(string link) =>
        link.Split(',').Any(part => part.Split(';').Skip(1).Any(p => p.Trim().Replace("\"", "", StringComparison.Ordinal).Equals("rel=next", StringComparison.OrdinalIgnoreCase)));

    // ---- one site ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var site = await Api.GetAsync($"sites/{Uri.EscapeDataString(projectId)}", access.Token, Gone, ct);
        var id = site.Text("id") ?? projectId;
        var key = Uri.EscapeDataString(id);
        var name = site.Text("name") ?? id;
        var project = new MoveProject { Host = HostKind.Netlify, Id = id, Name = name };
        var notes = new List<MoveNote>();
        var settings = site.Child("build_settings");
        var deploy = site.Child("published_deploy");

        // Where the code is.
        var (repo, custom) = Repo(settings);
        if (repo is null)
            notes.Add(Step("Netlify doesn't know this site's repo (it was deployed by hand: drag and drop, or the command line): give the repo it's built from. Bringing its deployed files over without a repo comes later."));
        else if (custom)
            notes.Add(Info($"The repo is on a Git server of its own ({repo}): Gitberth reaches it as a Git host of its own (Settings › Git hosts)."));
        var folder = VercelSource.Folder(settings?.Text("package_path")) ?? VercelSource.Folder(settings?.Text("base"));
        var saysBase = settings is { } s && (s.TryGetProperty("base", out _) || s.TryGetProperty("package_path", out _));
        if (repo is not null && !saysBase)
            notes.Add(Info("Netlify's API doesn't say the site's base directory: if it's built from a folder of the repo (netlify.toml's [build] base, or Base directory in Netlify's build settings), give that folder here."));

        // What builds it.
        var framework = NetlifyFiles.Framework(deploy?.Text("framework"));
        var plugins = site.Items("plugins").Select(p => p.Text("package")).OfType<string>().ToList();
        var role = NetlifyFiles.RoleOf(framework, settings?.Text("cmd"), plugins);

        // Variables, with their databases; the team's shared ones.
        var account = site.Text("account_slug") is { Length: > 0 } slug ? slug : site.Text("account_id") ?? "";
        var envs = List(await Api.GetAsync($"accounts/{Uri.EscapeDataString(account)}/env?site_id={key}", access.Token, Gone, ct));
        var vars = Variables(envs, role, notes);
        if (envs.Count == 0 && settings?.Child("env") is { } legacy)
            vars.AddRange(legacy.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => new NetlifyVariable(p.Name, p.Value.GetString(), EnvScope.All, false, role == ServiceRole.Static, null)));
        var database = await Api.GetOptionalAsync($"sites/{key}/database?role=netlifydb_readonly", access.Token, ct);
        var datastores = Datastores(vars, id, database?.Text("connection_string"), project.Notes);
        project.Datastores.AddRange(datastores);
        RedisNote(vars, project.Notes);
        await SharedAsync(account, access, project, vars, role, ct);

        var build = new BuildSettings
        {
            BuildCommand = settings?.Text("cmd"),
            OutputDirectory = NetlifyFiles.Output(settings?.Text("dir"), folder),
            Framework = framework,
            NodeVersion = NetlifyFiles.NodeMajor(vars.FirstOrDefault(v => v.Key == "NODE_VERSION" && v.Scope != EnvScope.Preview)?.Value),
        }.Normalized();

        // When it deploys.
        var stopped = settings?.Flag("stop_builds") == true;
        if (stopped)
            notes.Add(Info("Builds were stopped on Netlify, so new commits didn't deploy: the app's automatic deploys are off here too."));
        var branch = settings?.Text("repo_branch");
        var others = settings?.Texts("allowed_branches").Where(b => b != branch).ToList() ?? [];
        if (others.Count > 0)
            notes.Add(Info($"Netlify also deployed the {(others.Count == 1 ? "branch" : "branches")} {Words(others)} (branch deploys): here previews come from pull requests."));

        var domains = Domains(site, notes);
        if (repo is not null) notes.Add(Info(NetlifyFiles.RoutingNote));
        await FeatureNotesAsync(site, key, deploy, settings, plugins, access, notes, ct);

        var service = new MoveService
        {
            Key = id,
            Name = name,
            Role = role,
            Code = new MoveCode(repo, Branch: branch, Folder: folder),
            Build = build,
            AutoDeploy = !stopped,
            Domains = domains,
            Notes = notes,
        };
        service.Variables.AddRange(vars.Select(v => v.ToMove(datastores)));
        project.Services.Add(service);
        return project;
    }

    /// <summary>
    /// The repo the build settings name, as a plain https URL: repo_url when it's on GitHub, GitLab or Bitbucket, else
    /// built from the provider and repo_path; one on a Git server of its own (Custom) as it is. None for a site deployed by
    /// hand (drag and drop, the CLI).
    /// </summary>
    internal static (string? Url, bool Custom) Repo(JsonElement? settings)
    {
        if (settings is not { } s) return (null, false);
        if (s.Text("repo_url")?.Trim() is { Length: > 0 } url)
        {
            if (HerokuFiles.RepoUrl(url) is { } known) return (known, false);
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.Trim('/') is { } repoPath && repoPath.Contains('/'))
                return ($"https://{uri.Authority}/{repoPath.RemoveSuffix(".git")}", true);
        }
        var host = s.Text("provider") switch { "github" => "github.com", "gitlab" => "gitlab.com", "bitbucket" => "bitbucket.org", _ => null };
        if (host is not null && s.Text("repo_path")?.Trim().Trim('/') is { Length: > 0 } path && path.Contains('/'))
            return (HerokuFiles.RepoUrl($"https://{host}/{path}"), false);
        return (null, false);
    }

    // ---- variables ----

    /// <summary>One of the site's variables in one scope, before its database is known.</summary>
    internal sealed record NetlifyVariable(string Key, string? Value, EnvScope Scope, bool Unreadable, bool BuildTime, string? Note)
    {
        public MoveVariable ToMove(IReadOnlyList<MoveDatastore> datastores) =>
            MoveVariables.Make(Key, Value, Scope, secret: Unreadable, unreadable: Unreadable,
                pointsAt: Scope == EnvScope.Preview ? null : datastores.FirstOrDefault(d => d.UsedBy.Any(u => u.Variable == Key))?.Key, note: Note, buildTime: BuildTime);
    }

    /// <summary>
    /// The variables as Gitberth's scopes (<see cref="NetlifyFiles.Fold"/>): a secret one's values unreadable (Netlify shows
    /// only its local development value). Passed to the build too when Netlify gave it to builds and the site is built into
    /// files (a server's runtime has them anyway), or when only builds had it.
    /// </summary>
    internal static List<NetlifyVariable> Variables(IReadOnlyList<JsonElement> envs, ServiceRole role, List<MoveNote> notes)
    {
        var vars = new List<NetlifyVariable>();
        foreach (var env in envs)
        {
            if (env.Text("key") is not { Length: > 0 } key) continue;
            var secret = env.Flag("is_secret") == true;
            var values = env.Items("values")
                .Select(v => (Context: v.Text("context") ?? "all", Value: v.Text("value"), Branch: v.Text("context_parameter")))
                .Select(v => new NetlifyFiles.ContextValue(v.Context, secret && v.Context is not ("dev" or "dev-server") ? null : v.Value ?? "", v.Branch))
                .ToList();
            var scopes = env.Texts("scopes");
            var buildTime = scopes.Count == 0 ? role == ServiceRole.Static : scopes.Contains("builds") && (role == ServiceRole.Static || scopes.All(x => x == "builds"));
            foreach (var (scope, value) in NetlifyFiles.Fold(key, values, notes))
                vars.Add(new NetlifyVariable(key, value, scope, secret, buildTime, secret ? SecretNote : null));
        }
        return vars;
    }

    /// <summary>
    /// The site's databases, from its variables: each Postgres its readable URLs name (Netlify DB's NETLIFY_DATABASE_URL
    /// first, a pooled URL and its direct one one database), the direct URL the copy reads; the parts and the URLs Netlify
    /// won't show belong to the first; Netlify's database API gives its URL when the variables don't. A MySQL or MongoDB
    /// URL is a database Gitberth keeps where it is. Only production's variables count.
    /// </summary>
    internal static List<MoveDatastore> Datastores(IReadOnlyList<NetlifyVariable> vars, string serviceKey, string? databaseUrl, List<MoveNote> notes)
    {
        var members = new List<(NetlifyVariable Var, DatastorePart Part)>();
        foreach (var v in vars.Where(v => v.Scope != EnvScope.Preview))
        {
            if (MoveVariables.PostgresPart(v.Key) is not { } part) continue;
            if (part == DatastorePart.Url && v.Value is { Length: > 0 } && MoveVariables.KindOfUrl(v.Value) != DatastoreKind.Postgres) continue;
            members.Add((v, part));
        }
        static bool Readable((NetlifyVariable Var, DatastorePart Part) m) => m.Part == DatastorePart.Url && m.Var.Value is { Length: > 0 };
        var groups = new List<(string? Id, List<(NetlifyVariable Var, DatastorePart Part)> Members)>();
        foreach (var m in members.Where(Readable).OrderBy(m => m.Var.Key.StartsWith("NETLIFY_DATABASE_URL", StringComparison.Ordinal) ? 0 : 1))
        {
            var identity = Identity(m.Var.Value!);
            var at = groups.FindIndex(g => g.Id == identity);
            if (at < 0) groups.Add((identity, [m]));
            else groups[at].Members.Add(m);
        }
        // A host variable goes with the database on that host; the other parts and the URLs Netlify won't show with the first.
        var rest = new List<(NetlifyVariable Var, DatastorePart Part)>();
        foreach (var m in members.Where(m => !Readable(m)))
        {
            var on = m.Part == DatastorePart.Host && m.Var.Value is { Length: > 0 } h ? groups.FindIndex(g => g.Id?.StartsWith(h.Trim().ToLowerInvariant() + "/", StringComparison.Ordinal) == true) : -1;
            if (on >= 0) groups[on].Members.Add(m);
            else rest.Add(m);
        }
        if (rest.Count > 0 || (groups.Count == 0 && databaseUrl is { Length: > 0 }))
        {
            if (groups.Count == 0) groups.Add((null, []));
            groups[0].Members.AddRange(rest);
        }

        var stores = new List<MoveDatastore>();
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i].Members;
            var url = CopyUrl(group) ?? (i == 0 && databaseUrl is { Length: > 0 } ? databaseUrl : null);
            if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.EndsWith(".neon.tech", StringComparison.OrdinalIgnoreCase))
                url = MoveVariables.RequireSsl(url);
            var hidden = group.Where(m => m.Part == DatastorePart.Url && m.Var.Unreadable).Select(m => m.Var.Key).Distinct().ToList();
            var store = new MoveDatastore
            {
                Key = i == 0 ? "postgres" : $"postgres-{i + 1}",
                Kind = DatastoreKind.Postgres,
                Name = MoveVariables.DatabaseName(url) ?? "postgres",
                Url = url,
                Unreachable = url is not null ? null
                    : hidden.Count > 0 ? $"Netlify never shows {string.Join(" or ", hidden)}: type the connection string here to copy the data, or keep the database where it is."
                    : "Netlify didn't give its connection string: type it here to copy the data, or keep the database where it is.",
                Suggested = url is null ? DataChoice.Keep : DataChoice.Copy,
            };
            if (group.Count == 0)
            {
                // Netlify's database, which no variable of the site's names: Netlify DB's client reads NETLIFY_DATABASE_URL.
                store.UsedBy.Add(new DatastoreUse(serviceKey, "NETLIFY_DATABASE_URL"));
                notes.Add(Info("Netlify gave the site its database's address itself: here the new database's goes in NETLIFY_DATABASE_URL, which Netlify DB's client reads."));
            }
            else store.UsedBy.AddRange(group.Select(m => new DatastoreUse(serviceKey, m.Var.Key, m.Part)).Distinct());
            stores.Add(store);
        }
        stores.AddRange(MoveVariables.Kept(vars.Where(v => v.Scope != EnvScope.Preview).Select(v => (serviceKey, v.Key, v.Value)), notes));
        return stores;
    }

    // One database's URLs alike: its host (Neon's pooler made direct) and its database's name.
    private static string Identity(string url) =>
        Uri.TryCreate(MoveVariables.Unpooled(url.Trim()), UriKind.Absolute, out var uri)
            ? uri.Host.ToLowerInvariant() + "/" + (MoveVariables.DatabaseName(url) ?? "")
            : url.Trim();

    // The connection string the copy reads: a direct one, else a pooled one made direct, else one put together from its parts.
    private static string? CopyUrl(List<(NetlifyVariable Var, DatastorePart Part)> members)
    {
        var urls = members.Where(m => m.Part == DatastorePart.Url && m.Var.Value is { Length: > 0 }).Select(m => m.Var).ToList();
        if (urls.FirstOrDefault(v => MoveVariables.IsDirectPostgresUrl(v.Key)) is { } direct) return direct.Value;
        if ((urls.FirstOrDefault(v => v.Key is "NETLIFY_DATABASE_URL" or "DATABASE_URL" or "POSTGRES_URL") ?? urls.FirstOrDefault()) is { } pooled)
            return MoveVariables.Unpooled(pooled.Value!);
        string? Part(DatastorePart part) => members.FirstOrDefault(m => m.Part == part && m.Var.Value is { Length: > 0 } && !m.Var.Key.EndsWith("_UNPOOLED", StringComparison.Ordinal)).Var?.Value;
        if (Part(DatastorePart.Host) is { } host && Part(DatastorePart.User) is { } user && Part(DatastorePart.Password) is { } password && Part(DatastorePart.Database) is { } db)
            return $"postgres://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@{host}/{Uri.EscapeDataString(db)}?sslmode=require";
        return null;
    }

    // A Redis outside Netlify (Upstash…): its variables come over as they are.
    private static void RedisNote(IReadOnlyList<NetlifyVariable> vars, List<MoveNote> notes)
    {
        var redis = vars.Where(v => MoveVariables.KindOfUrl(v.Value) == DatastoreKind.Redis).Select(v => v.Key).Distinct().ToList();
        if (redis.Count > 0)
            notes.Add(Info($"The Redis in {Words(redis)} (Upstash, Redis Cloud…) keeps working from here: {(redis.Count == 1 ? "it comes" : "they come")} over as {(redis.Count == 1 ? "it is" : "they are")}, and its data stays where it is."));
    }

    // The team's shared variables: Netlify shows them only to the team's Owners.
    private async Task SharedAsync(string account, HostAccess access, MoveProject project, IReadOnlyList<NetlifyVariable> own, ServiceRole role, CancellationToken ct)
    {
        if (await Api.GetOptionalAsync($"accounts/{Uri.EscapeDataString(account)}/env", access.Token, ct) is not { } answer)
        {
            project.Notes.Add(Info("Netlify didn't show the team's shared variables to this token (only the team's Owners see them): if the site used any, add them here."));
            return;
        }
        foreach (var v in Variables(List(answer), role, project.Notes))
        {
            var note = own.Any(o => o.Key == v.Key) ? "The site's own variable of this name wins over it, as on Netlify." : "Every site of the Netlify team had it.";
            project.Shared.Add(MoveVariables.Make(v.Key, v.Value, v.Scope, secret: v.Unreadable, unreadable: v.Unreadable,
                note: v.Unreadable ? SecretNote + " " + note : note, buildTime: v.BuildTime));
        }
        var shared = project.Shared.Select(v => v.Key).Distinct().Count();
        if (shared > 0)
            project.Notes.Add(Info($"{Count(shared, "shared variable")} of the Netlify team's come over as Gitberth's shared variables, for this app to use."));
    }

    // ---- domains ----

    /// <summary>
    /// The site's domains: its custom domain (the main one), its aliases, and the www or apex twin Netlify sent to the main
    /// one by itself (a redirect twin here). Its *.netlify.app address stays Netlify's; the custom domains of branch deploys
    /// and deploy previews are notes; a wildcard alias doesn't come over; DNS hosted by Netlify is a step.
    /// </summary>
    internal static List<MoveDomain> Domains(JsonElement site, List<MoveNote> notes)
    {
        var domains = new List<MoveDomain>();
        var netlifys = new List<string>();
        var main = HostOf(site.Text("custom_domain"));
        if (main is not null && main.StartsWith("*.", StringComparison.Ordinal))
        {
            notes.Add(Cant($"{main} doesn't come over: a domain here is one name, so add each name it served to the app."));
            main = null;
        }
        if (main is not null) domains.Add(new MoveDomain { Hostname = main, Main = true });
        foreach (var alias in site.Texts("domain_aliases").Select(HostOf).OfType<string>())
        {
            if (domains.Any(d => d.Hostname == alias)) continue;
            if (alias.StartsWith("*.", StringComparison.Ordinal))
            {
                notes.Add(Cant($"{alias} doesn't come over: a domain here is one name, so add each name it served to the app."));
                continue;
            }
            if (IsNetlifys(alias))
            {
                netlifys.Add(alias);
                continue;
            }
            domains.Add(new MoveDomain { Hostname = alias, Main = domains.Count == 0 });
        }
        if (HostOf(site.Text("ssl_url") ?? site.Text("url")) is { } own && IsNetlifys(own) && !netlifys.Contains(own)) netlifys.Insert(0, own);
        foreach (var address in netlifys) notes.Add(Info($"{address} is Netlify's own address: it stays there."));
        if (main is not null && Twin(main) is { } twin && domains.All(d => d.Hostname != twin))
            domains.Add(new MoveDomain { Hostname = twin, RedirectTo = main, Note = $"Netlify sent it to {main} by itself." });
        foreach (var (field, what) in new[] { ("branch_deploy_custom_domain", "branch deploys"), ("deploy_preview_custom_domain", "deploy previews") })
            if (HostOf(site.Text(field)) is { } d)
                notes.Add(Info($"Netlify showed the site's {what} under {d}: it isn't brought over (previews here get addresses of their own)."));
        if (site.Flag("managed_dns") == true && domains.Count > 0)
            notes.Add(Step("The domains' DNS is with Netlify (Netlify DNS): before you switch one with Point it here, move its zone to Cloudflare (add the domain to Cloudflare, then change its nameservers at the registrar)."));
        return domains;
    }

    // A host name as written in a domain field or an address (https://shop.netlify.app/): lower case, no scheme, no path.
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

    private static bool IsNetlifys(string host) =>
        host.EndsWith(".netlify.app", StringComparison.Ordinal) || host.EndsWith(".netlify.com", StringComparison.Ordinal);

    /// <summary>The www or apex twin Netlify serves next to a main domain (example.com ↔ www.example.com); null for any other name (shop.example.com).</summary>
    internal static string? Twin(string main)
    {
        if (main.StartsWith("www.", StringComparison.Ordinal)) return main[4..].Contains('.') ? main[4..] : null;
        return main.Count(c => c == '.') == 1 ? "www." + main : null;
    }

    // ---- what doesn't come over ----

    private async Task FeatureNotesAsync(JsonElement site, string key, JsonElement? deploy, JsonElement? settings, IReadOnlyList<string> plugins, HostAccess access,
        List<MoveNote> notes, CancellationToken ct)
    {
        // Functions, scheduled and edge functions, of the published deploy.
        var functions = deploy?.Items("available_functions").Select(f => f.Text("n") ?? f.Text("name")).OfType<string>().ToList() ?? [];
        var schedules = deploy?.Items("function_schedules").Select(f => (Name: f.Text("name") ?? "", Cron: f.Text("cron") ?? "")).Where(f => f.Name.Length > 0).ToList() ?? [];
        notes.AddRange(NetlifyFiles.FunctionNotes(functions, schedules, [], settings?.Text("functions_dir"), edgePresent: deploy?.Flag("edge_functions_present") == true));
        notes.AddRange(NetlifyFiles.PluginNotes(plugins));

        if (await Api.GetOptionalAsync($"sites/{key}/forms", access.Token, ct) is { } forms && List(forms) is { Count: > 0 } list)
        {
            var names = list.Select(f => f.Text("name") ?? f.Text("id")).OfType<string>().Distinct().ToList();
            var submissions = list.Sum(f => f.Number("submission_count") ?? 0);
            notes.Add(Cant($"Netlify Forms ({Words(names)}{(submissions > 0 ? $": {Count((int)submissions, "submission")}" : "")}) don't come over: here a form's posts need a service of their own. " +
                "The submissions stay on Netlify: download them from the site's Forms page."));
        }
        if (await Api.GetOptionalAsync($"sites/{key}/traffic_splits", access.Token, ct) is { } splits)
            foreach (var test in List(splits).Where(t => t.Flag("active") != false))
            {
                var branches = test.Items("branches").Select(b => b.Text("branch") is { } br ? $"{br} {b.Number("percentage") ?? 0}%" : null).OfType<string>().ToList();
                notes.Add(Cant($"Netlify's split test {test.Text("name") ?? test.Text("path") ?? test.Text("id")}{(branches.Count > 0 ? $" ({string.Join(", ", branches)})" : "")} doesn't come over: the app here runs its production branch only."));
            }
        if (await Api.GetOptionalAsync($"sites/{key}/build_hooks", access.Token, ct) is { } hooks && List(hooks).Count is var hookCount and > 0)
            notes.Add(Info($"Netlify had {Count(hookCount, "build hook")}: the app gets a deploy hook URL of its own here (its Settings), for whatever called Netlify's."));

        if (site.Text("identity_instance_id") is { Length: > 0 })
            notes.Add(Cant("Netlify Identity doesn't come over: its users and their logins stay on Netlify, so the site's sign-in (netlify-identity-widget, GoTrue) won't work here."));
        if (site.Flag("use_lm") == true)
            notes.Add(Cant("Netlify Large Media doesn't come over: its files are in Git LFS on Netlify's servers. Put them in the repo (or the repo's own Git LFS) before the first deploy here."));
        // Never the password itself.
        if (site.Text("password") is { Length: > 0 })
            notes.Add(Cant("Netlify's password protection doesn't come over: Cloudflare Access can protect the app's domains here."));
        if (site.Flag("sso_login") == true)
            notes.Add(Cant("Netlify's team login protection doesn't come over: Cloudflare Access can protect the app's domains here."));
    }

    // ---- reading answers, words ----

    // A list answer's objects (an answer that isn't a list has none).
    private static List<JsonElement> List(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList() : [];

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    private static string Words(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
