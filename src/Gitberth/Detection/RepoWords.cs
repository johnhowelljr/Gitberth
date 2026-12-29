namespace Gitberth.Detection;

/// <summary>
/// How a deploy's log says what the repo itself decides about its build (<see cref="DetectionResult.RepoSays"/>), where a
/// setting of the app's changes nothing: what reads the log of a failed one looks for these (Diagnosis.DiagnosisRules).
/// </summary>
public static class RepoWords
{
    public const string VercelInstallsAndBuilds = "Installs and builds the way its vercel.json says";
    public const string VercelInstalls = "Installs the way its vercel.json says";
    public const string RootInstalls = "Installs the repo root's packages too, which the app uses";
    public const string OthersInstall = "The app also uses ";

    // The files that say which Node.js version it is, as NodeVersions.Resolve names them.
    private static readonly string[] NodeFiles = [".nvmrc", ".node-version", "engines.node"];

    /// <summary>"Node 18 (.nvmrc: v18.20.4)", on one line whatever the file has.</summary>
    public static string Node(int major, string source)
    {
        var line = source.ReplaceLineEndings(" ");
        return $"Node {major} ({(line.Length > 80 ? line[..80] + "…" : line)})";
    }

    /// <summary>The file a Node.js version is from (.nvmrc), as such a line says; null when it's any other line.</summary>
    public static string? NodeFile(string line) =>
        line.StartsWith("Node ", StringComparison.Ordinal) ? NodeFiles.FirstOrDefault(f => line.Contains($" ({f}: ", StringComparison.Ordinal)) : null;
}
