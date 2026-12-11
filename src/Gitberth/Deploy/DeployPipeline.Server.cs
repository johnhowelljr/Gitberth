using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// An app on a server (<see cref="AppDefinition.EngineId"/>): its image is built or pulled on this host as usual, Gitberth's
/// agent is added to it in a layer of its own, and the result is shipped to the server as a template, where its container
/// is made and swapped for the running one (<see cref="ServerSwap"/>), each step through the engine's deploys face
/// (<see cref="IEngineDeploys"/>). What the app has that a server can't carry yet is refused before anything is built
/// (<see cref="ServerRefusalAsync"/>), and what its image or its variables can't be there is refused before anything is
/// shipped. Docker and Podman apps never come here.
/// </summary>
public sealed partial class DeployPipeline
{
    /// <summary>The size of each volume an app gets new on its first deploy to a server, in GiB: on a thin storage it costs what's written.</summary>
    internal int VolumeGiB { get; set; } = 8;

    /// <summary>How long a new container on a server may take to get its address on the LAN, and its agent to answer.</summary>
    internal TimeSpan AgentWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>What a container's agent says: whether it answers (its _ping, with the key), and its image's health check (null: none).</summary>
    internal sealed record AgentAnswer(bool Answers, string? Health);

    /// <summary>Asks a container's agent at an address, with its key; tests give a stand-in.</summary>
    internal Func<string, string, CancellationToken, Task<AgentAnswer>> Agent { get; set; } = AskAgentAsync;

    /// <summary>
    /// The app's server and its deploys face, or why the deploy can't go there, in one sentence: null and null for an app on
    /// this host. What an app can have that a server doesn't carry yet is refused here, before anything is built: Compose,
    /// previews, a release command, scheduled commands, config files, networks of its own, databases, a folder of this
    /// host's as a volume, a volume another app has, a registry Gitberth signs in to, and the settings
    /// <see cref="ServerRules.NotCarried(GitExtras)"/> names. Its own entrypoint, command, folder, user, stop signal and timeout, health check and
    /// labels are carried (run.json and its notes), and an init is the agent itself.
    /// </summary>
    internal async Task<((IEngine Engine, IEngineDeploys Deploys)? Server, string? Refused)> ServerRefusalAsync(GitberthDb db, AppDefinition app, AppDefinition? parent)
    {
        if (app.IsPreview && (app.OnServer || parent?.OnServer == true))
            return (null, $"{parent?.Name ?? "The app"} runs on a server, and previews aren't carried to a server yet, so this one isn't deployed.");
        if (!app.OnServer) return (null, null);
        if (servers is null) return (null, $"{app.Name} runs on a server, and this Gitberth can't deploy to servers.");
        (IEngine Engine, IEngineDeploys Deploys) server;
        try
        {
            server = servers.Of(app)!.Value;
        }
        catch (InvalidOperationException ex)
        {
            return (null, ex.Message);
        }
        var on = server.Deploys.Name;
        string Refuse(string what, string fix) => ServerRules.Refusal(app.Name, what, on, fix);
        if (app.Slug.Contains("--", StringComparison.Ordinal)) return (server, $"{app.Name}'s name ({app.Slug}) can't be a container's on {on}: rename it.");
        // A server whose version makes no app containers (asked once, and kept): said before a build, never after a ship.
        if (await WhyNotAppsAsync(server.Deploys) is { } old) return (server, old);
        if (app.IsCompose) return (server, $"{app.Name} is a Compose app, and Compose apps run on this host only: a server runs one container per app.");
        if (app.Source == AppSource.Existing) return (server, $"{app.Name} is a container Gitberth took over, so it stays where it is.");
        if (app.PreviewMode != PreviewMode.Off) return (server, Refuse("previews on", "turn them off in its Previews settings"));
        if (!string.IsNullOrWhiteSpace(app.ReleaseCommand)) return (server, Refuse("a release command", "take it out of its Settings"));
        if (await db.ScheduledCommands.AsNoTracking().AnyAsync(c => c.AppId == app.Id)) return (server, Refuse("scheduled commands", "delete them"));
        if (await db.ConfigFiles.AsNoTracking().AnyAsync(f => f.AppId == app.Id)) return (server, Refuse("config files", "delete them from its Files tab"));
        if (await db.AppNetworks.AsNoTracking().AnyAsync(n => n.AppId == app.Id)) return (server, Refuse("networks of its own", "take it off them in its Network settings"));
        if (await db.ManagedDatabases.AsNoTracking().AnyAsync(d => d.AppId == app.Id)) return (server, Refuse("databases from Settings › Databases", "remove them from it"));
        if (app.RegistryId is not null) return (server, Refuse("an image from a registry Gitberth signs in to", "use a public image"));
        if (app.Volumes.FirstOrDefault(v => VolumeNames.IsBind(v.Source)) is { } bind)
            return (server, Refuse($"a folder of this host ({bind.Source}) mounted at {bind.Target}", "make it a volume of its own"));
        var owners = await VolumeOwners.LoadAsync(db, CancellationToken.None);
        foreach (var name in app.Volumes.Select(v => VolumeNames.Resolve(app.Slug, v.Source)).Distinct(StringComparer.Ordinal))
            if (owners.OtherThan(app.Id, name) is { } other)
                return (server, $"The volume {name} is {other}'s too, and two apps can't share a volume on {on}: give {app.Name} one of its own.");
        if (GitExtras.Parse(app.RuntimeExtras) is { } extras && ServerRules.NotCarried(extras).ToList() is { Count: > 0 } settings)
            return (server, Refuse(ServerRules.Join(settings), $"clear {(settings.Count == 1 ? "it" : "them")} in its Settings"));
        // Its own variables as the server keeps them, named and never said (the image's and the rest are checked as shipped).
        var own = app.EnvVars.Select(v => (v.Scope, v.Key, Value: protector.TryUnprotect(v.ProtectedValue)));
        return (server, ServerRules.VariablesProblem(server.Deploys, own));
    }

    // Why the server makes no app containers; null when it does, and when that can't be asked now (the deploy finds out).
    private static async Task<string?> WhyNotAppsAsync(IEngineDeploys deploys)
    {
        try
        {
            return await deploys.WhyNotAppsAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Why the app's next deploy to its server would be refused, in the sentence that deploy would end with, before anything
    /// is built: what the server can't carry yet (<see cref="ServerRefusalAsync(GitberthDb, AppDefinition, AppDefinition?)"/>),
    /// or a volume its container there has that its settings don't keep as it is (<see cref="ServerRules.VolumesProblem"/>).
    /// Null when it would go ahead, for an app on this host, and when its server can't be read now (its deploy reads it again).
    /// </summary>
    public async Task<string?> WhyNotOnServerAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = await db.Apps.AsNoTracking().Include(a => a.Volumes).Include(a => a.EnvVars).AsSplitQuery().FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is not { OnServer: true }) return null;
        var (server, refused) = await ServerRefusalAsync(db, app, parent: null);
        if (refused is not null || server is not { } on) return refused;
        try
        {
            var current = (await on.Deploys.ContainersAsync(await servers!.RefAsync(app, ct), ct))
                .Where(c => c.Name == ServerNames.Current(app.Slug)).OrderByDescending(c => c.Volumes.Count).FirstOrDefault();
            if (current is null) return null;
            var volumes = app.Volumes.OrderBy(v => v.Id).Select(v => new NewVolume(v.Target, v.ReadOnly, VolumeGiB)).ToList();
            return ServerRules.VolumesProblem(app.Slug, on.Deploys.Name, current, volumes);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// An image app's image on a server's deploy: pulled on this host (for linux/amd64) from its registry, or the one this
    /// host has for an app from a local image; one made by hand is pulled when this host hasn't got it.
    /// </summary>
    private async Task<Prepared> PullAsync(AppDefinition app, Deployment dep, DeployLog log, CancellationToken ct)
    {
        var image = app.ImageRef ?? app.CurrentImage ?? throw new DeployException($"{app.Name} has no image to run.");
        dep.ImageTag = image;
        var here = await docker.ImageExistsAsync(image, CancellationToken.None);
        if (app.Source == AppSource.Local || (app.Source == AppSource.Manual && here))
        {
            if (!here) throw new DeployException($"{image} isn't on this host any more.");
            log.Step($"Using {image}, from this host");
        }
        else
        {
            log.Step($"Pulling {image}");
            var pulled = await docker.RunAsync(["pull", "--platform", ServerImages.Platform, image], new ProcessOptions { OnLine = log.Line, MaxCapture = 16 * 1024 }, ct);
            if (!pulled.Ok) throw new DeployException($"Couldn't pull {image}: {LastLine(pulled.ErrorText)}");
        }
        return new Prepared(image, null, null, AppTraits.FromLabels(await docker.ImageLabelsAsync(image, CancellationToken.None)) ?? AppTraits.None);
    }

    /// <summary>
    /// The deploy's container on the app's server: the image checked (linux/amd64, a command to run), the environment it
    /// gets checked (each variable as the server keeps it), Gitberth's agent added and the result shipped, then the swap.
    /// </summary>
    private async Task<SwapOutcome> ServerDeployAsync(AppDefinition app, Prepared prepared, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        (int Id, DeployTrigger Trigger) deploy, (IEngine Engine, IEngineDeploys Deploys) server, string workDir, DeployLog log, CancellationToken ct)
    {
        var deploys = server.Deploys;
        var image = prepared.Image;
        var facts = await InspectImageAsync(image) ?? throw new DeployException($"{image} isn't on this host.");
        if (ServerImages.Problem(image, facts) is { } problem) throw new DeployException(problem);
        var extras = GitExtras.Parse(app.RuntimeExtras);
        var run = ServerImages.RunSpec(facts.Config, extras, prepared.Railpack);
        if (!ServerImages.HasCommand(run)) throw new DeployException($"{image} has no command to run (neither ENTRYPOINT nor CMD), and {app.Name} sets none.");
        var r = await servers!.RefAsync(app, CancellationToken.None);
        var (mac, key) = await servers.IdentityAsync(app, CancellationToken.None);
        log.Mask([key]);
        var vars = ServerImages.Env(facts.Env, env, key);
        var fromImage = facts.Env.Select(e => e.Split('=', 2)[0]).Except(env.Select(e => e.Key), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        foreach (var pair in vars)
        {
            var eq = pair.IndexOf('=');
            var (name, value) = eq < 0 ? (pair, "") : (pair[..eq], pair[(eq + 1)..]);
            if (deploys.EnvProblem(name, value) is { } why)
                throw new DeployException(ServerRules.VariableRefusal(name, deploys.Name, why, fromImage.Contains(name)));
        }
        var (template, bytes) = await ShipAsync(app, r, image, run, deploys, deploy.Id, workDir, log, ct);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in extras?.Labels ?? []) labels[k] = v;
        labels[ServerNames.DeploymentLabel] = deploy.Id.ToString(CultureInfo.InvariantCulture);
        labels[ServerNames.TemplateLabel] = template;
        labels[ContainerSpecFactory.TriggerLabel] = deploy.Trigger.ToString();
        var spec = new ServerContainerSpec(ServerNames.Next(app.Slug), template, mac, vars, labels,
            [.. ports.Select(p => (p.ContainerPort, p.Protocol)).Distinct()], image, ServerImages.RootGiB(bytes), app.MemoryLimitMb, app.CpuLimit, [], [],
            $"{app.Name}, deployed by Gitberth (deploy #{deploy.Id.ToString(CultureInfo.InvariantCulture)}). Its data is in its volumes, which each deploy moves to the new container.");
        // Every volume of the app's: a first deploy makes them new; a later one moves its container's, and makes new the ones it hasn't got.
        var volumes = app.Volumes.OrderBy(v => v.Id).Select(v => new NewVolume(v.Target, v.ReadOnly, VolumeGiB)).ToList();
        return await ServerSwapAsync(app, deploy.Id, spec, volumes, deploys, r, key, ports, extras?.StopTimeout, log, ct);
    }

    // Under the app's lock as SwapAsync takes it; cancellable until the old container stops, then only in the new one's
    // checks. A swap that passed is recorded as succeeded before the app is let go of.
    private async Task<SwapOutcome> ServerSwapAsync(AppDefinition app, int deployment, ServerContainerSpec spec, IReadOnlyList<NewVolume> volumes, IEngineDeploys deploys,
        ServerAppRef r, string key, IReadOnlyList<PortMapping> ports, int? stopTimeout, DeployLog log, CancellationToken ct)
    {
        using var _ = await locks.AcquireAsync(app.Id, CancellationToken.None);
        var swap = servers!.SwapFor(deploys, r, log.Step, log.Line, stopTimeout ?? 10);
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            if (await db.Apps.AsNoTracking().Where(a => a.Id == app.Id).Select(a => (DesiredState?)a.DesiredState).FirstOrDefaultAsync() == DesiredState.Stopped)
            {
                log.Step("The app was stopped while this deploy waited, so it isn't started again.");
                // What it shipped is used by none of its containers.
                await swap.PruneAsync(CancellationToken.None);
                return new SwapOutcome(false, false, "Cancelled: the app was stopped.", Cancelled: true);
            }
        try
        {
            var result = await swap.RunAsync(spec, volumes, stopTimeout ?? 10,
                (made, token) => CheckOnServerAsync(app, deploys, r, made, key, ports, log, token),
                beforeStop: () => ShowDownPageAsync(app, log),
                afterSwap: running => HideDownPageAsync(app, log, running),
                ct);
            if (result.Ok)
            {
                await RecordSucceededAsync(deployment);
                return new SwapOutcome(true, false, null, Networks: []);
            }
            return result.Cancelled ? new SwapOutcome(false, false, "Cancelled", Cancelled: true) : new SwapOutcome(false, result.RolledBack, result.Error);
        }
        catch (EngineException ex)
        {
            // Before the old container stopped (its new one couldn't be made): it runs as it did.
            return new SwapOutcome(false, false, ex.Message);
        }
    }

    // The deploy as one that worked, while its swap still has the app: a Start, Stop or deploy that waited for the app (or a
    // restart of Gitberth before the deploy's own record) never takes the new container for one that didn't work, and never
    // undoes the swap. The rest of the deploy's record follows as usual.
    private async Task RecordSucceededAsync(int deployment)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            await db.Deployments.Where(d => d.Id == deployment).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Succeeded), CancellationToken.None).InPlainWords();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or DbUpdateException or InvalidOperationException)
        {
            // Under way, it stands all the same (ServerApps): the deploy's own record says it next.
            logger.LogWarning(ex, "Couldn't record deploy {DeploymentId} as succeeded yet", deployment);
        }
    }

    /// <summary>
    /// Whether a server's new container works: it gets its address, its agent answers (with the app's key), the app opens
    /// its web port there, it stays up (its image's health check healthy, when it has one), and the app's health URL answers.
    /// When its app first answered on the web port is said, for the downtime.
    /// </summary>
    private async Task<ServerCheck> CheckOnServerAsync(AppDefinition app, IEngineDeploys deploys, ServerAppRef r, ServerContainer made, string key,
        IReadOnlyList<PortMapping> ports, DeployLog log, CancellationToken ct)
    {
        Task<bool> RunningAsync() => deploys.RunningAsync(r, made.Vmid, CancellationToken.None);
        var until = DateTime.UtcNow + AgentWait;
        string? address;
        while ((address = await deploys.AddressAsync(r, made.Vmid, CancellationToken.None)) is null)
        {
            if (ct.IsCancellationRequested) return new("Cancelled while checking the new container.");
            if (!await RunningAsync()) return new("The new container stopped before it had an address on the LAN.");
            if (DateTime.UtcNow >= until) return new($"The new container got no address on the LAN within {AgentWait.TotalSeconds:0} seconds.");
            await Task.Delay(StatePoll, CancellationToken.None);
        }
        log.Line($"It's at {address}.");
        AgentAnswer answer;
        var said = false;
        while (!(answer = await Agent(address, key, CancellationToken.None)).Answers)
        {
            if (ct.IsCancellationRequested) return new("Cancelled while checking the new container.");
            if (!await RunningAsync()) return new("The new container stopped before Gitberth's agent in it answered.");
            if (DateTime.UtcNow >= until) return new($"Gitberth's agent in the new container didn't answer at {address}:{DockerApi.AgentPort} within {AgentWait.TotalSeconds:0} seconds.");
            if (!said) log.Line($"Waiting for Gitberth's agent at {address}:{DockerApi.AgentPort}…");
            said = true;
            await Task.Delay(StatePoll, CancellationToken.None);
        }
        log.Line("Gitberth's agent answers.");
        DateTime? answered = null;
        var web = PortRules.WebOf(ports);
        if (web is not null && ListenWait > TimeSpan.Zero)
        {
            var listen = DateTime.UtcNow + ListenWait;
            var waited = false;
            while (!await Accepts(address, web.ContainerPort))
            {
                if (ct.IsCancellationRequested) return new("Cancelled while checking the new container.");
                if (!await RunningAsync()) return new($"The new container stopped before it opened port {web.ContainerPort}.");
                if (DateTime.UtcNow >= listen) return new($"The new container didn't open port {web.ContainerPort} within {ListenWait.TotalSeconds:0} seconds.");
                if (!waited) log.Line($"Waiting for it to open port {web.ContainerPort}…");
                waited = true;
                await Task.Delay(ListenPause, CancellationToken.None);
            }
            answered = DateTime.UtcNow;
            log.Line($"It answers at {address}:{web.ContainerPort}.");
        }
        log.Step($"Checking that it stays up for {StableFor.TotalSeconds:0} seconds…");
        var stable = DateTime.UtcNow + StableFor;
        var health = answer.Health;
        while (DateTime.UtcNow < stable || health == "starting")
        {
            if (ct.IsCancellationRequested) return new("Cancelled while checking the new container.");
            await Task.Delay(StatePoll, CancellationToken.None);
            if (!await RunningAsync()) return new("The new container stopped.");
            health = (await Agent(address, key, CancellationToken.None)).Health;
            if (health == "unhealthy") return new("The image's HEALTHCHECK reports unhealthy.");
            if (DateTime.UtcNow > stable + HealthTimeout) return new("The image's HEALTHCHECK never reported healthy.");
        }
        if (web is not null && await HealthAtAsync(app, address, web.ContainerPort, RunningAsync, log, ct) is { } failed) return new(failed);
        return new(null, answered);
    }

    // _ping with the key; then the image's health check, when it has one (404 when it has none).
    private static async Task<AgentAnswer> AskAgentAsync(string address, string key, CancellationToken ct)
    {
        using var api = DockerApi.ForAgent(address, key);
        try
        {
            if ((await api.SendAsync(HttpMethod.Get, "_ping", timeout: TimeSpan.FromSeconds(3), ct: ct)).Trim() != "OK") return new(false, null);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TaskCanceledException or IOException or SocketException or JsonException)
        {
            return new(false, null);
        }
        try
        {
            var health = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health", timeout: TimeSpan.FromSeconds(3), ct: ct));
            return new(true, health?["Status"] is JsonValue status && status.TryGetValue<string>(out var s) ? s : null);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TaskCanceledException or IOException or SocketException or JsonException)
        {
            return new(true, null);
        }
    }

    /// <summary>
    /// Gitberth's agent added to the image (<see cref="ServerImages"/>), tagged on this host for as long as it's saved, then
    /// shipped to the server as a template: nothing is sent when the server has that template already. The archive is a
    /// file in the deploy's own work folder for as long as it's shipped, and goes whatever happens (a restart in the middle
    /// leaves it to start-up, which clears the work folder); so does the layered image's tag. A cancel stops the upload:
    /// nothing of the app has changed yet. The template's name on the server, and the layered image's size.
    /// </summary>
    private async Task<(string Template, long Bytes)> ShipAsync(AppDefinition app, ServerAppRef r, string image, JsonObject run, IEngineDeploys deploys, int deployment,
        string workDir, DeployLog log, CancellationToken ct)
    {
        var agent = (agentFiles ?? new AgentFiles()).PathFor(ServerImages.Platform) ?? throw new DeployException(ServerImages.NoAgent);
        var dir = Path.Combine(workDir, "agent-layer");
        Directory.CreateDirectory(dir);
        File.Copy(agent, Path.Combine(dir, "gitberth-agent"), overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(dir, "run.json"), run.ToJsonString(), CancellationToken.None);
        var dockerfile = Path.Combine(dir, "Dockerfile");
        await File.WriteAllTextAsync(dockerfile, ServerImages.Dockerfile(image), CancellationToken.None);
        var tag = $"{ServerImages.Repository}/{app.Slug}:{deployment.ToString(CultureInfo.InvariantCulture)}";
        log.Step($"Adding Gitberth's agent to {image}");
        List<string> args = ["build", "--provenance=false", "--sbom=false", "--platform", ServerImages.Platform, "-t", tag, "-f", dockerfile, dir];
        var can = await BuildsCanAsync(ct);
        // FROM an image only the engine has: where BuildKit isn't the engine's own, the engine's own builder builds it.
        var onEngine = Engines.EngineBuilds.OnEnginesBuilder(can, args);
        var built = await docker.RunAsync(onEngine ?? Engines.EngineBuilds.Landing(can, args),
            new ProcessOptions { Environment = onEngine is null ? null : Engines.EngineBuilds.EnginesBuilderEnvironment, MaxCapture = 16 * 1024 }, ct);
        try
        {
            if (!built.Ok) throw new DeployException($"Adding Gitberth's agent to {image} failed: {LastLine(built.ErrorText)}");
            var layered = await InspectImageAsync(tag) ?? throw new DeployException($"Adding Gitberth's agent to {image} left no image.");
            var file = ServerNames.TemplateFile(r, layered.Id);
            if ((await deploys.TemplatesAsync(r, CancellationToken.None)).FirstOrDefault(t => t.EndsWith("/" + file, StringComparison.Ordinal)) is { } there)
            {
                log.Line($"{deploys.Name} has it already, as {there}.");
                return (there, layered.Size);
            }
            var archive = Path.Combine(workDir, $"ship-{deployment.ToString(CultureInfo.InvariantCulture)}.tar");
            try
            {
                var saved = await docker.RunAsync(["save", "--platform", ServerImages.Platform, "-o", archive, tag], new ProcessOptions { MaxCapture = 16 * 1024 }, ct);
                // An engine older than Docker 28 saves one platform as it is, and doesn't take --platform.
                if (!saved.Ok && saved.ErrorText.Contains("platform", StringComparison.OrdinalIgnoreCase))
                    saved = await docker.RunAsync(["save", "-o", archive, tag], new ProcessOptions { MaxCapture = 16 * 1024 }, ct);
                if (!saved.Ok) throw new DeployException($"Saving the image for {deploys.Name} failed: {LastLine(saved.ErrorText)}");
                log.Step($"Shipping it to {deploys.Name} as {file} ({ServerImages.Megabytes(new FileInfo(archive).Length)})");
                return (await deploys.ShipAsync(r, archive, file, ct), layered.Size);
            }
            catch (EngineException ex)
            {
                throw new DeployException($"Shipping the image to {deploys.Name} failed: {ex.Message}");
            }
            finally
            {
                DeployPaths.TryDeleteFile(archive);
            }
        }
        finally
        {
            await docker.RunAsync(["image", "rm", tag], null, CancellationToken.None);
        }
    }

    // An image as `docker image inspect` gives it; null when this host hasn't got it.
    private async Task<ImageInspect?> InspectImageAsync(string image)
    {
        var r = await docker.RunAsync(["image", "inspect", image], new ProcessOptions { MaxCapture = 4 * 1024 * 1024 }, CancellationToken.None);
        return r.Ok ? ImageInspect.Parse(r.StdOut) : null;
    }
}
