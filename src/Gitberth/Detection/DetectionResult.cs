namespace Gitberth.Detection;

// Saved by name (AppDefinition.DetectedKind), so new kinds go at the end.
// Railpack: Railpack plans the build (RailpackDetection), for a project Gitberth doesn't know or an app set to Railpack.
public enum ProjectKind { Unknown, Dockerfile, DotNetWeb, DotNetWorker, DotNetWasm, NodeServer, NextJs, Nuxt, SvelteKit, NodeSpa, Static, Python, Go, Ruby, Php, Java, Rust, Deno, Railpack }

public static class ProjectKinds
{
    public static bool IsNode(this ProjectKind kind) =>
        kind is ProjectKind.NodeServer or ProjectKind.NextJs or ProjectKind.Nuxt or ProjectKind.SvelteKit or ProjectKind.NodeSpa;

    public static bool IsDotNet(this ProjectKind kind) =>
        kind is ProjectKind.DotNetWeb or ProjectKind.DotNetWorker or ProjectKind.DotNetWasm;
}

/// <summary>An environment variable the app probably needs, and where Gitberth saw it.</summary>
public sealed record EnvSuggestion(string Key, string Value, bool IsSecret, bool BuildTime, string Source);

/// <param name="ProjectHint">Which .NET project, or which Dockerfile variant (like "Dockerfile.prod"), when there are several.</param>
/// <param name="AppDir">The app's folder in the repo, when it isn't at the root.</param>
/// <param name="Build">
/// The app's build settings (install, build and start commands, output folder, Dockerfile, process, Node version,
/// routing): they fill in what the repo's own files don't say. Null or empty: detection alone, as before.
/// </param>
public sealed record AnalyzeOptions(string? ProjectHint = null, int DefaultNodeMajor = NodeVersions.DefaultMajor, string? AppDir = null,
    Apps.BuildSettings? Build = null);

/// <summary>Something in a repo that Gitberth can build and run, ranked by how likely it is the one wanted.</summary>
/// <param name="Dir">Its folder ("" for the repo root); becomes the app's Subfolder.</param>
/// <param name="Hint">The .NET project or Dockerfile variant to use; becomes the app's ProjectHint.</param>
public sealed record AppCandidate(string Dir, string? Hint, ProjectKind Kind, string Title, string Detail, int Score);

public sealed class DetectionResult
{
    public ProjectKind Kind { get; set; }
    public string Title { get; set; } = "";
    public int? ContainerPort { get; set; }
    /// <summary>Generated Dockerfile; null when the repo's own Dockerfile is used or nothing was detected.</summary>
    public string? Dockerfile { get; set; }
    /// <summary>The repo's own Dockerfile, relative to the repo root, when <see cref="Kind"/> is Dockerfile.</summary>
    public string? RepoDockerfile { get; set; }
    /// <summary>The folder Docker builds from, relative to the repo root: "" for the whole repo, or the app's own folder.</summary>
    public string BuildContext { get; set; } = "";
    public string? DockerIgnore { get; set; }
    public string? SelectedProject { get; set; }
    public List<string> ProjectCandidates { get; set; } = [];
    public List<string> Evidence { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<EnvSuggestion> EnvSuggestions { get; } = [];

    /// <summary>
    /// Gitberth found nothing it knows how to build (the analyzer's catch-all, "Unknown project type"), so under Detect
    /// automatically Railpack builds it. Every Unknown Gitberth explains (an unreadable package.json, a .NET Framework
    /// project, a subfolder outside the repo, a module of a bigger build…) leaves it false. On a Railpack result it stays
    /// set: Railpack plans it because Gitberth couldn't.
    /// </summary>
    public bool Unrecognized { get; set; }

    /// <summary>The plan behind a <see cref="ProjectKind.Railpack"/> result, for New app's card and create_app.</summary>
    public global::Gitberth.Railpack.RailpackPlanResult? RailpackPlan { get; set; }

    /// <summary>
    /// The generated Dockerfile serves the site with nginx and carries vercel.json's routing in its nginx config, so the rules
    /// apply on every address: the image needs no routes label, and the edge applies nothing more.
    /// </summary>
    public bool AppliesRouting { get; set; }

    /// <summary>What the generated nginx does with vercel.json's routing, for the deploy log; null when it has none.</summary>
    public string? RoutingSummary { get; set; }

    /// <summary>Each rule of vercel.json's routing that the generated nginx can't do: "Skipped: …", one line each.</summary>
    public List<string> RoutingNotes { get; } = [];

    /// <summary>The folder of a site of plain files that's served, relative to the app's ("" for the app's own); null for anything else.</summary>
    public string? SiteFolder { get; set; }

    /// <summary>
    /// An uploaded folder of files with nothing to build (<see cref="FileFolder"/>): the deploy writes the pages that list its
    /// folders (<see cref="Sites.FolderPages"/>) into the source it builds.
    /// </summary>
    public bool ListsFiles { get; set; }

    /// <summary>
    /// Why the repo can't be built as the app's build settings say (a Procfile without the process they name, a Dockerfile
    /// that isn't there), or as a file of the repo's says (a command or folder with a line break, which a Dockerfile's line
    /// can't hold), in plain words: the deploy stops with it, and New app shows it. Null when nothing's wrong.
    /// </summary>
    public string? SettingsProblem { get; set; }

    /// <summary>
    /// The <see cref="Evidence"/> lines that say what came from the app's build settings, or from its netlify.toml (which
    /// wins over them): the deploy log says them too.
    /// </summary>
    public List<string> SettingsUsed { get; } = [];

    /// <summary>
    /// The <see cref="Evidence"/> lines about what the repo itself decides where the app's build settings change nothing:
    /// its Node.js version, and how it's installed (<see cref="RepoWords"/>). The deploy log says them too.
    /// </summary>
    public List<string> RepoSays { get; } = [];

    /// <summary>
    /// The functions of its api/ folder that run beside its files, as on Vercel (a site Gitberth serves with nginx); none
    /// for any other app.
    /// </summary>
    public FunctionSet Functions { get; set; } = FunctionSet.None;

    /// <summary>How its functions would be built, for a site whose api/ folder may have some: set where the site is detected.</summary>
    internal FunctionsBuild? FunctionsBuild { get; set; }

    /// <summary>Something can be built, as the app's build settings say (none of them names what isn't there).</summary>
    public bool CanBuild => Kind != ProjectKind.Unknown && SettingsProblem is null;
}
