using System.Globalization;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Network;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// Moving an app from its server (Settings › Engines) back to this host, or onto another server, its data included, as one
/// deploy-like run under the app's lock, as a move from this host is (<see cref="RunAsync"/>): once this host has room for
/// its data, it's stopped on its server, cleanly, and its app doesn't run there again; its data is read there through its
/// agents (its container started held for its files, its Redis's files with Redis paused for that copy, its Postgres
/// dumped) into the move's own folder, never a log; then it's made where it goes with its data in place before it starts.
/// On this host: its volumes made and filled, its Postgres loaded into a database of its own on this host's Postgres
/// server for new databases, its Redis's files in a Redis container of its own, then deployed (a Git app) or made from its
/// settings (an image app). On another server: its deploy there makes its containers held and the data goes in before they
/// start, its network card the app's own (so DHCP may give it the same address). Only then is its row switched and what it
/// had on its server removed; if anything fails before that, it stays there, started again as it was, and what was made goes.
/// </summary>
public sealed partial class ServerMove
{
    /// <summary>This host, as a move's choices name it (its ID is <see cref="HomeEngine.HomeId"/>).</summary>
    public const string ThisHost = "this host";

    // An app on a server as a move from there reads it: its row and the row as it's to run where it goes, its server and its
    // container there, where it goes (this host, or a server), and what keeps it where it is.
    private sealed record From(AppDefinition Row, AppDefinition Moved, IEngine? Old, ServerContainer? Current, string? To, IEngine? ToServer, string? Image,
        IReadOnlyList<ManagedDatabase> Databases, IReadOnlyList<int> Previews, IReadOnlyList<string> Refused, int? HostPort, string? Was = null)
    {
        public bool Home => To == HomeEngine.HomeId;

        public string ToName => Home ? ThisHost : ToServer?.Name ?? To ?? "a server";

        public string OldName => Was ?? Old?.Name ?? Row.EngineId ?? "its server";
    }

    /// <summary>What a move from a server read there, in the move's own folder until it ends: each volume's files by its path, its Redis's, its Postgres's dump.</summary>
    internal sealed record Staged(IReadOnlyList<(string Path, string File)> Volumes, string? Redis, string? Postgres);

    /// <summary>Its server's deploys face as a move from there reads it (tests give one whose agents answer).</summary>
    internal Func<IEngineDeploys, IEngineDeploys> Agents { get; set; } = deploys => deploys;

    /// <summary>A free port of this host for an app's web port (tests give their own; else Gitberth's host ports); null when there's none to give.</summary>
    internal Func<int, string, CancellationToken, Task<int?>>? FreePort { get; set; }

    private async Task<int?> FreePortAsync(int containerPort, string protocol, CancellationToken ct)
    {
        if (FreePort is not null) return await FreePort(containerPort, protocol, ct);
        if (hostPorts is null) return null;
        try
        {
            return await hostPorts.Value.SuggestAsync(containerPort, protocol, null, [], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "No free port of this host for port {Port}", containerPort);
            return null;
        }
    }

    // What a move from a server reads; own: its own deploy, queued.
    private async Task<From> ReadFromAsync(int appId, string? engineId, CancellationToken ct, int? own = null)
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
            moved = await Query().FirstAsync(a => a.Id == appId, ct);
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == appId).OrderBy(d => d.Id).ToListAsync(ct);
            previewIds = await db.Apps.AsNoTracking().Where(a => a.ParentAppId == appId).Select(a => a.Id).ToListAsync(ct);
            // Its environments that last aren't made again where it goes (its previews are, at their next commit).
            environments = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == appId && p.Kind == PreviewKind.Environment && p.Environment != null)
                .Select(p => p.Environment!).ToListAsync(ct);
            busy = await db.Deployments.AnyAsync(d => d.AppId == appId && d.Id != own
                && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
        }
        var old = servers.Server(row.EngineId);
        var others = Servers().Where(s => s.Id != row.EngineId).ToList();
        // Where it goes: this host unless a server is picked (this host is the only choice when there's no other server).
        var to = engineId ?? (others.Count == 0 ? HomeEngine.HomeId : null);
        IEngine? toServer = null;
        if (to is not null && to != HomeEngine.HomeId)
        {
            if (to == row.EngineId) refused.Add($"{row.Name} runs on {old?.Name ?? to} already.");
            else if ((toServer = others.FirstOrDefault(s => s.Id == to)) is null) refused.Add($"There's no server {to} in Settings › Engines that runs Gitberth's apps.");
        }
        if (old is null)
            refused.Add($"{row.Name} runs on {servers.ServerName(row)}, which isn't in Settings › Engines here, so its data there can't be read: add that server back "
                + "first, or restore it from a backup onto this host.");
        if (row.IsPreview) refused.Add($"{row.Name} is a preview: it moves with its app, which makes it again where it goes at its next commit.");
        if (environments.Count > 0)
            refused.Add($"{row.Name} has environments ({string.Join(", ", environments.Order(StringComparer.Ordinal))}): remove them first, then move it, and add them again after. They don't move with it.");
        if (servers.MovingTo(appId) is not null && own is null) refused.Add($"{row.Name} is moving already.");
        if (busy) refused.Add($"A deploy of {row.Name} is under way: wait for it to end, then move it.");
        if (row.DesiredState != DesiredState.Running) refused.Add($"{row.Name} is stopped: start it first, so its data can be read and the move can check that it works where it goes.");
        if (row.IsCompose) refused.Add($"{row.Name} is a Compose app, which Gitberth doesn't move.");
        var image = row.CurrentImage;
        if (image is null) refused.Add($"{row.Name} hasn't been deployed on {old?.Name ?? "its server"} yet: deploy it first, then move it.");
        // Its container there, read now: its data is read through its agent, which only runs while it does.
        ServerContainer? current = null;
        if (old is not null && refused.Count == 0)
        {
            try
            {
                current = await servers.CurrentAsync(row, ct);
                if (current is null) refused.Add($"{row.Name} has no container on {old.Name}, so there's nothing of it to move.");
                else if (!current.Running)
                    refused.Add($"{row.Name}'s container on {old.Name} doesn't run, and its files can only be read while it does: start it first, then move it.");
            }
            catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
            {
                refused.Add($"{old.Name} didn't answer, so {row.Name}'s data there can't be read now: {ex.Message.TrimEnd('.')}.");
            }
        }
        int? hostPort = null;
        if (to == HomeEngine.HomeId)
        {
            moved.EngineId = null;
            if (rows.Any(d => d.Kind == DatabaseKind.Postgres) && databases is not null && await databases.HerePostgresProblemAsync(ct) is { } noServer) refused.Add(noServer);
            if (rows.Count > 0 && databases is null) refused.Add("Gitberth can't make its databases on this host from here.");
            if (await Here.InspectAsync(row.ContainerName, ct) is { } there && !Leftover(there, row.Slug))
                refused.Add($"There's a container called {row.ContainerName} on this host already: remove it first, then move {row.Name} here.");
            foreach (var v in moved.Volumes.Where(v => !VolumeNames.IsBind(v.Source)))
                if (await Here.VolumeExistsAsync(HereVolume(moved, v.Source), ct))
                    refused.Add($"There's a volume called {HereVolume(moved, v.Source)} on this host already, and the move would put {row.Name}'s data into it: remove it first, then move it.");
            // Its web port on a port of this host: the one it had here, else a free one.
            if (moved.Ports.FirstOrDefault(p => p.IsWeb) is { } web)
                hostPort = web.HostPort ?? await FreePortAsync(web.ContainerPort, web.Protocol, ct);
        }
        else if (toServer is not null)
        {
            moved.EngineId = toServer.Id;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (await pipeline.ServerRefusalAsync(db, moved, null) is { Refused: { } why } && !refused.Contains(why)) refused.Add(why);
            // The same Proxmox server under another name in Settings › Engines has the app's own container (its number and its
            // card): what the move would clear there first, and remove at the end, is the app itself.
            if (current is not null && old is not null)
                try
                {
                    var there = new AppDefinition { Id = row.Id, Name = row.Name, Slug = row.Slug, EngineId = toServer.Id };
                    if (await servers.CurrentAsync(there, ct) is { } same && same.Vmid == current.Vmid && string.Equals(same.Mac, current.Mac, StringComparison.OrdinalIgnoreCase))
                        refused.Add($"{toServer.Name} is {old.Name} itself, under another name in Settings › Engines: {row.Name} runs there already.");
                }
                catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
                {
                    refused.Add($"{toServer.Name} didn't answer, so the move can't check it now: {ex.Message.TrimEnd('.')}.");
                }
        }
        return new From(row, moved, old, current, to, toServer, image, rows, previewIds, refused, hostPort);
    }

    // A container of this host's with the app's name, labelled as the app's, while the app runs on a server: what a move here
    // cut short left (made by the move, or by its deploy), or what a move to the server couldn't remove. Never the app's own.
    private static bool Leftover(System.Text.Json.Nodes.JsonObject inspect, string slug) =>
        inspect["Config"]?["Labels"] is System.Text.Json.Nodes.JsonObject labels && (string?)labels["gitberth.app"] == slug
        && (labels[MovedLabel] is not null || (string?)labels["gitberth.managed"] == "true");

    /// <summary>The label of what a move from a server made on this host (its container, its volumes): its deploy's ID.</summary>
    public const string MovedLabel = "gitberth.moved-in";

    // A volume as this host names it: a Git app's by its short name (gb-<slug>-<name>), an image app's as its container mounts it.
    private static string HereVolume(AppDefinition moved, string source) =>
        moved.Deployed || !source.StartsWith("gb-", StringComparison.Ordinal) ? VolumeNames.Resolve(moved.Slug, source) : source;

    // What moving the app from its server would do; nothing changes.
    private async Task<MovePlan> PlanFromAsync(int appId, string? engineId, CancellationToken ct)
    {
        var r = await ReadFromAsync(appId, engineId, ct);
        var all = new List<(string Id, string Name)> { (HomeEngine.HomeId, ThisHost) };
        all.AddRange(Servers().Where(s => s.Id != r.Row.EngineId).Select(s => (s.Id, s.Name)));
        var from = r.OldName;
        if (r.To is null) return new MovePlan(r.Row.Name, all, null, null, [], r.Refused) { From = from };
        var to = r.ToName;
        var happens = new List<string>
        {
            $"{r.Row.Name} is down while its data is copied: it's stopped on {from} first (cleanly), its data is read there while its app doesn't run, then "
            + (r.Home ? "it's made here with its data in place, and started here once its checks pass." : $"its container is made on {to}, its data goes in, and it starts there once its checks pass."),
            r.Home
                ? $"It's reached at this host's address again{(r.HostPort is { } port ? $", on port {port.ToString(CultureInfo.InvariantCulture)}" : "")}, and its address on {from} stops answering."
                : $"Its network card stays its own, so {to}'s DHCP may give it the address it has now; the move says which address it got.",
        };
        if (r.Row.Domains.Count > 0)
            happens.Add($"Its domains follow it: {string.Join(", ", r.Row.Domains.Select(d => d.Hostname).Order(StringComparer.Ordinal))} lead to it {(r.Home ? "here" : $"on {to}")} once it works there.");
        if (r.Databases.Count > 0)
            happens.Add(r.Home
                ? $"Its databases come with their data: {string.Join(", ", r.Databases.Select(d => d.Kind == DatabaseKind.Redis ? "its Redis becomes a container of its own here" : "its Postgres database becomes a database of its own on this host's Postgres server"))}."
                : $"Its databases become containers of its own on {to}, with their data.");
        if (r.Previews.Count > 0)
            happens.Add(r.Previews.Count == 1 ? $"Its preview is removed, and comes back {(r.Home ? "here" : $"on {to}")} at its next commit."
                : $"Its {r.Previews.Count} previews are removed, and come back {(r.Home ? "here" : $"on {to}")} at their next commit.");
        happens.Add($"Once it works {(r.Home ? "here" : $"on {to}")}, its containers, their volumes and its databases on {from} are removed. "
            + $"If anything fails before that, it stays on {from} and starts again as it was, and what was made {(r.Home ? "here" : $"on {to}")} goes.");
        return new MovePlan(r.Row.Name, all, r.To, to, happens, r.Refused) { From = from };
    }

    // The move of an app on a server, under its lock (the caller holds it): read there, stopped there, made where it goes,
    // switched; or, when anything fails before the switch, started there again as it was.
    private async Task<bool> RunFromAsync(int appId, string engineId, int deploymentId, string path)
    {
        From r;
        try
        {
            r = await ReadFromAsync(appId, engineId, CancellationToken.None, own: deploymentId);
            if (r.Refused.Count > 0 || r.To is null || r.Current is null) throw new InvalidOperationException(r.Refused.FirstOrDefault() ?? "It can't move now.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using (var log = new DeployLog(path, new LiveLog(), [])) log.Step($"Not moved: {ex.Message}");
            await EndedAsync(deploymentId, ex.Message);
            return false;
        }
        var app = r.Row;
        var deploys = Agents(servers.Of(app)!.Value.Deploys);
        var mine = await servers.RefAsync(app);
        using var moving = servers.Moving(app.Id, r.To!);
        using var agentKeys = r.Home ? null : keys?.Moving(app.Id, r.To!);
        var dir = Path.Combine(options.WorkDir, "move-" + deploymentId.ToString(CultureInfo.InvariantCulture));
        var made = new MadeHere { Note = r.Home ? appId : null };
        // Noted while it runs: a restart that cuts it short has what it made cleared at Gitberth's start.
        await NoteMoveAsync(app.Id, new MoveNote(r.To!, []));
        Dictionary<int, string?> addresses = [];
        var stopped = false;
        var held = false;
        var ok = false;
        string? error = null;
        try
        {
            Staged staged;
            using (var log = new DeployLog(path, hub.Open(deploymentId), []))
            {
                log.Step($"Moving {app.Name} from {r.OldName} to {r.ToName}: it's down while its data is copied");
                if (!r.Home)
                    foreach (var gone in await servers.RemoveAllAsync(r.Moved))
                        log.Line($"Left on {r.ToName} by a move that didn't finish, gone first: {gone}.");
                else if (await Here.InspectAsync(app.ContainerName, CancellationToken.None) is not null)
                {
                    Said(log, await Safely(() => Here.RemoveAsync(app.ContainerName, CancellationToken.None)), $"Left here by a move that didn't finish, gone first: {app.ContainerName}.");
                }
                // Room for its data on this host's disk (the move keeps it there until it ends), checked before anything stops.
                await RoomAsync(r, deploys, mine, log);
                // Stopped before anything is read, and its app doesn't run again there: nothing it writes after a copy is lost.
                var current = r.Current!;
                log.Step($"Stopping it on {r.OldName} ({current.Name}), cleanly: it writes nothing more there");
                await deploys.StopAsync(mine, current.Vmid, ServerApps.StopTimeout(app), CancellationToken.None);
                stopped = true;
                if (current.Volumes.Count > 0)
                {
                    // Its files are read through its agent, which runs only while its container does: started held, its app doesn't.
                    held = true;
                    await deploys.HoldAsync(mine, current.Vmid, deploymentId, CancellationToken.None);
                    await deploys.StartAsync(mine, current.Vmid, CancellationToken.None);
                    log.Line("It's started again held: Gitberth's agent in it answers, so its files can be read, and its app doesn't run.");
                }
                log.Step($"Reading its data on {r.OldName} through its agents, while its app doesn't run");
                staged = await StageAsync(r, deploys, mine, dir, log);
                if (held)
                {
                    await deploys.StopAsync(mine, current.Vmid, ServerApps.StopTimeout(app), CancellationToken.None);
                    await deploys.HoldAsync(mine, current.Vmid, null, CancellationToken.None);
                    held = false;
                    log.Line($"It's stopped on {r.OldName} again, as it was before it was held.");
                }
            }
            if (r.Home) await HereAsync(r, staged, made, deploymentId, path);
            else
            {
                // The addresses its databases' containers there have: a move that doesn't work keeps them.
                if (databases is not null)
                    foreach (var d in r.Databases) addresses[d.Id] = await databases.AddressAsync(d.Id);
                var fill = MoveFill.FromFiles(staged, r.OldName, Target(r));
                // A Git app's image is shipped from here, as its deploys ship it; an image app's is pulled there, as its deploys pull it.
                using (servers.FillNextDeploy(app.Id, Fill(fill)))
                    await pipeline.RunAsync(new DeployRequest(app.Id, deploymentId, Build: !r.Moved.Built, Image: r.Moved.Built ? r.Image : null, Moving: r.Moved),
                        CancellationToken.None);
            }
            Deployment? dep;
            await using (var db = await dbFactory.CreateDbContextAsync())
                dep = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deploymentId);
            if (dep?.Status != DeployStatus.Succeeded) throw new InvalidOperationException(dep?.Error ?? $"Its deploy {(r.Home ? "here" : "there")} didn't work.");
            await SwitchFromAsync(r, made);
            ok = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "Moving {App} from {From} to {To} failed", app.Slug, r.OldName, r.ToName);
        }
        finally
        {
            // Its data never stays here once the move is over.
            DeployPaths.TryDeleteDirectory(dir);
        }
        using var after = new DeployLog(path, new LiveLog(), []);
        if (ok)
        {
            await AfterFromAsync(r, after);
            await ForgetMoveAsync(app.Id);
            return true;
        }
        await BackFromAsync(r, deploys, mine, stopped, held, made, addresses, error!, after);
        await ForgetMoveAsync(app.Id);
        await EndedAsync(deploymentId, error!);
        hub.Close(deploymentId);
        return false;
    }

    // Who its Postgres's dump is loaded as where it goes on a server: its role there, made with its name and password.
    private ServerCopy.Login? Target(From r) =>
        r.Databases.FirstOrDefault(d => d.Kind == DatabaseKind.Postgres) is { } pg ? new ServerCopy.Login(pg.Role ?? pg.Name, pg.Name, protector.TryUnprotect(pg.ProtectedPassword)) : null;

    // What a move to this host made here, for its switch, or to go again when it fails.
    private sealed class MadeHere
    {
        public List<string> Volumes { get; } = [];
        public Dictionary<int, ManagedDatabase> Databases { get; } = [];
        public bool Container { get; set; }
        public int? HostPort { get; set; }

        /// <summary>The image an image app's container here runs.</summary>
        public string? Image { get; set; }

        /// <summary>A move's app, whose note keeps the databases made here (a restore's has none).</summary>
        public int? Note { get; init; }
    }

    /// <summary>The bytes free on this host's disk for a move's data (its folder in Gitberth's data); null when it can't be read (tests give their own).</summary>
    internal Func<long?>? FreeHere { get; set; }

    private long? DiskFree()
    {
        try
        {
            Directory.CreateDirectory(options.WorkDir);
            return new DriveInfo(Path.GetFullPath(options.WorkDir)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // What its data takes on its server, read through its agents while it still runs: each volume's du, its Postgres's size,
    // its Redis's files. The move keeps all of it in its folder on this host until it ends, so it's refused, before anything
    // stops, when this host's disk hasn't that much free and room to spare (a GiB, or a tenth more when that's more). A part
    // that can't be measured there (an image without du) is said, and the rest checked.
    private async Task RoomAsync(From r, IEngineDeploys deploys, ServerAppRef mine, DeployLog log)
    {
        long bytes = 0;
        var unknown = new List<string>();
        foreach (var v in r.Current!.Volumes)
        {
            if (await SizeAsync(deploys, mine, r.Current.Vmid, ["du", "-sk", v.Path], null, 1024) is { } size) bytes += size;
            else unknown.Add(v.Path);
        }
        foreach (var row in r.Databases)
        {
            var theirs = mine with { Member = Databases.DatabaseService.MemberOf(row.Kind) };
            var c = (await deploys.ContainersAsync(theirs, CancellationToken.None)).OrderByDescending(c => c.Running).ThenByDescending(c => c.Volumes.Count).FirstOrDefault();
            long? size = null;
            if (c is { Running: true } && row.Kind == DatabaseKind.Postgres)
            {
                var password = protector.TryUnprotect(row.ProtectedPassword);
                size = await SizeAsync(deploys, theirs, c.Vmid, ["psql", "-U", row.Role ?? row.Name, "-d", row.Name, "-tAc", "SELECT pg_database_size(current_database())"],
                    password.Length > 0 ? new Dictionary<string, string> { ["PGPASSWORD"] = password } : null, 1);
            }
            else if (c is { Running: true })
                size = await SizeAsync(deploys, theirs, c.Vmid, ["du", "-sk", c.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).FirstOrDefault()?.Path ?? MoveFill.RedisPath], null, 1024);
            if (size is { } known) bytes += known;
            else unknown.Add($"its {Databases.DatabaseService.KindText(row.Kind)}");
        }
        var free = FreeHere is { } freeHere ? freeHere() : DiskFree();
        if (free is null)
        {
            log.Line("warning: this host's free disk couldn't be read, so the move doesn't check that its data fits.");
            return;
        }
        var need = bytes + Math.Max(1L << 30, bytes / 10);
        var unmeasured = unknown.Count == 0 ? "" : $" ({string.Join(", ", unknown)} couldn't be measured there, so it may take more)";
        if (free < need)
            throw new InvalidOperationException($"Its data on {r.OldName} takes about {Disk.DiskText.Size(bytes)}{unmeasured}, and the move keeps it on this host's disk until "
                + $"it's done: this host has {Disk.DiskText.Size(free.Value)} free, and the move needs {Disk.DiskText.Size(need)} with room to spare. Make room on this host, then move it.");
        log.Line($"Its data takes about {Disk.DiskText.Size(bytes)} on {r.OldName}{unmeasured}; this host has {Disk.DiskText.Size(free.Value)} free for it.");
    }

    // A size its agent measures with a command in one of its containers (the first number it writes, times unit); null when it can't.
    private async Task<long?> SizeAsync(IEngineDeploys deploys, ServerAppRef r, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, long unit)
    {
        try
        {
            using var output = new MemoryStream();
            var done = await deploys.ExecAsync(r, vmid, command, env, null, output, CancellationToken.None);
            var first = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split((char[])['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return done.Ok && long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n * unit : null;
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or NotSupportedException or IOException
                                       or DockerApiException)
        {
            logger.LogDebug(ex, "A size couldn't be measured in container {Vmid}", vmid);
            return null;
        }
    }

    /// <summary>How long a held container's agent gets to answer once it's started (tests give less).</summary>
    internal TimeSpan HeldWait { get; set; } = TimeSpan.FromSeconds(60);

    private Task<Stream> ReadHeldAsync(IEngineDeploys deploys, ServerAppRef mine, int vmid, string path) =>
        ServerApps.ReadHeldAsync(deploys, mine, vmid, path, HeldWait, CancellationToken.None);

    // Its data read on its server into the move's folder while its app doesn't run there (stopped, its container held for
    // its files): each volume and its Redis's files (with Redis paused for that copy), its Postgres dumped (pg_dump's custom
    // format). Nothing of it reaches the log: only what was read.
    private async Task<Staged> StageAsync(From r, IEngineDeploys deploys, ServerAppRef mine, string dir, DeployLog log)
    {
        Directory.CreateDirectory(dir);
        var volumes = new List<(string Path, string File)>();
        foreach (var (v, i) in r.Current!.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).Select((v, i) => (v, i)))
        {
            var file = Path.Combine(dir, $"files{i.ToString(CultureInfo.InvariantCulture)}.tar");
            await using (var tar = await ReadHeldAsync(deploys, mine, r.Current.Vmid, v.Path))
            await using (var to = File.Create(file))
                await tar.CopyToAsync(to);
            volumes.Add((v.Path, file));
            log.Line($"{v.Path}: its files are read.");
        }
        string? redis = null, postgres = null;
        foreach (var row in r.Databases)
        {
            var member = Databases.DatabaseService.MemberOf(row.Kind);
            var theirs = mine with { Member = member };
            var c = (await deploys.ContainersAsync(theirs, CancellationToken.None)).OrderByDescending(c => c.Running).ThenByDescending(c => c.Volumes.Count).FirstOrDefault();
            var what = Databases.DatabaseService.KindText(row.Kind);
            if (c is not { Running: true })
                throw new InvalidOperationException($"Its {what} on {r.OldName} {(c is null ? "isn't there" : "doesn't run")}, so its data can't be read.");
            if (row.Kind == DatabaseKind.Postgres)
            {
                postgres = Path.Combine(dir, "postgres.dump");
                var login = new ServerCopy.Login(row.Role ?? row.Name, row.Name, protector.TryUnprotect(row.ProtectedPassword));
                Backup.ExecResult done;
                await using (var to = File.Create(postgres))
                    done = await deploys.ExecAsync(theirs, c.Vmid, ServerCopy.Dump(login), login.Password.Length > 0 ? new Dictionary<string, string> { ["PGPASSWORD"] = login.Password } : null,
                        null, to, CancellationToken.None);
                if (!done.Ok)
                    throw new InvalidOperationException($"pg_dump of its database {row.Name} on {r.OldName} failed: "
                        + (done.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {done.ExitCode.ToString(CultureInfo.InvariantCulture)}"));
                log.Line($"Its Postgres database {row.Name} is dumped.");
            }
            else
            {
                var data = c.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).FirstOrDefault()?.Path ?? MoveFill.RedisPath;
                redis = Path.Combine(dir, "redis.tar");
                await using (var tar = await deploys.ReadFilesAsync(theirs, c.Vmid, data, pauseApp: true, CancellationToken.None))
                await using (var to = File.Create(redis))
                    await tar.CopyToAsync(to);
                log.Line($"Its Redis's files ({data}) are read.");
            }
        }
        return new Staged(volumes, redis, postgres);
    }

    // Made on this host with its data in place before it starts: its volumes, its databases, then its container (a Git app's by
    // its deploy, an image app's from its settings, through the change engine).
    private async Task HereAsync(From r, Staged staged, MadeHere made, int deploymentId, string path)
    {
        var app = r.Row;
        var moved = r.Moved;
        // Its web port on this host's address again.
        if (r.HostPort is { } port && moved.Ports.FirstOrDefault(p => p.IsWeb) is { } web)
        {
            web.HostPort = port;
            if (web.Access == PortAccess.Internal) web.Access = PortAccess.Lan;
            made.HostPort = port;
        }
        IReadOnlyList<Databases.ProvidedVariable> values;
        using (var log = new DeployLog(path, hub.Open(deploymentId), []))
        {
            log.Step($"Putting its data into volumes and databases of its own on this host, before it starts");
            foreach (var v in moved.Volumes.Where(v => !VolumeNames.IsBind(v.Source)))
            {
                var name = HereVolume(moved, v.Source);
                var file = staged.Volumes.FirstOrDefault(s => ServerRules.SamePath(s.Path, v.Target)).File;
                if (file is null)
                {
                    log.Line($"{v.Target}: it had no volume on {r.OldName}, so {name} starts empty.");
                    continue;
                }
                made.Volumes.Add(name);
                await using (var tar = File.OpenRead(file))
                    await Here.FillVolumeAsync(name, app.Slug, v.Target, tar, deploymentId, CancellationToken.None);
                log.Line($"{v.Target}: its files are in {name}.");
            }
            foreach (var row in r.Databases)
            {
                if (databases is null) throw new InvalidOperationException("Gitberth can't make its databases on this host from here.");
                if (row.Kind == DatabaseKind.Postgres)
                {
                    var (now, container) = await databases.MakeHereForMoveAsync(moved, row, CancellationToken.None);
                    made.Databases[row.Id] = now;
                    if (made.Note is { } noted)
                        await NoteMoveAsync(noted, new MoveNote(HomeEngine.HomeId, [.. made.Databases.Values.Where(d => d.Kind == DatabaseKind.Postgres).Select(d => $"{d.Name}@{d.Server}")]));
                    var login = new ServerCopy.Login(now.Role ?? now.Name, now.Name, protector.TryUnprotect(now.ProtectedPassword));
                    Backup.ExecResult loaded;
                    await using (var dump = File.OpenRead(staged.Postgres ?? throw new InvalidOperationException("Its Postgres's dump wasn't read.")))
                        loaded = await Here.LoadAsync(container, ServerCopy.Load(login), new Dictionary<string, string> { ["PGPASSWORD"] = login.Password }, dump, CancellationToken.None);
                    var lines = loaded.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (!loaded.Ok && !lines.Any(l => l.Contains("errors ignored on restore", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"Loading its database into {now.Name} on {container} failed: {lines.FirstOrDefault() ?? $"exit code {loaded.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
                    log.Line(loaded.Ok ? $"Its Postgres database is {now.Name} on {container} now, with its data."
                        : $"Its Postgres database is {now.Name} on {container} now; pg_restore went on past: {lines.First(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))}");
                }
                else
                {
                    var file = staged.Redis ?? throw new InvalidOperationException("Its Redis's files weren't read.");
                    var now = await databases.MakeRedisHereForMoveAsync(moved, row, async volume =>
                    {
                        await using var tar = File.OpenRead(file);
                        await Here.FillVolumeAsync(volume, app.Slug, MoveFill.RedisPath, tar, deploymentId, CancellationToken.None);
                    }, CancellationToken.None);
                    made.Databases[row.Id] = now;
                    log.Line($"Its Redis is {now.Server} here now, with its data.");
                }
            }
            values = databases is null ? [] : await databases.HereValuesAsync(made.Databases.Values, CancellationToken.None);
            if (!moved.Deployed) log.Step($"Making its container here from its settings ({app.ContainerName})");
        }
        if (moved.Deployed)
        {
            // Its image is here (it was built here): deployed again without a build; else built at the commit it ran.
            var here = r.Image is not null && await Here.InspectImageAsync(r.Image, CancellationToken.None) is not null;
            await pipeline.RunAsync(new DeployRequest(app.Id, deploymentId, Build: !here, Image: here ? r.Image : null,
                GitRef: here || moved.CurrentCommit is null ? null : OwnBranchRef(moved), Commit: here ? null : moved.CurrentCommit, Moving: moved, MovingValues: values),
                CancellationToken.None);
            return;
        }
        await MarkAsync(deploymentId, DeployStatus.Starting, null);
        string? why;
        using (var log = new DeployLog(path, hub.Open(deploymentId), []))
        {
            // The image it ran, when it's here; else the one its settings name, pulled here.
            made.Image = r.Image is not null && await Here.InspectImageAsync(r.Image, CancellationToken.None) is not null ? r.Image : moved.ImageRef ?? r.Image;
            why = made.Image is null ? "It has no image to run." : await Here.PullAsync(made.Image, CancellationToken.None);
            if (why is null)
            {
                made.Container = true;
                why = await Here.CreateAsync(Request(r, values, deploymentId, made.Image!), CancellationToken.None);
            }
            if (why is null) log.Step("It works on this host");
        }
        if (why is not null) throw new InvalidOperationException(why);
        await MarkAsync(deploymentId, DeployStatus.Succeeded, null);
    }

    private static string OwnBranchRef(AppDefinition app) => DeployPipeline.OwnBranchRef(app);

    // An image app's container here, as New app makes one: its settings, its databases' variables, its volumes as named here,
    // on the shared network by its slug, labelled as made by this move.
    private NewContainerRequest Request(From r, IReadOnlyList<Databases.ProvidedVariable> values, int deploymentId, string image)
    {
        var moved = r.Moved;
        var settings = GitAppSettings.ToContainer(moved, protector);
        var given = values.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = new SortedDictionary<string, string>(settings.Labels.ToDictionary(), StringComparer.Ordinal) { [MovedLabel] = deploymentId.ToString(CultureInfo.InvariantCulture) };
        settings = settings with
        {
            Image = image,
            Env = [.. settings.Env.Where(e => !given.Contains(e.Key)), .. values.Select(v => new EnvSetting(v.Key, v.Value, Secret: true))],
            Mounts = [.. settings.Mounts.Select(m => m.Kind == MountKind.Volume && moved.Volumes.FirstOrDefault(v => v.Target == m.Target) is { } v ? m with { Source = HereVolume(moved, v.Source) } : m)],
            Labels = labels,
        };
        return new NewContainerRequest
        {
            Name = moved.ContainerName,
            Settings = settings,
            Networks = [new NetworkJoin(options.Network, [moved.Slug])],
            Start = true,
            HealthPath = moved.HealthCheckPath,
            WebPort = moved.Ports.FirstOrDefault(p => p.IsWeb)?.ContainerPort,
            SecretKeys = [.. GitAppSettings.SecretKeysOf(moved), .. given],
        };
    }

    // A move's deploy that Gitberth runs itself (an image app's to this host), as a deploy's statuses go.
    private async Task MarkAsync(int deploymentId, DeployStatus status, string? error)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        await db.Deployments.Where(d => d.Id == deploymentId).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Status, status).SetProperty(d => d.Error, error)
            .SetProperty(d => d.StartedAt, d => d.StartedAt ?? now)
            .SetProperty(d => d.FinishedAt, d => status == DeployStatus.Starting ? null : now)).InPlainWords();
    }

    // The switch: its row runs where it went from now on, its databases are the ones made for it there.
    private async Task SwitchFromAsync(From r, MadeHere made)
    {
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = await db.Apps.Include(a => a.Ports).Include(a => a.Volumes).AsSplitQuery().FirstAsync(a => a.Id == r.Row.Id);
            row.EngineId = r.Home ? null : r.To;
            row.CurrentImage = made.Image ?? r.Moved.CurrentImage ?? r.Image;
            row.ContainerId = null;
            row.ConfigChangePending = false;
            row.UpdatedAt = DateTime.UtcNow;
            if (r.Home)
            {
                // Its web port is on this host's port again; an image app's volumes are named as its container here mounts them.
                if (made.HostPort is { } port && row.Ports.FirstOrDefault(p => p.IsWeb) is { } web)
                {
                    web.HostPort = port;
                    if (web.Access == PortAccess.Internal) web.Access = PortAccess.Lan;
                }
                if (!r.Moved.Deployed)
                    foreach (var v in row.Volumes.Where(v => !VolumeNames.IsBind(v.Source))) v.Source = HereVolume(r.Moved, v.Source);
            }
            await db.SaveChangesAsync();
        }
        if (databases is null) return;
        if (r.Home) await databases.MovedFromServerAsync(made.Databases);
        else await databases.MovedToServerAsync(r.Row.Id, r.Row.Slug);
    }

    // Once it works where it went and its row says so: what it had on its server goes (its containers, its databases', their
    // volumes and templates), its previews too, and its domains are routed to it.
    private async Task AfterFromAsync(From r, DeployLog log)
    {
        var app = r.Row;
        log.Step($"{app.Name} runs on {r.ToName} now: removing what it had on {r.OldName}");
        string? address = null;
        try
        {
            AppDefinition row;
            await using (var db = await dbFactory.CreateDbContextAsync())
                row = await db.Apps.AsNoTracking().Include(a => a.Ports).FirstAsync(a => a.Id == app.Id);
            if (r.Home)
                address = row.Ports.FirstOrDefault(p => p.IsWeb)?.HostPort is { } port ? $"port {port.ToString(CultureInfo.InvariantCulture)} of this host" : null;
            else if (servers.Of(row) is { Deploys: var deploys })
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
        try
        {
            var gone = await servers.RemoveAllAsync(app);
            gone = [.. gone, .. await servers.DropAsideAsync(app)];
            log.Line(gone.Count == 0 ? $"Nothing of it was left on {r.OldName}." : $"Gone from {r.OldName}: {string.Join("; ", gone)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Line($"warning: what it had on {r.OldName} couldn't all be removed: {ex.Message}");
        }
        foreach (var preview in r.Previews)
        {
            try
            {
                if (previews is not null) await previews.RemoveAsync(preview);
                log.Line($"Its preview (app {preview.ToString(CultureInfo.InvariantCulture)}) is removed: it comes back {(r.Home ? "here" : $"on {r.ToName}")} at its next commit.");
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
                log.Line($"Its domains lead to {address ?? "it"} now: {string.Join(", ", app.Domains.Select(d => d.Hostname).Order(StringComparer.Ordinal))}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line("warning: its domains couldn't be routed to it yet: " + ex.Message);
            }
        }
        var at = address is null ? "" : $" It's at {address} now.";
        log.Step($"Moved {app.Name} from {r.OldName} to {r.ToName}.{at}");
        if (activity is not null)
            await activity.AddAsync(app.ContainerName, app.Id, ActivityKind.Deploy, $"Moved from {r.OldName} to {r.ToName}.{at}", ActivityTone.Good);
        audit?.Record(new Audit.AuditEntry("app.moved", $"Moved {app.Name} from {r.OldName} to {r.ToName}.{at}")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes = [new("Runs on", r.OldName, r.Home ? "This host" : r.ToName), .. address is null ? Array.Empty<Audit.AuditChange>() : [new Audit.AuditChange("Address", null, address)]],
        });
    }

    /// <summary>
    /// A restore of an app saved on a server onto this host (its row written on this host by the restore, its databases' rows
    /// as they were saved): its saved data (<paramref name="staged"/>, as a move reads it) put into volumes and databases of its
    /// own here, then it's deployed (a Git app) or made from its settings (an image app), as a move from a server makes it here,
    /// as a deploy of its own whose log says so. Its databases' rows become the ones made here. What happened, in a sentence; a
    /// failure throws once what was made here is gone again.
    /// </summary>
    /// <param name="from">Where its data was saved, for its log: "the backup of pve-test".</param>
    internal async Task<string> RestoreHereAsync(int appId, Staged staged, string from, CancellationToken ct = default)
    {
        AppDefinition row, moved;
        List<ManagedDatabase> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            IQueryable<AppDefinition> Query() => db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).Include(a => a.Domains).AsSplitQuery();
            row = await Query().FirstOrDefaultAsync(a => a.Id == appId, ct) ?? throw new InvalidOperationException("Its settings aren't here.");
            moved = await Query().FirstAsync(a => a.Id == appId, ct);
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == appId).OrderBy(d => d.Id).ToListAsync(ct);
        }
        if (row.OnServer) throw new InvalidOperationException($"{row.Name} runs on a server here, so it isn't made on this host.");
        var hostPort = moved.Ports.FirstOrDefault(p => p.IsWeb) is { } web ? web.HostPort ?? await FreePortAsync(web.ContainerPort, web.Protocol, ct) : null;
        var r = new From(row, moved, null, null, HomeEngine.HomeId, null, row.CurrentImage, rows, [], [], hostPort, from);
        int deploymentId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var dep = new Deployment { AppId = appId, Trigger = DeployTrigger.Start, ImageTag = row.CurrentImage, RequestedBy = Audit.AuditActors.Format(Audit.AuditScope.Current) };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync(ct);
            deploymentId = dep.Id;
        }
        var path = DeployPaths.LogFile(options, deploymentId);
        using var held = await locks.AcquireAsync(appId, ct);
        using var inside = locks.Inside(appId);
        var made = new MadeHere();
        try
        {
            using (var log = new DeployLog(path, hub.Open(deploymentId), []))
                log.Step($"Making {row.Name} on this host from {from}, its data put in before it starts");
            await HereAsync(r, staged, made, deploymentId, path);
            Deployment? dep;
            await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
                dep = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deploymentId, CancellationToken.None);
            if (dep?.Status != DeployStatus.Succeeded) throw new InvalidOperationException(dep?.Error ?? "Its deploy here didn't work.");
            await SwitchFromAsync(r, made);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using (var log = new DeployLog(path, new LiveLog(), []))
            {
                log.Step($"It didn't work on this host: {ex.Message.TrimEnd('.')}.");
                await UndoHereAsync(r, made, log);
            }
            await EndedAsync(deploymentId, ex.Message);
            hub.Close(deploymentId);
            throw new InvalidOperationException($"Its deploy #{deploymentId.ToString(CultureInfo.InvariantCulture)} on this host didn't work: {ex.Message.TrimEnd('.')}.", ex);
        }
        var at = made.HostPort is { } port ? $", on port {port.ToString(CultureInfo.InvariantCulture)} of this host" : "";
        return $"Made on this host with its data (deploy #{deploymentId.ToString(CultureInfo.InvariantCulture)}){at}.";
    }

    // What a move or a restore made on this host goes again: its container, its volumes, its databases.
    private async Task UndoHereAsync(From r, MadeHere made, DeployLog log)
    {
        var app = r.Row;
        if (made.Container || await Here.InspectAsync(app.ContainerName, CancellationToken.None) is { } c && Leftover(c, app.Slug))
            Said(log, await Safely(() => Here.RemoveAsync(app.ContainerName, CancellationToken.None)), $"Its container made here ({app.ContainerName}) is gone.");
        foreach (var volume in made.Volumes)
            Said(log, await Safely(() => Here.RemoveVolumeAsync(volume, CancellationToken.None)), $"Its volume made here ({volume}) is gone.");
        foreach (var row in made.Databases.Values)
        {
            var what = row.Kind == DatabaseKind.Redis ? $"Its Redis made here ({row.Server})" : $"Its database made here ({row.Name} on {row.Server})";
            try
            {
                Said(log, databases is null ? null : await databases.LetGoHereAsync(row), $"{what} is gone.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Said(log, ex.Message, "");
            }
        }
    }

    // A move from a server that didn't work: what was made where it was going goes, and it starts on its server again as it was.
    private async Task BackFromAsync(From r, IEngineDeploys deploys, ServerAppRef mine, bool stopped, bool held, MadeHere made, IReadOnlyDictionary<int, string?> addresses,
        string error, DeployLog log)
    {
        var app = r.Row;
        log.Step($"The move didn't work, so {app.Name} stays on {r.OldName}: {error.TrimEnd('.')}.");
        // Held for its files when it failed: stopped, and its app runs at its next start again.
        if (held && r.Current is { } holding)
            try
            {
                await deploys.StopAsync(mine, holding.Vmid, ServerApps.StopTimeout(app), CancellationToken.None);
                await deploys.HoldAsync(mine, holding.Vmid, null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line($"warning: its hold on {r.OldName} couldn't be lifted: {ex.Message}");
            }
        if (r.Home) await UndoHereAsync(r, made, log);
        else
        {
            try
            {
                var gone = await servers.RemoveAllAsync(r.Moved);
                log.Line(gone.Count == 0 ? $"Nothing of it was left on {r.ToName}." : $"What was made on {r.ToName} goes: {string.Join("; ", gone)}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line($"warning: what was made on {r.ToName} couldn't all be removed: {ex.Message}");
            }
            // Its databases' addresses on its server, as they were before the move's deploy kept new ones.
            if (databases is not null)
                foreach (var (id, address) in addresses)
                    try
                    {
                        if (address is not null) await databases.KeepAddressAsync(id, address);
                        else await databases.ForgetAddressesAsync([id]);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Couldn't put back a database address of {App}", app.Slug);
                    }
        }
        if (stopped && r.Current is { } current)
        {
            try
            {
                await deploys.StartAsync(mine, current.Vmid, CancellationToken.None);
                log.Line($"It runs on {r.OldName} again ({current.Name}), as it was.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Line($"warning: it didn't start on {r.OldName} again: {ex.Message}");
            }
        }
        if (activity is not null)
            await activity.AddAsync(app.ContainerName, app.Id, ActivityKind.Deploy, $"Couldn't move to {r.ToName}: {error.TrimEnd('.')}. It stays on {r.OldName}, started again as it was.", ActivityTone.Warning);
        audit?.Record(new Audit.AuditEntry("app.moved", $"Couldn't move {app.Name} from {r.OldName} to {r.ToName}: {Audit.AuditLog.Clean(error, 300)?.TrimEnd('.')}. It stays on {r.OldName}.")
        {
            Outcome = Audit.AuditOutcome.Failed, AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes = [new("Runs on", r.OldName, r.OldName)],
        });
    }
}

/// <summary>
/// Moves that a Gitberth restart cut short (M6e2): each move notes where it's going in Gitberth's settings while it runs
/// (and the databases it made on this host), and Gitberth's start clears what such a move left there. The app itself is
/// still where it was then (its row is switched only at the end), so only what the move made goes, and only this install's.
/// </summary>
public sealed partial class ServerMove
{
    internal static string MoveKey(int appId) => "moves." + appId.ToString(CultureInfo.InvariantCulture);

    /// <summary>A move under way, as its note keeps it: where it goes, and the Postgres databases it made on this host ("name@server").</summary>
    internal sealed record MoveNote(string To, List<string> Databases);

    /// <summary>Notes the move under way (or what it has made since), so a restart that cuts it short finds what it left.</summary>
    internal async Task NoteMoveAsync(int appId, MoveNote note)
    {
        var value = System.Text.Json.JsonSerializer.Serialize(note);
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Settings.FirstOrDefaultAsync(s => s.Key == MoveKey(appId)) is { } row) row.Value = value;
        else db.Settings.Add(new Setting { Key = MoveKey(appId), Value = value });
        await db.SaveChangesAsync();
    }

    private async Task ForgetMoveAsync(int appId)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Settings.Where(s => s.Key == MoveKey(appId)).ExecuteDeleteAsync().InPlainWords();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't forget the move of app {AppId}", appId);
        }
    }

    /// <summary>
    /// At Gitberth's start: what each move a restart cut short left goes. On a server the app doesn't run on: its containers
    /// there (its own and its databases', with their volumes and templates), found by this install's labels. On this host, for
    /// an app that runs on a server: its container and volumes labelled as a move's, its Redis's container and volume, and the
    /// databases the move made on this host's Postgres server. The moves' folders of data go too. What went, for the log.
    /// </summary>
    internal async Task<IReadOnlyList<string>> SettleCutShortAsync(CancellationToken ct = default)
    {
        var said = new List<string>();
        if (Directory.Exists(options.WorkDir))
            foreach (var dir in Directory.EnumerateDirectories(options.WorkDir)
                         .Where(d => Path.GetFileName(d).StartsWith("move-", StringComparison.Ordinal) || Path.GetFileName(d).StartsWith("restore-here-", StringComparison.Ordinal)))
            {
                DeployPaths.TryDeleteDirectory(dir);
                said.Add($"A move's data folder, {Path.GetFileName(dir)}, went.");
            }
        List<Setting> notes;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            notes = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("moves.")).ToListAsync(ct);
        foreach (var setting in notes)
        {
            if (!int.TryParse(setting.Key["moves.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var appId) || servers.MovingTo(appId) is not null) continue;
            using var held = await locks.TryAcquireAsync(appId);
            if (held is null) continue;
            try
            {
                MoveNote? note = null;
                try
                {
                    note = System.Text.Json.JsonSerializer.Deserialize<MoveNote>(setting.Value);
                }
                catch (System.Text.Json.JsonException)
                {
                    // A note that can't be read says nothing that can be cleared.
                }
                AppDefinition? app;
                await using (var db = await dbFactory.CreateDbContextAsync(ct))
                    app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (note is not null && app is not null) said.AddRange(await ClearAsync(app, note, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Clearing what a cut-short move of app {AppId} left failed", appId);
                continue;
            }
            await ForgetMoveAsync(appId);
        }
        return said;
    }

    // What one cut-short move left where it was going (the app is still where it was).
    private async Task<IReadOnlyList<string>> ClearAsync(AppDefinition app, MoveNote note, CancellationToken ct)
    {
        var said = new List<string>();
        // A move from its server: it was stopped there, maybe held for its files; it runs its app there again.
        if (app.OnServer && app.EngineId != note.To && servers.Of(app) is { Deploys: var deploys } && await servers.CurrentAsync(app, ct) is { } current)
        {
            var mine = await servers.RefAsync(app);
            if (current.Held)
            {
                if (current.Running) await deploys.StopAsync(mine, current.Vmid, ServerApps.StopTimeout(app), ct);
                await deploys.HoldAsync(mine, current.Vmid, null, ct);
            }
            if ((current.Held || !current.Running) && app.DesiredState == DesiredState.Running)
            {
                await deploys.StartAsync(mine, current.Vmid, ct);
                said.Add($"{app.Name}, stopped on {deploys.Name} by a move that didn't finish, runs there again.");
            }
        }
        if (note.To == HomeEngine.HomeId)
        {
            if (!app.OnServer) return said;
            if (await Here.InspectAsync(app.ContainerName, ct) is { } c && Leftover(c, app.Slug) && await Here.RemoveAsync(app.ContainerName, ct) is null)
                said.Add($"{app.ContainerName}, made here by a move of {app.Name} that didn't finish, went.");
            foreach (var volume in await Here.MovedVolumesAsync(app.Slug, ct))
                if (await Here.RemoveVolumeAsync(volume, ct) is null) said.Add($"The volume {volume}, made here by a move of {app.Name} that didn't finish, went.");
            if (databases is not null)
            {
                var redis = new ManagedDatabase { Kind = DatabaseKind.Redis, Server = Databases.DatabaseNames.RedisContainer(app.ContainerName), Created = true };
                if (await Here.InspectAsync(redis.Server, ct) is not null && await databases.LetGoHereAsync(redis, ct) is null)
                    said.Add($"{redis.Server}, made here by a move of {app.Name} that didn't finish, went.");
                foreach (var made in note.Databases)
                {
                    var at = made.LastIndexOf('@');
                    if (at <= 0) continue;
                    var row = new ManagedDatabase { Kind = DatabaseKind.Postgres, Name = made[..at], Role = made[..at], Server = made[(at + 1)..], Created = true };
                    if (await databases.LetGoHereAsync(row, ct) is null) said.Add($"The database {row.Name} on {row.Server}, made by a move of {app.Name} that didn't finish, went.");
                }
            }
            return said;
        }
        // On a server it doesn't run on: whatever of it is there is the move's.
        if (app.EngineId == note.To || servers.Server(note.To) is not { } server) return said;
        var there = new AppDefinition { Id = app.Id, Name = app.Name, Slug = app.Slug, EngineId = note.To };
        foreach (var gone in await servers.RemoveAllAsync(there, null, ct)) said.Add($"{gone} on {server.Name}, made by a move of {app.Name} that didn't finish, went.");
        return said;
    }
}
