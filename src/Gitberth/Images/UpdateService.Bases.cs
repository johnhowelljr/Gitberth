using Gitberth.Apps;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Images;

/// <summary>The words base image updates use wherever they're said.</summary>
public static class BaseImageWords
{
    /// <summary>"Rebuild", "Tell me", "Off": the app's Base image updates as its Settings tab names them.</summary>
    public static string Policy(UpdatePolicy policy) => policy switch
    {
        UpdatePolicy.Off => "Off",
        UpdatePolicy.Auto => "Rebuild",
        _ => "Tell me",
    };

    /// <summary>"Base image update: node:22-alpine", as the app's page, the dashboard and the Apps list say it.</summary>
    public static string Update(IEnumerable<string> familiar) => $"Base image update: {BaseImages.Names(familiar)}";

    /// <summary>"node:22-alpine has a new build" (two: "have"), for the deploy's log, Recent deploys and the notification.</summary>
    public static string NewBuild(string? names) =>
        names is { Length: > 0 } ? $"{names} {(names.Contains(',', StringComparison.Ordinal) || names.Contains(" and ", StringComparison.Ordinal) ? "have" : "has")} a new build" : "A base image has a new build";

    /// <summary>The first line of a base image update's deploy log.</summary>
    public static string Deploying(string? names, string app) => $"{NewBuild(names)}: the commit {app} runs is built again, with its base images pulled";
}

/// <summary>One base image of a Git app, as its page shows it: the digest its build used, and the newest its registry has.</summary>
/// <param name="Latest">The newest digest of the tag, from the last check; null before one found it.</param>
/// <param name="Error">Why the last check couldn't tell, in a few words; null when it could.</param>
public sealed record BaseImageLine(string Reference, string? Service, string? Digest, string? Latest, DateTime? CheckedAt, string? Error)
{
    public string Familiar => ImageReference.FamiliarOf(Reference);

    /// <summary>Its registry has a newer build than the one the running version was built from.</summary>
    public bool Newer => Digest is not null && Latest is not null && Latest != Digest;
}

/// <summary>A Git app's base images and whether one has a new build, from the last checks (no registry asked).</summary>
/// <param name="Policy">Its Base image updates (a preview's is its parent's).</param>
public sealed record BaseImageStatus(IReadOnlyList<BaseImageLine> Lines, UpdatePolicy Policy)
{
    public IReadOnlyList<BaseImageLine> Newer => Lines.Where(l => l.Newer).ToList();

    public bool Available => Lines.Any(l => l.Newer);

    /// <summary>"Base image update: node:22-alpine" when one has a new build; null otherwise.</summary>
    public string? Text => Available ? BaseImageWords.Update(Newer.Select(l => l.Familiar)) : null;

    /// <summary>When the last of its base images was checked; null before any was.</summary>
    public DateTime? CheckedAt => Lines.Select(l => l.CheckedAt).Max();
}

// Base image updates: the base images a Git app's running version was built from (BaseImages), checked as image apps'
// tags are (ImageChecks, one check per tag whoever uses it), and what each app's Base image updates does with a new build.
public sealed partial class UpdateService
{
    /// <summary>The app's base images and whether one has a new build, from the last checks; null for an app Gitberth doesn't build.</summary>
    public async Task<BaseImageStatus?> BaseStatusAsync(int appId, CancellationToken ct = default)
    {
        var (row, policy) = await BuiltRowAsync(appId, ct);
        return row is null ? null : StatusOfBases(BaseImages.Read(row.BaseImages), await ChecksAsync(ct), policy);
    }

    /// <summary>Check now: each of the app's base images is asked of its registry (once each), then said as <see cref="BaseStatusAsync"/> does.</summary>
    public async Task<BaseImageStatus?> CheckBasesAsync(int appId, CancellationToken ct = default)
    {
        var (row, _) = await BuiltRowAsync(appId, ct);
        if (row is null) return null;
        foreach (var reference in Watchable(BaseImages.Read(row.BaseImages)))
            await CheckReferenceAsync(reference, null, ct);
        return await BaseStatusAsync(appId, ct);
    }

    /// <summary>The base images' lines: each with the newest digest its tag's last check found.</summary>
    internal static BaseImageStatus StatusOfBases(IReadOnlyList<BaseImage> bases, IReadOnlyDictionary<string, ImageCheck> checks, UpdatePolicy policy) =>
        new(bases.Select(b =>
        {
            var check = checks.GetValueOrDefault(b.Reference);
            // What no registry has (a base only this host has) has no newer build to wait for.
            var error = check is null || ImageOrigins.OnlyOnHost(check) ? null : check.Error;
            return new BaseImageLine(b.Reference, b.Service, b.Digest, check?.RemoteDigest, check?.CheckedAt, error);
        }).ToList(), policy);

    /// <summary>
    /// The base images' tags a check asks about: those with a digest the build used, each once. Gitberth's own builds and
    /// samples aren't asked (they're only on this host).
    /// </summary>
    internal static List<ImageReference> Watchable(IEnumerable<BaseImage> bases) =>
        bases.Where(b => b.Digest is not null).Select(b => ImageReference.Parse(b.Reference)).OfType<ImageReference>()
            .Where(r => r.Digest is null && !ImageOrigins.NeverAsked(r))
            .DistinctBy(r => r.Canonical, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The base images due a check (the update watcher's, every few hours): every tag a built app's running version came from,
    /// whose Base image updates aren't Off, once however many apps use it, not before its RetryAfter and not within
    /// <paramref name="every"/> of its last check (a tag an image app follows too shares its check).
    /// </summary>
    /// <returns>The references checked.</returns>
    internal async Task<IReadOnlyList<string>> CheckBasesDueAsync(TimeSpan every, CancellationToken ct)
    {
        var watched = await WatchedBasesAsync(ct);
        var references = watched.Where(w => w.Policy != UpdatePolicy.Off).SelectMany(w => Watchable(w.Bases)).ToList();
        var byCanonical = references.DistinctBy(r => r.Canonical, StringComparer.Ordinal).ToDictionary(r => r.Canonical, StringComparer.Ordinal);
        var due = Due(byCanonical.Keys, await ChecksAsync(ct), Now, every);
        foreach (var canonical in due) await CheckReferenceAsync(byCanonical[canonical], null, ct);
        return due;
    }

    /// <summary>
    /// What each built app's Base image updates does with a new build of one of its base images, from the last checks:
    /// Tell me writes its Activity and the audit log and sends a notification, once per new build; Rebuild writes the same
    /// (no notification: its deploy's own say how it went) and, while the automatic updates' window is open
    /// (<paramref name="windowOpen"/>), queues one rebuild of the commit it runs per new build (<paramref name="rebuild"/>),
    /// never while a deploy of it is queued or under way, and never for an app that's stopped. Off does nothing.
    /// </summary>
    /// <param name="rebuild">Queues a base image update's deploy of the app (its ID) for the names given; null when it can't (an app stopped meanwhile).</param>
    /// <returns>The apps a rebuild was queued for.</returns>
    internal async Task<IReadOnlyList<string>> ActOnBasesAsync(bool windowOpen, Func<int, string, CancellationToken, Task<int?>>? rebuild, CancellationToken ct)
    {
        var checks = await ChecksAsync(ct);
        var queued = new List<string>();
        foreach (var w in await WatchedBasesAsync(ct))
        {
            if (w.Policy == UpdatePolicy.Off) continue;
            try
            {
                if (await ActOnBasesAsync(w, checks, windowOpen, rebuild, ct)) queued.Add(w.Row.ContainerName);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One app's trouble (it's moving to a server, say) never keeps the others from theirs.
                _logger.LogWarning(ex, "A new build of a base image of {App} couldn't be acted on", w.Row.Name);
            }
        }
        return queued;
    }

    // One app's: true when a rebuild was queued for it.
    private async Task<bool> ActOnBasesAsync(WatchedBases w, IReadOnlyDictionary<string, ImageCheck> checks, bool windowOpen,
        Func<int, string, CancellationToken, Task<int?>>? rebuild, CancellationToken ct)
    {
        var queued = false;
        var status = StatusOfBases(w.Bases, checks, w.Policy);
        if (!status.Available) return false;
        var newer = status.Newer;
        // Each new build is said once: its Activity, the audit log, and for Tell me a notification.
        var untold = newer.Where(l => w.Bases.Any(b => b.Reference == l.Reference && b.Service == l.Service && b.Told != l.Latest)).ToList();
        if (untold.Count > 0)
        {
            await TellBasesAsync(w.Row, untold, w.Policy, ct);
            await MarkBasesAsync(w.Row.Id, untold, [], ct);
        }
        if (w.Policy == UpdatePolicy.Auto && windowOpen && rebuild is not null && w.Row.DesiredState == DesiredState.Running && w.Row.CurrentCommit is not null)
        {
            var due = newer.Where(l => w.Bases.Any(b => b.Reference == l.Reference && b.Service == l.Service && b.Tried != l.Latest)).ToList();
            if (due.Count > 0 && !await DeployActiveAsync(w.Row.Id, ct))
            {
                var names = BaseImages.Names(newer.Select(l => l.Familiar));
                if (await rebuild(w.Row.Id, names, ct) is int id)
                {
                    queued = true;
                    await MarkBasesAsync(w.Row.Id, [], due, ct);
                    _logger.LogInformation("{App}: {Names} has a new build, so deploy #{Id} builds it again", w.Row.Name, names, id);
                }
            }
        }
        return queued;
    }

    // Its Activity and the audit log say each new build; Tell me sends a notification too.
    private async Task TellBasesAsync(AppDefinition row, IReadOnlyList<BaseImageLine> untold, UpdatePolicy policy, CancellationToken ct)
    {
        var names = BaseImages.Names(untold.Select(l => l.Familiar));
        var text = policy == UpdatePolicy.Auto
            ? $"{BaseImageWords.NewBuild(names)}: Gitberth builds the commit it runs again in the automatic updates' hours."
            : $"{BaseImageWords.NewBuild(names)}: Rebuild on its page builds the commit it runs again with it.";
        await _steps.ActivityAsync(row.ContainerName, row.Id, ActivityKind.UpdateFound, text, ActivityTone.Neutral, ct);
        _audit?.Record(new Audit.AuditEntry("app.baseimage.found", $"Found a new build of {names}, a base image of {row.Name}.")
        {
            AppId = row.Id, AppName = row.Name, Container = row.ContainerName, Target = names,
            Changes = untold.Select(l => new Audit.AuditChange(l.Familiar, l.Digest is null ? null : Abbrev(l.Digest), Abbrev(l.Latest!))).ToList(),
        });
        if (policy != UpdatePolicy.Notify || Notifier is not { } notifier) return;
        notifier.Publish(new Notifications.Notice(Notifications.NotifyEvent.UpdateAvailable, Notifications.NoticeLevel.Info, $"A base image of {row.Name} has a new build",
            $"{BaseImageWords.NewBuild(names)}. Rebuild {row.Name} from its page when you like: the commit it runs is built again with it, and a build that fails keeps the running version.",
            await notifier.LinkAsync($"apps/{Uri.EscapeDataString(row.ContainerName)}", ct), row.Name, row.ContainerName, Now)
        {
            AppId = row.Id, Preview = row.IsPreview,
        });
    }

    // What was told and tried, on the app's base images (by tag and service), so each new build is said and tried once.
    private async Task MarkBasesAsync(int appId, IReadOnlyList<BaseImageLine> told, IReadOnlyList<BaseImageLine> tried, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct) is not { } row) return;
        row.BaseImages = BaseImages.Write(BaseImages.Read(row.BaseImages).Select(b =>
        {
            if (told.FirstOrDefault(l => l.Reference == b.Reference && l.Service == b.Service) is { } t) b = b with { Told = t.Latest };
            if (tried.FirstOrDefault(l => l.Reference == b.Reference && l.Service == b.Service) is { } r) b = b with { Tried = r.Latest };
            return b;
        }).ToList());
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> DeployActiveAsync(int appId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Deployments.AnyAsync(d => d.AppId == appId && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning
            || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
    }

    /// <summary>A built app with base images kept, its Base image updates (a preview's is its parent's), and those base images.</summary>
    internal sealed record WatchedBases(AppDefinition Row, UpdatePolicy Policy, IReadOnlyList<BaseImage> Bases);

    // Every app Gitberth builds whose running version's base images are kept.
    private async Task<List<WatchedBases>> WatchedBasesAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Apps.AsNoTracking().Where(a => a.BaseImages != null && (a.Source == AppSource.Git || a.Source == AppSource.Upload)).ToListAsync(ct);
        var parents = rows.Where(r => r.ParentAppId is not null).Select(r => r.ParentAppId!.Value).Distinct().ToList();
        var policies = await db.Apps.AsNoTracking().Where(a => parents.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.BaseImagePolicy, ct);
        return rows.Select(r => new WatchedBases(r, r.ParentAppId is int p ? policies.GetValueOrDefault(p, UpdatePolicy.Notify) : r.BaseImagePolicy, BaseImages.Read(r.BaseImages)))
            .Where(w => w.Bases.Count > 0).ToList();
    }

    // A built app's row and its Base image updates (a preview's is its parent's); none for any other app.
    private async Task<(AppDefinition? Row, UpdatePolicy Policy)> BuiltRowAsync(int appId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct) is not { Built: true } row) return (null, UpdatePolicy.Off);
        var policy = row.ParentAppId is int parent
            ? await db.Apps.AsNoTracking().Where(a => a.Id == parent).Select(a => (UpdatePolicy?)a.BaseImagePolicy).FirstOrDefaultAsync(ct) ?? UpdatePolicy.Notify
            : row.BaseImagePolicy;
        return (row, policy);
    }

    /// <summary>
    /// The update badges of built apps whose running version's base image has a new build ("Base image update:
    /// node:22-alpine"), by their keys: Apps, the dashboard. None for one set to Off.
    /// </summary>
    internal async Task<Dictionary<string, UpdateBadge>> BaseBadgesAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var badges = new Dictionary<string, UpdateBadge>(StringComparer.Ordinal);
        if (keys.Count == 0) return badges;
        var checks = await ChecksAsync(ct);
        foreach (var w in await WatchedBasesAsync(ct))
        {
            if (w.Policy == UpdatePolicy.Off || !keys.Contains(w.Row.ContainerName)) continue;
            var status = StatusOfBases(w.Bases, checks, w.Policy);
            if (status.Text is { } text) badges[w.Row.ContainerName] = new UpdateBadge(true, text, status.CheckedAt, null);
        }
        return badges;
    }
}
