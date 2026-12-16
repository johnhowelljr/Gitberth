using Gitberth.Components;

namespace Gitberth.Services;

/// <summary>
/// The theme chosen in Settings › Appearance, kept in Gitberth's settings so every browser and device signed in gets it.
/// App.razor reads it for each page it serves; a setting that's unset or no longer a theme reads as the default (Dark, with
/// Light by day and Dark by night).
/// </summary>
public sealed class ThemeService(SettingsService settings, Audit.AuditLog? audit = null)
{
    public async Task<ThemeChoice> GetAsync(CancellationToken ct = default)
    {
        var fallback = ThemeChoice.Default;
        var theme = await settings.GetAsync(SettingKeys.UiTheme, ct);
        var day = await settings.GetAsync(SettingKeys.UiThemeDay, ct);
        var night = await settings.GetAsync(SettingKeys.UiThemeNight, ct);
        var choice = new ThemeChoice(
            theme == Themes.Auto || Themes.Find(theme) is not null ? theme! : fallback.Theme,
            Themes.Find(day) is { Light: true } ? day! : fallback.Day,
            Themes.Find(night) is { Light: false } ? night! : fallback.Night);
        return choice;
    }

    /// <summary>Saves the choice; returns why it can't be, or null. Each change is in the audit log (ui.theme).</summary>
    public async Task<string?> SetAsync(ThemeChoice choice, CancellationToken ct = default)
    {
        if (choice.Problem is { } problem) return problem;
        var before = await GetAsync(ct);
        if (before == choice) return null;
        var fallback = ThemeChoice.Default;
        await settings.SetAsync(SettingKeys.UiTheme, choice.Theme == fallback.Theme ? null : choice.Theme, ct);
        await settings.SetAsync(SettingKeys.UiThemeDay, choice.Day == fallback.Day ? null : choice.Day, ct);
        await settings.SetAsync(SettingKeys.UiThemeNight, choice.Night == fallback.Night ? null : choice.Night, ct);
        audit?.Record(new Audit.AuditEntry("ui.theme", $"Set the theme: {choice.Words}")
        {
            Changes = [new("Theme", before.Words, choice.Words)],
        });
        return null;
    }
}
