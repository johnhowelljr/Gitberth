using Gitberth.Domains;

namespace Gitberth.Sites;

/// <summary>
/// Keeps the sites in step. Every minute, the sites' visits are read from the edge and the sites of files past their time
/// to live go (<see cref="SiteService.ExpireAsync"/>). Every 10 minutes, and whenever the edge is made (again), when its
/// volume may be new (a restore, a volume someone removed), the edge's copy of the sites' files is checked
/// (<see cref="SiteService.KeepAsync"/>). Both start a little after Gitberth does.
/// </summary>
public sealed class SiteKeeper(SiteService sites, EdgeService edge, ILogger<SiteKeeper> logger) : BackgroundService
{
    /// <summary>How long after Gitberth starts the first check waits: the first domain sync makes the edge.</summary>
    internal static readonly TimeSpan FirstAfter = TimeSpan.FromSeconds(20);

    /// <summary>How often the edge's copy is checked.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    /// <summary>How often the visits are read and the sites' time to live is applied.</summary>
    internal static readonly TimeSpan ExpireEvery = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        edge.Made += sites.RequestKeep;
        try
        {
            await Task.Delay(FirstAfter, stoppingToken);
            var kept = DateTime.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await sites.ExpireAsync(ct: stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    logger.LogWarning(ex, "Reading the sites' visits or applying their time to live failed");
                }
                if (DateTime.UtcNow - kept >= Every)
                {
                    kept = DateTime.UtcNow;
                    try
                    {
                        await sites.KeepAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        logger.LogWarning(ex, "Checking the sites' files in Gitberth's edge failed");
                    }
                }
                await Task.Delay(ExpireEvery, stoppingToken);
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
