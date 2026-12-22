using System.Text.RegularExpressions;
using Gitberth.Domains;

namespace Gitberth.Previews;

/// <summary>
/// An environment's name (staging, qa) and the branches it follows (a branch, or a glob such as release/*): what's allowed,
/// what a branch matches, its domain, and which branch a glob's environment follows. Pure, so every rule is tested on its own.
/// </summary>
public static partial class EnvironmentNames
{
    /// <summary>The longest name: it goes into the environment's slug, container and domain.</summary>
    public const int MaxName = 20;

    /// <summary>Names a variable's scope already has, or Vercel's own environments: never an environment's.</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.Ordinal)
    {
        "all", "production", "prod", "preview", "previews", "development", "dev-server", "environment", "environments",
    };

    /// <summary>The name as it's kept: trimmed, lower case, spaces and underscores as '-'.</summary>
    public static string Normalize(string? input) =>
        (input ?? "").Trim().ToLowerInvariant().Replace(' ', '-').Replace('_', '-');

    /// <summary>Why a name can't be an environment's, or null.</summary>
    public static string? Problem(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Give the environment a name, such as staging."
        : name.Length > MaxName ? $"An environment's name is at most {MaxName} characters."
        : !NameRule().IsMatch(name) ? "An environment's name is lower-case letters, digits and '-', and starts with a letter (staging, qa, uat-2)."
        : Reserved.Contains(name) ? $"{name} is taken by Gitberth's own scopes: choose another name, such as staging."
        : null;

    /// <summary>A branch name or a glob (* for any characters, / included; ? for one) holds a wildcard.</summary>
    public static bool IsPattern(string? branch) => branch is not null && branch.IndexOfAny(['*', '?']) >= 0;

    /// <summary>Why a branch (or glob) can't be followed, or null.</summary>
    public static string? BranchProblem(string? branch) =>
        string.IsNullOrWhiteSpace(branch) ? "Name the branch it follows, such as staging, or a pattern such as release/*."
        : branch.Trim() != branch || branch.Any(char.IsWhiteSpace) ? "A branch has no spaces."
        : branch.Length > 200 ? "That branch name is too long."
        : branch.StartsWith('-') || branch.Contains("..", StringComparison.Ordinal) || branch.IndexOfAny(['~', '^', ':', '\\', '[']) >= 0 || branch.EndsWith('/')
            || branch.EndsWith(".lock", StringComparison.Ordinal) || branch.StartsWith("refs/", StringComparison.Ordinal)
            ? $"{branch} isn't a branch name Git takes (name it as Git shows it, without refs/heads/)."
        : branch.Trim('*', '?', '/').Length == 0 ? "A pattern that matches every branch would take production's too: name part of it, such as release/*."
        : null;

    /// <summary>Whether <paramref name="branch"/> is <paramref name="pattern"/>, or matches it as a glob (* any characters, / included; ? one).</summary>
    public static bool Matches(string pattern, string branch)
    {
        if (!IsPattern(pattern)) return string.Equals(pattern, branch, StringComparison.Ordinal);
        var regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(branch, regex, RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(100));
    }

    /// <summary>
    /// The environment's domain, from its parent's main one: the first label with -&lt;name&gt; added, the rest as it is
    /// (app.example.com gives app-staging.example.com), so it's one level below the zone and Cloudflare's free certificate
    /// covers it. A main domain at a zone's apex (example.com) gives &lt;parent&gt;-staging.example.com. Null when no usable name
    /// comes out.
    /// </summary>
    public static string? Hostname(string mainDomain, string parentSlug, string name)
    {
        var main = mainDomain.Trim().TrimEnd('.').ToLowerInvariant();
        var labels = main.Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length == 0)) return null;
        var apex = labels.Length == 2;
        var first = (apex ? parentSlug : labels[0]) + "-" + name;
        if (first.Length > PreviewNames.MaxLabel) first = $"{first[..(PreviewNames.MaxLabel - 5)].TrimEnd('-')}-{PreviewNames.Hash("env/" + name)}";
        var hostname = $"{first}.{(apex ? main : string.Join('.', labels.Skip(1)))}";
        return DomainNames.Problem(hostname) is null ? hostname : null;
    }

    /// <summary>
    /// Which branch an environment that follows a glob follows now, and the branches' commits to remember for the next look.
    /// <list type="bullet">
    /// <item>A branch that matches and got a new commit since the last look (or is new) is followed: the one that moved last.
    /// When several moved between two looks, one other than the current one, the last by name (release/2 before release/1).</item>
    /// <item>On the first look (Gitberth just started, or the environment is new) nothing moved: it keeps its branch while
    /// that still matches and exists; else, the only matching branch, or none while several match and none has moved.</item>
    /// <item>The production branch is never followed: it's production's.</item>
    /// </list>
    /// </summary>
    /// <param name="seen">The matching branches' commits at the last look; null on the first.</param>
    /// <returns>The branch to follow (null: none yet), and what to remember.</returns>
    public static (string? Branch, Dictionary<string, string> Seen) Follow(string pattern, string? current, string productionBranch,
        IReadOnlyList<Git.RemoteBranch> branches, IReadOnlyDictionary<string, string>? seen)
    {
        var matching = branches.Where(b => b.Name != productionBranch && Matches(pattern, b.Name))
            .GroupBy(b => b.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Sha, StringComparer.Ordinal);
        if (seen is not null)
        {
            var moved = matching.Where(m => !seen.TryGetValue(m.Key, out var sha) || sha != m.Value).Select(m => m.Key).ToList();
            if (moved.Count > 0)
            {
                var pick = moved.Where(b => b != current).DefaultIfEmpty(moved[0]).OrderByDescending(b => b, StringComparer.Ordinal).First();
                return (pick, matching);
            }
        }
        if (current is not null && matching.ContainsKey(current)) return (current, matching);
        return (matching.Count == 1 ? matching.Keys.First() : null, matching);
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]*\z")]
    private static partial Regex NameRule();
}
