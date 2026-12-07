using System.Text.RegularExpressions;

namespace Gitberth.Tests.Patterns;

/// <summary>
/// Every regular expression of Gitberth's is tested on its own: each has a table of cases (what it must match, with its
/// groups, what it must find, and the near-misses it must reject), pinned to the pattern they were written for. Line
/// coverage only shows that the code calling a pattern ran; these show what the pattern itself does.
/// </summary>
public class PatternTests
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(5);

    public static TheoryData<string> Tested => [.. PatternCatalog.Cases.Select(c => c.Name).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// The patterns that came before their tables (StillToWrite.txt): name, and the fingerprint it had when it was listed.
    /// </summary>
    internal static Dictionary<string, string> StillToWrite() =>
        File.ReadLines(Path.Combine(HelpTests.RepoRoot, "tests", "Gitberth.Tests", "Patterns", "StillToWrite.txt"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToDictionary(parts => parts[1], parts => parts[0], StringComparer.Ordinal);

    [Fact]
    public void Every_regular_expression_has_cases_of_its_own()
    {
        var tested = PatternCatalog.Cases.Select(c => c.Name).ToHashSet();
        var listed = StillToWrite();
        var all = PatternCatalog.All.ToDictionary(p => p.Name);
        var faults = new List<string>();
        foreach (var p in PatternCatalog.All.Where(p => !tested.Contains(p.Name)))
        {
            var shown = $"  {p.Name}  {p.Fingerprint}  {PatternCheck.Show(p.Attribute.Pattern)}" +
                (p.Attribute.Options == RegexOptions.None ? "" : $" ({p.Attribute.Options})");
            if (!listed.TryGetValue(p.Name, out var pin))
                faults.Add($"{shown}\n    no cases: add its PatternCase to the table of its source file");
            else if (pin != p.Fingerprint)
                faults.Add($"{shown}\n    changed since StillToWrite.txt listed it: write its table, then take its line off the list");
        }
        foreach (var name in listed.Keys.Order(StringComparer.Ordinal))
        {
            if (!all.ContainsKey(name))
                faults.Add($"  {name}\n    on StillToWrite.txt, but there's no such [GeneratedRegex] member any more: take its line off");
            else if (tested.Contains(name))
                faults.Add($"  {name}\n    has its table now: take its line off StillToWrite.txt");
        }

        Assert.True(faults.Count == 0,
            $"Each regular expression has a table of cases (tests/Gitberth.Tests/Patterns, as the README there says), but the ones " +
            $"that came before the tables, on StillToWrite.txt until they change. {faults.Count} to see to, each with the " +
            "fingerprint to pin its cases to:\n" + string.Join("\n", faults));
    }

    [Fact]
    public void Every_table_is_for_a_pattern_as_it_is_now()
    {
        var patterns = PatternCatalog.All.ToDictionary(p => p.Name);
        var faults = new List<string>();
        foreach (var group in PatternCatalog.Cases.GroupBy(c => c.Name))
        {
            var name = group.Key;
            if (group.Count() > 1)
                faults.Add($"{name}: {group.Count()} PatternCase entries; one per pattern");
            if (!patterns.TryGetValue(name, out var pattern))
            {
                faults.Add($"{name}: no such [GeneratedRegex] member (renamed or removed?): move or delete its cases");
                continue;
            }
            var c = group.First();
            if (c.Pin != pattern.Fingerprint)
                faults.Add($"{name}: its pattern isn't the one the cases were written for (now {PatternCheck.Show(pattern.Attribute.Pattern)}" +
                    $"{(pattern.Attribute.Options == RegexOptions.None ? "" : $", {pattern.Attribute.Options}")}): check the cases, then pin them to {pattern.Fingerprint}");
            if (!pattern.IsStatic)
                faults.Add($"{name}: not static, so the cases can't reach it on their own");
            if (!c.Checks.Any(k => k.Kind is PatternCheckKind.Matches || k.Kind is PatternCheckKind.FindsAll && k.Values.Length > 0))
                faults.Add($"{name}: nothing it must match (Matches, or FindsAll with a value)");
            if (!c.Checks.Any(k => k.Kind is PatternCheckKind.Rejects || k.Kind is PatternCheckKind.FindsAll && k.Values.Length == 0))
                faults.Add($"{name}: nothing it must reject (Rejects)");
        }
        Assert.True(faults.Count == 0, string.Join("\n", faults));
    }

    // Fixed patterns built in place on purpose, and why.
    private static readonly HashSet<(string File, string Argument)> BuiltInPlace =
    [
        ("Deploy/BuildFilters.cs", "\"(?!)\""), // matches nothing, on purpose: the pattern of a filter that was refused
    ];

    [Fact]
    public void Fixed_patterns_are_generated()
    {
        var sites = InlinePatterns.In(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth")).ToList();
        // Gitberth builds some at run time (from globs, rules, a search): finding none at all means the scan is broken.
        Assert.NotEmpty(sites);
        var wrong = sites.Where(s => s.Fixed && !BuiltInPlace.Contains((s.File, s.Argument))).ToList();
        Assert.True(wrong.Count == 0,
            $"{wrong.Count} fixed pattern(s) built in place: make each a [GeneratedRegex] member, so it gets cases and coverage of " +
            "its own (tests/Gitberth.Tests/Patterns/README.md):\n" +
            string.Join("\n", wrong.Select(s => $"  src/Gitberth/{s.File}:{s.Line}  {s.Argument}")));
    }

    [Theory]
    [InlineData(@"Regex.Match(text, @""^a+$"")", true)]
    [InlineData(@"Regex.IsMatch(x, ""a"", RegexOptions.IgnoreCase)", true)]
    [InlineData(@"System.Text.RegularExpressions.Regex.Replace(kind, ""(?<=[a-z])(?=[A-Z])"", "" "")", true)]
    [InlineData(@"new Regex(""(?!)"")", true)]
    [InlineData(@"private static readonly Regex Tag = new(@""<svg\b[^>]*>"", RegexOptions.Compiled);", true)]
    [InlineData(@"Regex.Match(s, $@""^{name}[ \t]*="")", true)]
    [InlineData(@"Regex.Match(f(a, b), ""x,y"")", true)]
    [InlineData(@"Regex.Match(s, ""it's \"""" + x)", false)]
    [InlineData(@"Regex.IsMatch("""", ""^(?:"" + pattern + "")$"")", false)]
    [InlineData(@"new Regex(sb.ToString(), RegexOptions.None)", false)]
    [InlineData(@"Regex.Match(text, $@""\b{Regex.Escape(name)}\s*="")", false)]
    [InlineData(@"new Regex(""^"" + Regex.Escape(glob) + ""$"")", false)]
    public void The_scan_tells_a_fixed_pattern_from_one_made_at_run_time(string code, bool isFixed)
    {
        var site = Assert.Single(InlinePatterns.Find(code, "x.cs"));
        Assert.Equal(isFixed, site.Fixed);
    }

    [Theory]
    [MemberData(nameof(Tested))]
    public void Each_regular_expression_does_what_its_cases_say(string pattern)
    {
        var known = PatternCatalog.All.FirstOrDefault(p => p.Name == pattern);
        Assert.True(known is not null, $"{pattern} isn't a [GeneratedRegex] member (Every_table_is_for_a_pattern_as_it_is_now says more)");
        var regex = known.Regex;
        var faults = new List<string>();
        foreach (var check in PatternCatalog.Cases.Where(c => c.Name == pattern).SelectMany(c => c.Checks))
        {
            // A case that runs for seconds is a pattern that backtracks without end on that text: a fault of its own.
            var run = Task.Run(() => check.Fault(regex));
            if (!run.Wait(Slow))
                faults.Add($"took over {Slow.TotalSeconds:0} s on {PatternCheck.Show(check.Text)}: it backtracks without end");
            else if (run.Result is { } fault)
                faults.Add(fault);
        }
        Assert.True(faults.Count == 0, $"{pattern} ({PatternCheck.Show(regex.ToString())}):\n  " + string.Join("\n  ", faults));
    }
}
