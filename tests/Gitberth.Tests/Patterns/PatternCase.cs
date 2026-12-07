using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Gitberth.Images;

namespace Gitberth.Tests.Patterns;

/// <summary>
/// A class of cases for the regular expressions of one of Gitberth's source files: <c>Patterns/Git/GitHubRepoRefPatterns.cs</c>
/// for <c>src/Gitberth/Git/GitHubRepoRef.cs</c>. <see cref="PatternTests"/> finds every class like it, and runs each
/// pattern's cases on the pattern itself, whatever code calls it.
/// </summary>
public interface IPatternTable
{
    static abstract IEnumerable<PatternCase> Cases { get; }
}

/// <summary>
/// One of Gitberth's regular expressions (a <c>[GeneratedRegex]</c> member) and what it must do: the texts it must match,
/// with the groups it captures; everything it must find in a text; and the near-misses it must reject. Its fingerprint pins
/// the cases to the pattern they were written for: when the pattern changes, the test says so until they're checked and
/// pinned again.
/// </summary>
public sealed class PatternCase
{
    private readonly List<PatternCheck> checks = [];

    private PatternCase(string owner, string member, string pin) => (Owner, Member, Pin) = (owner, member, pin);

    /// <summary>
    /// The pattern <paramref name="member"/> of <paramref name="owner"/> (the type's full name: Gitberth.Git.GitHubRepoRef; a
    /// nested type's with a +), pinned to its <paramref name="fingerprint"/> (PatternTests prints every pattern's).
    /// </summary>
    public static PatternCase For(string owner, string member, string fingerprint) => new(owner, member, fingerprint);

    public string Owner { get; }
    public string Member { get; }
    public string Pin { get; }
    public string Name => $"{Owner}.{Member}";
    public IReadOnlyList<PatternCheck> Checks => checks;

    /// <summary>
    /// The first match in <paramref name="text"/> succeeds, and each group listed captured that value: a group by its name or
    /// its number ("0" is the whole match), and null for a group that took no part.
    /// </summary>
    public PatternCase Matches(string text, params (string Group, string? Value)[] groups)
    {
        checks.Add(new PatternCheck(PatternCheckKind.Matches, text, groups, []));
        return this;
    }

    /// <summary>Every match in <paramref name="text"/>, in order, by its whole value; none at all is <c>FindsAll(text)</c>.</summary>
    public PatternCase FindsAll(string text, params string[] values)
    {
        checks.Add(new PatternCheck(PatternCheckKind.FindsAll, text, [], values));
        return this;
    }

    /// <summary>Nothing in <paramref name="text"/> matches.</summary>
    public PatternCase Rejects(string text)
    {
        checks.Add(new PatternCheck(PatternCheckKind.Rejects, text, [], []));
        return this;
    }
}

public enum PatternCheckKind { Matches, FindsAll, Rejects }

public sealed record PatternCheck(PatternCheckKind Kind, string Text, (string Group, string? Value)[] Groups, string[] Values)
{
    /// <summary>What's wrong with <paramref name="regex"/> on this check, or null.</summary>
    public string? Fault(Regex regex)
    {
        switch (Kind)
        {
            case PatternCheckKind.Rejects:
                var hit = regex.Match(Text);
                return hit.Success ? $"should reject {Show(Text)}, but matched {Show(hit.Value)} at {hit.Index}" : null;
            case PatternCheckKind.FindsAll:
                var found = regex.Matches(Text).Select(m => m.Value).ToArray();
                return found.SequenceEqual(Values) ? null
                    : $"in {Show(Text)} should find [{string.Join(", ", Values.Select(Show))}], but found [{string.Join(", ", found.Select(Show))}]";
            default:
                var match = regex.Match(Text);
                if (!match.Success)
                    return $"should match {Show(Text)}, but didn't";
                var wrong = new List<string>();
                foreach (var (group, value) in Groups)
                {
                    var number = int.TryParse(group, out var n) ? n : regex.GroupNumberFromName(group);
                    if (number < 0 || !regex.GetGroupNumbers().Contains(number))
                    {
                        wrong.Add($"it has no group {group}");
                        continue;
                    }
                    var g = match.Groups[number];
                    var got = g.Success ? g.Value : null;
                    if (got != value)
                        wrong.Add($"group {group} should be {(value is null ? "unmatched" : Show(value))}, but is {(got is null ? "unmatched" : Show(got))}");
                }
                return wrong.Count == 0 ? null : $"on {Show(Text)}: {string.Join("; ", wrong)}";
        }
    }

    public static string Show(string text)
    {
        var b = new StringBuilder("\"");
        foreach (var c in text)
            b.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        return b.Append('"').ToString();
    }
}

/// <summary>Gitberth's regular expressions, found by their <c>[GeneratedRegex]</c> attribute, and the tables of their cases.</summary>
public static class PatternCatalog
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public sealed record Pattern(Type Owner, MemberInfo Member, GeneratedRegexAttribute Attribute)
    {
        public string Name => $"{Owner.FullName}.{Member.Name}";

        /// <summary>The first 8 hex digits of the SHA-256 of the pattern, its options and its culture.</summary>
        public string Fingerprint
        {
            get
            {
                var text = $"{Attribute.Pattern}\u0000{(int)Attribute.Options}\u0000{Attribute.CultureName}";
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];
            }
        }

        public bool IsStatic => Member is MethodInfo { IsStatic: true } || Member is PropertyInfo { GetMethod.IsStatic: true };

        /// <summary>The pattern's instance, as Gitberth's own code gets it.</summary>
        public Regex Regex => Member switch
        {
            MethodInfo method => (Regex)method.Invoke(null, null)!,
            PropertyInfo property => (Regex)property.GetValue(null)!,
            _ => throw new InvalidOperationException($"{Name} is neither a method nor a property"),
        };
    }

    public static IReadOnlyList<Pattern> All { get; } = Find();

    public static IReadOnlyList<PatternCase> Cases { get; } = Tables();

    private static List<Pattern> Find()
    {
        var found = new List<Pattern>();
        foreach (var type in typeof(ImageReference).Assembly.GetTypes())
            foreach (var member in type.GetMembers(Members))
                if (member is MethodInfo or PropertyInfo && member.GetCustomAttribute<GeneratedRegexAttribute>() is { } attribute)
                    found.Add(new Pattern(type, member, attribute));
        return found.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    private static List<PatternCase> Tables()
    {
        var cases = new List<PatternCase>();
        foreach (var type in typeof(PatternCatalog).Assembly.GetTypes().Where(t => typeof(IPatternTable).IsAssignableFrom(t) && !t.IsInterface))
        {
            var property = type.GetProperty(nameof(IPatternTable.Cases), BindingFlags.Static | BindingFlags.Public)
                ?? throw new InvalidOperationException($"{type.Name} has no public static Cases");
            cases.AddRange((IEnumerable<PatternCase>)property.GetValue(null)!);
        }
        return cases;
    }
}
