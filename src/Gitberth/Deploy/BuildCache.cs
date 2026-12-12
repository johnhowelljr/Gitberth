using Gitberth.Docker;
using Gitberth.Services;

namespace Gitberth.Deploy;

/// <summary>What clearing the build cache did, as Settings › Disk says it.</summary>
/// <param name="Freed">The bytes Docker freed; 0 when it was refused or failed.</param>
public sealed record BuildCacheCleared(bool Ok, string Message, long Freed = 0);

/// <summary>The build cache for Settings › Disk: its size, and how much of it no build used for the days the cleanup keeps.</summary>
/// <param name="Stale">The records (not shared, not in use) no build used for <paramref name="KeepDays"/> days: what the next cleanup removes.</param>
public sealed record BuildCacheReport(BuildCacheUsage Usage, long Stale, int KeepDays);

/// <summary>
/// Docker's build cache, for Settings › Disk: how big it is, and clearing it. Clearing is refused while a build runs,
/// and a build that gets to its turn meanwhile waits for it, so no build ever loses its cache halfway through. Clearing it
/// clears Railpack's too: gitberth-buildkit and its volume go, and the next Railpack build makes them again; and on an engine
/// without BuildKit of its own, buildx's builder's (<see cref="BuildxBuilderCache"/>), whose container and volume the next
/// build makes again.
/// </summary>
/// <param name="buildKit">gitberth-buildkit, Railpack's own BuildKit; none in older tests.</param>
/// <param name="home">This host's engine, which every build runs on.</param>
/// <param name="buildx">buildx's builder, whose cache is the build cache on an engine without BuildKit of its own; none in older tests.</param>
public sealed class BuildCache(Engines.HomeEngine home, DeployPipeline pipeline, ILogger<BuildCache> logger, Audit.AuditLog? audit = null,
    Railpack.RailpackBuildKit? buildKit = null, BuildxBuilderCache? buildx = null)
{
    private readonly IDockerApi _api = home.Api;

    /// <summary>The cache's size as Docker adds it up.</summary>
    public Task<BuildCacheUsage> UsageAsync(CancellationToken ct = default) => _api.BuildCacheAsync(ct);

    /// <summary>The cache's size, and how much of it no build used for <paramref name="keepDays"/> days, from one read of its records.</summary>
    public async Task<BuildCacheReport> ReportAsync(int keepDays, DateTime now, CancellationToken ct = default)
    {
        var records = await _api.BuildCacheRecordsAsync(ct);
        return new BuildCacheReport(DockerApi.Usage(records), StaleBytes(records, TimeSpan.FromDays(keepDays), now), keepDays);
    }

    /// <summary>What the cleanup's age prune would remove: the records nobody shares or uses that no build touched for <paramref name="unusedFor"/>.</summary>
    internal static long StaleBytes(IReadOnlyList<BuildCacheRecord> records, TimeSpan unusedFor, DateTime now) =>
        records.Where(r => !r.Shared && !r.InUse && r.Touched is { } at && at <= now - unusedFor).Sum(r => Math.Max(0, r.Size));

    /// <summary>Every record of the build cache goes: the next build of every app runs each step again.</summary>
    public async Task<BuildCacheCleared> ClearAsync(CancellationToken ct = default)
    {
        var cleared = await ClearCoreAsync(ct);
        audit?.Record(new Audit.AuditEntry("settings.buildcache.cleared", cleared.Ok ? cleared.Message : $"Didn't clear Docker's build cache: {cleared.Message}")
        {
            Outcome = cleared.Ok ? Audit.AuditOutcome.Succeeded : Audit.AuditOutcome.Failed,
            Target = "build cache",
            Changes = cleared.Ok ? [new("Freed", null, Format.Memory(cleared.Freed))] : null,
        });
        return cleared;
    }

    /// <summary>What a run of the disk cleanup is told while the cache is cleared.</summary>
    public const string Clearing = "The build cache is being cleared";

    private async Task<BuildCacheCleared> ClearCoreAsync(CancellationToken ct)
    {
        using var hold = pipeline.TryHoldBuilds("the build cache to be cleared", Clearing);
        // Whatever holds builds off says so: a build, or the disk cleanup.
        if (hold is null)
            return new BuildCacheCleared(false, pipeline.Holder is { } holder
                ? $"{holder}, so the cache wasn't cleared. Clear it once that's done."
                : "A build is running, so the cache wasn't cleared. Clear it once the build is done.");
        try
        {
            long freed;
            try
            {
                freed = await _api.PruneBuildCacheAsync(ct);
                logger.LogInformation("Cleared Docker's build cache: {Bytes} bytes freed", freed);
            }
            catch (DockerApiException ex) when (ex.Status is 404 or 501)
            {
                // An engine with no build cache of its own (Podman: its builds keep theirs in buildx's builder, cleared below).
                freed = 0;
            }
            var railpack = buildKit is null ? null : await buildKit.ClearAsync(ct);
            if (railpack is not null) logger.LogInformation("Removed gitberth-buildkit and its cache: {Bytes} bytes freed", railpack.Freed);
            var builder = buildx is null ? null : await buildx.ClearAsync(ct);
            if (builder is not null) logger.LogInformation("Removed buildx's builder and its cache: {Bytes} bytes freed", builder.Freed);
            var total = freed + (railpack?.Freed ?? 0) + (builder?.Freed ?? 0);
            return new BuildCacheCleared(true, ClearedText(total, railpack is not null), total);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException)
        {
            logger.LogWarning(ex, "Clearing Docker's build cache failed");
            return new BuildCacheCleared(false, $"Docker didn't clear the build cache: {ex.Message.TrimEnd('.')}.");
        }
    }

    /// <summary>What clearing freed, and what it means for the next builds.</summary>
    /// <param name="railpack">gitberth-buildkit's cache went too.</param>
    internal static string ClearedText(long freed, bool railpack = false) => freed > 0
        ? $"Cleared the build cache: {Format.Memory(freed)} freed{(railpack ? ", Railpack's own cache included" : "")}. The next builds take longer, since every step runs again."
        : "Cleared the build cache: it held nothing to free. The next builds take longer, since every step runs again.";
}
