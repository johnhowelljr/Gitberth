using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>One rule of vercel.json's git.deploymentEnabled: a branch name or a minimatch glob, and whether those branches deploy.</summary>
public sealed record BranchRule(string Pattern, bool Deploys);

/// <summary>
/// What a vercel.json says about when a commit deploys by itself, as Vercel reads it: its ignoreCommand (Vercel's Ignored
/// Build Step: a command whose exit 0 skips the build) and git.deploymentEnabled (false: no automatic deploys from Git;
/// an object of branch names or globs, each false or true). The older github.enabled: false counts as deploymentEnabled
/// false. Kept on the app as JSON (Apps.VercelSwitches) from its last production build, for its Settings tab and its
/// previews; each deploy reads its own commit's.
/// </summary>
public sealed record VercelGit(string? IgnoreCommand, bool? AllDeploy, IReadOnlyList<BranchRule> Branches)
{
    public static readonly VercelGit None = new(null, null, []);

    /// <summary>The longest ignoreCommand Gitberth runs: Vercel's own field takes far less.</summary>
    public const int MaxCommand = 1000;

    /// <summary>Nothing set: every commit deploys by itself, and nothing runs first.</summary>
    public bool IsEmpty => IgnoreCommand is null && AllDeploy is null && Branches.Count == 0;

    /// <summary>
    /// Whether a new commit of <paramref name="branch"/> deploys by itself. Every branch does unless a rule says otherwise;
    /// one that several rules match deploys when any of them says true, as on Vercel.
    /// </summary>
    public bool Deploys(string branch)
    {
        if (AllDeploy == false) return false;
        var matching = Branches.Where(r => BranchGlob.Matches(r.Pattern, branch)).ToList();
        return matching.Count == 0 || matching.Any(r => r.Deploys);
    }

    /// <summary>The rule that turns the branch off, as the log and the Settings tab quote it; null when it deploys.</summary>
    public string? OffBecause(string branch)
    {
        if (Deploys(branch)) return null;
        if (AllDeploy == false) return "\"deploymentEnabled\": false";
        var rule = Branches.First(r => !r.Deploys && BranchGlob.Matches(r.Pattern, branch));
        return $"\"{rule.Pattern}\": false";
    }

    /// <summary>Whether any rule turns anything off.</summary>
    public bool TurnsOff => AllDeploy == false || Branches.Any(r => !r.Deploys);

    /// <summary>The folder's vercel.json's switches (<see cref="VercelConfig.Read"/>); none when it has none, or describes another folder.</summary>
    public static VercelGit Load(string folder) =>
        VercelConfig.Read(folder) is { } root && VercelConfig.RootDirectory(root) is not { Length: > 0 } ? From(root) : None;

    /// <summary>The switches of a vercel.json's root object.</summary>
    public static VercelGit From(JsonElement root)
    {
        string? command = null;
        if (root.TryGetProperty("ignoreCommand", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { } text && text.Trim().Length > 0)
            command = text.Trim();
        bool? all = null;
        var rules = new List<BranchRule>();
        if (root.TryGetProperty("git", out var git) && git.ValueKind == JsonValueKind.Object && git.TryGetProperty("deploymentEnabled", out var enabled))
        {
            if (enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) all = enabled.GetBoolean();
            else if (enabled.ValueKind == JsonValueKind.Object)
                foreach (var p in enabled.EnumerateObject())
                    if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False && p.Name.Trim().Length > 0)
                        rules.Add(new BranchRule(p.Name.Trim(), p.Value.GetBoolean()));
        }
        // The older spelling, which Vercel still reads: github.enabled false deploys nothing from Git.
        if (all is null && root.TryGetProperty("github", out var gh) && gh.ValueKind == JsonValueKind.Object
            && gh.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.False)
            all = false;
        return new VercelGit(command, all, rules);
    }

    /// <summary>As the app keeps it: vercel.json's own shape ({"ignoreCommand": …, "git": {"deploymentEnabled": …}}); null when nothing is set.</summary>
    public string? ToJson()
    {
        if (IsEmpty) return null;
        var o = new JsonObject();
        if (IgnoreCommand is not null) o["ignoreCommand"] = IgnoreCommand;
        if (AllDeploy is bool all) o["git"] = new JsonObject { ["deploymentEnabled"] = all };
        else if (Branches.Count > 0)
        {
            var rules = new JsonObject();
            foreach (var r in Branches) rules[r.Pattern] = r.Deploys;
            o["git"] = new JsonObject { ["deploymentEnabled"] = rules };
        }
        return o.ToJsonString();
    }

    /// <summary>The kept switches; none for no JSON or JSON that can't be read.</summary>
    public static VercelGit FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? From(doc.RootElement) : None;
        }
        catch (JsonException)
        {
            return None;
        }
    }

    /// <summary>
    /// What the Settings tab says of the switches for an app on <paramref name="branch"/>, one sentence each: which
    /// branches don't deploy by themselves. Empty when every branch does.
    /// </summary>
    public IReadOnlyList<string> Describe(string branch)
    {
        if (AllDeploy == false) return ["vercel.json turns off automatic deploys: no commit deploys by itself, and there are no previews. Deploy by hand still builds."];
        var lines = new List<string>();
        if (!Deploys(branch)) lines.Add($"vercel.json: {branch} doesn't deploy by itself ({OffBecause(branch)}). Deploy by hand still builds.");
        var off = Branches.Where(r => !r.Deploys && !BranchGlob.Matches(r.Pattern, branch)).Select(r => r.Pattern).ToList();
        if (off.Count > 0) lines.Add($"vercel.json: no previews of {string.Join(", ", off)}.");
        return lines;
    }
}

/// <summary>
/// A branch pattern as vercel.json's git.deploymentEnabled writes it, matched the way minimatch matches a branch name: a
/// name matches itself, * any characters but /, ** any characters, ? one character but /, [abc] and [!abc] one of (or
/// none of) those, {a,b} either, and a leading ! turns the pattern around. Built at run time, so it never backtracks.
/// </summary>
public static class BranchGlob
{
    public static bool Matches(string pattern, string branch)
    {
        var p = pattern.Trim();
        if (p == branch) return true;
        var negate = false;
        while (p.StartsWith('!'))
        {
            negate = !negate;
            p = p[1..];
        }
        if (p.Length == 0) return negate;
        bool found;
        try
        {
            found = new Regex(ToRegex(p), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking).IsMatch(branch);
        }
        catch (ArgumentException)
        {
            // A pattern minimatch would take as text (an unclosed [): only the branch of that very name.
            found = p == branch;
        }
        return found != negate;
    }

    /// <summary>The pattern as an expression anchored at both ends.</summary>
    internal static string ToRegex(string pattern)
    {
        var sb = new StringBuilder("^");
        var braces = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            switch (ch)
            {
                case '\\' when i + 1 < pattern.Length:
                    sb.Append(Regex.Escape(pattern[++i].ToString()));
                    break;
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    while (i + 1 < pattern.Length && pattern[i + 1] == '*') i++;
                    sb.Append(".*");
                    break;
                case '*':
                    sb.Append("[^/]*");
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '[' when pattern.IndexOf(']', i + 1) is var close and > 0:
                {
                    var set = pattern[(i + 1)..close];
                    var negated = set.StartsWith('!') || set.StartsWith('^');
                    if (negated) set = set[1..];
                    if (set.Length == 0)
                    {
                        sb.Append(Regex.Escape(pattern[i..(close + 1)]));
                    }
                    else
                    {
                        sb.Append(negated ? "[^/" : "[");
                        foreach (var s in set) sb.Append(s is '\\' or ']' or '[' or '^' ? "\\" + s : s.ToString());
                        sb.Append(']');
                    }
                    i = close;
                    break;
                }
                case '{':
                    braces++;
                    sb.Append("(?:");
                    break;
                case ',' when braces > 0:
                    sb.Append('|');
                    break;
                case '}' when braces > 0:
                    braces--;
                    sb.Append(')');
                    break;
                default:
                    sb.Append(Regex.Escape(ch.ToString()));
                    break;
            }
        }
        // An unclosed { is text, as minimatch has it: the expression would be broken, so the pattern only names itself.
        if (braces > 0) throw new ArgumentException("unclosed {");
        return sb.Append('$').ToString();
    }
}
