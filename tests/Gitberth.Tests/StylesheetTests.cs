using System.Text.RegularExpressions;

namespace Gitberth.Tests;

/// <summary>
/// Styles go with the components they were for: the page header, the form section and the watch badge (deleted as unused)
/// left no rule behind for a class nothing names any more, while a class one of them shared with components still here
/// keeps its style.
/// </summary>
public sealed partial class StylesheetTests
{
    // The classes PageHeader, Section and WatchBadge drew (and Section's family on the old settings page).
    private static readonly string[] Theirs =
    [
        "gb-page-header", "gb-page-header-text", "gb-page-header-actions", "gb-breadcrumb", "gb-page-title", "gb-h1", "gb-page-subtitle",
        "gb-sections", "gb-section", "gb-section-head", "gb-section-body", "gb-sections-foot",
        "gb-watch", "gb-watch--on", "gb-watch--error", "gb-watch--off", "gb-linkbtn",
    ];

    // Gitberth's own files, without what a build makes and the vendored scripts.
    private static IEnumerable<string> Files(params string[] patterns) =>
        patterns.SelectMany(p => Directory.EnumerateFiles(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth"), p, SearchOption.AllDirectories))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj" or "lib"));

    [Fact]
    public void The_deleted_components_left_no_style_for_a_class_nothing_names_and_what_they_shared_keeps_its_own()
    {
        var styled = Files("*.css").SelectMany(f => Selector().Matches(Comment().Replace(File.ReadAllText(f), "")).Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
        var named = Files("*.razor", "*.cs", "*.js").SelectMany(f => Token().Matches(File.ReadAllText(f)).Select(m => m.Value)).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(Theirs.Where(c => styled.Contains(c) && !named.Contains(c)));
        // WatchBadge's Check now button was a gb-linkbtn, as the Files tab's and the ports' buttons are.
        Assert.Contains("gb-linkbtn", named);
        Assert.Contains("gb-linkbtn", styled);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"\.(gb-[A-Za-z0-9_-]+)")]
    private static partial Regex Selector();

    [GeneratedRegex(@"gb-[A-Za-z0-9_-]+")]
    private static partial Regex Token();
}
