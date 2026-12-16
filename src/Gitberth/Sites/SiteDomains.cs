using System.Text.Json;

namespace Gitberth.Sites;

/// <summary>
/// The domains the sites live under, as Settings keeps them: sites.domains, a JSON array with the default for new sites
/// first, and sites.domain, the default alone, which is what a Gitberth before 1.17 reads (so going back to one keeps the
/// sites under their default domain).
/// </summary>
public static class SiteDomains
{
    /// <summary>The list from the two settings: the array, with the single one first when it's set (an older Gitberth may have changed it).</summary>
    public static IReadOnlyList<string> Parse(string? list, string? single)
    {
        var domains = new List<string>();
        if (list is { Length: > 0 })
        {
            try
            {
                foreach (var d in JsonSerializer.Deserialize<List<string>>(list) ?? [])
                    if (d is { Length: > 0 } && d.Trim().ToLowerInvariant() is var clean && !domains.Contains(clean)) domains.Add(clean);
            }
            catch (JsonException)
            {
                // A value no Gitberth wrote: the single one alone, below.
            }
        }
        if (single is { Length: > 0 } && single.Trim().ToLowerInvariant() is var first)
        {
            domains.Remove(first);
            domains.Insert(0, first);
        }
        return domains;
    }

    /// <summary>The value sites.domains keeps for the list: null for none.</summary>
    public static string? Serialize(IReadOnlyList<string> domains) => domains.Count == 0 ? null : JsonSerializer.Serialize(domains);

    /// <summary>The domain a site is under: its own while the sites live under it, else the default (null when there's none).</summary>
    public static string? Of(string? siteDomain, IReadOnlyList<string> domains) =>
        siteDomain is not null && domains.Contains(siteDomain) ? siteDomain : domains.Count > 0 ? domains[0] : null;

    /// <summary>"example.net, example.org", for the audit log's changes, or "None".</summary>
    public static string Words(IReadOnlyList<string> domains) => domains.Count == 0 ? "None" : string.Join(", ", domains);
}
