using Gitberth.Domains;

namespace Gitberth.Sites;

/// <summary>
/// Keeps the edge's copy of the sites' files in step with Gitberth's (<see cref="SiteService.KeepAsync"/>): once a little
/// after Gitberth starts, every 10 minutes after that, and whenever the edge is made (again), when its volume may be new
/// (a restore, a volume someone removed).
/// </summary>
public sealed class SiteKeeper(SiteService sites, EdgeService edge, ILogger<SiteKeeper> logger) : BackgroundService
{
    /// <summary>How long after Gitberth starts the first check waits: the first domain sync makes the edge.</summary>
    internal static readonly TimeSpan FirstAfter = TimeSpan.FromSeconds(20);

    /// <summary>How often the edge's copy is checked.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        edge.Made += sites.RequestKeep;
        try
        {
            await Task.Delay(FirstAfter, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await sites.KeepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    logger.LogWarning(ex, "Checking the sites' files in Gitberth's edge failed");
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            edge.Made -= sites.RequestKeep;
        }
    }
}
