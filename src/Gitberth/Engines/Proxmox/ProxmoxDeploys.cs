using System.Globalization;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// A Proxmox server's deploys face (<see cref="IEngineDeploys"/>): the app's image shipped as a container template, its
/// containers made from it on the engine's node (an app container: Proxmox unpacks the image, and Gitberth's agent is its
/// first process), started, stopped, renamed and destroyed, and its volumes (mount points) moved from one container to the
/// next. Read on the test server: a create takes about 2 s, a PUT of the configuration a fraction of a second (a new mount
/// point included), a move of a mount point between two stopped containers about half a second.
/// <para>
/// The guard: before it changes a container, it reads the container's configuration again, there and then, and goes on
/// only when the container's number is inside the engine's range (VmidFrom to VmidTo) and its notes' labels carry this
/// Gitberth's install ID and the app's ID. Anything else is refused, whatever its name. Templates: only the app's own
/// names (<see cref="ServerNames.TemplatePrefix"/>) on the engine's template storage are shipped or deleted. The app's
/// network card address is its alone: no container is made while one that isn't the app's has it, and none is started
/// while another with it runs, whichever node of the cluster it's on.
/// </para>
/// </summary>
internal sealed class ProxmoxDeploys(ProxmoxEngine engine) : IEngineDeploys
{
    /// <summary>How long a create may take (a big image's unpacking).</summary>
    internal static readonly TimeSpan CreateWait = TimeSpan.FromMinutes(10);

    // How many numbers a create tries when another guest takes the one it picked meanwhile.
    private const int Attempts = 5;

    private const long MiB = 1024 * 1024;

    /// <summary>The waits between tries at deleting a volume a destroy left behind (its file system can stay in use for a moment).</summary>
    internal IReadOnlyList<TimeSpan> LeftoverWaits { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)];

    private ProxmoxApi Api => engine.Client;

    private ProxmoxServer Server => engine.Server;

    private string NodePath => $"nodes/{Uri.EscapeDataString(Server.Node)}";

    private string ContainerPath(int vmid) => $"{NodePath}/lxc/{vmid.ToString(CultureInfo.InvariantCulture)}";

    public string Name => engine.Name;

    public string? EnvProblem(string name, string value) => ProxmoxEnv.Problem(name, value);

    /// <summary>Its Proxmox VE older than <see cref="ProxmoxEngine.AppsSince"/>, said (its version is asked once, and kept).</summary>
    public async Task<string?> WhyNotAppsAsync(CancellationToken ct = default)
    {
        try
        {
            return engine.WhyNoApps(await engine.VersionAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default)
    {
        if (!fileName.StartsWith(ServerNames.TemplatePrefix(app), StringComparison.Ordinal) || !fileName.EndsWith(".tar", StringComparison.Ordinal)
            || fileName.IndexOfAny(['/', '\\', ' ']) >= 0)
            throw new EngineException(400, $"{fileName} isn't a name of {app.Slug}'s templates, so it isn't shipped to {Name}.");
        var volume = TemplateVolume(fileName);
        // The same name is the same image (its ID is in it): what's there already is used.
        if ((await Api.ContentAsync(Server.Node, Server.TemplateStorage, "vztmpl", ct)).Contains(volume, StringComparer.Ordinal)) return volume;
        await Api.UploadAsync(Server.Node, Server.TemplateStorage, "vztmpl", fileName, archive, ct);
        return volume;
    }

    public async Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default) =>
        [.. (await Api.ContentAsync(Server.Node, Server.TemplateStorage, "vztmpl", ct)).Where(v => IsAppsTemplate(app, v)).Order(StringComparer.Ordinal)];

    public async Task<IReadOnlyList<string>> InstallTemplatesAsync(string installId, CancellationToken ct = default) =>
        [.. (await Api.ContentAsync(Server.Node, Server.TemplateStorage, "vztmpl", ct))
            .Where(v => v.StartsWith(TemplateVolume(""), StringComparison.Ordinal) && ServerNames.TemplateSlug(v, installId) is not null).Order(StringComparer.Ordinal)];

    public async Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default)
    {
        if (!IsAppsTemplate(app, template)) throw new EngineException(403, $"{template} isn't one of {app.Slug}'s templates on {Name}, so it's left alone.");
        try
        {
            await Api.DeleteContentAsync(Server.Node, Server.TemplateStorage, template, ct);
        }
        catch (EngineException ex) when (ex.NotFound)
        {
            // Gone already.
        }
    }

    // local:vztmpl/gitberth-shop-3f2a9c1d-….tar
    private string TemplateVolume(string fileName) => $"{Server.TemplateStorage}:vztmpl/{fileName}";

    private bool IsAppsTemplate(ServerAppRef app, string volume) =>
        volume.StartsWith(TemplateVolume(ServerNames.TemplatePrefix(app)), StringComparison.Ordinal) && volume.EndsWith(".tar", StringComparison.Ordinal);

    public async Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default)
    {
        var found = new List<ServerContainer>();
        // The node's own list, read now: the cluster's lags, and a container made a moment ago isn't in it yet.
        foreach (var (vmid, status) in (await Api.NodeContainersAsync(Server.Node, ct)).Where(c => InRange(c.Vmid)).OrderBy(c => c.Vmid))
        {
            ProxmoxConfig config;
            try
            {
                config = await Api.ConfigAsync(Server.Node, vmid, ct);
            }
            catch (EngineException ex) when (ex.NotFound)
            {
                continue;
            }
            if (Of(app, vmid, config, status == "running") is { } container) found.Add(container);
        }
        return found;
    }

    private bool InRange(int vmid) => vmid >= Server.VmidFrom && vmid <= Server.VmidTo;

    // The container as one of the app's, or null when it isn't the app's: outside the range, or its labels don't say so.
    private ServerContainer? Of(ServerAppRef app, int vmid, ProxmoxConfig config, bool running)
    {
        if (!InRange(vmid)) return null;
        var labels = ProxmoxNotes.Read(config.Description).Labels;
        if (!ServerNames.IsApps(labels, app)) return null;
        return new ServerContainer(vmid, config.Hostname, running, config.Nics.FirstOrDefault()?.MacAddress ?? "", config.MountPoints, labels, config.RootVolume,
            IsHeld(config));
    }

    /// <summary>
    /// One of the app's containers read now (its configuration and its state), or a refusal: one that isn't the app's (by its
    /// number and its labels) is never changed. A container that isn't there is a 404.
    /// </summary>
    private async Task<(ServerContainer Container, ProxmoxConfig Config)> MineAsync(ServerAppRef app, int vmid, CancellationToken ct)
    {
        if (!InRange(vmid)) throw NotTheApps(app, vmid);
        var config = await Api.ConfigAsync(Server.Node, vmid, ct);
        var status = await Api.StatusAsync(Server.Node, vmid, ct);
        return (Of(app, vmid, config, status.Status == "running") ?? throw NotTheApps(app, vmid), config);
    }

    private EngineException NotTheApps(ServerAppRef app, int vmid) =>
        new(403, $"Container {vmid.ToString(CultureInfo.InvariantCulture)} on {Name} isn't one Gitberth made for {app.Slug}, so it's left alone.");

    public async Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default)
    {
        if (!IsAppsName(app, spec.Name)) throw new EngineException(400, $"{spec.Name} isn't a name of {app.Slug}'s containers.");
        if (!spec.Template.StartsWith(TemplateVolume(""), StringComparison.Ordinal)) throw new EngineException(400, $"{spec.Template} isn't on {Server.TemplateStorage}.");
        if (!ServerNames.IsMac(spec.Mac)) throw new EngineException(400, $"{spec.Mac} isn't a network card's address.");
        // The app's own labels whatever the spec says: they're what lets Gitberth change it later.
        var labels = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal);
        foreach (var (key, value) in ServerNames.LabelsOf(app)) labels[key] = value;
        var notes = ProxmoxNotes.Write(spec.About, spec.Image, labels, spec.Ports);
        if (notes.Length > ProxmoxNotes.MaxLength)
            throw new EngineException(400, $"The container's notes would be {notes.Length} characters, and Proxmox keeps {ProxmoxNotes.MaxLength}: its labels are too long.");
        // The app's card on a container that isn't one of the app's (renamed out of its labels, outside the range Gitberth may
        // use, on another node): a new one beside it would share its address on the LAN, at once or when the server boots.
        if ((await WithCardAsync(spec.Mac, ct)).FirstOrDefault(c => !c.Apps(app)) is { } other)
            throw new EngineException(409, $"Container {Number(other.Vmid)} ({other.Name}) on {Name} has the network card address {app.Slug}'s containers have ({spec.Mac}), "
                + "so no container of the app is made beside it: two cards with one address can't share the LAN. Give that one another address, or delete it, then deploy again.");
        var tags = new[] { ServerNames.Tag }.Concat(spec.Tags).Distinct(StringComparer.Ordinal);
        var form = new Dictionary<string, string>
        {
            ["ostemplate"] = spec.Template,
            ["hostname"] = spec.Name,
            // Thin on a thin storage: the size is what it may grow to, and costs what it uses.
            ["rootfs"] = $"{Server.DiskStorage}:{spec.RootGiB.ToString(CultureInfo.InvariantCulture)}",
            // host-managed: Proxmox runs DHCP for it (an app's image has no DHCP client), and the LAN gives the card its address.
            ["net0"] = $"name=eth0,bridge={Server.Bridge},hwaddr={spec.Mac},ip=dhcp,host-managed=1",
            ["unprivileged"] = "1",
            // Not before it takes over: the one that runs starts at boot, never one of the same card beside it.
            ["onboot"] = "0",
            ["tags"] = string.Join(';', tags),
            ["description"] = notes,
        };
        var vmid = await MakeAsync(form, ct);
        try
        {
            // Proxmox takes what it runs and its environment from the image at create, whatever the create says: they're set now.
            var config = new Dictionary<string, string>
            {
                ["entrypoint"] = EntrypointFor(spec.ReleaseFor, spec.Hold),
                ["env"] = ProxmoxEnv.Encode(spec.Env),
            };
            var memory = spec.MemoryMib ?? (int)Math.Max(512, (await engine.NodeAsync(ct)).MemoryBytes / MiB);
            config["memory"] = memory.ToString(CultureInfo.InvariantCulture);
            // As much swap as memory, as Docker gives a container with a memory limit; none beside all of the node's memory.
            config["swap"] = (spec.MemoryMib ?? 0).ToString(CultureInfo.InvariantCulture);
            if (spec.Cpus is > 0 and var cpus)
            {
                config["cores"] = Math.Max(1, (int)Math.Ceiling(cpus)).ToString(CultureInfo.InvariantCulture);
                config["cpulimit"] = cpus.ToString("0.##", CultureInfo.InvariantCulture);
            }
            for (var i = 0; i < spec.NewVolumes.Count; i++) config[$"mp{i.ToString(CultureInfo.InvariantCulture)}"] = MountPoint(spec.NewVolumes[i]);
            await Api.PutAsync($"{ContainerPath(vmid)}/config", config, ct);
        }
        catch
        {
            // Never run and its volumes new: it goes, with them.
            try
            {
                await DestroyCoreAsync(vmid, withVolumes: true, CancellationToken.None);
            }
            catch (EngineException)
            {
                // What's left is the app's (its labels say so): the next deploy or the app's removal finds it.
            }
            throw;
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
        return (await MineAsync(app, vmid, ct)).Container;
    }

    /// <summary>What every app container runs: Gitberth's agent, which starts the image's own command (run.json).</summary>
    public const string AgentEntrypoint = "/.gitberth/gitberth-agent run";

    /// <summary>
    /// A container's first process: the agent, and for a deploy whose release command runs in it, --release with the deploy's
    /// number (Proxmox splits the line at its spaces); for a restore's, --hold (its app waits for its data).
    /// </summary>
    public static string EntrypointFor(int? release, bool hold = false) =>
        (release is int deployment ? $"{AgentEntrypoint} --release {deployment.ToString(CultureInfo.InvariantCulture)}" : AgentEntrypoint) + (hold ? " --hold" : "");

    /// <summary>
    /// Where a move's or a save's held start keeps the agent's own files (its --dir), the copy's number after it: a folder of
    /// its own, so the hold-done a restore's hold left in /.gitberth never lets the app start (that one holds only at a first start).
    /// </summary>
    public const string HeldDir = "/.gitberth/held-";

    private static bool IsHeld(ProxmoxConfig config) => config.Entrypoint?.Contains(" --dir " + HeldDir, StringComparison.Ordinal) == true;

    /// <summary>A move's or a save's held start: the agent answers, the app doesn't start, for as long as the line stays.</summary>
    public static string HeldEntrypoint(int heldFor) => $"{AgentEntrypoint} --dir {HeldDir}{heldFor.ToString(CultureInfo.InvariantCulture)} --hold";

    public async Task<bool> HoldAsync(ServerAppRef app, int vmid, int? heldFor, CancellationToken ct = default)
    {
        var (_, config) = await MineAsync(app, vmid, ct);
        var was = IsHeld(config);
        if (heldFor is null && !was) return false;
        try
        {
            await Api.PutAsync($"{ContainerPath(vmid)}/config", new Dictionary<string, string> { ["entrypoint"] = heldFor is int id ? HeldEntrypoint(id) : AgentEntrypoint }, ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
        return was;
    }

    public async Task<Stream> ReadFilesAsync(ServerAppRef app, int vmid, string path, bool pauseApp, CancellationToken ct = default)
    {
        var id = await AgentTargetAsync(app, vmid, ct);
        return await engine.ViaAgentAsync(id, "Copying files out of a container", a => a.Api.GetArchiveAsync(a.Name, path, pauseApp, ct), null, ct);
    }

    public async Task WriteFilesAsync(ServerAppRef app, int vmid, string path, Stream tar, CancellationToken ct = default)
    {
        var id = await AgentTargetAsync(app, vmid, ct);
        var sent = new ProxmoxDockerApi.CountingReadStream(tar);
        await engine.ViaAgentAsync(id, "Copying files into a container", async a =>
        {
            await a.Api.PutArchiveAsync(a.Name, path, sent, ct);
            return true;
        }, () => sent.Count == 0, ct);
    }

    public async Task LetStartAsync(ServerAppRef app, int vmid, CancellationToken ct = default)
    {
        var id = await AgentTargetAsync(app, vmid, ct);
        await engine.ViaAgentAsync(id, "Letting a held container start its app", async a =>
        {
            await a.Api.SendAsync(HttpMethod.Post, "gitberth/start", ct: ct);
            return true;
        }, null, ct);
    }

    public async Task<Backup.ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
        Stream? stdout, CancellationToken ct = default)
    {
        var id = await AgentTargetAsync(app, vmid, ct);
        var input = stdin is null ? null : new ProxmoxDockerApi.CountingReadStream(stdin);
        var output = stdout is null ? null : new ProxmoxDockerApi.CountingWriteStream(stdout);
        return await engine.ViaAgentAsync(id, "Running a command in a container", a => a.Api.ExecAsync(a.Name, command, env, input, output, ct),
            () => (input?.Count ?? 0) == 0 && (output?.Count ?? 0) == 0, ct);
    }

    public async Task SetAsideAsync(ServerAppRef app, int vmid, int stopSeconds, CancellationToken ct = default)
    {
        if (app.Member == ServerNames.Aside) throw new EngineException(400, $"Container {Number(vmid)} is set aside already.");
        var (c, config) = await MineAsync(app, vmid, ct);
        if (c.Running) await StopAsync(app, vmid, stopSeconds, ct);
        var labels = new Dictionary<string, string>(c.Labels, StringComparer.Ordinal)
        {
            [ServerNames.MemberLabel] = ServerNames.Aside,
            [ServerNames.AsideLabel] = $"{app.Member}|{c.Name}|{(config.OnBoot ? "1" : "0")}|{(c.Running ? "1" : "0")}",
        };
        await RelabelAsync(vmid, config, labels, ServerNames.Member(app.Slug, ServerNames.Aside), startsAtBoot: false, ct);
    }

    public async Task<(ServerContainer Container, bool Ran)> BringBackAsync(ServerAppRef app, int vmid, CancellationToken ct = default)
    {
        var (c, config) = await MineAsync(app with { Member = ServerNames.Aside }, vmid, ct);
        var was = c.Labels.GetValueOrDefault(ServerNames.AsideLabel, "").Split('|');
        var mine = app with { Member = was.Length == 4 && was[0].Length > 0 ? was[0] : null };
        var name = was.Length == 4 && IsAppsName(mine, was[1]) ? was[1] : mine.Member is { } member ? ServerNames.Member(app.Slug, member) : ServerNames.Current(app.Slug);
        var labels = new Dictionary<string, string>(c.Labels, StringComparer.Ordinal);
        labels.Remove(ServerNames.AsideLabel);
        if (mine.Member is { } own) labels[ServerNames.MemberLabel] = own;
        else labels.Remove(ServerNames.MemberLabel);
        await RelabelAsync(vmid, config, labels, name, startsAtBoot: was.Length == 4 && was[2] == "1", ct);
        return ((await MineAsync(mine, vmid, ct)).Container, was.Length == 4 && was[3] == "1");
    }

    // A container's labels, name and start at boot changed together (its notes rewritten, what's above Gitberth's block kept).
    private async Task RelabelAsync(int vmid, ProxmoxConfig config, IReadOnlyDictionary<string, string> labels, string name, bool startsAtBoot, CancellationToken ct)
    {
        try
        {
            await Api.PutAsync($"{ContainerPath(vmid)}/config", new Dictionary<string, string>
            {
                ["hostname"] = name,
                ["onboot"] = startsAtBoot ? "1" : "0",
                ["description"] = ProxmoxNotes.Relabel(config.Description, labels),
            }, ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
    }

    // The engine's ID of one of the app's containers, read now (the app's, by its number and its labels), for its agent; one
    // that doesn't run has no agent to reach.
    private async Task<string> AgentTargetAsync(ServerAppRef app, int vmid, CancellationToken ct)
    {
        var (c, config) = await MineAsync(app, vmid, ct);
        if (!c.Running) throw new EngineException(409, $"{c.Name} ({Number(vmid)}) on {Name} doesn't run, so Gitberth's agent in it can't be reached.");
        return ProxmoxText.ContainerId(engine.Id, Server.Node, vmid, config.Created?.ToString(CultureInfo.InvariantCulture) ?? config.RootVolume ?? "");
    }

    // A new volume as a mount point's value: a disk of its own on the disk storage, thin, mounted at its path.
    private string MountPoint(NewVolume v) => $"{Server.DiskStorage}:{v.SizeGiB.ToString(CultureInfo.InvariantCulture)},mp={v.Path}{(v.ReadOnly ? ",ro=1" : "")}";

    private static string Number(int vmid) => vmid.ToString(CultureInfo.InvariantCulture);

    // A container that has a network card with this address: which it is, and whether it's one of an app's (by its number
    // in the range and its labels).
    private sealed record CardHolder(int Vmid, string Name, string Node, bool InRange, IReadOnlyDictionary<string, string> Labels)
    {
        // The app's, or one of its set aside (a restore's Replace keeps it, stopped, until the restored app works).
        public bool Apps(ServerAppRef app) => InRange && (ServerNames.IsApps(Labels, app) || ServerNames.IsApps(Labels, app with { Member = ServerNames.Aside }));
    }

    // Every container of the cluster with a network card of this address, read now: the cluster's list (another node's
    // containers too) with the node's own (a container made a moment ago isn't in the cluster's yet).
    private async Task<List<CardHolder>> WithCardAsync(string mac, CancellationToken ct)
    {
        var guests = (await Api.GuestsAsync(ct)).Where(g => g.Container).Select(g => (g.Node, g.Vmid))
            .Concat((await Api.NodeContainersAsync(Server.Node, ct)).Select(c => (Node: Server.Node, c.Vmid)))
            .Distinct().OrderBy(g => g.Vmid).ToList();
        var found = new List<CardHolder>();
        foreach (var (node, vmid) in guests)
        {
            ProxmoxConfig config;
            try
            {
                config = await Api.ConfigAsync(node, vmid, ct);
            }
            catch (EngineException ex) when (ex.NotFound)
            {
                continue;
            }
            if (config.Nics.Any(n => string.Equals(n.MacAddress, mac, StringComparison.OrdinalIgnoreCase)))
                found.Add(new CardHolder(vmid, config.Hostname, node, node == Server.Node && InRange(vmid), ProxmoxNotes.Read(config.Description).Labels));
        }
        return found;
    }

    public async Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default)
    {
        var (c, _) = await MineAsync(app, vmid, ct);
        if (volumes.Count == 0) return c;
        if (c.Running) throw new EngineException(409, $"A volume is added to a stopped container only: {c.Name} runs.");
        var free = Enumerable.Range(0, 256).Select(i => $"mp{i.ToString(CultureInfo.InvariantCulture)}").Where(k => c.Volumes.All(v => v.Key != k));
        try
        {
            await Api.PutAsync($"{ContainerPath(vmid)}/config", volumes.Zip(free).ToDictionary(p => p.Second, p => MountPoint(p.First)), ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
        return (await MineAsync(app, vmid, ct)).Container;
    }

    // Its number: the first free one in the range, counting every guest of the cluster (VMs too) and the node's own list,
    // asked of the cluster right before the create; another taken meanwhile is passed over.
    private async Task<int> MakeAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        var taken = (await Api.GuestsAsync(ct)).Select(g => g.Vmid).Concat((await Api.NodeContainersAsync(Server.Node, ct)).Select(c => c.Vmid)).ToHashSet();
        var tried = 0;
        foreach (var vmid in Enumerable.Range(Server.VmidFrom, Math.Max(0, Server.VmidTo - Server.VmidFrom + 1)).Where(v => !taken.Contains(v)))
        {
            if (!await Api.IsFreeAsync(vmid, ct)) continue;
            form["vmid"] = vmid.ToString(CultureInfo.InvariantCulture);
            try
            {
                await Api.RunAsync(HttpMethod.Post, $"{NodePath}/lxc", form, CreateWait, ct);
                return vmid;
            }
            catch (EngineException ex) when (Taken(ex) && ++tried < Attempts)
            {
                // Made by someone else between the ask and the create: the next one.
            }
        }
        throw new EngineException(409, $"Every container number Gitberth may use on {Name} ({Server.VmidFrom}-{Server.VmidTo}) is taken. Free one, or widen the range in Settings › Engines.");
    }

    // Proxmox's words for a number that's in use: "CT 9001 already exists on node …", "guest ID 9001 is already in use".
    private static bool Taken(EngineException ex) =>
        ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase);

    // The app's own four names; one of its databases' has its own one only.
    private static bool IsAppsName(ServerAppRef app, string name) => app.Member is { } member
        ? name == ServerNames.Member(app.Slug, member)
        : name == ServerNames.Current(app.Slug) || name == ServerNames.Next(app.Slug) || name == ServerNames.Previous(app.Slug) || name == ServerNames.Old(app.Slug);

    public async Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default)
    {
        var (c, _) = await MineAsync(app, vmid, ct);
        if (c.Running) return;
        // Another container with its card that runs (one of the app's renamed by hand, one outside the range, another node's):
        // the two would share an address on the LAN.
        foreach (var other in c.Mac.Length == 0 ? [] : (await WithCardAsync(c.Mac, ct)).Where(o => o.Vmid != vmid))
            if ((await Api.StatusAsync(other.Node, other.Vmid, ct)).Status == "running")
                throw new EngineException(409, $"Container {Number(other.Vmid)} ({other.Name}) on {Name} runs with the network card address {c.Name} has ({c.Mac}), "
                    + $"so {c.Name} isn't started beside it: two cards with one address can't share the LAN. Stop that one first.");
        try
        {
            await Api.StartAsync(Server.Node, vmid, ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
    }

    public async Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default)
    {
        var (c, _) = await MineAsync(app, vmid, ct);
        if (!c.Running) return;
        try
        {
            if (timeoutSeconds <= 0) await Api.StopAsync(Server.Node, vmid, ct);
            else await Api.ShutdownAsync(Server.Node, vmid, timeoutSeconds, force: true, ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
    }

    public async Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default)
    {
        var (source, _) = await MineAsync(app, from, ct);
        var (target, _) = await MineAsync(app, to, ct);
        if (source.Running || target.Running)
            throw new EngineException(409, $"A volume moves between stopped containers only: {(source.Running ? source.Name : target.Name)} runs.");
        if (source.Volumes.FirstOrDefault(v => v.Key == key) is null) throw new EngineException(404, $"{source.Name} has no volume {key}.");
        var free = target.Volumes.All(v => v.Key != key) ? key
            : Enumerable.Range(0, 256).Select(i => $"mp{i.ToString(CultureInfo.InvariantCulture)}").First(k => target.Volumes.All(v => v.Key != k));
        try
        {
            await Api.RunAsync(HttpMethod.Post, $"{ContainerPath(from)}/move_volume", new Dictionary<string, string>
            {
                ["volume"] = key,
                ["target-vmid"] = to.ToString(CultureInfo.InvariantCulture),
                ["target-volume"] = free,
            }, TimeSpan.FromMinutes(5), ct);
        }
        finally
        {
            engine.Touched(Server.Node, from);
            engine.Touched(Server.Node, to);
        }
    }

    public async Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default)
    {
        if (!IsAppsName(app, name)) throw new EngineException(400, $"{name} isn't a name of {app.Slug}'s containers.");
        await MineAsync(app, vmid, ct);
        try
        {
            await Api.PutAsync($"{ContainerPath(vmid)}/config", new Dictionary<string, string> { ["hostname"] = name, ["onboot"] = startsAtBoot ? "1" : "0" }, ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
    }

    public async Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default)
    {
        var (c, _) = await MineAsync(app, vmid, ct);
        // The app's data lives in its volumes: a container that holds any goes only with the app.
        if (!withVolumes && c.Volumes.Count > 0)
            throw new EngineException(409, $"{c.Name} holds {app.Slug}'s data ({string.Join(", ", c.Volumes.Select(v => v.Path))}), so it isn't destroyed.");
        await DestroyCoreAsync(vmid, withVolumes, ct);
    }

    // Stopped at once when it runs, then destroyed (purged: out of backup jobs and replication too), with its own disk and,
    // with withVolumes, its volumes and any disk of its number nothing names. A disk the destroy left behind (its file
    // system still in use for a moment, after a start that failed) is deleted again, a few times.
    private async Task DestroyCoreAsync(int vmid, bool withVolumes, CancellationToken ct)
    {
        var config = await Api.ConfigAsync(Server.Node, vmid, ct);
        var disks = new[] { config.RootVolume }.Concat(withVolumes ? config.MountPoints.Select(m => m.Volume) : [])
            .OfType<string>().Where(v => v.Contains(':', StringComparison.Ordinal) && !v.StartsWith('/')).Distinct(StringComparer.Ordinal).ToList();
        try
        {
            if ((await Api.StatusAsync(Server.Node, vmid, ct)).Status == "running") await Api.StopAsync(Server.Node, vmid, ct);
            var query = new Dictionary<string, string> { ["purge"] = "1" };
            if (withVolumes) query["destroy-unreferenced-disks"] = "1";
            await Api.RunAsync(HttpMethod.Delete, ContainerPath(vmid), query, TimeSpan.FromMinutes(5), ct);
        }
        finally
        {
            engine.Touched(Server.Node, vmid);
        }
        var left = new List<string>();
        foreach (var disk in disks)
        {
            var storage = disk[..disk.IndexOf(':')];
            var gone = false;
            foreach (var wait in LeftoverWaits.Prepend(TimeSpan.Zero))
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                try
                {
                    if (!(await Api.ContentAsync(Server.Node, storage, ct: ct)).Contains(disk, StringComparer.Ordinal))
                    {
                        gone = true;
                        break;
                    }
                    await Api.DeleteContentAsync(Server.Node, storage, disk, ct);
                    gone = true;
                    break;
                }
                catch (EngineException ex) when (ex.NotFound)
                {
                    gone = true;
                    break;
                }
                catch (EngineException)
                {
                    // Still in use: tried again after the next wait.
                }
            }
            if (!gone) left.Add(disk);
        }
        if (left.Count > 0)
            throw new EngineException(0, $"Container {vmid.ToString(CultureInfo.InvariantCulture)} is gone from {Name}, but {string.Join(", ", left)} stayed there (still in use): delete {(left.Count == 1 ? "it" : "them")} in Proxmox.");
    }

    public async Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default)
    {
        var (c, _) = await MineAsync(app, vmid, ct);
        if (!c.Running) return null;
        var cards = await Api.InterfacesAsync(Server.Node, vmid, ct);
        return (cards.FirstOrDefault(i => i.Name == "eth0") ?? cards.FirstOrDefault(i => i.Name != "lo"))?.Ipv4;
    }

    public async Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => (await MineAsync(app, vmid, ct)).Container.Running;
}
