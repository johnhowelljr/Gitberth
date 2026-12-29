using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;

namespace Gitberth.Deploy;

/// <summary>
/// Volumes that are new to the app (<see cref="VolumeKeeper"/>): before anything of the new version runs, its release
/// command included, an empty one is given to the user the app runs as; and one that comes at a folder where the running
/// version keeps files in its own container gets those files, once that version has stopped, before the new one starts.
/// </summary>
public sealed partial class DeployPipeline
{
    /// <summary>
    /// Readies the app's named volumes that its running container doesn't have, and returns those that have files to wait
    /// for: the swap copies them (<see cref="CarryAsync"/>). One that can't be readied is said in the log, and the deploy
    /// goes on as it would have.
    /// </summary>
    private async Task<IReadOnlyList<VolumeAt>> ReadyVolumesAsync(AppDefinition app, string image, DeployLog log)
    {
        if (volumeKeeper is null) return [];
        var named = app.Volumes.Where(v => !v.ReadOnly && !VolumeNames.IsBind(v.Source)).Select(v => new VolumeAt(VolumeNames.Resolve(app.Slug, v.Source), v.Target)).ToList();
        if (named.Count == 0) return [];
        try
        {
            var running = await engines.Home.Backup.InspectContainerAsync(app.ContainerName);
            var has = (running?["Mounts"] as JsonArray ?? []).Select(m => (m?["Name"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null).ToHashSet(StringComparer.Ordinal);
            var arriving = named.Where(v => !has.Contains(v.Volume)).ToList();
            if (arriving.Count == 0) return [];
            var left = running is null ? [] : await volumeKeeper.LeftBehindAsync(app.ContainerName, arriving);
            foreach (var v in await volumeKeeper.HandOverAsync(image, RunsAs(app), [.. arriving.Except(left)], everything: false))
                log.Line($"The volume {v.Volume}, at {v.Target}, is new: it's given to the user the app runs as, so the app can write in it.");
            return left;
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or InvalidOperationException or TimeoutException)
        {
            logger.LogWarning(ex, "Couldn't ready the new volumes of {App}", app.Slug);
            log.Line($"warning: its new volumes couldn't be given to the user it runs as: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Copies what the stopped old container keeps at the volumes' folders into them, each given to the user the app runs
    /// as. What it filled goes in <paramref name="filled"/>: a swap that fails empties those again, as the old version goes
    /// on with its own files. Returns why it couldn't, and then nothing of the new version may start.
    /// </summary>
    private async Task<string?> CarryAsync(AppDefinition app, string old, string image, IReadOnlyList<VolumeAt> left, List<VolumeAt> filled, DeployLog log)
    {
        foreach (var v in left)
        {
            log.Step($"Copying what the old version keeps in {v.Target} into its new volume");
            try
            {
                // Listed before it's filled: a copy that broke off halfway is taken away too.
                filled.Add(v);
                if (!await volumeKeeper!.CarryAsync(old, v, image))
                {
                    filled.Remove(v);
                    log.Line($"The volume {v.Volume} has files already, so they stay as they are.");
                    continue;
                }
                await volumeKeeper.HandOverAsync(image, RunsAs(app), [v], everything: true);
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or InvalidOperationException or TimeoutException)
            {
                logger.LogWarning(ex, "Couldn't copy {Folder} of {App} into its new volume", v.Target, app.Slug);
                return $"What the old version keeps in {v.Target} couldn't be copied into its new volume: {ex.Message.TrimEnd('.')}.";
            }
        }
        return null;
    }

    // The old version goes on with its own files, so the copies are gone too: the next deploy copies them as they are then.
    private async Task EmptyAgainAsync(IReadOnlyList<VolumeAt> filled, DeployLog log)
    {
        foreach (var v in filled)
            if (await _docker.RemoveVolumeAsync(v.Volume) is { Ok: false } r) log.Line($"warning: the volume {v.Volume} keeps a copy of the old version's files: {r.ErrorText.Trim()}");
    }

    private static string? RunsAs(AppDefinition app) => GitExtras.Parse(app.RuntimeExtras)?.User;
}
