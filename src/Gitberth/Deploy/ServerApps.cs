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
    /// Whether the app's container with its name on its server is one its first deploy there kept stopped because it failed
    /// its checks: its deploy is recorded as one that didn't work, the app has no container there to go back to, and no
    /// deploy of the app has ever worked. Nothing but a person (or the next deploy) starts such a container.
    /// </summary>
    public async Task<bool> NeverWorkedAsync(AppDefinition app, CancellationToken ct = default)
    {
        if (Of(app) is not { Deploys: var deploys }) return false;
        var all = await deploys.ContainersAsync(await RefAsync(app, ct), ct);
        if (all.FirstOrDefault(c => c.Name == ServerNames.Current(app.Slug)) is not { Deployment: int made } || all.Count > 1) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var recorded = await db.Deployments.AsNoTracking().Where(d => d.AppId == app.Id && (d.Id == made || d.Status == DeployStatus.Succeeded))
            .Select(d => new { d.Id, d.Status }).ToListAsync(ct);
        return recorded.Any(d => d.Id == made && d.Status is DeployStatus.Failed or DeployStatus.RolledBack or DeployStatus.Cancelled)
            && recorded.All(d => d.Status != DeployStatus.Succeeded);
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
            var settled = await SwapFor(deploys, r, _ => { }, line ?? (_ => { }), StopTimeout(app)).SettleAsync(ct);
            if (settled.Current is not { } current) return (false, null);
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
}
