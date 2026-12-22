using Gitberth.Services;

namespace Gitberth.Databases;

/// <summary>
/// The one-time step after the update that escapes database names in MySQL and MariaDB grants (the security review of
/// 2026-12-21): a while after Gitberth starts, every app's and preview's user whose grant names its database as a pattern
/// gets one on the name alone (<see cref="DatabaseService.EscapeMySqlGrantsAsync"/>). A server that isn't running yet is
/// tried again every few minutes; once every server was done, it's marked done (<see cref="SettingKeys.MySqlGrantsEscaped"/>)
/// and never runs again.
/// </summary>
public sealed class MySqlGrantsOnce(Lazy<DatabaseService> databases, SettingsService settings, ILogger<MySqlGrantsOnce> logger) : BackgroundService
{
    /// <summary>How long after the start it runs first (the servers start with Gitberth), and how often again while a server is still to do.</summary>
    internal TimeSpan FirstWait { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan Again { get; init; } = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (await settings.GetAsync(SettingKeys.MySqlGrantsEscaped, stoppingToken) == "1") return;
            await Task.Delay(FirstWait, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (await RunOnceAsync(stoppingToken)) return;
                await Task.Delay(Again, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass: true once every server was done (then it's marked so).</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        int left;
        try
        {
            left = await databases.Value.EscapeMySqlGrantsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Checking the MySQL and MariaDB grants failed; it's tried again in a few minutes");
            return false;
        }
        if (left > 0) return false;
        await settings.SetAsync(SettingKeys.MySqlGrantsEscaped, "1", ct);
        logger.LogInformation("Every app's MySQL and MariaDB grant names its own database alone");
        return true;
    }
}
