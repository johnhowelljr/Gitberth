using System.Globalization;
using System.Text.RegularExpressions;
using Bunit;
using Gitberth.Components;
using Gitberth.Components.Shared;
using Gitberth.Services;

namespace Gitberth.Tests;

/// <summary>
/// The themes (Settings › Appearance). Their CSS: every theme in Components/Themes.cs has its block, a light theme gives
/// every colour (none is left at Dark's), an "-rgb" token is the same colour as its hex one, and the text reads on its
/// surfaces. The setting (ThemeService) and the picker (AppearanceSection) as someone uses them.
/// </summary>
public sealed partial class ThemeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // ---- The CSS ----

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Gitberth"))) return dir.FullName;
        throw new InvalidOperationException("The repo's src folder wasn't found above the test's folder.");
    }

    private static string Css(string path) => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gitberth", "wwwroot", path));

    // The rules of a stylesheet that give tokens: (selector, tokens), comments taken out.
    private static List<(string Selector, Dictionary<string, string> Tokens)> TokenRules(string css)
    {
        css = Comment().Replace(css, "");
        var rules = new List<(string, Dictionary<string, string>)>();
        foreach (Match rule in Rule().Matches(css))
        {
            var tokens = new Dictionary<string, string>();
            foreach (Match d in Declaration().Matches(rule.Groups["body"].Value)) tokens[d.Groups["name"].Value] = d.Groups["value"].Value.Trim();
            if (tokens.Count > 0) rules.Add((Regex.Replace(rule.Groups["sel"].Value, @"\s+", " ").Trim(), tokens));
        }
        return rules;
    }

    // Dark's tokens: app.css's first block (the default, and where every dark theme starts).
    private static Dictionary<string, string> DarkTokens() => TokenRules(Css("app.css"))[0].Tokens;

    // A colour token is one with a colour of its own: not a terminal's (dark in every theme), not made of other tokens.
    private static bool IsColour(string name, string value) =>
        !name.StartsWith("--gb-term-", StringComparison.Ordinal) && name != "--gb-code-bg" && !value.Contains("var(", StringComparison.Ordinal)
        && (value.StartsWith('#') || value.StartsWith("rgb", StringComparison.Ordinal) || value.Contains("gradient", StringComparison.Ordinal)
            || RgbTriple().IsMatch(value) || name.StartsWith("--gb-e", StringComparison.Ordinal) && value.Contains("rgba", StringComparison.Ordinal)
            || name is "--gb-shade-k" or "--gb-scrim-k");

    // A theme's tokens as its page gets them: Dark's, then (a light theme) the light ones' shared block, then its own.
    private static Dictionary<string, string> Effective(ThemeInfo theme, out HashSet<string> given)
    {
        var tokens = new Dictionary<string, string>(DarkTokens());
        given = [];
        foreach (var (selector, rule) in TokenRules(Css("css/themes.css")))
        {
            if (!Applies(selector, theme.Id)) continue;
            foreach (var (name, value) in rule) { tokens[name] = value; given.Add(name); }
        }
        return tokens;
    }

    // A rule is a theme's when its selector is the theme's own ([data-theme="dim"]), or the light themes' shared block
    // (:is([data-theme="light"], [data-theme="uplink-light"]) with nothing after it).
    private static bool Applies(string selector, string id)
    {
        var own = $"[data-theme=\"{id}\"]";
        return selector == own || selector.StartsWith(":is(", StringComparison.Ordinal) && selector.Contains(own, StringComparison.Ordinal)
            && selector.IndexOf(')') == selector.Length - 1;
    }

    public static TheoryData<string> ThemeIds() => [.. Themes.All.Select(t => t.Id)];

    [Fact]
    public void Every_theme_has_its_block_and_each_dark_one_starts_from_dark()
    {
        var app = Comment().Replace(Css("app.css"), "");
        var first = app[..app.IndexOf('{')];
        var themes = Css("css/themes.css");
        foreach (var theme in Themes.All)
        {
            if (!theme.Light) Assert.Contains($"[data-theme=\"{theme.Id}\"]", first);
            if (theme == Themes.Dark) continue;
            Assert.Matches($@"(^|\n)\[data-theme=""{Regex.Escape(theme.Id)}""\] \{{", themes);
        }
        // A light theme's terminals, logs and code are dark: they get Dark's tokens there.
        foreach (var theme in Themes.All.Where(t => t.Light)) Assert.Contains($"[data-theme=\"{theme.Id}\"]", first[first.IndexOf(":is(", StringComparison.Ordinal)..]);
        Assert.Equal(Themes.All.Count, Themes.All.Select(t => t.Id).Distinct().Count());
    }

    [Theory, MemberData(nameof(ThemeIds))]
    public void A_light_theme_gives_every_colour_and_none_is_left_at_darks(string id)
    {
        var theme = Themes.Find(id)!;
        if (!theme.Light) return;
        Effective(theme, out var given);
        var missing = DarkTokens().Where(t => IsColour(t.Key, t.Value) && !given.Contains(t.Key)).Select(t => t.Key).ToList();
        Assert.True(missing.Count == 0, $"{id} leaves these at Dark's: {string.Join(", ", missing)}");
    }

    [Theory, MemberData(nameof(ThemeIds))]
    public void Every_rgb_token_is_the_same_colour_as_its_hex_one(string id)
    {
        var tokens = Effective(Themes.Find(id)!, out _);
        foreach (var (name, value) in tokens.Where(t => t.Key.EndsWith("-rgb", StringComparison.Ordinal)))
        {
            var colour = name[..^4];
            if (!tokens.TryGetValue(colour, out var hex)) continue;   // ink, shade, scrim: a colour only as r, g, b
            Assert.True(Rgb(hex) == Rgb(value), $"{id}: {name} is {value}, but {colour} is {hex}");
        }
    }

    [Theory, MemberData(nameof(ThemeIds))]
    public void Its_text_reads_on_its_surfaces(string id)
    {
        var t = Effective(Themes.Find(id)!, out _);
        var problems = new List<string>();
        void Check(string text, string on, double least)
        {
            var ratio = Contrast(Rgb(t[text]), Rgb(t[on]));
            if (ratio < least) problems.Add($"{text} on {on}: {ratio:0.00} (at least {least})");
        }
        foreach (var surface in new[] { "--gb-canvas", "--gb-surface-1", "--gb-surface-2", "--gb-surface-3" })
        {
            Check("--gb-text-1", surface, 7);
            Check("--gb-text-2", surface, 4.5);
        }
        Check("--gb-text-3", "--gb-surface-1", 4.5);
        Check("--gb-text-3", "--gb-canvas", 4.4);
        Check("--gb-accent-text", "--gb-surface-1", 4.5);
        Check("--gb-text-code", "--gb-surface-1", 7);
        // Words on a status's own tint (rgba(status, .1) over a card), and white on the primary button's darker end.
        foreach (var status in new[] { "good", "warn", "serious", "critical", "info" })
        {
            var tint = Over(Rgb(t[$"--gb-{status}"]), .1, Rgb(t["--gb-surface-1"]));
            var ratio = Contrast(Rgb(t[$"--gb-{status}-text"]), tint);
            if (ratio < 4.5) problems.Add($"--gb-{status}-text on its tint: {ratio:0.00}");
        }
        var button = Contrast((255, 255, 255), Rgb(t["--gb-btn-bottom"]));
        if (button < 4.5) problems.Add($"white on --gb-btn-bottom: {button:0.00}");
        Assert.True(problems.Count == 0, $"{id}: " + string.Join("; ", problems));
    }

    private static (int R, int G, int B) Rgb(string value)
    {
        value = value.Trim();
        if (value.StartsWith('#'))
        {
            var hex = value[1..];
            if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
            return (Convert.ToInt32(hex[..2], 16), Convert.ToInt32(hex[2..4], 16), Convert.ToInt32(hex[4..6], 16));
        }
        var parts = value.Split(',').Select(p => int.Parse(p.Trim(), CultureInfo.InvariantCulture)).ToArray();
        return (parts[0], parts[1], parts[2]);
    }

    private static (int, int, int) Over((int R, int G, int B) top, double alpha, (int R, int G, int B) under) =>
        ((int)Math.Round(top.R * alpha + under.R * (1 - alpha)), (int)Math.Round(top.G * alpha + under.G * (1 - alpha)), (int)Math.Round(top.B * alpha + under.B * (1 - alpha)));

    private static double Contrast((int R, int G, int B) a, (int R, int G, int B) b)
    {
        static double Channel(int c) { var s = c / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        static double Luminance((int R, int G, int B) c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}")]
    private static partial Regex Rule();

    [GeneratedRegex(@"(?<name>--gb-[a-z0-9-]+)\s*:\s*(?<value>[^;]+);")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"^\d{1,3}, \d{1,3}, \d{1,3}$")]
    private static partial Regex RgbTriple();

    // ---- The setting ----

    [Fact]
    public async Task Unset_it_is_dark_and_a_choice_is_kept_in_the_audit_log_and_a_wrong_one_refused()
    {
        await using var page = new PageRig();
        var themes = new ThemeService(page.Rig.Settings, page.Audit);
        Assert.Equal(ThemeChoice.Default, await themes.GetAsync());
        Assert.Equal("dark", (await themes.GetAsync()).First.Id);

        Assert.Null(await themes.SetAsync(new ThemeChoice("uplink-light", "light", "dark")));
        Assert.Equal("uplink-light", (await themes.GetAsync()).Theme);
        Assert.Equal("uplink-light", await page.Rig.Settings.GetAsync(SettingKeys.UiTheme));
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.UiThemeDay));   // the defaults aren't written
        var entry = Assert.Single(page.Audit.Entries, e => e.Action == "ui.theme");
        Assert.Equal("Set the theme: Uplink light", entry.Summary);

        Assert.Null(await themes.SetAsync(new ThemeChoice(Themes.Auto, "light", "graphite")));
        var auto = await themes.GetAsync();
        Assert.True(auto.FollowsDevice);
        Assert.Equal("graphite", auto.First.Id);   // drawn in the night one until the page knows the device's setting
        Assert.Equal("Match my device: Light by day, Graphite by night", auto.Words);

        Assert.Equal("There's no theme \"pink\".", await themes.SetAsync(new ThemeChoice("pink", "light", "dark")));
        Assert.Equal("By day takes a light theme, not \"dim\".", await themes.SetAsync(new ThemeChoice(Themes.Auto, "dim", "dark")));
        Assert.Equal("By night takes a dark theme, not \"light\".", await themes.SetAsync(new ThemeChoice(Themes.Auto, "light", "light")));
        Assert.Equal("graphite", (await themes.GetAsync()).Night);

        // A setting that's no longer a theme (an older Gitberth's, or edited by hand) reads as the default.
        await page.Rig.Settings.SetAsync(SettingKeys.UiTheme, "solarized");
        await page.Rig.Settings.SetAsync(SettingKeys.UiThemeNight, "light");
        Assert.Equal(new ThemeChoice("dark", "light", "dark"), await themes.GetAsync());
    }

    // ---- The picker ----

    [Fact]
    public void Every_theme_is_a_card_drawn_in_itself_and_a_pick_is_saved_and_shown_at_once()
    {
        using var page = new PageRig();
        var cut = page.Show<AppearanceSection>();
        cut.WaitForAssertion(() => Assert.Equal(Themes.All.Count, cut.FindAll(".gb-theme").Count), Wait);
        foreach (var theme in Themes.All)
        {
            var card = cut.Find($".gb-theme[data-theme-id='{theme.Id}']");
            Assert.Equal(theme.Id, card.QuerySelector(".gb-theme-preview")!.GetAttribute("data-theme"));
            Assert.Contains(theme.Name, card.TextContent);
            Assert.Equal(theme == Themes.Dark ? "true" : "false", card.GetAttribute("aria-pressed"));
        }

        cut.Find(".gb-theme[data-theme-id='light']").Click();
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find(".gb-theme[data-theme-id='light']").GetAttribute("aria-pressed")), Wait);
        Assert.Equal("false", cut.Find(".gb-theme[data-theme-id='dark']").GetAttribute("aria-pressed"));
        Assert.Equal("light", page.Rig.Settings.GetAsync(SettingKeys.UiTheme).GetAwaiter().GetResult());
        var shown = Assert.Single(page.JSInterop.Invocations, i => i.Identifier == "gitberth.setTheme");
        Assert.Equal(new[] { "light", "light", "dark" }, shown.Arguments.Select(a => a?.ToString()));
    }

    [Fact]
    public void Match_my_device_offers_the_light_themes_by_day_and_the_dark_ones_by_night()
    {
        using var page = new PageRig();
        var cut = page.Show<AppearanceSection>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-seg-btn")), Wait);
        cut.FindAll(".gb-seg-btn").Single(b => b.TextContent.Contains("Match my device")).Click();
        cut.WaitForAssertion(() => Assert.Contains("By night", cut.Markup), Wait);
        var groups = cut.FindAll(".gb-themes");
        Assert.Equal(2, groups.Count);
        Assert.Equal(Themes.All.Where(t => t.Light).Select(t => t.Id), groups[0].QuerySelectorAll(".gb-theme").Select(c => c.GetAttribute("data-theme-id")));
        Assert.Equal(Themes.All.Where(t => !t.Light).Select(t => t.Id), groups[1].QuerySelectorAll(".gb-theme").Select(c => c.GetAttribute("data-theme-id")));
        Assert.Equal(Themes.Auto, page.Rig.Settings.GetAsync(SettingKeys.UiTheme).GetAwaiter().GetResult());

        groups[1].QuerySelectorAll(".gb-theme").Single(c => c.GetAttribute("data-theme-id") == "uplink-dark").Click();
        cut.WaitForAssertion(() => Assert.Equal("uplink-dark", page.Rig.Settings.GetAsync(SettingKeys.UiThemeNight).GetAwaiter().GetResult()), Wait);
        var last = page.JSInterop.Invocations.Last(i => i.Identifier == "gitberth.setTheme");
        Assert.Equal(new[] { "auto", "light", "uplink-dark" }, last.Arguments.Select(a => a?.ToString()));
    }
}
