using System.Globalization;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Network;

namespace Gitberth.Deploy;

/// <summary>
/// An app on a server's databases (Settings › Databases): each a container of its own on the app's server, beside the
/// app's, made the way the app's is (the image this host's databases run, pulled here for linux/amd64, Gitberth's agent
/// added, shipped as a template), with its own network card and address on the LAN and its data in a volume of its own.
/// The app's deploy makes it before anything of the app's own is built (one that's there is started when it's stopped), and
/// keeps the address it answers at, which the app's variables then point at (<see cref="DatabaseService.ValuesAsync"/>).
/// It starts when the server boots. Its password reaches it in its environment, as this host's Redis's does, and is masked
/// in the deploy's log.
/// </summary>
public sealed partial class DeployPipeline
{
    /// <summary>How long a database's container on a server may take to get its address and open its port (Postgres's first start makes its files).</summary>
    internal TimeSpan DatabaseWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The memory a database's container on a server gets, in MiB: Proxmox's own default for a container (without one it could take the node's all).</summary>
    internal const int DatabaseMemoryMib = 512;

    // Each of the app's databases on its server, ready: made when it has no container there, started when it's stopped, and
    // its address kept. One that can't be made or doesn't answer stops the deploy before anything is built; the app's own
    // container isn't touched, and the next deploy tries again.
    private async Task ServerDatabasesAsync(AppDefinition app, IEngineDeploys deploys, int deployment, string workDir, DeployLog log,
        CancellationToken ct)
    {
        // Under the app's lock, as a database's removal is (DatabaseService.RemoveAsync): one removed meanwhile isn't made again.
        using var held = await locks.AcquireAsync(app.Id, CancellationToken.None);
        // A restore's Replace that Gitberth stopped in the middle left containers set aside: finished first, as each settle
        // does, before its databases are made or found (what comes back may be them).
        try
        {
            foreach (var said in await servers!.SettleAsideAsync(app, CancellationToken.None)) log.Line(said);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            log.Line($"warning: what a restore that didn't finish set aside couldn't be settled yet: {ex.Message}");
        }
        var rows = await databases!.RowsAsync(app.Id, CancellationToken.None);
        if (rows.Count == 0) return;
        var r = await servers!.RefAsync(app, CancellationToken.None);
        var (_, key) = await servers.IdentityAsync(app, CancellationToken.None);
        log.Mask([key]);
        foreach (var row in rows)
        {
            var mine = r with { Member = DatabaseService.MemberOf(row.Kind) };
            var what = DatabaseService.KindText(row.Kind);
            var password = protector.TryUnprotect(row.ProtectedPassword);
            if (password.Length == 0) throw new DeployException($"The password of its {what} can't be read any more (Gitberth's keys changed): remove it in Settings › Databases and add it again.");
            log.Mask([password]);
            try
            {
                var found = (await deploys.ContainersAsync(mine, CancellationToken.None)).OrderByDescending(c => c.Volumes.Count).ThenByDescending(c => c.Running).FirstOrDefault();
                string address;
                if (found is null)
                {
                    // Made before (its address is kept) and out of sight now isn't gone: it may run on another node, or out of
                    // the numbers Gitberth looks at. Made again only with data that goes in (a restore's or a move's), never empty.
                    var again = await databases.AddressAsync(row.Id, CancellationToken.None) is not null;
                    if (again && servers!.FillOf(app.Id) is null)
                        throw new DeployException($"Its {what}'s container ({ServerNames.Member(app.Slug, mine.Member!)}) isn't among {app.Name}'s on {deploys.Name}, "
                            + "so it isn't made again empty: its data may still be there. Check the node and the VMID range of the server in Settings › Engines, "
                            + "and whether the container was moved to another node of the cluster. If it's really gone, delete the database in Settings › Databases, "
                            + "add it again, then deploy.");
                    address = await MakeServerDatabaseAsync(app, row, mine, password, key, deploys, deployment, workDir, again, log, ct);
                }
                else
                {
                    if (!found.Running)
                    {
                        log.Step($"Starting its {what} on {deploys.Name} ({found.Name}, {Number(found.Vmid)}), which was stopped");
                        await deploys.StartAsync(mine, found.Vmid, CancellationToken.None);
                        found = found with { Running = true };
                    }
                    address = await DatabaseAnswersAsync(deploys, mine, found, row.Kind, log, ct);
                }
                await databases.KeepAddressAsync(row.Id, address);
            }
            catch (EngineException ex)
            {
                throw new DeployException($"Its {what} on {deploys.Name} isn't ready: {ex.Message.TrimEnd('.')}.");
            }
        }
    }

    // A preview of an app on a server's databases: a Postgres or a Redis of its own there for each of its parent's own (Settings
    // › Databases) whose variable the parent gives previews no value of its own for, made as an app's are (its row now,
    // its container by ServerDatabasesAsync), empty; none when the parent's previews get none (Settings › Previews). Each
    // variable with its connection string, pointing at the preview's own.
    private async Task<IReadOnlyList<ProvidedVariable>> ServerPreviewDatabasesAsync(AppDefinition preview, AppDefinition parent, IEngineDeploys deploys,
        int deployment, string workDir, DeployLog log, CancellationToken ct, Apps.EnvTarget? target = null)
    {
        var own = target ?? Apps.EnvTarget.Preview;
        var forPreviews = parent.EnvVars.Where(v => own.Owns(v.Scope, v.Environment) && protector.TryUnprotect(v.ProtectedValue).Length > 0)
            .Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!await databases!.ForServerPreviewAsync(preview, parent, forPreviews, deploys.Name, log, CancellationToken.None)) return [];
        }
        catch (InvalidOperationException ex)
        {
            throw new DeployException(ex.Message);
        }
        await ServerDatabasesAsync(preview, deploys, deployment, workDir, log, ct);
        // A copy of production's (its parent's Previews settings): made once, into its Postgres that answers now, empty.
        foreach (var (mine, production) in await databases.CopiesDueAsync(preview, parent, CancellationToken.None))
            await CopyIntoPreviewAsync(preview, parent, mine, production, deploys, log, ct);
        return await databases.ValuesAsync(preview.Id, CancellationToken.None);
    }

    /// <summary>The copy of production's Postgres into a preview's own on a server (<see cref="ServerCopy.CopyAsync"/>; a test's own stands in).</summary>
    internal Func<IEngineDeploys, ServerAppRef, int, ServerCopy.Login, ServerAppRef, int, ServerCopy.Login, CancellationToken, Task<ServerCopy.Result>> CopyDatabase { get; set; } =
        ServerCopy.CopyAsync;

    // Production's data copied into the preview's own Postgres on the server, through the two containers' agents; its mark
    // goes once it's done. One that fails takes the preview's container away again with its volume (half a copy is no copy),
    // so the next deploy makes it anew and copies again.
    private async Task CopyIntoPreviewAsync(AppDefinition preview, AppDefinition parent, ManagedDatabase mine, ManagedDatabase production, IEngineDeploys deploys,
        DeployLog log, CancellationToken ct)
    {
        var from = await servers!.RefAsync(parent, CancellationToken.None) with { Member = DatabaseService.MemberOf(DatabaseKind.Postgres) };
        var to = await servers.RefAsync(preview, CancellationToken.None) with { Member = DatabaseService.MemberOf(DatabaseKind.Postgres) };
        var source = (await deploys.ContainersAsync(from, CancellationToken.None)).FirstOrDefault(c => c.Running)
            ?? throw new DeployException($"{parent.Name}'s own Postgres on {deploys.Name} doesn't run, so production's data can't be copied into the preview's: start {parent.Name}, then deploy the preview again.");
        var target = (await deploys.ContainersAsync(to, CancellationToken.None)).FirstOrDefault(c => c.Running)
            ?? throw new DeployException($"The preview's own Postgres on {deploys.Name} doesn't run, so production's data can't be copied into it.");
        var login = new ServerCopy.Login(production.Role ?? production.Name, production.Name, protector.TryUnprotect(production.ProtectedPassword));
        var own = new ServerCopy.Login(mine.Role ?? mine.Name, mine.Name, protector.TryUnprotect(mine.ProtectedPassword));
        log.Mask([login.Password, own.Password]);
        log.Step($"Copying production's data from {source.Name} into the preview's own Postgres ({target.Name}) on {deploys.Name}");
        var result = await CopyDatabase(deploys, from, source.Vmid, login, to, target.Vmid, own, ct);
        if (!result.Ok)
        {
            try
            {
                await deploys.DestroyAsync(to, target.Vmid, withVolumes: true, CancellationToken.None);
                // Gone on purpose: the next deploy makes it anew (its kept address would say it's out of sight).
                await databases!.ForgetAddressesAsync([mine.Id], CancellationToken.None);
                log.Line($"The preview's own Postgres ({Number(target.Vmid)}) went again, with its volume: the next deploy makes it anew, and copies production's data again.");
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
            {
                log.Line($"warning: the preview's own Postgres ({Number(target.Vmid)}) couldn't be taken away yet: {ex.Message}");
            }
            throw new DeployException($"Production's data couldn't be copied into the preview's own Postgres: {result.Error?.TrimEnd('.')}.");
        }
        await databases!.CopyDoneAsync(mine);
        foreach (var warning in result.Warnings) log.Line("warning: " + warning);
        log.Line(result.Warnings.Count == 0 ? $"Copied production's data into {mine.Name}." : $"Copied production's data into {mine.Name}, with the errors above left out.");
    }

    // A database's new container on the app's server: the image pulled here, the agent added, shipped, made with a new volume
    // at each of the image's own (its data), started, set to start when the server boots, and waited for. Its template goes
    // once the container is made from it; anything that goes wrong after that takes the container away again, with its
    // volume (new, and empty), so nothing is left that no one keeps. The address it answers at.
    private async Task<string> MakeServerDatabaseAsync(AppDefinition app, ManagedDatabase row, ServerAppRef mine, string password, string key, IEngineDeploys deploys,
        int deployment, string workDir, bool again, DeployLog log, CancellationToken ct)
    {
        var image = DatabaseService.ServerImageOf(row.Kind);
        var what = DatabaseService.KindText(row.Kind);
        var name = ServerNames.Member(app.Slug, mine.Member!);
        log.Step(again
            ? $"Its {what}'s container on {deploys.Name} ({name}) isn't there: making it again from {image}, for the data this deploy puts back"
            : $"Making its {what} on {deploys.Name}: {image}, in a container of its own ({name})");
        var pulled = await _docker.PullAsync(image, ServerImages.Platform, new ProcessOptions { MaxCapture = 16 * 1024 }, ct);
        if (!pulled.Ok && !await _docker.ImageExistsAsync(image, CancellationToken.None)) throw new DeployException($"Couldn't pull {image}: {LastLine(pulled.ErrorText)}");
        var facts = await InspectImageAsync(image) ?? throw new DeployException($"{image} isn't on this host.");
        if (ServerImages.Problem(image, facts) is { } problem) throw new DeployException(problem);
        var run = ServerImages.RunSpec(facts.Config, null, railpack: false);
        if (row.Kind == DatabaseKind.Redis)
        {
            run["Entrypoint"] = new JsonArray("sh");
            run["Cmd"] = new JsonArray("-c", DatabaseService.RedisCommand);
        }
        List<EnvValue> own = row.Kind == DatabaseKind.Redis
            ? [new("REDIS_PASSWORD", password, IsSecret: true)]
            : [new("POSTGRES_USER", row.Role ?? row.Name, IsSecret: false), new("POSTGRES_PASSWORD", password, IsSecret: true), new("POSTGRES_DB", row.Name, IsSecret: false)];
        var env = ServerImages.Env(facts.Env, own, key);
        foreach (var pair in env)
        {
            var eq = pair.IndexOf('=');
            if (deploys.EnvProblem(pair[..Math.Max(0, eq)], eq < 0 ? "" : pair[(eq + 1)..]) is { } why)
                throw new DeployException($"{image}'s variable {pair[..Math.Max(0, eq)]} can't go to a container on {deploys.Name}: {why.TrimEnd('.')}.");
        }
        var (template, bytes) = await ShipAsync(app, mine, image, run, deploys, deployment, workDir, log, ct);
        var paths = DataPaths(facts.Config, row.Kind);
        var port = DatabaseService.PortOf(row.Kind);
        // A restore's: its Redis's files go back before it starts (it's held); its Postgres takes its dump once it answers.
        var fill = servers!.FillOf(app.Id);
        var spec = new ServerContainerSpec(name, template, ServerNames.DrawMac(), env, new Dictionary<string, string>(StringComparer.Ordinal),
            [(port, "tcp")], image, ServerImages.RootGiB(bytes), DatabaseMemoryMib, null, [.. paths.Select(p => new NewVolume(p, false, VolumeGiB))], [],
            $"{app.Name}'s own {what}, made by Gitberth. Its data is in its volume, which goes only with it, when the database is deleted in Gitberth.",
            Hold: fill?.Holds(mine.Member) == true);
        ServerContainer made;
        try
        {
            log.Step($"Making its {what}'s container on {deploys.Name}");
            // Never cut off halfway: a create cancelled there may still be made, and nothing would keep it.
            made = await deploys.CreateAsync(mine, spec, CancellationToken.None);
        }
        finally
        {
            // What it's made from goes once it's made: nothing else is made from it.
            try
            {
                await deploys.DeleteTemplateAsync(mine, template, CancellationToken.None);
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException or TimeoutException or IOException)
            {
                log.Line($"warning: its template {template} couldn't be deleted yet: {ex.Message}");
            }
        }
        log.Line($"Container {Number(made.Vmid)}, with a new volume at {string.Join(", ", made.Volumes.Select(v => v.Path))}");
        try
        {
            await deploys.StartAsync(mine, made.Vmid, CancellationToken.None);
            if (spec.Hold)
            {
                await HeldAgentAsync(deploys, mine, made, key, what, ct);
                if (await PutBackAsync(fill!, mine.Member, deploys, mine with { Member = null }, made with { Running = true }, log, ct) is { } heldFailed)
                    throw new DeployException(heldFailed);
            }
            var address = await DatabaseAnswersAsync(deploys, mine, made with { Running = true }, row.Kind, log, ct);
            if (!spec.Hold && fill is not null && row.Kind == DatabaseKind.Postgres
                && await PutBackAsync(fill, mine.Member, deploys, mine with { Member = null }, made with { Running = true }, log, ct) is { } dumpFailed)
                throw new DeployException(dumpFailed);
            // It works: from now on it starts when the server boots.
            await deploys.RenameAsync(mine, made.Vmid, made.Name, startsAtBoot: true, CancellationToken.None);
            return address;
        }
        catch (Exception)
        {
            try
            {
                await deploys.DestroyAsync(mine, made.Vmid, withVolumes: true, CancellationToken.None);
                log.Line($"Its new container ({Number(made.Vmid)}) went again, with its volume: the next deploy makes it anew.");
            }
            catch (Exception again2) when (again2 is EngineException or HttpRequestException or TimeoutException or IOException)
            {
                log.Line($"warning: its new container ({Number(made.Vmid)}) couldn't be taken away yet: {again2.Message} The next deploy, or removing the database, does it.");
            }
            throw;
        }
    }

    // Where a database's container on a server keeps its data: a volume at each of its image's own (postgres:18's
    // /var/lib/postgresql, Redis's /data), or the usual place when its image names none.
    internal static IReadOnlyList<string> DataPaths(JsonObject config, DatabaseKind kind)
    {
        var declared = config["Volumes"] is JsonObject volumes ? volumes.Select(v => v.Key).Where(p => p.StartsWith('/')).Order(StringComparer.Ordinal).ToList() : [];
        return declared.Count > 0 ? declared : [kind == DatabaseKind.Redis ? "/data" : "/var/lib/postgresql"];
    }

    // A database's running container on a server: its address on the LAN once it has one, then its port open there, each
    // waited for (DatabaseWait). The address. A container that stops, or doesn't answer in time, stops the deploy.
    private async Task<string> DatabaseAnswersAsync(IEngineDeploys deploys, ServerAppRef mine, ServerContainer c, DatabaseKind kind, DeployLog log, CancellationToken ct)
    {
        var until = DateTime.UtcNow + DatabaseWait;
        var what = DatabaseService.KindText(kind);
        string? address;
        while ((address = await deploys.AddressAsync(mine, c.Vmid, CancellationToken.None)) is null)
        {
            ct.ThrowIfCancellationRequested();
            if (!await deploys.RunningAsync(mine, c.Vmid, CancellationToken.None)) throw new DeployException($"Its {what}'s container ({Number(c.Vmid)}) stopped before it had an address on the LAN.");
            if (DateTime.UtcNow >= until) throw new DeployException($"Its {what}'s container ({Number(c.Vmid)}) got no address on the LAN within {DatabaseWait.TotalSeconds:0} seconds.");
            await Task.Delay(StatePoll, CancellationToken.None);
        }
        var port = DatabaseService.PortOf(kind);
        var said = false;
        while (!await Accepts(address, port))
        {
            ct.ThrowIfCancellationRequested();
            if (!await deploys.RunningAsync(mine, c.Vmid, CancellationToken.None)) throw new DeployException($"Its {what}'s container ({Number(c.Vmid)}) stopped before it opened port {port}.");
            if (DateTime.UtcNow >= until) throw new DeployException($"Its {what} at {address} didn't open port {port} within {DatabaseWait.TotalSeconds:0} seconds.");
            if (!said) log.Line($"Waiting for its {what} to open port {port} at {address}…");
            said = true;
            await Task.Delay(ListenPause, CancellationToken.None);
        }
        log.Line($"Its {what} answers at {address}:{port}.");
        return address;
    }

    // A held database container (a restore's): its address, then its agent answering with the app's key, before its files go
    // back. A container that stops, or doesn't answer in time, stops the deploy.
    private async Task HeldAgentAsync(IEngineDeploys deploys, ServerAppRef mine, ServerContainer c, string key, string what, CancellationToken ct)
    {
        var until = DateTime.UtcNow + DatabaseWait;
        string? address;
        while ((address = await deploys.AddressAsync(mine, c.Vmid, CancellationToken.None)) is null || !(await Agent(address, key, CancellationToken.None)).Answers)
        {
            ct.ThrowIfCancellationRequested();
            if (!await deploys.RunningAsync(mine, c.Vmid, CancellationToken.None)) throw new DeployException($"Its {what}'s container ({Number(c.Vmid)}) stopped before Gitberth's agent in it answered.");
            if (DateTime.UtcNow >= until) throw new DeployException($"Gitberth's agent in its {what}'s container ({Number(c.Vmid)}) didn't answer within {DatabaseWait.TotalSeconds:0} seconds.");
            await Task.Delay(StatePoll, CancellationToken.None);
        }
    }

    private static string Number(int vmid) => vmid.ToString(CultureInfo.InvariantCulture);
}
