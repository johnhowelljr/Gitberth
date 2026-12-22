using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// Vercel's projects, read through its API (api.vercel.com) with a token the owner pastes. A project is one app: its repo
/// (GitHub, GitLab, Bitbucket), production branch and root directory; the dashboard's build settings; its variables
/// (production, preview, both), the ones Vercel never gives out (Sensitive) asked for on the review — Move in only reads
/// through Vercel's API, and never builds, runs or changes anything there; its domains, www/apex redirects too; the
/// dashboard's routing rules and bulk redirects, as vercel.json's routing; its Vercel Postgres (Neon) database, from its
/// variables; the team's shared variables it uses. Vercel's own variables (VERCEL_URL and the rest) aren't copied: Gitberth
/// sets them on every deploy (Deploy/VercelEnv). What doesn't come over (Blob through OIDC, the firewall, password
/// protection, crons made outside vercel.json…) is a note. vercel.json itself is read at every deploy, so nothing in it
/// is read here.
/// </summary>
public sealed class VercelSource(HttpClient http) : IMoveSource
{
    /// <summary>Vercel's API: the typed client's base address.</summary>
    public const string ApiBase = "https://api.vercel.com/";

    /// <summary>The most a page of teams, projects, domains or bulk redirects has (Vercel's most).</summary>
    internal const int PageSize = 100;

    /// <summary>A guard against a host that never says it's the last page.</summary>
    internal const int MaxPages = 100;

    internal HostApi Api { get; } = new(http, "Vercel");

    public HostKind Host => HostKind.Vercel;
    public string Name => "Vercel";
    public string? TokenPage => "https://vercel.com/account/tokens";
    public string TokenHelp =>
        "A token from vercel.com/account/tokens, its scope the team the projects are in (or Full Account). Vercel has no " +
        "read-only tokens: Gitberth only reads with it, uses it once and forgets it.";

    private const string Gone = "The project is gone from Vercel: it was deleted, or the token can't see it any more.";

    // ---- teams and projects ----

    /// <summary>
    /// The token's teams, and its own account first (its Id is empty: no teamId) unless that is one of the teams already
    /// (a Hobby account's own team). None when the token reaches no team: its own account is all there is.
    /// </summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var teams = new List<HostTeam>();
        foreach (var t in await AllPagesAsync($"v2/teams?limit={PageSize}", "teams", access, null, ct))
            if (t.Text("id") is { Length: > 0 } id && teams.All(x => x.Id != id))
                teams.Add(new HostTeam(id, (t.Text("name") ?? t.Text("slug") ?? id) + (t.Flag("limited") == true ? " (the token can't read all of it)" : "")));
        if (teams.Count == 0) return [];
        // A token scoped to one team may not read its own account: then the teams are all there is.
        if (await Api.GetOptionalAsync("v2/user", access.Token, ct) is not { } me) return teams;
        var user = me.Child("user") ?? me;
        if (user.Text("defaultTeamId") is { Length: > 0 } own && teams.Any(t => t.Id == own)) return teams;
        var name = user.Text("username") ?? user.Text("name") ?? "Your account";
        return [new HostTeam("", $"{name} (your own account)"), .. teams];
    }

    /// <summary>Every project in the team picked (or the token's own account), newest change first, as Vercel lists them.</summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        var projects = await AllPagesAsync(Query("v10/projects", $"limit={PageSize}", TeamQuery(access)), "projects", access, null, ct);
        var rows = new List<RemoteProject>();
        foreach (var p in projects)
        {
            if (p.Text("id") is not { Length: > 0 } id || rows.Any(r => r.Id == id)) continue;
            var link = p.Child("link");
            rows.Add(new RemoteProject(id, p.Text("name") ?? id, RepoOf(link).Url, FrameworkName(p.Text("framework")), p.Millis("updatedAt")));
        }
        return rows;
    }

    // ---- one project ----

    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var team = TeamQuery(access);
        var p = await Api.GetAsync(Query($"v9/projects/{Uri.EscapeDataString(projectId)}", team), access.Token, Gone, ct);
        var id = p.Text("id") ?? projectId;
        var key = Uri.EscapeDataString(id);
        var name = p.Text("name") ?? id;
        var project = new MoveProject { Host = HostKind.Vercel, Id = id, Name = name };
        var notes = new List<MoveNote>();

        // Where the code is.
        var link = p.Child("link");
        var (repo, linkType) = RepoOf(link);
        var folder = Folder(p.Text("rootDirectory"));
        if (repo is null) notes.Add(NoRepoNote(linkType));
        else if (linkType == "github-custom-host")
            notes.Add(Info($"The repo is on a GitHub Enterprise server ({repo}): Gitberth reaches it as a Git host of its own (Settings › Git hosts)."));
        var deployHooks = link?.Items("deployHooks").Count() ?? 0;
        if (deployHooks > 0)
            notes.Add(Info($"Vercel had {Count(deployHooks, "deploy hook")}: the app gets a deploy hook URL of its own here (its Settings), for whatever called Vercel's."));

        // How it's built, and when.
        var framework = p.Text("framework");
        var ignore = IgnoreStep(p.Text("commandForIgnoringBuildStep"), folder, notes);

        // Variables, the team's shared ones, and the project's domains.
        var envAnswer = await Api.GetAsync(Query($"v10/projects/{key}/env", "decrypt=true", team), access.Token, Gone, ct);
        var envs = EnvList(envAnswer);
        if (envAnswer.Number("hiddenProductionEnvCount") is long hidden && hidden > 0)
            notes.Add(Step($"Vercel hid {Count((int)hidden, "production variable")} from this token: type {(hidden == 1 ? "it" : "them")} here, or use a token of a team member who can see production variables."));
        // Its custom environments (staging…), each an environment here, with the branch it follows and its own variables.
        var custom = await CustomEnvironmentsAsync(key, team, access, notes, ct);
        var read = new List<VercelVariable>();
        foreach (var env in envs)
        {
            var targets = CustomTargets(env, custom);
            if (await VariableAsync(env, key, team, access, notes, ct, targets.FirstOrDefault()) is not { } v) continue;
            read.Add(v);
            // One for production or previews and a custom environment too: the environment gets a value of its own as well (All
            // reaches it already); one for several custom environments, a value for each.
            foreach (var target in targets.Skip(v.Scope == EnvScope.Environment ? 1 : 0).Where(_ => v.Scope != EnvScope.All))
                read.Add(v with { Scope = EnvScope.Environment, Environment = target });
        }
        project.Notes.Add(Info(SystemNote));
        var domains = await DomainsAsync(key, team, access, notes, ct);
        await SharedAsync(id, team, access, project, read, ct);

        var datastores = Datastores(read, id, project.Notes);
        project.Datastores.AddRange(datastores);
        StoreNotes(read, project.Notes);

        var routing = await RoutingAsync(id, key, team, access, notes, ct);

        var build = BuildOf(p) with { Routing = routing, IgnoreCommand = ignore.Command };
        if (routing is not null)
            notes.Add(Info("Vercel's dashboard routing comes over as the app's routing: it's used while the repo has no vercel.json of its own. With one, copy these rules into it."));

        CronNotes(p, notes);
        ServiceNotes(p, notes);
        ProtectionNotes(p, notes);

        var service = new MoveService
        {
            Key = id,
            Name = name,
            Role = IsStaticFramework(framework) ? ServiceRole.Static : ServiceRole.Web,
            Code = new MoveCode(repo, Branch: link?.Text("productionBranch"), Folder: folder),
            Build = build,
            AutoDeploy = ignore.AutoDeploy,
            WatchPaths = ignore.WatchPaths,
            IgnoredPaths = ignore.IgnoredPaths,
            Region = Region(p),
            Domains = domains,
            Notes = notes,
            Environments = custom.Values.Where(c => c.Branch is not null).Select(c => new MoveEnvironment(c.Name, c.Branch!)).DistinctBy(c => c.Name).ToList(),
        };
        service.Variables.AddRange(read.Select(v => v.ToMove(datastores)));
        project.Services.Add(service);
        return project;
    }

    // ---- the repo, the folder, the build ----

    /// <summary>The repo a project's git link names, as a plain https URL, with the link's type; no URL for Vercel's own Git, v0, a CLI deploy.</summary>
    internal static (string? Url, string? Type) RepoOf(JsonElement? link)
    {
        if (link is not { } l) return (null, null);
        var type = l.Text("type");
        return type switch
        {
            "github" or "github-limited" => (Https("github.com", l.Text("org"), l.Text("repo")), type),
            "github-custom-host" => (Https(l.Text("host"), l.Text("org"), l.Text("repo")), type),
            "gitlab" => (GitLabUrl(l), type),
            "bitbucket" => (Https("bitbucket.org", l.Text("owner"), l.Text("slug")), type),
            _ => (null, type),
        };
    }

    private static string? GitLabUrl(JsonElement link)
    {
        if (link.Text("projectUrl") is { } url && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.AbsolutePath.Trim('/').Contains('/'))
            return $"https://{uri.Authority}/{uri.AbsolutePath.Trim('/').RemoveSuffix(".git")}";
        return Https("gitlab.com", link.Text("projectNamespace"), link.Text("projectName"));
    }

    private static string? Https(string? host, string? owner, string? repo) =>
        string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo)
            ? null
            : $"https://{host.Trim().TrimEnd('/')}/{owner.Trim().Trim('/')}/{repo.Trim().Trim('/').RemoveSuffix(".git")}";

    private static MoveNote NoRepoNote(string? linkType) => linkType switch
    {
        null => Step("Vercel doesn't know this project's repo (it was deployed from the command line): give the repo it's built from."),
        "vercel" or "v0" => Step($"The code is in {(linkType == "v0" ? "v0's" : "Vercel's own")} Git, which Gitberth can't reach: push it to GitHub, GitLab or Bitbucket, then give that repo here."),
        _ => Step($"The project's code is linked through {linkType}, which Gitberth can't reach: give a GitHub, GitLab or Bitbucket repo with the code."),
    };

    /// <summary>The root directory as the app's folder: null for the repo's root.</summary>
    internal static string? Folder(string? rootDirectory)
    {
        var f = (rootDirectory ?? "").Trim().Replace('\\', '/');
        while (f.StartsWith("./", StringComparison.Ordinal)) f = f[2..];
        f = f.Trim('/');
        return f is "" or "." ? null : f;
    }

    /// <summary>The dashboard's Build and Development Settings (null where it detects them), and its Node.js version as a major (22.x → 22).</summary>
    internal static BuildSettings BuildOf(JsonElement p) => new BuildSettings
    {
        InstallCommand = p.Text("installCommand"),
        BuildCommand = p.Text("buildCommand"),
        OutputDirectory = p.Text("outputDirectory"),
        Framework = p.Text("framework"),
        NodeVersion = p.Text("nodeVersion") is { } node ? node.Trim().Split('.')[0] : null,
    }.Normalized();

    // Frameworks that build to plain files: a site. Anything else (Next.js, Nuxt, SvelteKit, Astro with an adapter…) may run a server.
    private static readonly HashSet<string> StaticFrameworks = new(StringComparer.Ordinal)
    {
        "vite", "create-react-app", "gatsby", "hugo", "jekyll", "eleventy", "docusaurus", "docusaurus-2", "vuepress", "vitepress",
        "gridsome", "hexo", "zola", "brunch", "middleman", "mkdocs", "scully", "saber", "stencil", "polymer", "dojo", "ember",
        "preact", "vue", "svelte", "ionic-react", "ionic-angular", "umijs", "hydrogen-1",
    };

    internal static bool IsStaticFramework(string? framework) => framework is not null && StaticFrameworks.Contains(framework);

    private static readonly Dictionary<string, string> FrameworkNames = new(StringComparer.Ordinal)
    {
        ["nextjs"] = "Next.js", ["vite"] = "Vite", ["create-react-app"] = "Create React App", ["astro"] = "Astro", ["sveltekit"] = "SvelteKit",
        ["sveltekit-1"] = "SvelteKit", ["nuxtjs"] = "Nuxt", ["remix"] = "Remix", ["react-router"] = "React Router", ["gatsby"] = "Gatsby",
        ["hugo"] = "Hugo", ["vue"] = "Vue", ["angular"] = "Angular", ["express"] = "Express", ["hono"] = "Hono", ["docusaurus-2"] = "Docusaurus",
        ["eleventy"] = "Eleventy", ["solidstart-1"] = "SolidStart", ["tanstack-start"] = "TanStack Start", ["fastapi"] = "FastAPI", ["flask"] = "Flask",
        ["nestjs"] = "NestJS", ["svelte"] = "Svelte", ["vitepress"] = "VitePress", ["jekyll"] = "Jekyll",
    };

    /// <summary>What the pick list shows a project runs: the framework's name (Vercel's slug when there's no nicer one), or Other.</summary>
    internal static string FrameworkName(string? framework) =>
        framework is null ? "Other" : FrameworkNames.TryGetValue(framework, out var nice) ? nice : framework;

    private static string? Region(JsonElement p) =>
        p.Child("resourceConfig")?.Texts("functionDefaultRegions").FirstOrDefault() ?? p.Text("serverlessFunctionRegion");

    /// <summary>What Vercel's Ignored Build Step comes over as: build filters, auto-deploy off, the app's Ignored build step (<paramref name="Command"/>), or nothing.</summary>
    internal sealed record IgnoreFilters(string? WatchPaths, string? IgnoredPaths, bool AutoDeploy = true, string? Command = null);

    /// <summary>
    /// Vercel's Ignored Build Step as build filters, when it's the usual git diff: git diff --quiet HEAD^ HEAD -- paths
    /// (HEAD~1, $VERCEL_GIT_PREVIOUS_SHA, --exit-code, the flags in any order) builds only when something under those paths
    /// changed, which is Watch paths; a path written :!docs, :^docs or :(exclude)docs is an Ignored path. The paths are the
    /// root directory's, so they're made the repo's, anchored (/apps/web). "exit 0" never builds by itself: auto-deploy off.
    /// "exit 1" always builds: nothing to bring. Any other command comes over as the app's Ignored build step, which runs it
    /// as Vercel did (one Gitberth can't take, longer than it runs or on several lines, is a Cant note with the command).
    /// </summary>
    internal static IgnoreFilters IgnoreStep(string? command, string? folder, List<MoveNote> notes)
    {
        var c = (command ?? "").Trim();
        if (c.Length == 0 || c is "exit 1" or "exit 1;") return new(null, null);
        if (c is "exit 0" or "exit 0;")
        {
            notes.Add(Info("Vercel's Ignored Build Step was \"exit 0\", so new commits never deployed by themselves: the app's automatic deploys are off here too."));
            return new(null, null, AutoDeploy: false);
        }
        if (DiffFilters(c, folder) is { } filters) return filters;
        if (Apps.BuildSettingsRules.IgnoreProblem(c) is { } problem)
        {
            notes.Add(Cant($"Vercel's Ignored Build Step ({(c.Length > 120 ? c[..120] + "…" : c)}) doesn't come over: {char.ToLowerInvariant(problem[0])}{problem[1..]}"));
            return new(null, null);
        }
        notes.Add(Info($"Vercel's Ignored Build Step ({c}) comes over as the app's Ignored build step: it runs before each new commit deploys by itself, as on Vercel (exit 0 skips the commit)."));
        return new(null, null, Command: c);
    }

    private static readonly HashSet<string> Revisions = new(StringComparer.Ordinal)
    {
        "HEAD^", "HEAD~", "HEAD~1", "HEAD^1", "$VERCEL_GIT_PREVIOUS_SHA", "${VERCEL_GIT_PREVIOUS_SHA}", "\"$VERCEL_GIT_PREVIOUS_SHA\"",
    };

    private static readonly HashSet<string> Head = new(StringComparer.Ordinal) { "HEAD" };

    /// <summary>
    /// A "git diff --quiet &lt;previous&gt; [&lt;current&gt;] [--] paths" command as build filters (Watch paths, and Ignored paths
    /// for :!x, :^x, :(exclude)x), its paths the <paramref name="folder"/>'s made the repo's; null when it's anything else.
    /// <paramref name="previous"/> and <paramref name="current"/> are how the host names the two commits (Vercel's
    /// $VERCEL_GIT_PREVIOUS_SHA and HEAD, the default; Netlify's $CACHED_COMMIT_REF and $COMMIT_REF).
    /// </summary>
    internal static IgnoreFilters? DiffFilters(string command, string? folder, IReadOnlySet<string>? previous = null, IReadOnlySet<string>? current = null)
    {
        previous ??= Revisions;
        current ??= Head;
        var words = command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3 || words[0] != "git" || words[1] != "diff") return null;
        var quiet = false;
        var before = false;
        var head = false;
        var everything = false;
        var watch = new List<string>();
        var ignored = new List<string>();
        var paths = false;
        foreach (var raw in words.Skip(2))
        {
            if (!paths)
            {
                if (raw is "--quiet" or "--exit-code") { quiet = true; continue; }
                if (raw == "--") { paths = true; continue; }
                if (previous.Contains(raw) && !before) { before = true; continue; }
                if (current.Contains(raw) && before && !head) { head = true; continue; }
                // Another revision (origin/main), or a flag that changes what's compared: not a plain path filter.
                if (raw.StartsWith('-') || !before) return null;
            }
            var word = raw.Trim('\'', '"');
            var exclude = false;
            foreach (var magic in new[] { ":(exclude)", ":!", ":^" })
                if (word.StartsWith(magic, StringComparison.Ordinal)) { word = word[magic.Length..]; exclude = true; break; }
            if (word.StartsWith(':') || word.IndexOfAny(['*', '?', '[', '$', '`', ';', '|', '&', '>', '<']) >= 0) return null;
            if (RepoPath(folder, word) is not { } path) return null;
            paths = true;
            if (exclude)
            {
                // Ignoring the whole repo would never build: that isn't a filter.
                if (path.Length == 0) return null;
                ignored.Add("/" + path);
            }
            else if (path.Length > 0) watch.Add("/" + path);
            else everything = true;
        }
        if (!quiet || !before) return null;
        // A path of the whole repo watches everything: no Watch paths at all.
        var watched = everything || watch.Count == 0 ? null : string.Join('\n', watch.Distinct());
        return new(watched, ignored.Count == 0 ? null : string.Join('\n', ignored.Distinct()));
    }

    /// <summary>A path the root directory's command names, from the repo's root ("" for the root itself); null when it leaves the repo.</summary>
    internal static string? RepoPath(string? folder, string path)
    {
        var parts = new List<string>((folder ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }

    // ---- variables ----

    /// <summary>One of the project's variables as read, before its database is known.</summary>
    internal sealed record VercelVariable(string Key, string? Value, EnvScope Scope, bool Secret, bool Unreadable, string? Note, string? Hint, string? StoreId,
        bool EdgeConfig, string Environment = "")
    {
        public MoveVariable ToMove(IReadOnlyList<MoveDatastore> datastores) =>
            MoveVariables.Make(Key, Value, Scope, Secret, Unreadable,
                datastores.FirstOrDefault(d => d.UsedBy.Any(u => u.Variable == Key) && Scope is EnvScope.All or EnvScope.Production)?.Key, Note,
                environment: Environment);
    }

    /// <summary>A Vercel custom environment as Move in takes it: its name here, and the branch (or glob) it follows; null: it names none.</summary>
    internal sealed record CustomEnvironment(string Name, string? Branch);

    /// <summary>
    /// The project's custom environments (GET /v9/projects/{id}/custom-environments, as Vercel's CLI asks), by their id: each
    /// with its slug as its name here and its branch matcher as a branch or a glob (equals: the branch; startsWith: the text
    /// and *; endsWith: * and the text). One whose name isn't one Gitberth takes, or that follows no branch, is said and left
    /// out. None when Vercel doesn't answer (a team or plan without them).
    /// </summary>
    private async Task<Dictionary<string, CustomEnvironment>> CustomEnvironmentsAsync(string project, string? team, HostAccess access, List<MoveNote> notes,
        CancellationToken ct)
    {
        var found = new Dictionary<string, CustomEnvironment>(StringComparer.Ordinal);
        if (await Api.GetOptionalAsync(Query($"v9/projects/{project}/custom-environments", team), access.Token, ct) is not { } answer) return found;
        var list = answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().ToList()
            : answer.ValueKind == JsonValueKind.Object ? answer.Items("environments").ToList() : [];
        foreach (var e in list.Where(e => e.ValueKind == JsonValueKind.Object))
        {
            if (e.Text("id") is not { Length: > 0 } id) continue;
            var slug = Previews.EnvironmentNames.Normalize(e.Text("slug") ?? e.Text("name"));
            if (Previews.EnvironmentNames.Problem(slug) is { } bad)
            {
                notes.Add(Info($"The custom environment {e.Text("slug") ?? id} isn't brought over: {bad}"));
                continue;
            }
            var matcher = e.Child("branchMatcher");
            var pattern = matcher?.Text("pattern")?.Trim();
            var branch = pattern is not { Length: > 0 } ? null : matcher?.Text("type") switch
            {
                "startsWith" => pattern + "*",
                "endsWith" => "*" + pattern,
                _ => pattern,
            };
            if (branch is not null && Previews.EnvironmentNames.BranchProblem(branch) is not null) branch = null;
            if (branch is null)
                notes.Add(Info($"The custom environment {slug} follows no branch Gitberth can follow: its variables come over, and you add it on the app's Environments tab with its branch."));
            else
                notes.Add(Info($"The custom environment {slug} comes over as an environment that follows {branch}, with its own variables."));
            found[id] = new CustomEnvironment(slug, branch);
        }
        return found;
    }

    // The custom environments a variable is for, by their names here (its customEnvironmentIds that Move in took).
    private static List<string> CustomTargets(JsonElement env, IReadOnlyDictionary<string, CustomEnvironment> custom) =>
        env.Texts("customEnvironmentIds").Select(id => custom.TryGetValue(id, out var c) ? c.Name : null).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    private static List<JsonElement> EnvList(JsonElement answer)
    {
        if (answer.ValueKind == JsonValueKind.Array) return answer.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
        if (answer.ValueKind != JsonValueKind.Object) return [];
        if (answer.TryGetProperty("envs", out _)) return answer.Items("envs").ToList();
        return answer.Text("key") is not null ? [answer] : [];
    }

    /// <param name="customEnvironment">The first custom environment it's for (its name here), if any: one for no other target is that environment's.</param>
    private async Task<VercelVariable?> VariableAsync(JsonElement env, string project, string? team, HostAccess access, List<MoveNote> notes, CancellationToken ct,
        string? customEnvironment = null)
    {
        if (env.Text("key") is not { Length: > 0 } key) return null;
        var type = env.Text("type") ?? "encrypted";
        // Vercel's own (VERCEL_URL and the rest): Gitberth sets them on every deploy (SystemNote).
        if (type == "system" || env.Flag("system") == true) return null;
        var targets = env.Texts("target");
        var production = targets.Contains("production");
        var preview = targets.Contains("preview");
        if (env.Text("gitBranch") is { Length: > 0 } branch)
        {
            notes.Add(Info($"{key} is set only for previews of the branch {branch}: it isn't brought over (previews here take the Preview values)."));
            return null;
        }
        if (!production && !preview && customEnvironment is null)
        {
            notes.Add(Info(targets.Contains("development")
                ? $"{key} is only for development (vercel dev): it isn't brought over."
                : $"{key} is only for a custom environment Gitberth didn't take: it isn't brought over."));
            return null;
        }
        var scope = production && preview ? EnvScope.All : production ? EnvScope.Production : preview ? EnvScope.Preview : EnvScope.Environment;

        var secretKind = type is "sensitive" or "secret" || env.Text("visibility") == "secret";
        var unreadable = secretKind;
        string? value = null;
        string? note = null;
        if (secretKind)
        {
            note = "Vercel never shows this value again (it's Sensitive): type it here, or leave it out.";
        }
        else if (type == "plain" || env.Flag("decrypted") == true)
        {
            value = env.Text("value");
        }
        else if (env.Text("id") is { Length: > 0 } envId
                 && await Api.GetOptionalAsync(Query($"v1/projects/{project}/env/{Uri.EscapeDataString(envId)}", team), access.Token, ct) is { } one
                 && one.Flag("decrypted") == true)
        {
            value = one.Text("value");
        }
        else
        {
            unreadable = true;
            note = "Vercel didn't give this value to the token: type it here, or leave it out.";
        }
        var hint = env.Child("contentHint");
        var edgeConfig = env.Text("edgeConfigId") is { Length: > 0 } || key == "EDGE_CONFIG";
        // A store's credentials (a database URL, a token) and an Edge Config connection (it carries a read token) are secret, whatever they're called.
        var secret = secretKind || edgeConfig || hint?.Text("type") is { } h && SecretHints.Contains(h);
        return new VercelVariable(key, value, scope, secret, unreadable, note, hint?.Text("type"), hint?.Text("storeId"), edgeConfig,
            scope == EnvScope.Environment ? customEnvironment! : "");
    }

    // The content hints of a store's variables that are credentials: not its host, user, database name, store ID or REST URL.
    private static readonly HashSet<string> SecretHints = new(StringComparer.Ordinal)
    {
        "redis-url", "redis-rest-api-token", "redis-rest-api-read-only-token", "blob-read-write-token", "postgres-url", "postgres-url-non-pooling",
        "postgres-prisma-url", "postgres-password", "postgres-url-no-ssl", "integration-store-secret", "flags-connection-string",
    };

    /// <summary>
    /// The project's databases, from its variables: a Vercel Postgres or Neon store (by Vercel's content hint, else by the
    /// well-known names) is one Postgres datastore, its direct URL (DATABASE_URL_UNPOOLED, POSTGRES_URL_NON_POOLING; else the
    /// pooled one made direct) the one the copy reads; a MySQL or MongoDB URL is a datastore copied from that address.
    /// Only production's variables count (previews here get their own copy of production's database).
    /// </summary>
    internal static List<MoveDatastore> Datastores(IReadOnlyList<VercelVariable> vars, string serviceKey, List<MoveNote> notes)
    {
        var stores = new List<MoveDatastore>();
        var groups = new Dictionary<string, List<(VercelVariable Var, DatastorePart Part)>>(StringComparer.Ordinal);
        foreach (var v in vars.Where(v => v.Scope is EnvScope.All or EnvScope.Production))
        {
            if (PostgresPart(v) is not { } part) continue;
            var group = v.StoreId is { Length: > 0 } s && (v.Hint?.StartsWith("postgres-", StringComparison.Ordinal) == true || v.Hint == "integration-store-secret") ? s : "postgres";
            if (!groups.TryGetValue(group, out var list)) groups[group] = list = [];
            list.Add((v, part));
        }
        // Variables named like a database's but not hinted belong to the one store there is.
        if (groups.Count == 2 && groups.TryGetValue("postgres", out var loose))
        {
            groups.Remove("postgres");
            groups.Values.First().AddRange(loose);
        }
        foreach (var (group, members) in groups)
        {
            var url = CopyUrl(members);
            var key = groups.Count == 1 ? "postgres" : "postgres-" + group;
            var unreadable = members.Where(m => m.Part == DatastorePart.Url && m.Var.Unreadable).Select(m => m.Var.Key).Distinct().ToList();
            var store = new MoveDatastore
            {
                Key = key,
                Kind = DatastoreKind.Postgres,
                Name = MoveVariables.DatabaseName(url) ?? "postgres",
                Url = url,
                Unreachable = url is not null ? null
                    : unreadable.Count > 0 ? $"Vercel never shows {string.Join(" or ", unreadable)}: type the connection string here to copy the data, or keep the database where it is."
                    : "Vercel didn't give its connection string: type it here to copy the data, or keep the database where it is.",
                Suggested = url is null ? DataChoice.Keep : DataChoice.Copy,
            };
            store.UsedBy.AddRange(members.Select(m => new DatastoreUse(serviceKey, m.Var.Key, m.Part)).Distinct());
            stores.Add(store);
        }
        stores.AddRange(MoveVariables.Kept(vars.Where(v => v.Scope is EnvScope.All or EnvScope.Production).Select(v => (serviceKey, v.Key, v.Value)), notes));
        if (KvStore(vars, serviceKey) is { } kv) stores.Add(kv);
        if (BlobStore(vars, serviceKey) is { } blob) stores.Add(blob);
        return stores;
    }

    /// <summary>
    /// Upstash Redis (Vercel KV), from its variables: a Redis the review leaves at Upstash (its variables come over as they
    /// are) or starts empty here, where Gitberth's Redis answers the same REST API through the KV stand-in and sets
    /// KV_REST_API_URL and its tokens itself. Upstash's data isn't copied. Its redis:// URLs come first among its uses: the first
    /// is the variable Gitberth sets from the new Redis (REDIS_URL, then KV_URL).
    /// </summary>
    internal static MoveDatastore? KvStore(IReadOnlyList<VercelVariable> vars, string serviceKey)
    {
        var used = vars.Where(v => v.Scope is EnvScope.All or EnvScope.Production && IsKv(v)).Select(v => v.Key).Distinct(StringComparer.Ordinal).ToList();
        if (used.Count == 0) return null;
        var store = new MoveDatastore
        {
            Key = "kv",
            Kind = DatastoreKind.Redis,
            Name = "Upstash Redis",
            Unreachable = "Left at Upstash, its apps reach it there as now. Started empty here instead, Gitberth's Redis answers the same REST API " +
                          "(KV_REST_API_URL and its tokens), so @vercel/kv and @upstash/redis work unchanged; Upstash's data isn't copied.",
            Suggested = DataChoice.Keep,
        };
        store.UsedBy.AddRange(used.OrderBy(k => k == "REDIS_URL" ? 0 : k == "KV_URL" ? 1 : Databases.KvStandIn.RestNames.Contains(k) ? 3 : 2)
            .Select(k => new DatastoreUse(serviceKey, k, DatastorePart.Url)));
        return store;
    }

    /// <summary>
    /// Vercel Blob, from its variables (BLOB_READ_WRITE_TOKEN, by Vercel's content hint or its name; a store's ID alone when it
    /// connects through Vercel's OIDC token): a file store the review leaves on Vercel (its token comes over as it is, and the
    /// app keeps reading and writing its files there), or starts empty here as file storage, an S3 bucket of the app's own.
    /// Its files can't be read into S3 from here, so they never come; and the app's code then talks to S3, not Blob's API.
    /// </summary>
    internal static MoveDatastore? BlobStore(IReadOnlyList<VercelVariable> vars, string serviceKey)
    {
        var used = vars.Where(v => v.Scope is EnvScope.All or EnvScope.Production && (v.Hint is "blob-read-write-token" or "blob-store-id" || v.Key is "BLOB_READ_WRITE_TOKEN" or "BLOB_STORE_ID"))
            .Select(v => v.Key).Distinct(StringComparer.Ordinal).ToList();
        if (used.Count == 0) return null;
        var store = new MoveDatastore
        {
            Key = "blob",
            Kind = DatastoreKind.Storage,
            Name = "Vercel Blob",
            Unreachable = "Left on Vercel, its apps keep reading and writing their files there through BLOB_READ_WRITE_TOKEN. Started empty here instead, the app gets " +
                          "file storage of its own (an S3 bucket: S3_ENDPOINT, S3_BUCKET and its key), and its code talks to S3 rather than Blob's API. Vercel Blob's files don't come.",
            Suggested = DataChoice.Keep,
        };
        store.UsedBy.AddRange(used.OrderBy(k => k == "BLOB_READ_WRITE_TOKEN" ? 0 : 1).Select(k => new DatastoreUse(serviceKey, k, DatastorePart.Url)));
        return store;
    }

    // A variable of Upstash Redis (Vercel KV): by Vercel's content hint, by the names it gives, or by an Upstash address.
    private static bool IsKv(VercelVariable v) =>
        v.Hint?.StartsWith("redis-", StringComparison.Ordinal) == true
        || Databases.KvStandIn.VariableNames.Contains(v.Key) || v.Key is "UPSTASH_REDIS_URL"
        || v.Value?.Contains(".upstash.io", StringComparison.OrdinalIgnoreCase) == true && v.Key.Contains("REDIS", StringComparison.OrdinalIgnoreCase);

    // Which part of a Postgres address a variable holds: by Vercel's content hint, else by its name (a URL one only when its value, if readable, is a postgres:// one).
    private static DatastorePart? PostgresPart(VercelVariable v)
    {
        var byHint = v.Hint switch
        {
            "postgres-url" or "postgres-url-non-pooling" or "postgres-prisma-url" or "postgres-url-no-ssl" => DatastorePart.Url,
            "postgres-host" => DatastorePart.Host,
            "postgres-user" => DatastorePart.User,
            "postgres-password" => DatastorePart.Password,
            "postgres-database" => DatastorePart.Database,
            _ => (DatastorePart?)null,
        };
        if (byHint is not null) return byHint;
        if (MoveVariables.PostgresPart(v.Key) is not { } part) return null;
        if (part == DatastorePart.Url && v.Value is not null && MoveVariables.KindOfUrl(v.Value) != DatastoreKind.Postgres) return null;
        return part;
    }

    // The connection string the copy reads: a direct one, else a pooled one made direct, else one put together from its parts.
    private static string? CopyUrl(List<(VercelVariable Var, DatastorePart Part)> members)
    {
        var urls = members.Where(m => m.Part == DatastorePart.Url && m.Var.Value is { Length: > 0 }).Select(m => m.Var).ToList();
        if (urls.FirstOrDefault(v => MoveVariables.IsDirectPostgresUrl(v.Key) || v.Hint == "postgres-url-non-pooling") is { } direct) return direct.Value;
        if ((urls.FirstOrDefault(v => v.Key is "DATABASE_URL" or "POSTGRES_URL") ?? urls.FirstOrDefault()) is { } pooled) return MoveVariables.Unpooled(pooled.Value!);
        string? Part(DatastorePart part) => members.FirstOrDefault(m => m.Part == part && m.Var.Value is { Length: > 0 } && !m.Var.Key.EndsWith("_UNPOOLED", StringComparison.Ordinal)).Var?.Value;
        if (Part(DatastorePart.Host) is { } host && Part(DatastorePart.User) is { } user && Part(DatastorePart.Password) is { } password && Part(DatastorePart.Database) is { } db)
            return $"postgres://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@{host}/{Uri.EscapeDataString(db)}?sslmode=require";
        return null;
    }

    // Upstash (KV), Blob and Edge Config: notes, as the variables come over as they are.
    private static void StoreNotes(IReadOnlyList<VercelVariable> vars, List<MoveNote> notes)
    {
        var kv = vars.Where(v => v.Hint?.StartsWith("redis-", StringComparison.Ordinal) == true || v.Key.StartsWith("KV_", StringComparison.Ordinal)
            || v.Value?.Contains(".upstash.io", StringComparison.OrdinalIgnoreCase) == true).Select(v => v.Key).Distinct().ToList();
        if (kv.Count > 0)
            notes.Add(Info($"Upstash Redis (Vercel KV: {string.Join(", ", kv)}): leave it at Upstash, where its variables keep pointing, or start it empty here, " +
                           "where Gitberth's Redis answers the same REST API and @vercel/kv works unchanged. Upstash's data isn't copied."));
        var blobToken = vars.Any(v => v.Hint == "blob-read-write-token" || v.Key == "BLOB_READ_WRITE_TOKEN");
        var blobStore = vars.Any(v => v.Hint == "blob-store-id" || v.Key == "BLOB_STORE_ID");
        // Vercel Blob is a datastore of the review (BlobStore): left on Vercel, or started empty here as file storage.
        if (blobToken)
            notes.Add(Info("Vercel Blob: leave it on Vercel, where BLOB_READ_WRITE_TOKEN keeps reaching its files, or start it empty here as file storage (an S3 bucket of the app's own). Its files don't come over."));
        else if (blobStore)
            notes.Add(Step("Vercel Blob connects through Vercel's OIDC token, which only exists on Vercel: to keep it there, make a read-write token in the store's settings on Vercel and add it here as BLOB_READ_WRITE_TOKEN; or start it empty here as file storage."));
        if (vars.Any(v => v.EdgeConfig))
            notes.Add(Info("Edge Config (EDGE_CONFIG) keeps working from here: it's read over the internet with its token, and stays on Vercel."));
    }

    // ---- Vercel's own variables ----

    /// <summary>
    /// What a Vercel review says of Vercel's own variables: they aren't copied, as Gitberth sets them on every deploy of a Git
    /// app (Deploy/VercelEnv, with the commit's and the domain's as they are then). A variable of the project's with one of
    /// their names is the owner's own, and comes over as any other.
    /// </summary>
    internal const string SystemNote = "Vercel's own variables (VERCEL_ENV, VERCEL_URL, VERCEL_GIT_…) aren't copied: Gitberth makes its own on every deploy, from the app's domain and commit, without asking Vercel.";

    // ---- domains ----

    // The domains that come over.
    private async Task<List<MoveDomain>> DomainsAsync(string project, string? team, HostAccess access, List<MoveNote> notes, CancellationToken ct) =>
        Domains(await AllPagesAsync(Query($"v9/projects/{project}/domains", $"limit={PageSize}", team), "domains", access, Gone, ct), notes);

    /// <summary>
    /// The project's domains: its *.vercel.app names stay Vercel's, a branch's or a custom environment's domain is a note,
    /// a redirecting one becomes its target's redirect twin. The main one is the one the others redirect to (else the oldest).
    /// </summary>
    internal static List<MoveDomain> Domains(IReadOnlyList<JsonElement> all, List<MoveNote> notes)
    {
        var kept = new List<JsonElement>();
        foreach (var d in all)
        {
            if (d.Text("name") is not { Length: > 0 } host) continue;
            if (host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add(Info($"{host} is Vercel's own address: it stays there."));
                continue;
            }
            if (d.Text("gitBranch") is { Length: > 0 } branch)
            {
                notes.Add(Info($"{host} shows the branch {branch}'s previews on Vercel: it isn't brought over (previews here get addresses of their own)."));
                continue;
            }
            if (d.Text("customEnvironmentId") is { Length: > 0 })
            {
                notes.Add(Info($"{host} belongs to a custom environment on Vercel: it isn't brought over."));
                continue;
            }
            if (kept.All(k => !string.Equals(k.Text("name"), host, StringComparison.OrdinalIgnoreCase))) kept.Add(d);
        }
        var names = kept.Select(d => d.Text("name")!).ToList();
        var targets = kept.Where(d => d.Text("redirect") is { Length: > 0 }).Select(d => d.Text("redirect")!.ToLowerInvariant()).ToList();
        var main = kept.Where(d => d.Text("redirect") is not { Length: > 0 })
            .OrderByDescending(d => targets.Count(t => t == d.Text("name")!.ToLowerInvariant()))
            .ThenBy(d => d.Number("createdAt") ?? long.MaxValue)
            .Select(d => d.Text("name"))
            .FirstOrDefault();
        return kept.Select(d =>
        {
            var host = d.Text("name")!;
            var redirect = d.Text("redirect") is { Length: > 0 } r ? r.Trim().TrimEnd('/') : null;
            string? note = null;
            if (d.Flag("verified") == false) note = "Not verified on Vercel yet.";
            if (redirect is not null && !names.Contains(redirect, StringComparer.OrdinalIgnoreCase))
                note = $"Redirects to {redirect}, which isn't one of this project's domains.";
            return new MoveDomain { Hostname = host, Main = host == main, RedirectTo = redirect, Note = note };
        }).ToList();
    }

    // ---- routing: the dashboard's rules and bulk redirects ----

    private async Task<string?> RoutingAsync(string id, string project, string? team, HostAccess access, List<MoveNote> notes, CancellationToken ct)
    {
        var rules = await Api.GetOptionalAsync(Query($"v1/projects/{project}/routes", team), access.Token, ct) is { } r ? r.Items("routes").ToList() : [];
        var bulk = new List<JsonElement>();
        for (var page = 1; page <= MaxPages; page++)
        {
            if (await Api.GetOptionalAsync(Query("v1/bulk-redirects", $"projectId={Uri.EscapeDataString(id)}", $"page={page}", $"per_page={PageSize}", team), access.Token, ct)
                is not { } answer) break;
            var items = answer.Items("redirects").ToList();
            bulk.AddRange(items);
            if (items.Count == 0 || page >= (answer.Child("pagination")?.Number("numPages") ?? 1)) break;
        }
        return Routing(rules, bulk, notes);
    }

    /// <summary>
    /// The dashboard's routing rules (enabled and live ones, each Vercel's own route object, as vercel.json's routes) and its
    /// bulk redirects (vercel.json's redirects: the exact path as the source, a query in it as has conditions) as
    /// BuildSettings.Routing; what Gitberth can't do with them (VercelRouting's skipped lines) as Cant notes. Null when
    /// there are none.
    /// </summary>
    internal static string? Routing(IReadOnlyList<JsonElement> rules, IReadOnlyList<JsonElement> bulk, List<MoveNote> notes)
    {
        var redirects = new JsonArray();
        foreach (var r in bulk)
        {
            if (r.Text("source") is not { Length: > 0 } source || r.Text("destination") is not { Length: > 0 } destination) continue;
            var q = source.IndexOf('?');
            var entry = new JsonObject { ["source"] = EscapePattern(q < 0 ? source : source[..q]), ["destination"] = destination };
            if (r.Number("statusCode") is { } code) entry["statusCode"] = code;
            else entry["permanent"] = r.Flag("permanent") ?? false;
            if (q >= 0 && source[(q + 1)..] is { Length: > 0 } query)
            {
                var has = new JsonArray();
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    var name = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                    has.Add(eq < 0
                        ? new JsonObject { ["type"] = "query", ["key"] = name }
                        : new JsonObject { ["type"] = "query", ["key"] = name, ["value"] = new JsonObject { ["eq"] = Uri.UnescapeDataString(pair[(eq + 1)..]) } });
                }
                entry["has"] = has;
            }
            redirects.Add(entry);
        }
        if (redirects.Count > 0)
            foreach (var line in VercelRouting.Parse(new JsonObject { ["redirects"] = redirects.DeepClone() }.ToJsonString()).Skipped)
                notes.Add(Cant($"A bulk redirect doesn't come over: {Reason(line)}"));

        var routes = new JsonArray();
        foreach (var rule in rules)
        {
            if (rule.Flag("enabled") == false || rule.Flag("staged") == true || rule.Child("route") is not { } route) continue;
            var name = rule.Text("name") ?? rule.Text("id") ?? "without a name";
            var parsed = VercelRouting.Parse(new JsonObject { ["routes"] = new JsonArray(JsonNode.Parse(route.GetRawText())) }.ToJsonString());
            if (!parsed.Any)
            {
                notes.Add(Cant($"The routing rule \"{name}\" doesn't come over: {(parsed.Skipped.Count > 0 ? Reason(parsed.Skipped[0]) : "it does nothing Gitberth applies.")}"));
                continue;
            }
            foreach (var line in parsed.Skipped) notes.Add(Cant($"Part of the routing rule \"{name}\" doesn't come over: {Reason(line)}"));
            routes.Add(JsonNode.Parse(route.GetRawText()));
        }

        if (redirects.Count == 0 && routes.Count == 0) return null;
        var routing = new JsonObject();
        if (redirects.Count > 0) routing["redirects"] = redirects;
        if (routes.Count > 0) routing["routes"] = routes;
        return routing.ToJsonString();
    }

    /// <summary>An exact path as a path-to-regexp source: its special characters (: * + ? ( ) { } \) taken as they are.</summary>
    internal static string EscapePattern(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var c in path)
        {
            if (c is ':' or '*' or '+' or '?' or '(' or ')' or '{' or '}' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>VercelRouting's skipped line, without its "Skipped: routes #1: " start: the reason alone.</summary>
    internal static string Reason(string skipped)
    {
        var s = skipped.StartsWith("Skipped: ", StringComparison.Ordinal) ? skipped["Skipped: ".Length..] : skipped;
        var colon = s.IndexOf(": ", StringComparison.Ordinal);
        if (s.StartsWith("routes #", StringComparison.Ordinal) && colon > 0) s = s[(colon + 2)..];
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }

    // ---- the team's shared variables ----

    private async Task SharedAsync(string id, string? team, HostAccess access, MoveProject project, IReadOnlyList<VercelVariable> own, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = null;
        for (var page = 0; page < MaxPages; page++)
        {
            if (await Api.GetOptionalAsync(Query("v1/env", $"projectId={Uri.EscapeDataString(id)}", next, team), access.Token, ct) is not { } answer) return;
            var fresh = 0;
            foreach (var env in answer.Items("data"))
            {
                if (env.Text("id") is not { Length: > 0 } envId || !seen.Add(envId)) continue;
                fresh++;
                if (await SharedVariableAsync(env, envId, team, access, own, project.Notes, ct) is { } v) project.Shared.Add(v);
            }
            next = NextPage(answer);
            if (next is null || fresh == 0) break;
        }
        if (project.Shared.Count > 0)
            project.Notes.Add(Info($"{Count(project.Shared.Count, "shared variable")} of the Vercel team's come over as Gitberth's shared variables, for this app to use."));
    }

    private async Task<MoveVariable?> SharedVariableAsync(JsonElement env, string envId, string? team, HostAccess access, IReadOnlyList<VercelVariable> own,
        List<MoveNote> notes, CancellationToken ct)
    {
        if (env.Text("key") is not { Length: > 0 } key) return null;
        var targets = env.Texts("target");
        var production = targets.Contains("production");
        var preview = targets.Contains("preview");
        if (!production && !preview)
        {
            notes.Add(Info($"The shared variable {key} is only for development: it isn't brought over."));
            return null;
        }
        var scope = production && preview ? EnvScope.All : production ? EnvScope.Production : EnvScope.Preview;
        var type = env.Text("type") ?? "secret";
        var unreadable = type is "sensitive" or "secret";
        string? value = null;
        if (!unreadable)
        {
            if (type == "plain" || env.Flag("decrypted") == true) value = env.Text("value");
            else if (await Api.GetOptionalAsync(Query($"v1/env/{Uri.EscapeDataString(envId)}", team), access.Token, ct) is { } one && one.Flag("decrypted") == true)
                value = one.Text("value");
            else unreadable = true;
        }
        var linked = env.Texts("projectId").Count;
        string? note = own.Any(v => v.Key == key) ? "The project's own variable of this name wins over it, as on Vercel."
            : linked > 1 ? $"Vercel shares it with {Count(linked - 1, "other project")}."
            : null;
        if (unreadable) note = SharedHiddenNote + (note is null ? "" : " " + note);
        return MoveVariables.Make(key, value, scope, secret: unreadable, unreadable: unreadable, note: note);
    }

    // A shared variable Vercel gave no value of: its note's start (what follows says how it's shared).
    private const string SharedHiddenNote = "Vercel never shows this value again: type it here, or leave it out.";

    // ---- notes from the project's settings ----

    private static void CronNotes(JsonElement p, List<MoveNote> notes)
    {
        var defs = p.Child("crons")?.Items("definitions").ToList() ?? [];
        var fromFile = defs.Count(d => d.Text("source") != "api");
        if (fromFile > 0)
            notes.Add(Info($"{Count(fromFile, "cron job")} {(fromFile == 1 ? "comes" : "come")} from the repo's vercel.json, which Gitberth runs as Vercel does."));
        foreach (var d in defs.Where(d => d.Text("source") == "api"))
            notes.Add(Step($"The cron job {d.Text("path")} at \"{d.Text("schedule")}\" was made through Vercel's API, not vercel.json: add it to vercel.json's crons to keep it."));
    }

    private static void ServiceNotes(JsonElement p, List<MoveNote> notes)
    {
        foreach (var s in p.Items("services").Where(s => s.Text("serviceType") is "worker" or "cron" or "job"))
            notes.Add(Cant($"Vercel ran {s.Text("serviceName")} ({s.Text("serviceType")}) next to the site: it doesn't come over yet. Make it an app of its own from the same repo."));
    }

    private static void ProtectionNotes(JsonElement p, List<MoveNote> notes)
    {
        if (p.Child("passwordProtection") is not null)
            notes.Add(Cant("Vercel's Password Protection doesn't come over: Cloudflare Access can protect the app's domains here."));
        if (p.Child("ssoProtection")?.Text("deploymentType") == "all")
            notes.Add(Cant("Vercel Authentication on every domain doesn't come over: Cloudflare Access can protect the app's domains here."));
        if (p.Child("trustedIps") is not null)
            notes.Add(Cant("Vercel's Trusted IPs don't come over: Cloudflare Access or Cloudflare's firewall can limit who reaches the app."));
        if (p.Child("security") is { } security && (security.Number("firewallConfigVersion") is > 0 || security.Flag("attackModeEnabled") == true
            || security.Child("managedRules")?.EnumerateObject().Any(r => r.Value.ValueKind == JsonValueKind.Object && r.Value.Flag("active") == true) == true))
            notes.Add(Cant("Vercel's Firewall rules don't come over: Cloudflare's WAF can take their place on the app's domains."));
    }

    // ---- paging, queries, notes ----

    private async Task<List<JsonElement>> AllPagesAsync(string path, string listName, HostAccess access, string? gone, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        var asked = new HashSet<string>(StringComparer.Ordinal);
        string? next = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var answer = await Api.GetAsync(Query(path, next), access.Token, gone, ct);
            items.AddRange(answer.ValueKind == JsonValueKind.Array ? answer.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : answer.Items(listName));
            next = NextPage(answer);
            if (next is null || !asked.Add(next)) break;
        }
        return items;
    }

    /// <summary>The next page's query: until=… for Vercel's timestamp, from=… for its continuation token; null on the last page.</summary>
    internal static string? NextPage(JsonElement answer)
    {
        if (answer.Child("pagination") is not { } p || !p.TryGetProperty("next", out var next)) return null;
        return next.ValueKind switch
        {
            JsonValueKind.Number => "until=" + next.GetRawText(),
            JsonValueKind.String when next.GetString() is { Length: > 0 } token => "from=" + Uri.EscapeDataString(token),
            _ => null,
        };
    }

    /// <summary>teamId=… for the team picked; null for the token's own account (an empty Team).</summary>
    internal static string? TeamQuery(HostAccess access) => access.Team is { Length: > 0 } team ? "teamId=" + Uri.EscapeDataString(team) : null;

    /// <summary>The path with the parts given (null ones left out) as its query.</summary>
    internal static string Query(string path, params string?[] parts)
    {
        var query = string.Join('&', parts.Where(p => !string.IsNullOrEmpty(p)));
        return query.Length == 0 ? path : path + (path.Contains('?') ? "&" : "?") + query;
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}

internal static class VercelText
{
    /// <summary>The text without the ending, when it ends with it.</summary>
    public static string RemoveSuffix(this string text, string suffix) =>
        text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? text[..^suffix.Length] : text;
}
