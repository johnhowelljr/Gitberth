using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>
/// Looks at a checked-out repo and decides how to build and run it.
/// First match wins: the repo's own Dockerfile, then .NET, then Node.js, then a static site.
/// </summary>
public sealed partial class ProjectAnalyzer
{
    private static readonly string[] SpaMarkers = ["vite", "react-scripts", "@angular/core", "@vue/cli-service"];

    private static readonly string[] ServerMarkers =
    [
        "express", "fastify", "koa", "@hapi/hapi", "@nestjs/core", "hono", "@hono/node-server", "restify", "polka",
        "@remix-run/node", "@remix-run/serve", "@react-router/node", "@react-router/serve", "@angular/ssr",
        "@tanstack/react-start", "@tanstack/start", "vike", "socket.io", "@adonisjs/core", "elysia",
        "@strapi/strapi", "@feathersjs/feathers", "sails", "@loopback/core",
    ];

    internal static readonly string[] StaticDirs = ["", "public", "www", "site", "docs", "html", "src", "dist", "build"];

    /// <param name="repoRoot">The checked-out repo. With <see cref="AnalyzeOptions.AppDir"/> set, the app in that folder is analyzed.</param>
    /// <summary>The hint that picks the Node app at a folder that also has a Dockerfile or a .NET project.</summary>
    public const string NodeHint = "package.json";

    public DetectionResult Analyze(string repoRoot, AnalyzeOptions? options = null)
    {
        var (result, appRoot, files) = Detect(repoRoot, options ?? new AnalyzeOptions());
        if (files is not null) result.EnvSuggestions.AddRange(EnvScanner.Scan(appRoot, files, result.Kind));
        return result;
    }

    private static (DetectionResult Result, string AppRoot, RepoFiles? Files) Detect(string repoRoot, AnalyzeOptions options)
    {
        if (NormalizeDir(options.AppDir) is not { } appDir)
            return (Unknown("Subfolder outside the repo", $"The subfolder '{options.AppDir}' isn't inside the repo."), repoRoot, null);
        var appRoot = appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        var files = RepoFiles.Scan(appRoot);
        var settings = SettingsOf(options);
        // Settings the Settings tab would refuse (a command on two lines would be two of the Dockerfile's) aren't used.
        if (settings is not null && Apps.BuildSettingsRules.Problems(settings) is [var bad, ..])
            return (Problem($"Its build settings can't be used. {bad}"), appRoot, files);
        // The web process with no Procfile to read is the app's default: it starts as detected, everywhere below.
        var defaultWeb = settings is not null && DefaultWeb(appRoot, settings);
        if (defaultWeb)
        {
            options = options with { Build = settings! with { Process = null } };
            settings = SettingsOf(options);
        }
        List<LanguageMatch>? matches = null;
        List<LanguageMatch> Matches() => matches ??= Languages.All
            .Select(l => l.Detect(repoRoot, appDir, files, options)).OfType<LanguageMatch>().ToList();
        // Only a Node app is built from the repo root; the others build from their own folder, as before. A Dockerfile the
        // app's build settings name comes first: it's what the app is built with.
        var result = (settings?.DockerfilePath is { } dockerfile ? SettingsDockerfile(repoRoot, appDir, dockerfile) : null)
            ?? (Languages.ForHint(options.ProjectHint) is { } chosen ? InFolder(chosen.Detect(repoRoot, appDir, files, options)?.Result, appDir) : null)
            ?? (options.ProjectHint == NodeHint ? DetectNode(repoRoot, appDir, options) : null)
            ?? DetectDockerfile(repoRoot, appDir, options.ProjectHint)
            ?? InFolder(DetectDotNet(files, options), appDir)
            // A site of files whose only Python is its api/ functions, as on Vercel: not a Python app.
            ?? (FunctionsSite(repoRoot, appDir, appRoot, files) ? InFolder(DetectStatic(appRoot, StaticFolder(repoRoot, appDir, appRoot, settings)), appDir) : null)
            // A Django, Rails or Laravel app often has a package.json that only builds its front-end assets.
            ?? (NodeServes(appRoot) ? null : InFolder(Matches().FirstOrDefault(m => m.Strong)?.Result, appDir))
            ?? DetectNode(repoRoot, appDir, options)
            ?? InFolder(Matches().FirstOrDefault()?.Result, appDir)
            ?? InFolder(DetectStatic(appRoot, StaticFolder(repoRoot, appDir, appRoot, settings)), appDir)
            // Nothing Gitberth knows: Railpack may know it (DetectionResult.Unrecognized).
            ?? Unknown("Unknown project type", "No Dockerfile, .NET project, package.json, other app or index.html was found. Customize the Dockerfile to build it anyway.", unrecognized: true);
        if (result.Kind == ProjectKind.Unknown) result.BuildContext = appDir;
        if (result.Kind is ProjectKind.Static or ProjectKind.NodeSpa or ProjectKind.DotNetWasm) WithRouting(result, repoRoot, appDir, settings, options.DefaultNodeMajor);
        if (settings is not null) WithStartCommand(result, appRoot, appDir, settings);
        if (defaultWeb && result.SettingsProblem is null) Settled(result, DefaultWebLine);
        return (result, appRoot, files);
    }

    /// <summary>
    /// A site Gitberth serves with nginx gets its repo's routing in that nginx config (<see cref="HostRouting"/>: its
    /// vercel.json's, else Netlify's files', else its build settings'), so it applies on every address: the LAN port and the
    /// domains alike. What can't be done is said in <see cref="DetectionResult.RoutingNotes"/>.
    /// </summary>
    private static void WithRouting(DetectionResult r, string repoRoot, string appDir, Apps.BuildSettings? settings = null, int defaultNode = NodeVersions.DefaultMajor)
    {
        if (r.Dockerfile is null) return;
        var found = HostRouting.For(repoRoot, appDir, settings?.Routing, settings?.OutputDirectory);
        var functions = r.FunctionsBuild is null ? FunctionSet.None : ApiFunctions.Find(repoRoot, appDir);
        var withFunctions = functions.Any && WithFunctions(r, repoRoot, appDir, settings, defaultNode, functions,
            found.Json is null ? RoutingRules.None : VercelRouting.Parse(found.Json));
        if (found.Json is null) return;
        var rules = VercelRouting.Parse(found.Json);
        string? routed = null;
        if (!withFunctions && (routed = DockerfileTemplates.WithRouting(r.Dockerfile, rules)) is null) return;
        r.AppliesRouting = true;
        r.RoutingNotes.AddRange(found.Notes);
        r.RoutingNotes.AddRange(rules.Skipped);
        if (!rules.Any) return;
        if (routed is not null) r.Dockerfile = routed;
        r.RoutingSummary = $"Routing from {found.File}: {rules.Summary}. It's in the site's nginx config, so it applies on the LAN port and on every domain.";
        var of = HostRouting.RoutingOf(found.File!);
        r.Evidence.Add($"{(of.StartsWith("the ", StringComparison.Ordinal) ? "The" + of[3..] : of)} ({rules.Summary}) goes into the site's nginx config");
    }

    /// <summary>
    /// A site's api/ functions in its Dockerfile, with its routing (<see cref="DockerfileTemplates.WithFunctions"/>): the
    /// Node they run on (the app's, or for a site without a package.json its .nvmrc, its build settings' or Gitberth's
    /// default) and, for Python ones, the requirements the app gives (requirements.txt, api/requirements.txt, or
    /// pyproject.toml's dependencies). False when the Dockerfile isn't one functions go into.
    /// </summary>
    private static bool WithFunctions(DetectionResult r, string repoRoot, string appDir, Apps.BuildSettings? settings, int defaultNode, FunctionSet functions, RoutingRules rules)
    {
        var appRoot = appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        var build = r.FunctionsBuild!;
        if (build.Node == 0)
        {
            var (node, source) = NodeVersions.Resolve(appRoot, null, defaultNode);
            if (source == NodeVersions.DefaultSource && SettingsNode(settings, defaultNode) is int settled) node = settled;
            build = build with { Node = node };
        }
        if (functions.HasPython)
        {
            if (File.Exists(Path.Combine(appRoot, "requirements.txt"))) build = build with { Requirements = "requirements.txt" };
            else if (File.Exists(Path.Combine(appRoot, "api", "requirements.txt"))) build = build with { Requirements = "api/requirements.txt" };
            else if (ReadFirst(appRoot, "pyproject.toml") is { } toml)
            {
                try
                {
                    // Each goes on a line of the requirements file Gitberth writes in the Dockerfile: only what reads as a
                    // requirement, never a line that ends its heredoc or a pip option (the security review of phase A).
                    var dependencies = Toml.Strings(Toml.Parse(toml), "project", "dependencies").ToList();
                    var requirements = dependencies.Where(DockerfileTemplates.IsRequirement).Select(d => d.Trim()).ToList();
                    build = build with { Packages = requirements };
                    if (dependencies.Count - requirements.Count is var left and > 0)
                        r.Warnings.Add(left == 1
                            ? "1 of pyproject.toml's dependencies isn't installed: it doesn't read as a Python requirement (PEP 508), like requests>=2.31."
                            : $"{left} of pyproject.toml's dependencies aren't installed: they don't read as Python requirements (PEP 508), like requests>=2.31.");
                }
                catch (FormatException) { }
            }
        }
        if (DockerfileTemplates.WithFunctions(r.Dockerfile!, rules, functions, build) is not { } dockerfile) return false;
        r.Dockerfile = dockerfile;
        r.Functions = functions;
        r.Evidence.Add($"Runs {(functions.Functions.Count == 1 ? "1 function" : $"{functions.Functions.Count} functions")} from api/ ({functions.Runtimes}) beside its files, as Vercel does");
        return true;
    }

    /// <summary>
    /// Whether a folder without a package.json is a site of files (an index.html where a site's are) whose only Python files
    /// are in api/, with Python functions there: Vercel serves it as files and runs those as functions, so it isn't taken for
    /// a Python app because of its requirements.txt.
    /// </summary>
    private static bool FunctionsSite(string repoRoot, string appDir, string appRoot, RepoFiles files)
    {
        if (files.Exists("package.json")) return false;
        var python = files.Files.Where(f => f.EndsWith(".py", StringComparison.OrdinalIgnoreCase)).ToList();
        return python.Count > 0 && python.All(f => f.StartsWith("api/", StringComparison.Ordinal))
            && StaticDirs.Any(d => File.Exists(Path.Combine(appRoot, d, "index.html"))) && ApiFunctions.Find(repoRoot, appDir).HasPython;
    }

    /// <summary>
    /// Whether a package.json without a framework is a site of files with api/ functions (Vercel's "Other"), rather than a
    /// server: nothing starts it (no production start script, no entry file that listens), and its api/ has functions.
    /// </summary>
    private static bool OtherSite(string repoRoot, string appDir, string root, PackageJson pkg) =>
        !ServerMarkers.Any(pkg.Has) && !SsrFrameworks.Any(pkg.Has) && ProductionScript(pkg) is null && !ServesFromEntry(root, pkg)
        && ApiFunctions.Find(repoRoot, appDir).Any;

    /// <summary>
    /// A site of files with api/ functions and a package.json but no framework, as Vercel's "Other" preset serves it: its
    /// build script runs when it has one, and its output folder (vercel.json's or its build settings'), else public/ when
    /// there is one, else the app's folder, is served as files.
    /// </summary>
    private static DetectionResult Other(DetectionResult r, string root, NodeBuild b, int node, VercelConfig? vercel)
    {
        var outDir = vercel?.OutputDirectory is { } own && NormalizeDir(own) is { } normalized ? normalized
            : Directory.Exists(Path.Combine(root, "public")) ? "public" : "";
        r.Kind = b.Build is null ? ProjectKind.Static : ProjectKind.NodeSpa;
        r.Title = "Static website";
        r.ContainerPort = 80;
        var where = outDir.Length == 0 ? "the app's folder" : $"{outDir}/";
        r.Evidence.Add(b.Build is null ? $"No framework, so {where} is served as files by nginx, as Vercel does"
            : $"No framework: it builds with `{b.Build}`, and {where} is served as files by nginx, as Vercel does");
        r.Dockerfile = DockerfileTemplates.OtherStatic(node, b with { OwnStart = false }, outDir);
        r.FunctionsBuild = new FunctionsBuild(node, b, HtmlIsAppFolder: outDir.Length == 0);
        return r;
    }

    // Frameworks that render on a Node server, besides the server frameworks in ServerMarkers.
    private static readonly string[] SsrFrameworks = ["next", "nuxt", "@sveltejs/kit", "astro", "gatsby", "@remix-run/dev", "@solidjs/start", "@builder.io/qwik-city"];

    /// <summary>
    /// Whether the folder's package.json runs a server of its own (a server or SSR framework, or a start script that runs
    /// node), rather than only building front-end assets for an app in another language.
    /// </summary>
    internal static bool NodeServes(string folder)
    {
        var path = Path.Combine(folder, "package.json");
        if (!File.Exists(path)) return false;
        try
        {
            var pkg = PackageJson.Load(path);
            return ServerMarkers.Any(pkg.Has) || SsrFrameworks.Any(pkg.Has)
                || (pkg.Scripts.TryGetValue("start", out var start) && NodeStartScript().IsMatch(start));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>"./web/", "web\api" → "web", "web/api"; any folder name is kept as typed. Null when it climbs out of the repo.</summary>
    internal static string? NormalizeDir(string? dir)
    {
        var parts = new List<string>();
        foreach (var part in (dir ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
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

    private static DetectionResult? InFolder(DetectionResult? r, string appDir)
    {
        if (r is not null) r.BuildContext = appDir;
        return r;
    }

    private static DetectionResult Unknown(string title, string warning, bool unrecognized = false)
    {
        var r = new DetectionResult { Kind = ProjectKind.Unknown, Title = title, Unrecognized = unrecognized };
        r.Warnings.Add(warning);
        return r;
    }

    internal static bool IsDockerfileName(string name) =>
        name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.Equals("Containerfile", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);

    private static DetectionResult? DetectDockerfile(string repoRoot, string appDir, string? hint)
    {
        var appRoot = appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        var name = hint is not null && !hint.Contains('/') && IsDockerfileName(hint) && File.Exists(Path.Combine(appRoot, hint)) ? hint
            : new[] { "Dockerfile", "dockerfile", "Containerfile" }.FirstOrDefault(n => File.Exists(Path.Combine(appRoot, n)));
        if (name is null) return null;
        var path = RepoFiles.Join(appDir, name);
        return RepoDockerfile(repoRoot, appDir, path, RepoFiles.ReadBounded(Path.Combine(appRoot, name), RepoFiles.MaxDockerfile) ?? "", $"Found {path} in the repo; it's used as-is");
    }

    /// <summary>
    /// The repo's Dockerfile at <paramref name="path"/> (from the repo root), built as it is: from the app's folder, or from
    /// the repo root when its COPY lines expect that.
    /// </summary>
    private static DetectionResult RepoDockerfile(string repoRoot, string appDir, string path, string text, string evidence)
    {
        var expose = ExposeLine().Match(text);
        var r = new DetectionResult
        {
            Kind = ProjectKind.Dockerfile,
            Title = "Your Dockerfile",
            RepoDockerfile = path,
            BuildContext = appDir.Length == 0 ? "" : DockerContext(repoRoot, appDir, text),
            ContainerPort = expose.Success ? int.Parse(expose.Groups[1].Value, CultureInfo.InvariantCulture) : null,
        };
        r.Evidence.Add(evidence);
        if (appDir.Length > 0)
            r.Evidence.Add(r.BuildContext.Length == 0 ? "Built from the repo root, which its COPY lines expect" : $"Built from {appDir}/");
        if (r.ContainerPort is null) r.Warnings.Add("The Dockerfile has no EXPOSE line, so set the container port yourself.");
        return r;
    }

    /// <summary>
    /// A Dockerfile in a sub-folder is built either from that folder (`docker build folder`) or from the repo root
    /// (`docker build -f folder/Dockerfile .`). Its COPY and ADD sources show which: count what exists relative to each.
    /// </summary>
    internal static string DockerContext(string repoRoot, string dir, string dockerfile)
    {
        var folder = Path.Combine(repoRoot, dir.Replace('/', Path.DirectorySeparatorChar));
        int fromRoot = 0, fromFolder = 0;
        foreach (var source in CopySources(dockerfile))
        {
            if (PathExists(repoRoot, source)) fromRoot++;
            if (PathExists(folder, source)) fromFolder++;
        }
        if (fromRoot != fromFolder) return fromRoot > fromFolder ? "" : dir;
        // Nothing tells them apart (say, only `COPY . .`): a folder with its own project files is built from there,
        // while one that only holds Docker files (docker/, deploy/) is built from the root.
        return ProjectFiles.Any(p => PathExists(folder, p)) ? dir : "";
    }

    private static readonly string[] ProjectFiles =
        ["package.json", "*.csproj", "*.fsproj", "*.sln", "go.mod", "requirements.txt", "pyproject.toml", "Cargo.toml", "Gemfile", "pom.xml", "build.gradle", "composer.json", "index.html", "src"];

    /// <summary>The local source paths of COPY and ADD lines, leaving out copies from other stages and URLs. Wildcards are kept.</summary>
    internal static IEnumerable<string> CopySources(string dockerfile)
    {
        foreach (var instruction in ContinuedLines().Replace(dockerfile, " ").Split('\n'))
        {
            var m = CopyLine().Match(instruction);
            if (!m.Success || instruction.Contains("<<", StringComparison.Ordinal)) continue;
            // Flags (--from, --chown, --link) come first; then either plain words or a JSON array.
            var rest = m.Groups[2].Value.Trim();
            var copiesFromStage = false;
            while (rest.StartsWith("--", StringComparison.Ordinal))
            {
                var end = rest.IndexOfAny([' ', '\t']);
                copiesFromStage |= rest.StartsWith("--from", StringComparison.OrdinalIgnoreCase);
                rest = end < 0 ? "" : rest[end..].TrimStart();
            }
            if (copiesFromStage) continue;
            List<string> paths;
            if (rest.StartsWith('['))
            {
                try { paths = JsonSerializer.Deserialize<List<string>>(rest) ?? []; }
                catch (JsonException) { continue; }
            }
            else
            {
                paths = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            foreach (var source in paths.Take(paths.Count - 1))
            {
                if (source.Contains("://", StringComparison.Ordinal)) continue;
                // Strip "./" and leading slashes only, so dotfiles like .npmrc keep their name.
                var clean = source.Replace('\\', '/');
                while (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];
                clean = clean.TrimStart('/').TrimEnd('/');
                if (clean is not ("" or ".")) yield return clean;
            }
        }
    }

    /// <summary>Whether a path exists under root; a wildcard (package*.json, apps/*/package.json) counts when anything matches it.</summary>
    private static bool PathExists(string root, string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string> { root };
        foreach (var part in parts)
        {
            var next = new List<string>();
            foreach (var dir in current.Where(Directory.Exists))
            {
                if (part.IndexOfAny(['*', '?', '[']) < 0)
                {
                    var path = Path.Combine(dir, part);
                    if (File.Exists(path) || Directory.Exists(path)) next.Add(path);
                    continue;
                }
                try { next.AddRange(Directory.EnumerateFileSystemEntries(dir, part.Replace('[', '?').Replace(']', '?')).Take(20)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            if (next.Count == 0) return false;
            current = next;
        }
        return true;
    }

    private static DetectionResult? DetectDotNet(RepoFiles files, AnalyzeOptions options)
    {
        var projects = files.WithExtension(".csproj", ".fsproj").Select(p => DotNetProject.Load(files, p)).OfType<DotNetProject>().ToList();
        if (projects.Count == 0) return null;

        var runnable = projects.Where(p => p.Kind != DotNetKind.Library)
            .OrderBy(p => p.Kind switch { DotNetKind.Web => 0, DotNetKind.Wasm => 1, DotNetKind.Worker => 2, _ => 3 })
            .ThenBy(p => p.LooksLikeClient)
            .ThenBy(p => p.RelativePath.Count(c => c == '/'))
            .ThenBy(p => p.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var chosen = runnable.FirstOrDefault(p => options.ProjectHint is not null && p.RelativePath.Equals(options.ProjectHint, StringComparison.OrdinalIgnoreCase))
            ?? runnable.FirstOrDefault();
        if (chosen is null)
        {
            // Only libraries/tests: maybe it's a Node app with a .NET helper; let the other detectors try.
            return projects.Any(p => p.IsLegacyFramework) ? NetFrameworkUnsupported() : null;
        }

        var tfm = chosen.ResolveTargetFramework(files);
        if (tfm is { IsNetFramework: true }) return NetFrameworkUnsupported();

        var r = new DetectionResult
        {
            SelectedProject = chosen.RelativePath,
            ProjectCandidates = runnable.Select(p => p.RelativePath).ToList(),
            DockerIgnore = DockerfileTemplates.DotNetIgnore,
        };
        r.Evidence.Add($"Found {chosen.RelativePath} ({chosen.Sdk})");
        var solution = files.Files.FirstOrDefault(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase));
        if (solution is not null) r.Evidence.Add($"Solution {solution}");
        if (runnable.Count > 1) r.Warnings.Add($"Found {runnable.Count} runnable projects and picked {chosen.RelativePath}. Choose another one if that's wrong.");

        if (tfm is null)
        {
            var latest = DockerfileTemplates.LatestDotNet;
            tfm = new TargetFrameworkInfo($"net{latest}.0", $"{latest}.0", latest, false, false);
            r.Warnings.Add($"Couldn't read the target framework, so {tfm.Moniker} is assumed.");
        }
        else
        {
            r.Evidence.Add($"Target framework {tfm.Moniker}");
        }
        if (tfm.WindowsOnly) r.Warnings.Add($"{tfm.Moniker} targets Windows and won't run in a Linux container.");
        if (tfm.Major > DockerfileTemplates.LatestDotNet) r.Warnings.Add($"{tfm.Moniker} is newer than Gitberth knows about, so the -preview images are used.");
        else if (tfm.Major is 8 or 9) r.Warnings.Add($"{tfm.Moniker} reaches end of support on Nov 10, 2026. Plan the move to net10.0.");
        else if (tfm.Major < 8) r.Warnings.Add($"{tfm.Moniker} is out of support. The build may still work, but net10.0 is recommended.");

        var tag = DockerfileTemplates.DotNetTag(tfm);
        var dir = chosen.Directory;
        var needsNode = files.Files.Any(f => f.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase))
            || files.Exists(RepoFiles.Join(dir, "package.json"))
            || files.Exists(RepoFiles.Join(dir, "ClientApp/package.json"));
        if (needsNode) r.Evidence.Add("JavaScript front end found, so Node is added to the build stage");

        switch (chosen.Kind)
        {
            case DotNetKind.Web:
                r.Kind = ProjectKind.DotNetWeb;
                r.Title = $"ASP.NET Core ({tfm.Moniker})";
                r.ContainerPort = 8080;
                r.Dockerfile = DockerfileTemplates.DotNetWeb(tag, tfm.Major, chosen.RelativePath, chosen.AssemblyName, needsNode);
                r.Evidence.Add("Listens on port 8080 (ASPNETCORE_HTTP_PORTS)");
                break;
            case DotNetKind.Wasm:
                r.Kind = ProjectKind.DotNetWasm;
                r.Title = $"Blazor WebAssembly ({tfm.Moniker})";
                r.ContainerPort = 80;
                r.Dockerfile = DockerfileTemplates.DotNetWasm(tag, chosen.RelativePath);
                r.Evidence.Add("The published wwwroot is served by nginx");
                break;
            default:
                r.Kind = ProjectKind.DotNetWorker;
                r.Title = chosen.Kind == DotNetKind.Worker ? $".NET worker ({tfm.Moniker})" : $".NET console app ({tfm.Moniker})";
                r.Dockerfile = DockerfileTemplates.DotNetWorker(tag, tfm.Major, chosen.RelativePath, chosen.AssemblyName, chosen.UsesAspNetCore);
                r.Evidence.Add("No HTTP port; it runs as a background process");
                break;
        }
        return r;
    }

    private static DetectionResult NetFrameworkUnsupported() =>
        Unknown(".NET Framework project", ".NET Framework projects can't run in Linux containers; only SDK-style .NET 6+ projects are supported.");

    private static DetectionResult? DetectNode(string repoRoot, string appDir, AnalyzeOptions options)
    {
        var settings = SettingsOf(options);
        var r = DetectNodeApp(repoRoot, appDir, options, settings, out var vercel);
        if (r is not null) SettingsEvidence(r, vercel);
        return r;
    }

    /// <param name="vercel">The folder's vercel.json with what it doesn't say from its netlify.toml and the app's build settings (<see cref="VercelConfig.With(VercelConfig?, NetlifyConfig?, Apps.BuildSettings?)"/>).</param>
    private static DetectionResult? DetectNodeApp(string repoRoot, string appDir, AnalyzeOptions options, Apps.BuildSettings? settings, out VercelConfig? vercel)
    {
        vercel = null;
        var root = appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        var path = Path.Combine(root, "package.json");
        if (!File.Exists(path)) return null;
        PackageJson pkg;
        try
        {
            pkg = PackageJson.Load(path);
        }
        catch (JsonException)
        {
            return InFolder(Unknown("Node.js (unreadable package.json)", "package.json isn't valid JSON."), appDir);
        }

        var pm = PackageManager.Detect(root, pkg);
        var (node, nodeSource) = NodeVersions.Resolve(root, pkg.EnginesNode, options.DefaultNodeMajor);
        // A sub-folder app often relies on the repo root's .nvmrc.
        if (appDir.Length > 0 && pkg.EnginesNode is null && nodeSource == NodeVersions.DefaultSource)
            (node, nodeSource) = NodeVersions.Resolve(repoRoot, null, options.DefaultNodeMajor);
        // The repo pins none: the version its build settings give, as the host it came from ran it.
        if (nodeSource == NodeVersions.DefaultSource && SettingsNode(settings, options.DefaultNodeMajor) is int settled)
            (node, nodeSource) = (settled, "its build settings");
        // The folder's vercel.json, then its netlify.toml's build command and publish folder, then its build settings: a
        // field the repo's vercel.json sets still wins over netlify.toml's, as it did before netlify.toml was read at all.
        vercel = VercelConfig.With(VercelConfig.Load(root), NetlifyConfig.Find(repoRoot, appDir), settings);
        // A command or folder with a line break would be two of the Dockerfile's lines, the second of the repo's making.
        if (vercel?.Unusable() is { } unusable) return InFolder(Problem(unusable, RepoProblemTitle), appDir);
        var r = new DetectionResult { DockerIgnore = DockerfileTemplates.NodeIgnore };
        // A server that needs Bun itself (Elysia, Bun.serve, a start script that runs bun) builds and runs on Bun's image.
        var bunReason = BuildsFrontEnd(pkg) ? null : BunReason(root, pkg, pm);
        if (bunReason is not null) pm = PackageManager.Bun(root);
        var b = PlanBuild(repoRoot, appDir, pkg, pm, vercel, r, onBun: bunReason is not null) with { OwnStart = OwnStart(settings) };
        // A workspace member installs with the workspace's package manager, from the lockfile at the workspace root.
        var installer = b.Pm;
        r.Evidence.Insert(0, $"Found {RepoFiles.Join(appDir, "package.json")}; dependencies install with {installer.Name}{(installer.HasLockfile ? " from the lockfile" : "")}");
        r.Evidence.Insert(1, bunReason is null ? $"Node {node} ({nodeSource})" : $"Runs on Bun (oven/bun:{b.Bun}), because {bunReason}");
        if (bunReason is null && nodeSource == "its build settings") r.SettingsUsed.Add($"Node {node} ({nodeSource})");
        else if (bunReason is null && nodeSource != NodeVersions.DefaultSource) r.RepoSays.Add(RepoWords.Node(node, nodeSource));
        if (!installer.HasLockfile)
            r.Warnings.Add(installer.IsBun ? "No bun.lock is committed, so each build may resolve different dependency versions."
                : "No lockfile is committed, so each build may resolve different dependency versions.");
        if (bunReason is null) r.Warnings.AddRange(NodeVersions.Warnings(node));

        if (pkg.Has("next"))
        {
            var config = ReadFirst(root, "next.config.js", "next.config.mjs", "next.config.ts", "next.config.cjs", "next.config.mts") ?? "";
            if (NextExport().IsMatch(config)) return Spa(r, pkg, b, "Next.js (static export)", node, vercel?.OutputDirectory ?? "out", spaFallback: false);
            // Standalone output nests an app in a sub-folder under its path, so those run with `next start` instead. A start
            // command of the app's own needs everything it was built with: one stage.
            var standalone = NextStandalone().IsMatch(config) && b.AppDir.Length == 0 && !b.OwnStart;
            // A start script that runs `next dev` would serve a development build.
            var devStart = pkg.Scripts.TryGetValue("start", out var nextStart) && IsDevCommand(pkg, nextStart);
            r.Kind = ProjectKind.NextJs;
            r.Title = standalone ? "Next.js (standalone)" : "Next.js";
            r.ContainerPort = 3000;
            r.Dockerfile = standalone
                ? DockerfileTemplates.NextStandalone(node, b, Directory.Exists(Path.Combine(root, "public")))
                : DockerfileTemplates.NextServer(node, b, pkg.Scripts.ContainsKey("start") && !devStart);
            if (devStart && !standalone) r.Evidence.Add($"The start script (`{nextStart}`) runs a development server, so Gitberth runs `next start` instead");
            if (!standalone && b.AppDir.Length == 0) r.Evidence.Add("Tip: output: 'standalone' in next.config makes a much smaller image");
            return r;
        }
        if (pkg.Has("nuxt"))
        {
            r.Kind = ProjectKind.Nuxt;
            r.Title = "Nuxt";
            r.ContainerPort = 3000;
            // A start command of the app's own needs everything it was built with: one stage, rather than only .output.
            r.Dockerfile = b.OwnStart ? DockerfileTemplates.NodeServer(node, b, ["node", ".output/server/index.mjs"], 3000) : DockerfileTemplates.Nuxt(node, b);
            return r;
        }
        if (pkg.Has("@sveltejs/kit"))
        {
            if (pkg.Has("@sveltejs/adapter-node"))
            {
                r.Kind = ProjectKind.SvelteKit;
                r.Title = "SvelteKit (adapter-node)";
                r.ContainerPort = 3000;
                r.Dockerfile = DockerfileTemplates.SvelteKitNode(node, b);
                return r;
            }
            if (pkg.Has("@sveltejs/adapter-static")) return Spa(r, pkg, b, "SvelteKit (static)", node, vercel?.OutputDirectory ?? "build", spaFallback: true);
            if (SvelteKitVercelAdapter(root) is { } adapter) return SvelteKitOnNode(r, pkg, b, node, adapter);
            r.Warnings.Add("SvelteKit needs @sveltejs/adapter-node (or adapter-static) to run in Docker; falling back to the start script.");
        }
        else if (pkg.Has("astro") && AstroAdapter(root, pkg) is { } astro)
        {
            return Astro(r, pkg, b, node, vercel, astro);
        }
        else if (pkg.Has("astro") && !pkg.Has("@astrojs/node"))
        {
            return Spa(r, pkg, b, "Astro (static)", node, vercel?.OutputDirectory ?? "dist", spaFallback: false);
        }
        else if (SpaMarkers.Any(pkg.Has) && !ServerMarkers.Any(pkg.Has))
        {
            var (outDir, label) = SpaOutput(root, pkg);
            return Spa(r, pkg, b, label, node, vercel?.OutputDirectory ?? outDir, spaFallback: true);
        }

        // No framework and nothing that starts a server, but functions in api/: a site of files with its functions, as on Vercel.
        if (!b.OwnStart && OtherSite(repoRoot, appDir, root, pkg)) return Other(r, root, b, node, vercel);
        return NodeServer(r, root, pkg, b, node);
    }

    /// <summary>Whether one of the front-end branches above builds the app, rather than the server one. Those never run on Bun.</summary>
    private static bool BuildsFrontEnd(PackageJson pkg) =>
        pkg.Has("next") || pkg.Has("nuxt") || pkg.Has("@sveltejs/kit") || pkg.Has("astro") || (SpaMarkers.Any(pkg.Has) && !ServerMarkers.Any(pkg.Has));

    /// <summary>
    /// How to install and build a Node app. When vercel.json says how, that wins: it's how the app is built today.
    /// Otherwise the app gets its own install, plus one for each other folder that its scripts work in
    /// (`cd admin &amp;&amp; npm run build`, `cd .. &amp;&amp; npm run x`) or that it depends on with "file:". Workspace members are left to the
    /// workspace root's install. An app in a sub-folder is built from the repo root so all of that is in reach. On Bun's
    /// image (<paramref name="onBun"/>) bun is the only package manager, so every folder installs with it.
    /// </summary>
    private static NodeBuild PlanBuild(string repoRoot, string appDir, PackageJson pkg, PackageManager pm, VercelConfig? vercel, DetectionResult r, bool onBun = false)
    {
        // A folder name that can't go into a Dockerfile unquoted (spaces and the like) is built from its own folder instead.
        var rootContext = appDir.Length > 0 && NodeScripts.IsSafePath(appDir);
        r.BuildContext = rootContext ? "" : appDir;
        var start = rootContext ? appDir : "";
        var baseRoot = rootContext || appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        PackageManager Manager(string folder, PackageJson p) => onBun ? PackageManager.Bun(folder) : PackageManager.Detect(folder, p);
        string? BunTag(bool used) => used || onBun ? BunVersions.Tag(pkg) : null;

        // What the repo decides about its install, whatever the app's settings say: the deploy log says it too.
        void Repo(string line)
        {
            r.Evidence.Add(line);
            r.RepoSays.Add(line);
        }

        // Where its build command came from: its vercel.json, its netlify.toml or its build settings (the last two said in the deploy log too).
        void BuildFrom(string command)
        {
            if (vercel!.FromToml(VercelConfig.BuildField)) Settled(r, $"Builds with the build command in its netlify.toml, `{command}`");
            else if (vercel.Settled(VercelConfig.BuildField)) Settled(r, $"Builds with the build command in its build settings, `{command}`");
            else r.Evidence.Add("Builds the way its vercel.json says");
        }

        if (vercel?.InstallCommand is { } install)
        {
            if (!vercel.Settled(VercelConfig.InstallField) && !vercel.Settled(VercelConfig.BuildField) && !vercel.FromToml(VercelConfig.BuildField))
                Repo(RepoWords.VercelInstallsAndBuilds);
            else
            {
                if (vercel.Settled(VercelConfig.InstallField)) Settled(r, $"Installs with the install command in its build settings, `{install}`");
                else Repo(RepoWords.VercelInstalls);
                if (vercel.BuildCommand is { } settledBuild) BuildFrom(settledBuild);
            }
            var corepackNeeded = pm.UsesCorepack || install.Contains("pnpm", StringComparison.Ordinal) || install.Contains("yarn", StringComparison.Ordinal);
            var vercelBuild = vercel.BuildCommand ?? (pkg.Scripts.ContainsKey("build") ? pm.Run("build") : null);
            var bun = pm.IsBun || PackageManager.RunsBun(install) || (vercelBuild is not null && PackageManager.RunsBun(vercelBuild));
            return new NodeBuild(pm, start, [$"RUN {PackageManager.CacheMountFor(install)}{install}"], vercelBuild, corepackNeeded, BinOnPath: true)
            {
                Bun = BunTag(bun), OnBun = onBun,
            };
        }
        if (vercel?.BuildCommand is { } ownBuild) BuildFrom(ownBuild);

        var packages = new Dictionary<string, PackageJson?>(StringComparer.Ordinal) { [start] = pkg };
        PackageJson? Package(string dir)
        {
            if (packages.TryGetValue(dir, out var known)) return known;
            var file = Path.Combine(baseRoot, dir.Replace('/', Path.DirectorySeparatorChar), "package.json");
            try { return packages[dir] = File.Exists(file) ? PackageJson.Load(file) : null; }
            catch (JsonException)
            {
                r.Warnings.Add($"{RepoFiles.Join(dir, "package.json")} isn't valid JSON, so its dependencies aren't installed.");
                return packages[dir] = null;
            }
        }

        // The package whose workspaces would cover the others: the repo root's for a sub-folder app, the app's own otherwise.
        var workspaceRoot = Package("");
        var pnpmGlobs = PnpmWorkspaceGlobs(baseRoot);
        bool Member(string dir) => dir.Length > 0
            && ((pnpmGlobs is not null && NodeScripts.IsWorkspace(dir, pnpmGlobs)) || (workspaceRoot is not null && NodeScripts.IsWorkspace(dir, workspaceRoot.Workspaces)));

        var used = NodeScripts.SubPackagesUsedBy(dir => Package(dir)?.Scripts, start, "build", "start").ToList();
        foreach (var local in pkg.LocalDependencies)
            if (NodeScripts.FromPackage(start, local) is { } dir && dir != start && !used.Contains(dir)) used.Add(dir);

        var installs = new List<string>();
        var corepack = pm.UsesCorepack;
        var bunUsed = pm.IsBun || (vercel?.BuildCommand is { } vercelCommand && PackageManager.RunsBun(vercelCommand));
        var member = rootContext && Member(start);
        var rootInstall = rootContext && workspaceRoot is not null && (member || used.Contains("") || used.Any(Member));
        if (rootInstall)
        {
            var rootPm = Manager(repoRoot, workspaceRoot!);
            installs.Add($"RUN {rootPm.CacheMount}cd {NodeScripts.Relative(start, "")} && {rootPm.InstallCommand}");
            corepack |= rootPm.UsesCorepack;
            bunUsed |= rootPm.IsBun;
            // A workspace member has no lockfile of its own, so it runs its scripts with the workspace's package manager.
            if (member) pm = rootPm;
            if (member) r.Evidence.Add($"Part of the repo's {rootPm.Name} workspace, so it installs from the repo root");
            else Repo(RepoWords.RootInstalls);
        }
        if (!member) installs.Add($"RUN {pm.CacheMount}{pm.InstallCommand}");
        var build = vercel?.BuildCommand ?? (pkg.Scripts.ContainsKey("build") ? pm.Run("build") : null);

        var others = new List<string>();
        foreach (var dir in used.Where(d => d.Length > 0 && !Member(d)))
        {
            if (Package(dir) is not { } other) continue;
            var otherPm = Manager(Path.Combine(baseRoot, dir.Replace('/', Path.DirectorySeparatorChar)), other);
            installs.Add($"RUN {otherPm.CacheMount}cd {NodeScripts.Relative(start, dir)} && {otherPm.InstallCommand}");
            corepack |= otherPm.UsesCorepack;
            bunUsed |= otherPm.IsBun;
            others.Add($"{dir}/");
        }
        if (others.Count > 0)
            Repo($"{RepoWords.OthersInstall}{string.Join(", ", others)}, which {(others.Count == 1 ? "has its" : "have their")} own dependencies; those are installed too");
        return new NodeBuild(pm, start, installs, build, corepack, BinOnPath: vercel?.BuildCommand is not null) { Bun = BunTag(bunUsed), OnBun = onBun };
    }

    /// <summary>The package globs of a pnpm-workspace.yaml ("packages:" followed by "- 'apps/*'" lines), or null when there's none.</summary>
    internal static List<string>? PnpmWorkspaceGlobs(string root)
    {
        var path = Path.Combine(root, "pnpm-workspace.yaml");
        if (!File.Exists(path)) return null;
        var globs = new List<string>();
        var inPackages = false;
        foreach (var raw in (RepoFiles.ReadBounded(path, 256 * 1024) ?? "").Split('\n'))
        {
            var line = raw.Split('#')[0].TrimEnd();
            if (line.Length == 0) continue;
            if (!char.IsWhiteSpace(line[0]) && !line.StartsWith('-'))
            {
                inPackages = line.StartsWith("packages:", StringComparison.Ordinal);
                continue;
            }
            var item = line.Trim();
            if (inPackages && item.StartsWith('-'))
            {
                var glob = item[1..].Trim().Trim('\'', '"');
                if (glob.Length > 0 && !glob.StartsWith('!')) globs.Add(glob);
            }
        }
        return globs;
    }

    private static DetectionResult Spa(DetectionResult r, PackageJson pkg, NodeBuild b, string title, int node, string outDir, bool spaFallback)
    {
        // An output folder from the front end's own config (a vite.config's outDir, an angular.json's outputPath) goes on the
        // Dockerfile's COPY line: one with a line break would be two lines.
        if (!DockerfileTemplates.OneLine(outDir))
            return Problem("Its build's output folder has a line break or another control character in it, which can't go on a Dockerfile's line. "
                + "Name the folder without one where its build sets it (a vite.config's outDir, an angular.json's outputPath).", RepoProblemTitle);
        if (b.OwnStart)
        {
            // A start command of the app's own serves it (`npx serve dist`, a preview server): built and run in one stage as a
            // Node server, so the command finds everything it was built with, rather than nginx serving the built files.
            r.Kind = ProjectKind.NodeServer;
            r.Title = title;
            r.ContainerPort = OwnStartPort;
            Settled(r, $"Its start command serves it, so it runs as a Node server on port {OwnStartPort} (the app gets PORT={OwnStartPort}), not as files nginx serves");
            if (b.Build is null) r.Warnings.Add("package.json has no \"build\" script, which this setup needs.");
            r.Dockerfile = DockerfileTemplates.NodeServer(node, b, ["npm", "start"], OwnStartPort);
            return r;
        }
        r.Kind = ProjectKind.NodeSpa;
        r.Title = title;
        r.ContainerPort = 80;
        r.Evidence.Add($"Builds into {outDir}/, which nginx serves{(spaFallback ? " with client-side routing" : "")}");
        if (b.Build is null) r.Warnings.Add("package.json has no \"build\" script, which this setup needs.");
        r.Dockerfile = DockerfileTemplates.NodeStatic(node, b, outDir, spaFallback);
        r.FunctionsBuild = new FunctionsBuild(node, b, HtmlIsAppFolder: false);
        return r;
    }

    private static (string OutDir, string Label) SpaOutput(string root, PackageJson pkg)
    {
        if (pkg.Has("@angular/core")) return (AngularOutDir(root), "Angular");
        if (pkg.Has("react-scripts")) return ("build", "React (Create React App)");
        if (pkg.Has("vite"))
        {
            var config = ReadFirst(root, "vite.config.ts", "vite.config.js", "vite.config.mjs", "vite.config.mts") ?? "";
            var m = ViteOutDir().Match(config);
            var outDir = m.Success ? m.Groups[1].Value : "dist";
            if (outDir.StartsWith("./", StringComparison.Ordinal)) outDir = outDir[2..];
            var flavor = pkg.Has("react") ? " + React" : pkg.Has("vue") ? " + Vue" : pkg.Has("svelte") ? " + Svelte"
                : pkg.Has("solid-js") ? " + Solid" : pkg.Has("preact") ? " + Preact" : "";
            return (outDir.TrimEnd('/'), $"Vite{flavor}");
        }
        // Only @vue/cli-service is left: the one caller comes here only with one of SpaMarkers.
        return ("dist", "Vue CLI");
    }

    private static string AngularOutDir(string root)
    {
        var path = Path.Combine(root, "angular.json");
        if (!File.Exists(path)) return "dist";
        try
        {
            using var doc = JsonDocument.Parse(RepoFiles.ReadBounded(path, RepoFiles.MaxJson) ?? "", new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var project = doc.RootElement.GetProperty("projects").EnumerateObject().First();
            var build = project.Value.GetProperty("architect").GetProperty("build");
            var builder = build.TryGetProperty("builder", out var b) ? b.GetString() ?? "" : "";
            string? outputPath = null;
            if (build.TryGetProperty("options", out var opts) && opts.TryGetProperty("outputPath", out var op))
                outputPath = op.ValueKind == JsonValueKind.String ? op.GetString() : op.TryGetProperty("base", out var basePath) ? basePath.GetString() : null;
            outputPath = (outputPath ?? $"dist/{project.Name}").TrimEnd('/');
            // The esbuild "application" builder (Angular 17+) writes the browser bundle to <outputPath>/browser.
            return builder.EndsWith(":application", StringComparison.Ordinal) ? $"{outputPath}/browser" : outputPath;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "dist";
        }
    }

    /// <summary>
    /// The folder a site of plain files is served from when its netlify.toml's publish folder (or else its build settings'
    /// output folder) is one the repo has with an index.html: that one, as its host published it. Null: the usual search.
    /// </summary>
    private static string? StaticFolder(string repoRoot, string appDir, string appRoot, Apps.BuildSettings? settings) =>
        (NetlifyConfig.Find(repoRoot, appDir)?.Publish ?? settings?.OutputDirectory) is { } publish && NormalizeDir(publish) is { } dir
        && (dir.Length == 0 || NodeScripts.IsSafePath(dir)) && File.Exists(Path.Combine(appRoot, dir.Replace('/', Path.DirectorySeparatorChar), "index.html"))
            ? dir : null;

    private static DetectionResult? DetectStatic(string root, string? published = null)
    {
        foreach (var dir in published is null ? StaticDirs : StaticDirs.Prepend(published).Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(root, dir, "index.html"))) continue;
            var r = new DetectionResult
            {
                Kind = ProjectKind.Static,
                Title = "Static website",
                ContainerPort = 80,
                DockerIgnore = DockerfileTemplates.StaticIgnore,
                Dockerfile = DockerfileTemplates.Static(dir),
                SiteFolder = dir,
                // Its api/ functions run on the Node WithFunctions picks (0: not picked yet).
                FunctionsBuild = new FunctionsBuild(0, null, HtmlIsAppFolder: dir.Length == 0),
            };
            r.Evidence.Add($"Found {(dir.Length == 0 ? "" : dir + "/")}index.html, served by nginx");
            return r;
        }
        return null;
    }

    private static string? ReadFirst(string root, params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(root, name);
            try
            {
                if (RepoFiles.ReadBounded(path, 256 * 1024) is { } text) return text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    [GeneratedRegex(@"^\s*EXPOSE\s+(\d{1,5})", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ExposeLine();

    [GeneratedRegex(@"\\\r?\n")]
    private static partial Regex ContinuedLines();

    [GeneratedRegex(@"^\s*(COPY|ADD)\s+(.+?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CopyLine();

    [GeneratedRegex(@"output\s*:\s*['""`]export['""`]")]
    private static partial Regex NextExport();

    [GeneratedRegex(@"output\s*:\s*['""`]standalone['""`]")]
    private static partial Regex NextStandalone();

    [GeneratedRegex(@"outDir\s*:\s*['""`]([^'""`]+)['""`]")]
    private static partial Regex ViteOutDir();

    [GeneratedRegex(@"(?:^|[\s;&|])(?:node|nodemon|ts-node|tsx|bun|pm2(?:-runtime)?)\s")]
    private static partial Regex NodeStartScript();
}
