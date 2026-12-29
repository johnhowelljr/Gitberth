using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Images;

/// <summary>What an update needs from the catalog, the settings and the change engine; tests stand in for them.</summary>
internal interface IUpdateSteps
{
    /// <summary>The container as Docker describes it; null when there's none.</summary>
    Task<JsonObject?> InspectContainerAsync(string container, CancellationToken ct);
    Task<AppDefinition> AdoptAsync(string key, CancellationToken ct);
    Task SyncAsync(int appId, CancellationToken ct);
    Task<SettingsView?> LoadAsync(string key, CancellationToken ct);
    Task<PortChangePlan> PlanAsync(string container, ContainerEditRequest request, CancellationToken ct);
    PortChangeJob Start(PortChangePlan plan);
    Task<string?> BusyWithAsync(string container, CancellationToken ct);
    Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone, CancellationToken ct);
}

/// <summary>What a deploy hook asks of an app that runs a registry's tag (<see cref="UpdateService"/>; tests stand in for it).</summary>
public interface IHookUpdates
{
    /// <summary>
    /// Starts pulling the app's tag and updating it when the image moved, in the background. Null when an update or change
    /// of the app is under way already: nothing starts then. Otherwise the update's task, which never throws.
    /// </summary>
    Task<Task?> UpdateFromHookAsync(string key, string hookName, CancellationToken ct = default);
}

/// <summary>
/// Updates for every app that isn't built from a repo (section 4). What "update" means goes by where the image comes from:
/// <list type="bullet">
/// <item>Registry, once a registry is known to have the tag (a check found it, or Gitberth pulled it; see
/// <see cref="ImageOrigins"/>): it has a newer digest remotely (GET /distribution, compared with the RepoDigests of the
/// image the container runs). Checks are kept per reference in ImageChecks, so every app on a reference shows the same
/// badge.</item>
/// <item>Local, anything else (Gitberth's builds, the samples, what no registry has, what no check has found yet): the tag
/// names another image on the host now (a rebuild), checked for free whenever it's asked; for every tag, in fact.</item>
/// <item>Pinned: a digest or an image ID, so there's nothing to check.</item>
/// </list>
/// An update pulls (with progress), then recreates the container through the change engine with the image rebased, and
/// puts the old one back if the new one fails. The image it ran before is kept for Roll back; the one before that goes
/// once nothing uses it, and so does the one the tag named on the host before the pull moved it (after a rollback, the
/// image the app was rolled back from).
/// <para>
/// An image app on a server (GitAppSettings.PullsOnServer) follows its tag the same way, but what it runs is there: a
/// template made from the image its last deploy that worked pulled here, with Gitberth's agent added. So its registry's
/// newest digest is compared with the digest that deploy kept (Deployment.ImageDigest), never with what the tag names here
/// now; its update is a deploy (which pulls the tag again and ships it), and its Roll back a deploy of an earlier deploy's
/// image, by its digest. The change engine's update and rollback are refused for it, in words.
/// </para>
/// </summary>
public sealed partial class UpdateService : IHookUpdates
{
    /// <summary>
    /// How long a tag's image is kept between looks while Docker's events aren't followed: the Apps list asks for every
    /// container at once. While they are, it's kept until something changes (<see cref="ByTagAsync"/>).
    /// </summary>
    private static readonly TimeSpan TagKept = TimeSpan.FromSeconds(15);

    private readonly IUpdateSteps _steps;
    private readonly ImageService _images;
    private readonly IDbContextFactory<GitberthDb> _dbFactory;
    private readonly ILogger<UpdateService> _logger;
    // An image never changes under its ID; a tag can move at any time.
    private readonly ConcurrentDictionary<string, JsonObject?> _byId = new(StringComparer.Ordinal);
    // The images an app on a server shipped that weren't on this host when last looked for, by their IDs, and when.
    private readonly ConcurrentDictionary<string, DateTime> _missedById = new(StringComparer.Ordinal);
    // A tag's image as last looked up, with where the changes stood then (ContainerSnapshot.Mark).
    private readonly ConcurrentDictionary<string, (DateTime At, JsonObject? Image, long? Mark)> _byTag = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<PortChangePlan, Prepared> _prepared = new();
    private readonly ConcurrentDictionary<string, Task> _followUps = new(StringComparer.Ordinal);
    // The apps a deploy hook is updating, from its call to the update's end: the engine doesn't know of one while it pulls.
    private readonly ConcurrentDictionary<string, byte> _hooked = new(StringComparer.Ordinal);

    /// <summary>An update or rollback as prepared: what the follow-up needs once the engine is done.</summary>
    private sealed record Prepared(string Key, int AppId, ChangeKind Kind, string OldImageId, string NewImageId, string Tracked, string? Digest)
    {
        /// <summary>The image Roll back went to before this update, which goes once nothing uses it.</summary>
        public string? Before { get; init; }

        /// <summary>
        /// The image the tag named on this host before the update's pull, when it's neither the one the app runs nor the new
        /// one (an update's image a rollback left, say): the pull took its name, so it goes once nothing uses it.
        /// </summary>
        public string? Superseded { get; init; }
    }

    /// <summary>A container whose image is followed by a tag, for the watcher.</summary>
    /// <param name="Image">The image it runs, as Docker describes it; null when Docker didn't say.</param>
    /// <param name="Policy">Its row's update policy; Tell me for a container without a row.</param>
    internal sealed record Followed(string Key, int? AppId, ImageReference Reference, int? RegistryId, string RunningId, IReadOnlyList<string> RunningDigests,
        JsonObject? Image, UpdatePolicy Policy, string? Name = null);

    /// <param name="home">
    /// This host's engine, whose containers follow tags (an app on a server is deployed, and updated by its deploys): its
    /// recreate engine reads a container, and its list's mark says whether anything changed.
    /// </param>
    public UpdateService(AppCatalog catalog, AppSettingsService settings, ImageService images, PortChanger changer, Engines.HomeEngine home,
        IDbContextFactory<GitberthDb> dbFactory, ActivityLog activity, ILogger<UpdateService> logger, Audit.AuditLog? audit = null,
        Credentials.CredentialSignals? signals = null, Notifications.Notifier? notifier = null)
        : this(new LiveSteps(catalog, settings, changer, home.Recreate, activity), images, dbFactory, logger, audit, signals)
    {
        Notifier = notifier;
        Containers = home.Containers;
    }

    /// <summary>
    /// The list of containers Gitberth keeps, whose mark says whether anything changed since a tag was looked up (while
    /// Docker's events are followed); none in tests that don't ask, where a tag is kept for <see cref="TagKept"/>.
    /// </summary>
    internal Docker.ContainerSnapshot? Containers { get; init; }

    /// <summary>Where a newer image of an app set to Tell me is told (UpdateAvailable, builder A); none in tests that don't ask.</summary>
    internal Notifications.Notifier? Notifier { get; init; }

    /// <param name="audit">Where updates found, applied, failed and rolled back are recorded; none in older tests.</param>
    /// <param name="signals">Where a registry turning a saved sign-in away (or taking it) is reported, for the token watch.</param>
    internal UpdateService(IUpdateSteps steps, ImageService images, IDbContextFactory<GitberthDb> dbFactory, ILogger<UpdateService> logger, Audit.AuditLog? audit = null,
        Credentials.CredentialSignals? signals = null)
    {
        _steps = steps;
        _images = images;
        _dbFactory = dbFactory;
        _logger = logger;
        _audit = audit;
        _signals = signals;
    }

    private readonly Audit.AuditLog? _audit;
    private readonly Credentials.CredentialSignals? _signals;

    // An update or rollback in the audit log once the engine is done with it, as whoever asked (a person, a hook, the
    // automatic updates).
    private async Task AuditAsync(PortChangeJob job, Prepared p)
    {
        if (_audit is null) return;
        try
        {
            var result = await job.Completion;
            if (result.Outcome == PortChangeOutcome.NothingChanged) return;
            AppDefinition? row;
            await using (var db = await _dbFactory.CreateDbContextAsync())
                row = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == p.AppId);
            var name = row?.Name ?? p.Key;
            var image = ImageReference.Parse(p.Tracked)?.Familiar ?? p.Tracked;
            var changes = new List<Audit.AuditChange> { new("Image", ImageService.Short(p.OldImageId), ImageService.Short(p.NewImageId)) };
            var (action, summary, outcome) = (p.Kind, result.Ok) switch
            {
                (ChangeKind.Rollback, true) => ("app.update.rolledback", $"Rolled {name} back to the image it ran before its last update ({ImageService.Short(p.NewImageId)}).", Audit.AuditOutcome.Succeeded),
                (ChangeKind.Rollback, false) => ("app.update.rolledback", $"Couldn't roll {name} back: {Reason(result.Message)}.", Audit.AuditOutcome.Failed),
                (_, true) => ("app.update.applied", $"Updated {name} to the newest {image}.", Audit.AuditOutcome.Succeeded),
                _ => ("app.update.failed", $"The update of {name} to the newest {image} didn't work, and the engine put the old version back: {Reason(result.Message)}.", Audit.AuditOutcome.Failed),
            };
            _audit.Record(new Audit.AuditEntry(action, summary)
            {
                Outcome = outcome, AppId = p.AppId, AppName = name, Container = p.Key, Target = image, Changes = changes,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't record the update of {Container}", p.Key);
        }

        static string Reason(string message) => Audit.AuditLog.Clean(message, 300)?.TrimEnd('.') ?? "";
    }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private DateTime Now => Time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Where the app's image comes from and whether there's a newer one, from the last check: no registry is asked. Said
    /// whatever its policy: an app set to When I ask shows what's known on its own page, only never as a badge.
    /// </summary>
    public async Task<UpdateStatus> StatusAsync(string key, CancellationToken ct = default)
    {
        var row = await RowAsync(key, ct);
        if (row is not null && GitAppSettings.PullsOnServer(row)) return await ServerStatusAsync(row, check: false, ct);
        var subject = SubjectOf(key, row, await _steps.InspectContainerAsync(key, ct));
        return await StatusOfAsync(subject, await ChecksAsync(ct), row?.PreviousImage, ct);
    }

    /// <summary>
    /// "Check now": asks the registry at once (one request), then says as <see cref="StatusAsync"/> does. The owner asked, so
    /// a local image is asked about too (a registry may have it after all), except Gitberth's own builds and the samples.
    /// </summary>
    public async Task<UpdateStatus> CheckAsync(string key, CancellationToken ct = default)
    {
        var row = await RowAsync(key, ct);
        if (row is not null && GitAppSettings.PullsOnServer(row)) return await ServerStatusAsync(row, check: true, ct);
        var subject = SubjectOf(key, row, await _steps.InspectContainerAsync(key, ct));
        if (!subject.Git && ImageReference.Parse(subject.Tracked) is { Digest: null } reference
            && !ImageOrigins.NeverAsked(reference, subject.RunningImageId is { } id ? await ByIdAsync(id, ct) : null))
            await CheckReferenceAsync(reference, row?.RegistryId, ct);
        return await StatusOfAsync(subject, await ChecksAsync(ct), row?.PreviousImage, ct);
    }

    /// <summary>
    /// One of a Compose app's services, asked of its registry now: the image its file names against the one its container
    /// runs (<paramref name="imageId"/>, as the deploy kept it).
    /// </summary>
    internal async Task<UpdateStatus> CheckImageAsync(ImageReference reference, string? imageId, int? registryId, CancellationToken ct)
    {
        await CheckReferenceAsync(reference, registryId, ct);
        return await StatusCoreAsync(new UpdateSubject(reference.Canonical, reference.Canonical, imageId, Git: false), await ChecksAsync(ct), false, ct);
    }

    /// <summary>
    /// The update badge of each app, from the last checks and the images on the host: no registry is asked. Git apps get
    /// none (a new commit is their update), nor do apps set to When I ask: a check of the same reference for another app
    /// is no news for them. One that can't be worked out gets none rather than an error.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, UpdateBadge>> BadgesAsync(IReadOnlyList<UpdateSubject> subjects, CancellationToken ct = default)
    {
        var checks = await ChecksAsync(ct);
        var badges = new ConcurrentDictionary<string, UpdateBadge>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(subjects.Where(s => !s.Git && s.Policy != UpdatePolicy.Off), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (s, token) =>
        {
            try
            {
                var status = await StatusOfAsync(s, checks, null, token);
                badges[s.Key] = new UpdateBadge(status.Available, status.Text, status.CheckedAt, status.Error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "No update badge for {Container}", s.Key);
            }
        });
        // A built app's badge is a new build of one of its base images (Base image updates).
        try
        {
            foreach (var (key, badge) in await BaseBadgesAsync(subjects.Where(s => s.Git).Select(s => s.Key).ToHashSet(StringComparer.Ordinal), ct)) badges[key] = badge;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "No base image badges");
        }
        return badges;
    }

    /// <summary>
    /// Adopts the app, pulls its tag (progress reported; nothing for a local image), and plans the update with the change
    /// engine. The UI shows the plan and calls <see cref="Start"/>. Blocked when there's nothing to update, the pull
    /// failed, or the tag moved again while it was pulled.
    /// </summary>
    public async Task<UpdatePrepared> PrepareAsync(string key, IProgress<PullProgress>? progress = null, CancellationToken ct = default)
    {
        if (await RowAsync(key, ct) is { Deployed: true } deployed)
            return Blocked(GitAppSettings.PullsOnServer(deployed) ? ServerUpdateIsDeploy(deployed)
                : deployed.IsCompose ? "A Compose app's images are updated by deploying it: use Deploy." : "A GitHub app is updated by a new commit: use Deploy.");
        if (await _steps.InspectContainerAsync(key, ct) is not { } inspect) return Blocked($"{key} has no container to update: start it first.");
        var row = await _steps.AdoptAsync(key, ct);
        // The tag it runs, never another: an image changed in Settings is never taken back to the tag it was made from.
        var tracked = TrackedOf(row, inspect);
        if (ImageReference.Parse(tracked) is not { Digest: null } reference)
            return Blocked("It's pinned to a digest, so there's nothing to update. Give it a tag in Settings to follow one.");
        var runningId = Str(inspect, "Image");
        var running = await ByIdAsync(runningId, ct);

        PullResult? pull = null;
        string newId;
        string? tagged = null;
        // A registry known to have it is asked for it; anything else is this host's, and its tag says what's newest.
        if (ImageOrigins.Of(reference, (await ChecksAsync(ct)).GetValueOrDefault(reference.Canonical), running) == ImageOrigin.Registry)
        {
            // What the tag names here before the pull moves it: after a rollback, the image the app was rolled back from.
            tagged = await _images.InspectAsync(tracked!, ct) is { } had ? Str(had, "Id") : null;
            var job = _images.StartPull(tracked!, null, row.RegistryId);
            void Report() => progress?.Report(job.Progress);
            job.Changed += Report;
            try
            {
                pull = await job.Completion.WaitAsync(ct);
            }
            finally
            {
                job.Changed -= Report;
            }
            if (!pull.Ok || pull.ImageId is null) return new UpdatePrepared(pull, null, pull.Message);
            newId = pull.ImageId;
            Forget(tracked!);
            // Another pull of the tag between this one and the plan would update to an image nobody looked at.
            if (await _images.InspectAsync(tracked!, ct) is not { } now || Str(now, "Id") != newId)
                return new UpdatePrepared(pull, null, $"{reference.Familiar} moved again while it was pulled: check again.");
        }
        else
        {
            Forget(tracked!);
            if (await _images.InspectAsync(tracked!, ct) is not { } local) return Blocked($"{reference.Familiar} isn't on this host any more.");
            newId = Str(local, "Id");
            // Never back to an older image than it runs.
            if (newId != runningId && Older(local, running))
                return Blocked($"{reference.Familiar} names an older image ({Built(local)}) than the one {key} runs, so there's nothing to update.");
        }
        if (newId == runningId) return new UpdatePrepared(pull, null, $"It's up to date: {key} runs the image {reference.Familiar} names.") { UpToDate = true };

        if (await _steps.LoadAsync(key, ct) is not { ContainerId: { } containerId } view) return new UpdatePrepared(pull, null, $"{key}'s settings couldn't be read.");
        var request = new ContainerEditRequest
        {
            ContainerId = containerId,
            Loaded = view.Container,
            Wanted = view.Container with { Image = tracked! },
            Kind = ChangeKind.Update,
            ExpectedImageId = newId,
            HealthPath = view.Options.HealthCheckPath,
            WebPort = view.Options.WebPort,
            SecretKeys = view.Options.SecretKeys,
        };
        var plan = await _steps.PlanAsync(key, request, ct);
        _prepared.AddOrUpdate(plan, new Prepared(key, row.Id, ChangeKind.Update, runningId, newId, tracked!, pull?.Digest)
        {
            Before = row.PreviousImage,
            Superseded = tagged is not null && tagged != runningId && tagged != newId ? tagged : null,
        });
        return new UpdatePrepared(pull, plan, plan.Blocked);
    }

    /// <summary>Plans going back to the image the app ran before its last update (an ID, so nothing is pulled).</summary>
    public async Task<UpdatePrepared> PrepareRollbackAsync(string key, CancellationToken ct = default)
    {
        var app = await RowAsync(key, ct);
        if (app is not null && GitAppSettings.PullsOnServer(app))
            return Blocked($"{app.Name} runs on a server: Roll back deploys the image an earlier deploy shipped there again, from its Activity or its Updates card.");
        if (app?.PreviousImage is not { } previous) return Blocked("There's no earlier image to go back to: Gitberth hasn't updated it.");
        if (await _steps.InspectContainerAsync(key, ct) is not { } inspect) return Blocked($"{key} has no container: start it first.");
        if (await _images.InspectAsync(previous, ct) is not { } image) return Blocked($"The image it ran before ({ImageService.Short(previous)}) isn't on this host any more.");
        var row = await _steps.AdoptAsync(key, ct);
        var runningId = Str(inspect, "Image");
        var previousId = Str(image, "Id");
        if (runningId == previousId) return Blocked($"It runs that image ({ImageService.Short(previousId)}) already.");
        if (await _steps.LoadAsync(key, ct) is not { ContainerId: { } containerId } view) return Blocked($"{key}'s settings couldn't be read.");
        // By its repository's digest (postgres@sha256:…) when it has one, as a recreate pins an image, so it keeps its name
        // (and stays a database to Gitberth); by its ID only without one.
        var tracked = TrackedOf(row, inspect) ?? Str(inspect["Config"], "Image");
        var digests = ImageService.Strings(image["RepoDigests"]).Where(d => d.Contains("@sha256:", StringComparison.Ordinal)).ToList();
        var named = digests.FirstOrDefault(d => ContainerService.Repository(d) == ContainerService.Repository(tracked)) ?? digests.FirstOrDefault() ?? previousId;
        var request = new ContainerEditRequest
        {
            ContainerId = containerId,
            Loaded = view.Container,
            Wanted = view.Container with { Image = named },
            Kind = ChangeKind.Rollback,
            ExpectedImageId = previousId,
            HealthPath = view.Options.HealthCheckPath,
            WebPort = view.Options.WebPort,
            SecretKeys = view.Options.SecretKeys,
        };
        var plan = await _steps.PlanAsync(key, request, ct);
        _prepared.AddOrUpdate(plan, new Prepared(key, row.Id, ChangeKind.Rollback, runningId, previousId, tracked, null));
        return new UpdatePrepared(null, plan, plan.Blocked);
    }

    /// <summary>
    /// Runs an update or rollback plan (PortChanger.Start) and, when the job ends Done or WaitsForStart: PreviousImage,
    /// removing the image before it when unused, ImageChecks and AppCatalog.SyncAsync. Its Activity record is the engine's
    /// journal row, so nothing is written there twice.
    /// </summary>
    public PortChangeJob Start(PortChangePlan plan)
    {
        var job = _steps.Start(plan);
        // A change already running for the container is returned as it is: it isn't this update, so nothing follows it.
        if (ReferenceEquals(job.Plan, plan) && _prepared.TryGetValue(plan, out var prepared))
        {
            _followUps[plan.Container] = FollowUpAsync(job, prepared);
            _ = AuditAsync(job, prepared);
        }
        return job;
    }

    /// <summary>The follow-up of the container's last update or rollback; done when there's none.</summary>
    internal Task FollowUpOf(string container) => _followUps.TryGetValue(container, out var task) ? task : Task.CompletedTask;

    /// <summary>
    /// A deploy hook's call: the app's tag is pulled and the app updated when the image moved, the way an automatic update
    /// applies (<see cref="PrepareAsync"/>, then the plan's start), in the background. One line on the app's Activity says
    /// what came of it. Refused (null) while the engine runs a change of the container, or a hook's update of it is under way.
    /// </summary>
    public async Task<Task?> UpdateFromHookAsync(string key, string hookName, CancellationToken ct = default)
    {
        if (!_hooked.TryAdd(key, 0)) return null;
        try
        {
            if (await _steps.BusyWithAsync(key, ct) is not null)
            {
                _hooked.TryRemove(key, out _);
                return null;
            }
        }
        catch
        {
            _hooked.TryRemove(key, out _);
            throw;
        }
        // Not on the caller's time: a pull can take minutes, and the hook's answer doesn't wait for it.
        return Task.Run(async () =>
        {
            try
            {
                await HookUpdateAsync(key, hookName);
            }
            finally
            {
                _hooked.TryRemove(key, out _);
            }
        });
    }

    private async Task HookUpdateAsync(string key, string hookName)
    {
        var hook = $"Deploy hook \"{hookName}\"";
        string text;
        var tone = ActivityTone.Neutral;
        try
        {
            var prepared = await PrepareAsync(key, null, CancellationToken.None);
            if (prepared.UpToDate)
            {
                text = $"{hook}: it's up to date";
            }
            else if (prepared.Plan is not { CanApply: true } plan || prepared.Blocked is not null)
            {
                text = $"{hook}: nothing was updated. {prepared.Blocked ?? prepared.Plan?.Blocked ?? "Gitberth can't apply the update here."}";
                tone = ActivityTone.Warning;
            }
            else
            {
                var tag = plan.Request?.Wanted.Image ?? plan.ImageAfter;
                var job = Start(plan);
                var result = await job.Completion;
                await FollowUpOf(key);
                // Another change of it was running after all: the engine gave that one back, and this update never ran.
                if (!ReferenceEquals(job.Plan, plan))
                {
                    text = $"{hook}: another change of it was under way, so nothing was updated";
                }
                else if (result.Ok)
                {
                    text = $"{hook} updated it to the newest {(ImageReference.Parse(tag) is { } named ? named.Familiar : tag)}";
                    tone = ActivityTone.Good;
                }
                else if (result.Outcome == PortChangeOutcome.NothingChanged)
                {
                    text = $"{hook}: nothing changed. {result.Message}";
                }
                else
                {
                    text = $"{hook}: the update didn't work. {result.Message}";
                    tone = ActivityTone.Warning;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Deploy hook {Hook} couldn't update {Container}", hookName, key);
            text = $"{hook}: the update failed. {ex.Message}";
            tone = ActivityTone.Warning;
        }
        try
        {
            await _steps.ActivityAsync(key, (await RowAsync(key, CancellationToken.None))?.Id, ActivityKind.Updated, text.TrimEnd(), tone, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't write what deploy hook {Hook} did to {Container}", hookName, key);
        }
    }

    /// <summary>
    /// Asks registries about the references due a check: each one once however many apps follow it, not before its
    /// RetryAfter, and not within <paramref name="every"/> of its last check. Asked every few hours, and only those: what a
    /// registry is known to have (a check found it, Gitberth pulled it), what the owner checked by hand, and what an app
    /// names a sign-in for. Never asked by itself: an image the host has with no such record (a local build such as
    /// family-photos:dev stays local until the owner presses Check for updates), Gitberth's own builds and the samples
    /// (<see cref="ImageOrigins.NeverAsked"/>), and what only apps set to When I ask follow. A local image's check is free
    /// and made whenever it's shown. A newer digest is written to the Activity of each app that isn't set to When I ask, once.
    /// </summary>
    /// <returns>The references checked.</returns>
    internal async Task<IReadOnlyList<string>> CheckDueAsync(TimeSpan every, CancellationToken ct)
    {
        // An app set to When I ask is checked only when its owner presses Check for updates.
        var followed = (await FollowedAsync(ct)).Where(f => f.Policy != UpdatePolicy.Off && !ImageOrigins.NeverAsked(f.Reference, f.Image)).ToList();
        var checks = await ChecksAsync(ct);
        var references = followed.Select(f => f.Reference.Canonical).Distinct(StringComparer.Ordinal).ToList();
        // Only what a registry is known to have, or what someone asked about: Gitberth pulled it or a check found it
        // (RemoteDigest), the owner checked it by hand (a check row that isn't "only on this host"), or the app names a
        // sign-in for it. An image the host has with no such record is local until the owner presses Check for updates.
        var known = references.Where(r => checks.GetValueOrDefault(r) is { } check && !ImageOrigins.OnlyOnHost(check)
                || followed.Any(f => f.Reference.Canonical == r && f.RegistryId is not null))
            .ToList();
        var due = Due(known, checks, Now, every);
        foreach (var canonical in due)
        {
            var on = followed.Where(f => f.Reference.Canonical == canonical).ToList();
            var before = checks.GetValueOrDefault(canonical)?.RemoteDigest;
            var check = await CheckReferenceAsync(on[0].Reference, on.Select(f => f.RegistryId).FirstOrDefault(id => id is not null), ct);
            if (check.RemoteDigest is not { } latest || latest == before) continue;
            foreach (var f in on.Where(f => !f.RunningDigests.Contains(latest)))
            {
                await _steps.ActivityAsync(f.Key, f.AppId, ActivityKind.UpdateFound, $"{f.Reference.Familiar} has a newer image ({Abbrev(latest)}).", ActivityTone.Neutral, ct);
                _audit?.Record(new Audit.AuditEntry("app.update.found", $"Found a newer image for {f.Key}: {f.Reference.Familiar} ({Abbrev(latest)}).")
                {
                    AppId = f.AppId, Container = f.Key, Target = f.Reference.Familiar, Changes = [new("Newest digest", before is null ? null : Abbrev(before), Abbrev(latest))],
                });
                // ---- builder A: an app set to Tell me is told too (UpdateAvailable), once per newer image; a muted one isn't.
                if (f.Policy == UpdatePolicy.Notify && Notifier is { } notifier)
                    notifier.Publish(new Notifications.Notice(Notifications.NotifyEvent.UpdateAvailable, Notifications.NoticeLevel.Info, $"A newer image of {f.Name ?? f.Key} is out",
                        $"{f.Reference.Familiar} has a newer image ({Abbrev(latest)}). Update it from its page when you like: the image it runs now is kept for Roll back.",
                        await notifier.LinkAsync($"apps/{Uri.EscapeDataString(f.Key)}", ct), f.Name ?? f.Key, f.Key, Now) { AppId = f.AppId });
            }
        }
        return due;
    }

    /// <summary>
    /// The automatic updates (4.3): every app whose policy is Auto and that has an update, except what's never updated by
    /// itself (<see cref="AutoRefusal"/>) and a container whose change isn't settled. Each is prepared and run as the owner
    /// would; one that fails is rolled back by the engine, its policy goes back to Tell me (Notify) and its Activity says why.
    /// </summary>
    /// <param name="self">Gitberth's own container (its ID or name).</param>
    /// <returns>The containers updated.</returns>
    internal async Task<IReadOnlyList<string>> AutoUpdateAsync(string? self, CancellationToken ct)
    {
        List<AppDefinition> rows;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            // [builder B, B6] An uploaded app is built from its upload, as a Git app from its repo: never an image update's.
            rows = await db.Apps.AsNoTracking().Where(a => a.UpdatePolicy == UpdatePolicy.Auto && a.Source != AppSource.Git && a.Source != AppSource.Compose && a.Source != AppSource.Upload
                && a.EngineId == null).ToListAsync(ct);
        var updated = new List<string>();
        foreach (var row in rows)
        {
            var key = row.ContainerName;
            if (await _steps.InspectContainerAsync(key, ct) is not { } inspect) continue;
            // What the image it runs declares counts too (a database's port or data folder): in doubt, it isn't updated by itself.
            var runs = Str(inspect, "Image") is { Length: > 0 } runningId ? await ByIdAsync(runningId, ct) : null;
            if ((AutoRefusal(row, inspect, self) ?? (ContainerService.IsDatabase(Str(inspect["Config"], "Image"), runs?["Config"], row.ImageRef)
                    ? "Databases are never updated by themselves." : null)) is { } why)
            {
                _logger.LogDebug("No automatic update for {Container}: {Why}", key, why);
                continue;
            }
            if (await _steps.BusyWithAsync(key, ct) is not null || !(await StatusAsync(key, ct)).Available) continue;
            var prepared = await PrepareAsync(key, null, ct);
            if (prepared.Plan is not { CanApply: true } plan || prepared.Blocked is not null)
            {
                _logger.LogInformation("The automatic update of {Container} waits: {Why}", key, prepared.Blocked ?? prepared.Plan?.Blocked ?? "it can't be applied");
                continue;
            }
            var job = Start(plan);
            var result = await job.Completion;
            await FollowUpOf(key);
            if (result.Ok)
            {
                updated.Add(key);
                continue;
            }
            // Nothing was changed (another change of it ran, or the tag moved again): the next window tries again.
            if (result.Outcome == PortChangeOutcome.NothingChanged)
            {
                _logger.LogInformation("The automatic update of {Container} waits: {Why}", key, result.Message);
                continue;
            }
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
                await db.Apps.Where(a => a.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Notify), ct).InPlainWords();
            _audit?.Record(new Audit.AuditEntry("app.updates.changed", $"Set {row.Name} back to Tell me: its automatic update failed.")
            {
                AppId = row.Id, AppName = row.Name, Container = key, Changes = [new("Updates", "Automatically", "Tell me")],
            });
            var tracked = row.ImageRef ?? Str(inspect["Config"], "Image");
            await _steps.ActivityAsync(key, row.Id, ActivityKind.Updated,
                $"Automatic update to {tracked} failed and was rolled back: {result.Message} Updates are back to Tell me until you choose Automatically again.",
                ActivityTone.Warning, ct);
        }
        return updated;
    }

    /// <summary>
    /// Why an app is never updated by itself, whatever its policy says; null when it may be. Databases, Gitberth itself,
    /// and containers Compose, Swarm or Kubernetes look after are never.
    /// </summary>
    internal static string? AutoRefusal(AppDefinition row, JsonObject inspect, string? self)
    {
        if (row.Deployed) return row.IsCompose ? "A Compose app's images are updated when it's deployed." : "A GitHub app is updated by a new commit.";
        var labels = inspect["Config"]?["Labels"] as JsonObject;
        // A Compose app's service is updated by its app's deploys, never on its own.
        if (labels?.ContainsKey(Compose.ComposeNames.ServiceLabel) == true) return "It's a service of a Compose app, which a deploy updates.";
        if (ContainerService.IsDatabase(Str(inspect["Config"], "Image"), inspect["Config"], row.ImageRef)) return "Databases are never updated by themselves.";
        var id = Str(inspect, "Id");
        var name = Str(inspect, "Name").TrimStart('/');
        if (self is { Length: > 0 } && (id.StartsWith(self, StringComparison.Ordinal) || name == self)
            || Str(labels, RecreateRules.ComposeProjectLabel) == "gitberth" && Str(labels, "com.docker.compose.service") == "gitberth")
            return "Gitberth doesn't update itself.";
        if (labels?.ContainsKey(RecreateRules.ComposeProjectLabel) == true) return "Compose looks after it.";
        if (labels?.Any(l => l.Key.StartsWith("com.docker.swarm.", StringComparison.Ordinal)) == true) return "Swarm looks after it.";
        if (labels?.Any(l => l.Key.StartsWith("io.kubernetes.", StringComparison.Ordinal)) == true) return "Kubernetes looks after it.";
        return null;
    }

    /// <summary>The references to check now: each once, not before its RetryAfter, and not within <paramref name="every"/> of the last check.</summary>
    internal static List<string> Due(IEnumerable<string> references, IReadOnlyDictionary<string, ImageCheck> checks, DateTime now, TimeSpan every) =>
        references.Distinct(StringComparer.Ordinal)
            .Where(r => !checks.TryGetValue(r, out var c) || (c.RetryAfter is not { } retry || retry <= now) && c.CheckedAt + every <= now)
            .ToList();

    /// <summary>
    /// Asks the registry about one reference and keeps the answer. No such reference there, or refused when Gitberth has no
    /// sign-in to send (Docker Hub refuses what doesn't exist), means it's only on this host: not asked by the watcher for
    /// a week (<see cref="ImageOrigins.OnlyHereFor"/>). A refused sign-in waits 24 hours before it's asked again.
    /// </summary>
    internal async Task<ImageCheck> CheckReferenceAsync(ImageReference reference, int? registryId, CancellationToken ct)
    {
        var remote = await _images.ResolveAsync(reference.Canonical, registryId, ct);
        var signedIn = remote.Unauthorized && await _images.SignedInAsync(reference, registryId, ct);
        var onlyHere = !remote.Found && (remote.NotFound || remote.Unauthorized && !signedIn);
        TellSignIn(reference, remote, signedIn);
        var now = Now;
        return await SaveCheckAsync(_dbFactory, reference.Canonical, check =>
        {
            check.CheckedAt = now;
            if (remote.Found)
            {
                check.RemoteDigest = remote.Digest;
                check.Error = null;
                check.RetryAfter = null;
            }
            else if (onlyHere)
            {
                check.RemoteDigest = null;
                check.Error = ImageOrigins.OnlyHere;
                check.RetryAfter = now + ImageOrigins.OnlyHereFor;
            }
            else
            {
                check.Error = remote.Unauthorized ? "Can't check: sign-in failed." : $"Can't check: {remote.Error}";
                // A registry that asked Gitberth to slow down (Docker Hub's pull limit) is left alone for an hour.
                check.RetryAfter = remote.Unauthorized ? now.AddHours(24) : RateLimited(remote.Error) ? now + RateLimitWait : null;
            }
        }, ct);
    }

    /// <summary>How long a registry that answered "too many requests" is left alone before its tags are checked again.</summary>
    internal static readonly TimeSpan RateLimitWait = TimeSpan.FromHours(1);

    /// <summary>Whether a registry's answer says it's limiting Gitberth's requests (429, Docker Hub's toomanyrequests).</summary>
    internal static bool RateLimited(string? error) =>
        error is not null && (error.Contains("toomanyrequests", StringComparison.OrdinalIgnoreCase) || error.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
            || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || error.Contains("limit on pulls", StringComparison.OrdinalIgnoreCase)
            || error.Contains(" 429", StringComparison.Ordinal));

    // What the registry said of its saved sign-in, for the token watch: turned away (a sign-in was sent and refused), which
    // the watch confirms by signing in again, or taken (the image was found with it). The watch ignores a registry it has
    // no sign-in for.
    private void TellSignIn(ImageReference reference, RemoteImage remote, bool signedIn)
    {
        if (_signals is null) return;
        var key = Credentials.CredentialWatch.RegistryPrefix + reference.Registry;
        if (signedIn)
            _signals.Report(new Credentials.CredentialAnswer(key, null, Credentials.CredentialVerdict.Refused, Credentials.CredentialText.RegistryDoing(reference.Familiar)));
        else if (remote.Found)
            _signals.Report(new Credentials.CredentialAnswer(key, null, Credentials.CredentialVerdict.Accepted));
    }

    /// <summary>
    /// The reference's check, written whoever gets there first (an upsert): two first checks of the same reference (the
    /// watcher and an owner's Check, two apps on it, or a check and a pull) both find no row, and the second insert would
    /// collide with the first's; it writes over that one instead.
    /// </summary>
    internal static async Task<ImageCheck> SaveCheckAsync(IDbContextFactory<GitberthDb> dbFactory, string canonical, Action<ImageCheck> write, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var check = await db.ImageChecks.FirstOrDefaultAsync(c => c.Reference == canonical, ct);
            if (check is null) db.ImageChecks.Add(check = new ImageCheck { Reference = canonical });
            write(check);
            try
            {
                await db.SaveChangesAsync(ct);
                return check;
            }
            catch (DbUpdateException) when (attempt == 1)
            {
                // Inserted meanwhile by the other check: read again, and update it.
            }
        }
    }

    /// <summary>The tracked reference and running image of a container, from its row (if any) and its inspect.</summary>
    internal static UpdateSubject SubjectOf(string key, AppDefinition? row, JsonObject? inspect)
    {
        var tracked = TrackedOf(row, inspect);
        var running = inspect is null ? null : Str(inspect, "Image") is { Length: > 0 } id ? id : null;
        return new UpdateSubject(key, tracked, running, row?.Deployed == true);
    }

    /// <param name="previousId">The image the app ran before its last update (its row's PreviousImage); null for none.</param>
    internal async Task<UpdateStatus> StatusOfAsync(UpdateSubject s, IReadOnlyDictionary<string, ImageCheck> checks, string? previousId, CancellationToken ct)
    {
        var previous = await PreviousAsync(s, previousId, ct);
        return await StatusCoreAsync(s, checks, previous is not null, ct) with { Previous = previous };
    }

    /// <summary>
    /// The image Roll back goes to, as its button names it ("postgres:18 (3a42…)"): only while it's still on this host and
    /// isn't the one the container runs. Looked up each time, never kept: anyone can remove it.
    /// </summary>
    private async Task<string?> PreviousAsync(UpdateSubject s, string? previousId, CancellationToken ct)
    {
        if (s.Git || previousId is null || await _images.InspectAsync(previousId, ct) is not { } image) return null;
        var id = Str(image, "Id");
        if (id == s.RunningImageId) return null;
        var reference = ImageReference.Parse(s.Tracked);
        // Its digest in the followed repository, as the Running and Latest lines show theirs; its ID without one.
        var digest = ImageService.Strings(image["RepoDigests"])
            .Where(d => reference is null || ImageReference.Parse(d) is { } named && named.FromImage == reference.FromImage)
            .Select(ImageService.DigestOf).OfType<string>().FirstOrDefault();
        return $"{reference?.Familiar ?? "its previous image"} ({Abbrev(digest ?? id)})";
    }

    private async Task<UpdateStatus> StatusCoreAsync(UpdateSubject s, IReadOnlyDictionary<string, ImageCheck> checks, bool canRollBack, CancellationToken ct)
    {
        if (s.Git) return new UpdateStatus(ImageOrigin.Built, null, false, null, null, null, "Built from its repo: a new commit is its update.", null, false);
        // What an app on a server shipped can leave this host (its tag moved, and the clean-up took it): that's kept a while.
        var running = s.RunningImageId is null ? null : await ByIdAsync(s.RunningImageId, ct, keepMiss: s.OnServer);
        // An app on a server runs what its last deploy that worked shipped there: that image's digest, as the deploy kept it.
        var runningDigests = s.ServerDigests.Count > 0 ? [.. s.ServerDigests] : Digests(running);
        if (ImageReference.Parse(s.Tracked) is not { Digest: null } reference)
            return new UpdateStatus(ImageOrigin.Pinned, s.Tracked, false, runningDigests.FirstOrDefault(), null, null, "Pinned to a digest: nothing to check.", null, canRollBack)
                { OnServer = s.OnServer };

        var check = checks.GetValueOrDefault(reference.Canonical);
        // The free check, for every tag: it names another image on this host than the one the container runs (a rebuild, or
        // someone's pull).
        var tagged = await ByTagAsync(s.Tracked!, ct);
        // An app on a server whose deploys didn't keep what they shipped (made before Gitberth kept it): as far as Gitberth
        // knows, its last deploy shipped what its tag names on this host.
        if (s.OnServer && running is null && s.ServerDigests.Count == 0)
        {
            running = tagged;
            runningDigests = Digests(running);
        }
        return Status(s, reference, check, running, runningDigests, tagged, canRollBack) with { OnServer = s.OnServer };
    }

    private UpdateStatus Status(UpdateSubject s, ImageReference reference, ImageCheck? check, JsonObject? running, List<string> runningDigests,
        JsonObject? tagged, bool canRollBack)
    {
        // What it runs is known: its image on this host, or (an app on a server) the digest its last deploy kept.
        var known = running is not null || s.ServerDigests.Count > 0;
        var newerHere = running is not null && tagged is not null && Str(tagged, "Id") != Str(running, "Id") && !Older(tagged, running);
        if (ImageOrigins.Of(reference, check, running) == ImageOrigin.Local)
        {
            if (tagged is null)
                return new UpdateStatus(ImageOrigin.Local, s.Tracked, false, null, null, Now, $"{reference.Familiar} isn't on this host any more.", null, canRollBack);
            if (newerHere) return new UpdateStatus(ImageOrigin.Local, s.Tracked, true, null, null, Now, $"A newer local image ({Built(tagged)})", null, canRollBack);
            // Never asked about, or no registry has it: the tag is all there is. Otherwise no check has found it yet, or one failed.
            if (ImageOrigins.NeverAsked(reference, running) || ImageOrigins.OnlyOnHost(check))
                return new UpdateStatus(ImageOrigin.Local, s.Tracked, false, null, null, Now, $"Up to date: it runs the image {reference.Familiar} names.", null, canRollBack);
            return new UpdateStatus(ImageOrigin.Local, s.Tracked, false, null, null, check?.CheckedAt, check?.Error ?? "Not checked yet.", check?.Error, canRollBack);
        }

        var runningDigest = runningDigests.FirstOrDefault();
        var remoteNewer = check!.RemoteDigest is { } latest && known && !runningDigests.Contains(latest);
        var text = check.Error ?? (remoteNewer ? $"Update available: {reference.Familiar} ({Abbrev(check.RemoteDigest!)})"
            : newerHere ? $"A newer image of {reference.Familiar} is on this host ({Built(tagged!)})"
            : $"Up to date ({reference.Familiar}).");
        return new UpdateStatus(ImageOrigin.Registry, s.Tracked, remoteNewer || newerHere, runningDigest, check.RemoteDigest, check.CheckedAt, text, check.Error, canRollBack);
    }

    // ---- Engines: image apps on servers ----

    /// <summary>What an app on a server runs, as its deploys kept it: the image its last deploy that worked shipped there.</summary>
    /// <param name="Deployment">That deploy.</param>
    /// <param name="ImageId">The image's ID on this host; null for a deploy from before Gitberth kept it.</param>
    /// <param name="Digest">Its registry's digest in the repository the app follows; null when it has none (a local image).</param>
    internal sealed record Shipped(int Deployment, string? ImageId, string? Digest, string? Tag);

    /// <summary>Each of these apps' image on its server, from its last deploy that worked; an app with none isn't in it.</summary>
    internal static async Task<Dictionary<int, Shipped>> ShippedAsync(GitberthDb db, IReadOnlyCollection<int> appIds, CancellationToken ct)
    {
        if (appIds.Count == 0) return [];
        var last = await db.Deployments.AsNoTracking().Where(d => appIds.Contains(d.AppId) && d.Status == DeployStatus.Succeeded)
            .GroupBy(d => d.AppId).Select(g => g.Max(d => d.Id)).ToListAsync(ct);
        return await db.Deployments.AsNoTracking().Where(d => last.Contains(d.Id))
            .ToDictionaryAsync(d => d.AppId, d => new Shipped(d.Id, d.ImageId, d.ImageDigest, d.ImageTag), ct);
    }

    /// <summary>An app on a server whose image is pulled, as the badges and the checks see it: its tag, against what its last deploy shipped.</summary>
    internal static UpdateSubject ServerSubject(AppDefinition row, Shipped? shipped) =>
        new(row.ContainerName, TrackableOrNull(row.ImageRef ?? ""), shipped?.ImageId, Git: false, row.UpdatePolicy)
        {
            OnServer = true,
            ServerDigests = shipped?.Digest is { Length: > 0 } digest ? [digest] : [],
        };

    /// <summary>What Update does for an app on a server: a deploy, which pulls its tag again and ships it.</summary>
    internal static string ServerUpdateIsDeploy(AppDefinition app) =>
        $"{app.Name} runs on a server: Update deploys it there, which pulls {(ImageReference.Parse(app.ImageRef) is { } r ? r.Familiar : "its tag")} again and ships it. Use Update or Deploy on its page.";

    /// <summary>
    /// An app on a server's update status: its tag (asked of its registry first with <paramref name="check"/>, as Check for
    /// update does here) against the digest of the image its last deploy that worked shipped there, and the earlier deploy
    /// Roll back deploys again: the last one before it that shipped another image, while that image is still on this host.
    /// </summary>
    private async Task<UpdateStatus> ServerStatusAsync(AppDefinition row, bool check, CancellationToken ct)
    {
        Shipped? now, previous = null;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            now = (await ShippedAsync(db, [row.Id], ct)).GetValueOrDefault(row.Id);
            if (now is { Digest: { } digest })
                foreach (var d in await db.Deployments.AsNoTracking()
                             .Where(d => d.AppId == row.Id && d.Id < now.Deployment && d.Status == DeployStatus.Succeeded && d.ImageDigest != null && d.ImageDigest != digest)
                             .OrderByDescending(d => d.Id).Take(5).Select(d => new Shipped(d.Id, d.ImageId, d.ImageDigest, d.ImageTag)).ToListAsync(ct))
                {
                    // Deployed again from this host: only while it's still here.
                    if (Deploy.ServerImages.Pinned(d.Tag, d.Digest) is { } pinned && await _images.InspectAsync(pinned, ct) is not null)
                    {
                        previous = d;
                        break;
                    }
                }
        }
        var subject = ServerSubject(row, now);
        if (check && ImageReference.Parse(subject.Tracked) is { Digest: null } reference && !ImageOrigins.NeverAsked(reference))
            await CheckReferenceAsync(reference, row.RegistryId, ct);
        var status = await StatusCoreAsync(subject, await ChecksAsync(ct), previous is not null, ct);
        return previous is null ? status : status with
        {
            Previous = $"{ShippedName(previous.Tag) ?? ImageReference.Parse(subject.Tracked)?.Familiar ?? "its previous image"} ({Abbrev(previous.Digest!)})",
            RollBackTo = previous.Deployment,
        };
    }

    // The image an earlier deploy shipped, by that deploy's own tag (nginx:1.28), whatever the app follows now; by its
    // repository alone when that deploy was itself a roll back, by digest (nginx).
    private static string? ShippedName(string? tag) =>
        ImageReference.Parse(tag) is { } shipped ? shipped.Digest is null ? shipped.Familiar : shipped.Name : null;

    /// <summary>
    /// The automatic updates of apps on servers (set to Automatically), while the window is open, looked at again before each
    /// app: each whose tag has a newer image than its last deploy shipped, and no deploy queued or under way, is deployed
    /// (<paramref name="deploy"/> queues it: its deploy pulls the tag again and ships it, as Update does), one after another,
    /// each waited for. Never a database. One whose deploy didn't work (the one before runs again, as a deploy's swap leaves
    /// it) goes back to Tell me, and its Activity says why, as an automatic update here does. Two wait for the next window,
    /// still set to Automatically, each said once in its Activity: one whose automatic deploy was cancelled in this window
    /// (someone stopped it: it isn't queued again before the next), and one whose server can't be reached before anything is
    /// queued (<paramref name="unreachable"/>), which nothing was shipped to and whose container is as it was.
    /// </summary>
    /// <param name="window">When it may run, in <paramref name="clock"/>'s local time (Gitberth's own); the default one when none.</param>
    /// <param name="clock">Whose local time the window is in; <see cref="Time"/> when none.</param>
    /// <param name="unreachable">Why an app's server can't be reached now, in a few words (one cheap call to it), or null when it can; none: not asked.</param>
    /// <returns>The apps updated.</returns>
    internal async Task<IReadOnlyList<string>> ServerAutoUpdateAsync(Func<int, CancellationToken, Task<int>> deploy, CancellationToken ct, AutoWindow? window = null,
        TimeProvider? clock = null, Func<AppDefinition, CancellationToken, Task<string?>>? unreachable = null)
    {
        window ??= AutoWindow.Default;
        clock ??= Time;
        // The window open now, by when it opened (in Gitberth's local time): none, and nothing's done.
        if (window.OpenedAt(clock.GetLocalNow()) is not { } opened) return [];
        List<AppDefinition> rows;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            // Not one its owner stopped: a deploy would only find it stopped, and leave it so.
            rows = (await db.Apps.AsNoTracking().Where(a => a.UpdatePolicy == UpdatePolicy.Auto && a.EngineId != null && a.DesiredState == DesiredState.Running).ToListAsync(ct))
                .Where(GitAppSettings.PullsOnServer).ToList();
        var updated = new List<string>();
        foreach (var row in rows)
        {
            // Each deploy is waited for: the window can close meanwhile, and what's left waits for the next.
            if (window.OpenedAt(clock.GetLocalNow()) is not { } still || still.DateTime != opened.DateTime) break;
            var key = row.ContainerName;
            if (ContainerService.IsDatabaseImage(row.ImageRef ?? "")) continue;
            // Its server couldn't be reached earlier in this window: it waits for the next.
            if (_waitsForNextWindow.TryGetValue(row.Id, out var waits) && waits == opened.DateTime) continue;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
                if (await db.Deployments.AnyAsync(d => d.AppId == row.Id && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning
                        || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct))
                    continue;
            if (!(await ServerStatusAsync(row, check: false, ct)).Available) continue;
            // Its automatic deploy was cancelled in this window (said when it was): not queued again before the next.
            if (await AutoDeployCancelledAsync(row.Id, opened.UtcDateTime, ct)) continue;
            if (unreachable is not null && await unreachable(row, ct) is { } why)
            {
                _waitsForNextWindow[row.Id] = opened.DateTime;
                await _steps.ActivityAsync(key, row.Id, ActivityKind.Updated,
                    $"Automatic update to {row.ImageRef} waits for the next window: {why}, so nothing was changed. Updates stay set to Automatically.",
                    ActivityTone.Neutral, ct);
                continue;
            }
            var id = await deploy(row.Id, ct);
            await _steps.ActivityAsync(key, row.Id, ActivityKind.Updated, $"Automatic update: deploying the newest {row.ImageRef} as deploy #{id}.", ActivityTone.Neutral, ct);
            var status = await DeployEndAsync(id, ct);
            if (status == DeployStatus.Succeeded)
            {
                updated.Add(key);
                continue;
            }
            if (status == DeployStatus.Cancelled)
            {
                await _steps.ActivityAsync(key, row.Id, ActivityKind.Updated,
                    $"Automatic update to {row.ImageRef} was cancelled (deploy #{id}), so Gitberth doesn't try it again before the next window. Updates stay set to Automatically.",
                    ActivityTone.Neutral, ct);
                continue;
            }
            // Gitberth stopping, or a deploy that didn't end within the hour: the next window tries again.
            if (status is not (DeployStatus.Failed or DeployStatus.RolledBack)) continue;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
                await db.Apps.Where(a => a.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Notify), ct).InPlainWords();
            _audit?.Record(new Audit.AuditEntry("app.updates.changed", $"Set {row.Name} back to Tell me: its automatic update failed.")
            {
                AppId = row.Id, AppName = row.Name, Container = key, Changes = [new("Updates", "Automatically", "Tell me")],
            });
            await _steps.ActivityAsync(key, row.Id, ActivityKind.Updated,
                $"Automatic update to {row.ImageRef} failed (deploy #{id}), so its container on its server wasn't replaced or was put back. Updates are back to Tell me until you choose Automatically again.",
                ActivityTone.Warning, ct);
        }
        return updated;
    }

    // The apps on servers whose server couldn't be reached in a window, by their IDs, with when that window opened (its local
    // time): they wait for the next.
    private readonly ConcurrentDictionary<int, DateTime> _waitsForNextWindow = new();

    // Whether an automatic update's deploy of the app (one Gitberth queued by itself: no one asked for it) was cancelled
    // since the window opened.
    private async Task<bool> AutoDeployCancelledAsync(int appId, DateTime since, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Deployments.AnyAsync(d => d.AppId == appId && d.Status == DeployStatus.Cancelled && d.Trigger == DeployTrigger.Manual
            && d.RequestedBy == null && d.QueuedAt >= since, ct);
    }

    /// <summary>
    /// An app on a server its owner rolled back to an earlier deploy's image: set to Automatically, it goes back to Tell me, so
    /// the next night's automatic updates don't take it forward again (as a roll back here does), and its Activity says so.
    /// </summary>
    public async Task RolledBackOnServerAsync(int appId, CancellationToken ct = default)
    {
        AppDefinition? row;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            row = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (row is not { UpdatePolicy: UpdatePolicy.Auto }) return;
            await db.Apps.Where(a => a.Id == appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Notify), ct).InPlainWords();
        }
        _audit?.Record(new Audit.AuditEntry("app.updates.changed", $"Set {row.Name} back to Tell me: it was rolled back to an earlier image.")
        {
            AppId = row.Id, AppName = row.Name, Container = row.ContainerName, Changes = [new("Updates", "Automatically", "Tell me")],
        });
        await _steps.ActivityAsync(row.ContainerName, row.Id, ActivityKind.Settings,
            "Automatic updates paused after a roll back: updates are back to Tell me until you choose Automatically again.", ActivityTone.Neutral, ct);
    }

    /// <summary>How often a deploy the automatic updates queued is looked at until it ends.</summary>
    internal TimeSpan DeployPoll { get; set; } = TimeSpan.FromSeconds(2);

    // A deploy's end, waited for (an hour at most): its status then.
    private async Task<DeployStatus?> DeployEndAsync(int deploymentId, CancellationToken ct)
    {
        var until = Now + TimeSpan.FromHours(1);
        while (true)
        {
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
                if (await db.Deployments.AsNoTracking().Where(d => d.Id == deploymentId).Select(d => (DeployStatus?)d.Status).FirstOrDefaultAsync(ct) is not
                    (DeployStatus.Queued or DeployStatus.Cloning or DeployStatus.Building or DeployStatus.Starting) and var status)
                    return status;
            if (Now >= until) return null;
            await Task.Delay(DeployPoll, Time, ct);
        }
    }

    // Every container that follows a tag, helpers and Gitberth's temporaries left out, and an app's own Redis while its app
    // keeps it: Gitberth makes it, with its app's databases, and it's never an app of its own to update.
    private async Task<List<Followed>> FollowedAsync(CancellationToken ct)
    {
        List<AppDefinition> rows;
        HashSet<string> members;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            rows = await db.Apps.AsNoTracking().ToListAsync(ct);
            members = (await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Redis).Select(d => d.Server).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }
        var byName = rows.GroupBy(r => r.ContainerName).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var followed = new List<Followed>();
        foreach (var c in (await _images.ContainersAsync(ct)).OfType<JsonObject>())
        {
            var name = NameOf(c);
            var labels = c["Labels"] as JsonObject;
            if (name.Length == 0 || labels?.ContainsKey(RecreateRules.HelperLabel) == true || Temporary().IsMatch(name)
                || labels?.ContainsKey(Gitberth.Docker.ContainerSpecFactory.BridgeLabel) == true
                || labels?.ContainsKey(Databases.DatabaseNames.MemberLabel) == true && members.Contains(name)) continue;
            var row = byName.GetValueOrDefault(name);
            if (row?.Deployed == true) continue;
            // The tag it runs, else its row's. Docker lists the image by its ID once the tag has moved on: the container's own
            // settings still name the tag.
            var tracked = TrackableOrNull(Str(c, "Image"));
            if (tracked is null && await _steps.InspectContainerAsync(name, ct) is { } inspect) tracked = TrackableOrNull(Str(inspect["Config"], "Image"));
            tracked ??= row?.ImageRef;
            if (ImageReference.Parse(tracked) is not { Digest: null } reference) continue;
            var runningId = Str(c, "ImageID");
            var image = await ByIdAsync(runningId, ct);
            followed.Add(new Followed(name, row?.Id, reference, row?.RegistryId, runningId, Digests(image), image, row?.UpdatePolicy ?? UpdatePolicy.Notify, row?.Name));
        }
        // Gitberth's image apps on servers: their tag, against the digest of what their last deploy that worked shipped there
        // (nothing on the server is asked).
        var onServers = rows.Where(GitAppSettings.PullsOnServer).ToList();
        if (onServers.Count == 0) return followed;
        Dictionary<int, Shipped> shipped;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            shipped = await ShippedAsync(db, [.. onServers.Select(r => r.Id)], ct);
        foreach (var row in onServers)
        {
            if (ImageReference.Parse(TrackableOrNull(row.ImageRef ?? "")) is not { Digest: null } reference) continue;
            var s = shipped.GetValueOrDefault(row.Id);
            var image = s?.ImageId is { } id ? await ByIdAsync(id, ct, keepMiss: true) : null;
            followed.Add(new Followed(row.ContainerName, row.Id, reference, row.RegistryId, s?.ImageId ?? "",
                s?.Digest is { Length: > 0 } digest ? [digest] : Digests(image), image, row.UpdatePolicy, row.Name));
        }
        return followed;
    }

    private async Task FollowUpAsync(PortChangeJob job, Prepared p)
    {
        PortChangeResult result;
        try
        {
            result = await job.Completion;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The update of {Container} ended without a result", p.Key);
            return;
        }
        try
        {
            // The engine's journal row is the update's record in Activity, whatever its end: nothing is written here.
            if (!result.Ok) return;

            string? before;
            var paused = false;
            await using (var db = await _dbFactory.CreateDbContextAsync())
            {
                if (await db.Apps.FirstOrDefaultAsync(a => a.Id == p.AppId) is not { } row) return;
                before = p.Before ?? row.PreviousImage;
                // After a rollback there's nothing to go back to: the newer image is still the tag's, and Update offers it again.
                row.PreviousImage = p.Kind == ChangeKind.Update ? p.OldImageId : null;
                // The owner chose the older image: automatic updates don't take it forward again the next night.
                if (p.Kind == ChangeKind.Rollback && row.UpdatePolicy == UpdatePolicy.Auto)
                {
                    row.UpdatePolicy = UpdatePolicy.Notify;
                    paused = true;
                }
                await db.SaveChangesAsync();
            }
            if (paused)
                await _steps.ActivityAsync(p.Key, p.AppId, ActivityKind.Settings,
                    "Automatic updates paused after a roll back: updates are back to Tell me until you choose Automatically again.", ActivityTone.Neutral, CancellationToken.None);
            if (p.Kind == ChangeKind.Update && before is not null && before != p.OldImageId && before != p.NewImageId
                && await _images.RemoveIfUnusedAsync(before) is { } kept)
                _logger.LogInformation("The image {Image} {Container} ran two updates ago stays: {Why}", ImageService.Short(before), p.Key, kept);
            // The rollback that left it assumed the tag still named it; the pull moved the tag on, so nothing else would remove it.
            if (p.Kind == ChangeKind.Update && p.Superseded is { } superseded && superseded != before
                && await _images.RemoveIfUnusedAsync(superseded) is { } stays)
                _logger.LogInformation("The image {Image} the tag named before {Container}'s update stays: {Why}", ImageService.Short(superseded), p.Key, stays);
            if (p.Kind == ChangeKind.Update && p.Digest is not null && ImageReference.Parse(p.Tracked) is { Digest: null } reference)
                await RecordAsync(reference.Canonical, p.Digest);
            Forget(p.Tracked);
            await _steps.SyncAsync(p.AppId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tidying up after the update of {Container} failed", p.Key);
        }
    }

    // The digest just pulled is what the registry has: the badge needn't wait for the next check to say so.
    private async Task RecordAsync(string canonical, string digest)
    {
        var now = Now;
        await SaveCheckAsync(_dbFactory, canonical, check =>
        {
            check.RemoteDigest = digest;
            check.CheckedAt = now;
            check.Error = null;
            check.RetryAfter = null;
        }, CancellationToken.None);
    }

    private async Task<AppDefinition?> RowAsync(string key, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var slug = key.StartsWith("gb-", StringComparison.Ordinal) ? key["gb-".Length..] : null;
        return await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Container == key || (slug != null && a.Container == null && a.Slug == slug), ct);
    }

    private async Task<IReadOnlyDictionary<string, ImageCheck>> ChecksAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ImageChecks.AsNoTracking().ToDictionaryAsync(c => c.Reference, StringComparer.Ordinal, ct);
    }

    /// <summary>
    /// How long "it isn't on this host" is kept for an image an app on a server shipped, which can leave this host while the
    /// app runs it there: the badges are worked out often (Apps, the Dashboard, its page), and the image coming back (a pull)
    /// is seen within this time.
    /// </summary>
    internal static readonly TimeSpan MissKept = TimeSpan.FromMinutes(5);

    // An image by its ID, kept once found. With keepMiss (what an app on a server shipped), not finding it is kept too, for
    // MissKept; this host's apps' images are in use, so they're always there.
    private async Task<JsonObject?> ByIdAsync(string id, CancellationToken ct, bool keepMiss = false)
    {
        if (_byId.TryGetValue(id, out var known)) return known;
        var now = Now;
        if (keepMiss && _missedById.TryGetValue(id, out var missed) && now - missed < MissKept) return null;
        var image = await _images.InspectAsync(id, ct);
        // A gone image may come back under a new ID, never under this one; but don't keep a miss for good.
        if (image is not null)
        {
            _byId[id] = image;
            _missedById.TryRemove(id, out _);
        }
        else if (keepMiss)
        {
            foreach (var (old, at) in _missedById)
                if (now - at >= MissKept) _missedById.TryRemove(old, out _);
            _missedById[id] = now;
        }
        return image;
    }

    // While Docker's events are followed, a tag's image is kept until something changes (a container, or anything Gitberth
    // changes itself: a pull, a build, a tag) and a minute at most, as the list of containers is, so the pages that show the
    // badges every few seconds don't ask Docker each time; a pull on the host outside Gitberth shows within the minute.
    // Otherwise it's kept for TagKept. The mark is read before the look: a change while it's under way isn't missed.
    private async Task<JsonObject?> ByTagAsync(string tag, CancellationToken ct)
    {
        var mark = Containers?.Mark;
        var keptFor = mark is null ? TagKept : Docker.ContainerSnapshot.Followed;
        if (_byTag.TryGetValue(tag, out var kept) && kept.Mark == mark && Now - kept.At < keptFor) return kept.Image;
        var image = await _images.InspectAsync(tag, ct);
        _byTag[tag] = (Now, image, mark);
        return image;
    }

    private void Forget(string tag) => _byTag.TryRemove(tag, out _);

    /// <summary>
    /// The ID of the image a tag names on this host now (kept as the badges keep it, <see cref="ByTagAsync"/>); null when
    /// it names none. The Apps list compares it with the image a container runs: "the tag has moved on".
    /// </summary>
    public async Task<string?> TagImageIdAsync(string tag, CancellationToken ct = default) =>
        await ByTagAsync(tag, ct) is { } image && Str(image, "Id") is { Length: > 0 } id ? id : null;

    private static UpdatePrepared Blocked(string why) => new(null, null, why);

    private static string? TrackableOrNull(string image) => ImageReference.Parse(image) is { Digest: null } ? image : null;

    /// <summary>The tag an update follows: the one the container runs when it runs a tag, else its row's (AppCatalog.TrackedOf).</summary>
    private static string? TrackedOf(AppDefinition? row, JsonObject? inspect) =>
        TrackableOrNull(Str(inspect?["Config"], "Image")) ?? row?.ImageRef;

    // The tag names an image built before the one the container runs: never offered as an update.
    private static bool Older(JsonObject? image, JsonObject? running) =>
        Created(image) is { } a && Created(running) is { } b && a < b;

    private static DateTime? Created(JsonObject? image) =>
        DateTime.TryParse(Str(image, "Created"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>The digests of an image's RepoDigests: sha256:… of postgres@sha256:….</summary>
    internal static List<string> Digests(JsonObject? image) =>
        ImageService.Strings(image?["RepoDigests"]).Select(ImageService.DigestOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>An ID or digest as Activity writes it: 3a42….</summary>
    internal static string Abbrev(string id) => ImageService.Short(id) is { Length: > 4 } s ? s[..4] + "…" : id;

    // "built 3 h ago", from the image's Created.
    private string Built(JsonObject image)
    {
        if (!DateTime.TryParse(Str(image, "Created"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created))
            return "built recently";
        var age = Now - created;
        return age < TimeSpan.FromMinutes(1) ? "built just now"
            : age < TimeSpan.FromHours(1) ? $"built {(int)age.TotalMinutes} min ago"
            : age < TimeSpan.FromDays(2) ? $"built {(int)age.TotalHours} h ago"
            : $"built {(int)age.TotalDays} days ago";
    }

    private static string NameOf(JsonObject listed) =>
        ImageService.Strings(listed["Names"]).Select(n => n.TrimStart('/')).FirstOrDefault(n => !n.Contains('/')) ?? "";

    private static string Str(JsonNode? node, string name) => ContainerPorts.Str(node, name);

    // A change's copies (name_new_id12, name_old_id12) and a deploy's (gb-x_next, gb-x_prev) are folded into their app.
    [GeneratedRegex("(?:_(?:new|old)_[0-9a-f]{12}|_(?:next|prev))$")]
    private static partial Regex Temporary();

    private sealed class LiveSteps(AppCatalog catalog, AppSettingsService settings, PortChanger changer, IContainerEngine engine, ActivityLog activity) : IUpdateSteps
    {
        public Task<JsonObject?> InspectContainerAsync(string container, CancellationToken ct) => engine.InspectContainerAsync(container, ct);
        public Task<AppDefinition> AdoptAsync(string key, CancellationToken ct) => catalog.AdoptAsync(key, ct);
        public Task SyncAsync(int appId, CancellationToken ct) => catalog.SyncAsync(appId, ct);
        public Task<SettingsView?> LoadAsync(string key, CancellationToken ct) => settings.LoadAsync(key, ct);
        public Task<PortChangePlan> PlanAsync(string container, ContainerEditRequest request, CancellationToken ct) => changer.PlanAsync(container, request, ct);
        public PortChangeJob Start(PortChangePlan plan) => changer.Start(plan);
        public Task<string?> BusyWithAsync(string container, CancellationToken ct) => changer.BusyWithAsync(container, ct);
        public Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone, CancellationToken ct) =>
            activity.AddAsync(container, appId, kind, text, tone, ct);
    }
}
