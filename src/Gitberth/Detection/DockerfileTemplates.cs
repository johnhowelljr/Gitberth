using System.Text;

namespace Gitberth.Detection;

/// <summary>
/// The built-in Dockerfiles. They contain two marker comments that Gitberth expands at build time
/// (see <see cref="DockerfileMarkers"/>); left unexpanded they are plain comments.
/// </summary>
public static partial class DockerfileTemplates
{
    /// <summary>Newest GA .NET major; newer target frameworks use the -preview image tags.</summary>
    public const int LatestDotNet = 10;

    public const string DotNetIgnore = ".git\n**/bin\n**/obj\n.vs\n**/node_modules\n";
    public const string NodeIgnore = ".git\n**/node_modules\n**/.next\n**/.nuxt\n**/.output\n**/.svelte-kit\n";
    public const string StaticIgnore = ".git\n";

    /// <summary>A folder of files leaves out what a site never serves: names that start with a dot, .well-known aside.</summary>
    public const string FilesIgnore = "**/.*\n!**/.well-known\n";

    private const string SpaNginx = """
        COPY <<'EOF' /etc/nginx/conf.d/default.conf
        server {
            listen 80;
            root /usr/share/nginx/html;
            index index.html;
            location / {
                try_files $uri $uri/ /index.html;
            }
        }
        EOF
        """;

    private const string StaticNginx = """
        COPY <<'EOF' /etc/nginx/conf.d/default.conf
        server {
            listen 80;
            root /usr/share/nginx/html;
            index index.html;
            location / {
                try_files $uri $uri.html $uri/ =404;
            }
        }
        EOF
        """;

    // Gitberth's own pages list the folders; autoindex is nginx's plain list, for a Dockerfile customized from this one.
    private const string FilesNginx = """
        COPY <<'EOF' /etc/nginx/conf.d/default.conf
        server {
            listen 80;
            root /usr/share/nginx/html;
            index index.html;
            autoindex on;
            autoindex_exact_size off;
            absolute_redirect off;
            location ~ "(^|/)\.(?!well-known(/|$))" {
                return 404;
            }
            location / {
                try_files $uri $uri.html $uri/ =404;
            }
        }
        EOF
        """;

    /// <summary>
    /// A generated nginx Dockerfile (a static site, a front end built with Node, Blazor WebAssembly) with vercel.json's
    /// routing in its nginx config, checked with nginx -t as the image is built; null when it isn't one of those.
    /// </summary>
    internal static string? WithRouting(string dockerfile, RoutingRules rules)
    {
        var spa = dockerfile.Contains(SpaNginx, StringComparison.Ordinal);
        if (!spa && !dockerfile.Contains(StaticNginx, StringComparison.Ordinal)) return null;
        var block = "COPY <<'EOF' /etc/nginx/conf.d/default.conf\n" + NginxRouting.StaticConfig(rules, spa) + "EOF\n"
            // The upstreams of the other sites its rewrites proxy to, each down until Gitberth writes their checked
            // addresses in the container (Domains.StaticProxies); the image's label names them (DeployPipeline).
            + (NginxRouting.ProxyTargets(rules) is { Count: > 0 } targets
                ? "COPY <<'EOF' " + NginxRouting.ProxiesFile + "\n" + NginxRouting.ProxiesConfig(targets) + "EOF\n"
                : "")
            + ImagesResolver(rules)
            // A rule nginx can't take fails the build here, with nginx's own words, rather than the container later.
            + "RUN nginx -t";
        return dockerfile.Replace(spa ? SpaNginx : StaticNginx, block, StringComparison.Ordinal);
    }

    /// <summary>
    /// For /_vercel/image (vercel.json's images), the resolver line the site's nginx finds Gitberth's image front with
    /// (<see cref="NginxRouting.ResolverFile"/>): Docker's DNS in the image, and the container's own as it starts, from its
    /// /etc/resolv.conf (nginx's entrypoint writes it from a template; the functions' start script does the same), so it's
    /// right on Podman too. Nothing for a site without images.
    /// </summary>
    internal static string ImagesResolver(RoutingRules rules) => rules.Images is null ? "" :
        "ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1\n"
        + "COPY <<'EOF' /etc/nginx/templates/gitberth-resolver.inc.template\n" + ResolverLine("${NGINX_LOCAL_RESOLVERS}") + "EOF\n"
        + "COPY <<'EOF' " + NginxRouting.ResolverFile + "\n" + ResolverLine(NginxRouting.DockerDns) + "EOF\n";

    private static string ResolverLine(string dns) => $"resolver {dns} ipv6=off valid=10s;\n";

    /// <summary>Starting point when nothing was detected.</summary>
    public const string Starter = """
        # Gitberth couldn't detect how to build this repo. Describe it here.
        FROM alpine:3
        WORKDIR /app
        COPY . .
        # gitberth:build-args
        # RUN <your build command>
        # gitberth:volumes
        EXPOSE 8080
        CMD ["sh", "-c", "echo 'Replace this CMD with your start command' && sleep infinity"]
        """;

    private static readonly string NodeInSdkImage = Lines(
        $"COPY --from=node:{NodeVersions.DefaultMajor}-slim /usr/local/bin/node /usr/local/bin/node",
        $"COPY --from=node:{NodeVersions.DefaultMajor}-slim /usr/local/lib/node_modules /usr/local/lib/node_modules",
        "RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx").TrimEnd();

    public static string DotNetTag(TargetFrameworkInfo tfm) => tfm.Major > LatestDotNet ? $"{tfm.Version}-preview" : tfm.Version;

    public static string Static(string siteDir) => Lines(
        "FROM nginx:stable-alpine",
        StaticNginx,
        $"COPY {(siteDir.Length == 0 ? "." : siteDir)}/ /usr/share/nginx/html/",
        DockerfileMarkers.Volumes,
        "EXPOSE 80");

    /// <summary>A folder of files (<see cref="FileFolder"/>), served by nginx as they are, each folder without an index.html listed.</summary>
    public static string Files() => Lines(
        "FROM nginx:stable-alpine",
        "RUN rm -r /usr/share/nginx/html/*",
        FilesNginx,
        "COPY ./ /usr/share/nginx/html/",
        DockerfileMarkers.Volumes,
        "EXPOSE 80");

    public static string DotNetWeb(string tag, int major, string project, string assembly, bool needsNode) => Lines(
        $"FROM mcr.microsoft.com/dotnet/sdk:{tag} AS build",
        "WORKDIR /src",
        needsNode ? NodeInSdkImage : null,
        "COPY . .",
        DockerfileMarkers.BuildArgs,
        "RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \\",
        $"    dotnet publish \"{project}\" -c Release -o /app/publish -p:UseAppHost=false",
        "",
        $"FROM mcr.microsoft.com/dotnet/aspnet:{tag}",
        "WORKDIR /app",
        "COPY --from=build /app/publish .",
        major >= 8 ? "ENV ASPNETCORE_HTTP_PORTS=8080" : "ENV ASPNETCORE_URLS=http://+:8080",
        "EXPOSE 8080",
        DockerfileMarkers.Volumes,
        major >= 8 ? "USER $APP_UID" : null,
        $"ENTRYPOINT [\"dotnet\", \"{assembly}.dll\"]");

    public static string DotNetWorker(string tag, int major, string project, string assembly, bool usesAspNetCore) => Lines(
        $"FROM mcr.microsoft.com/dotnet/sdk:{tag} AS build",
        "WORKDIR /src",
        "COPY . .",
        DockerfileMarkers.BuildArgs,
        "RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \\",
        $"    dotnet publish \"{project}\" -c Release -o /app/publish -p:UseAppHost=false",
        "",
        $"FROM mcr.microsoft.com/dotnet/{(usesAspNetCore ? "aspnet" : "runtime")}:{tag}",
        "WORKDIR /app",
        "COPY --from=build /app/publish .",
        DockerfileMarkers.Volumes,
        major >= 8 ? "USER $APP_UID" : null,
        $"ENTRYPOINT [\"dotnet\", \"{assembly}.dll\"]");

    public static string DotNetWasm(string tag, string project) => Lines(
        $"FROM mcr.microsoft.com/dotnet/sdk:{tag} AS build",
        "WORKDIR /src",
        "COPY . .",
        DockerfileMarkers.BuildArgs,
        "RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \\",
        $"    dotnet publish \"{project}\" -c Release -o /app/publish",
        "",
        "FROM nginx:stable-alpine",
        SpaNginx,
        "COPY --from=build /app/publish/wwwroot/ /usr/share/nginx/html/",
        DockerfileMarkers.Volumes,
        "EXPOSE 80");

    /// <summary>Front end built with Node, served by nginx.</summary>
    internal static string NodeStatic(int node, NodeBuild b, string outDir, bool spaFallback) => Lines(
    [
        .. BuildStage(node, b, "build"),
        "",
        "FROM nginx:stable-alpine",
        spaFallback ? SpaNginx : StaticNginx,
        $"COPY --from=build {b.WorkDir}/{outDir.Trim('/')}/ /usr/share/nginx/html/",
        DockerfileMarkers.Volumes,
        "EXPOSE 80",
    ]);

    /// <summary>A Node or Bun server, in one stage: it keeps everything it was built with.</summary>
    /// <param name="env">More ENV settings the framework needs, like "LOG_LEVEL=info".</param>
    /// <param name="runDir">The folder to start in, when it isn't the app's own (AdonisJS runs from build/).</param>
    internal static string NodeServer(int node, NodeBuild b, string[] start, int port, string? env = null, string? runDir = null) => Lines(
    [
        .. BuildStage(node, b, null),
        $"ENV NODE_ENV=production HOST=0.0.0.0 PORT={port}{(env is null ? "" : " " + env)}",
        DockerfileMarkers.Volumes,
        $"EXPOSE {port}",
        runDir is null ? null : $"WORKDIR {runDir}",
        $"CMD {Json(start)}",
    ]);

    /// <summary>Only for an app at the repo root: standalone output nests sub-folder apps under their path.</summary>
    internal static string NextStandalone(int node, NodeBuild b, bool hasPublicDir) => Lines(
    [
        .. BuildStage(node, b, "build", "ENV NEXT_TELEMETRY_DISABLED=1"),
        "",
        $"FROM node:{node}-slim",
        "WORKDIR /app",
        "ENV NODE_ENV=production NEXT_TELEMETRY_DISABLED=1 HOSTNAME=0.0.0.0 PORT=3000",
        "COPY --from=build /app/.next/standalone ./",
        "COPY --from=build /app/.next/static ./.next/static",
        hasPublicDir ? "COPY --from=build /app/public ./public" : null,
        DockerfileMarkers.Volumes,
        "EXPOSE 3000",
        "CMD [\"node\", \"server.js\"]",
    ]);

    internal static string NextServer(int node, NodeBuild b, bool hasStartScript) => Lines(
    [
        .. BuildStage(node, b, null, "ENV NEXT_TELEMETRY_DISABLED=1"),
        "ENV NODE_ENV=production HOSTNAME=0.0.0.0 PORT=3000",
        DockerfileMarkers.Volumes,
        "EXPOSE 3000",
        $"CMD {Json(hasStartScript ? b.Pm.StartCommand : ["npx", "next", "start"])}",
    ]);

    internal static string Nuxt(int node, NodeBuild b) => Lines(
    [
        .. BuildStage(node, b, "build"),
        "",
        $"FROM node:{node}-slim",
        "WORKDIR /app",
        "ENV NODE_ENV=production HOST=0.0.0.0 PORT=3000",
        $"COPY --from=build {b.WorkDir}/.output ./.output",
        DockerfileMarkers.Volumes,
        "EXPOSE 3000",
        "CMD [\"node\", \".output/server/index.mjs\"]",
    ]);

    internal static string SvelteKitNode(int node, NodeBuild b) => Lines(
    [
        .. BuildStage(node, b, null),
        "ENV NODE_ENV=production HOST=0.0.0.0 PORT=3000",
        DockerfileMarkers.Volumes,
        "EXPOSE 3000",
        "CMD [\"node\", \"build\"]",
    ]);

    /// <summary>
    /// The whole repo is copied, so an app in a sub-folder can reach its neighbours (`cd ..`, "file:../server").
    /// Installs and the build then run from the app's folder. An app that runs on Bun builds on Bun's image; one that only
    /// installs with bun gets bun's binary in the Node image.
    /// </summary>
    private static IEnumerable<string?> BuildStage(int node, NodeBuild b, string? stage, string? env = null) =>
    [
        // Tells a custom Dockerfile started from this one to keep building from the repo root.
        b.AppDir.Length > 0 ? DockerfileMarkers.RepoRootContext : null,
        $"FROM {(b.OnBun ? $"oven/bun:{b.Bun ?? BunVersions.DefaultTag}" : $"node:{node}-slim")}{(stage is null ? "" : " AS " + stage)}",
        "WORKDIR /app",
        env,
        b.UsesCorepack ? "ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0\nRUN npm install -g corepack@latest && corepack enable" : null,
        b.Bun is { } bun && !b.OnBun ? BunInNodeImage(bun) : null,
        "COPY . .",
        DockerfileMarkers.BuildArgs,
        b.AppDir.Length > 0 ? $"WORKDIR {b.WorkDir}" : null,
        b.BinOnPath ? $"ENV PATH={BinPath(b.AppDir)}:$PATH" : null,
        .. b.Installs,
        b.Build is null ? null : $"RUN {b.Build}",
    ];

    /// <summary>bun's single binary, from its own image, for an app that installs with bun and runs on Node.</summary>
    private static string BunInNodeImage(string tag) => Lines(
        "# bun installs the dependencies from its lockfile; Node runs the app.",
        $"COPY --from=oven/bun:{tag} /usr/local/bin/bun /usr/local/bin/bun",
        "RUN ln -s bun /usr/local/bin/bunx").TrimEnd();

    /// <summary>Like Vercel: the node_modules/.bin of the app's folder and of each folder above it, up to the repo root.</summary>
    internal static string BinPath(string appDir)
    {
        var segments = appDir.Length == 0 ? [] : appDir.Split('/');
        return string.Join(':', Enumerable.Range(0, segments.Length + 1).Reverse()
            .Select(n => "/app" + string.Concat(segments.Take(n).Select(s => "/" + s)) + "/node_modules/.bin"));
    }

    /// <summary>
    /// The Dockerfile with its last stage started by <paramref name="command"/> through a shell (`sh -c`, so $PORT and the
    /// like are the container's), in place of the CMD or ENTRYPOINT the template gave it: an app's own start command (its
    /// build settings'). Its ENV lines (PORT, HOST…), WORKDIR and USER stay. A base image's own entrypoint (node's, nginx's)
    /// runs whatever command it's given, so that stays too.
    /// </summary>
    public static string WithStartCommand(string dockerfile, string command)
    {
        var lines = dockerfile.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var starts = new HashSet<int>();
        string? heredoc = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            // A file a heredoc writes (an nginx config, a script) is the file's, not the Dockerfile's.
            if (heredoc is not null)
            {
                if (trimmed == heredoc) heredoc = null;
                continue;
            }
            if (HeredocEnd(trimmed) is { } end) heredoc = end;
            else if (trimmed.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase)) starts.Clear();
            else if (trimmed.StartsWith("CMD ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("ENTRYPOINT ", StringComparison.OrdinalIgnoreCase)) starts.Add(i);
        }
        return string.Join('\n', lines.Where((_, i) => !starts.Contains(i)).Append($"CMD {Json(["sh", "-c", command])}")) + "\n";
    }

    // The word a heredoc on this line ends with (COPY <<'EOF' /path → EOF), or null when it starts none.
    private static string? HeredocEnd(string line)
    {
        var at = line.IndexOf("<<", StringComparison.Ordinal);
        if (at < 0) return null;
        var word = line[(at + 2)..].TrimStart('-').Trim();
        var end = word.IndexOfAny([' ', '\t']);
        word = (end < 0 ? word : word[..end]).Trim('\'', '"');
        return word.Length > 0 && word.All(c => char.IsLetterOrDigit(c) || c == '_') ? word : null;
    }

    /// <summary>
    /// Whether a value from the repo (or a host's settings) can go on a Dockerfile's line: no line break or other control
    /// character in it (nor Unicode's line and paragraph separators), any of which would end the line or the instruction
    /// there and start one of the value's making (the security review of phase A, 2026-12-20).
    /// </summary>
    public static bool OneLine(string value) => !value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    // Exec form is JSON: a line break or tab in a command goes in as its escape.
    private static string Json(IEnumerable<string> args) =>
        "[" + string.Join(", ", args.Select(a => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"")) + "]";

    private static string Lines(params IEnumerable<string?> lines) => string.Join('\n', lines.Where(l => l is not null)) + "\n";
}

/// <summary>Marker comments in generated or custom Dockerfiles that Gitberth fills in at build time.</summary>
public static class DockerfileMarkers
{
    public const string BuildArgs = "# gitberth:build-args";
    public const string Volumes = "# gitberth:volumes";

    /// <summary>In a custom Dockerfile for an app in a sub-folder: build from the repo root instead of that folder.</summary>
    public const string RepoRootContext = "# gitberth:context repo-root";

    /// <summary>
    /// The build arg declared where secrets are mounted, whose value changes with theirs (Deploy.BuildSecrets): BuildKit
    /// leaves secret mounts out of its build cache, so without it a step would reuse what it built with an older value.
    /// </summary>
    public const string SecretsArg = "GITBERTH_SECRETS";

    /// <summary>
    /// A file every step from the build-args line on gets at a path, read-only, from the build's BuildKit secret of that ID:
    /// an app's config file that a build-time value names (NODE_EXTRA_CA_CERTS=/etc/gitberth/neon-ca.pem). Like a secret,
    /// it's never part of the image.
    /// </summary>
    public sealed record BuildFileMount(string Id, string Target, int Mode);

    /// <summary>The ID of the build's <paramref name="index"/>th file (<see cref="BuildFileMount"/>): gitberth-file-0, …</summary>
    public static string FileId(int index) => "gitberth-file-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a build can mount a file at the path: an absolute path of letters, digits and . _ - @ + only, since a mount's
    /// options are separated by commas, and the RUN line by spaces.
    /// </summary>
    public static bool Mountable(string path) =>
        path.Length > 1 && path[0] == '/' && !path.EndsWith('/') && !path.Contains("//", StringComparison.Ordinal)
        && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or '@' or '+')
        && !path.Split('/').Any(segment => segment is "." or "..");

    /// <summary>
    /// Build-time variables become ARG lines. Secret ones are mounted into every RUN from there to the stage's end instead
    /// (`RUN --mount=type=secret,id=KEY,env=KEY`): the steps see them as variables, and the image history never records
    /// them. <paramref name="files"/> are mounted into the same steps at their paths, read-only
    /// (`--mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644`). With secrets or files,
    /// <see cref="SecretsArg"/> is declared there too, so those steps are cached by their values. Volume targets are
    /// created and handed to the image's app user ($APP_UID in .NET images, root elsewhere), so a fresh named volume is
    /// writable by the app.
    /// </summary>
    public static string Expand(string dockerfile, IReadOnlyCollection<string> buildArgs, IReadOnlyCollection<string> volumeTargets,
        IReadOnlyCollection<string>? secrets = null, IReadOnlyCollection<BuildFileMount>? files = null)
    {
        var sb = new StringBuilder();
        var mounts = string.Concat((secrets ?? []).Select(k => $"--mount=type=secret,id={k},env={k} "))
            + string.Concat((files ?? []).Where(f => Mountable(f.Target))
                .Select(f => $"--mount=type=secret,id={f.Id},target={f.Target},mode=0{Convert.ToString(f.Mode & 511, 8).PadLeft(3, '0')} "));
        var inSecretStage = false;
        foreach (var line in dockerfile.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase)) inSecretStage = false;
            if (inSecretStage && mounts.Length > 0 && trimmed.StartsWith("RUN ", StringComparison.OrdinalIgnoreCase))
            {
                var at = line.IndexOf("RUN ", StringComparison.OrdinalIgnoreCase) + 4;
                sb.Append(line[..at]).Append(mounts).Append(line[at..]).Append('\n');
            }
            else if (trimmed == BuildArgs)
            {
                foreach (var key in buildArgs) sb.Append("ARG ").Append(key).Append('\n');
                if (mounts.Length > 0) sb.Append("ARG ").Append(SecretsArg).Append('\n');
                inSecretStage = true;
            }
            else if (trimmed == Volumes)
            {
                if (volumeTargets.Count == 0) continue;
                var paths = string.Join(' ', volumeTargets.Select(ShellQuote));
                sb.Append("RUN mkdir -p ").Append(paths).Append(" && chown -R \"${APP_UID:-0}\" ").Append(paths).Append('\n');
            }
            else
            {
                sb.Append(line).Append('\n');
            }
        }
        return sb.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>
    /// Whether <see cref="Expand"/> mounts secret values into this Dockerfile (as written, with its marker lines). Without
    /// the build-args line, values can only go in as build args for the ARGs it declares itself.
    /// </summary>
    public static bool TakesSecrets(string dockerfile) =>
        dockerfile.Replace("\r\n", "\n").Split('\n').Any(line => line.Trim() == BuildArgs);

    /// <summary>The ARGs a Dockerfile declares before its first FROM: the ones that choose base images and tool versions.</summary>
    public static IReadOnlySet<string> GlobalArgs(string dockerfile)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in dockerfile.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase)) break;
            if (!trimmed.StartsWith("ARG ", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var part in trimmed[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                names.Add(part.Split('=')[0]);
        }
        return names;
    }

    private static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
