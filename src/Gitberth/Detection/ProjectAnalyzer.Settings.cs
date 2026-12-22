using Gitberth.Apps;

namespace Gitberth.Detection;

/// <summary>
/// An app's build settings (<see cref="BuildSettings"/>) on top of what detection finds: the repo's own files win
/// (vercel.json, a Procfile line, the repo's Dockerfile), the settings fill in what they don't say. Each one used adds an
/// Evidence line, so New app and the deploy log say what was used; one that can't be (a Procfile without the process it
/// names, a Dockerfile that isn't there) is <see cref="DetectionResult.SettingsProblem"/>, and the deploy stops with it.
/// </summary>
public sealed partial class ProjectAnalyzer
{
    /// <summary>The port a Node front end listens on when its own start command runs it (PORT is set to it).</summary>
    internal const int OwnStartPort = 3000;

    /// <summary>An Evidence line for something taken from the build settings, which the deploy log says too.</summary>
    internal static void Settled(DetectionResult r, string line)
    {
        r.Evidence.Add(line);
        r.SettingsUsed.Add(line);
    }

    /// <summary>The app's build settings, or null when there are none to apply.</summary>
    private static BuildSettings? SettingsOf(AnalyzeOptions options) => options.Build?.Normalized() is { IsEmpty: false } s ? s : null;

    /// <summary>A start command of the settings' own applies: one typed in, or a Procfile process to run.</summary>
    private static bool OwnStart(BuildSettings? settings) => settings is not null && (settings.StartCommand is not null || settings.Process is not null);

    /// <summary>The process an app runs when nothing names another: Heroku's, Render's and Railway's web process.</summary>
    internal const string WebProcess = "web";

    /// <summary>What the deploy log says when the settings' web process has no Procfile to read.</summary>
    internal const string DefaultWebLine = "There's no Procfile, so its web process (in its build settings) starts as detected";

    /// <summary>
    /// The settings name the web process and the app's folder has no Procfile: that's the app's default process, which
    /// starts as detection says (Heroku runs a buildpack's own web process when a repo has no Procfile, and its API can't
    /// say which it was). Any other process with no Procfile is a problem (<see cref="StartFor"/>).
    /// </summary>
    private static bool DefaultWeb(string appRoot, BuildSettings settings) =>
        settings.StartCommand is null && settings.Process == WebProcess && ReadFirst(appRoot, "Procfile") is null;

    /// <summary>
    /// The Dockerfile the build settings name, relative to the app's folder (docker/web.Dockerfile): built as the repo's own
    /// Dockerfile is, from the app's folder (or the repo root, when its COPY lines expect it). One that isn't there is a
    /// <see cref="DetectionResult.SettingsProblem"/>; one outside the app's folder never gets here (BuildSettingsRules).
    /// </summary>
    private static DetectionResult SettingsDockerfile(string repoRoot, string appDir, string path)
    {
        var relative = NormalizeDir(RepoFiles.Join(appDir, NormalizeDir(path)!))!;
        var full = Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return Problem($"Its build settings build it with {relative}, which isn't in the repo. Add it, or change the Dockerfile in its build settings.");
        var evidence = $"Builds with {relative}, the Dockerfile its build settings name; it's used as-is";
        var r = RepoDockerfile(repoRoot, appDir, relative, RepoFiles.ReadBounded(full, RepoFiles.MaxDockerfile) ?? "", evidence);
        r.SettingsUsed.Add(evidence);
        return r;
    }

    /// <summary>A result that can't be built as the settings say: the deploy stops with <paramref name="problem"/>.</summary>
    private static DetectionResult Problem(string problem, string title = "Its build settings can't be used")
    {
        var r = new DetectionResult { Kind = ProjectKind.Unknown, Title = title, SettingsProblem = problem };
        r.Warnings.Add(problem);
        return r;
    }

    /// <summary>The title of a result a file of the repo's says can't be built: a command or folder a Dockerfile's line can't hold.</summary>
    internal const string RepoProblemTitle = "Its build can't be read from the repo";

    /// <summary>
    /// The start command the settings give: their own, or else the line of the Procfile process they name, in any language.
    /// Null with no problem when they give none, or name the web process with no Procfile to read (detection's start, see
    /// <see cref="DefaultWeb"/>); a problem when the app's folder has no Procfile, or no line for the process.
    /// </summary>
    internal static (string? Command, string? Evidence, string? Problem) StartFor(string appRoot, string appDir, BuildSettings settings)
    {
        if (settings.StartCommand is { } own) return (own, "Starts with the start command in its build settings", null);
        if (settings.Process is not { } process || DefaultWeb(appRoot, settings)) return (null, null, null);
        // "the Procfile" at the repo's root, "api/Procfile" in a folder.
        var name = appDir.Length == 0 ? "the Procfile" : RepoFiles.Join(appDir, "Procfile");
        if (ReadFirst(appRoot, "Procfile") is not { } text)
            return (null, null, $"Its build settings run the {process} process, but there's no {(appDir.Length == 0 ? "Procfile" : name)} to say how it starts. Add one with a line like `{process}: <command>`, or set the start command.");
        if (Procfile.Parse(text)?.Processes.GetValueOrDefault(process) is not { } line)
            return (null, null, $"Its build settings run the {process} process, but {name} has no {process} line. Add one, like `{process}: <command>`, or set the start command.");
        return (line, $"Starts with {name}'s {process} process, `{line}`, as its build settings say", null);
    }

    /// <summary>
    /// The settings' start command (or Procfile process) in the Dockerfile Gitberth generated: it becomes the last stage's
    /// CMD, through a shell. The repo's own Dockerfile is left alone: it says how the app starts.
    /// </summary>
    private static void WithStartCommand(DetectionResult r, string appRoot, string appDir, BuildSettings settings)
    {
        if (!OwnStart(settings) || r.SettingsProblem is not null) return;
        if (r.Kind == ProjectKind.Dockerfile)
        {
            r.Warnings.Add("The repo's own Dockerfile says how it starts, so the start command in its build settings isn't used. To start it another way, set Command in its settings.");
            return;
        }
        if (r.Kind == ProjectKind.Unknown || r.Dockerfile is null) return;
        var (command, evidence, problem) = StartFor(appRoot, appDir, settings);
        if (problem is not null)
        {
            r.SettingsProblem = problem;
            r.Warnings.Add(problem);
            return;
        }
        r.Dockerfile = DockerfileTemplates.WithStartCommand(r.Dockerfile, command!);
        Settled(r, evidence!);
    }

    /// <summary>
    /// The Node version the settings give, when the repo pins none (engines, .nvmrc, .node-version): "20", "22.x", "lts/jod".
    /// Null when they give none, or one that isn't a version.
    /// </summary>
    private static int? SettingsNode(BuildSettings? settings, int defaultMajor) =>
        settings?.NodeVersion is { } wanted && NodeVersions.FromSpec(wanted, defaultMajor) is int major and > 0 ? major : null;

    /// <summary>The Evidence lines for what a Node app took from its netlify.toml or its build settings, where its vercel.json said nothing.</summary>
    private static void SettingsEvidence(DetectionResult r, VercelConfig? vercel)
    {
        if (vercel is null || vercel.FromSettings.Count + vercel.FromNetlify.Count == 0) return;
        if (vercel.FromToml(VercelConfig.OutputField) && r.Kind == ProjectKind.NodeSpa)
            Settled(r, $"Its output folder, {vercel.OutputDirectory!.Trim('/')}/, is the publish folder in its netlify.toml");
        if (vercel.FromSettings.Contains(VercelConfig.OutputField) && r.Kind == ProjectKind.NodeSpa)
            Settled(r, $"Its output folder, {vercel.OutputDirectory!.Trim('/')}/, comes from its build settings");
        if (vercel.FromSettings.Contains(VercelConfig.FrameworkField))
            Settled(r, $"Its framework, {vercel.Framework}, comes from its build settings: it picks the prefix of the variables its front end is built with");
    }
}
