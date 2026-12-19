using Gitberth.MoveIn;
using MudBlazor;

namespace Gitberth.Components.MoveIn;

/// <summary>
/// The hosts Move in brings apps over from, as New app's buttons and Move in's own cards show them: the name, the mark,
/// the line on the card, the tip, and the word in the address (apps/move-in?host=vercel opens Move in on that host's
/// token). One list, so both pages always say the same.
/// </summary>
public static class MoveHosts
{
    /// <param name="Kind">The host.</param>
    /// <param name="Key">The word in Move in's address (?host=).</param>
    /// <param name="Name">The name on its card.</param>
    /// <param name="Card">The line under the name: what comes over.</param>
    /// <param name="Tip">Its tip's key (Help/Tips/movein.yaml).</param>
    /// <param name="Mark">Its logo: one path in a 24 x 24 box, or null.</param>
    /// <param name="Icon">An icon instead of a logo (MudBlazor's), or null: the name's first letter then.</param>
    public sealed record Host(HostKind Kind, string Key, string Name, string Card, string Tip, string? Mark, string? Icon = null);

    // The logos are Simple Icons' (simple-icons@16.30.0, CC0 1.0), as LogoCatalog's are: trademarks of their owners, shown
    // to identify the host. Heroku isn't in Simple Icons, so its card shows its first letter.
    public static IReadOnlyList<Host> All { get; } =
    [
        new(HostKind.Vercel, "vercel", "Vercel", "Projects with their Git repo, environments, domains and Postgres.", Tip: "movein.host.vercel",
            "m12 1.608 12 20.784H0Z"),
        new(HostKind.Netlify, "netlify", "Netlify", "Sites with their build settings, netlify.toml, variables and domains.", Tip: "movein.host.netlify",
            "M6.49 19.04h-.23L5.13 17.9v-.23l1.73-1.71h1.2l.15.15v1.2L6.5 19.04ZM5.13 6.31V6.1l1.13-1.13h.23L8.2 6.68v1.2l-.15.15h-1.2L5.13 6.31Zm9.96 9.09h-1.65l-.14-.13v-3.83c0-.68-.27-1.2-1.1-1.23-.42 0-.9 0-1.43.02l-.07.08v4.96l-.14.14H8.9l-.13-.14V8.73l.13-.14h3.7a2.6 2.6 0 0 1 2.61 2.6v4.08l-.13.14Zm-8.37-2.44H.14L0 12.82v-1.64l.14-.14h6.58l.14.14v1.64l-.14.14Zm17.14 0h-6.58l-.14-.14v-1.64l.14-.14h6.58l.14.14v1.64l-.14.14ZM11.05 6.55V1.64l.14-.14h1.65l.14.14v4.9l-.14.14h-1.65l-.14-.13Zm0 15.81v-4.9l.14-.14h1.65l.14.13v4.91l-.14.14h-1.65l-.14-.14Z"),
        new(HostKind.Heroku, "heroku", "Heroku", "Apps with their processes, config vars, release phase and Postgres.", Tip: "movein.host.heroku", null),
        new(HostKind.Render, "render", "Render", "Web services, workers, cron jobs, static sites, env groups and Postgres.", Tip: "movein.host.render",
            "M18.263.007c-3.121-.147-5.744 2.109-6.192 5.082-.018.138-.045.272-.067.405-.696 3.703-3.936 6.507-7.827 6.507-1.388 0-2.691-.356-3.825-.979a.2024.2024 0 0 0-.302.178V24H12v-8.999c0-1.656 1.338-3 2.987-3h2.988c3.382 0 6.103-2.817 5.97-6.244-.12-3.084-2.61-5.603-5.682-5.75"),
        new(HostKind.Railway, "railway", "Railway", "A project's services, shared variables, cron schedules and Postgres.", Tip: "movein.host.railway",
            "M.113 10.27A13.026 13.026 0 000 11.48h18.23c-.064-.125-.15-.237-.235-.347-3.117-4.027-4.793-3.677-7.19-3.78-.8-.034-1.34-.048-4.524-.048-1.704 0-3.555.005-5.358.01-.234.63-.459 1.24-.567 1.737h9.342v1.216H.113v.002zm18.26 2.426H.009c.02.326.05.645.094.961h16.955c.754 0 1.179-.429 1.315-.96zm-17.318 4.28s2.81 6.902 10.93 7.024c4.855 0 9.027-2.883 10.92-7.024H1.056zM11.988 0C7.5 0 3.593 2.466 1.531 6.108l4.75-.005v-.002c3.71 0 3.849.016 4.573.047l.448.016c1.563.052 3.485.22 4.996 1.364.82.621 2.007 1.99 2.712 2.965.654.902.842 1.94.396 2.934-.408.914-1.289 1.458-2.353 1.458H.391s.099.42.249.886h22.748A12.026 12.026 0 0024 12.005C24 5.377 18.621 0 11.988 0z"),
        new(HostKind.Fly, "fly", "Fly.io", "Apps with their fly.toml, processes, certificates and secrets.", Tip: "movein.host.fly",
            "M11.987 0c-2.45-.01-5.002.925-6.541 2.897-1.17 1.502-1.664 3.474-1.49 5.356.29 2.112 1.476 3.96 2.676 5.672a41.5 41.5 0 0 0 4.216 4.831c-1.063.832-1.943 2.286-1.357 3.644.821 2.32 4.665 2.05 5.122-.372.39-1.288-.694-2.533-1.428-3.309 2.388-2.431 4.706-5.036 6.17-8.145.595-1.32.902-2.802.614-4.24-.28-2.341-1.823-4.473-3.967-5.46C14.76.266 13.364.016 11.987 0m-.236 1.577v15.534C9.881 13.483 7.724 9.266 8.73 5.069c.35-1.539 1.253-3.309 3.02-3.492m1.996.04c1.534.357 3.031 1.096 3.906 2.48 1.3 1.93 1.318 4.55.1 6.521-1.268 2.395-3.06 4.463-4.916 6.415 1.472-2.974 3.074-6.106 3.182-9.5-.043-2.08-.438-4.612-2.272-5.916M11.97 20.103c.848.342 1.597 1.983.153 2.173-.664.15-1.367-.599-.995-1.222.213-.355.488-.73.842-.95"),
        new(HostKind.Repo, "repo", "A repository", "Any repo, no token: its render.yaml, fly.toml, Procfile and app.json, netlify.toml or vercel.json.", Tip: "movein.host.repo",
            null, Icons.Material.Outlined.DataObject),
    ];

    /// <summary>The six hosts with a token, New app's buttons: every one but A repository.</summary>
    public static IEnumerable<Host> WithToken => All.Where(h => h.Kind != HostKind.Repo);

    /// <summary>The host's entry.</summary>
    public static Host Of(HostKind kind) => All.First(h => h.Kind == kind);

    /// <summary>The host an address names (?host=vercel), or null for none or a word that isn't one.</summary>
    public static Host? Find(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : All.FirstOrDefault(h => string.Equals(h.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Move in, opened on the host's token (or on A repository's address box).</summary>
    public static string Address(Host host) => $"apps/move-in?host={host.Key}";
}
