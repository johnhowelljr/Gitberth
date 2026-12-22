using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gitberth.Apps;

/// <summary>
/// How a Git app is built and started when its repo doesn't say, as a host's dashboard keeps it (Vercel's Build and
/// Development Settings, Netlify's build settings, Render's and Railway's commands): AppDefinition.BuildSettings
/// holds them as JSON. A file in the repo wins (vercel.json, netlify.toml, a Procfile, the repo's own Dockerfile); these
/// fill in what it doesn't say, on every deploy. Moving an app in from another host fills them; the Settings tab's
/// Build and start card edits them. Canonical JSON: nothing for a member that's unset, and no JSON at all when nothing is.
/// </summary>
public sealed record BuildSettings
{
    /// <summary>The command that installs the dependencies (npm ci, pnpm install…). Null: the one detection picks.</summary>
    public string? InstallCommand { get; init; }
    /// <summary>The command that builds the app (npm run build…). Null: the one detection picks.</summary>
    public string? BuildCommand { get; init; }
    /// <summary>The command the container starts the app with. Null: the one detection picks. It still listens on PORT.</summary>
    public string? StartCommand { get; init; }
    /// <summary>A site's built folder, relative to the app's folder (dist, build, public…). Null: the framework's.</summary>
    public string? OutputDirectory { get; init; }
    /// <summary>The framework the host said it is (nextjs, astro, vite…), in Vercel's names. Null: detection decides.</summary>
    public string? Framework { get; init; }
    /// <summary>A Dockerfile of the repo's to build with, relative to the app's folder. Null: the usual one, or none.</summary>
    public string? DockerfilePath { get; init; }
    /// <summary>The Node.js major version the host used (20, 22). Null: detection's (engines, .nvmrc…).</summary>
    public string? NodeVersion { get; init; }
    /// <summary>
    /// The process this app runs, by its name in the repo's Procfile or fly.toml (web, worker, clock…): its line there is
    /// the start command, in any language. Null: web, as before.
    /// </summary>
    public string? Process { get; init; }
    /// <summary>
    /// Redirects, rewrites and headers a host kept outside the repo, as a vercel.json would hold them (an object with
    /// redirects, rewrites, headers, cleanUrls, trailingSlash). Used only when the repo has no vercel.json of its own.
    /// </summary>
    public string? Routing { get; init; }
    /// <summary>
    /// The Ignored build step, as Vercel's dashboard keeps it: a command run before an automatic deploy of a new commit,
    /// whose exit 0 skips it (<see cref="Deploy.IgnoredBuildStep"/>). The repo's vercel.json's ignoreCommand wins. Unlike the
    /// rest, a change needs no new build: it only decides whether the next commits build. Null: none.
    /// </summary>
    public string? IgnoreCommand { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Nothing set: the app is built as detection says, as before.</summary>
    [JsonIgnore]
    public bool IsEmpty => InstallCommand is null && BuildCommand is null && StartCommand is null && OutputDirectory is null
        && Framework is null && DockerfilePath is null && NodeVersion is null && Process is null && Routing is null && IgnoreCommand is null;

    /// <summary>Blank strings become null and text is trimmed, so an empty field is "unset", never an empty command.</summary>
    public BuildSettings Normalized() => new()
    {
        InstallCommand = Clean(InstallCommand),
        BuildCommand = Clean(BuildCommand),
        StartCommand = Clean(StartCommand),
        OutputDirectory = Clean(OutputDirectory),
        Framework = Clean(Framework),
        DockerfilePath = Clean(DockerfilePath),
        NodeVersion = Clean(NodeVersion),
        Process = Clean(Process),
        Routing = Clean(Routing),
        IgnoreCommand = Clean(IgnoreCommand),
    };

    /// <summary>The column's JSON: null when nothing is set.</summary>
    public static string? ToJson(BuildSettings? settings) =>
        settings?.Normalized() is { IsEmpty: false } s ? JsonSerializer.Serialize(s, Json) : null;

    /// <summary>The column's settings; empty (never null) for no JSON or JSON that can't be read.</summary>
    public static BuildSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new BuildSettings();
        try
        {
            return (JsonSerializer.Deserialize<BuildSettings>(json, Json) ?? new BuildSettings()).Normalized();
        }
        catch (JsonException)
        {
            return new BuildSettings();
        }
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
