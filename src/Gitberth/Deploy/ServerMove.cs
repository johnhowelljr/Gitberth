using System.Globalization;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Engines;
using Gitberth.Network;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>What moving an app to a server would do, said before anything does, and what keeps it here.</summary>
/// <param name="Servers">The servers in Settings › Engines that run Gitberth's apps, by ID and name.</param>
/// <param name="ServerId">The server it would go to; null when none is picked (or there's none).</param>
/// <param name="Happens">What happens, a sentence each, in order.</param>
/// <param name="Refused">Why it can't move now, a sentence each; empty when it can.</param>
public sealed record MovePlan(string App, IReadOnlyList<(string Id, string Name)> Servers, string? ServerId, string? Server, IReadOnlyList<string> Happens,
    IReadOnlyList<string> Refused)
{
    public bool CanMove => Refused.Count == 0 && ServerId is not null;

    /// <summary>Where it runs now: this host, or its server's name.</summary>
    public string From { get; init; } = ServerMove.ThisHost;
}

/// <summary>
/// Moving an app from this host onto a server (Settings › Engines), its data included, as one deploy-like run with its steps
/// in its deploy's log, under the app's lock throughout: the app is stopped here (cleanly), its container is made on the
/// server held (its agent starts nothing of it), its volumes' files are read here and go in, its Postgres database is
/// dumped here straight into a Postgres of its own there and its Redis's files follow it, and it starts there and passes
/// its checks (<see cref="DeployPipeline.RunAsync"/> with <see cref="DeployRequest.Moving"/>). Only then is the app's row
/// switched to the server, and its container, volumes and databases here removed (its previews too: they come back on
/// the server at their next commit). If anything fails before the switch, the app stays here, started again as it was,
/// and whatever was made on the server goes. Its domains follow it: they're routed to its new address once it's switched.
/// </summary>
public sealed partial class ServerMove(IDbContextFactory<GitberthDb> dbFactory, IEngines engines, DeployPipeline pipeline, ServerApps servers, AppLocks locks,
    SecretProtector protector, LiveLogHub hub, GitberthOptions options, ILogger<ServerMove> logger, Databases.DatabaseService? databases = null,
    IAgentKeys? keys = null, ActivityLog? activity = null, Audit.AuditLog? audit = null, Domains.DomainService? domains = null,
    Previews.PreviewService? previews = null, Lazy<PortChanger>? changer = null, Images.ImageService? images = null, Lazy<HostPortMap>? hostPorts = null)
{
    /// <summary>What it asks of this host; tests give a stand-in.</summary>
    internal IMoveHere Here { get; set; } = new HomeMoveHere(engines.Home, options, changer, images);

    /// <summary>The data its deploy puts in (<see cref="MoveFill"/>); tests give a stand-in.</summary>
    internal Func<IServerFill, IServerFill> Fill { get; set; } = fill => fill;

    /// <summary>Whether the app is moving now (its run hasn't ended: it may still be switching, or going back).</summary>
    public bool IsMoving(int appId) => servers.MovingTo(appId) is not null;

    /// <summary>The servers an app can move to: those in Settings › Engines that run Gitberth's apps.</summary>
    public IReadOnlyList<IEngine> Servers() =>
        [.. engines.All.Where(e => !ReferenceEquals(e, engines.Home) && e.Id != HomeEngine.HomeId && e.Deploys is not null)];

    // Everything a move reads before it starts: the app as it runs here and as it is to run there, and what keeps it here.
    // Image: what its deploy ships, by a name (a build can't start FROM an image ID); TagFrom: the image it runs, by its ID,
    // which takes that name first when no name of it says it now (its tag has moved on since it was made).
    private sealed record Read(AppDefinition Row, AppDefinition Moved, IEngine? Server, string? Image, JsonObject? Inspect, ContainerSettings? Settings,
        IReadOnlyList<ManagedDatabase> Databases, IReadOnlyList<int> Previews, IReadOnlyList<string> Refused, string? TagFrom = null);

    /// <summary>What moving the app to the server would do, and why it can't now; nothing changes.</summary>
    public async Task<MovePlan> PlanAsync(int appId, string? engineId = null, CancellationToken ct = default)
    {
        // An app on a server moves back to this host, or to another server.
        if (await OnServerAsync(appId, ct)) return await PlanFromAsync(appId, engineId, ct);
        var r = await ReadAsync(appId, engineId, ct);
        var all = Servers().Select(s => (s.Id, s.Name)).ToList();
        if (r.Server is not { } server) return new MovePlan(r.Row.Name, all, null, null, [], r.Refused);
        var on = server.Name;
        var happens = new List<string>
        {
            $"{r.Row.Name} is down while its data is copied: it's stopped here (cleanly), its container is made on {on}, its data goes in, and it starts there once its checks pass.",
            $"It gets its own address on your LAN there, and the address it has here{Published(r.Row)} stops answering.",
        };
        if (r.Row.Domains.Count > 0)
            happens.Add($"Its domains follow it: {string.Join(", ", r.Row.Domains.Select(d => d.Hostname).Order(StringComparer.Ordinal))} lead to its new address once it works there.");
        if (r.Databases.Count > 0)
            happens.Add($"Its databases become containers of its own on {on}, with their data: {string.Join(", ", r.Databases.Select(d => d.Kind == DatabaseKind.Redis ? "its Redis" : $"its Postgres database {d.Name}"))}.");
        if (r.Previews.Count > 0)
            happens.Add(r.Previews.Count == 1 ? $"Its preview is removed, and comes back on {on} at its next commit."
                : $"Its {r.Previews.Count} previews are removed, and come back on {on} at their next commit.");
        happens.Add($"Once it works there, its container{(Volumes(r).Count > 0 ? ", its volumes" : "")}{(r.Databases.Count > 0 ? " and its databases" : "")} here are removed. "
            + $"If anything fails before that, it stays here and starts again as it was, and what was made on {on} goes.");
        return new MovePlan(r.Row.Name, all, server.Id, on, happens, r.Refused);
    }

    /// <summary>
    /// Starts moving the app to the server, in the background (closing the page doesn't stop it): its deploy's ID, whose log
    /// follows the move. What keeps it here is refused before anything happens (an <see cref="InvalidOperationException"/>).
    /// </summary>
    public async Task<int> StartAsync(int appId, string engineId, CancellationToken ct = default)
    {
        string? image;
        if (await OnServerAsync(appId, ct))
        {
            var f = await ReadFromAsync(appId, engineId, ct);
            if (f.Refused.Count > 0 || f.To is null) throw new InvalidOperationException(f.Refused.FirstOrDefault() ?? "It can't move now.");
            image = f.Image;
        }
        else
        {
            var r = await ReadAsync(appId, engineId, ct);
            if (r.Refused.Count > 0 || r.Server is null) throw new InvalidOperationException(r.Refused.FirstOrDefault() ?? "It can't move now.");
            image = r.Image;
        }
        int id;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // As whoever asked, as a deploy they queue is.
            var dep = new Deployment { AppId = appId, Trigger = DeployTrigger.Manual, ImageTag = image, RequestedBy = Audit.AuditActors.Format(Audit.AuditScope.Current) };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync(ct);
            id = dep.Id;
        }
        // As whoever asked: the run carries their audit actor with it.
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(appId, engineId, id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Moving app {AppId} to {Server} failed unexpectedly", appId, engineId);
            }
        });
        return id;
    }

    /// <summary>
    /// Moves the app now, under its lock, waited for (<see cref="StartAsync"/>'s run, and tests), as its deploy
    /// <paramref name="deploymentId"/> (queued): whether it runs on the server now.
    /// </summary>
    internal async Task<bool> RunAsync(int appId, string engineId, int deploymentId)
    {
        var path = DeployPaths.LogFile(options, deploymentId);
        using var held = await locks.AcquireAsync(appId);
        // The deploy's own steps take the app's lock: inside this run, they have it already.
        using var inside = locks.Inside(appId);
        // An app on a server moves from there (back to this host, or to another server).
        if (await OnServerAsync(appId, CancellationToken.None)) return await RunFromAsync(appId, engineId, deploymentId, path);
        Read r;
        try
        {
            // Read again under the lock: a deploy, a stop or a deletion that came meanwhile goes first, and keeps it here.
            r = await ReadAsync(appId, engineId, CancellationToken.None, own: deploymentId);
            if (r.Refused.Count > 0 || r.Server is null) throw new InvalidOperationException(r.Refused.FirstOrDefault() ?? "It can't move now.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using (var log = new DeployLog(path, new LiveLog(), [])) log.Step($"Not moved: {ex.Message}");
            await EndedAsync(deploymentId, ex.Message);
            return false;
        }
        var app = r.Row;
        var server = r.Server!;
        var on = server.Name;
        var container = app.ContainerName;
        using var moving = servers.Moving(app.Id, server.Id);
        // Noted while it runs: a restart that cuts it short has what it made there cleared at Gitberth's start.
        await NoteMoveAsync(app.Id, new MoveNote(server.Id, []));
        using var agentKeys = keys?.Moving(app.Id, server.Id);
        var redis = r.Databases.FirstOrDefault(d => d.Kind == DatabaseKind.Redis);
        var redisRan = false;
        var ok = false;
        string? error = null;
        try
        {
            using (var log = new DeployLog(path, hub.Open(deploymentId), []))
            {
                log.Step($"Moving {app.Name} from this host to {on}: it's down while its data is copied");
                // Anything of it there is what a move cut short (Gitberth stopped in the middle) left: it goes, so nothing is mixed in.
                foreach (var gone in await servers.RemoveAllAsync(r.Moved))
                    log.Line($"Left on {on} by a move that didn't finish, gone first: {gone}.");
                if (r.TagFrom is { } id)
                {
                    // The image it runs isn't what its name says any more: it ships by a name of its own.
                    if (await Here.TagAsync(id, r.Image!, CancellationToken.None) is { } untagged) throw new InvalidOperationException(untagged);
                    log.Line($"The image it runs here is shipped as {r.Image}.");
                }
                log.Step($"Stopping it here ({container}), cleanly");
                await Here.StopAsync(container, ServerApps.StopTimeout(app), CancellationToken.None);
                if (redis is not null && await Here.RunningAsync(redis.Server, CancellationToken.None))
                {
                    log.Line($"Stopping its Redis here ({redis.Server}) too, so its files are read as they last were.");
                    await Here.StopAsync(redis.Server, 60, CancellationToken.None);
                    redisRan = true;
                }
                log.Line($"Its container on {on} is made held: Gitberth's agent starts nothing of it until its data from here is in.");
            }
            var fill = new MoveFill(Here, container, Volumes(r), redis?.Server, await PostgresAsync(r, CancellationToken.None));
            using (servers.FillNextDeploy(app.Id, Fill(fill)))
                await pipeline.RunAsync(new DeployRequest(app.Id, deploymentId, Build: false, Image: r.Image, Moving: r.Moved), CancellationToken.None);
            Deployment? dep;
            await using (var db = await dbFactory.CreateDbContextAsync())
                dep = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deploymentId);
            if (dep?.Status != DeployStatus.Succeeded) throw new InvalidOperationException(dep?.Error ?? "Its deploy there didn't work.");
            await SwitchAsync(r, server);
            ok = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "Moving {App} to {Server} failed", app.Slug, on);
        }
        using var after = new DeployLog(path, new LiveLog(), []);
        if (ok)
        {
            await AfterAsync(r, server, after);
            await ForgetMoveAsync(app.Id);
            return true;
        }
        // It stays here: what was made there goes, and it starts again as it was.
        await BackAsync(r, server, redisRan, error!, after);
        await ForgetMoveAsync(app.Id);
        await EndedAsync(deploymentId, error!);
        hub.Close(deploymentId);
        return false;
    }

    // A move's run that didn't work: its deploy failed, with why (one that failed already keeps its own words; one that worked
    // there before the switch failed is a failed move).
    private async Task EndedAsync(int deploymentId, string error)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Deployments.Where(d => d.Id == deploymentId && d.Status != DeployStatus.Failed && d.Status != DeployStatus.Cancelled && d.Status != DeployStatus.RolledBack)
            .ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Status, DeployStatus.Failed).SetProperty(d => d.Error, error).SetProperty(d => d.FinishedAt, DateTime.UtcNow)).InPlainWords();
    }

    // The switch: its row runs on the server from now on (an image app's settings as they ran there), its databases are its
    // own containers there.
    private async Task SwitchAsync(Read r, IEngine server)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = await db.Apps.Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).AsSplitQuery().FirstAsync(a => a.Id == r.Row.Id);
        if (!row.Deployed && r.Settings is { } settings)
        {
            GitAppSettings.Apply(row, settings, ServerRules.Carried, protector);
            // Its web port as its deploy there had it.
            foreach (var p in row.Ports) p.IsWeb = r.Moved.Ports.Any(m => m.IsWeb && m.ContainerPort == p.ContainerPort && m.Protocol == p.Protocol);
            row.ImageRef ??= r.Moved.ImageRef;
            row.UpdatePolicy = r.Moved.UpdatePolicy;
        }
        row.EngineId = server.Id;
        row.CurrentImage = r.Image;
        row.ContainerId = null;
        row.ConfigChangePending = false;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        if (databases is not null) await databases.MovedToServerAsync(row.Id, row.Slug);
    }

    // Once it works there and its row says so: what it had here goes, its previews too, and its domains are routed to it.
    private async Task AfterAsync(Read r, IEngine server, DeployLog log)
    {
        var app = r.Row;
        log.Step($"{app.Name} runs on {server.Name} now: removing what it had here");
        string? address = null;
        try
        {
            AppDefinition row;
            await using (var db = await dbFactory.CreateDbContextAsync())
                row = await db.Apps.AsNoTracking().FirstAsync(a => a.Id == app.Id);
            if (servers.Of(row) is { Deploys: var deploys })
            {
                var mine = await servers.RefAsync(row);
                if ((await deploys.ContainersAsync(mine)).FirstOrDefault(c => c.Name == ServerNames.Current(row.Slug)) is { } current)
                    address = await deploys.AddressAsync(mine, current.Vmid);
            }
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            log.Line($"warning: its address there couldn't be read now: {ex.Message}");
        }
        Said(log, await Safely(() => Here.RemoveAsync(app.ContainerName, CancellationToken.None)), $"Its container here ({app.ContainerName}) is gone.");
        foreach (var volume in HereVolumes(r))
            Said(log, await Safely(() => Here.RemoveVolumeAsync(volume, CancellationToken.None)), $"Its volume here ({volume}) is gone.");
        foreach (var row in r.Databases)
        {
            var what = row.Kind == DatabaseKind.Redis ? $"Its Redis here ({row.Server})" : $"Its Postgres database here ({row.Name} on {row.Server})";
            try
            {
                Said(log, databases is null ? "Gitberth can't reach its databases from here." : await databases.LetGoHereAsync(row), $"{what} is gone.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Said(log, ex.Message, "");
            }
        }
        foreach (var preview in r.Previews)
        {
            try
            {
                if (previews is not null) await previews.RemoveAsync(preview);
                log.Line($"Its preview (app {preview.ToString(CultureInfo.InvariantCulture)}) is removed: it comes back on {server.Name} at its next commit.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line($"warning: its preview (app {preview.ToString(CultureInfo.InvariantCulture)}) couldn't be removed: {ex.Message}");
            }
        }
        if (domains is not null && app.Domains.Count > 0)
        {
            try
            {
                var report = await domains.SyncAsync();
                foreach (var note in report.Notes.Where(n => n.Problem)) log.Line("warning: " + note.Text);
                log.Line($"Its domains lead to {address ?? "its address there"} now: {string.Join(", ", app.Domains.Select(d => d.Hostname).Order(StringComparer.Ordinal))}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line("warning: its domains couldn't be routed to it yet: " + ex.Message);
            }
        }
        var at = address is null ? "" : $" It's at {address} now.";
        log.Step($"Moved {app.Name} from this host to {server.Name}.{at}");
        if (activity is not null)
            await activity.AddAsync(app.ContainerName, app.Id, ActivityKind.Deploy, $"Moved from this host to {server.Name}.{at}", ActivityTone.Good);
        audit?.Record(new Audit.AuditEntry("app.moved", $"Moved {app.Name} from this host to {server.Name}.{at}")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes = [new("Runs on", "This host", server.Name), .. address is null ? Array.Empty<Audit.AuditChange>() : [new Audit.AuditChange("Address", null, address)]],
        });
    }

    // A move that didn't work: what was made there goes (its containers, its databases', their templates), the addresses its
    // deploy kept are forgotten, and it starts here again as it was (its Redis too, when it ran).
    private async Task BackAsync(Read r, IEngine server, bool redisRan, string error, DeployLog log)
    {
        var app = r.Row;
        log.Step($"The move didn't work, so {app.Name} stays on this host: {error.TrimEnd('.')}.");
        try
        {
            var gone = await servers.RemoveAllAsync(r.Moved);
            log.Line(gone.Count == 0 ? $"Nothing of it was left on {server.Name}." : $"What was made on {server.Name} goes: {string.Join("; ", gone)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Line($"warning: what was made on {server.Name} couldn't all be removed: {ex.Message}");
        }
        try
        {
            if (databases is not null) await databases.ForgetAddressesAsync(r.Databases.Select(d => d.Id));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't forget the move's database addresses of {App}", app.Slug);
        }
        if (redisRan && r.Databases.FirstOrDefault(d => d.Kind == DatabaseKind.Redis) is { } redis)
            Said(log, await Safely(() => Here.StartAsync(redis.Server, CancellationToken.None)), $"Its Redis here ({redis.Server}) runs again.");
        Said(log, await Safely(() => Here.StartAsync(app.ContainerName, CancellationToken.None)), $"It runs here again ({app.ContainerName}), as it was.");
        if (activity is not null)
            await activity.AddAsync(app.ContainerName, app.Id, ActivityKind.Deploy, $"Couldn't move to {server.Name}: {error.TrimEnd('.')}. It stays on this host, started again as it was.", ActivityTone.Warning);
        audit?.Record(new Audit.AuditEntry("app.moved", $"Couldn't move {app.Name} from this host to {server.Name}: {Audit.AuditLog.Clean(error, 300)?.TrimEnd('.')}. It stays on this host.")
        {
            Outcome = Audit.AuditOutcome.Failed, AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes = [new("Runs on", "This host", "This host")],
        });
    }

    // A step of this host's that went wrong, in its words: never a reason to stop the rest.
    private static async Task<string?> Safely(Func<Task<string?>> step)
    {
        try
        {
            return await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    private static void Said(DeployLog log, string? error, string done)
    {
        if (error is null) log.Line(done);
        else log.Line("warning: " + error);
    }

    // The ports it's published on here, for the dialog: " (port 8080 of this host)".
    private static string Published(AppDefinition app)
    {
        var ports = app.Ports.Where(p => p.HostPort is not null).Select(p => p.HostPort!.Value.ToString(CultureInfo.InvariantCulture)).Distinct().ToList();
        return ports.Count == 0 ? "" : $" (port{(ports.Count == 1 ? "" : "s")} {string.Join(", ", ports)} of this host)";
    }

    // The paths of its volumes, whose files go into its container there.
    private static IReadOnlyList<string> Volumes(Read r) => [.. r.Moved.Volumes.Select(v => v.Target).Distinct(StringComparer.Ordinal)];

    // Its named volumes here, as its container mounts them: they go once it works there.
    private static IReadOnlyList<string> HereVolumes(Read r) =>
        [.. (r.Inspect?["Mounts"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(m => (string?)m["Type"] == "volume" && m["Name"] is JsonValue)
            .Select(m => (string)m["Name"]!).Distinct(StringComparer.Ordinal)];

    // Its Postgres here, read for its own there: this host's server's login, and who the dump is loaded as there.
    private async Task<MoveFill.Postgres?> PostgresAsync(Read r, CancellationToken ct)
    {
        if (r.Databases.FirstOrDefault(d => d.Kind == DatabaseKind.Postgres) is not { } pg || databases is null) return null;
        var login = await databases.HereLoginAsync(pg, ct) ?? throw new InvalidOperationException($"Its Postgres server here ({pg.Server}) can't be used now, so its database can't be read.");
        return new MoveFill.Postgres(login.Container, login.User, login.Password, pg.Name,
            new ServerCopy.Login(pg.Role ?? pg.Name, pg.Name, protector.TryUnprotect(pg.ProtectedPassword)));
    }

    // Whether the app runs on a server now (a move from there), read now.
    private async Task<bool> OnServerAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Apps.AsNoTracking().AnyAsync(a => a.Id == appId && a.EngineId != null, ct);
    }

    // What a move reads; own: its own deploy, queued, which isn't another in its way (and it's the move that runs).
    private async Task<Read> ReadAsync(int appId, string? engineId, CancellationToken ct, int? own = null)
    {
        var refused = new List<string>();
        AppDefinition row, moved;
        List<ManagedDatabase> rows;
        List<int> previewIds;
        List<string> environments;
        bool busy;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            IQueryable<AppDefinition> Query() => db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).Include(a => a.Domains).AsSplitQuery();
            row = await Query().FirstOrDefaultAsync(a => a.Id == appId, ct) ?? throw new InvalidOperationException("That app doesn't exist any more.");
            // The app as its move's deploy takes it: read again, so it's an instance of its own.
            moved = await Query().FirstAsync(a => a.Id == appId, ct);
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == appId).OrderBy(d => d.Id).ToListAsync(ct);
            previewIds = await db.Apps.AsNoTracking().Where(a => a.ParentAppId == appId).Select(a => a.Id).ToListAsync(ct);
            // Its environments that last aren't made again where it goes (its previews are, at their next commit).
            environments = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == appId && p.Kind == PreviewKind.Environment && p.Environment != null)
                .Select(p => p.Environment!).ToListAsync(ct);
            busy = await db.Deployments.AnyAsync(d => d.AppId == appId && d.Id != own
                && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
        }
        var all = Servers();
        var server = engineId is null ? all.Count == 1 ? all[0] : null : all.FirstOrDefault(s => s.Id == engineId);
        if (all.Count == 0) refused.Add("There's no server in Settings › Engines that runs Gitberth's apps to move it to.");
        else if (engineId is not null && server is null) refused.Add($"There's no server {engineId} in Settings › Engines that runs Gitberth's apps.");
        if (row.OnServer)
        {
            refused.Add($"{row.Name} runs on {servers.ServerName(row)} already.");
            return new Read(row, moved, server, null, null, null, rows, previewIds, refused);
        }
        if (row.IsPreview) refused.Add($"{row.Name} is a preview: it moves with its app, which makes it again on the server at its next commit.");
        if (environments.Count > 0)
            refused.Add($"{row.Name} has environments ({string.Join(", ", environments.Order(StringComparer.Ordinal))}): remove them first, then move it, and add them again after. They don't move with it.");
        if (servers.MovingTo(appId) is not null && own is null) refused.Add($"{row.Name} is moving already.");
        if (busy) refused.Add($"A deploy of {row.Name} is under way: wait for it to end, then move it.");
        if (row.DesiredState != DesiredState.Running) refused.Add($"{row.Name} is stopped: start it first, so the move can check that it works there.");
        if (rows.FirstOrDefault(d => !d.Created) is { } taken)
            refused.Add($"Its database {taken.Name} was taken over, not made by Gitberth, so Gitberth doesn't move it: let go of it in Settings › Databases first.");
        if (rows.FirstOrDefault(d => d.Kind == DatabaseKind.Storage) is { } files)
            refused.Add($"It has file storage ({files.Name}), which is for apps on this host: remove it in its Settings › Databases first, then move it.");
        if (rows.FirstOrDefault(d => Databases.MySqlSql.IsMySql(d.Kind)) is { } mysql)
            refused.Add($"It has a {Databases.MySqlSql.Word(mysql.Kind)} database ({mysql.Name}), which is for apps on this host for now: remove it in its Settings › Databases first, then move it.");
        if (rows.FirstOrDefault(d => d.Kind == DatabaseKind.MongoDb) is { } mongo)
            refused.Add($"It has a MongoDB database ({mongo.Name}), which is for apps on this host for now: remove it in its Settings › Databases first, then move it.");
        var inspect = await Here.InspectAsync(row.ContainerName, ct);
        if (inspect is null) refused.Add($"Its container {row.ContainerName} isn't on this host, so there's nothing of it to move.");
        string? image = null, tagFrom = null;
        ContainerSettings? settings = null;
        var on = server?.Name ?? "a server";
        if (!row.Deployed && inspect is not null)
        {
            // An image app: its settings are its container's, read now, and go to its row at the switch. It ships the image it
            // runs: by the name it was made from while that still names it, else by a name of the app's own given to it first.
            var id = (string?)inspect["Image"];
            var named = (string?)inspect["Config"]?["Image"];
            if (named is { Length: > 0 } && id is not null && (string?)(await Here.InspectImageAsync(named, ct))?["Id"] == id) image = named;
            else (image, tagFrom) = ($"{row.ImageRepository}:moved", id);
            var read = ContainerSettingsJson.Read(inspect, id is null ? null : await Here.InspectImageAsync(id, ct));
            // Docker's own host name for it (12 hex digits: its ID's first, or those of the container it was recreated from, whose
            // settings a recreate keeps), or its name: there it's the container's own name.
            if (read.Hostname is { } hostname && read.Domainname is null
                && (hostname.Length == 12 && hostname.All(char.IsAsciiHexDigitLower) || hostname == row.ContainerName || hostname == row.Slug))
                read = read with { Hostname = null };
            // Podman's own defaults, which its inspect gives every container as if they were set (a process limit of 2048, a
            // shared memory size of 65536000 bytes: its "65536k", and open files and processes at 1048576), as Docker's 64 MiB
            // is: not the app's.
            if (await Here.KindAsync(ct) == EngineKind.Podman)
                read = read with
                {
                    Resources = read.Resources.PidsLimit == HomeEngine.PodmanPidsLimit ? read.Resources with { PidsLimit = null } : read.Resources,
                    ShmSizeBytes = read.ShmSizeBytes == HomeEngine.PodmanShmSize ? null : read.ShmSizeBytes,
                    Ulimits = [.. read.Ulimits.Where(u => !HomeEngine.IsPodmansOwnUlimit(u.Name, u.Soft, u.Hard))],
                };
            // As a server takes them (its logs and its init are the agent's, it starts with its server), as New app checks them.
            foreach (var (_, what) in ServerRules.NotCarried(ServerRules.ForServer(read)))
                refused.Add(ServerRules.Refusal(row.Name, what, on, "clear it in its Settings, then move it"));
            if (inspect["NetworkSettings"]?["Networks"] is JsonObject networks && networks.Count > 1)
                refused.Add(ServerRules.Refusal(row.Name, "networks of its own", on, "take it off them in its Network settings, then move it"));
            var provided = rows.Select(d => d.Variable).ToHashSet(StringComparer.OrdinalIgnoreCase);
            settings = ServerRules.ForServer(read) with
            {
                Env = [.. read.Env.Where(e => !e.FromImage && !provided.Contains(e.Key))],
                Ports = [.. read.Ports.Select(p => new PortRule(p.ContainerPort, p.Protocol, PortAccess.Internal)).DistinctBy(p => (p.ContainerPort, p.Protocol))],
            };
            moved.Ports.Clear();
            moved.EnvVars.Clear();
            moved.Volumes.Clear();
            moved.ImageRef = row.ImageRef ?? (string?)inspect["Config"]?["Image"];
            GitAppSettings.Apply(moved, settings, ServerRules.Carried, protector);
            var web = row.Ports.Where(p => p.IsWeb).Select(p => (p.ContainerPort, p.Protocol)).ToHashSet();
            foreach (var p in moved.Ports) p.IsWeb = web.Contains((p.ContainerPort, p.Protocol));
            if (!moved.Ports.Any(p => p.IsWeb) && moved.Ports.FirstOrDefault(p => p.Protocol == "tcp") is { } first) first.IsWeb = true;
        }
        else if (row.Deployed)
        {
            image = row.CurrentImage;
            if (image is null) refused.Add($"{row.Name} hasn't been deployed here yet: deploy it first, then move it.");
        }
        if (server is not null)
        {
            moved.EngineId = server.Id;
            moved.UpdatePolicy = row.UpdatePolicy;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (await pipeline.ServerRefusalAsync(db, moved, null) is { Refused: { } why } && !refused.Contains(why)) refused.Add(why);
        }
        return new Read(row, moved, server, image, inspect, settings, rows, previewIds, refused, tagFrom);
    }

}

/// <summary>What a move asks of this host: the app's container read, stopped, started again, and what it had here let go of. Tests give a stand-in.</summary>
internal interface IMoveHere
{
    /// <summary>This host's engine: Docker, unless it says it's Podman (whose own defaults its inspect gives as if set).</summary>
    Task<EngineKind> KindAsync(CancellationToken ct) => Task.FromResult(EngineKind.Docker);

    Task<JsonObject?> InspectAsync(string container, CancellationToken ct);

    Task<JsonObject?> InspectImageAsync(string image, CancellationToken ct);

    Task<bool> RunningAsync(string container, CancellationToken ct);

    Task StopAsync(string container, int seconds, CancellationToken ct);

    /// <summary>Null when it started (or ran), else why not.</summary>
    Task<string?> StartAsync(string container, CancellationToken ct);

    /// <summary>The image <paramref name="image"/> (an ID) named <paramref name="name"/> too: null when it is, else why not.</summary>
    Task<string?> TagAsync(string image, string name, CancellationToken ct);

    /// <summary>A tar of a path of a stopped container (its volume's files), whose entries start with the path's own name.</summary>
    Task<Stream> FilesAsync(string container, string path, CancellationToken ct);

    Task<Backup.ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdout, CancellationToken ct);

    /// <summary>Null when it's gone, else why not.</summary>
    Task<string?> RemoveAsync(string container, CancellationToken ct);

    /// <summary>Null when it's gone, else why not.</summary>
    Task<string?> RemoveVolumeAsync(string volume, CancellationToken ct);

    /// <summary>Whether this host has a volume by that name.</summary>
    Task<bool> VolumeExistsAsync(string volume, CancellationToken ct);

    /// <summary>
    /// A volume made here, labelled as the app's and as made by the move's deploy <paramref name="deploymentId"/>, and a tar of a
    /// path's files (its entries starting with the path's own name, as an agent reads them) put into it.
    /// </summary>
    Task FillVolumeAsync(string volume, string slug, string path, Stream tar, int deploymentId, CancellationToken ct);

    /// <summary>A command run in a container here, <paramref name="stdin"/> on its standard input.</summary>
    Task<Backup.ExecResult> LoadAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdin, CancellationToken ct);

    /// <summary>The image here, pulled when it isn't: null when it's here, else why not.</summary>
    Task<string?> PullAsync(string image, CancellationToken ct);

    /// <summary>An image app's container made here from its settings and started, through the change engine's checks: null when it works, else why not.</summary>
    Task<string?> CreateAsync(NewContainerRequest request, CancellationToken ct);

    /// <summary>The volumes here that a move made for the app (labelled so), by name.</summary>
    Task<IReadOnlyList<string>> MovedVolumesAsync(string slug, CancellationToken ct);
}

internal sealed class HomeMoveHere(HomeEngine home, GitberthOptions? options = null, Lazy<PortChanger>? changer = null, Images.ImageService? images = null) : IMoveHere
{
    public async Task<bool> VolumeExistsAsync(string volume, CancellationToken ct) =>
        (await home.Backup.ListVolumesAsync(ct)).OfType<JsonObject>().Any(v => (string?)v["Name"] == volume);

    public async Task<IReadOnlyList<string>> MovedVolumesAsync(string slug, CancellationToken ct) =>
        [.. (await home.Backup.ListVolumesAsync(ct)).OfType<JsonObject>()
            .Where(v => v["Labels"] is JsonObject labels && labels[ServerMove.MovedLabel] is not null && (string?)labels["gitberth.app"] == slug)
            .Select(v => (string)v["Name"]!)];

    // Gitberth's own image, which the helpers that read and fill volumes here run.
    private async Task<string> OwnImageAsync(CancellationToken ct) =>
        options?.OwnContainer is { } self && await home.Backup.InspectContainerAsync(self, ct) is { } me && (string?)me["Image"] is { Length: > 0 } own
            ? own : throw new InvalidOperationException("Volumes are read and filled by a helper of Gitberth's own image, and Gitberth isn't running in a container here.");

    private static string HelperName(string kind) =>
        $"{Docker.HostScanHelper.NamePrefix}{kind}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";

    private async Task RemoveQuietlyAsync(string helper)
    {
        try
        {
            await home.Backup.RemoveContainerAsync(helper, force: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Its helper is a container labelled as one: the host scan's tidy-up takes it.
        }
    }

    public async Task FillVolumeAsync(string volume, string slug, string path, Stream tar, int deploymentId, CancellationToken ct)
    {
        // Gitberth's own image fills it, as a restore's helper does: mounted under /move, which its image doesn't have (so
        // nothing of the image is copied into it), at the path's own name, which the tar's entries start with.
        var image = await OwnImageAsync(ct);
        await home.Backup.CreateVolumeAsync(new JsonObject
        {
            ["Name"] = volume,
            ["Labels"] = new JsonObject { ["gitberth.managed"] = "true", ["gitberth.app"] = slug, [ServerMove.MovedLabel] = deploymentId.ToString(CultureInfo.InvariantCulture) },
        }, ct);
        var trimmed = path.TrimEnd('/');
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        var helper = HelperName("move");
        var body = Backup.BackupService.HelperBody(image, $"{volume}:/move/{name}");
        body["Labels"]![Docker.HostScanHelper.Label] = "restore";
        try
        {
            // Through the engine's archive on a helper never started where it keeps owners (Docker); else by tar in the
            // helper, started for it (Podman, whose archive writes beside the mount of a container that isn't running).
            if ((await home.ReadCanAsync(ct)).HasFlag(EngineCan.ArchiveKeepsOwners))
            {
                await home.Backup.CreateContainerAsync(helper, body, ct);
                await home.Backup.PutArchiveAsync(helper, "/move", tar, ct);
            }
            else
            {
                await home.Backup.CreateContainerAsync(helper, Backup.VolumeFiles.Running(body), ct);
                await home.Backup.StartContainerAsync(helper, ct);
                await Backup.VolumeFiles.TarInAsync(home.Backup, helper, "/move", tar, ct);
            }
        }
        finally
        {
            await RemoveQuietlyAsync(helper);
        }
    }

    public Task<Backup.ExecResult> LoadAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdin, CancellationToken ct) =>
        home.Backup.ExecAsync(container, command, env, stdin, Stream.Null, ct);

    public async Task<string?> PullAsync(string image, CancellationToken ct)
    {
        if (await home.Backup.InspectImageAsync(image, ct) is not null) return null;
        if (images is null) return $"{image} isn't on this host, and Gitberth can't pull it from here.";
        var pulled = await images.StartPull(image).Completion;
        return pulled.Ok ? null : $"{image} couldn't be pulled here: {pulled.Message.TrimEnd('.')}.";
    }

    public async Task<string?> CreateAsync(NewContainerRequest request, CancellationToken ct)
    {
        if (changer is null) return "Gitberth can't make containers on this host from here.";
        var plan = await changer.Value.PlanCreateAsync(request, ct);
        if (plan.Blocked is not null || !plan.CanApply) return $"{request.Name} wasn't made here: {(plan.Blocked ?? plan.Verdict.Reason ?? "the change engine refused it").TrimEnd('.')}.";
        var result = await changer.Value.Start(plan).Completion;
        return result.Ok ? null : $"{request.Name} didn't start here: {result.Message.TrimEnd('.')}.";
    }

    public Task<EngineKind> KindAsync(CancellationToken ct) => home.ReadKindAsync(ct);

    public Task<JsonObject?> InspectAsync(string container, CancellationToken ct) => home.Api.InspectContainerAsync(container, ct);

    public Task<JsonObject?> InspectImageAsync(string image, CancellationToken ct) => home.Backup.InspectImageAsync(image, ct);

    public async Task<bool> RunningAsync(string container, CancellationToken ct) =>
        await home.Api.InspectContainerAsync(container, ct) is { } c && c["State"]?["Running"]?.GetValue<bool>() == true;

    public async Task StopAsync(string container, int seconds, CancellationToken ct)
    {
        var r = await home.Cli.StopAsync(container, seconds, ct);
        if (!r.Ok && await RunningAsync(container, ct)) throw new InvalidOperationException($"{container} didn't stop here: {r.ErrorText.Trim()}");
    }

    public async Task<string?> StartAsync(string container, CancellationToken ct)
    {
        var r = await home.Cli.StartAsync(container, ct);
        return r.Ok ? null : $"{container} didn't start here: {r.ErrorText.Trim()}";
    }

    /// <summary>
    /// A path's files in a container here (its entries starting with the path's own name): through the engine's archive
    /// where it keeps owners (Docker); else (Podman, whose archive gives every file the container's own user) the mount at
    /// the path, a volume or a host folder, read by tar in a helper of Gitberth's own image started for it, the helper
    /// removed once the stream is.
    /// </summary>
    public async Task<Stream> FilesAsync(string container, string path, CancellationToken ct)
    {
        if ((await home.ReadCanAsync(ct)).HasFlag(EngineCan.ArchiveKeepsOwners)) return await home.Backup.GetArchiveAsync(container, path, ct);
        var inspect = await home.Backup.InspectContainerAsync(container, ct) ?? throw new InvalidOperationException($"{container} isn't here any more.");
        var at = path.TrimEnd('/');
        var mount = (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(m => ((string?)m["Destination"])?.TrimEnd('/') == at)
            ?? throw new InvalidOperationException($"{container} has no volume or host folder at {path}, so its files there can't be read on this engine.");
        var source = (string?)mount["Type"] == "volume" ? (string?)mount["Name"] : (string?)mount["Source"];
        if (string.IsNullOrEmpty(source)) throw new InvalidOperationException($"{container}'s mount at {path} names no volume or folder.");
        var helper = HelperName("move");
        var body = Backup.VolumeFiles.Running(Backup.BackupService.HelperBody(await OwnImageAsync(ct), $"{source}:{at}:ro"));
        body["Labels"]![Docker.HostScanHelper.Label] = "backup";
        try
        {
            await home.Backup.CreateContainerAsync(helper, body, ct);
            await home.Backup.StartContainerAsync(helper, ct);
        }
        catch
        {
            await RemoveQuietlyAsync(helper);
            throw;
        }
        return Backup.VolumeFiles.TarOut(home.Backup, helper, at, ct, () => new ValueTask(RemoveQuietlyAsync(helper)));
    }

    public async Task<string?> TagAsync(string image, string name, CancellationToken ct)
    {
        var r = await home.Cli.TagAsync(image, name, ct);
        return r.Ok ? null : $"The image it runs couldn't be named {name} here: {r.ErrorText.Trim()}";
    }

    public Task<Backup.ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdout, CancellationToken ct) =>
        home.Backup.ExecAsync(container, command, env, null, stdout, ct);

    public async Task<string?> RemoveAsync(string container, CancellationToken ct)
    {
        var r = await home.Cli.RemoveAsync(container, ct);
        return r.Ok || !await home.Cli.ContainerExistsAsync(container, ct) ? null : $"Docker didn't remove {container}: {r.ErrorText.Trim()}";
    }

    public async Task<string?> RemoveVolumeAsync(string volume, CancellationToken ct)
    {
        var r = await home.Cli.RemoveVolumeAsync(volume, ct);
        return r.Ok || r.ErrorText.Contains("no such volume", StringComparison.OrdinalIgnoreCase) ? null : $"Docker didn't remove the volume {volume}: {r.ErrorText.Trim()}";
    }
}

/// <summary>
/// A move's data for its deploy to the server (<see cref="IServerFill"/>): read from this host as each new container there is
/// ready for it, straight through that container's agent, never kept on the way. Its container and its Redis's are held
/// until their files are in; its Postgres takes this host's database (pg_dump here into pg_restore there, owned by its role)
/// once it answers, before the app's container is made. Nothing of it reaches a log: only what went where.
/// </summary>
internal sealed class MoveFill(IMoveHere here, string container, IReadOnlyList<string> paths, string? redis, MoveFill.Postgres? postgres) : IServerFill
{
    /// <summary>Where the data comes from, as its deploy's log says it.</summary>
    private string _from = "this host";

    // A move from a server's: its data as the move read it there, from its files (null: this host's, read now).
    private Func<string, CancellationToken, Task<Stream>>? _files;
    private Func<CancellationToken, Task<Stream>>? _redis;
    private string? _dump;
    private ServerCopy.Login? _target;

    /// <summary>
    /// A move from a server's data for its deploy to another one: what the move read there (<see cref="ServerMove.Staged"/>),
    /// each part from its file; its Postgres's dump loaded as <paramref name="target"/>.
    /// </summary>
    internal static MoveFill FromFiles(ServerMove.Staged staged, string from, ServerCopy.Login? target) =>
        new(new NoHere(), "", [.. staged.Volumes.Select(v => v.Path)], staged.Redis is null ? null : "redis", null)
        {
            _from = from,
            _files = (path, _) => Task.FromResult<Stream>(File.OpenRead(staged.Volumes.First(v => ServerRules.SamePath(v.Path, path)).File)),
            _redis = staged.Redis is { } file ? _ => Task.FromResult<Stream>(File.OpenRead(file)) : null,
            _dump = staged.Postgres,
            _target = staged.Postgres is null ? null : target,
        };

    /// <summary>Its Postgres database here (its server's container, superuser and password) and who loads it there.</summary>
    internal sealed record Postgres(string Container, string User, string? Password, string Database, ServerCopy.Login Target);

    /// <summary>Where a Redis keeps its files, here and there.</summary>
    internal const string RedisPath = "/data";

    public bool Holds(string? member) => member is null ? paths.Count > 0 : member == "redis" && redis is not null;

    public string StepFor(string? member, string what, string server) => member == "postgres"
        ? $"Copying its Postgres database from {_from} into its own Postgres on {server}, before the app starts"
        : $"Copying its data from {_from} into {what} on {server}, before anything of it starts";

    public string FailedFor(string what) => $"Its data from {_from} couldn't be copied into {what}";

    public async Task<string> PutBackAsync(string? member, IEngineDeploys deploys, ServerAppRef app, ServerContainer made, CancellationToken ct)
    {
        switch (member)
        {
            case null:
            {
                var said = new List<string>();
                // Its volumes as the server has them now (a deploy adds them after it's made).
                made = (await deploys.ContainersAsync(app, ct)).FirstOrDefault(c => c.Vmid == made.Vmid) ?? made;
                foreach (var path in paths)
                {
                    if (!made.Volumes.Any(v => ServerRules.SamePath(v.Path, path)))
                    {
                        said.Add($"{path}: it has no volume there, so its files stay here");
                        continue;
                    }
                    await using (var tar = _files is not null ? await _files(path, ct) : await here.FilesAsync(container, path, ct))
                        await deploys.WriteFilesAsync(app, made.Vmid, Backup.ServerAppFill.Parent(path), tar, ct);
                    said.Add($"{path}: its files are in");
                }
                await deploys.LetStartAsync(app, made.Vmid, ct);
                return (said.Count == 0 ? "It had no files to copy" : string.Join("; ", said)) + ". Its app starts now.";
            }
            case "redis" when redis is not null:
                await using (var tar = _redis is not null ? await _redis(ct) : await here.FilesAsync(redis, RedisPath, ct))
                    await deploys.WriteFilesAsync(app, made.Vmid, Backup.ServerAppFill.Parent(RedisPath), tar, ct);
                await deploys.LetStartAsync(app, made.Vmid, ct);
                return $"Its Redis's files are in {RedisPath}; it starts now.";
            case "postgres" when _dump is { } file && _target is { } target:
            {
                // The dump the move made on the server it comes from, loaded into its own Postgres there.
                var result = await ServerCopy.CopyAsync(async (sink, token) =>
                {
                    await using (var dump = File.OpenRead(file)) await dump.CopyToAsync(sink, token);
                    return new Backup.ExecResult(0, "");
                }, $"its Postgres on {_from}", deploys, app, made.Vmid, target, ct);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "pg_restore failed.");
                return result.Warnings.Count == 0 ? $"Its database {target.Database} is copied." : $"Its database {target.Database} is copied; pg_restore went on past: {result.Warnings[0]}";
            }
            case "postgres" when postgres is { } pg:
            {
                var env = pg.Password is { Length: > 0 } password ? new Dictionary<string, string> { ["PGPASSWORD"] = password } : null;
                var result = await ServerCopy.CopyAsync(
                    (sink, token) => here.ExecAsync(pg.Container, ServerCopy.Dump(new ServerCopy.Login(pg.User, pg.Database, "")), env, sink, token),
                    $"its Postgres server here ({pg.Container})", deploys, app, made.Vmid, pg.Target, ct);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "pg_restore failed.");
                return result.Warnings.Count == 0 ? $"Its database {pg.Database} is copied." : $"Its database {pg.Database} is copied; pg_restore went on past: {result.Warnings[0]}";
            }
            default:
                return "It has nothing of it to copy.";
        }
    }
}

// A move from a server reads nothing of this host's.
internal sealed class NoHere : IMoveHere
{
    private static InvalidOperationException Not() => new("A move from a server reads nothing of this host's.");

    public Task<JsonObject?> InspectAsync(string container, CancellationToken ct) => Task.FromResult<JsonObject?>(null);

    public Task<JsonObject?> InspectImageAsync(string image, CancellationToken ct) => Task.FromResult<JsonObject?>(null);

    public Task<bool> RunningAsync(string container, CancellationToken ct) => Task.FromResult(false);

    public Task StopAsync(string container, int seconds, CancellationToken ct) => throw Not();

    public Task<string?> StartAsync(string container, CancellationToken ct) => throw Not();

    public Task<string?> TagAsync(string image, string name, CancellationToken ct) => throw Not();

    public Task<Stream> FilesAsync(string container, string path, CancellationToken ct) => throw Not();

    public Task<Backup.ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdout, CancellationToken ct) => throw Not();

    public Task<string?> RemoveAsync(string container, CancellationToken ct) => throw Not();

    public Task<string?> RemoveVolumeAsync(string volume, CancellationToken ct) => throw Not();

    public Task<bool> VolumeExistsAsync(string volume, CancellationToken ct) => Task.FromResult(false);

    public Task<IReadOnlyList<string>> MovedVolumesAsync(string slug, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task FillVolumeAsync(string volume, string slug, string path, Stream tar, int deploymentId, CancellationToken ct) => throw Not();

    public Task<Backup.ExecResult> LoadAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdin, CancellationToken ct) => throw Not();

    public Task<string?> PullAsync(string image, CancellationToken ct) => throw Not();

    public Task<string?> CreateAsync(NewContainerRequest request, CancellationToken ct) => throw Not();
}
