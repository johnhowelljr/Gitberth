using System.Globalization;
using Gitberth.Engines;
using Gitberth.Network;

namespace Gitberth.Deploy;

/// <summary>The app's containers on a server once whatever a crash left is dealt with: the one that runs (or should), and the one before.</summary>
public sealed record ServerSettled(ServerContainer? Current, ServerContainer? Previous);

/// <summary>What a new container's checks found: why it doesn't work (null when it does), and when its app first answered.</summary>
public sealed record ServerCheck(string? Failure, DateTime? AnsweredAt = null);

/// <summary>How a swap on a server ended.</summary>
/// <param name="Ok">The new container runs and passed its checks.</param>
/// <param name="RolledBack">It didn't, and the one before runs again, with the app's volumes.</param>
/// <param name="Error">Why it didn't work; null when it did.</param>
/// <param name="Downtime">From the old container's stop until the new one's app answered (or the old one was started again).</param>
/// <param name="Container">The container that has the app's name now.</param>
public sealed record ServerSwapResult(bool Ok, bool RolledBack, string? Error, TimeSpan? Downtime, ServerContainer? Container)
{
    /// <summary>Cancelled before the running container was touched: it runs as it did, and the new one went.</summary>
    public bool Cancelled { get; init; }
}

/// <summary>
/// An app's container on a server swapped for a new one, through the engine's deploys face: the new one is made first,
/// stopped, beside the one that runs; then the old one stops (a clean shutdown its agent passes to the app), each of the
/// app's volumes moves to the new one (both stopped), a volume the app got since its container was made is added to it
/// new, the two change names, and the new one starts and is checked. If it works, the old one stays stopped as the one to
/// go back to, and the one before it goes; if it doesn't, or anything goes wrong after the old one stopped, it stops, the
/// volumes go back, the names too, and the old one starts again. An app's first deploy there makes its container under
/// its own name, with new volumes, and starts it; one that fails its checks stays stopped with them, so its data is never
/// lost, and the next deploy takes it from there. Whichever way it ends, the app's templates no container of it uses go.
/// <para>
/// What a container is to its app is in its name (<see cref="ServerNames"/>); what a crash in the middle leaves is
/// settled by <see cref="SettleAsync"/> before anything else, by every deploy and by the keep-running check:
/// <list type="number">
/// <item>a new container (--next) that never took over gives its volumes back to the one it was to replace (still the
/// app's, or already --prev), which gets the app's name back, and it goes; when there's no other (a first deploy cut short),
/// it takes the app's name, its volumes with it;</item>
/// <item>a container with the app's name whose deploy ended without finding it to work (failed, rolled back, cancelled or
/// cut short by a restart, never one still under way) while the one before is there: the swap is undone as above;</item>
/// <item>the one before the one before (--old) is the one before again when there's none; else it goes.</item>
/// </list>
/// A volume moves only between stopped containers, and a container is destroyed only once it holds none: the app's data is
/// always in exactly one of its containers.
/// </para>
/// </summary>
/// <param name="stands">
/// Whether the deploy that made a container stands by it, by the deploy's ID: recorded as succeeded, or still under way (its
/// swap has the app until it records how it went). One that ended any other way never found its container to work.
/// </param>
/// <param name="step">Where its steps are said (the deploy log's steps).</param>
/// <param name="line">Where the rest is said.</param>
/// <param name="stopTimeout">How long a container whose swap is undone has to stop cleanly, in seconds (the app's stop timeout).</param>
public sealed class ServerSwap(IEngineDeploys deploys, ServerAppRef app, Func<int, CancellationToken, Task<bool>> stands, Action<string> step, Action<string> line,
    int stopTimeout = 10)
{
    private string Current => ServerNames.Current(app.Slug);
    private string Next => ServerNames.Next(app.Slug);
    private string Previous => ServerNames.Previous(app.Slug);
    private string Old => ServerNames.Old(app.Slug);

    /// <summary>
    /// Deals with what a swap cut short left (see the class's summary), and says what it did. Nothing is started: the caller
    /// decides whether the app should run.
    /// </summary>
    public Task<ServerSettled> SettleAsync(CancellationToken ct = default) => SettleAsync(failedVmid: null, ct);

    // Settled, with the container found not to work (this swap's new one, when it puts the one before back: its deploy is still
    // under way, so its record doesn't say so yet).
    private async Task<ServerSettled> SettleAsync(int? failedVmid, CancellationToken ct)
    {
        var all = await deploys.ContainersAsync(app, ct);
        // Two of one name (a rename cut short): the one with the app's data, then the one that runs, then the newest.
        ServerContainer? Named(string name) =>
            all.Where(c => c.Name == name).OrderByDescending(c => c.Volumes.Count).ThenByDescending(c => c.Running).ThenByDescending(c => c.Vmid).FirstOrDefault();
        var current = Named(Current);
        var next = Named(Next);
        var previous = Named(Previous);
        var old = Named(Old);

        // 1. A new container that never took over. (One that never worked isn't set to start when the server boots.)
        if (next is not null)
        {
            if ((current ?? previous) is not { } home)
            {
                line($"A first deploy to {deploys.Name} was cut short: its container {Number(next)} keeps the app's name and its volumes.");
                await deploys.StopAsync(app, next.Vmid, 0, ct);
                await deploys.RenameAsync(app, next.Vmid, Current, startsAtBoot: await WorkedAsync(next, ct), ct);
                current = (await deploys.ContainersAsync(app, ct)).FirstOrDefault(c => c.Vmid == next.Vmid);
            }
            else
            {
                line($"A deploy was cut short before its new container {Number(next)} took over: {home.Name} gets the app's volumes back, and the new one goes.");
                await GiveBackAsync(next, home, ct);
                if (home.Name != Current) await deploys.RenameAsync(app, home.Vmid, Current, startsAtBoot: await WorkedAsync(home, ct), ct);
                await deploys.DestroyAsync(app, next.Vmid, withVolumes: false, ct);
                if (home.Name == Previous) previous = null;
                current = (await deploys.ContainersAsync(app, ct)).FirstOrDefault(c => c.Vmid == home.Vmid);
            }
        }
        // 2. The names were swapped, but its deploy ended without finding the new container to work (or this swap just did).
        // The one before gets the app back only when it worked: one whose own deploy didn't (an app's first container that
        // failed its checks) is no way back, so it goes, and the new one keeps the app's name and volumes.
        else if (current is not null && previous is not null
            && (current.Vmid == failedVmid || current.Deployment is int made && !await stands(made, ct)))
        {
            if (await WorkedAsync(previous, ct))
            {
                line(current.Deployment is int by
                    ? $"Deploy #{by.ToString(CultureInfo.InvariantCulture)} didn't finish, and its container {Number(current)} was never found to work: {Number(previous)} gets the app's name and volumes back."
                    : $"Its container {Number(current)} was never found to work: {Number(previous)} gets the app's name and volumes back.");
                await GiveBackAsync(current, previous, ct);
                await deploys.RenameAsync(app, current.Vmid, Next, startsAtBoot: false, ct);
                await deploys.RenameAsync(app, previous.Vmid, Current, startsAtBoot: true, ct);
                await deploys.DestroyAsync(app, current.Vmid, withVolumes: false, ct);
                current = (await deploys.ContainersAsync(app, ct)).FirstOrDefault(c => c.Vmid == previous.Vmid);
            }
            else
                line($"Its container {Number(current)} was never found to work, and the one before ({Number(previous)}) never worked either, so there's nothing to go back to: "
                    + $"{Number(current)} keeps the app's name and volumes, and {Number(previous)} goes.");
            previous = null;
        }
        // 3. The one before the one before (only one that worked is kept to go back to).
        if (old is not null && previous is null && await WorkedAsync(old, ct))
        {
            await deploys.RenameAsync(app, old.Vmid, Previous, startsAtBoot: false, ct);
            previous = old with { Name = Previous };
        }
        // Any other of the app's (the one before the one before beside the one before, a duplicate, a name it doesn't use):
        // one that's stopped and holds no volumes goes; one that runs or holds them (renamed by hand, say) is said, and left
        // as it is.
        foreach (var other in (await deploys.ContainersAsync(app, ct)).Where(c => c.Vmid != current?.Vmid && c.Vmid != previous?.Vmid))
        {
            if (other.Volumes.Count == 0 && !other.Running) await deploys.DestroyAsync(app, other.Vmid, withVolumes: false, ct);
            else if (other.Volumes.Count > 0)
                line($"warning: {Number(other)} ({other.Name}) is {app.Slug}'s and holds volumes ({string.Join(", ", other.Volumes.Select(v => v.Path))}), so it's left as it is.");
            else line($"warning: {Number(other)} ({other.Name}) is {app.Slug}'s and runs, so it's left as it is.");
        }
        return new ServerSettled(current, previous);
    }

    // Whether a container of the app's was ever found to work: the deploy that made it stands (or isn't recorded any more,
    // or it has none). One whose deploy ended any other way (an app's first container that failed its checks, kept stopped
    // with its volumes) is never a way back: nothing starts it but a person or the next deploy.
    private async Task<bool> WorkedAsync(ServerContainer c, CancellationToken ct) => c.Deployment is not int made || await stands(made, ct);

    /// <summary>
    /// Makes the new container and puts it in the old one's place, as the class's summary says. Settled first. Each step is
    /// said. A cancel is heeded until the old container stops (the new one goes, and the app runs as it did); from then on
    /// only the new one's checks heed it.
    /// </summary>
    /// <param name="spec">The new container, under any name: it's made as the app's own on a first deploy, else as --next.</param>
    /// <param name="volumes">
    /// The app's volumes, every one: a first deploy's are made new; a later deploy moves the old container's, and makes new
    /// each one it hasn't got. One the old container has that the app hasn't any more (gone, or moved to another path), or
    /// whose read-only differs, is refused before anything is made: its data would be left behind.
    /// </param>
    /// <param name="stopTimeout">How long the old container's app has to stop when asked (its clean shutdown), in seconds.</param>
    /// <param name="check">Whether the new container works, once it's started.</param>
    /// <param name="beforeStop">Just before the old container stops (the domains' down page); whether there's something to undo after.</param>
    /// <param name="afterSwap">Once the app runs again, whichever container it is, however the swap ended: whether it runs, for what was done before the stop.</param>
    public async Task<ServerSwapResult> RunAsync(ServerContainerSpec spec, IReadOnlyList<NewVolume> volumes, int stopTimeout,
        Func<ServerContainer, CancellationToken, Task<ServerCheck>> check, Func<Task<bool>>? beforeStop = null, Func<bool, Task>? afterSwap = null,
        CancellationToken ct = default)
    {
        try
        {
            return await SwapAsync(spec, volumes, stopTimeout, check, beforeStop, afterSwap, ct);
        }
        finally
        {
            // However it ended: the app's templates no container of it uses go, this deploy's own when nothing was made from it.
            await PruneAsync(CancellationToken.None);
        }
    }

    private async Task<ServerSwapResult> SwapAsync(ServerContainerSpec spec, IReadOnlyList<NewVolume> volumes, int stopTimeout,
        Func<ServerContainer, CancellationToken, Task<ServerCheck>> check, Func<Task<bool>>? beforeStop, Func<bool, Task>? afterSwap, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Cancelled();
        var settled = await SettleAsync(CancellationToken.None);
        if (settled.Current is not { } old)
        {
            if (await AwayAsync() is { } away) return Refused(away);
            return await FirstAsync(spec with { Name = Current, NewVolumes = volumes }, check, ct);
        }
        if (VolumesProblem(old, volumes) is { } problem) return Refused(problem);
        var added = volumes.Where(v => !old.Volumes.Any(o => SamePath(o.Path, v.Path))).ToList();
        // An app's first container that failed its checks is no way back: if the new one fails too, it keeps the app's
        // volumes, stopped (as a first deploy's does), and once it works, the old one goes.
        var oldWorked = await WorkedAsync(old, CancellationToken.None);

        step($"Making the new container on {deploys.Name}");
        ServerContainer made;
        try
        {
            made = await deploys.CreateAsync(app, spec with { Name = Next, NewVolumes = [] }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A create cut short may still be made there: it goes now, or at the next look.
            await SettleAsync(CancellationToken.None);
            return Cancelled();
        }
        line($"Container {Number(made)}, from {made.Template ?? spec.Template}");
        if (ct.IsCancellationRequested) return await CancelledAsync(made, settle: false);
        // The one before the one before steps aside, but stays until the new one works.
        if (settled.Previous is { } previous) await deploys.RenameAsync(app, previous.Vmid, Old, startsAtBoot: false, CancellationToken.None);

        var undo = beforeStop is not null && await beforeStop();
        // Whether the app runs (whichever container it is), for what was done before the stop.
        var running = true;
        DateTime? stopped = null;
        try
        {
            if (ct.IsCancellationRequested) return await CancelledAsync(made, settle: true);
            step($"Stopping the current container ({Number(old)})");
            running = false;
            stopped = DateTime.UtcNow;
            await deploys.StopAsync(app, old.Vmid, stopTimeout, CancellationToken.None);
            foreach (var volume in old.Volumes)
            {
                line($"Moving the volume at {volume.Path} to the new container");
                await deploys.MoveVolumeAsync(app, old.Vmid, volume.Key, made.Vmid, CancellationToken.None);
            }
            if (added.Count > 0)
            {
                line($"New {(added.Count == 1 ? "volume" : "volumes")} at {string.Join(", ", added.Select(v => v.Path))}: the app's settings have {(added.Count == 1 ? "it" : "them")}, and its current container hadn't. From now on {(added.Count == 1 ? "it moves" : "they move")} from one deploy to the next.");
                await deploys.AddVolumesAsync(app, made.Vmid, added, CancellationToken.None);
            }
            await deploys.RenameAsync(app, old.Vmid, Previous, startsAtBoot: false, CancellationToken.None);
            await deploys.RenameAsync(app, made.Vmid, Current, startsAtBoot: true, CancellationToken.None);
            step($"Starting the new container ({Number(made)})");
            await deploys.StartAsync(app, made.Vmid, CancellationToken.None);
            var checkedOut = await check(made with { Name = Current }, ct);
            if (checkedOut.Failure is null)
            {
                running = true;
                var downtime = (checkedOut.AnsweredAt ?? DateTime.UtcNow) - stopped.Value;
                line($"The app was down for {Seconds(downtime)} s while its container was replaced.");
                // It works: what's left to tidy (the one before the one before, and the one before when it never worked) never
                // undoes that.
                await TidyAsync(settled.Previous);
                if (!oldWorked) await TidyAsync(old);
                return new ServerSwapResult(true, false, null, downtime, made with { Name = Current, Running = true });
            }
            step(oldWorked ? $"Putting the previous container ({Number(old)}) back" : $"Keeping the new container ({Number(made)}) stopped: the previous one never worked either");
            var back = await BackAsync(CancellationToken.None);
            running = back is { Running: true };
            return new ServerSwapResult(false, running, checkedOut.Failure, DateTime.UtcNow - stopped.Value, back);
        }
        catch (Exception ex)
        {
            // Whatever went wrong (the server refused a step or didn't answer, its engine was let go of): what was done is
            // undone as a crash's would be.
            line($"warning: {ex.Message}");
            ServerContainer? back = null;
            try
            {
                back = await BackAsync(CancellationToken.None);
            }
            catch (Exception again)
            {
                line($"warning: putting the previous container back failed too: {again.Message} The next deploy, or the keep-running check, tries again.");
            }
            running = back is { Running: true };
            return new ServerSwapResult(false, running, ex.Message, stopped is { } at ? DateTime.UtcNow - at : null, back);
        }
        finally
        {
            if (undo && afterSwap is not null) await afterSwap(running);
        }

        // Settles back to the one before (the new one, this deploy's, found not to work), and starts it. When the one before
        // never worked either, there's nothing to go back to: whichever has the app's name and volumes then stays stopped,
        // and isn't started when the server boots.
        async Task<ServerContainer?> BackAsync(CancellationToken token)
        {
            var again = await SettleAsync(made.Vmid, token);
            if (again.Current is not { } current) return null;
            if (current.Vmid == made.Vmid || !await WorkedAsync(current, token))
            {
                await KeepStoppedAsync(current);
                await deploys.RenameAsync(app, current.Vmid, Current, startsAtBoot: false, token);
                return current with { Running = false };
            }
            if (!current.Running) await deploys.StartAsync(app, current.Vmid, token);
            return current with { Running = true };
        }
    }

    // Cancelled before the old container was touched: the new one goes (it never ran, and holds nothing), and the one
    // before the one before is the one before again.
    private async Task<ServerSwapResult> CancelledAsync(ServerContainer made, bool settle)
    {
        line($"Cancelled before the current container was touched: the new one ({Number(made)}) goes.");
        try
        {
            await deploys.DestroyAsync(app, made.Vmid, withVolumes: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
        {
            line($"warning: the new container couldn't be destroyed yet: {ex.Message} The next deploy takes it away.");
        }
        if (settle) await SettleAsync(CancellationToken.None);
        return Cancelled();
    }

    private static ServerSwapResult Cancelled() => new(false, false, "Cancelled", null, null) { Cancelled = true };

    private static ServerSwapResult Refused(string why) => new(false, false, why, null, null);

    // The app's container that runs, or holds its data, under a name Gitberth doesn't give (renamed on the server): a first
    // container beside it would be a second card of the same address, with new volumes. Why the deploy stops; null when
    // there's none.
    private async Task<string?> AwayAsync()
    {
        var away = (await deploys.ContainersAsync(app, CancellationToken.None)).OrderByDescending(c => c.Volumes.Count).FirstOrDefault(c => c.Volumes.Count > 0 || c.Running);
        return away switch
        {
            null => null,
            { Volumes.Count: > 0 } => $"{app.Slug}'s data is in its container {Number(away)} on {deploys.Name}, which is called {away.Name} there, not {Current}: rename it back to {Current} there, then deploy again.",
            _ => $"{app.Slug}'s container {Number(away)} runs on {deploys.Name} as {away.Name}, not {Current}: rename it back to {Current} there, or stop it, then deploy again.",
        };
    }

    // What the app's volumes ask that moving the current container's can't give (ServerRules.VolumesProblem).
    private string? VolumesProblem(ServerContainer old, IReadOnlyList<NewVolume> volumes) => ServerRules.VolumesProblem(app.Slug, deploys.Name, old, volumes);

    private static bool SamePath(string a, string b) => ServerRules.SamePath(a, b);

    // A first deploy: the app's own container, made with its new volumes, started and checked; one that fails stays,
    // stopped, with them. A cancel before it starts takes it away again (its volumes are new, and hold nothing).
    private async Task<ServerSwapResult> FirstAsync(ServerContainerSpec spec, Func<ServerContainer, CancellationToken, Task<ServerCheck>> check, CancellationToken ct)
    {
        step($"Making the app's container on {deploys.Name}");
        ServerContainer made;
        try
        {
            made = await deploys.CreateAsync(app, spec, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled();
        }
        line($"Container {Number(made)}, from {made.Template ?? spec.Template}{(made.Volumes.Count > 0 ? $", with new volumes at {string.Join(", ", made.Volumes.Select(v => v.Path))}" : "")}");
        if (ct.IsCancellationRequested)
        {
            line($"Cancelled before it started: the new container ({Number(made)}) goes, with its new volumes.");
            try
            {
                await deploys.DestroyAsync(app, made.Vmid, withVolumes: true, CancellationToken.None);
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
            {
                line($"warning: the new container couldn't be destroyed yet: {ex.Message}");
            }
            return Cancelled();
        }
        try
        {
            step($"Starting it ({Number(made)})");
            await deploys.StartAsync(app, made.Vmid, CancellationToken.None);
            var checkedOut = await check(made, ct);
            if (checkedOut.Failure is null)
            {
                // It works: from now on it starts when the server boots (a refusal of that is said, and undoes nothing).
                try
                {
                    await deploys.RenameAsync(app, made.Vmid, Current, startsAtBoot: true, CancellationToken.None);
                }
                catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
                {
                    line($"warning: it couldn't be set to start when {deploys.Name} boots: {ex.Message}");
                }
                return new ServerSwapResult(true, false, null, null, made with { Running = true });
            }
            await KeepStoppedAsync(made);
            return new ServerSwapResult(false, false, checkedOut.Failure, null, made with { Running = false });
        }
        catch (Exception ex)
        {
            await KeepStoppedAsync(made);
            return new ServerSwapResult(false, false, ex.Message, null, made with { Running = false });
        }
    }

    private async Task KeepStoppedAsync(ServerContainer made)
    {
        try
        {
            await deploys.StopAsync(app, made.Vmid, 0, CancellationToken.None);
        }
        catch (Exception ex)
        {
            line($"warning: stopping it failed: {ex.Message}");
        }
        line(made.Volumes.Count > 0
            ? $"It stays on {deploys.Name}, stopped, with its volumes: the next deploy takes the app's data from it."
            : $"It stays on {deploys.Name}, stopped: the next deploy replaces it.");
    }

    /// <summary>
    /// Destroys every container of the app on the server with its volumes, and deletes its templates: the app's removal.
    /// What went, for the log. Without <paramref name="withVolumes"/>, a container that holds the app's data in its volumes
    /// refuses it (an <see cref="InvalidOperationException"/>), before anything goes.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveAsync(bool withVolumes = true, CancellationToken ct = default)
    {
        var containers = await deploys.ContainersAsync(app, ct);
        if (!withVolumes && containers.SelectMany(c => c.Volumes).Select(v => v.Path).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } paths)
            throw new InvalidOperationException(
                $"{app.Slug}'s data is in the volumes of its containers on {deploys.Name} ({string.Join(", ", paths)}), which go with them: it's removed only with its volumes.");
        var gone = new List<string>();
        foreach (var c in containers)
        {
            await deploys.DestroyAsync(app, c.Vmid, withVolumes: true, ct);
            gone.Add($"container {Number(c)} ({c.Name}){(c.Volumes.Count > 0 ? $" with its volumes at {string.Join(", ", c.Volumes.Select(v => v.Path))}" : "")}");
        }
        foreach (var template in await deploys.TemplatesAsync(app, ct))
        {
            await deploys.DeleteTemplateAsync(app, template, ct);
            gone.Add($"template {template}");
        }
        return gone;
    }

    // Each volume of one stopped container moved to another, which is stopped too (a running one is stopped first, cleanly
    // within the app's stop timeout: it runs without the volumes it hasn't got).
    private async Task GiveBackAsync(ServerContainer from, ServerContainer to, CancellationToken ct)
    {
        if (from.Running) await deploys.StopAsync(app, from.Vmid, Math.Max(1, stopTimeout), ct);
        if (from.Volumes.Count == 0) return;
        if (to.Running) await deploys.StopAsync(app, to.Vmid, 30, ct);
        foreach (var volume in from.Volumes)
        {
            line($"Moving the volume at {volume.Path} back to {Number(to)}");
            await deploys.MoveVolumeAsync(app, from.Vmid, volume.Key, to.Vmid, ct);
        }
    }

    // After a swap that worked: the one before the one before goes (it holds nothing). A failure is said, and left for the
    // next deploy, which settles it.
    private async Task TidyAsync(ServerContainer? older)
    {
        if (older is null) return;
        try
        {
            await deploys.DestroyAsync(app, older.Vmid, withVolumes: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
        {
            line($"warning: the container before the previous one ({Number(older)}) couldn't be destroyed yet: {ex.Message} The next deploy tries again.");
        }
    }

    /// <summary>
    /// Deletes the app's templates no container of it was made from (the ones before, a shipped one nothing was made from),
    /// as well as it goes: what can't be deleted now is said, and the next deploy tries again.
    /// </summary>
    public async Task PruneAsync(CancellationToken ct = default)
    {
        try
        {
            var used = (await deploys.ContainersAsync(app, ct)).Select(c => c.Template).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var template in await deploys.TemplatesAsync(app, ct))
            {
                if (used.Contains(template)) continue;
                await deploys.DeleteTemplateAsync(app, template, ct);
                line($"Deleted the template {template}: no container of the app uses it any more.");
            }
        }
        catch (Exception ex)
        {
            // An older template stays until the next deploy: nothing runs from it.
            line($"warning: the app's older templates couldn't be deleted yet: {ex.Message}");
        }
    }

    private static string Number(ServerContainer c) => c.Vmid.ToString(CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}
