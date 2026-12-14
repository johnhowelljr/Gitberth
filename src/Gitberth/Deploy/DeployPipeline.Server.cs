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
/// An app on a server (<see cref="AppDefinition.EngineId"/>): its image is built or pulled on this host as usual (a
/// registry's with the sign-in saved for it), Gitberth's agent and the app's config files are added to it in a layer of
/// its own, and the result is shipped to the server as a template, where its container is made and swapped for the running
/// one (<see cref="ServerSwap"/>), each step through the engine's deploys face (<see cref="IEngineDeploys"/>). A release
/// command runs in the new container, once its volumes are moved there and before its app starts (its agent runs it), and
/// the deploy follows it: one that fails puts the container before back. What the app has that a server can't carry yet
/// is refused before anything is built (<see cref="ServerRefusalAsync"/>), and what its image or its variables can't be
/// there is refused before anything is shipped. Docker and Podman apps never come here.
/// </summary>
public sealed partial class DeployPipeline
{
    /// <summary>The size of each volume an app gets new on its first deploy to a server, in GiB: on a thin storage it costs what's written.</summary>
    internal int VolumeGiB { get; set; } = 8;

    /// <summary>How long a new container on a server may take to get its address on the LAN, and its agent to answer.</summary>
    internal TimeSpan AgentWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How often a release command on a server is asked how it goes (and for what it printed since).</summary>
    internal TimeSpan ReleasePoll { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>What a container's agent says: whether it answers (its _ping, with the key), and its image's health check (null: none).</summary>
    internal sealed record AgentAnswer(bool Answers, string? Health);

    /// <summary>Asks a container's agent at an address, with its key; tests give a stand-in.</summary>
    internal Func<string, string, CancellationToken, Task<AgentAnswer>> Agent { get; set; } = AskAgentAsync;

    /// <summary>
    /// What a container's agent says of the deploy's release command (GET /gitberth/release): its state (none, running,
    /// succeeded, failed, timedout, or ran at an earlier start), its exit code, why it couldn't run, and what it printed from
    /// byte From to byte Next (Dropped: some of what was asked for isn't kept any more).
    /// </summary>
    internal sealed record ReleaseState(string State, int? ExitCode, string? Error, long Next, byte[] Output, bool Dropped = false);

    /// <summary>Asks a container's agent, at an address with its key, how its release command goes, from byte N of its output; null when it doesn't answer. Tests give a stand-in.</summary>
    internal Func<string, string, long, CancellationToken, Task<ReleaseState?>> Release { get; set; } = AskReleaseAsync;

    /// <summary>
    /// The app's server and its deploys face, or why the deploy can't go there, in one sentence: null and null for an app on
    /// this host. What an app can have that a server doesn't carry yet is refused here, before anything is built: Compose,
    /// networks of its own, a folder of this host's as a volume, a volume another app has, and the
    /// settings <see cref="ServerRules.NotCarried(GitExtras)"/> names. Its own entrypoint, command, folder, user, stop signal
    /// and timeout, health check and labels are carried (run.json and its notes), and an init is the agent itself; so are a
    /// release command (run.json), config files (the shipped layer), scheduled commands (run through its agent), an image
    /// from a registry Gitberth signs in to (pulled here), and its databases from Settings › Databases (containers of their
    /// own there, <see cref="ServerDatabasesAsync"/>). Its previews are apps on the same server, each a container of its own
    /// there (made with the parent's engine, <see cref="Previews.PreviewService"/>); a preview made for another place than
    /// its parent's (before the app moved) isn't deployed. A copy of production's database reaches its own Postgres there through the two
    /// containers' agents (<see cref="CopyIntoPreviewAsync"/>).
    /// </summary>
    /// <param name="parent">The app a preview previews: given, the preview's place is checked against its parent's.</param>
    internal async Task<((IEngine Engine, IEngineDeploys Deploys)? Server, string? Refused)> ServerRefusalAsync(GitberthDb db, AppDefinition app, AppDefinition? parent)
    {
        if (app.IsPreview && parent is not null && app.EngineId != parent.EngineId)
            return (null, parent.OnServer
                ? $"{parent.Name} runs on a server, and this preview was made for this host before: remove it, and the next look makes it again on {parent.Name}'s server."
                : $"{parent.Name} runs on this host, and this preview was made for a server: remove it, and the next look makes it again here.");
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
        // A Gitberth image without the agent (one built on a machine that isn't amd64): said before anything is built, never after.
        if (ServerImages.MissingAgent(agentFiles) is { } noAgent) return (server, noAgent);
        if (app.Slug.Contains("--", StringComparison.Ordinal)) return (server, $"{app.Name}'s name ({app.Slug}) can't be a container's on {on}: rename it.");
        // A server whose version makes no app containers (asked once, and kept): said before a build, never after a ship.
        if (await WhyNotAppsAsync(server.Deploys) is { } old) return (server, old);
        if (app.IsCompose) return (server, $"{app.Name} is a Compose app, and Compose apps run on this host only: a server runs one container per app.");
        if (app.Source == AppSource.Existing) return (server, $"{app.Name} is a container Gitberth took over, so it stays where it is.");
        if (await db.AppNetworks.AsNoTracking().AnyAsync(n => n.AppId == app.Id)) return (server, Refuse("networks of its own", "take it off them in its Network settings"));
        // Its databases (Settings › Databases) are containers of their own there, made before its own (ServerDatabasesAsync).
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
        // A preview's place is checked against its parent's, as its deploy checks it.
        var parent = app.ParentAppId is int parentId ? await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == parentId, ct) : null;
        var (server, refused) = await ServerRefusalAsync(db, app, parent);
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
    /// An image app's image on a server's deploy: pulled on this host (for linux/amd64) from its registry (with the sign-in
    /// saved for it in Settings › Registries, as this host's apps are), or the one this host has for an app from a local
    /// image; one made by hand is pulled when this host hasn't got it.
    /// </summary>
    private async Task<Prepared> PullAsync(AppDefinition app, Deployment dep, DeployLog log, CancellationToken ct)
    {
        var image = app.ImageRef ?? app.CurrentImage ?? throw new DeployException($"{app.Name} has no image to run.");
        dep.ImageTag = image;
        var here = await _docker.ImageExistsAsync(image, CancellationToken.None);
        if (app.Source == AppSource.Local || (app.Source == AppSource.Manual && here))
        {
            if (!here) throw new DeployException($"{image} isn't on this host any more.");
            log.Step($"Using {image}, from this host");
        }
        else if (app.RegistryId is int registryId && registries is not null && Images.ImageReference.Parse(image) is { } reference)
        {
            await PullSignedInAsync(image, reference, registryId, log, ct);
        }
        else
        {
            log.Step($"Pulling {image}");
            var pulled = await _docker.PullAsync(image, ServerImages.Platform, new ProcessOptions { OnLine = log.Line, MaxCapture = 16 * 1024 }, ct);
            if (!pulled.Ok) throw new DeployException($"Couldn't pull {image}: {LastLine(pulled.ErrorText)}");
        }
        if (app.Source != AppSource.Local && !(app.Source == AppSource.Manual && here)) await RecordPulledAsync(image);
        return new Prepared(image, null, null, AppTraits.FromLabels(await _docker.ImageLabelsAsync(image, CancellationToken.None)) ?? AppTraits.None);
    }

    // What a server app's deploy just pulled is what its registry has for the tag now, as an image app's pull on this host
    // records it: the update checks then know a registry has it, and say a newer one only once the registry has one.
    private async Task RecordPulledAsync(string image)
    {
        try
        {
            if (Images.ImageReference.Parse(image) is not { Digest: null } tag || (await InspectImageAsync(image))?.DigestIn(image) is not { } digest) return;
            await Images.UpdateService.SaveCheckAsync(dbFactory, tag.Canonical, check =>
            {
                check.RemoteDigest = digest;
                check.CheckedAt = DateTime.UtcNow;
                check.Error = null;
                check.RetryAfter = null;
            }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Couldn't keep what the deploy pulled of {Image}", image);
        }
    }

    // A pull through this host's engine with the registry's sign-in (its X-Registry-Auth), as an image app's pull on this host
    // does; Docker's words for a refusal said as Gitberth says them there. The login never reaches the log.
    private async Task PullSignedInAsync(string image, Images.ImageReference reference, int registryId, DeployLog log, CancellationToken ct)
    {
        var auth = await registries!.AuthHeaderAsync(reference, registryId, CancellationToken.None);
        log.Step(auth is null
            ? $"Pulling {image} (no sign-in for {reference.RegistryName} is saved in Settings › Registries any more, so without one)"
            : $"Pulling {image}, signed in to {reference.RegistryName} with the login saved in Settings › Registries");
        var tracker = new Images.PullTracker();
        try
        {
            await foreach (var line in engines.Home.Api.PullAsync(reference.FromImage, reference.TagOrDigest, ServerImages.Platform, auth, ct))
                if (tracker.Feed(line) is { } error)
                    throw new DeployException($"Couldn't pull {image}: {Images.ImageService.Explain(error, reference)}");
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            throw new DeployException($"Couldn't pull {image}: {Images.ImageService.Explain(ex.Message, reference, (ex as DockerApiException)?.Status ?? 0)}");
        }
        log.Line(tracker.UpToDate ? $"{image} is up to date on this host." : $"Pulled {image}{(tracker.Digest is { } digest ? $" ({digest})" : "")}.");
    }

    /// <summary>
    /// The deploy's container on the app's server: the image checked (linux/amd64, a command to run), the environment it
    /// gets checked (each variable as the server keeps it), Gitberth's agent and the app's config files added and the result
    /// shipped, then the swap. With <paramref name="releases"/> (a new image, as on this host), the new container's agent
    /// runs the app's release command before its app starts, and the swap's checks follow it.
    /// </summary>
    private async Task<SwapOutcome> ServerDeployAsync(AppDefinition app, Prepared prepared, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        Deployment dep, (IEngine Engine, IEngineDeploys Deploys) server, bool releases, string workDir, DeployLog log, CancellationToken ct,
        Func<string, string>? words = null)
    {
        var deploys = server.Deploys;
        var image = prepared.Image;
        var facts = await InspectImageAsync(image) ?? throw new DeployException($"{image} isn't on this host.");
        if (ServerImages.Problem(image, facts) is { } problem) throw new DeployException(problem);
        // What it ships, kept with the deploy: its ID here, for a rollback to it, and its registry's digest in the repository
        // the app follows, which the update checks compare with the registry's newest (the app's container there is a
        // template made from it, with Gitberth's agent added, so nothing on the server says it).
        var deploy = (dep.Id, dep.Trigger);
        (dep.ImageId, dep.ImageDigest) = (facts.Id is { Length: > 0 } id ? id : null, facts.DigestIn(app.ImageRef ?? image) ?? facts.DigestIn(image));
        var extras = GitExtras.Parse(app.RuntimeExtras);
        // A template's app: its own command's words filled in as its file's values are (loki's -store.retention=${KEEP_DAYS}d).
        if (words is not null && extras is not null)
            extras = extras with
            {
                Command = extras.Command is { } own ? [.. own.Select(words)] : null,
                Entrypoint = extras.Entrypoint is { } ownEntrypoint ? [.. ownEntrypoint.Select(words)] : null,
            };
        // The release command goes in every layer the app ships (so a restart's ships no other); it runs when this deploy says.
        var release = app.ReleaseCommand is { Length: > 0 } command && !string.IsNullOrWhiteSpace(command) ? (command.Trim(), ReleaseCommands.TimeoutOf(app)) : ((string, TimeSpan)?)null;
        var run = ServerImages.RunSpec(facts.Config, extras, prepared.Railpack, release);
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
        // What the agent starts, as the container's command (Proxmox's own is the agent's line): for showing, so a word that
        // looks like a secret is masked, as the Container card masks it.
        labels[ServerNames.CommandLabel] = new JsonArray([.. Security.Masking.Args([.. ((run["Entrypoint"] as JsonArray) ?? []).Concat((run["Cmd"] as JsonArray) ?? [])
            .Select(w => w?.GetValue<string>() ?? "")]).Select(w => (JsonNode?)w)]).ToJsonString();
        labels[ContainerSpecFactory.TriggerLabel] = deploy.Trigger.ToString();
        var releasing = releases && release is not null;
        // A restore's deploy: its new container starts nothing of the app's until the backup's data is back in its volumes.
        var fill = servers.FillOf(app.Id);
        var spec = new ServerContainerSpec(ServerNames.Next(app.Slug), template, mac, vars, labels,
            [.. ports.Select(p => (p.ContainerPort, p.Protocol)).Distinct()], image, ServerImages.RootGiB(bytes), app.MemoryLimitMb, app.CpuLimit, [], [],
            $"{app.Name}, deployed by Gitberth (deploy #{deploy.Id.ToString(CultureInfo.InvariantCulture)}). Its data is in its volumes, which each deploy moves to the new container.",
            ReleaseFor: releasing ? deploy.Id : null, Hold: fill?.Holds(null) == true);
        if (releasing)
            log.Line($"Its release command runs in the new container on {deploys.Name}, once the current one has stopped and its volumes have moved, before its app starts: "
                + $"{app.Name} is down while it runs (on a server, its two containers share one address, so they can't run at once).");
        // Every volume of the app's: a first deploy makes them new; a later one moves its container's, and makes new the ones it hasn't got.
        var volumes = app.Volumes.OrderBy(v => v.Id).Select(v => new NewVolume(v.Target, v.ReadOnly, VolumeGiB)).ToList();
        return await ServerSwapAsync(app, deploy.Id, spec, volumes, deploys, r, key, ports, extras?.StopTimeout, releasing ? release : null, log, ct,
            spec.Hold ? fill : null);
    }

    // Under the app's lock as SwapAsync takes it; cancellable until the old container stops, then only in the new one's
    // checks. A swap that passed is recorded as succeeded before the app is let go of.
    private async Task<SwapOutcome> ServerSwapAsync(AppDefinition app, int deployment, ServerContainerSpec spec, IReadOnlyList<NewVolume> volumes, IEngineDeploys deploys,
        ServerAppRef r, string key, IReadOnlyList<PortMapping> ports, int? stopTimeout, (string Command, TimeSpan Limit)? release, DeployLog log, CancellationToken ct,
        IServerFill? fill = null)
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
                (made, token) => CheckOnServerAsync(app, deploys, r, made, key, ports, release, log, token, fill),
                beforeStop: () => ShowDownPageAsync(app, log),
                afterSwap: running => HideDownPageAsync(app, log, running),
                ct);
            if (result.Ok)
            {
                await RecordSucceededAsync(deployment);
                return new SwapOutcome(true, false, null, Networks: []);
            }
            if (result.Cancelled) return new SwapOutcome(false, false, "Cancelled", Cancelled: true);
            // Cancelled while its release command ran, in the new container: once the swap has given back what it does (the
            // container before runs again with the app's volumes; a first deploy's stays stopped with its own), it's a
            // cancel, as one during a release command on this host is.
            if (result.Error == ReleaseCancelled)
                return new SwapOutcome(false, result.RolledBack, ReleaseCancelled, Cancelled: true, CancelledHow: result.RolledBack
                    ? "Its release command was stopped with the new container, and the container before runs again with the app's volumes."
                    : "Its release command was stopped with the new container.");
            return new SwapOutcome(false, result.RolledBack, result.Error);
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
    /// Whether a server's new container works: it gets its address, its agent answers (with the app's key), its release
    /// command (when the deploy runs one) works, the app opens its web port there, it stays up (its image's health check
    /// healthy, when it has one), and the app's health URL answers. When its app first answered on the web port is said,
    /// for the downtime.
    /// </summary>
    private async Task<ServerCheck> CheckOnServerAsync(AppDefinition app, IEngineDeploys deploys, ServerAppRef r, ServerContainer made, string key,
        IReadOnlyList<PortMapping> ports, (string Command, TimeSpan Limit)? release, DeployLog log, CancellationToken ct, IServerFill? fill = null)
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
        // A restore's: the backup's data goes back into its volumes while nothing of the app runs, then the app may start.
        if (fill is not null && await PutBackAsync(fill, null, deploys, r, made, log, ct) is { } notBack) return new(notBack);
        if (release is { } r2 && await ReleaseOnServerAsync(app, deploys.Name, address, key, r2.Command, r2.Limit, RunningAsync, log, ct) is { } releaseFailed)
            return new(releaseFailed);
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

    // A restore's data put back into one of the app's new containers there (its own, its Redis's or its Postgres's), said in
    // the log; null when it worked, else why not (the deploy then fails: the container's app never started on half its data).
    private static async Task<string?> PutBackAsync(IServerFill fill, string? member, IEngineDeploys deploys, ServerAppRef r, ServerContainer made, DeployLog log,
        CancellationToken ct)
    {
        var what = member is null ? "its volumes" : $"its {(member == "redis" ? "Redis" : "Postgres")}";
        log.Step(fill.StepFor(member, what, deploys.Name));
        try
        {
            log.Line(await fill.PutBackAsync(member, deploys, member is null ? r : r with { Member = member }, made, ct));
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return $"{fill.FailedFor(what)}: {ex.Message.TrimEnd('.')}.";
        }
    }

    /// <summary>How long past its own time limit a release command on a server may go before the deploy stops waiting for its agent to say it ended.</summary>
    internal static readonly TimeSpan ReleaseGrace = TimeSpan.FromSeconds(30);

    /// <summary>Why a deploy's swap on a server didn't go on: it was cancelled while the release command ran (the deploy is then recorded as cancelled).</summary>
    internal const string ReleaseCancelled = "Cancelled while the release command ran.";

    /// <summary>
    /// The deploy's release command, as the new container's agent runs it before the app: what it prints goes to the deploy's
    /// log as it comes (masked as the log masks), until it ends. Null when it worked (or ran at an earlier start), else why
    /// not, in the deploy's words: it failed, couldn't run, ran past its time limit, the container stopped, or the deploy was
    /// cancelled meanwhile. The swap then puts the container before back.
    /// </summary>
    private async Task<string?> ReleaseOnServerAsync(AppDefinition app, string server, string address, string key, string command, TimeSpan limit,
        Func<Task<bool>> running, DeployLog log, CancellationToken ct)
    {
        log.Step($"Running the release command in the new container, before its app starts: {Security.Masking.Text(command)}");
        log.Line($"{app.Name} is down until it ends: on {server} the new container has the running one's address and volumes, so the two can't run at once.");
        var started = DateTime.UtcNow;
        var giveUp = started + limit + ReleaseGrace;
        var pending = new List<byte>();
        long from = 0;
        // After a drop, what comes first is the rest of a line whose start is gone (it may hold the end of a secret, which the
        // log's mask, by whole values, can't know): it's left out up to the line's end.
        var skipping = false;
        void Say(byte[] bytes, bool all)
        {
            var at = 0;
            if (skipping)
            {
                at = Array.IndexOf(bytes, (byte)'\n') + 1;
                if (at == 0) return;
                skipping = false;
            }
            pending.AddRange(bytes.AsSpan(at));
            int end;
            while ((end = pending.IndexOf((byte)'\n')) >= 0)
            {
                log.Line(System.Text.Encoding.UTF8.GetString([.. pending.Take(end)]).TrimEnd('\r'));
                pending.RemoveRange(0, end + 1);
            }
            if (all && pending.Count > 0)
            {
                log.Line(System.Text.Encoding.UTF8.GetString([.. pending]));
                pending.Clear();
            }
        }
        while (true)
        {
            var state = await Release(address, key, from, CancellationToken.None);
            if (state is not null)
            {
                if (state.Dropped)
                {
                    // A line begun before the drop never ends here: its start goes unsaid too.
                    pending.Clear();
                    skipping = true;
                    log.Line("(Some of what it printed meanwhile isn't kept, as only its last 64 KB are: the log goes on from its next whole line.)");
                }
                from = state.Next;
                var done = state.State is not "running";
                Say(state.Output, done);
                var took = Seconds(DateTime.UtcNow - started);
                switch (state.State)
                {
                    case "succeeded":
                        log.Line($"The release command finished (exit code 0) in {took} s.");
                        return null;
                    case "ran":
                        log.Line("Its release command ran at an earlier start of the new container.");
                        return null;
                    case "timedout":
                        return $"The release command didn't finish within {OneOffRunner.Minutes(limit)}, so it was stopped. Its output is in the log above.";
                    case "failed" when state.Error is { } error:
                        return OneOffRunner.NoShell(error) is { } noShell ? $"{noShell} So the release command couldn't run." : $"The release command couldn't run: {error.TrimEnd('.')}.";
                    case "failed":
                        return $"The release command failed (exit code {state.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}). Its output is in the log above.";
                    case "none":
                        return "Gitberth's agent in the new container ran no release command, so its app wasn't checked.";
                }
            }
            else if (!await running())
            {
                Say([], all: true);
                return "The new container stopped while its release command ran.";
            }
            if (ct.IsCancellationRequested) return ReleaseCancelled;
            if (DateTime.UtcNow >= giveUp)
                return $"The release command didn't finish within {OneOffRunner.Minutes(limit)}, and Gitberth's agent didn't say it stopped it.";
            await Task.Delay(ReleasePoll, CancellationToken.None);
        }
    }

    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);

    // GET /gitberth/release from a byte of its output on; null when the agent doesn't answer (or says nothing readable).
    private static async Task<ReleaseState?> AskReleaseAsync(string address, string key, long from, CancellationToken ct)
    {
        using var api = DockerApi.ForAgent(address, key);
        try
        {
            var answer = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, $"gitberth/release?from={from.ToString(CultureInfo.InvariantCulture)}", timeout: TimeSpan.FromSeconds(10), ct: ct));
            if (answer?["State"] is not JsonValue s || !s.TryGetValue<string>(out var state)) return null;
            var output = answer["Output"] is JsonValue o && o.TryGetValue<string>(out var base64) && base64.Length > 0 ? Convert.FromBase64String(base64) : [];
            return new ReleaseState(state, answer["ExitCode"] is JsonValue c && c.TryGetValue<int>(out var code) ? code : null,
                answer["Error"] is JsonValue e && e.TryGetValue<string>(out var error) ? error : null,
                answer["Next"] is JsonValue n && n.TryGetValue<long>(out var next) ? next : from, output,
                answer["Dropped"] is JsonValue d && d.TryGetValue<bool>(out var dropped) && dropped);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TaskCanceledException or IOException or SocketException or JsonException or FormatException)
        {
            return null;
        }
    }

    // _ping with the key; then the image's health check, when it has one (404 when it has none).
    //
    // The deploy's own checks (this, and AskReleaseAsync) ask the new container's agent directly, not through the engine's
    // faces as everything else has since M5a, and that's on purpose (looked at again in M6a3). Nothing the faces would check
    // is skipped: the address is the one the engine's deploys face read for this very container, which it gives only for a
    // container of this app's, in the server's range, with this install's labels (ProxmoxDeploys.MineAsync), so it's the
    // same container the faces would reach; and the key is the app's own, which this deploy just gave the container (its
    // GITBERTH_AGENT_KEY), the one the faces' AgentKeys would read. Going through the faces would only add ways to fail a
    // deploy that works: right after a first deploy, AgentKeys can still keep "no key" for the app for up to 5 minutes, and
    // the faces find a container in the list the engine keeps, which lags a new one by about 10 seconds.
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
    /// Gitberth's agent added to the image (<see cref="ServerImages"/>), with run.json and the app's config files (each at
    /// its path, with its mode), tagged on this host for as long as it's saved, then shipped to the server as a template:
    /// nothing is sent when the server has that template already. The layer's build context (the config files' contents,
    /// secret ones too, among it) goes as soon as it's built. The archive is a file in the deploy's own work folder for as
    /// long as it's shipped, and goes whatever happens (a restart in the middle leaves it to start-up, which clears the work
    /// folder); so does the layered image's tag, and the image with it (nothing else uses it). Where the engine's BuildKit
    /// builds it, its build cache keeps the context and the layer until it's cleared or cleaned up (documented). A cancel
    /// stops the upload: nothing of the app has changed yet. The template's name on the server, and the layered image's size.
    /// </summary>
    private async Task<(string Template, long Bytes)> ShipAsync(AppDefinition app, ServerAppRef r, string image, JsonObject run, IEngineDeploys deploys, int deployment,
        string workDir, DeployLog log, CancellationToken ct)
    {
        var agent = (agentFiles ?? new AgentFiles()).PathFor(ServerImages.Platform) ?? throw new DeployException(ServerImages.NoAgent);
        var dir = Path.Combine(workDir, "agent-layer");
        // One of the app's databases (r.Member) gets the agent alone: the app's config files are the app's.
        var tag = $"{ServerImages.Repository}/{app.Slug}{(r.Member is { } member ? "--" + member : "")}:{deployment.ToString(CultureInfo.InvariantCulture)}";
        ProcessResult built;
        try
        {
            Directory.CreateDirectory(dir);
            File.Copy(agent, Path.Combine(dir, "gitberth-agent"), overwrite: true);
            await File.WriteAllTextAsync(Path.Combine(dir, "run.json"), run.ToJsonString(), CancellationToken.None);
            IReadOnlyList<Workbench.ImageConfigFile> configs = r.Member is null ? await ConfigsForServerAsync(app, Path.Combine(dir, ServerImages.ConfigsFolder), log) : [];
            var dockerfile = Path.Combine(dir, "Dockerfile");
            await File.WriteAllTextAsync(dockerfile, ServerImages.Dockerfile(image, [.. configs.Select(c => ($"{ServerImages.ConfigsFolder}/{c.File}", c.Path))]), CancellationToken.None);
            log.Step($"Adding Gitberth's agent to {image}");
            List<string> args = ["build", "--provenance=false", "--sbom=false", "--platform", ServerImages.Platform, "-t", tag, "-f", dockerfile, dir];
            var can = await BuildsCanAsync(ct);
            // FROM an image only the engine has: where BuildKit isn't the engine's own, the engine's own builder builds it.
            var onEngine = Engines.EngineBuilds.OnEnginesBuilder(can, args);
            built = await _docker.BuildAsync(onEngine ?? Engines.EngineBuilds.Landing(can, args),
                new ProcessOptions { Environment = onEngine is null ? null : Engines.EngineBuilds.EnginesBuilderEnvironment, MaxCapture = 16 * 1024 }, ct);
        }
        finally
        {
            // The config files' contents are in the image now: their copies here go at once.
            DeployPaths.TryDeleteDirectory(dir);
        }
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
                var saved = await _docker.SaveImageAsync(tag, archive, ServerImages.Platform, new ProcessOptions { MaxCapture = 16 * 1024 }, ct);
                // An engine older than Docker 28 saves one platform as it is, and doesn't take --platform.
                if (!saved.Ok && saved.ErrorText.Contains("platform", StringComparison.OrdinalIgnoreCase))
                    saved = await _docker.SaveImageAsync(tag, archive, null, new ProcessOptions { MaxCapture = 16 * 1024 }, ct);
                if (!saved.Ok) throw new DeployException($"Saving the image for {deploys.Name} failed: {LastLine(saved.ErrorText)}");
                // A server makes its container from an OCI image layout: Docker's older archive (Podman's save) is turned into one.
                bool made;
                try
                {
                    made = await Engines.OciLayout.MakeOciArchiveAsync(archive, tag, ct);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException)
                {
                    throw new DeployException($"Making an OCI image of it for {deploys.Name} failed: {ex.Message.TrimEnd('.')}.");
                }
                if (made) log.Line("This host saves images in Docker's older archive: they're made an OCI image for the server.");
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
            await _docker.RemoveImageAsync(tag, CancellationToken.None);
        }
    }

    // The app's config files for the layer a deploy ships (Workbench.ConfigFiles), written into the build context's folder,
    // each with its mode; said by their paths and modes, never their contents. None without the config files' service.
    private async Task<IReadOnlyList<Workbench.ImageConfigFile>> ConfigsForServerAsync(AppDefinition app, string folder, DeployLog log)
    {
        if (configFiles is null) return [];
        try
        {
            var files = await configFiles.ForImageAsync(app, folder, CancellationToken.None);
            if (files.Count > 0)
                log.Line($"Its config files, in the image as files of their own: {string.Join(", ", files.Select(f => $"{f.Path} ({Workbench.ConfigFiles.ModeText(f.Mode)})"))}.");
            return files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeployException($"Its config files couldn't be written for the image ({ex.Message.TrimEnd('.')}).");
        }
    }

    // An image as `docker image inspect` gives it; null when this host hasn't got it. On Podman, whose Docker API (the one the
    // docker CLI asks) leaves the image's health check out, it's the one Gitberth's own API client reads, from Podman's own API.
    private async Task<ImageInspect?> InspectImageAsync(string image)
    {
        var r = await _docker.ImageInspectAsync(image, new ProcessOptions { MaxCapture = 4 * 1024 * 1024 }, CancellationToken.None);
        if ((r.Ok ? ImageInspect.Parse(r.StdOut) : null) is not { } facts) return null;
        if (facts.Config["Healthcheck"] is null && await engines.Home.ReadKindAsync() == Engines.EngineKind.Podman
            && ((await engines.Home.Api.InspectImageAsync(facts.Id.Length > 0 ? facts.Id : image))?["Config"] as JsonObject)?["Healthcheck"] is JsonObject check)
            facts.Config["Healthcheck"] = check.DeepClone();
        return facts;
    }
}
