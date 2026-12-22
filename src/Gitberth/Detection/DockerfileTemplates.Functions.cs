using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>
/// How a site's functions are built: the Node major they run on, the Node app's install (null for a site without a
/// package.json), whether the site's files are the app's own folder (so api/ and package.json are taken out of what nginx
/// serves, as Vercel does), and the Python requirements to install, when there are Python functions.
/// </summary>
/// <param name="Requirements">A requirements file from the app's folder (requirements.txt, api/requirements.txt), or null.</param>
/// <param name="Packages">pyproject.toml's dependencies, when there's no requirements file.</param>
internal sealed record FunctionsBuild(int Node, NodeBuild? Build, bool HtmlIsAppFolder, string? Requirements = null, IReadOnlyList<string>? Packages = null)
{
    /// <summary>The app's folder inside the build: where the functions stage installs, and its copy in the image.</summary>
    public string AppDir => Build?.AppDir ?? "";
}

/// <summary>The files Gitberth writes into a site's image to run its functions (Detection/Functions, embedded).</summary>
public static class FunctionsRuntime
{
    public static string Server => Text("functions.mjs");
    public static string Python => Text("python.py");
    public static string Start => Text("start.sh");

    /// <summary>The word that ends the heredocs of Gitberth's own files in a Dockerfile.</summary>
    public const string HeredocEnd = "GITBERTH_EOF";

    /// <summary>Where those files are in the image.</summary>
    public const string Folder = "/srv/gitberth";

    /// <summary>The esbuild Gitberth compiles TypeScript functions with.</summary>
    public const string Esbuild = "esbuild@0.25";

    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);

    private static string Text(string name)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var text)) return text;
            using var stream = typeof(FunctionsRuntime).Assembly.GetManifestResourceStream("Gitberth.Functions." + name)
                ?? throw new InvalidOperationException($"Gitberth's {name} isn't in its assembly.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return Cache[name] = reader.ReadToEnd().Replace("\r\n", "\n");
        }
    }
}

public static partial class DockerfileTemplates
{
    /// <summary>
    /// A site of files with an api/ folder but no framework of its own (Vercel's "Other"): its files, from the build's output
    /// folder or the app's own, are served by nginx. With a build script it builds first, as on Vercel.
    /// </summary>
    internal static string OtherStatic(int node, NodeBuild b, string outDir)
    {
        var folder = outDir is "" or "." ? "" : outDir.Trim('/');
        if (b.Build is not null) return NodeStatic(node, b, folder.Length == 0 ? "." : folder, spaFallback: false);
        var source = RepoFiles.Join(b.AppDir, folder);
        return Lines(
            b.AppDir.Length > 0 ? DockerfileMarkers.RepoRootContext : null,
            "FROM nginx:stable-alpine",
            StaticNginx,
            $"COPY {(source.Length == 0 ? "." : source)}/ /usr/share/nginx/html/",
            DockerfileMarkers.Volumes,
            "EXPOSE 80");
    }

    /// <summary>
    /// A generated nginx Dockerfile (a static site, a front end built with Node) with its api/ functions: a stage on Node's
    /// Alpine image installs the app's dependencies and compiles its TypeScript functions with esbuild; the site's nginx
    /// image gets Node (and Python, for Python functions), the app's folder at /srv/app, Gitberth's functions server and
    /// an entry that runs it beside nginx; its nginx config sends the functions' addresses there, with the routing. Null
    /// when the Dockerfile isn't one of those.
    /// </summary>
    internal static string? WithFunctions(string dockerfile, RoutingRules rules, FunctionSet functions, FunctionsBuild build)
    {
        var spa = dockerfile.Contains(SpaNginx, StringComparison.Ordinal);
        if (!spa && !dockerfile.Contains(StaticNginx, StringComparison.Ordinal)) return null;
        const string Final = "FROM nginx:stable-alpine\n";
        var at = dockerfile.LastIndexOf(Final, StringComparison.Ordinal);
        var volumes = dockerfile.LastIndexOf(DockerfileMarkers.Volumes + "\n", StringComparison.Ordinal);
        if (at < 0 || volumes < at) return null;

        var config = "COPY <<'EOF' /etc/nginx/conf.d/default.conf\n" + NginxRouting.StaticConfig(rules, spa, functions) + "EOF\n"
            + (NginxRouting.ProxyTargets(rules) is { Count: > 0 } targets
                ? "COPY <<'EOF' " + NginxRouting.ProxiesFile + "\n" + NginxRouting.ProxiesConfig(targets) + "EOF\n"
                : "")
            + ImagesResolver(rules)
            + "RUN nginx -t";
        var head = dockerfile[..at];
        var last = dockerfile[at..volumes].Replace(spa ? SpaNginx : StaticNginx, config, StringComparison.Ordinal);
        var tail = dockerfile[volumes..];
        return head + FunctionsStage(functions, build) + "\n" + last + FunctionsRuntimeLines(functions, build) + tail.TrimEnd('\n') + "\n"
            + "STOPSIGNAL SIGTERM\n" + $"CMD [\"/bin/sh\", \"{FunctionsRuntime.Folder}/start.sh\"]\n";
    }

    /// <summary>
    /// The stage that readies the functions: the app's own install lines (as its build has them) on Node's Alpine image, so
    /// packages with native parts are built for the Alpine nginx image they run in, and esbuild for TypeScript: each
    /// function compiled beside its source (api/x.gitberth.cjs), its own imports bundled and packages left to node_modules.
    /// </summary>
    private static string FunctionsStage(FunctionSet functions, FunctionsBuild build)
    {
        var b = build.Build;
        var lines = new List<string?>
        {
            functions.HasTypeScript ? "# The site's api/ functions: their dependencies, and their TypeScript compiled." : "# The site's api/ functions, with their dependencies.",
            $"FROM node:{build.Node.ToString(CultureInfo.InvariantCulture)}-alpine AS functions",
            "WORKDIR /app",
        };
        if (b is not null)
        {
            if (b.UsesCorepack) lines.Add("ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0\nRUN npm install -g corepack@latest && corepack enable");
            if (b.Bun is { } bun) lines.Add($"COPY --from=oven/bun:{(bun == BunVersions.DefaultTag ? "1" : bun)}-alpine /usr/local/bin/bun /usr/local/bin/bun\nRUN ln -s bun /usr/local/bin/bunx");
        }
        lines.Add("COPY . .");
        lines.Add(DockerfileMarkers.BuildArgs);
        if (b is not null)
        {
            if (b.AppDir.Length > 0) lines.Add($"WORKDIR {b.WorkDir}");
            if (b.BinOnPath) lines.Add($"ENV PATH={BinPath(b.AppDir)}:$PATH");
            lines.AddRange(b.Installs);
        }
        foreach (var esm in new[] { false, true })
        {
            var files = functions.Functions.Where(f => f.TypeScript && f.Esm == esm).Select(f => "'" + f.File + "'").ToList();
            if (files.Count == 0) continue;
            lines.Add($"RUN --mount=type=cache,id=npm,target=/root/.npm npx --yes {FunctionsRuntime.Esbuild} {string.Join(' ', files)} --bundle --platform=node"
                + $" --packages=external --format={(esm ? "esm" : "cjs")} --target=node{build.Node.ToString(CultureInfo.InvariantCulture)} --outdir=. --outbase=."
                + $" --entry-names='[dir]/[name].gitberth' --out-extension:.js={(esm ? ".mjs" : ".cjs")} --log-level=warning");
        }
        return Lines(lines);
    }

    /// <summary>What the site's image gets for its functions, before its volumes: Node, the app, Python and Gitberth's files.</summary>
    private static string FunctionsRuntimeLines(FunctionSet functions, FunctionsBuild build)
    {
        var node = build.Node.ToString(CultureInfo.InvariantCulture);
        var root = ApiFunctions.AppFolder + (build.AppDir.Length > 0 ? "/" + build.AppDir : "");
        var lines = new List<string?>
        {
            // Vercel serves neither: api/ is the functions', package.json the app's.
            build.HtmlIsAppFolder ? "RUN cd /usr/share/nginx/html && rm -rf api package.json node_modules" : null,
            "# The functions run on Node (with its own C++ libraries), beside nginx.",
            $"COPY --from=node:{node}-alpine /usr/local/bin/node /usr/local/bin/node",
            $"COPY --from=node:{node}-alpine /usr/lib/libstdc++.so.6* /usr/lib/libgcc_s.so.1 {FunctionsRuntime.Folder}/lib/",
            $"COPY --from=functions /app {ApiFunctions.AppFolder}",
        };
        if (functions.HasPython)
        {
            var pip = "pip install --break-system-packages --root-user-action=ignore";
            var install = build.Requirements is { } file ? $" && {pip} -r {root}/{file}"
                : build.Packages is { Count: > 0 } ? $" && {pip} -r {FunctionsRuntime.Folder}/requirements.txt"
                : "";
            if (build.Requirements is null && build.Packages is { Count: > 0 } packages)
                lines.Add(Heredoc($"{FunctionsRuntime.Folder}/requirements.txt", string.Join('\n', packages) + "\n"));
            lines.Add($"RUN --mount=type=cache,id=pip,target=/root/.cache/pip apk add --no-cache python3 py3-pip{install}");
        }
        lines.Add(Heredoc($"{FunctionsRuntime.Folder}/functions.json", functions.Manifest(root)));
        lines.Add(Heredoc($"{FunctionsRuntime.Folder}/functions.mjs", FunctionsRuntime.Server));
        if (functions.HasPython) lines.Add(Heredoc($"{FunctionsRuntime.Folder}/python.py", FunctionsRuntime.Python));
        lines.Add(Heredoc($"{FunctionsRuntime.Folder}/start.sh", FunctionsRuntime.Start));
        return Lines(lines);
    }

    /// <summary>
    /// A file Gitberth writes into the image with a heredoc. Its end word is <see cref="FunctionsRuntime.HeredocEnd"/>, unless
    /// a line of the text is that word, which would end the heredoc there and make the lines after it the Dockerfile's
    /// instructions (the security review of phase A, 2026-12-20): then GITBERTH_EOF_2, _3…, the first no line is.
    /// </summary>
    internal static string Heredoc(string path, string text)
    {
        var body = text.TrimEnd('\n');
        // As BuildKit reads a heredoc: a line ends it when it's the end word once its CRs are taken off.
        var lines = body.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        var end = HeredocWord(lines);
        if (lines.Contains(end)) throw new InvalidOperationException($"The heredoc for {path} would end at a line of its own text.");
        return $"COPY <<'{end}' {path}\n{body}\n{end}";
    }

    // GITBERTH_EOF, or GITBERTH_EOF_2, _3…: the first that isn't one of the lines.
    private static string HeredocWord(IReadOnlySet<string> lines)
    {
        var end = FunctionsRuntime.HeredocEnd;
        for (var n = 2; lines.Contains(end); n++) end = FunctionsRuntime.HeredocEnd + "_" + n.ToString(CultureInfo.InvariantCulture);
        return end;
    }

    /// <summary>
    /// Whether a dependency from pyproject.toml reads as a Python requirement (PEP 508: a name, its extras, versions or a URL,
    /// and markers), so it can go in the requirements file Gitberth writes as one line of it: nothing pip would read as an
    /// option of its own (-r, --index-url), no control character, and never a heredoc's end word.
    /// </summary>
    internal static bool IsRequirement(string dependency)
    {
        var d = dependency.Trim();
        return OneLine(d) && Requirement().IsMatch(d) && !d.StartsWith(FunctionsRuntime.HeredocEnd, StringComparison.Ordinal) && d != "EOF";
    }

    // PEP 508, as a line of a requirements file: a name (letters and digits at its ends, . _ - inside), extras in [ ], then
    // versions (>=1.2,<2, in ( ) or not) or a URL after @, then markers after ;.
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?[ \t]*(?:\[[ \t]*(?:[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?(?:[ \t]*,[ \t]*[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)*)?[ \t]*\])?[ \t]*(?:@[ \t]*[^ \t]+|\(?[ \t]*(?:===|~=|==|!=|<=|>=|<|>)[ \t]*[A-Za-z0-9.*+!_-]+(?:[ \t]*,[ \t]*(?:===|~=|==|!=|<=|>=|<|>)[ \t]*[A-Za-z0-9.*+!_-]+)*[ \t]*\)?)?[ \t]*(?:;.*)?\z")]
    private static partial Regex Requirement();

    /// <summary>
    /// The Dockerfile as the deploy log shows it: the body of each of Gitberth's own files it writes (the functions server
    /// and the like, hundreds of lines that are the same in every deploy) folded into one line that says what it is.
    /// </summary>
    public static IEnumerable<string> ForLog(string dockerfile)
    {
        string? end = null;
        var count = 0;
        foreach (var line in dockerfile.TrimEnd().Split('\n'))
        {
            if (end is not null)
            {
                if (line != end)
                {
                    count++;
                    continue;
                }
                yield return $"… ({count} lines of Gitberth's own, the same in every site with functions)";
                end = null;
            }
            yield return line;
            if (OwnFileEnd(line) is { } word)
            {
                end = word;
                count = 0;
            }
        }
    }

    // The end word of a heredoc that writes one of Gitberth's own files (COPY <<'GITBERTH_EOF…' /srv/gitberth/functions.mjs),
    // but the manifest and the requirements, which are the site's own; null for any other line.
    private static string? OwnFileEnd(string line)
    {
        const string Start = "COPY <<'";
        if (!line.StartsWith(Start + FunctionsRuntime.HeredocEnd, StringComparison.Ordinal)) return null;
        var close = line.IndexOf("' ", Start.Length, StringComparison.Ordinal);
        if (close < 0 || !line.AsSpan(close + 2).StartsWith(FunctionsRuntime.Folder + "/", StringComparison.Ordinal)) return null;
        if (line.EndsWith("/functions.json", StringComparison.Ordinal) || line.EndsWith("/requirements.txt", StringComparison.Ordinal)) return null;
        return line[Start.Length..close];
    }
}
