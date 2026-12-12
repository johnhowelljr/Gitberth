using System.Globalization;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// One container as the engine sees it: its row and configuration, its state (read live where it matters), its addresses
/// while it runs, and what its notes say for Gitberth. <see cref="ProxmoxShapes"/> makes Docker's shapes from it.
/// </summary>
/// <param name="Status">running, stopped, or whatever else Proxmox says.</param>
/// <param name="Pid">Its first process on the node, while it runs and was read live; else 0.</param>
/// <param name="FinishedAt">When it stopped, where Gitberth saw or made it stop.</param>
/// <param name="MemoryLimit">Its memory, in bytes.</param>
internal sealed record ProxmoxContainer(string Id, string Name, string Node, int Vmid, string Status, int Pid, DateTime? Created,
    DateTime? StartedAt, DateTime? FinishedAt, ProxmoxConfig Config, ProxmoxNotes Notes, IReadOnlyList<string> Tags,
    IReadOnlyList<ProxmoxInterface> Interfaces, long MemoryLimit)
{
    public bool Running => Status == "running";
}

/// <summary>
/// Docker's shapes made from a Proxmox container (<see cref="ProxmoxContainer"/>), so that Gitberth reads them as it reads
/// Docker's: GET containers/json's entries, an inspect, docker ps's line, GET /version and GET /info.
/// <list type="bullet">
/// <item>ID: <see cref="ProxmoxText.ContainerId"/>; name: its host name (hostname-vmid where it's shared).</item>
/// <item>Image: the one its notes name (<see cref="ProxmoxNotes"/>), else "lxc".</item>
/// <item>Labels: its notes' labels, with proxmox.vmid, proxmox.node and proxmox.tags (its tags, as Proxmox writes them).</item>
/// <item>State: running, exited (stopped; Proxmox keeps no exit code, so it's 0), or created (anything else).</item>
/// <item>Networks: one per network card, named for its bridge, with the address the card has while the container runs.</item>
/// <item>Ports: the ones its notes say its app listens on, each published on the container's own address.</item>
/// </list>
/// </summary>
internal static class ProxmoxShapes
{
    /// <summary>The image of a container whose notes don't name one.</summary>
    public const string Lxc = "lxc";

    /// <summary>The label with a container's number (VMID) on its server.</summary>
    public const string VmidLabel = "proxmox.vmid";

    /// <summary>The label with the node a container is on.</summary>
    public const string NodeLabel = "proxmox.node";

    /// <summary>The label with a container's tags, as Proxmox writes them (web;prod).</summary>
    public const string TagsLabel = "proxmox.tags";

    // Docker's "never" (a container that hasn't started, or hasn't stopped).
    private const string Never = "0001-01-01T00:00:00Z";

    public static string Image(ProxmoxContainer c) => c.Notes.Image ?? Lxc;

    /// <summary>Its state by Docker's names.</summary>
    public static string State(ProxmoxContainer c) => c.Status switch
    {
        "running" => "running",
        "stopped" => "exited",
        _ => "created",
    };

    /// <summary>docker ps's STATUS: "Up 3 hours", "Exited (0) 2 days ago" (or "Exited (0)" when when isn't known), "Created".</summary>
    public static string StatusText(ProxmoxContainer c, DateTime now) => State(c) switch
    {
        "running" => $"Up {ProxmoxText.Duration(now - (c.StartedAt ?? now))}",
        "exited" => c.FinishedAt is { } at ? $"Exited (0) {ProxmoxText.Duration(now - at)} ago" : "Exited (0)",
        _ => "Created",
    };

    /// <summary>Its labels: its notes', with its number, node and tags.</summary>
    public static Dictionary<string, string> Labels(ProxmoxNotes notes, IReadOnlyList<string> tags, string node, int vmid)
    {
        var labels = new Dictionary<string, string>(notes.Labels, StringComparer.Ordinal)
        {
            [VmidLabel] = vmid.ToString(CultureInfo.InvariantCulture),
            [NodeLabel] = node,
        };
        if (tags.Count > 0) labels[TagsLabel] = string.Join(';', tags);
        return labels;
    }

    /// <summary>Its first IPv4 address on the LAN (its first network card's, while it runs); null when it has none.</summary>
    public static string? Address(ProxmoxContainer c) =>
        Networks(c).Select(n => n.Ipv4).FirstOrDefault(ip => ip is not null);

    /// <summary>docker ps's PORTS: each port its app listens on, published on its own address while it has one.</summary>
    public static string PortsText(ProxmoxContainer c)
    {
        var address = c.Running ? Address(c) : null;
        return string.Join(", ", c.Notes.Ports.Select(p => address is null
            ? $"{p.Port.ToString(CultureInfo.InvariantCulture)}/{p.Protocol}"
            : $"{address}:{p.Port.ToString(CultureInfo.InvariantCulture)}->{p.Port.ToString(CultureInfo.InvariantCulture)}/{p.Protocol}"));
    }

    /// <summary>
    /// docker ps's COMMAND: what an app container runs, or init for a system container. One of Gitberth's apps' runs its
    /// agent, which starts the app's own command (run.json's, kept in its labels): that's the one said.
    /// </summary>
    public static string Command(ProxmoxContainer c) => OwnCommand(c) is { } own ? string.Join(' ', own) : c.Config.Entrypoint ?? "/sbin/init";

    // The app's own command in one of Gitberth's apps' containers (ServerNames.CommandLabel); null for any other, and for one
    // made before Gitberth kept it there (it says the agent's line).
    private static List<string>? OwnCommand(ProxmoxContainer c)
    {
        if (!c.Notes.Labels.TryGetValue(ServerNames.CommandLabel, out var json) || json.Length == 0) return null;
        try
        {
            return JsonNode.Parse(json) is JsonArray words && words.Select(w => w is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).ToList() is { Count: > 0 } all
                && all.All(w => w is not null) ? [.. all.OfType<string>()] : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Its entry in GET containers/json, as Docker writes one.</summary>
    public static JsonObject ListEntry(ProxmoxContainer c, DateTime now)
    {
        var address = c.Running ? Address(c) : null;
        var ports = new JsonArray();
        foreach (var (port, protocol) in c.Notes.Ports)
            ports.Add(address is null
                ? new JsonObject { ["PrivatePort"] = port, ["Type"] = protocol }
                : new JsonObject { ["IP"] = address, ["PrivatePort"] = port, ["PublicPort"] = port, ["Type"] = protocol });
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Names"] = new JsonArray("/" + c.Name),
            ["Image"] = Image(c),
            ["ImageID"] = "",
            ["Command"] = Command(c),
            ["Created"] = c.Created is { } made ? new DateTimeOffset(made).ToUnixTimeSeconds() : 0,
            ["Ports"] = ports,
            ["Labels"] = LabelsJson(c),
            ["State"] = State(c),
            ["Status"] = StatusText(c, now),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = NetworkMode(c) },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = NetworksJson(c) },
            ["Mounts"] = MountsJson(c),
        };
    }

    /// <summary>Its inspect, as `docker container inspect` gives one.</summary>
    public static JsonObject Inspect(ProxmoxContainer c, DateTime now)
    {
        var address = c.Running ? Address(c) : null;
        var exposed = new JsonObject();
        var published = new JsonObject();
        var bindings = new JsonObject();
        foreach (var (port, protocol) in c.Notes.Ports)
        {
            var key = $"{port.ToString(CultureInfo.InvariantCulture)}/{protocol}";
            var hostPort = port.ToString(CultureInfo.InvariantCulture);
            exposed[key] = new JsonObject();
            published[key] = address is null ? null : new JsonArray(new JsonObject { ["HostIp"] = address, ["HostPort"] = hostPort });
            bindings[key] = new JsonArray(new JsonObject { ["HostIp"] = "", ["HostPort"] = hostPort });
        }
        var first = Networks(c).FirstOrDefault();
        var line = c.Config.Entrypoint;
        var own = OwnCommand(c);
        return new JsonObject
        {
            ["Id"] = c.Id,
            ["Created"] = Time(c.Created),
            ["Path"] = own?[0] ?? line ?? "/sbin/init",
            ["Args"] = own is null ? new JsonArray() : new JsonArray([.. own.Skip(1).Select(w => (JsonNode?)w)]),
            ["State"] = new JsonObject
            {
                ["Status"] = State(c),
                ["Running"] = c.Running,
                ["Paused"] = false,
                ["Restarting"] = false,
                ["OOMKilled"] = false,
                ["Dead"] = false,
                ["Pid"] = c.Running ? c.Pid : 0,
                ["ExitCode"] = 0,
                ["Error"] = "",
                ["StartedAt"] = Time(c.StartedAt),
                ["FinishedAt"] = Time(c.Running ? null : c.FinishedAt),
            },
            ["Image"] = "",
            ["Name"] = "/" + c.Name,
            ["RestartCount"] = 0,
            ["Driver"] = Lxc,
            ["Platform"] = "linux",
            ["HostConfig"] = new JsonObject
            {
                ["NetworkMode"] = NetworkMode(c),
                // Started when the node boots: what Docker's unless-stopped does when its host does.
                ["RestartPolicy"] = new JsonObject { ["Name"] = c.Config.OnBoot ? "unless-stopped" : "no", ["MaximumRetryCount"] = 0 },
                ["Memory"] = c.MemoryLimit,
                ["NanoCpus"] = (long)((c.Config.Cores ?? 0) * 1_000_000_000L),
                ["PortBindings"] = bindings,
            },
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Config.Hostname,
                ["Image"] = Image(c),
                ["Labels"] = LabelsJson(c),
                ["Env"] = new JsonArray([.. c.Config.Env.Select(e => (JsonNode?)e)]),
                // Proxmox keeps an app container's entrypoint and command as one line; one of Gitberth's apps' is its
                // agent's, which starts the app's own command (said instead).
                ["Cmd"] = own is not null ? new JsonArray([.. own.Select(w => (JsonNode?)w)]) : line is null ? null : new JsonArray(line),
                ["Entrypoint"] = null,
                ["WorkingDir"] = c.Config.WorkingDir ?? "",
                ["ExposedPorts"] = exposed,
            },
            ["NetworkSettings"] = new JsonObject
            {
                ["Networks"] = NetworksJson(c),
                ["Ports"] = published,
                ["IPAddress"] = first?.Ipv4 ?? "",
                ["MacAddress"] = first?.Mac ?? "",
            },
            ["Mounts"] = MountsJson(c),
        };
    }

    /// <summary>GET /version, as Docker answers it: Proxmox VE's own version, and the Docker API version these shapes follow.</summary>
    public static JsonObject Version(ProxmoxVersion version) => new()
    {
        ["Platform"] = new JsonObject { ["Name"] = "Proxmox VE" },
        ["Components"] = new JsonArray(new JsonObject
        {
            ["Name"] = "Proxmox VE",
            ["Version"] = version.Version,
            ["Details"] = new JsonObject { ["Release"] = version.Release, ["RepoId"] = version.RepoId },
        }),
        ["Version"] = version.Version,
        ["ApiVersion"] = DockerApi.NewestApi.ToString(2),
        ["MinAPIVersion"] = DockerApi.NewestApi.ToString(2),
        ["Os"] = "linux",
    };

    /// <summary>GET /info, as Docker answers it: the node's name, CPUs and memory, and how many containers there are.</summary>
    public static JsonObject Info(string engine, ProxmoxNode node, ProxmoxVersion version, IReadOnlyList<ProxmoxGuest> containers) => new()
    {
        ["ID"] = engine,
        ["Name"] = node.Name,
        ["NCPU"] = node.Cpus,
        ["MemTotal"] = node.MemoryBytes,
        ["ServerVersion"] = version.Version,
        ["OperatingSystem"] = $"Proxmox VE {version.Version}",
        ["OSType"] = "linux",
        ["Driver"] = Lxc,
        ["Containers"] = containers.Count,
        ["ContainersRunning"] = containers.Count(g => g.Status == "running"),
        ["ContainersPaused"] = 0,
        ["ContainersStopped"] = containers.Count(g => g.Status == "stopped"),
        ["Images"] = 0,
    };

    // One network per card, named for its bridge (bridge-netN for a second card on the same bridge), with the address the
    // card has inside the container while it runs, and the fixed one its configuration gives, if any.
    private sealed record Network(string Name, string? Ipv4, int Prefix, string Mac, string? Gateway, string? Fixed, string? Ipv6);

    private static List<Network> Networks(ProxmoxContainer c)
    {
        var list = new List<Network>();
        foreach (var nic in c.Config.Nics)
        {
            var card = c.Running ? c.Interfaces.FirstOrDefault(i => i.Name == nic.Name) : null;
            var name = nic.Bridge.Length == 0 ? nic.Key : list.Any(n => n.Name == nic.Bridge) ? $"{nic.Bridge}-{nic.Key}" : nic.Bridge;
            var fixedIp = nic.Ip is { } ip && ip.Contains('/') ? ip[..ip.IndexOf('/')] : null;
            list.Add(new Network(name, card?.Ipv4, card?.Ipv4Prefix ?? 0, card?.MacAddress is { Length: > 0 } mac ? mac : nic.MacAddress,
                nic.Gateway, fixedIp, card?.Ipv6));
        }
        return list;
    }

    private static string NetworkMode(ProxmoxContainer c) => Networks(c).FirstOrDefault()?.Name ?? "none";

    private static JsonObject NetworksJson(ProxmoxContainer c)
    {
        var networks = new JsonObject();
        foreach (var n in Networks(c))
        {
            var endpoint = new JsonObject
            {
                ["NetworkID"] = n.Name,
                ["MacAddress"] = n.Mac,
                ["IPAddress"] = n.Ipv4 ?? "",
                ["IPPrefixLen"] = n.Prefix,
                ["Gateway"] = n.Gateway ?? "",
                ["GlobalIPv6Address"] = n.Ipv6 ?? "",
                ["DNSNames"] = new JsonArray(c.Config.Hostname),
            };
            if (n.Fixed is not null) endpoint["IPAMConfig"] = new JsonObject { ["IPv4Address"] = n.Fixed };
            networks[n.Name] = endpoint;
        }
        return networks;
    }

    // Its mount points as Docker's Mounts: a volume of the server's (local-lvm:vm-101-disk-1) by that name, a folder of the
    // node's as a bind mount; read-write unless ro=1.
    private static JsonArray MountsJson(ProxmoxContainer c) =>
        new([.. c.Config.MountPoints.Select(m => (JsonNode)(m.Volume.StartsWith('/')
            ? new JsonObject { ["Type"] = "bind", ["Source"] = m.Volume, ["Destination"] = m.Path, ["RW"] = !m.ReadOnly }
            : new JsonObject { ["Type"] = "volume", ["Name"] = m.Volume, ["Source"] = m.Volume, ["Destination"] = m.Path, ["Driver"] = Lxc, ["RW"] = !m.ReadOnly }))]);

    private static JsonObject LabelsJson(ProxmoxContainer c)
    {
        var labels = new JsonObject();
        foreach (var (key, value) in Labels(c.Notes, c.Tags, c.Node, c.Vmid)) labels[key] = value;
        return labels;
    }

    // RFC 3339, as Docker writes its times; Docker's zero time for none.
    private static string Time(DateTime? at) =>
        at is { } t ? t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) : Never;
}
