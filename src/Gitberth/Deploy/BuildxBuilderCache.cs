using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Deploy;

/// <summary>buildx's builder as it is now, for Settings › Disk.</summary>
/// <param name="CacheBytes">Its build cache, by its volume's size; null when that couldn't be read.</param>
public sealed record BuildxBuilderStatus(bool Exists, bool Running, long? CacheBytes);

/// <summary>What the disk cleanup or Clear build cache did to buildx's builder's cache: its volume's size before and after.</summary>
/// <param name="Removed">The container and its volume went (the cache was cleared): the next build makes them again.</param>
public sealed record BuildxCacheChange(long? Before, long? After, bool Removed)
{
    /// <summary>What it freed, as the volume's size says it.</summary>
    public long Freed => Before is long before ? Math.Max(0, before - (After ?? 0)) : 0;
}

/// <summary>
/// The build cache of buildx's own builder (<see cref="EngineBuilds.BuildxBuilder"/>), on an engine without BuildKit of its
/// own (Podman): Gitberth's image builds run in that container there, and their cache is its volume, not the engine's
/// build cache. Settings › Disk shows its size; the disk cleanup prunes what no build used for its days while it runs, as
/// it does the engine's own; Clear build cache removes the container and its volume, and the next build makes them again
/// (and joins it to Gitberth's network). Where BuildKit is the engine's own (Docker), there's none, and nothing is asked.
/// </summary>
/// <param name="home">This host's engine, which every build runs on.</param>
public sealed class BuildxBuilderCache(HomeEngine home, ILogger<BuildxBuilderCache> logger)
{
    private readonly IDockerCli _docker = home.Cli;

    /// <summary>How long its volume's size is kept: reading it walks every volume of the engine.</summary>
    internal TimeSpan SizeKeptFor { get; init; } = TimeSpan.FromMinutes(1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private (long? Bytes, DateTimeOffset At)? _size;

    /// <summary>The builder as it is now; null where the engine has BuildKit of its own, so there's none.</summary>
    public async Task<BuildxBuilderStatus?> StatusAsync(CancellationToken ct)
    {
        if (await OwnBuildKitAsync(ct)) return null;
        var running = await RunningAsync(ct);
        if (running is null)
        {
            // No container: its volume can outlast it.
            var left = await CacheBytesAsync(ct);
            return left is > 0 ? new BuildxBuilderStatus(false, false, left) : new BuildxBuilderStatus(false, false, null);
        }
        return new BuildxBuilderStatus(true, running.Value, await CacheBytesAsync(ct));
    }

    /// <summary>
    /// The disk cleanup's turn (under its hold on builds): while the builder runs, what no build used for
    /// <paramref name="unusedFor"/> goes (all that no build uses now, when null). Null when there's no builder, it's stopped,
    /// or the engine has BuildKit of its own.
    /// </summary>
    public async Task<BuildxCacheChange?> CleanAsync(TimeSpan? unusedFor, CancellationToken ct)
    {
        if (await OwnBuildKitAsync(ct) || await RunningAsync(ct) is not true) return null;
        var before = await SizeAsync(ct);
        var prune = await _docker.BuildAsync(PruneArgs(unusedFor), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!prune.Ok) logger.LogWarning("Pruning buildx's builder's cache failed: {Why}", Railpack.RailpackBuildKit.Words(prune));
        return new BuildxCacheChange(before, await SizeAsync(ct), Removed: false);
    }

    /// <summary>
    /// Clear build cache (under its hold on builds): the builder's container and its volume go, whatever runs; the next
    /// build makes them again. Null when there's neither, or the engine has BuildKit of its own.
    /// </summary>
    public async Task<BuildxCacheChange?> ClearAsync(CancellationToken ct)
    {
        if (await OwnBuildKitAsync(ct)) return null;
        var exists = await RunningAsync(ct) is not null;
        var before = await SizeAsync(ct);
        if (!exists && before is null) return null;
        if (exists)
        {
            var gone = await _docker.RemoveWithVolumesAsync([EngineBuilds.BuildxBuilder], ct);
            if (!gone.Ok) logger.LogWarning("Removing {Container} failed: {Why}", EngineBuilds.BuildxBuilder, Railpack.RailpackBuildKit.Words(gone));
        }
        var removed = await _docker.RemoveVolumeAsync(EngineBuilds.BuildxBuilderVolume, ct);
        _size = null;
        if (!removed.Ok && before is not null) logger.LogWarning("Removing the {Volume} volume failed: {Why}", EngineBuilds.BuildxBuilderVolume, Railpack.RailpackBuildKit.Words(removed));
        return new BuildxCacheChange(before, removed.Ok ? 0 : before, Removed: true);
    }

    /// <summary>Its prune through buildx (the default builder, which is this one): by the cleanup's age in whole hours, or all no build uses now.</summary>
    internal static List<string> PruneArgs(TimeSpan? unusedFor) => unusedFor is { } age
        ? ["buildx", "prune", "--force", "--filter", $"until={Math.Max(1, (long)Math.Round(age.TotalHours))}h"]
        : ["buildx", "prune", "--force"];

    private async Task<bool> OwnBuildKitAsync(CancellationToken ct) => (await home.ReadCanAsync(ct)).HasFlag(EngineCan.OwnBuildKit);

    // Whether the builder's container runs; null when there's none.
    private async Task<bool?> RunningAsync(CancellationToken ct)
    {
        var r = await _docker.ContainerInspectAsync([EngineBuilds.BuildxBuilder], "{{.State.Running}}", ct: ct);
        return r.Ok ? r.StdOut.Trim() == "true" : null;
    }

    // The volume's size, read now (after a change, or for the cleanup). Only a size is kept: one that couldn't be read is
    // read again next time.
    private async Task<long?> SizeAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await home.Api.VolumeSizeAsync(EngineBuilds.BuildxBuilderVolume, ct);
            _size = bytes is null ? null : (bytes, Time.GetUtcNow());
            return bytes;
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            logger.LogDebug(ex, "The size of {Volume} couldn't be read", EngineBuilds.BuildxBuilderVolume);
            return null;
        }
    }

    // The volume's size for a page: kept a minute, since reading it walks every volume.
    private async Task<long?> CacheBytesAsync(CancellationToken ct) =>
        _size is { } kept && Time.GetUtcNow() - kept.At < SizeKeptFor ? kept.Bytes : await SizeAsync(ct);
}
