using System.Globalization;
using System.Text.Json.Nodes;

namespace Gitberth.Engines.Proxmox;

/// <summary>GET /version: the server's Proxmox VE version (9.3.1), its release (9.3) and its build (repoid).</summary>
public sealed record ProxmoxVersion(string Version, string Release, string RepoId)
{
    internal static ProxmoxVersion Of(JsonNode? data) =>
        new(ProxmoxJson.Str(data, "version"), ProxmoxJson.Str(data, "release"), ProxmoxJson.Str(data, "repoid"));
}

/// <summary>A node of the server's cluster, as GET /nodes lists it.</summary>
/// <param name="Fingerprint">The SHA-256 fingerprint of the node's own certificate (AB:CD:…).</param>
public sealed record ProxmoxNode(string Name, string Status, int Cpus, long MemoryBytes, long Uptime, string Fingerprint)
{
    /// <summary>Whether the cluster can reach it now.</summary>
    public bool Online => Status == "online";

    internal static ProxmoxNode Of(JsonNode? row) => new(ProxmoxJson.Str(row, "node"), ProxmoxJson.Str(row, "status"),
        (int)ProxmoxJson.Long(row, "maxcpu"), ProxmoxJson.Long(row, "maxmem"), ProxmoxJson.Long(row, "uptime"), ProxmoxJson.Str(row, "ssl_fingerprint"));
}

/// <summary>
/// A guest's row in GET /cluster/resources?type=vm: what Proxmox's own status loop last saw of it, which it reads about every
/// ten seconds (a guest made a moment ago is "unknown", with little else, until then).
/// </summary>
/// <param name="Cpu">The share of its CPUs it used (0 to 1; a hair below 0 happens), over Proxmox's last few seconds.</param>
/// <param name="Cpus">How many CPUs it may use.</param>
/// <param name="Uid">A guest made by Proxmox 9 or later has an ID of its own; null for an older one.</param>
/// <param name="Lock">What holds it, while something does (a backup, a migration…).</param>
public sealed record ProxmoxGuest(int Vmid, string Node, string Type, string Name, string Status, IReadOnlyList<string> Tags, bool Template,
    long Uptime, double Cpu, double Cpus, long Memory, long MemoryLimit, long NetIn, long NetOut, string? Uid, string? Lock)
{
    /// <summary>An LXC container that isn't a template: what the engine lists.</summary>
    public bool Container => Type == "lxc" && !Template;

    internal static ProxmoxGuest Of(JsonNode? row) => new((int)ProxmoxJson.Long(row, "vmid"), ProxmoxJson.Str(row, "node"),
        ProxmoxJson.Str(row, "type"), ProxmoxJson.Str(row, "name"), ProxmoxJson.Str(row, "status"), ProxmoxText.Tags(ProxmoxJson.Str(row, "tags")),
        ProxmoxJson.Long(row, "template") == 1, ProxmoxJson.Long(row, "uptime"), ProxmoxJson.Double(row, "cpu"), ProxmoxJson.Double(row, "maxcpu"),
        ProxmoxJson.Long(row, "mem"), ProxmoxJson.Long(row, "maxmem"), ProxmoxJson.Long(row, "netin"), ProxmoxJson.Long(row, "netout"),
        ProxmoxJson.Str(row, "uid") is { Length: > 0 } uid ? uid : null, ProxmoxJson.Str(row, "lock") is { Length: > 0 } held ? held : null);
}

/// <summary>GET /nodes/{node}/lxc/{vmid}/status/current: the container as it is now (Proxmox reads it there and then).</summary>
public sealed record ProxmoxStatus(string Status, long Uptime, int Pid, double Cpu, double Cpus, long Memory, long MemoryLimit, long NetIn, long NetOut)
{
    internal static ProxmoxStatus Of(JsonNode? data) => new(ProxmoxJson.Str(data, "status"), ProxmoxJson.Long(data, "uptime"),
        (int)ProxmoxJson.Long(data, "pid"), ProxmoxJson.Double(data, "cpu"), ProxmoxJson.Double(data, "cpus"), ProxmoxJson.Long(data, "mem"),
        ProxmoxJson.Long(data, "maxmem"), ProxmoxJson.Long(data, "netin"), ProxmoxJson.Long(data, "netout"));
}

/// <summary>A network card inside a running container (GET …/interfaces), with its first IPv4 and IPv6 address.</summary>
public sealed record ProxmoxInterface(string Name, string MacAddress, string? Ipv4, int Ipv4Prefix, string? Ipv6, int Ipv6Prefix)
{
    internal static ProxmoxInterface Of(JsonNode? row)
    {
        var (v4, v4Prefix) = Address(ProxmoxJson.Str(row, "inet"));
        var (v6, v6Prefix) = Address(ProxmoxJson.Str(row, "inet6"));
        return new(ProxmoxJson.Str(row, "name"), ProxmoxJson.Str(row, "hwaddr").ToUpperInvariant(), v4, v4Prefix, v6, v6Prefix);
    }

    // "10.1.1.153/24": the address and its prefix; nothing for none.
    private static (string? Address, int Prefix) Address(string cidr)
    {
        var slash = cidr.IndexOf('/');
        var address = slash < 0 ? cidr : cidr[..slash];
        var prefix = slash >= 0 && int.TryParse(cidr[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0;
        return (address.Length > 0 ? address : null, prefix);
    }
}

/// <summary>A storage on a node (GET /nodes/{node}/storage), and what it may hold.</summary>
/// <param name="Content">What it holds, by Proxmox's names: vztmpl (container templates), rootdir (container disks), images, iso…</param>
public sealed record ProxmoxStorage(string Name, string Type, IReadOnlyList<string> Content, bool Active, bool Enabled, long Available, long Total)
{
    /// <summary>It can hold container templates, the images Gitberth ships.</summary>
    public bool Templates => Content.Contains("vztmpl");

    /// <summary>It can hold containers' disks.</summary>
    public bool Disks => Content.Contains("rootdir");

    internal static ProxmoxStorage Of(JsonNode? row) => new(ProxmoxJson.Str(row, "storage"), ProxmoxJson.Str(row, "type"),
        [.. ProxmoxJson.Str(row, "content").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
        ProxmoxJson.Long(row, "active") == 1, ProxmoxJson.Long(row, "enabled") == 1, ProxmoxJson.Long(row, "avail"), ProxmoxJson.Long(row, "total"));
}

/// <summary>A bridge on a node (GET /nodes/{node}/network?type=any_bridge): what a container's network card joins.</summary>
/// <param name="Ports">The physical cards it bridges, as Proxmox lists them.</param>
public sealed record ProxmoxBridge(string Name, string Type, bool Active, string? Cidr, string? Ports)
{
    internal static ProxmoxBridge Of(JsonNode? row) => new(ProxmoxJson.Str(row, "iface"), ProxmoxJson.Str(row, "type"),
        ProxmoxJson.Long(row, "active") == 1, ProxmoxJson.Str(row, "cidr") is { Length: > 0 } cidr ? cidr : null,
        ProxmoxJson.Str(row, "bridge_ports") is { Length: > 0 } ports ? ports : null);
}

/// <summary>
/// A task Proxmox runs (a start, a stop, a pull…), by its UPID (UPID:node:pid:pstart:starttime:type:id:user:) and, once
/// asked, its status: running, or stopped with an exit status, "OK" when it did what it was asked.
/// </summary>
public sealed record ProxmoxTask(string Upid, string Node, string Type, string Id, string Status = "", string? ExitStatus = null)
{
    /// <summary>It has ended, one way or the other.</summary>
    public bool Ended => Status == "stopped";

    /// <summary>It ended doing what it was asked: OK, or OK with warnings ("WARNINGS: 2").</summary>
    public bool Succeeded => Ended && (ExitStatus == "OK" || ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) == true);

    /// <summary>The task a UPID names, before its status is known; null for what isn't one.</summary>
    public static ProxmoxTask? Parse(string? upid)
    {
        var parts = upid?.Split(':') ?? [];
        return parts.Length >= 8 && parts[0] == "UPID" && parts[1].Length > 0 ? new ProxmoxTask(upid!, parts[1], parts[5], parts[6]) : null;
    }

    internal ProxmoxTask With(JsonNode? status) =>
        this with { Status = ProxmoxJson.Str(status, "status"), ExitStatus = ProxmoxJson.Str(status, "exitstatus") is { Length: > 0 } exit ? exit : null };
}

/// <summary>The certificate a server shows, read without trusting it, for its owner to confirm before it's pinned.</summary>
/// <param name="Fingerprint">Its SHA-256 fingerprint, as AB:CD:… (what Proxmox shows under Certificates).</param>
public sealed record ProxmoxCertificate(string Fingerprint, string Subject, string Issuer, DateTime NotAfter);

/// <summary>A network card in a container's configuration (net0, net1…), as Proxmox writes it.</summary>
/// <param name="Key">net0, net1…</param>
/// <param name="Name">Its name inside the container: eth0.</param>
/// <param name="Ip">dhcp, manual, or a fixed address with its prefix (10.1.1.50/24); null when it has no IPv4 setting.</param>
public sealed record ProxmoxNic(string Key, string Name, string Bridge, string MacAddress, string? Ip, string? Gateway);

/// <summary>
/// A container's configuration (GET /nodes/{node}/lxc/{vmid}/config): every key as Proxmox wrote it, with what the engine
/// reads from it. A key left out has Proxmox's default (no cores: all of the node's CPUs; no onboot: not started at boot).
/// </summary>
public sealed class ProxmoxConfig(JsonObject? values)
{
    private readonly JsonObject _values = values ?? [];

    /// <summary>A key's value as text (a number as Proxmox wrote it); null when it isn't set.</summary>
    public string? this[string key] => _values[key] is { } value ? ProxmoxJson.Text(value) : null;

    /// <summary>Its host name, which is its name.</summary>
    public string Hostname => this["hostname"] ?? "";

    /// <summary>Its notes, as Proxmox shows them (Markdown).</summary>
    public string Description => this["description"] ?? "";

    /// <summary>Its tags, in Proxmox's order.</summary>
    public IReadOnlyList<string> Tags => ProxmoxText.Tags(this["tags"]);

    /// <summary>Its memory, in MiB; null when it isn't set.</summary>
    public long? MemoryMib => long.TryParse(this["memory"], NumberStyles.None, CultureInfo.InvariantCulture, out var mib) ? mib : null;

    /// <summary>How many CPUs it may use; null for all of the node's.</summary>
    public int? Cores => int.TryParse(this["cores"], NumberStyles.None, CultureInfo.InvariantCulture, out var cores) ? cores : null;

    /// <summary>It's started when the node boots.</summary>
    public bool OnBoot => this["onboot"] == "1";

    /// <summary>The distribution Proxmox set it up for (debian, alpine…), or "unmanaged" for one made from an app's image.</summary>
    public string OsType => this["ostype"] ?? "";

    /// <summary>What an app container (one made from an OCI image) runs, as one command line; null for a system container.</summary>
    public string? Entrypoint => this["entrypoint"] is { Length: > 0 } line ? line : null;

    /// <summary>An app container's environment, as NAME=value each (Proxmox keeps them apart with NUL characters).</summary>
    public IReadOnlyList<string> Env => (this["env"] ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// When Proxmox made it, from its meta key (ctime, in Unix seconds); null for a container made before Proxmox kept it
    /// (versions before 9).
    /// </summary>
    public long? Created =>
        ProxmoxText.PropertyString(this["meta"], "") is var meta && meta.TryGetValue("ctime", out var ctime)
        && long.TryParse(ctime, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : null;

    /// <summary>Its root disk's volume (local-lvm:vm-101-disk-0); null when it has none.</summary>
    public string? RootVolume => ProxmoxText.PropertyString(this["rootfs"], "volume").TryGetValue("volume", out var volume) && volume.Length > 0 ? volume : null;

    /// <summary>Its root disk's size in bytes (its rootfs's size=8G); null when it doesn't say.</summary>
    public long? RootSize => ProxmoxText.Bytes(ProxmoxText.PropertyString(this["rootfs"], "volume").GetValueOrDefault("size"));

    /// <summary>The storage its root disk is on (local-lvm); null when it has none.</summary>
    public string? RootStorage => RootVolume is { } volume && volume.IndexOf(':') is > 0 and var colon ? volume[..colon] : null;

    /// <summary>Its network cards, net0 first.</summary>
    public IReadOnlyList<ProxmoxNic> Nics =>
    [
        .. _values.Select(p => p.Key)
            .Where(k => k.StartsWith("net", StringComparison.Ordinal) && int.TryParse(k[3..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .OrderBy(k => int.Parse(k[3..], CultureInfo.InvariantCulture))
            .Select(k => (Key: k, Parts: ProxmoxText.PropertyString(this[k], "name")))
            .Select(n => new ProxmoxNic(n.Key, n.Parts.GetValueOrDefault("name") ?? "", n.Parts.GetValueOrDefault("bridge") ?? "",
                (n.Parts.GetValueOrDefault("hwaddr") ?? "").ToUpperInvariant(), n.Parts.GetValueOrDefault("ip"), n.Parts.GetValueOrDefault("gw"))),
    ];

    /// <summary>
    /// Its mount points (mp0, mp1…, in order): each one's key, its volume (local-lvm:vm-101-disk-1, or a folder of the node's
    /// for a bind mount), where it's mounted and whether it's read-only.
    /// </summary>
    public IReadOnlyList<ServerVolume> MountPoints =>
    [
        .. _values.Select(p => p.Key)
            .Where(k => k.StartsWith("mp", StringComparison.Ordinal) && k.Length > 2 && int.TryParse(k[2..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .OrderBy(k => int.Parse(k[2..], CultureInfo.InvariantCulture))
            .Select(k => (Key: k, Parts: ProxmoxText.PropertyString(this[k], "volume")))
            .Select(m => new ServerVolume(m.Key, m.Parts.GetValueOrDefault("volume") ?? "", m.Parts.GetValueOrDefault("mp") ?? "", m.Parts.GetValueOrDefault("ro") == "1")),
    ];

    /// <summary>The folder an app container starts in (its raw lxc.init.cwd); null when it doesn't say.</summary>
    public string? WorkingDir =>
        _values["lxc"] is JsonArray raw
            ? raw.OfType<JsonArray>().Where(p => p.Count == 2 && ProxmoxJson.Text(p[0]) == "lxc.init.cwd").Select(p => ProxmoxJson.Text(p[1])).FirstOrDefault(d => d.Length > 0)
            : null;
}

/// <summary>Reading Proxmox's JSON, which writes some numbers as text ("0.00", a volume's ctime) and some flags as 0 and 1.</summary>
internal static class ProxmoxJson
{
    /// <summary>A value as text: a string as it is, a number or flag as written; "" for none.</summary>
    public static string Text(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => "",
    };

    /// <summary>The named value as text; "" when it isn't there.</summary>
    public static string Str(JsonNode? node, string name) => node is JsonObject o && o[name] is { } value ? Text(value) : "";

    /// <summary>The named whole number, written as a number or as text; 0 when it isn't one.</summary>
    public static long Long(JsonNode? node, string name) =>
        double.TryParse(Str(node, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? (long)n : 0;

    /// <summary>The named number, written as a number or as text; 0 when it isn't one.</summary>
    public static double Double(JsonNode? node, string name) =>
        double.TryParse(Str(node, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : 0;
}
