using System.Security.Cryptography;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Network;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// Gitberth's apps on servers (<see cref="AppDefinition.EngineId"/>), as everything that acts on them finds them: the server
/// each is on and its deploys face, what its containers carry there (this install's ID, the app's network card address
/// and its agent's key), the swap that replaces its container (with its deploys' outcomes read from the database), the
/// keep-running check's start, its removal, and where it's reached. Only the app's own containers are ever reached, by
/// the labels Gitberth gave them (<see cref="ServerNames"/>); a server's other containers never are.
/// </summary>
public sealed class ServerApps(IDbContextFactory<GitberthDb> dbFactory, IEngines engines, SecretProtector protector, AppLocks locks)
{
    private string? _installId;

    // A restore's data for an app's next deploy to its server, by app.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, IServerFill> _fills = new();

    /// <summary>
    /// Hands a restore's data to the app's next deploy to its server: until the result is disposed, that deploy makes its new
    /// containers held and puts the data back into them before their app starts (<see cref="IServerFill"/>).
    /// </summary>
    public IDisposable FillNextDeploy(int appId, IServerFill fill)
    {
        _fills[appId] = fill;
        return new Done(() => _fills.TryRemove(new KeyValuePair<int, IServerFill>(appId, fill)));
    }

    /// <summary>The restore's data waiting for the app's next deploy to its server; null when there's none.</summary>
    public IServerFill? FillOf(int appId) => _fills.GetValueOrDefault(appId);

    // The apps moving to a server now (ServerMove), by app: the server's ID.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _moving = new();

    /// <summary>
    /// Says the app is moving to the server until the result is disposed: the keep-running check, a person's Start, Stop or
    /// Restart and another move leave it alone meanwhile (<see cref="MovingTo"/>).
    /// </summary>
    public IDisposable Moving(int appId, string engineId)
    {
        _moving[appId] = engineId;
        return new Done(() => _moving.TryRemove(new KeyValuePair<int, string>(appId, engineId)));
    }

    /// <summary>The server the app is moving to now; null when it isn't moving.</summary>
    public string? MovingTo(int appId) => _moving.GetValueOrDefault(appId);

    /// <summary>
    /// A save that stops everything: the app's container there (<paramref name="vmid"/>) stopped cleanly under the app's lock,
    /// and started held when its files are to be read (<paramref name="files"/>: its agent answers, its app doesn't run), so its
    /// files and its databases (which keep running) are read while nothing of it writes. Disposed: stopped, let go of its
    /// hold, started again, and the lock let go of. Null when something else has the app now (a deploy, a move).
    /// </summary>
    internal async Task<IAsyncDisposable?> HoldForSaveAsync(AppDefinition app, int vmid, bool files, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return null;
        var r = await RefAsync(app, ct);
        var held = await locks.TryAcquireAsync(app.Id);
        if (held is null) return null;
        var hold = new SaveHold(deploys, r, vmid, StopTimeout(app), held);
        try
        {
            await deploys.StopAsync(hold.Ref, vmid, hold.StopSeconds, CancellationToken.None);
            if (files)
            {
                hold.Held = true;
                await deploys.HoldAsync(hold.Ref, vmid, RandomNumberGenerator.GetInt32(1, int.MaxValue), CancellationToken.None);
                await deploys.StartAsync(hold.Ref, vmid, CancellationToken.None);
            }
            return hold;
        }
        catch
        {
            await hold.DisposeAsync();
            throw;
        }
    }

    private sealed class SaveHold(IEngineDeploys deploys, ServerAppRef r, int vmid, int stopSeconds, IDisposable locked) : IAsyncDisposable
    {
        public ServerAppRef Ref => r;

        public int StopSeconds => stopSeconds;

        public bool Held { get; set; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Held)
                {
                    await deploys.StopAsync(r, vmid, stopSeconds, CancellationToken.None);
                    await deploys.HoldAsync(r, vmid, null, CancellationToken.None);
                }
                await deploys.StartAsync(r, vmid, CancellationToken.None);
            }
            finally
            {
                locked.Dispose();
            }
        }
    }

    /// <summary>
    /// Files of a held container (a move's or a save's copy, <see cref="IEngineDeploys.HoldAsync"/>): its agent answers once
    /// its container has its address and the agent has started, so the read is asked again for up to <paramref name="wait"/>.
    /// </summary>
    internal static async Task<Stream> ReadHeldAsync(IEngineDeploys deploys, ServerAppRef r, int vmid, string path, TimeSpan wait, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return await deploys.ReadFilesAsync(r, vmid, path, pauseApp: true, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or NotSupportedException && DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    // The apps whose containers a restore's Replace holds set aside now, by app (how many hold them).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _keptAside = new();

    /// <summary>
    /// Says a restore's Replace holds the app's containers set aside until the result is disposed: its own deploy and the
    /// settles meanwhile leave them alone (<see cref="SettleAsideAsync"/>), for the restore to finish them.
    /// </summary>
    public IDisposable KeepAside(int appId)
    {
        _keptAside.AddOrUpdate(appId, 1, (_, n) => n + 1);
        return new Done(() =>
        {
            if (_keptAside.AddOrUpdate(appId, 0, (_, n) => n - 1) <= 0) _keptAside.TryRemove(new KeyValuePair<int, int>(appId, 0));
        });
    }

    /// <summary>
    /// What a restore's Replace that didn't finish (Gitberth stopped in the middle) left set aside, finished by the app's next
    /// settle (its deploy, a start, the keep-running check), unless a restore holds them now (<see cref="KeepAside"/>): with
    /// a container of the app's that works (its current one, made by a deploy that worked) they go with their volumes; else
    /// they come back as they were (what's there of the app's that never worked goes first). What it did, for the log; nothing
    /// when nothing was set aside. The caller holds the app's lock.
    /// </summary>
    public async Task<IReadOnlyList<string>> SettleAsideAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (_keptAside.ContainsKey(app.Id) || Of(app) is not { Deploys: var deploys }) return [];
        var r = await RefAsync(app, ct);
        if ((await deploys.ContainersAsync(r with { Member = ServerNames.Aside }, ct)).Count == 0) return [];
        var current = (await deploys.ContainersAsync(r, ct)).Any(c => c.Name == ServerNames.Current(app.Slug));
        if (current && !await NeverWorkedAsync(app, ct))
            return [.. (await DropAsideAsync(app, ct)).Select(gone => $"A restore that didn't finish had set containers aside, and the app works without them: {gone} went.")];
        return [.. (await BringBackAsync(app, deployed: current, null, ct)).Select(back => $"A restore that didn't finish had set containers aside, and nothing of the app works without them: {back} is back.")];
    }

    private sealed class Done(Action done) : IDisposable
    {
        public void Dispose() => done();
    }

    /// <summary>The server with that ID in Settings › Engines, when it runs Gitberth's apps; null when it isn't there (or doesn't).</summary>
    public IEngine? Server(string? engineId) => engineId is not null && engines.Get(engineId) is { Deploys: not null } engine ? engine : null;

    /// <summary>The app's server's name, as Settings › Engines has it (its ID when it isn't there any more); null for an app on this host.</summary>
    public string? ServerName(AppDefinition app) => app.EngineId is null ? null : Server(app.EngineId)?.Name ?? app.EngineId;

    /// <summary>
    /// The app's server and its deploys face; null for an app on this host. A server gone from Settings › Engines is an
    /// <see cref="EngineMissingException"/>, and one that doesn't run apps an <see cref="InvalidOperationException"/>. The
    /// face asks the engines for the app's server at each call: when a change in Settings › Engines makes its engine again
    /// (and lets the old one go), a deploy or a start under way goes on with the new one.
    /// </summary>
    public (IEngine Engine, IEngineDeploys Deploys)? Of(AppDefinition app)
    {
        if (!app.OnServer) return null;
        var engine = engines.For(app);
        return engine.Deploys is not null ? (engine, new CurrentDeploys(engines, app)) : throw new InvalidOperationException($"{engine.Name} doesn't run Gitberth's apps.");
    }

    /// <summary>How long the app's container has to stop when asked: its own stop timeout, else Docker's 10 seconds.</summary>
    public static int StopTimeout(AppDefinition app) => Apps.GitExtras.Parse(app.RuntimeExtras)?.StopTimeout is > 0 and var seconds ? seconds : 10;

    /// <summary>
    /// The app's lock, which a deploy's swap and its database step there, a person's Start, Stop or Restart, and a database's
    /// removal there hold while they change what's on its server.
    /// </summary>
    public Task<IDisposable> LockAsync(int appId, CancellationToken ct = default) => locks.AcquireAsync(appId, ct);

    /// <summary>This Gitberth's install ID (<see cref="InstallIds"/>), read once.</summary>
    public async Task<string> InstallIdAsync(CancellationToken ct = default) => _installId ??= await InstallIds.GetAsync(dbFactory, ct);

    /// <summary>The app as its server's deploys face knows it.</summary>
    public async Task<ServerAppRef> RefAsync(AppDefinition app, CancellationToken ct = default) => new(app.Id, app.Slug, await InstallIdAsync(ct));

    /// <summary>
    /// The app's network card address and its agent's key: drawn and made at its first deploy to a server, saved, and kept
    /// from then on (a key that can't be read any more, the encryption keys lost, is made again).
    /// </summary>
    public async Task<(string Mac, string Key)> IdentityAsync(AppDefinition app, CancellationToken ct = default)
    {
        var key = KeyOf(app) ?? "";
        if (ServerNames.IsMac(app.LanMac) && IsKey(key)) return (app.LanMac!, key);
        var mac = ServerNames.IsMac(app.LanMac) ? app.LanMac! : ServerNames.DrawMac();
        if (!IsKey(key)) key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var sealedKey = protector.Protect(key);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.LanMac, mac).SetProperty(a => a.ProtectedAgentKey, sealedKey), ct).InPlainWords();
        (app.LanMac, app.ProtectedAgentKey) = (mac, sealedKey);
        return (mac, key);

        static bool IsKey(string k) => k.Length == 64 && k.All(char.IsAsciiHexDigit);
    }

    /// <summary>The app's agent's key; null when it has none yet (it was never deployed to a server).</summary>
    public string? KeyOf(AppDefinition app) => app.ProtectedAgentKey is { } sealedKey && protector.TryUnprotect(sealedKey) is { Length: > 0 } key ? key : null;

    /// <summary>
    /// The swap for the app's containers on its server, its deploys' outcomes read from the database; a container whose swap
    /// is undone has <paramref name="stopTimeout"/> seconds to stop cleanly.
    /// </summary>
    public ServerSwap SwapFor(IEngineDeploys deploys, ServerAppRef app, Action<string> step, Action<string> line, int stopTimeout = 10) =>
        new(deploys, app, StandsAsync, step, line, stopTimeout);

    // Whether a deploy stands by the container it made: recorded as succeeded, or still under way (its swap has the app until
    // it records how it went, so a Start, Stop or deploy that waited for the app never undoes it meanwhile). One that isn't
    // recorded any more is an old one: it worked, or something has since. One that ended any other way (failed, rolled back,
    // cancelled, cut short by a restart, which start-up records as failed) never found its container to work.
    private async Task<bool> StandsAsync(int deploymentId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var status = await db.Deployments.AsNoTracking().Where(d => d.Id == deploymentId).Select(d => (DeployStatus?)d.Status).FirstOrDefaultAsync(ct);
        return status is null or DeployStatus.Succeeded or DeployStatus.Queued or DeployStatus.Cloning or DeployStatus.Building or DeployStatus.Starting;
    }

    /// <summary>
    /// Removes the app from its server: every container of its there destroyed with its volumes (on a server the data lives
    /// in them), and its templates deleted. What went, for the log; nothing for an app on this host. Without
    /// <paramref name="withVolumes"/>, one whose containers hold volumes there is refused before anything goes (an
    /// <see cref="InvalidOperationException"/>).
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveAsync(AppDefinition app, bool withVolumes = true, Action<string>? line = null, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return [];
        return await SwapFor(deploys, await RefAsync(app, ct), _ => { }, line ?? (_ => { })).RemoveAsync(withVolumes, ct);
    }

    /// <summary>
    /// Removes the app from its server with its databases there (a restore's Replace, whose deploy makes them all again): every
    /// container of the app's and of its databases' destroyed with its volumes, and their templates deleted. What went.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveAllAsync(AppDefinition app, Action<string>? line = null, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return [];
        var r = await RefAsync(app, ct);
        var gone = new List<string>();
        foreach (var member in new string?[] { null, "postgres", "redis" })
            gone.AddRange(await SwapFor(deploys, r with { Member = member }, _ => { }, line ?? (_ => { })).RemoveAsync(true, ct));
        return gone;
    }

    /// <summary>Whether the app has any container on its server (its own, its databases', or one set aside), read now.</summary>
    public async Task<bool> AnyThereAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return false;
        var r = await RefAsync(app, ct);
        foreach (var member in new string?[] { null, "postgres", "redis", ServerNames.Aside })
            if ((await deploys.ContainersAsync(r with { Member = member }, ct)).Count > 0) return true;
        return false;
    }

    /// <summary>
    /// A restore's Replace of an app on a server: every container of the app's there and of its databases', stopped
    /// (cleanly) and set aside (<see cref="IEngineDeploys.SetAsideAsync"/>), with their data, until the restored app works
    /// (<see cref="DropAsideAsync"/>) or its restore fails (<see cref="BringBackAsync"/>). What was set aside, for the log.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetAsideAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return [];
        var r = await RefAsync(app, ct);
        var said = new List<string>();
        foreach (var member in new string?[] { null, "postgres", "redis" })
            foreach (var c in await deploys.ContainersAsync(r with { Member = member }, ct))
            {
                await deploys.SetAsideAsync(r with { Member = member }, c.Vmid, member is null ? StopTimeout(app) : 60, ct);
                said.Add($"{c.Name} ({c.Vmid.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
            }
        return said;
    }

    /// <summary>
    /// The containers a restore's Replace set aside (<see cref="SetAsideAsync"/>) destroyed, with their volumes: the restored
    /// app works. What went, for the log.
    /// </summary>
    public async Task<IReadOnlyList<string>> DropAsideAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return [];
        return await SwapFor(deploys, await RefAsync(app, ct) with { Member = ServerNames.Aside }, _ => { }, _ => { }).RemoveAsync(true, ct);
    }

    /// <summary>
    /// A restore's Replace that failed: what its deploy made of the app there goes (<paramref name="deployed"/>: its
    /// containers and its databases', with their volumes; everything the app had there was set aside before it), and what
    /// was set aside (<see cref="SetAsideAsync"/>) comes back as it was, its databases started before the app when they ran.
    /// With <paramref name="appStopped"/> (the restored app is meant stopped), the app's own containers stay stopped and
    /// don't start when the server boots; its databases run as they did. What was brought back, for the log; nothing when
    /// nothing was set aside.
    /// </summary>
    public async Task<IReadOnlyList<string>> BringBackAsync(AppDefinition app, bool deployed, Action<string>? line = null, CancellationToken ct = default,
        bool appStopped = false)
    {
        if (Of(app) is not { Deploys: var deploys }) return [];
        var r = await RefAsync(app, ct);
        var aside = await deploys.ContainersAsync(r with { Member = ServerNames.Aside }, ct);
        if (aside.Count == 0) return [];
        if (deployed)
            foreach (var gone in await RemoveAllAsync(app, null, ct)) line?.Invoke($"What the restore made goes: {gone}.");
        var back = new List<(ServerContainer Container, bool Ran)>();
        foreach (var c in aside) back.Add(await deploys.BringBackAsync(r, c.Vmid, ct));
        var started = new HashSet<int>();
        foreach (var (c, _) in back.Where(b => b.Ran).OrderBy(b => b.Container.Labels.ContainsKey(ServerNames.MemberLabel) ? 0 : 1))
        {
            var member = c.Labels.GetValueOrDefault(ServerNames.MemberLabel);
            if (member is null && appStopped) continue;
            await deploys.StartAsync(r with { Member = member }, c.Vmid, ct);
            started.Add(c.Vmid);
        }
        if (appStopped)
            foreach (var (c, _) in back.Where(b => !b.Container.Labels.ContainsKey(ServerNames.MemberLabel)))
                await deploys.RenameAsync(r, c.Vmid, c.Name, startsAtBoot: false, ct);
        return [.. back.Select(b => $"{b.Container.Name} ({b.Container.Vmid.ToString(System.Globalization.CultureInfo.InvariantCulture)}){(started.Contains(b.Container.Vmid) ? ", started" : "")}")];
    }

    /// <summary>
    /// Whether the app's containers on its server hold volumes (its data, which goes with them); false for an app on this
    /// host, and when its server can't be read now (its removal reads them again, and refuses then).
    /// </summary>
    public async Task<bool> HoldsVolumesAsync(AppDefinition app, CancellationToken ct = default)
    {
        try
        {
            if (Of(app) is not { Deploys: var deploys }) return false;
            return (await deploys.ContainersAsync(await RefAsync(app, ct), ct)).Any(c => c.Volumes.Count > 0);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the app's container with its name on its server is one a deploy kept stopped because it failed its checks
    /// (an app's first container there, or a later one whose container before never worked either), with nothing that
    /// worked to go back to: the deploy that made each of the app's containers there is recorded as one that didn't work.
    /// Nothing but a person (or the next deploy) starts such a container: the keep-running check doesn't, and nor does a
    /// swap's way back (<see cref="ServerSwap"/>).
    /// </summary>
    public async Task<bool> NeverWorkedAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return false;
        var all = await deploys.ContainersAsync(await RefAsync(app, ct), ct);
        if (!all.Any(c => c.Name == ServerNames.Current(app.Slug)) || all.Any(c => c.Deployment is null)) return false;
        var made = all.Select(c => c.Deployment!.Value).Distinct().ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var failed = await db.Deployments.AsNoTracking()
            .Where(d => d.AppId == app.Id && made.Contains(d.Id) && (d.Status == DeployStatus.Failed || d.Status == DeployStatus.RolledBack || d.Status == DeployStatus.Cancelled))
            .Select(d => d.Id).ToListAsync(ct);
        return made.All(failed.Contains);
    }

    /// <summary>
    /// The keep-running check's look at an app on a server: its container with the app's name there, read now (whether it
    /// runs); null when it has none.
    /// </summary>
    public async Task<ServerContainer?> CurrentAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return null;
        var current = ServerNames.Current(app.Slug);
        return (await deploys.ContainersAsync(await RefAsync(app, ct), ct)).Where(c => c.Name == current).OrderByDescending(c => c.Volumes.Count).FirstOrDefault();
    }

    /// <summary>
    /// The keep-running check's try for an app on a server: under the app's lock, whatever a cut-short swap left is
    /// settled, and its container started. Busy when something else has the app (a deploy's swap), or when
    /// <paramref name="unwanted"/> says, under the lock, that it isn't meant to run any more.
    /// </summary>
    public async Task<(bool Busy, string? Error)> StartAsync(AppDefinition app, Func<Task<bool>>? unwanted = null, Action<string>? line = null,
        CancellationToken ct = default)
    {
        using var held = await locks.TryAcquireAsync(app.Id);
        if (held is null) return (true, null);
        if (unwanted is not null && await unwanted()) return (true, null);
        var (found, error) = await PowerAsync(app, Services.ContainerAction.Start, 0, line, ct);
        return (false, found ? error : $"{app.Name} has no container on its server.");
    }

    /// <summary>
    /// A person's Start, Stop or Restart of an app on a server, under the app's lock, which the caller holds: whatever a
    /// cut-short swap left is settled first, then its container there is started (it starts when the server boots from then
    /// on), stopped cleanly within <paramref name="stopSeconds"/> (and not started at boot), or both. Found is false when the
    /// app has no container there; the error, in the server's words, when it refused.
    /// </summary>
    public async Task<(bool Found, string? Error)> PowerAsync(AppDefinition app, Services.ContainerAction action, int stopSeconds, Action<string>? line = null,
        CancellationToken ct = default)
    {
        try
        {
            if (Of(app) is not { Deploys: var deploys }) return (false, null);
            var r = await RefAsync(app, ct);
            // A restore's Replace that Gitberth stopped in the middle left containers set aside: finished first.
            foreach (var said in await SettleAsideAsync(app, ct)) line?.Invoke(said);
            var settled = await SwapFor(deploys, r, _ => { }, line ?? (_ => { }), StopTimeout(app)).SettleAsync(ct);
            if (settled.Current is not { } current) return (false, null);
            // A move's or a save's copy that Gitberth's restart cut short left it held: its app runs at its next start again.
            if (current.Held && action is not Services.ContainerAction.Stop)
            {
                if (current.Running) await deploys.StopAsync(r, current.Vmid, StopTimeout(app), ct);
                await deploys.HoldAsync(r, current.Vmid, null, ct);
                current = current with { Running = false, Held = false };
                line?.Invoke($"{current.Name} was held by a copy of its files that didn't finish: its app runs again.");
            }
            // Its databases there run whenever it's started: one that's stopped starts first (they're never stopped with it).
            // Which it has, from the server's kept list; whether each runs, read now.
            if (action is not Services.ContainerAction.Stop)
                foreach (var member in (await DatabasesAsync(app, ct)).Select(d => d.Labels.GetValueOrDefault(ServerNames.MemberLabel)).OfType<string>().Distinct(StringComparer.Ordinal))
                    foreach (var database in (await deploys.ContainersAsync(r with { Member = member }, ct)).Where(c => !c.Running))
                    {
                        line?.Invoke($"Starting its database {database.Name} ({database.Vmid.ToString(System.Globalization.CultureInfo.InvariantCulture)}) first.");
                        await deploys.StartAsync(r with { Member = member }, database.Vmid, ct);
                    }
            if (action is Services.ContainerAction.Stop or Services.ContainerAction.Restart)
            {
                await deploys.StopAsync(r, current.Vmid, Math.Max(1, stopSeconds), ct);
                if (action == Services.ContainerAction.Stop)
                {
                    await deploys.RenameAsync(r, current.Vmid, current.Name, startsAtBoot: false, ct);
                    return (true, null);
                }
                current = current with { Running = false };
            }
            if (!current.Running) await deploys.StartAsync(r, current.Vmid, ct);
            await deploys.RenameAsync(r, current.Vmid, current.Name, startsAtBoot: true, ct);
            return (true, null);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException)
        {
            return (true, ex.Message);
        }
    }

    /// <summary>
    /// The app's container on its server as its engine lists it, with its address and the ports it's known to listen on,
    /// from the list kept while its events are followed (a minute old at most); null for an app on this host, or one with no
    /// container there. Found by its labels (this install's, this app's) and its name, never by its name alone.
    /// </summary>
    public async Task<NetworkContainer?> ContainerAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (!app.OnServer) return null;
        IEngine engine;
        try
        {
            engine = engines.For(app);
        }
        catch (EngineMissingException)
        {
            return null;
        }
        var install = await InstallIdAsync(ct);
        return ContainerOf(await engine.Containers.ListWithNetworksAsync(ContainerSnapshot.Followed, ct), app, install);
    }

    /// <summary>
    /// The app's databases' containers on its server (Settings › Databases), as its engine lists them (the list kept while
    /// its events are followed, so no call is made): by their labels, this install's, this app's and a database's. None for
    /// an app on this host, or one whose server isn't in Settings › Engines any more.
    /// </summary>
    public async Task<IReadOnlyList<NetworkContainer>> DatabasesAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (!app.OnServer) return [];
        IEngine engine;
        try
        {
            engine = engines.For(app);
        }
        catch (EngineMissingException)
        {
            return [];
        }
        var install = await InstallIdAsync(ct);
        if (install.Length == 0) return [];
        var id = app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return [.. (await engine.Containers.ListWithNetworksAsync(ContainerSnapshot.Followed, ct))
            .Where(c => c.Labels.GetValueOrDefault(ServerNames.InstallLabel) == install && c.Labels.GetValueOrDefault(ServerNames.AppLabel) == id
                && c.Labels.GetValueOrDefault(ServerNames.MemberLabel) is { Length: > 0 } member && member != ServerNames.Aside)];
    }

    /// <summary>
    /// The app's container among a server's (as its engine lists them): by the labels Gitberth gave it (this install's,
    /// this app's) and its name, the app's own or numbered where another of the same name is there; the one that runs
    /// first. Null when it has none there.
    /// </summary>
    public static NetworkContainer? ContainerOf(IEnumerable<NetworkContainer> listed, AppDefinition app, string? installId)
    {
        if (installId is not { Length: > 0 }) return null;
        var r = new ServerAppRef(app.Id, app.Slug, installId);
        var current = ServerNames.Current(app.Slug);
        return listed.Where(c => ServerNames.IsApps(c.Labels, r) && (c.Name == current || IsNumbered(c.Name, current)))
            .OrderByDescending(c => c.Running).FirstOrDefault();

        // Two containers share a host name on the server (another Gitberth's app of the same slug): theirs are numbered.
        static bool IsNumbered(string name, string current) =>
            name.StartsWith(current + "-", StringComparison.Ordinal) && name[(current.Length + 1)..] is { Length: > 0 } n && n.All(char.IsAsciiDigit);
    }

    /// <summary>
    /// The app's container on its server as its engine inspects it, read now (its environment there, its state); null for an
    /// app on this host, and when the container isn't there any more.
    /// </summary>
    public async Task<System.Text.Json.Nodes.JsonObject?> InspectAsync(AppDefinition app, NetworkContainer container, CancellationToken ct = default) =>
        Of(app) is { Engine: var engine } ? await engine.Api.InspectContainerAsync(container.Id, ct) : null;

    /// <summary>When the app's container on its server started, to the second, while it runs; null when it doesn't, or isn't on one.</summary>
    public async Task<DateTime?> StartedAtAsync(AppDefinition app, CancellationToken ct = default) =>
        await ContainerAsync(app, ct) is { Running: true } container && Of(app) is { Engine: var engine } ? await engine.Cli.StartedAtAsync(container.Id, ct) : null;

    /// <summary>Where an app on a server is reached: its container's address on the LAN while it runs; null when it doesn't, or isn't on one.</summary>
    public async Task<string?> AddressAsync(AppDefinition app, CancellationToken ct = default) =>
        await ContainerAsync(app, ct) is { Running: true } c ? AddressOf(c) : null;

    /// <summary>The addresses of the apps on servers that run, by app.</summary>
    public async Task<IReadOnlyDictionary<int, string>> AddressesAsync(IEnumerable<AppDefinition> apps, CancellationToken ct = default)
    {
        var found = new Dictionary<int, string>();
        foreach (var app in apps.Where(a => a.OnServer))
        {
            try
            {
                if (await AddressAsync(app, ct) is { } address) found[app.Id] = address;
            }
            catch (Exception ex) when (ex is EngineException or DockerApiException or HttpRequestException or TimeoutException)
            {
                // A server that doesn't answer: its apps aren't reached for now.
            }
        }
        return found;
    }

    /// <summary>A server container's own address: its first network's.</summary>
    public static string? AddressOf(NetworkContainer c) => c.Networks.Select(n => n.IpAddress).FirstOrDefault(ip => ip is { Length: > 0 });
}

/// <summary>
/// An app's server's deploys face as the engines have it at each call (<see cref="ServerApps.Of"/>): a change in Settings ›
/// Engines makes the server's engine again and lets the old one go, so a deploy, a removal or a start that takes a while
/// goes on with the engine there is now, never one that was let go of. The server's ID is the app's (Settings › Engines
/// refuses to change what would lose its containers while it has apps).
/// </summary>
internal sealed class CurrentDeploys(IEngines engines, AppDefinition onServer) : IEngineDeploys
{
    private IEngineDeploys Now => engines.For(onServer).Deploys ?? throw new InvalidOperationException($"{engines.For(onServer).Name} doesn't run Gitberth's apps.");

    public string Name => Now.Name;

    public string? EnvProblem(string name, string value) => Now.EnvProblem(name, value);

    public Task<string?> WhyNotAppsAsync(CancellationToken ct = default) => Now.WhyNotAppsAsync(ct);

    public Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default) => Now.ShipAsync(app, archive, fileName, ct);

    public Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default) => Now.TemplatesAsync(app, ct);

    public Task<IReadOnlyList<string>> InstallTemplatesAsync(string installId, CancellationToken ct = default) => Now.InstallTemplatesAsync(installId, ct);

    public Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default) => Now.DeleteTemplateAsync(app, template, ct);

    public Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default) => Now.ContainersAsync(app, ct);

    public Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default) => Now.CreateAsync(app, spec, ct);

    public Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => Now.StartAsync(app, vmid, ct);

    public Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default) => Now.StopAsync(app, vmid, timeoutSeconds, ct);

    public Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default) => Now.MoveVolumeAsync(app, from, key, to, ct);

    public Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default) =>
        Now.AddVolumesAsync(app, vmid, volumes, ct);

    public Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default) => Now.RenameAsync(app, vmid, name, startsAtBoot, ct);

    public Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default) => Now.DestroyAsync(app, vmid, withVolumes, ct);

    public Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => Now.AddressAsync(app, vmid, ct);

    public Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => Now.RunningAsync(app, vmid, ct);

    public Task<Stream> ReadFilesAsync(ServerAppRef app, int vmid, string path, bool pauseApp, CancellationToken ct = default) =>
        Now.ReadFilesAsync(app, vmid, path, pauseApp, ct);

    public Task WriteFilesAsync(ServerAppRef app, int vmid, string path, Stream tar, CancellationToken ct = default) => Now.WriteFilesAsync(app, vmid, path, tar, ct);

    public Task LetStartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => Now.LetStartAsync(app, vmid, ct);

    public Task<bool> HoldAsync(ServerAppRef app, int vmid, int? heldFor, CancellationToken ct = default) => Now.HoldAsync(app, vmid, heldFor, ct);

    public Task SetAsideAsync(ServerAppRef app, int vmid, int stopSeconds, CancellationToken ct = default) => Now.SetAsideAsync(app, vmid, stopSeconds, ct);

    public Task<(ServerContainer Container, bool Ran)> BringBackAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => Now.BringBackAsync(app, vmid, ct);

    public Task<Backup.ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
        Stream? stdout, CancellationToken ct = default) =>
        Now.ExecAsync(app, vmid, command, env, stdin, stdout, ct);
}
