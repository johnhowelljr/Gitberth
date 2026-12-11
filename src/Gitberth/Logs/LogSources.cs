using Gitberth.Apps;
using Gitberth.Data;

namespace Gitberth.Logs;

/// <summary>
/// Whose output a container's lines are (<see cref="LogSource"/>): the app Gitberth made it for (gitberth.app), so an
/// app's history goes on through its deploys, restarts and recreates (a deploy's temporary container included), or the
/// container itself, by name. A container Gitberth made on a server for one of its apps names its app by its slug
/// (gitberth.slug: there gitberth.app is the app's number, beside the install's ID), so its lines go on under the same app
/// whichever of its containers there wrote them. Pure.
/// </summary>
public static class LogSources
{
    public const string AppLabel = "gitberth.app";

    /// <summary>The source of a container's lines, from its name and labels.</summary>
    public static LogSource For(string container, IReadOnlyDictionary<string, string> labels)
    {
        if (labels.ContainsKey(Engines.ServerNames.InstallLabel))
            return labels.TryGetValue(Engines.ServerNames.SlugLabel, out var app) && app.Length > 0
                ? new LogSource("app:" + app, app, container)
                : new LogSource("ctr:" + container, container, container);
        if (labels.TryGetValue(AppLabel, out var slug) && slug.Length > 0)
        {
            var key = "app:" + slug;
            if (labels.TryGetValue(Databases.DatabaseNames.MemberLabel, out var db) && db.Length > 0) key += "/db:" + db;
            else if (labels.TryGetValue(Compose.ComposeNames.ServiceLabel, out var service) && service.Length > 0) key += "/" + service;
            return new LogSource(key, slug, container);
        }
        return new LogSource("ctr:" + container, container, container);
    }

    /// <summary>
    /// The keys an app's lines are kept under, for its Logs tab and a destination that covers it: its slug's, when
    /// Gitberth made its container (with the Compose service's name for one of a Compose app's), and its container's
    /// name's, for a container Gitberth adopted (or one that lost its labels).
    /// </summary>
    /// <param name="container">The container whose log is asked for: the app's, or one of a Compose app's services'.</param>
    /// <param name="labels">That container's labels, when it exists.</param>
    public static IReadOnlyList<string> KeysFor(AppDefinition? row, string container, IReadOnlyDictionary<string, string>? labels, string? service = null)
    {
        var keys = new List<string>();
        if (labels is not null && For(container, labels) is { Key: var own } && own.StartsWith("app:", StringComparison.Ordinal)) keys.Add(own);
        if (row is not null && row.Source != AppSource.Existing)
        {
            var key = "app:" + row.Slug + (row.IsCompose && !string.IsNullOrEmpty(service) ? "/" + service : "");
            if (!keys.Contains(key)) keys.Add(key);
        }
        keys.Add("ctr:" + container);
        return keys;
    }

    /// <summary>
    /// Whether a destination that covers <paramref name="chosen"/> (an app's keys) takes a line of <paramref name="key"/>:
    /// the same key, or one of the app's own containers (its Compose services, its database).
    /// </summary>
    public static bool Covers(IEnumerable<string> chosen, string key) =>
        chosen.Any(c => key == c || key.StartsWith(c + "/", StringComparison.Ordinal));
}
