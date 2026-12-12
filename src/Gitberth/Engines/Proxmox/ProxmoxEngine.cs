using System.Globalization;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>A Proxmox server as its row in the Engines table describes it, without its token.</summary>
/// <param name="Address">Where its API answers: host:port.</param>
/// <param name="Node">The node Gitberth's own containers go on; its CPUs and memory are the engine's host's.</param>
public sealed record ProxmoxServer(string Id, string Name, string Address, string Node, string TemplateStorage, string DiskStorage,
    string Bridge, int VmidFrom, int VmidTo)
{
    /// <summary>The server a row describes.</summary>
    public static ProxmoxServer Of(EngineDefinition row) =>
        new(row.Id, row.Name, row.Address, row.Node, row.TemplateStorage, row.DiskStorage, row.Bridge, row.VmidFrom, row.VmidTo);
}

/// <summary>
/// A Proxmox server's LXC containers (every node's, one cluster), reached through the faces every engine has, shaped like
/// Docker's (<see cref="IEngine"/>), and made from Proxmox's answers (<see cref="ProxmoxApi"/>; the shapes are
/// <see cref="ProxmoxShapes"/>'). Its faces read and power: they list, inspect and read stats, start, stop and restart,
/// and tell what changes as Docker-shaped events, polled (Proxmox has no event stream). Gitberth's own apps are deployed
/// there through its deploys face (<see cref="Deploys"/>: <see cref="ProxmoxDeploys"/>). What else Docker does isn't
/// available on it yet, and says so.
/// <para>
/// Proxmox's list of guests (cluster/resources) is what its own status loop last read, about every ten seconds: every list
/// starts from it, with what's kept of each container (its configuration, and while it runs its addresses) read again when
/// its row says it changed or every few minutes. A container Gitberth started or stopped itself, or one Proxmox hasn't read
/// yet, is read live until the loop catches up, and so is the one an inspect asks for.
/// </para>
/// </summary>
public sealed partial class ProxmoxEngine : IEngine, IDisposable
{
    /// <summary>
    /// What it can do through Gitberth so far, for every container on it: each has an address of its own on the LAN, and
    /// Gitberth deploys apps there (it makes, replaces and removes their containers, through <see cref="Deploys"/>). Proxmox
    /// itself also changes CPUs and memory live and takes snapshots, but Gitberth doesn't ask it to yet, so they aren't
    /// claimed until it does. Commands, logs, files and health checks come with Gitberth's agent, in the containers
    /// Gitberth made there for its apps: those can do <see cref="AgentCapabilities"/> too (<see cref="CanForAsync"/>), the
    /// owner's own can't. Not at all yet: published host ports, names on a network, Compose, builds, shared volumes,
    /// Gitberth's helpers or an event stream.
    /// </summary>
    public const EngineCan Capabilities = EngineCan.OwnLanAddress | EngineCan.Creates;

    /// <summary>
    /// The first Proxmox VE that makes a container from an OCI image (a tech preview there): Gitberth's apps need it. An
    /// older server's containers are looked at, started and stopped, and no app is made there (<see cref="Can"/>).
    /// </summary>
    public static readonly Version AppsSince = new(9, 1);

    /// <summary>How long what's kept of a container (its configuration, its addresses) is used before it's read again.</summary>
    internal static readonly TimeSpan KeepDetails = TimeSpan.FromMinutes(5);

    /// <summary>How long a container Gitberth changed is read live: until Proxmox's status loop (every 10 s) has caught up.</summary>
    internal static readonly TimeSpan LiveAfterChange = TimeSpan.FromSeconds(30);

    /// <summary>How old the list of guests may be for a stats reading: one list for every container's reading of a round.</summary>
    internal static readonly TimeSpan StatsAge = TimeSpan.FromSeconds(2);

    // A start time read again within this of the one kept is the same start: Proxmox's status loop reads uptimes seconds
    // behind (about every 10 s), and a live reading (status/current) is to the second.
    private static readonly TimeSpan SameStart = TimeSpan.FromSeconds(20), SameStartLive = TimeSpan.FromSeconds(2);

    // At most this many of one list's containers are read at once.
    private const int AtOnce = 4;

    private readonly ProxmoxApi _api;
    private readonly Lock _gate = new();
    // The last list of guests read (with when), or the read under way.
    private Task<Rows>? _rows;
    private Task<ProxmoxVersion>? _version;
    // What's kept of each container, by node and number.
    private readonly Dictionary<(string Node, int Vmid), Known> _known = [];
    // The containers Gitberth changed lately, and when: read live until Proxmox's status loop has caught up.
    private readonly Dictionary<(string Node, int Vmid), DateTime> _changed = [];
    // When each container (by ID) last started and stopped, as far as Gitberth knows.
    private readonly Dictionary<string, DateTime> _started = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _stopped = new(StringComparer.Ordinal);
    // Each running container's CPU time so far (by node and number), as its readings add it up: Proxmox gives a share, not a
    // counter.
    private readonly Dictionary<(string Node, int Vmid), (DateTime At, double Nanos, long Uptime)> _cpu = [];

    /// <summary>The engine for a server, over <paramref name="api"/>.</summary>
    internal ProxmoxEngine(ProxmoxServer server, ProxmoxApi api)
    {
        Server = server;
        _api = api;
        Containers = ContainerSnapshot.OverAnswer(async ct => (await ListJsonAsync(all: true, ct)).ToJsonString());
        Api = new ProxmoxDockerApi(this);
        Cli = new ProxmoxDockerCli(this);
        Recreate = new ProxmoxRecreate(this);
        Deploys = new ProxmoxDeploys(this);
    }

    /// <summary>What a deploy asks of the server: ship an image, make, swap and remove an app's containers.</summary>
    public IEngineDeploys Deploys { get; }

    /// <summary>
    /// A container Gitberth changed by its node and number (its deploys face's): read live, and all of it again, until
    /// Proxmox's status loop has caught up, and the list made stale.
    /// </summary>
    internal void Touched(string node, int vmid)
    {
        lock (_gate)
        {
            _changed[(node, vmid)] = Now;
            if (_known.Remove((node, vmid), out var known)) _started.Remove(known.Id);
        }
        Containers.Touched();
    }

    /// <summary>
    /// The engine an Engines row describes, signed in with <paramref name="tokenSecret"/> (the row's, decrypted). Over
    /// <paramref name="handler"/> when one's given (a stand-in in tests); else over one that trusts the pinned certificate.
    /// With <paramref name="keys"/>, it reaches Gitberth's agents in the containers it made there for its apps (through
    /// <paramref name="agents"/> when one's given: the tests' own agents).
    /// </summary>
    public static ProxmoxEngine Of(EngineDefinition row, string tokenSecret, HttpMessageHandler? handler = null, IAgentKeys? keys = null) =>
        Of(row, tokenSecret, handler, keys, null);

    internal static ProxmoxEngine Of(EngineDefinition row, string tokenSecret, HttpMessageHandler? handler, IAgentKeys? keys, Func<string, string, DockerApi>? agents) =>
        new(ProxmoxServer.Of(row), new ProxmoxApi(row.Address, row.TokenId, tokenSecret, row.Fingerprint, handler))
        {
            Keys = keys,
            AgentClient = agents ?? ((address, key) => DockerApi.ForAgent(address, key)),
        };

    /// <summary>The server, as its row describes it.</summary>
    public ProxmoxServer Server { get; }

    public string Id => Server.Id;

    public string Name => Server.Name;

    public EngineKind Kind => EngineKind.ProxmoxLxc;

    /// <summary>
    /// <see cref="Capabilities"/>, without <see cref="EngineCan.Creates"/> once its version is read and it's older than
    /// <see cref="AppsSince"/>. Until then (and while it can't be read) it's taken to make them, as nothing waits here:
    /// what must be right (New app's Runs on, a create, a deploy) asks <see cref="IEngineDeploys.WhyNotAppsAsync"/>.
    /// </summary>
    public EngineCan Can => _version is { IsCompletedSuccessfully: true } read && !RunsApps(read.Result.Version) ? Capabilities & ~EngineCan.Creates : Capabilities;

    /// <summary><see cref="Can"/> once its version has answered. Only a cancelled wait throws.</summary>
    public async Task<EngineCan> ReadCanAsync(CancellationToken ct = default)
    {
        try
        {
            await VersionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // It can't be read now: as it's thought to be, and asked again next time.
        }
        return Can;
    }

    /// <summary>
    /// Whether a server of this Proxmox VE version ("9.3.1") makes Gitberth's app containers: <see cref="AppsSince"/> or
    /// later. One whose number can't be read is taken to.
    /// </summary>
    public static bool RunsApps(string version) =>
        VersionNumber().Match(version) is not { Success: true } m
        || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
        || !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
        || new Version(major, minor) >= AppsSince;

    /// <summary>Why no app of Gitberth's is made on a server of this version, in a sentence; null when one is.</summary>
    internal string? WhyNoApps(ProxmoxVersion version) =>
        RunsApps(version.Version) ? null : $"{Name} runs Proxmox VE {version.Version}, and Gitberth's apps need Proxmox VE {AppsSince.ToString(2)} or later.";

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\d+)\.(\d+)")]
    private static partial System.Text.RegularExpressions.Regex VersionNumber();

    public IDockerApi Api { get; }

    public IDockerCli Cli { get; }

    public IContainerEngine Recreate { get; }

    public ContainerSnapshot Containers { get; }

    /// <summary>The client it reaches the server through.</summary>
    internal ProxmoxApi Client => _api;

    /// <summary>The clock its times go by; the tests' own.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How often its events are polled.</summary>
    internal TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Where Proxmox's own page for a container is: its console, summary and settings.</summary>
    public string ConsoleUrl(int vmid) => $"https://{Server.Address}/#v1:0:=lxc%2F{vmid.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The server's address (host:port).</summary>
    public string? Address => Server.Address;

    /// <summary>Proxmox's own page for the container its labels number (proxmox.vmid); null for labels without a number.</summary>
    public string? ConsoleUrl(IReadOnlyDictionary<string, string> labels) =>
        labels.TryGetValue(ProxmoxShapes.VmidLabel, out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var vmid) && vmid > 0
            ? ConsoleUrl(vmid)
            : null;

    /// <summary>
    /// What Proxmox knows of the container that helps, from its inspect: the server, its node and number (VMID), its tags,
    /// its CPUs and memory, whether it starts when the node boots, and its root disk (its size, and the storage it's on)
    /// from the configuration kept of it; the disk is left out when none is kept.
    /// </summary>
    public IReadOnlyList<EngineFact> Facts(JsonObject inspect)
    {
        var labels = inspect["Config"]?["Labels"] as JsonObject;
        var node = Text(labels, ProxmoxShapes.NodeLabel);
        int? vmid = int.TryParse(Text(labels, ProxmoxShapes.VmidLabel), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        var host = inspect["HostConfig"] as JsonObject;
        var facts = new List<EngineFact> { new("Server", $"{Name} ({Server.Address})") };
        if (node is not null) facts.Add(new("Node", node));
        if (vmid is { } id) facts.Add(new("VMID", id.ToString(CultureInfo.InvariantCulture)));
        if (Text(labels, ProxmoxShapes.TagsLabel) is { } tags) facts.Add(new("Tags", string.Join(", ", ProxmoxText.Tags(tags))));
        var nanoCpus = host?["NanoCpus"] is JsonValue n && n.TryGetValue<long>(out var nano) ? nano : 0;
        facts.Add(new("CPUs", nanoCpus > 0 ? (nanoCpus / 1e9).ToString("0.##", CultureInfo.InvariantCulture) : "All of the node's"));
        if (host?["Memory"] is JsonValue m && m.TryGetValue<long>(out var memory) && memory > 0) facts.Add(new("Memory", ProxmoxText.Size(memory)));
        Known? known = null;
        if (node is not null && vmid is { } key)
            lock (_gate) known = _known.GetValueOrDefault((node, key));
        if (known?.Config.RootSize is { } size)
            facts.Add(new("Disk", known.Config.RootStorage is { } storage ? $"{ProxmoxText.Size(size)} on {storage}" : ProxmoxText.Size(size)));
        facts.Add(new("Starts at boot", Text(host?["RestartPolicy"] as JsonObject, "Name") == "unless-stopped" ? "Yes" : "No"));
        return facts;

        static string? Text(JsonObject? o, string name) => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    }

    public void Dispose()
    {
        ForgetAgents();
        _api.Dispose();
    }

    /// <summary>What Gitberth asked of it that it can't do yet, in words a screen can show.</summary>
    internal static NotSupportedException NotYet(string what) => new($"{what} isn't available on Proxmox LXC yet.");

    /// <summary>A command it can't run yet: failed, saying so.</summary>
    internal static ProcessResult NotYetRun(string what) => new(1, "", NotYet(what).Message);

    /// <summary>No such container, as Docker says it.</summary>
    internal static EngineException NoSuch(string idOrName) => new(404, $"No such container: {idOrName}");

    /// <summary>Now, by its clock.</summary>
    internal DateTime Now => Time.GetUtcNow().UtcDateTime;

    /// <summary>The server's Proxmox VE version: asked once, and asked again when that failed.</summary>
    internal Task<ProxmoxVersion> VersionAsync(CancellationToken ct)
    {
        Task<ProxmoxVersion> read;
        lock (_gate)
        {
            if (_version is not { IsFaulted: false, IsCanceled: false }) _version = _api.VersionAsync(CancellationToken.None);
            read = _version;
        }
        return read.WaitAsync(ct);
    }

    /// <summary>The engine's node, as GET /nodes lists it (the first node, when the row's isn't there).</summary>
    internal async Task<ProxmoxNode> NodeAsync(CancellationToken ct)
    {
        var nodes = await _api.NodesAsync(ct);
        return nodes.FirstOrDefault(n => n.Name == Server.Node) ?? nodes.FirstOrDefault()
            ?? throw new EngineException(0, $"Proxmox at {Server.Address} lists no nodes.");
    }

    private sealed record Rows(IReadOnlyList<ProxmoxGuest> Containers, DateTime At);

    /// <summary>
    /// Every container's row, from a list read no more than <paramref name="maxAge"/> ago (none, for zero); else read now.
    /// Those who ask while a list is read share it.
    /// </summary>
    private async Task<Rows> RowsAsync(TimeSpan maxAge, CancellationToken ct)
    {
        Task<Rows> read;
        lock (_gate)
        {
            if (maxAge > TimeSpan.Zero && _rows is { IsCompletedSuccessfully: true } done && Now - done.Result.At <= maxAge) return done.Result;
            if (_rows is not { IsCompleted: false }) _rows = ReadRowsAsync();
            read = _rows;
        }
        return await read.WaitAsync(ct);
    }

    // Run apart from the lock, and not cut short by any one asker; a failure is each asker's to see, and seen once here so
    // it's never unobserved when they've all given up.
    private Task<Rows> ReadRowsAsync()
    {
        var read = Task.Run(async () =>
        {
            var guests = await _api.GuestsAsync(CancellationToken.None);
            return new Rows([.. guests.Where(g => g.Container)], Now);
        });
        _ = read.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return read;
    }

    // What's kept of a container: its ID, its configuration and when it was read, what its row said then, and (while it
    // runs) its network cards, with its uptime when they were read.
    private sealed record Known(string Id, ProxmoxConfig Config, string Stamp, DateTime ReadAt, IReadOnlyList<ProxmoxInterface>? Interfaces,
        DateTime InterfacesAt, long InterfacesUptime);

    // What in a row says its configuration may have changed since it was read: another container under the number, its
    // name, tags, memory or CPUs.
    private static string Stamp(ProxmoxGuest row) =>
        string.Join('|', row.Uid ?? "", row.Name, string.Join(';', row.Tags), row.MemoryLimit.ToString(CultureInfo.InvariantCulture),
            row.Cpus.ToString(CultureInfo.InvariantCulture));

    /// <summary>A container's ID: its creation time where Proxmox kept one, else its root disk (see <see cref="ProxmoxText.ContainerId"/>).</summary>
    private string IdOf(ProxmoxGuest row, ProxmoxConfig config) =>
        ProxmoxText.ContainerId(Id, row.Node, row.Vmid, config.Created?.ToString(CultureInfo.InvariantCulture) ?? config.RootVolume ?? "");

    /// <summary>
    /// What's kept of a container, its configuration read again when it's stale (its row changed, it's older than
    /// <see cref="KeepDetails"/>, or <paramref name="fresh"/> asks); null when it's gone meanwhile.
    /// </summary>
    private async Task<Known?> KnownAsync(ProxmoxGuest row, bool fresh, CancellationToken ct)
    {
        var key = (row.Node, row.Vmid);
        Known? kept;
        lock (_gate) kept = _known.GetValueOrDefault(key);
        if (!fresh && kept is not null && kept.Stamp == Stamp(row) && Now - kept.ReadAt <= KeepDetails) return kept;
        try
        {
            var config = await _api.ConfigAsync(row.Node, row.Vmid, ct);
            var id = IdOf(row, config);
            // Its addresses stay kept, unless it's another container under the number.
            var known = kept is not null && kept.Id == id
                ? kept with { Config = config, Stamp = Stamp(row), ReadAt = Now }
                : new Known(id, config, Stamp(row), Now, null, default, 0);
            lock (_gate) _known[key] = known;
            return known;
        }
        catch (EngineException ex) when (ex.NotFound)
        {
            lock (_gate) _known.Remove(key);
            return null;
        }
    }

    // One container read: its row, what's kept of it, and its state read live where that was needed.
    private sealed record Seen(ProxmoxGuest Row, Known Known, ProxmoxStatus? Live);

    /// <summary>
    /// A container read: what's kept of it, and its state read live (status/current) when Gitberth changed it lately, when
    /// Proxmox's status loop hasn't read it yet, or when <paramref name="live"/> asks (then its configuration is read again
    /// too); its addresses read again while it runs when it has none yet, restarted since, or they're old. Null when it's gone.
    /// </summary>
    private async Task<Seen?> SeeAsync(ProxmoxGuest row, bool live, CancellationToken ct)
    {
        var key = (row.Node, row.Vmid);
        var now = Now;
        bool changedLately;
        lock (_gate) changedLately = _changed.TryGetValue(key, out var at) && now - at <= LiveAfterChange;
        try
        {
            var status = live || changedLately || row.Status is not ("running" or "stopped") ? await _api.StatusAsync(row.Node, row.Vmid, ct) : null;
            if (await KnownAsync(row, live, ct) is not { } known) return null;
            var uptime = status?.Uptime ?? row.Uptime;
            if ((status?.Status ?? row.Status) == "running"
                && (live || known.Interfaces is not { } cards || !cards.Any(c => c.Name != "lo" && c.Ipv4 is not null)
                    || uptime < known.InterfacesUptime || now - known.InterfacesAt > KeepDetails))
            {
                known = known with { Interfaces = await _api.InterfacesAsync(row.Node, row.Vmid, ct), InterfacesAt = now, InterfacesUptime = uptime };
                lock (_gate) _known[key] = known;
            }
            return new Seen(row, known, status);
        }
        catch (EngineException ex) when (ex.NotFound)
        {
            lock (_gate) _known.Remove(key);
            return null;
        }
    }

    private async Task<List<Seen>> SeeAllAsync(IReadOnlyList<ProxmoxGuest> rows, CancellationToken ct)
    {
        var seen = new Seen?[rows.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct },
            async (i, token) => seen[i] = await SeeAsync(rows[i], live: false, token));
        return [.. seen.OfType<Seen>()];
    }

    // Its host name: its configuration's, else its row's. The configuration is read again whenever its row says it changed,
    // and at once after Gitberth changed the container (a deploy's renames), so it's current while Proxmox's status loop
    // still lists the name it had (about ten seconds): a swap's two containers are never listed under each other's names.
    private static string Hostname(ProxmoxGuest row, ProxmoxConfig config) => config.Hostname.Length > 0 ? config.Hostname : row.Name;

    private List<ProxmoxContainer> Assemble(IReadOnlyList<Seen> seen)
    {
        var names = ProxmoxText.Names(seen.Select(s => (s.Row.Vmid, Hostname(s.Row, s.Known.Config))));
        return [.. seen.Select(s => Container(s, names[s.Row.Vmid]))];
    }

    private ProxmoxContainer Container(Seen s, string name)
    {
        var (row, known, live) = s;
        var now = Now;
        var status = live?.Status ?? row.Status;
        var running = status == "running";
        DateTime? started = null, finished = null;
        lock (_gate)
        {
            if (running)
            {
                // The same start as before, unless it's moved on more than a reading can be off: it restarted.
                var reading = now - TimeSpan.FromSeconds(live?.Uptime ?? row.Uptime);
                started = _started.TryGetValue(known.Id, out var kept) && (reading - kept).Duration() <= (live is null ? SameStart : SameStartLive) ? kept : reading;
                _started[known.Id] = started.Value;
            }
            else
            {
                _started.Remove(known.Id);
                finished = _stopped.TryGetValue(known.Id, out var at) ? at : null;
            }
        }
        var config = known.Config;
        // Its memory as Proxmox read it; its configuration's before Proxmox has.
        var memory = live?.MemoryLimit ?? row.MemoryLimit;
        return new ProxmoxContainer(known.Id, name, row.Node, row.Vmid, status, live?.Pid ?? 0,
            config.Created is { } made ? DateTime.UnixEpoch.AddSeconds(made) : null, started, finished, config, ProxmoxNotes.Read(config.Description),
            row.Tags.Count > 0 ? row.Tags : config.Tags, running ? known.Interfaces ?? [] : [],
            memory > 0 ? memory : (config.MemoryMib ?? 0) * 1024 * 1024);
    }

    /// <summary>Every container on the server, as it is now.</summary>
    internal async Task<IReadOnlyList<ProxmoxContainer>> ListAsync(CancellationToken ct)
    {
        var rows = await RowsAsync(TimeSpan.Zero, ct);
        return Assemble(await SeeAllAsync(rows.Containers, ct));
    }

    /// <summary>GET containers/json's answer: every container (<paramref name="all"/>), or the running ones.</summary>
    internal async Task<JsonArray> ListJsonAsync(bool all, CancellationToken ct)
    {
        var listed = await ListAsync(ct);
        var now = Now;
        return new JsonArray([.. listed.Where(c => all || c.Running).OrderBy(c => c.Vmid).Select(c => (JsonNode)ProxmoxShapes.ListEntry(c, now))]);
    }

    /// <summary>
    /// The container an ID (or a unique start of one) or a name stands for, read live: its state, configuration and
    /// addresses as they are now. Null when there's none.
    /// </summary>
    internal async Task<ProxmoxContainer?> FindAsync(string idOrName, CancellationToken ct) => (await FindAsync([idOrName], ct)).FirstOrDefault();

    /// <summary>
    /// The containers the IDs or names stand for, in their order, each read live; one that isn't there is left out. Proxmox's
    /// own list can miss a container for a moment (seen on the test server, a few seconds after one was made): one asked for
    /// that isn't in it is looked for in a list read again before it's left out.
    /// </summary>
    internal async Task<List<ProxmoxContainer>> FindAsync(IReadOnlyCollection<string> idsOrNames, CancellationToken ct)
    {
        var rows = await RowsAsync(TimeSpan.Zero, ct);
        var seen = await SeeAllAsync(rows.Containers, ct);
        var all = Assemble(seen);
        var wanted = idsOrNames.Select(key => Match(all, key)?.Vmid).OfType<int>().Distinct().ToList();
        if (idsOrNames.Any(key => Match(all, key) is null))
        {
            rows = await RowsAsync(TimeSpan.Zero, ct);
            seen = await SeeAllAsync(rows.Containers, ct);
            all = Assemble(seen);
            wanted = idsOrNames.Select(key => Match(all, key)?.Vmid).OfType<int>().Distinct().ToList();
        }
        foreach (var vmid in wanted)
        {
            var i = seen.FindIndex(s => s.Row.Vmid == vmid);
            if (await SeeAsync(seen[i].Row, live: true, ct) is { } now) seen[i] = now;
            else seen.RemoveAt(i);
        }
        // Named again with the others: a host name may have changed.
        all = Assemble(seen);
        return [.. wanted.Select(vmid => all.FirstOrDefault(c => c.Vmid == vmid)).OfType<ProxmoxContainer>()];
    }

    /// <summary>Which container an ID, a unique start of one, or a name (with or without its "/") stands for, as Docker finds them.</summary>
    internal static ProxmoxContainer? Match(IReadOnlyList<ProxmoxContainer> containers, string idOrName)
    {
        var key = idOrName.Trim();
        if (key.Length == 0) return null;
        var name = key.TrimStart('/');
        return containers.FirstOrDefault(c => c.Id == key)
            ?? containers.FirstOrDefault(c => c.Name == name)
            ?? (key.All(Uri.IsHexDigit) && containers.Where(c => c.Id.StartsWith(key, StringComparison.Ordinal)).ToList() is [var only] ? only : null);
    }

    /// <summary>
    /// The container's inspect, as Docker's, with its health (State.Health) when Gitberth's agent in it says one; null when
    /// there's no such container.
    /// </summary>
    internal async Task<JsonObject?> InspectAsync(string idOrName, CancellationToken ct) =>
        await FindAsync(idOrName, ct) is { } c ? await InspectOfAsync(c, ct) : null;

    /// <summary>
    /// A stats reading of the container, from the list of guests (one list for every container's reading, no more than
    /// <see cref="StatsAge"/> old): its memory and limit and its network counters as Proxmox gives them, and its CPU time
    /// added up from the share of its CPUs Proxmox says it used, since its first reading (from 0, again after a restart, as
    /// Docker's counters do). A container that isn't running has a reading without a time or counters.
    /// </summary>
    internal async Task<StatsReading> StatsAsync(string idOrName, CancellationToken ct)
    {
        var kept = KeyOf(idOrName);
        if (kept is null && await FindAsync(idOrName, ct) is { } found) kept = (found.Node, found.Vmid);
        if (kept is not { } key) throw NoSuch(idOrName);
        var rows = await RowsAsync(StatsAge, ct);
        var row = rows.Containers.FirstOrDefault(r => (r.Node, r.Vmid) == key) ?? throw NoSuch(idOrName);
        if (row.Status != "running") return new StatsReading(0, 0, (ulong)Math.Max(row.MemoryLimit, 0), null);
        double nanos;
        lock (_gate)
        {
            var used = Math.Max(row.Cpu, 0) * row.Cpus;
            nanos = _cpu.TryGetValue(key, out var before) && row.Uptime >= before.Uptime && rows.At >= before.At
                ? before.Nanos + used * (rows.At - before.At).TotalSeconds * 1e9
                : 0;
            _cpu[key] = (rows.At, nanos, row.Uptime);
        }
        return new StatsReading((ulong)nanos, (ulong)Math.Max(row.Memory, 0), (ulong)Math.Max(row.MemoryLimit, 0),
            new NetCounters((ulong)Math.Max(row.NetIn, 0), (ulong)Math.Max(row.NetOut, 0)), rows.At);
    }

    // A container's node and number by its full ID, from what's kept; null when it isn't kept.
    private (string Node, int Vmid)? KeyOf(string id)
    {
        lock (_gate)
            foreach (var (key, known) in _known)
                if (known.Id == id) return key;
        return null;
    }

    /// <summary>The engine's host as Docker's GET /info describes one: its node's CPUs and memory, and how many containers there are.</summary>
    internal async Task<JsonObject> InfoAsync(CancellationToken ct)
    {
        var node = await NodeAsync(ct);
        var version = await VersionAsync(ct);
        var rows = await RowsAsync(StatsAge, ct);
        return ProxmoxShapes.Info(Id, node, version, rows.Containers);
    }

    /// <summary>Starts it, unless it runs already.</summary>
    internal async Task StartAsync(ProxmoxContainer c, CancellationToken ct)
    {
        if (c.Running) return;
        try
        {
            await _api.StartAsync(c.Node, c.Vmid, ct);
        }
        finally
        {
            Changed(c);
        }
    }

    /// <summary>
    /// Stops it, unless it isn't running: its stop signal, then stopped at once after <paramref name="timeoutSeconds"/>; 0
    /// stops it at once, and a negative one waits as long as it takes (up to <see cref="DockerApi.LongestStop"/>).
    /// </summary>
    internal async Task StopAsync(ProxmoxContainer c, int timeoutSeconds, CancellationToken ct)
    {
        if (!c.Running) return;
        try
        {
            if (timeoutSeconds == 0) await _api.StopAsync(c.Node, c.Vmid, ct);
            else if (timeoutSeconds < 0) await _api.ShutdownAsync(c.Node, c.Vmid, (int)DockerApi.LongestStop.TotalSeconds, force: false, ct);
            else await _api.ShutdownAsync(c.Node, c.Vmid, timeoutSeconds, force: true, ct);
            lock (_gate) _stopped[c.Id] = Now;
        }
        finally
        {
            Changed(c);
        }
    }

    /// <summary>Restarts it (stopped at once after <paramref name="timeoutSeconds"/>); one that isn't running is started.</summary>
    internal async Task RestartAsync(ProxmoxContainer c, int timeoutSeconds, CancellationToken ct)
    {
        if (!c.Running)
        {
            await StartAsync(c, ct);
            return;
        }
        try
        {
            await _api.RebootAsync(c.Node, c.Vmid, timeoutSeconds < 0 ? (int)DockerApi.LongestStop.TotalSeconds : timeoutSeconds, ct);
        }
        finally
        {
            Changed(c);
        }
    }

    // Gitberth changed it (answered or not): it's read live, and all of it again (its start time too), until Proxmox's
    // status loop has caught up, and what's kept of every container may be from before.
    private void Changed(ProxmoxContainer c)
    {
        lock (_gate)
        {
            _changed[(c.Node, c.Vmid)] = Now;
            _known.Remove((c.Node, c.Vmid));
            _started.Remove(c.Id);
        }
        Containers.Touched();
    }
}
