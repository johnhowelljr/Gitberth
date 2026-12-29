using System.Globalization;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Services;

namespace Gitberth.Images;

/// <summary>
/// When automatic updates may run, in Gitberth's own local time (its time zone, set with TZ; UTC when it's unset, as in
/// the compose file), not the host's: 03:00 to 05:00 unless the owner chose otherwise.
/// </summary>
/// <param name="From">The window opens at this time.</param>
/// <param name="To">It closes at this time; before From means it runs past midnight.</param>
public sealed record AutoWindow(TimeOnly From, TimeOnly To)
{
    public static readonly AutoWindow Default = new(new TimeOnly(3, 0), new TimeOnly(5, 0));

    public bool Contains(TimeOnly time) => From <= To ? time >= From && time < To : time >= From || time < To;

    /// <summary>
    /// When the window that's open at <paramref name="now"/> opened, at <paramref name="now"/>'s offset (its DateTime is the
    /// local time it opened at, which names the window); null when it's closed then.
    /// </summary>
    public DateTimeOffset? OpenedAt(DateTimeOffset now)
    {
        var time = TimeOnly.FromDateTime(now.DateTime);
        if (!Contains(time)) return null;
        var since = time.ToTimeSpan() - From.ToTimeSpan();
        return now - (since < TimeSpan.Zero ? since + TimeSpan.FromDays(1) : since);
    }

    /// <summary>"03:00-05:00" as a window; null for anything else.</summary>
    public static AutoWindow? Parse(string? text)
    {
        var parts = text?.Split('-', 2, StringSplitOptions.TrimEntries);
        return parts is { Length: 2 }
               && TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
               && TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
               && from != to
            ? new AutoWindow(from, to)
            : null;
    }

    public override string ToString() => $"{From:HH\\:mm}-{To:HH\\:mm}";
}

/// <summary>
/// Checks followed image references for a newer digest, every 6 hours by default (updates.checkHours), looking every 15
/// minutes from 2 minutes after Gitberth starts (<see cref="UpdateService.CheckDueAsync"/>): one registry request per
/// distinct reference, however many apps follow it, and only for what a registry is known to have (a check found it, or
/// Gitberth pulled it), what the owner checked by hand, or what an app names a sign-in for. A reference no registry is
/// known to have isn't asked about until the owner presses Check for updates; nor are Gitberth's own builds and the samples,
/// nor what only apps set to When I ask follow. What a check found no registry has is left alone (asked again after a week
/// only when an app names a sign-in for it), and a refused sign-in waits 24 hours. There's no other cap: every reference
/// that's due is asked on the same look. So it stays far below Docker Hub's anonymous limit. Inside the automatic-update
/// window (03:00 to 05:00 by default, updates.autoWindow, in Gitberth's own time zone: its TZ, UTC when unset) it updates
/// the apps whose policy is Auto, never a database, Gitberth itself or what Compose, Swarm or Kubernetes look after; an
/// image app on a server is updated by a deploy there, which pulls its tag again and ships it, each waited for, while the
/// window is open; one whose server doesn't answer first waits for the next window. It changes nothing in Docker otherwise.
/// </summary>
/// <param name="actions">Queues the deploys that update Gitberth's image apps on servers (a deploy pulls their tag again); none in older tests.</param>
/// <param name="engines">Asks an app's server whether it answers before its automatic update is queued; none in older tests (not asked).</param>
public sealed class UpdateWatcher(UpdateService updates, SettingsService settings, GitberthOptions options, ILogger<UpdateWatcher> logger,
    TimeProvider? time = null, Backup.RestoreGate? restoreGate = null, AppActions? actions = null, Engines.IEngines? engines = null) : BackgroundService
{
    /// <summary>Hours between checks of a reference (1 to 168); 6 when unset.</summary>
    public const string CheckHoursKey = "updates.checkHours";

    /// <summary>The automatic-update window, "03:00-05:00" (Gitberth's local time); the default when unset.</summary>
    public const string AutoWindowKey = "updates.autoWindow";

    /// <summary>
    /// The update policy a new app from an image gets (AppCreator): Off, Notify or Auto; Notify when unset. A database gets
    /// Notify for Auto, and a digest-pinned image Off.
    /// </summary>
    public const string DefaultPolicyKey = "updates.defaultPolicy";

    /// <summary>
    /// The Base image updates a new Git or uploaded app gets (AppCreator): Off, Notify (Tell me) or Auto (Rebuild); Notify when
    /// unset. Apps from before it came have Tell me.
    /// </summary>
    public const string DefaultBasePolicyKey = "updates.defaultBasePolicy";

    /// <summary>The Base image updates a new built app gets, as saved: Tell me when it's unset or can't be read.</summary>
    public static async Task<UpdatePolicy> DefaultBasePolicyAsync(SettingsService settings, CancellationToken ct = default) =>
        Enum.TryParse<UpdatePolicy>(await settings.GetAsync(DefaultBasePolicyKey, ct), out var policy) && Enum.IsDefined(policy) ? policy : UpdatePolicy.Notify;

    /// <summary>The policy a new app gets, as saved: Tell me when it's unset or can't be read.</summary>
    public static async Task<UpdatePolicy> DefaultPolicyAsync(SettingsService settings, CancellationToken ct = default) =>
        Enum.TryParse<UpdatePolicy>(await settings.GetAsync(DefaultPolicyKey, ct), out var policy) && Enum.IsDefined(policy) ? policy : UpdatePolicy.Notify;

    /// <summary>The time zone the window is in, as Settings names it: Gitberth's own (TZ), "UTC" when it's unset.</summary>
    public static string ZoneName(TimeProvider? time = null)
    {
        var id = (time ?? TimeProvider.System).LocalTimeZone.Id;
        return id is "Etc/UTC" or "Etc/UCT" or "UCT" or "Etc/Universal" or "Universal" or "Etc/Zulu" or "Zulu" || id == TimeZoneInfo.Utc.Id ? "UTC" : id;
    }

    public const int DefaultCheckHours = 6;

    /// <summary>How long after Gitberth starts the first check waits, so a start isn't slowed by registries.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    /// <summary>How often it looks whether a check is due or the window is open; each reference is still asked only every few hours.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Gitberth's own work, through this job: what it changes is recorded so in the audit log.
        using var auditActor = Gitberth.Audit.AuditScope.Begin(Gitberth.Audit.AuditActor.System(Gitberth.Audit.AuditVia.Updates));
        try
        {
            await Task.Delay(StartDelay, _time, stoppingToken);
            while (true)
            {
                try
                {
                    // Not while a restore brings the host back: the images it pulls are the ones the old host ran.
                    if (restoreGate?.Holding != true) await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Checking for image updates failed; trying again in {Minutes} minutes", Tick.TotalMinutes);
                }
                await Task.Delay(Tick, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One look: the checks that are due, then the automatic updates when the window is open.</summary>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var hours = Math.Clamp(await settings.GetIntAsync(CheckHoursKey, DefaultCheckHours, ct), 1, 168);
        var checkedNow = await updates.CheckDueAsync(TimeSpan.FromHours(hours), ct);
        if (checkedNow.Count > 0) logger.LogInformation("Checked {Count} image references for updates", checkedNow.Count);
        // Built apps' base images, on the same schedule (a tag an image app follows too shares its check).
        var basesNow = await updates.CheckBasesDueAsync(TimeSpan.FromHours(hours), ct);
        if (basesNow.Count > 0) logger.LogInformation("Checked {Count} base images for a new build", basesNow.Count);

        var window = AutoWindow.Parse(await settings.GetAsync(AutoWindowKey, ct)) ?? AutoWindow.Default;
        var open = window.Contains(TimeOnly.FromDateTime(_time.GetLocalNow().DateTime));
        // A new build of a base image: told by each app's Base image updates, and rebuilt (Rebuild) only while the window is open.
        var rebuilt = await updates.ActOnBasesAsync(open, actions is null ? null : (appId, names, token) => actions.RebuildForBaseImagesAsync(appId, names, automatic: true, token), ct);
        if (rebuilt.Count > 0) logger.LogInformation("Rebuilding {Apps} for a new build of a base image", string.Join(", ", rebuilt));
        if (!open) return;
        var updated = await updates.AutoUpdateAsync(options.OwnContainer, ct);
        if (updated.Count > 0) logger.LogInformation("Updated {Containers} automatically", string.Join(", ", updated));
        // An image app on a server is updated by a deploy there, which pulls its tag again and ships it.
        if (actions is null) return;
        var deployed = await updates.ServerAutoUpdateAsync((appId, token) => actions.DeployAsync(appId, DeployTrigger.Manual, token), ct, window, _time,
            engines is null ? null : UnreachableAsync);
        if (deployed.Count > 0) logger.LogInformation("Updated {Apps} on their servers automatically", string.Join(", ", deployed));
    }

    /// <summary>How long an app's server may take to answer before its automatic update waits for the next window.</summary>
    internal TimeSpan ServerWait { get; set; } = TimeSpan.FromSeconds(10);

    // Why an app's server can't be reached now (it's asked for its CPUs and memory, as the health alerts ask it), in a few
    // words; null when it answers, and when it isn't in Settings › Engines any more (its deploy says so).
    private async Task<string?> UnreachableAsync(AppDefinition app, CancellationToken ct)
    {
        if (app.EngineId is not { } id || engines?.Get(id) is not { } engine) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ServerWait);
        try
        {
            await engine.Api.GetHostInfoAsync(limit.Token);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "{Server} didn't answer, so {App}'s automatic update waits for the next window", engine.Name, app.Name);
            return ex is OperationCanceledException
                ? $"{engine.Name} didn't answer within {AppCatalog.Seconds(ServerWait)}"
                : $"{engine.Name} couldn't be reached";
        }
    }
}
