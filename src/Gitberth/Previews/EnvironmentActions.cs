using Gitberth.Sites;

namespace Gitberth.Previews;

/// <summary>
/// What the Environments tab and the API do to an app's environments, beyond <see cref="PreviewService"/>: adding one gives
/// it its site name too (an address under the sites' domain, when sites have one).
/// </summary>
/// <param name="sites">The sites, for an environment's site name; without them (in tests) it gets none.</param>
public sealed class EnvironmentActions(PreviewService previews, ILogger<EnvironmentActions> logger, SiteService? sites = null)
{
    /// <summary>
    /// Adds the environment (<see cref="PreviewService.AddEnvironmentAsync"/>), then its site name when one is given and the
    /// sites have a domain: a name that can't be taken is said, and the environment stays.
    /// </summary>
    /// <param name="siteName">The name under the sites' domain (inkwell-staging); null or empty for none.</param>
    public async Task<EnvironmentAdded> AddAsync(int parentId, EnvironmentRequest request, string? siteName = null, CancellationToken ct = default)
    {
        var added = await previews.AddEnvironmentAsync(parentId, request, ct);
        if (added.AppId is not int id || string.IsNullOrWhiteSpace(siteName) || sites is null) return added;
        try
        {
            if (await sites.DomainAsync(ct) is null) return added;
            if (await sites.SetAppNameAsync(id, siteName.Trim(), ct: ct) is { } problem)
                return added with { Warning = $"Added, without the site name {siteName.Trim()}: {problem}" };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't give the new environment {Environment} its site name", id);
            return added with { Warning = $"Added, without the site name {siteName.Trim()}: {ex.Message}" };
        }
        return added;
    }
}
