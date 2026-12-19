namespace Gitberth.Databases;

/// <summary>
/// Sweeps the uploaded dumps no import came for (<see cref="DatabaseService.SweepDumps"/>: a closed tab, a dropped
/// connection), at startup and then every <see cref="Every"/>, so a whole database never waits in the data folder for the
/// next upload to sweep it.
/// </summary>
public sealed class DumpSweeper(DatabaseService databases, ILogger<DumpSweeper> logger) : BackgroundService
{
    /// <summary>How often it sweeps after the first (shorter in tests).</summary>
    internal TimeSpan Every { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                databases.SweepDumps();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Couldn't sweep the uploaded dumps");
            }
            try
            {
                await Task.Delay(Every, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
