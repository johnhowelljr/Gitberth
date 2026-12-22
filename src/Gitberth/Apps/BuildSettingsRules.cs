using System.Text.RegularExpressions;

namespace Gitberth.Apps;

/// <summary>
/// The Settings tab's Build and start card (a Git app's <see cref="BuildSettings"/>): what each field is called, what's
/// checked before it's saved, and how a change to them reads in the change's lines and the audit log.
/// </summary>
public static partial class BuildSettingsRules
{
    public const string Install = "install", Build = "build", Start = "start", Output = "output", Framework = "framework",
        Dockerfile = "dockerfile", Process = "process", Node = "node";

    /// <summary>The longest value a field takes.</summary>
    public const int MaxLength = 1000;

    /// <summary>Each field the card edits, with its label as the card shows it and its value (null: detected).</summary>
    public static IReadOnlyList<(string Field, string Label, string? Value)> Fields(BuildSettings s) =>
    [
        (Install, "Install command", s.InstallCommand),
        (Build, "Build command", s.BuildCommand),
        (Start, "Start command", s.StartCommand),
        (Output, "Output folder", s.OutputDirectory),
        (Framework, "Framework", s.Framework),
        (Dockerfile, "Dockerfile path", s.DockerfilePath),
        (Process, "Process", s.Process),
        (Node, "Node version", s.NodeVersion),
    ];

    /// <summary>What's wrong with one field (by its name above), in plain words; null when it can be saved.</summary>
    public static string? Problem(BuildSettings s, string field)
    {
        var (_, label, value) = Fields(s).First(f => f.Field == field);
        if (value is null) return null;
        var what = label.ToLowerInvariant();
        if (LineBreak(value)) return $"The {what} must be one line.";
        // Any other control character: each field goes on a line of the Dockerfile, or into a path (the security review of phase A).
        if (!Detection.DockerfileTemplates.OneLine(value)) return $"The {what} has a control character in it, which can't go on a Dockerfile's line.";
        if (value.Length > MaxLength) return $"The {what} is too long: {MaxLength:N0} characters at most.";
        return field switch
        {
            Output when Detection.ProjectAnalyzer.NormalizeDir(value) is null => "The output folder must be inside the app's folder, like dist.",
            Dockerfile when Detection.ProjectAnalyzer.NormalizeDir(value) is not { Length: > 0 } => "The Dockerfile path must be a file inside the app's folder, like docker/Dockerfile.",
            Process when !ProcessName().IsMatch(value) => "A process is a name from the Procfile, like web or worker.",
            Node when Detection.NodeVersions.FromSpec(value, Detection.NodeVersions.DefaultMajor) is null => "The Node version is a major version, like 22.",
            Framework when !FrameworkName().IsMatch(value) => "The framework is a name like nextjs, vite or astro.",
            _ => null,
        };
    }

    /// <summary>Every field's problem, for the save (the Ignored build step's too).</summary>
    public static List<string> Problems(BuildSettings s) =>
        [.. Fields(s).Select(f => Problem(s, f.Field)).OfType<string>(), .. IgnoreProblem(s.IgnoreCommand) is { } ignore ? [ignore] : Array.Empty<string>()];

    /// <summary>What's wrong with an Ignored build step, in plain words; null when it can be saved (or is empty).</summary>
    public static string? IgnoreProblem(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (LineBreak(command)) return "The ignored build step must be one line: put a longer script in a file of the repo, like bash ignore.sh.";
        if (!Detection.DockerfileTemplates.OneLine(command)) return "The ignored build step has a control character in it: put a longer script in a file of the repo, like bash ignore.sh.";
        if (command.Trim().Length > Detection.VercelGit.MaxCommand) return $"The ignored build step is too long: {Detection.VercelGit.MaxCommand:N0} characters at most.";
        return null;
    }

    // A line break of any kind: CR, LF, NEL, and Unicode's line and paragraph separators.
    private static bool LineBreak(string value) => value.AsSpan().IndexOfAny("\r\n\u0085\u2028\u2029") >= 0;

    /// <summary>The change's line for the Ignored build step (secrets a command carries hidden); null when it didn't change.</summary>
    public static (string Label, string Before, string After)? IgnoreChange(BuildSettings? before, BuildSettings? after)
    {
        var a = before?.Normalized().IgnoreCommand;
        var b = after?.Normalized().IgnoreCommand;
        return a == b ? null : ("Ignored build step", a is null ? "none" : Security.Masking.Text(a), b is null ? "none" : Security.Masking.Text(b));
    }

    /// <summary>
    /// The change's lines: one per field that changed, before and after ("detected" when unset), with a secret a command
    /// carries hidden. Null settings are none.
    /// </summary>
    public static IEnumerable<(string Label, string Before, string After)> Changes(BuildSettings? before, BuildSettings? after)
    {
        var a = Fields(before?.Normalized() ?? new BuildSettings());
        var b = Fields(after?.Normalized() ?? new BuildSettings());
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Value == b[i].Value) continue;
            yield return (a[i].Label, Shown(a[i].Value), Shown(b[i].Value));
        }
        if (before?.Normalized().Routing != after?.Normalized().Routing)
            yield return ("Routing", before?.Routing is null ? "none" : "set", after?.Routing is null ? "none" : before?.Routing is null ? "set" : "changed");
    }

    private static string Shown(string? value) => value is null ? "detected" : Security.Masking.Text(value);

    // A Procfile's process names: letters, digits, - and _ (Heroku's own rule).
    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z")]
    private static partial Regex ProcessName();

    // Vercel's framework names: nextjs, create-react-app, sveltekit-1.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]*\z")]
    private static partial Regex FrameworkName();
}
