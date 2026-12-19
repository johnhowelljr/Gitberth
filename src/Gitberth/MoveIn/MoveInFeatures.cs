using Gitberth.Audit;
using Gitberth.Services;

namespace Gitberth.MoveIn;

/// <summary>
/// Settings › Features: which hosts Move in offers. The owner (2026-12-17): "a setting to disable all of the different
/// hosting providers you added. Disable them for now, they won't even be visible under add app unless they are turned on."
/// Every host (A repository too) is off until it's turned on: an off host's button doesn't show on New app, Move in doesn't
/// list it, and a move from it isn't started. Kept as setting <see cref="SettingKeys.MoveInHosts"/> (the hosts that are on,
/// by name, comma-separated); each change is in the audit log.
/// </summary>
public sealed class MoveInFeatures(SettingsService settings, AuditLog? audit = null)
{
    /// <summary>Raised after a host was turned on or off, for open pages.</summary>
    public event Action? Changed;

    /// <summary>The hosts Move in offers now: none until one is turned on.</summary>
    public async Task<IReadOnlySet<HostKind>> OnAsync(CancellationToken ct = default) => Parse(await settings.GetAsync(SettingKeys.MoveInHosts, ct));

    public async Task<bool> IsOnAsync(HostKind host, CancellationToken ct = default) => (await OnAsync(ct)).Contains(host);

    /// <summary>Turns a host on or off; nothing changes (or is recorded) when it already is.</summary>
    public async Task SetAsync(HostKind host, bool on, CancellationToken ct = default)
    {
        var now = (await OnAsync(ct)).ToHashSet();
        if (on ? !now.Add(host) : !now.Remove(host)) return;
        await settings.SetAsync(SettingKeys.MoveInHosts, now.Count == 0 ? null : Text(now), ct);
        var name = NameOf(host);
        audit?.Record(new AuditEntry("settings.features.changed", on ? $"Move in offers {name} now." : $"Move in no longer offers {name}.")
        {
            Target = "Move in from another host", Changes = [new(name, AuditText.OnOff(!on), AuditText.OnOff(on))],
        });
        Changed?.Invoke();
    }

    /// <summary>A host as Settings › Features names it.</summary>
    public static string NameOf(HostKind host) => host == HostKind.Repo ? "A repository" : MovedFrom.HostName(host);

    // The setting's text: the hosts that are on, by name in lower case (vercel,fly), in a stable order.
    internal static string Text(IEnumerable<HostKind> on) => string.Join(",", on.Order().Select(h => h.ToString().ToLowerInvariant()));

    // Anything that names no host is left out, so a hand-edited setting never turns on something unknown.
    internal static IReadOnlySet<HostKind> Parse(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => Enum.TryParse<HostKind>(k, ignoreCase: true, out var h) && Enum.IsDefined(h) && !int.TryParse(k, out _) ? h : (HostKind?)null)
            .OfType<HostKind>().ToHashSet();
}
