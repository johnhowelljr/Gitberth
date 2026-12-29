using System.Globalization;
using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Detection;

namespace Gitberth.Diagnosis;

/// <summary>What the rules know about an app: a log, how its deploy ended, and its settings as they're saved now.</summary>
public sealed record DiagnosisFacts
{
    /// <summary>As its page names it.</summary>
    public required string Name { get; init; }

    /// <summary>Its key: its container's name, which its page's address has.</summary>
    public required string Key { get; init; }

    public LogText Log { get; init; } = LogText.Empty;

    /// <summary>What its deploy ended with ("The new container exited (code 139)."); null when it worked, or there's none.</summary>
    public string? Error { get; init; }

    /// <summary>Its deploy failed or was rolled back, or its container doesn't stay up. Otherwise it runs, and only advice is given.</summary>
    public bool Failed { get; init; }

    /// <summary>Its settings are its own and Gitberth's to change: not a preview's (its parent's), nor a Compose app's (its file's).</summary>
    public bool CanChange { get; init; } = true;

    /// <summary>It's a preview of another app.</summary>
    public bool Preview { get; init; }

    /// <summary>A later deploy came after the one the log is from: this is how it was then.</summary>
    public bool Past { get; init; }

    /// <summary>Gitberth deploys it; any other container is made again with its new settings, and what it wrote in itself is gone then.</summary>
    public bool Deploys { get; init; } = true;

    /// <summary>Its deploys build its image, from a repo or an upload.</summary>
    public bool Builds { get; init; } = true;

    /// <summary>What it's built from was uploaded: there's no repo to commit and push to.</summary>
    public bool Uploaded { get; init; }

    /// <summary>It runs on another server, whose volumes only its own deploys reach.</summary>
    public bool OnServer { get; init; }

    public ProjectKind Kind { get; init; }

    /// <summary>Its variables, mounts, ports and limits.</summary>
    public ContainerSettings Settings { get; init; } = new();

    public BuildSettings BuildSettings { get; init; } = new();

    /// <summary>Who says how its image is built, as its settings are now. The log of its deploy says how it was then.</summary>
    public ImageBuilder Builder { get; init; }

    public int? WebPort { get; init; }

    public string? HealthPath { get; init; }

    /// <summary>Its main domain; null when it has none.</summary>
    public string? Domain { get; init; }

    public string? ReleaseCommand { get; init; }

    /// <summary>What a Git app's volumes are called on Docker before their own name (gb-shop-); empty for any other app.</summary>
    public string VolumePrefix { get; init; } = "";

    /// <summary>The files the running version made in its own container, outside its volumes: a deploy throws them away.</summary>
    public IReadOnlyList<string> Written { get; init; } = [];

    /// <summary>The databases Gitberth made for it, and the variable each one's address is in.</summary>
    public IReadOnlyList<(DatabaseKind Kind, string Variable)> Databases { get; init; } = [];

    /// <summary>The variables every deploy or production's gets, without the image's own.</summary>
    internal IEnumerable<EnvSetting> Env => Settings.Env.Where(e => !e.FromImage && e.Scope is EnvScope.All or EnvScope.Production);

    internal string? ValueOf(string key) => Env.LastOrDefault(e => e.Key == key)?.Value;

    internal bool Has(string key) => ValueOf(key) is { Length: > 0 } || Databases.Any(d => d.Variable == key);

    /// <summary>The mount a folder is in, the closest one; null when it's in the container itself.</summary>
    internal MountSetting? MountOf(string folder) =>
        Settings.Mounts.Where(m => Folders.Within(folder, m.Target)).OrderByDescending(m => m.Target.Length).FirstOrDefault();

    /// <summary>The container that failed didn't have the mount at this folder: it was added after that.</summary>
    internal bool MountedSince(string target) => Log.Ran is { } ran && !ran.Contains($":{target} ", StringComparison.Ordinal) && !ran.Contains($":{target}:", StringComparison.Ordinal);

    /// <summary>The container that failed didn't have the variable: it was added after that.</summary>
    internal bool SetSince(string key) => Log.Ran is { } ran && !ran.Contains($"-e {key}=", StringComparison.Ordinal) && !ran.Contains($"-e '{key}=", StringComparison.Ordinal)
        && !ran.Contains($"-e {key} ", StringComparison.Ordinal);

    /// <summary>A volume as the app's own settings name it: data for gb-shop-data.</summary>
    internal string ShortName(string volume) =>
        VolumePrefix.Length > 0 && volume.StartsWith(VolumePrefix, StringComparison.Ordinal) ? volume[VolumePrefix.Length..] : volume;

    internal ImageBuilder BuiltBy => Log.Builder ?? Builder;

    /// <summary>A Dockerfile of its own builds it: the install command and the Node.js version in its settings change nothing there.</summary>
    internal bool OwnDockerfile => BuiltBy == ImageBuilder.Dockerfile;

    /// <summary>What failed is its release command, which ran in a container of the new version.</summary>
    internal bool Releasing => Error?.StartsWith("The release command", StringComparison.Ordinal) == true;

    internal string Page(string tab) => $"apps/{Uri.EscapeDataString(Key)}/{tab}";
}

/// <summary>
/// What's wrong with an app, read from its log and its settings: the failures Gitberth knows, each with how to put it right
/// and, where Gitberth can, the fix. Pure: it reads what it's given and touches nothing. A failed deploy always gets at
/// least the line of its log that looks most like the reason.
/// </summary>
public static partial class DiagnosisRules
{
    /// <summary>At most this many findings: past the first few they're one cause seen from several sides.</summary>
    public const int Most = 8;

    /// <summary>What's wrong, problems first, in the order the rules look: each cause once.</summary>
    public static IReadOnlyList<Finding> Find(DiagnosisFacts facts)
    {
        var found = new List<Finding>();
        if (facts.Failed)
        {
            // What stops a build comes first: nothing after it ran.
            found.AddRange(OfBuild(facts));
            found.AddRange(OfFolders(facts));
            found.AddRange(OfMissingSettings(facts));
            found.AddRange(OfDatabase(facts));
            found.AddRange(OfPorts(facts));
            found.AddRange(OfMemory(facts));
            found.AddRange(OfStart(facts));
            found.AddRange(OfHealthUrl(facts));
            if (found.Count == 0 && (ReleaseFailed(facts) ?? StoppedFor(facts) ?? Telling(facts)) is { } line) found.Add(line);
        }
        // What the settings alone say, for an app that runs too.
        found.AddRange(OfExampleValues(facts));
        found.AddRange(OfUnkeptData(facts));
        return [.. found.DistinctBy(f => f.Id, StringComparer.Ordinal).OrderByDescending(f => f.Level).Take(Most)
            .Select(f => facts.CanChange || f.Fix is null or { Steps.Count: 0 } ? f : f with { Fix = null })
            .Select(f => facts.Uploaded ? f with { What = ForUpload(f.What), How = ForUpload(f.How) } : f)];
    }

    // The same words for an app whose folder was uploaded.
    private static string ForUpload(string words) => UploadWords.Aggregate(words, (said, w) => said.Replace(w.Repo, w.Upload, StringComparison.Ordinal));

    private static readonly (string Repo, string Upload)[] UploadWords =
    [
        ($"push: {PushIt}", "upload the folder again."), ("push.", "upload the folder again."),
        ("commit it with the lock file", "update the lock file"), ("commit it with Gemfile.lock", "keep Gemfile.lock with it"), ("'s committed", "'s in the folder"), ("is committed", "is in the folder"), ("commit ", "keep "),
        ("a subfolder of the repo", "a subfolder of what you uploaded"), ("the repo", "the folder"),
    ];

    // ---- When no rule knows it ----

    // Its release command said why itself, or nothing at all.
    private static Finding? ReleaseFailed(DiagnosisFacts f) => !f.Releasing ? null
        : new Finding("release", FindingLevel.Problem, "Its release command failed",
            "It runs before each new version takes over. When it fails, the version before goes on running.",
            "Correct what it says, or change the command (Settings › Release command). Then deploy it again.")
        {
            Line = LogText.Quote(Reason(f.Log.App) ?? f.Log.App.LastOrDefault() ?? f.Error!), Link = ReleaseLink(f), Fix = f.Deploys ? Again(f) : null,
        };

    // The deploy's own error says why: Docker refused to start the container, or Gitberth stopped it for a reason it gives.
    private static Finding? StoppedFor(DiagnosisFacts f)
    {
        if (f.Error is not { } error || SeeTheLog().IsMatch(error)) return null;
        var docker = !f.Deploys || error.StartsWith("docker run failed: ", StringComparison.Ordinal);
        return new Finding(docker ? "refused" : "stopped", FindingLevel.Problem, docker ? "Docker won't start its container" : "The deploy stopped",
            docker ? "Docker refused what the container was to be started with." : "This is what stopped it.",
            docker ? $"Change the setting it names (Settings), and {(f.Deploys ? "deploy" : "start")} it again." : "Put that right, then deploy it again.")
        {
            // Started with the same settings it's refused again.
            Line = LogText.Quote(DockersOwn(error.Split('\n')[0])), Link = docker ? new("Settings", f.Page("settings")) : null, Fix = docker ? null : Again(f),
        };
    }

    // What Docker says is wrong, without the names of its own parts before it: "docker: Error response from daemon: …".
    private static string DockersOwn(string line)
    {
        var said = line.Trim();
        foreach (var part in DockersParts)
            if (said.StartsWith(part, StringComparison.Ordinal)) said = said[part.Length..];
        return said;
    }

    private static readonly string[] DockersParts =
    [
        "docker run failed: ", "docker: ", "Error response from daemon: ", "failed to create task for container: ", "failed to create shim task: ",
        "OCI runtime create failed: ", "runc create failed: ", "unable to start container process: ", "error during container init: ",
    ];

    // The line that looks most like the reason: the first one that says so, the app's or else the build's. The last words of
    // an app that ended are its reason too; those of one that still runs (it's unhealthy) are only its latest.
    private static Finding? Telling(DiagnosisFacts f)
    {
        var line = Reason(f.Log.App) ?? Reason(f.Log.Build.Where(l => !BuildKitEnd().IsMatch(l))) ?? (f.Error is null ? null : f.Log.App.LastOrDefault())
            ?? f.Log.Build.LastOrDefault(l => BuildKitEnd().IsMatch(l)) ?? f.Error;
        if (line is null) return null;
        return new Finding("log", FindingLevel.Problem, "Gitberth doesn't know this one", "This is the line of the log that looks most like the reason.",
            f.Builds ? "If it's in the code, fix it there and push: Gitberth deploys the new commit by itself. If it passes by itself (a download that broke off, a service that was down), deploy it again."
                : "If it's a setting, change it on the app's Environment or Settings tab. The image's own documentation says what it needs.")
        {
            Line = LogText.Quote(line),
            Fix = f.Deploys ? Again(f) : null,
        };
    }

    // The first line that says it gave up; else the first that is an error by its name ("TypeError: …"); else the first with an
    // error's words in it.
    private static string? Reason(IEnumerable<string> lines)
    {
        var said = WithoutCode(lines).Where(l => !Beside().IsMatch(l)).ToList();
        return said.FirstOrDefault(l => Loud().IsMatch(l)) ?? said.FirstOrDefault(l => Named().IsMatch(l)) ?? said.FirstOrDefault(l => Error().IsMatch(l));
    }

    // Without the line of the code it stopped at, which a program shows with a mark under it: "    ^~~".
    private static List<string> WithoutCode(IEnumerable<string> lines)
    {
        var said = new List<string>();
        foreach (var line in lines)
            if (!line.AsSpan().Trim("^~ ").IsEmpty) said.Add(line);
            else if (said.Count > 0) said.RemoveAt(said.Count - 1);
        return said;
    }

    // ---- Shared by the rules ----

    // No step but the deploy itself.
    private static FindingFix Again(DiagnosisFacts f) => new($"Gitberth deploys {f.Name} again, as it is.", [], "Deploy again");

    // What a person does once it's put right.
    private static string DeployAgain(DiagnosisFacts f) => f.Deploys ? "deploy it again" : "start it again";

    // What a deploy that came before the setting says: the ones after it have it, or the next one will.
    private static (string What, string How) PutRightSince(DiagnosisFacts f, string since) =>
        f.Past ? (since + ".", "There's nothing left to do about it: the deploys after this one have it.") : ($"{since}, and it hasn't been deployed with it yet.", "Deploy it again.");

    // Where the build's settings are changed; none for a Dockerfile of its own, which doesn't read them.
    private static FindingLink? BuildLink(DiagnosisFacts f) => f.OwnDockerfile ? null : new("Build and start", f.Page("settings#sec-build"));

    private static FindingLink ReleaseLink(DiagnosisFacts f) => new("Release command", f.Page("settings#sec-release"));

    private static string ThenDeploys(DiagnosisFacts f) =>
        f.Builds ? $"then builds and deploys {f.Name} again" : f.Deploys ? $"then deploys {f.Name} again" : $"then starts {f.Name} again with it";

    // The button of a fix that asks for values.
    private static string SaveAnd(DiagnosisFacts f) => f.Deploys ? "Save and deploy" : "Save and start again";

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>"A", "A and B", "A, B and C".</summary>
    internal static string Join(IReadOnlyList<string> words) =>
        words.Count == 0 ? "" : words.Count == 1 ? words[0] : string.Join(", ", words.SkipLast(1)) + " and " + words[^1];

    // The first line a pattern finds, with its match.
    private static (string Line, Match Match)? First(IEnumerable<string> lines, Regex pattern)
    {
        foreach (var line in lines)
            if (pattern.Match(line) is { Success: true } m) return (line, m);
        return null;
    }

    private static string Of(Match m, params ReadOnlySpan<string> groups)
    {
        foreach (var name in groups)
            if (m.Groups[name] is { Success: true, Value.Length: > 0 } g) return g.Value;
        return "";
    }

    // How a deploy ends when the reason is in the log: "The new container exited (code 1).", "…; the log above shows why."
    [GeneratedRegex(@"\bexited \(code |\blog above\b|\bexit code \d|reports unhealthy|^Health check failed for |didn't open port|stopped before |didn't finish within|ran out of memory")]
    private static partial Regex SeeTheLog();

    // How a program says it gave up: these come before anything else that has "error" in it.
    [GeneratedRegex(@"^(Unhandled exception|Uncaught \w|panic: |fatal error: |thread '[^']*' panicked)|\bFATAL\b", RegexOptions.IgnoreCase)]
    private static partial Regex Loud();

    // An error by its name, then what it says: "TypeError: …", "socket.gaierror: …", "django.core.exceptions.ImproperlyConfigured: …".
    [GeneratedRegex(@"^(?:[\w.]*(?:[Ee]rror|Exception)|(?:\w+\.)+[A-Z]\w+)(?: \[\w+\])?: \S")]
    private static partial Regex Named();

    [GeneratedRegex(@"\b(\w*(Error|Exception)|fatal|failed|cannot|can't|unable to|not found|denied|refused)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Error();

    // Lines with an error's words in them that aren't the error: a stack's, warnings, and what npm says around it.
    [GeneratedRegex("""
        ^(?:at\ |warn(?:ing)?\b|Traceback\ |File\ "|throw\ |Emitted\ 'error'\ event|npm\ (?:(?:notice|warn)\b|(?:ERR!|error)\ (?:code|errno|syscall|path|command|node)\b|(?:ERR!|error)\ A\ complete\ log\b))
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Beside();

    // BuildKit's own last words, which only say that a step of the Dockerfile failed.
    [GeneratedRegex(@"failed to (solve|build)|did not complete successfully|^-+$|^ERROR: process ", RegexOptions.IgnoreCase)]
    private static partial Regex BuildKitEnd();
}
