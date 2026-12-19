using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// Netlify's files in a repo, in Move in's model. netlify.toml's [build] says the site's base folder (the app's folder),
/// its build command and publish folder, its build environment and its ignore command (a git diff of some paths: build
/// filters); [context.production] wins over [build], as on Netlify, and the deploy previews' and branch deploys' variables
/// are Preview's. Its plugins, functions, scheduled functions and edge functions are notes. The routing in netlify.toml,
/// _redirects and _headers is checked through <see cref="NetlifyRouting"/>: what can't be applied is a note (the deploy
/// reads those files themselves, each time). Pure: the files' text in, <see cref="HostFiles"/> out.
/// <see cref="NetlifySource"/> reads what Netlify's API says by the same rules (<see cref="Framework"/>,
/// <see cref="Fold"/>, <see cref="NodeMajor"/>, <see cref="Output"/>, <see cref="PluginNotes"/>, <see cref="FunctionNotes"/>).
/// </summary>
public static class NetlifyFiles
{
    /// <summary>
    /// What a repo's netlify.toml, _redirects and _headers say (any of them null when the repo hasn't it), for a site called
    /// <paramref name="name"/>: one app (a site, or a web app for a server framework), its variables, and notes.
    /// </summary>
    public static HostFiles Read(string name, string? netlifyToml, string? redirects = null, string? headers = null)
    {
        var files = new HostFiles();
        var toml = string.IsNullOrWhiteSpace(netlifyToml) ? null : Toml.Parse(netlifyToml);
        var build = Toml.Table(toml, "build");
        var production = Toml.Table(toml, "context", "production");
        string? Setting(string key) => Toml.String(production, key) ?? Toml.String(build, key);
        var notes = new List<MoveNote>();

        var folder = VercelSource.Folder(Setting("base"));
        var variables = Variables(toml, notes);
        var ignore = Ignore(Setting("ignore"), folder, notes);
        var plugins = Toml.Get(toml, "plugins") is List<object?> list
            ? list.OfType<Dictionary<string, object?>>().Select(p => Toml.String(p, "package")).OfType<string>().ToList()
            : [];
        notes.AddRange(PluginNotes(plugins));
        notes.AddRange(FunctionNotes([], Schedules(toml), EdgeFunctions(toml), Toml.String(build, "functions") ?? Toml.String(toml, "functions", "directory"),
            edgeFolder: Toml.String(build, "edge_functions")));
        ContextNotes(toml, notes);

        var routing = NetlifyRouting.FromToml(toml, redirects, headers);
        notes.AddRange(routing.Notes);
        if (routing.Rules > 0) notes.Add(new(NoteKind.Info, RoutingNote));

        var command = Setting("command");
        var service = new MoveService
        {
            Key = name,
            Name = name,
            Role = RoleOf(null, command, plugins),
            Code = new MoveCode(null, Folder: folder),
            Build = new BuildSettings
            {
                BuildCommand = command,
                OutputDirectory = Output(Setting("publish"), null),
                NodeVersion = NodeMajor(variables.FirstOrDefault(v => v.Key == "NODE_VERSION" && v.Scope != EnvScope.Preview)?.Value),
            }.Normalized(),
            AutoDeploy = ignore.AutoDeploy,
            WatchPaths = ignore.WatchPaths,
            IgnoredPaths = ignore.IgnoredPaths,
            Notes = notes,
        };
        service.Variables.AddRange(variables);
        files.Services.Add(service);
        return files;
    }

    /// <summary>What a site's routing comes over as: the repo's files, read at each deploy.</summary>
    public const string RoutingNote =
        "The site's redirects and headers are in its repo (_redirects, _headers, netlify.toml): Gitberth reads them at each deploy, as Netlify did. Rules it can't apply are listed here and in the deploy's log.";

    // ---- variables ----

    /// <summary>One value of a Netlify variable: its deploy context (all, production, deploy-preview, branch-deploy, dev, branch), and the branch for a branch's.</summary>
    internal sealed record ContextValue(string Context, string? Value, string? Branch = null);

    /// <summary>
    /// A variable's values by Netlify's deploy context as Gitberth's scopes: production's (else all's) for Production,
    /// deploy-preview's (else branch-deploy's, else all's) for Preview, one All when the two are the same. A value only for
    /// local development (dev, dev-server) or for one branch, or a branch deploys' one previews don't take, is a note.
    /// A value that's null can't be read: production's and previews' stay apart unless they're the same one (all's).
    /// </summary>
    internal static List<(EnvScope Scope, string? Value)> Fold(string key, IReadOnlyList<ContextValue> values, List<MoveNote> notes)
    {
        ContextValue? Of(string context) => values.FirstOrDefault(v => v.Context == context);
        var all = Of("all");
        var production = Of("production") ?? all;
        var deployPreview = Of("deploy-preview");
        var branchDeploy = Of("branch-deploy");
        var preview = deployPreview ?? branchDeploy ?? all;
        if (deployPreview is not null && branchDeploy is not null && (deployPreview.Value != branchDeploy.Value || deployPreview.Value is null))
            notes.Add(Info($"{key}'s value for branch deploys isn't brought over: previews here take its deploy preview value."));
        foreach (var branch in values.Where(v => v.Context == "branch"))
            notes.Add(Info($"{key} has a value for the branch {branch.Branch ?? "(unnamed)"} only: it isn't brought over."));
        if (production is null && preview is null)
        {
            if (values.Any(v => v.Context is "dev" or "dev-server"))
                notes.Add(Info($"{key} is only for local development (netlify dev): it isn't brought over."));
            return [];
        }
        if (production is not null && preview is not null && (ReferenceEquals(production, preview) || (production.Value is not null && production.Value == preview.Value)))
            return [(EnvScope.All, production.Value)];
        var scoped = new List<(EnvScope, string?)>();
        if (production is not null) scoped.Add((EnvScope.Production, production.Value));
        if (preview is not null) scoped.Add((EnvScope.Preview, preview.Value));
        return scoped;
    }

    // netlify.toml's environments: [build.environment] for all, [context.<context>.environment] for one context or branch.
    private static List<MoveVariable> Variables(Dictionary<string, object?>? toml, List<MoveNote> notes)
    {
        var byKey = new Dictionary<string, List<ContextValue>>(StringComparer.Ordinal);
        void Add(Dictionary<string, object?>? environment, string context, string? branch = null)
        {
            if (environment is null) return;
            foreach (var (key, value) in environment)
            {
                var text = value switch
                {
                    string s => s,
                    bool b => b ? "true" : "false",
                    long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => null,
                };
                if (text is null) continue;
                if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = [];
                list.Add(new ContextValue(context, text, branch));
            }
        }
        Add(Toml.Table(toml, "build", "environment"), "all");
        if (Toml.Table(toml, "context") is { } contexts)
            foreach (var (name, table) in contexts)
            {
                if (table is not Dictionary<string, object?> context) continue;
                var known = name is "production" or "deploy-preview" or "branch-deploy" or "dev";
                Add(Toml.Table(context, "environment"), known ? name : "branch", known ? null : name);
            }
        var variables = new List<MoveVariable>();
        foreach (var (key, values) in byKey)
            foreach (var (scope, value) in Fold(key, values, notes))
                variables.Add(MoveVariables.Make(key, value, scope, note: "From netlify.toml.", buildTime: true));
        return variables;
    }

    /// <summary>A Node.js version as Netlify takes it (20, 20.11.1, v18, 22.x) as its major (20); null for anything else (lts/*, node).</summary>
    internal static string? NodeMajor(string? version)
    {
        var v = (version ?? "").Trim();
        if (v.StartsWith('v') || v.StartsWith('V')) v = v[1..];
        var end = 0;
        while (end < v.Length && char.IsAsciiDigit(v[end])) end++;
        return end > 0 && end <= 3 && (end == v.Length || v[end] is '.' or 'x') ? v[..end] : null;
    }

    // ---- the build ----

    /// <summary>The publish folder as the app's output folder: from the app's folder (Netlify's UI writes it from the repo's root, base folder first), null for the folder itself.</summary>
    internal static string? Output(string? publish, string? folder)
    {
        var dir = VercelSource.Folder(publish);
        if (dir is null) return null;
        if (folder is not null && dir.StartsWith(folder + "/", StringComparison.Ordinal)) return dir[(folder.Length + 1)..];
        return folder is not null && dir == folder ? null : dir;
    }

    /// <summary>Netlify's names for the frameworks it found (published_deploy.framework) in Vercel's, which BuildSettings.Framework takes.</summary>
    private static readonly Dictionary<string, string> Frameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["next"] = "nextjs", ["gatsby"] = "gatsby", ["hugo"] = "hugo", ["astro"] = "astro", ["nuxt"] = "nuxtjs", ["remix"] = "remix",
        ["react-router"] = "react-router", ["sveltekit"] = "sveltekit-1", ["vite"] = "vite", ["create-react-app"] = "create-react-app",
        ["angular"] = "angular", ["eleventy"] = "eleventy", ["docusaurus"] = "docusaurus-2", ["jekyll"] = "jekyll", ["vue"] = "vue",
        ["svelte"] = "svelte", ["solid-start"] = "solidstart-1", ["hydrogen"] = "hydrogen", ["gridsome"] = "gridsome", ["hexo"] = "hexo",
        ["middleman"] = "middleman", ["zola"] = "zola", ["ember"] = "ember", ["brunch"] = "brunch", ["stencil"] = "stencil",
        ["vuepress"] = "vuepress", ["vitepress"] = "vitepress", ["redwoodjs"] = "redwoodjs", ["tanstack-start"] = "tanstack-start",
    };

    /// <summary>The framework Netlify found, in Vercel's name; null for one Gitberth's detection is left to find (unknown, none).</summary>
    internal static string? Framework(string? netlify) => netlify is not null && Frameworks.TryGetValue(netlify.Trim(), out var vercel) ? vercel : null;

    /// <summary>
    /// A Netlify site is a site (files), unless what builds it runs a server: a server framework (Next.js, Nuxt, Remix,
    /// SvelteKit…, as Vercel's importer has them), Netlify's Next.js plugin, or a next build.
    /// </summary>
    internal static ServiceRole RoleOf(string? framework, string? command, IEnumerable<string>? plugins = null)
    {
        if (framework is not null) return VercelSource.IsStaticFramework(framework) ? ServiceRole.Static : ServiceRole.Web;
        if (plugins?.Any(p => p.Equals("@netlify/plugin-nextjs", StringComparison.OrdinalIgnoreCase)) == true) return ServiceRole.Web;
        return command?.Contains("next build", StringComparison.Ordinal) == true ? ServiceRole.Web : ServiceRole.Static;
    }

    private static readonly HashSet<string> PreviousCommit = new(StringComparer.Ordinal)
    {
        "$CACHED_COMMIT_REF", "${CACHED_COMMIT_REF}", "\"$CACHED_COMMIT_REF\"", "HEAD^", "HEAD~", "HEAD~1", "HEAD^1",
    };

    private static readonly HashSet<string> ThisCommit = new(StringComparer.Ordinal) { "$COMMIT_REF", "${COMMIT_REF}", "\"$COMMIT_REF\"", "HEAD" };

    /// <summary>
    /// netlify.toml's ignore command (it exits 0 to skip a build, as Vercel's Ignored Build Step does) as build filters, when
    /// it's the usual git diff of some paths ($CACHED_COMMIT_REF, $COMMIT_REF); "exit 0" never builds by itself (automatic
    /// deploys off); "exit 1" always does; anything else is a Cant note.
    /// </summary>
    internal static VercelSource.IgnoreFilters Ignore(string? command, string? folder, List<MoveNote> notes)
    {
        var c = (command ?? "").Trim();
        if (c.Length == 0 || c is "exit 1" or "exit 1;" or "false") return new(null, null);
        if (c is "exit 0" or "exit 0;" or "true")
        {
            notes.Add(Info("netlify.toml's ignore command was \"exit 0\", so new commits never deployed by themselves: the app's automatic deploys are off here too."));
            return new(null, null, AutoDeploy: false);
        }
        if (VercelSource.DiffFilters(c, folder, PreviousCommit, ThisCommit) is { } filters) return filters;
        notes.Add(Cant($"netlify.toml's ignore command ({c}) doesn't come over: Gitberth's build filters are file patterns. Set Watch paths and Ignored paths in the app's Settings if new commits should skip some deploys."));
        return new(null, null);
    }

    // [context.deploy-preview], [context.branch-deploy] and a branch's own context, when they build otherwise.
    private static void ContextNotes(Dictionary<string, object?>? toml, List<MoveNote> notes)
    {
        if (Toml.Table(toml, "context") is not { } contexts) return;
        foreach (var (name, value) in contexts)
        {
            if (value is not Dictionary<string, object?> context || name is "production" or "dev") continue;
            var settings = new[] { "command", "publish", "base", "ignore" }.Where(k => Toml.String(context, k) is not null).ToList();
            if (settings.Count == 0) continue;
            notes.Add(Info(name is "deploy-preview" or "branch-deploy"
                ? $"netlify.toml builds {(name == "deploy-preview" ? "deploy previews" : "branch deploys")} their own way ({string.Join(", ", settings)}): previews here are built like production."
                : $"netlify.toml has build settings for the branch {name} only ({string.Join(", ", settings)}): they aren't used here."));
        }
    }

    // ---- what doesn't run here ----

    // netlify.toml's [functions."name"] schedule = "…".
    private static List<(string Name, string Cron)> Schedules(Dictionary<string, object?>? toml)
    {
        var schedules = new List<(string, string)>();
        if (Toml.Table(toml, "functions") is { } functions)
            foreach (var (name, value) in functions)
                if (value is Dictionary<string, object?> f && Toml.String(f, "schedule") is { Length: > 0 } cron)
                    schedules.Add((name, cron));
        return schedules;
    }

    // netlify.toml's [[edge_functions]] (function = "name").
    private static List<string> EdgeFunctions(Dictionary<string, object?>? toml) =>
        Toml.Get(toml, "edge_functions") is List<object?> list
            ? list.OfType<Dictionary<string, object?>>().Select(e => Toml.String(e, "function")).OfType<string>().Distinct().ToList()
            : [];

    // The build plugins Netlify ran a framework with, which Gitberth runs itself.
    private static readonly Dictionary<string, string> FrameworkPlugins = new(StringComparer.OrdinalIgnoreCase)
    {
        ["@netlify/plugin-nextjs"] = "Next.js", ["@netlify/plugin-gatsby"] = "Gatsby", ["@netlify/plugin-angular"] = "Angular",
    };

    /// <summary>
    /// Notes on Netlify's build plugins: one Netlify ran a framework with isn't needed (Gitberth runs the framework
    /// itself); any other doesn't run here.
    /// </summary>
    internal static List<MoveNote> PluginNotes(IEnumerable<string> plugins)
    {
        var all = plugins.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var notes = new List<MoveNote>();
        foreach (var p in all.Where(FrameworkPlugins.ContainsKey))
            notes.Add(Info($"Netlify ran {FrameworkPlugins[p]} through its plugin {p}: Gitberth runs {FrameworkPlugins[p]} itself, so it isn't needed here."));
        var others = all.Where(p => !FrameworkPlugins.ContainsKey(p)).ToList();
        if (others.Count > 0)
            notes.Add(Cant($"{(others.Count == 1 ? "The build plugin" : "The build plugins")} {Words(others)} {(others.Count == 1 ? "doesn't" : "don't")} run here: Gitberth's build runs the build command alone. If the site needs what {(others.Count == 1 ? "it" : "they")} did, add it to the build command."));
        return notes;
    }

    /// <summary>
    /// Notes on the site's Netlify Functions (by name, or the folder they're in), its scheduled functions and its edge
    /// functions (by name, the folder they're in, or only that there are some): none of them runs here yet, so what calls
    /// them gets nothing.
    /// </summary>
    internal static List<MoveNote> FunctionNotes(IReadOnlyList<string> functions, IReadOnlyList<(string Name, string Cron)> schedules, IReadOnlyList<string> edgeFunctions,
        string? functionsFolder, string? edgeFolder = null, bool edgePresent = false)
    {
        var notes = new List<MoveNote>();
        var scheduled = schedules.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var plain = functions.Where(f => !scheduled.Contains(f)).Distinct(StringComparer.Ordinal).ToList();
        if (plain.Count > 0)
            notes.Add(Cant($"{(plain.Count == 1 ? "The Netlify Function" : "The Netlify Functions")} {Words(plain)} {(plain.Count == 1 ? "doesn't" : "don't")} run here yet: the site comes over, but what calls /.netlify/functions/ gets nothing."));
        else if (!string.IsNullOrWhiteSpace(functionsFolder))
            notes.Add(Cant($"The site's Netlify Functions (in {functionsFolder.Trim()}) don't run here yet: the site comes over, but what calls /.netlify/functions/ gets nothing."));
        if (schedules.Count > 0)
            notes.Add(Cant($"{(schedules.Count == 1 ? "The scheduled function" : "The scheduled functions")} {Words(schedules.Select(s => $"{s.Name} ({s.Cron})").ToList())} {(schedules.Count == 1 ? "doesn't" : "don't")} run here: Netlify Functions don't run here yet. To keep {(schedules.Count == 1 ? "its" : "their")} job, make a scheduled command of an app that does the same."));
        if (edgeFunctions.Count > 0)
            notes.Add(Cant($"{(edgeFunctions.Count == 1 ? "The edge function" : "The edge functions")} {Words(edgeFunctions)} {(edgeFunctions.Count == 1 ? "doesn't" : "don't")} run here: Netlify Edge Functions only run on Netlify."));
        else if (!string.IsNullOrWhiteSpace(edgeFolder) || edgePresent)
            notes.Add(Cant($"The site's Netlify Edge Functions{(string.IsNullOrWhiteSpace(edgeFolder) ? "" : $" (in {edgeFolder.Trim()})")} don't run here: they only run on Netlify."));
        return notes;
    }

    private static string Words(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
