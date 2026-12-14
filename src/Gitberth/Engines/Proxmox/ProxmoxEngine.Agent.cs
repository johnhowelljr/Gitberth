using System.Globalization;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// A container's agent as the engine reaches it: which container it's in, where it answers, and the client that reaches it
/// there with its app's key (which only the client and this keep, and nothing ever prints).
/// </summary>
internal sealed class AgentLink(string containerId, string name, string address, DockerApi api, string key)
{
    private readonly string _key = key;

    /// <summary>The container's ID, as the engine lists it.</summary>
    public string ContainerId { get; } = containerId;

    /// <summary>The container's name, as the engine lists it.</summary>
    public string Name { get; } = name;

    /// <summary>Its address on the LAN, where its agent answers.</summary>
    public string Address { get; } = address;

    /// <summary>The agent's Docker API, with the app's key.</summary>
    public DockerApi Api { get; } = api;

    /// <summary>When it was last used, for letting go of the ones nothing uses any more.</summary>
    public DateTime UsedAt { get; set; }

    /// <summary>Whether it reaches the agent at <paramref name="address"/> with <paramref name="key"/>: else another is made.</summary>
    public bool Reaches(string address, string key) => Address == address && string.Equals(_key, key, StringComparison.Ordinal);

    /// <summary>Where its agent answers, as host:port.</summary>
    public string Where => Api.Endpoint.StartsWith("tcp://", StringComparison.Ordinal) ? Api.Endpoint["tcp://".Length..] : Api.Endpoint;
}

/// <summary>
/// The agent behind the engine's faces: a container Gitberth made on the server for one of its apps runs Gitberth's agent
/// as its first process (src/Gitberth.Agent), which answers Docker's API for that one container (its logs, commands and
/// terminal, its files and its health check) on port 7781, with the app's key. The engine's faces send those calls there,
/// so Gitberth's own logs, terminal and files work on such a container as they do on Docker's. Only a container whose
/// number is in the server's range and whose labels carry this install's ID and the ID of an app that runs on this server
/// is one (<see cref="IAgentKeys"/>); the owner's own containers, and another Gitberth's, have no agent, and what it would
/// do stays not available on them. The container's address comes from what the engine keeps of it (its interfaces, read
/// from Proxmox), read again when a call can't reach it there; the app's key from the database, read again when the
/// agent refuses it.
/// </summary>
public sealed partial class ProxmoxEngine
{
    /// <summary>What Gitberth's agent gives the container it runs in, beside what the engine can do: its logs, commands, a terminal and files, and its health check.</summary>
    public const EngineCan AgentCapabilities = EngineCan.ExecAndFiles | EngineCan.Logs | EngineCan.HealthChecks;

    /// <summary>How long an inspect waits for a container's agent to say its health before it goes on without it.</summary>
    internal static readonly TimeSpan HealthWait = TimeSpan.FromSeconds(3);

    /// <summary>How long a client of an agent nothing asked for is kept before it's let go of (never closed under a call still reading through it).</summary>
    internal static readonly TimeSpan AgentIdle = TimeSpan.FromHours(1);

    /// <summary>Where the keys of Gitberth's agents are; none, and no container on this server has an agent Gitberth can reach.</summary>
    internal IAgentKeys? Keys { get; init; }

    /// <summary>How a container's agent is reached at an address with its key: <see cref="DockerApi.ForAgent(string, string, DockerCalls?)"/>; the tests' own agents' port.</summary>
    internal Func<string, string, DockerApi> AgentClient { get; init; } = (address, key) => DockerApi.ForAgent(address, key);

    // The agents reached so far, by their container's ID.
    private readonly Dictionary<string, AgentLink> _agents = new(StringComparer.Ordinal);

    /// <summary>What it can do for a container: <see cref="Can"/>, and <see cref="AgentCapabilities"/> for one with Gitberth's agent.</summary>
    public async Task<EngineCan> CanForAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct = default) =>
        await AgentKeyAsync(labels, fresh: false, ct) is null ? Can : Can | AgentCapabilities;

    // The key of the agent in a container with these labels: one Gitberth made in this server's range for one of its apps
    // that runs here. Null for any other, and when the keys can't be read now.
    private async Task<string?> AgentKeyAsync(IReadOnlyDictionary<string, string> labels, bool fresh, CancellationToken ct)
    {
        if (Keys is null || !InRange(labels)) return null;
        try
        {
            return await Keys.KeyAsync(Id, labels, fresh, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // Whether the labels' number (proxmox.vmid) is one Gitberth may use on this server.
    private bool InRange(IReadOnlyDictionary<string, string> labels) =>
        int.TryParse(labels.GetValueOrDefault(ProxmoxShapes.VmidLabel), NumberStyles.None, CultureInfo.InvariantCulture, out var vmid)
        && vmid >= Server.VmidFrom && vmid <= Server.VmidTo;

    // A container as a call to its agent needs it: its ID, name and labels, whether it runs, and its address.
    private sealed record AgentTarget(string Id, string Name, IReadOnlyDictionary<string, string> Labels, bool Running, string? Address);

    private static AgentTarget TargetOf(ProxmoxContainer c) =>
        new(c.Id, c.Name, ProxmoxShapes.Labels(c.Notes, c.Tags, c.Node, c.Vmid), c.Running, c.Running ? ProxmoxShapes.Address(c) : null);

    // The container an ID (or a unique start of one) or a name stands for: from the list kept while the events are followed,
    // with the addresses kept of it; or, with fresh, read live (its address too), and what the lists keep read again from
    // then on. Null when there's none.
    private async Task<AgentTarget?> TargetAsync(string idOrName, bool fresh, CancellationToken ct)
    {
        if (fresh)
        {
            if (await FindAsync(idOrName, ct) is not { } c) return null;
            Containers.Touched();
            return TargetOf(c);
        }
        var listed = await Containers.ListWithNetworksAsync(ContainerSnapshot.Followed, ct);
        var key = idOrName.Trim();
        var name = key.TrimStart('/');
        var found = listed.FirstOrDefault(c => c.Id == key) ?? listed.FirstOrDefault(c => c.Name == name)
            ?? (key.Length > 0 && key.All(Uri.IsHexDigit) && listed.Where(c => c.Id.StartsWith(key, StringComparison.Ordinal)).ToList() is [var only] ? only : null);
        return found is null
            ? null
            : new AgentTarget(found.Id, found.Name, found.Labels, found.Running, found.Networks.Select(n => n.IpAddress).FirstOrDefault(ip => ip is { Length: > 0 }));
    }

    /// <summary>
    /// The agent of the container an ID or name stands for, when it has one; null for a container without one (the owner's
    /// own, another Gitberth's), which can't do what an agent does. A container that isn't there is Docker's 404; one of
    /// Gitberth's that doesn't run, or has no address yet, Docker's 409. With <paramref name="fresh"/> the container is read
    /// live (its address too); with <paramref name="freshKey"/> its app's key is read again.
    /// </summary>
    internal async Task<AgentLink?> AgentAsync(string idOrName, bool fresh, CancellationToken ct, bool freshKey = false)
    {
        if (Keys is null) return null;
        var target = fresh ? null : await TargetAsync(idOrName, fresh: false, ct);
        // One the kept list doesn't have (Proxmox's own list can miss a container for a moment, a new one most of all), or
        // whose address it doesn't have yet (a moment after its start), is read live: what that finds stands.
        if (target is null || target.Running && target.Address is null && await AgentKeyAsync(target.Labels, false, ct) is not null)
            target = await TargetAsync(target?.Id ?? idOrName, fresh: true, ct) ?? target;
        return await LinkAsync(target ?? throw NoSuch(idOrName), freshKey, ct);
    }

    // The client of the target's agent: the one kept when it reaches the same address with the same key; else a new one.
    private async Task<AgentLink?> LinkAsync(AgentTarget target, bool freshKey, CancellationToken ct)
    {
        if (await AgentKeyAsync(target.Labels, freshKey, ct) is not { } key) return null;
        if (!target.Running) throw new EngineException(409, $"Container {target.Name} is not running");
        if (target.Address is not { } address) throw new EngineException(409, $"{target.Name} has no address on the LAN yet, so Gitberth's agent in it can't be reached.");
        AgentLink link;
        lock (_gate)
        {
            var now = Now;
            if (_agents.TryGetValue(target.Id, out var kept) && kept.Reaches(address, key))
            {
                kept.UsedAt = now;
                return kept;
            }
            // Another address or key, or one nothing asked for in an hour: the old client is let go of, but never closed
            // here, as a call may still be reading through it (a log follow runs for as long as its app does, through the
            // client it started on, and the engine can't tell when it ends). Its connections close as they end or go
            // idle, and the runtime frees it once nothing holds it; the engine's own end closes every one it keeps.
            link = new AgentLink(target.Id, target.Name, address, AgentClient(address, key), key) { UsedAt = now };
            _agents[target.Id] = link;
            foreach (var gone in _agents.Values.Where(a => now - a.UsedAt > AgentIdle).ToList()) _agents.Remove(gone.ContainerId);
        }
        return link;
    }

    /// <summary>
    /// <paramref name="call"/> on the agent of the container an ID or name stands for. When the agent can't be reached at
    /// the address kept, the container is read again (its address too) and the call tried once more; when the agent refuses
    /// the key, the app's key is read again and the call tried once more; either only while <paramref name="again"/> says
    /// nothing of the call went either way yet (none: always). A container without an agent can't do <paramref name="what"/>
    /// (<see cref="NotYet"/>, as before Gitberth's agent); an agent that still can't be reached is an
    /// <see cref="HttpRequestException"/> that says where it was looked for.
    /// </summary>
    internal async Task<T> ViaAgentAsync<T>(string idOrName, string what, Func<AgentLink, Task<T>> call, Func<bool>? again, CancellationToken ct)
    {
        var link = await AgentAsync(idOrName, fresh: false, ct) ?? throw NotYet(what);
        try
        {
            return await call(link);
        }
        catch (Exception ex) when (Unreached(ex, ct) && again?.Invoke() != false)
        {
            var other = await AgentAsync(link.ContainerId, fresh: true, ct) ?? throw NotYet(what);
            try
            {
                return await call(other);
            }
            catch (Exception still) when (Unreached(still, ct))
            {
                throw Unanswered(other, still);
            }
        }
        catch (DockerApiException ex) when (ex.Status == 401 && again?.Invoke() != false)
        {
            var other = await AgentAsync(link.ContainerId, fresh: false, ct, freshKey: true) ?? throw NotYet(what);
            return await call(other);
        }
        catch (Exception ex) when (Unreached(ex, ct))
        {
            throw Unanswered(link, ex);
        }
    }

    /// <summary>
    /// Whether a call didn't reach the agent at all: its connection refused, its address unreachable, or not taken within
    /// <see cref="DockerApi.AgentConnectWait"/>. Nothing of the call went either way then.
    /// </summary>
    internal static bool Unreached(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex switch
        {
            SocketException => true,
            HttpRequestException h => h.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError || h.InnerException is SocketException,
            OperationCanceledException { InnerException: TimeoutException } => true,
            _ => false,
        };

    private static HttpRequestException Unanswered(AgentLink link, Exception inner) =>
        new($"Gitberth's agent in {link.Name} didn't answer at {link.Where}: the container may be starting or stopping.", inner);

    /// <summary>
    /// The container's health as its agent says it (its image's HEALTHCHECK, as Docker's State.Health), while it runs; null
    /// when it has no agent or no health check, and when its agent doesn't answer within <see cref="HealthWait"/> (then
    /// nothing is said of it, as for a container without one).
    /// </summary>
    internal async Task<JsonObject?> HealthAsync(ProxmoxContainer c, CancellationToken ct)
    {
        if (Keys is null || !c.Running) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(HealthWait);
        try
        {
            if (await LinkAsync(TargetOf(c), freshKey: false, limit.Token) is not { } link) return null;
            return JsonNode.Parse(await link.Api.SendAsync(HttpMethod.Get, "gitberth/health", timeout: HealthWait, ct: limit.Token)) as JsonObject;
        }
        catch (DockerApiException ex) when (ex.NotFound)
        {
            // The image has no health check.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Its agent didn't say (it's starting, or can't be reached): nothing is said of its health, and the inspect goes on.
            return null;
        }
    }

    /// <summary>
    /// A running container's health check as its agent says it (one call to the agent, GET /gitberth/health), found in the
    /// list kept while the events are followed (no call to the server), with when it last started as that list read it.
    /// Status null: its image has no health check. Null when it isn't there, doesn't run, or has no agent (the owner's own
    /// containers). An agent that refuses the app's key is asked once more with the key read again (the app's key changed
    /// since it was kept), as the engine's other calls to agents do. An agent that doesn't answer within
    /// <see cref="HealthWait"/> is a failure, for the caller to say and ask again later; a container with no address yet is too.
    /// </summary>
    public async Task<EngineHealth?> HealthAsync(string containerId, CancellationToken ct = default)
    {
        if (Keys is null || await TargetAsync(containerId, fresh: false, ct) is not { Running: true } target) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(HealthWait);
        if (await LinkAsync(target, freshKey: false, limit.Token) is not { } link) return null;
        DateTime? started;
        lock (_gate) started = _started.TryGetValue(target.Id, out var at) ? at : null;
        try
        {
            try
            {
                return Health(await link.Api.SendAsync(HttpMethod.Get, "gitberth/health", timeout: HealthWait, ct: limit.Token), started);
            }
            catch (DockerApiException ex) when (ex.Status == 401)
            {
                if (await LinkAsync(target, freshKey: true, limit.Token) is not { } again) return null;
                return Health(await again.Api.SendAsync(HttpMethod.Get, "gitberth/health", timeout: HealthWait, ct: limit.Token), started);
            }
        }
        catch (DockerApiException ex) when (ex.NotFound)
        {
            // The image has no health check.
            return new EngineHealth(null, started);
        }

        static EngineHealth Health(string answer, DateTime? started) =>
            new(JsonNode.Parse(answer)?["Status"] is JsonValue s && s.TryGetValue<string>(out var status) && status.Length > 0 ? status : null, started);
    }

    /// <summary>A container's inspect, with its health (<see cref="HealthAsync(ProxmoxContainer, CancellationToken)"/>) when its agent says one.</summary>
    internal async Task<JsonObject> InspectOfAsync(ProxmoxContainer c, CancellationToken ct)
    {
        var inspect = ProxmoxShapes.Inspect(c, Now);
        if (await HealthAsync(c, ct) is { } health && inspect["State"] is JsonObject state) state["Health"] = health;
        return inspect;
    }

    // An agent's exec as the engine's faces name it: its container's ID and the agent's own exec ID, so a later call (a
    // resize, the exit code) finds the agent that has it.
    internal static string ExecIdOf(AgentLink link, string agentExecId) => $"{link.ContainerId}.{agentExecId}";

    /// <summary>An exec ID as <see cref="ExecIdOf"/> made it: its container's ID and the agent's own; false for any other.</summary>
    internal static bool TryParseExecId(string execId, out string containerId, out string agentExecId)
    {
        var dot = execId.IndexOf('.');
        (containerId, agentExecId) = dot > 0 && dot < execId.Length - 1 ? (execId[..dot], execId[(dot + 1)..]) : ("", "");
        return containerId.Length > 0;
    }

    // Lets go of every agent's client, with the engine.
    private void ForgetAgents()
    {
        List<AgentLink> all;
        lock (_gate)
        {
            all = [.. _agents.Values];
            _agents.Clear();
        }
        foreach (var link in all) link.Api.Dispose();
    }
}
