namespace Gitberth.Components;

/// <summary>One of Gitberth's themes: its id (the page's &lt;html data-theme&gt;), name, a line on it, and whether it's a light one.</summary>
/// <param name="Canvas">Its page colour, for the browser's bar on phones (&lt;meta name="theme-color"&gt;).</param>
public sealed record ThemeInfo(string Id, string Name, string Description, bool Light, string Canvas);

/// <summary>
/// Gitberth's themes. wwwroot/app.css holds Dark's tokens, the default; wwwroot/css/themes.css gives the same tokens each
/// other theme's values. ThemeTests check every theme there has every colour, and its text's contrast.
/// </summary>
public static class Themes
{
    /// <summary>The setting's value for "Match my device": the day theme while the device is set to light, else the night one.</summary>
    public const string Auto = "auto";

    public static readonly ThemeInfo Dark = new("dark", "Dark", "Gitberth's own: near-black with a blue cast.", false, "#090b10");
    public static readonly ThemeInfo Light = new("light", "Light", "White and soft grays, with Gitberth's blue.", true, "#f5f7fa");

    public static readonly IReadOnlyList<ThemeInfo> All =
    [
        Dark,
        new("dim", "Dim", "A softer dark: slate grays that are easier on the eyes for long sessions.", false, "#181c24"),
        new("graphite", "Graphite", "Plain grays with no tint, and an indigo accent.", false, "#0e0e10"),
        new("contrast", "High contrast", "Black and white, strong lines and a yellow focus ring.", false, "#000000"),
        new("uplink-dark", "Uplink dark", "A network console's look: neutral grays and a bright blue.", false, "#121314"),
        Light,
        new("uplink-light", "Uplink light", "The network console's look by day: white, light grays and a bright blue.", true, "#f4f5f6"),
    ];

    public static ThemeInfo? Find(string? id) => All.FirstOrDefault(t => t.Id == id);
}

/// <summary>
/// The theme chosen in Settings › Appearance: one theme (<see cref="Theme"/> is its id), or <see cref="Themes.Auto"/> with
/// <see cref="Day"/>, a light theme, and <see cref="Night"/>, a dark one. Settings ui.theme, ui.theme.day, ui.theme.night.
/// </summary>
public sealed record ThemeChoice(string Theme, string Day, string Night)
{
    public static readonly ThemeChoice Default = new(Themes.Dark.Id, Themes.Light.Id, Themes.Dark.Id);

    public bool FollowsDevice => Theme == Themes.Auto;

    /// <summary>The theme a page is drawn in before it knows the device's setting: the night one when it follows the device.</summary>
    public ThemeInfo First => Themes.Find(FollowsDevice ? Night : Theme) ?? Themes.Dark;

    /// <summary>Why this can't be the choice, or null: an unknown theme, a dark one by day or a light one by night.</summary>
    public string? Problem =>
        Theme != Themes.Auto && Themes.Find(Theme) is null ? $"There's no theme \"{Theme}\"."
        : Themes.Find(Day) is not { Light: true } ? $"By day takes a light theme, not \"{Day}\"."
        : Themes.Find(Night) is not { Light: false } ? $"By night takes a dark theme, not \"{Night}\"."
        : null;

    /// <summary>In words, for the audit log: "Light", or "Match my device: Light by day, Dark by night".</summary>
    public string Words => FollowsDevice
        ? $"Match my device: {Themes.Find(Day)?.Name ?? Day} by day, {Themes.Find(Night)?.Name ?? Night} by night"
        : Themes.Find(Theme)?.Name ?? Theme;
}
