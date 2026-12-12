using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// What a container's notes say for Gitberth: the first fenced block marked gitberth in them, a JSON object with Docker's
/// own names for what Proxmox has no place for. "Image" is the image it was made from, "Labels" its labels (text values) and
/// "ExposedPorts" the ports its app listens on ({"8080/tcp":{}}), which Gitberth shows as published on the container's own
/// address. The block is Markdown, so Proxmox shows it as it is:
/// <code>
/// ```gitberth
/// {"Image":"ghcr.io/acme/shop:1.4","Labels":{"gitberth.managed":"true"},"ExposedPorts":{"8080/tcp":{}}}
/// ```
/// </code>
/// A container without the block (one Gitberth didn't make) has none of these.
/// </summary>
/// <param name="Ports">Each port with its protocol, as (8080, "tcp").</param>
public sealed record ProxmoxNotes(string? Image, IReadOnlyDictionary<string, string> Labels, IReadOnlyList<(int Port, string Protocol)> Ports)
{
    /// <summary>A container's notes without a block of Gitberth's.</summary>
    public static readonly ProxmoxNotes None = new(null, new Dictionary<string, string>(), []);

    /// <summary>The line that opens the block.</summary>
    public const string Fence = "```gitberth";

    /// <summary>The most notes Proxmox keeps of a container (its description), in characters.</summary>
    public const int MaxLength = 8192;

    /// <summary>
    /// Notes with Gitberth's block: <paramref name="about"/> (a sentence for whoever reads them on the server), then the
    /// block with the image, the labels (sorted) and the ports the app listens on.
    /// </summary>
    public static string Write(string about, string image, IReadOnlyDictionary<string, string> labels, IEnumerable<(int Port, string Protocol)> ports)
    {
        var block = new JsonObject { ["Image"] = image };
        var named = new JsonObject();
        foreach (var (key, value) in labels.OrderBy(l => l.Key, StringComparer.Ordinal)) named[key] = value;
        block["Labels"] = named;
        var exposed = new JsonObject();
        foreach (var (port, protocol) in ports.Distinct().OrderBy(p => p.Port).ThenBy(p => p.Protocol, StringComparer.Ordinal))
            exposed[$"{port.ToString(CultureInfo.InvariantCulture)}/{protocol}"] = new JsonObject();
        block["ExposedPorts"] = exposed;
        return $"{about.Trim()}\n\n{Fence}\n{block.ToJsonString()}\n```\n";
    }

    /// <summary>The same notes with other labels: what's above Gitberth's block, the image and the ports as they were.</summary>
    public static string Relabel(string? description, IReadOnlyDictionary<string, string> labels)
    {
        var notes = Read(description);
        var lines = (description ?? "").Split('\n');
        var fence = Array.FindIndex(lines, l => l.Trim() == Fence);
        return Write(fence < 0 ? description ?? "" : string.Join('\n', lines[..fence]), notes.Image ?? "", labels, notes.Ports);
    }

    /// <summary>What the first block of Gitberth's in <paramref name="description"/> says; <see cref="None"/> when it has none or it isn't readable.</summary>
    public static ProxmoxNotes Read(string? description)
    {
        var lines = (description ?? "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() != Fence) continue;
            var end = Array.FindIndex(lines, i + 1, l => l.Trim() == "```");
            if (end < 0) return None;
            try
            {
                if (JsonNode.Parse(string.Join('\n', lines[(i + 1)..end])) is not JsonObject block) return None;
                var labels = new Dictionary<string, string>(StringComparer.Ordinal);
                if (block["Labels"] is JsonObject given)
                    foreach (var (key, value) in given)
                        if (value is JsonValue v && v.TryGetValue<string>(out var text)) labels[key] = text;
                var ports = new List<(int, string)>();
                if (block["ExposedPorts"] is JsonObject exposed)
                    foreach (var (key, _) in exposed)
                        if (ProxmoxText.Port(key) is { } port) ports.Add(port);
                var image = block["Image"] is JsonValue i2 && i2.TryGetValue<string>(out var named) && named.Length > 0 ? named : null;
                return new ProxmoxNotes(image, labels, ports);
            }
            catch (JsonException)
            {
                return None;
            }
        }
        return None;
    }
}

/// <summary>The small readings and writings the Proxmox engine shares: Proxmox's own formats, and Docker's.</summary>
public static class ProxmoxText
{
    /// <summary>
    /// A Proxmox property string ("name=eth0,bridge=vmbr0,ip=dhcp"; a disk's "local-lvm:vm-101-disk-0,size=8G") as its keys
    /// and values; a part without "=" is the value of <paramref name="bareKey"/>. Empty for none.
    /// </summary>
    public static Dictionary<string, string> PropertyString(string? text, string bareKey)
    {
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) parts.TryAdd(bareKey, part);
            else parts.TryAdd(part[..eq], part[(eq + 1)..]);
        }
        return parts;
    }

    /// <summary>A guest's tags as Proxmox writes them ("web;prod"; older versions also took commas and spaces), in order, each once.</summary>
    public static IReadOnlyList<string> Tags(string? text) =>
        [.. (text ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>A port as Docker names it ("8080/tcp", or "8080" for TCP): the number and the protocol; null for what isn't one.</summary>
    public static (int Port, string Protocol)? Port(string text)
    {
        var slash = text.IndexOf('/');
        var protocol = slash < 0 ? "tcp" : text[(slash + 1)..].ToLowerInvariant();
        return int.TryParse(slash < 0 ? text : text[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
               && port is > 0 and <= 65535 && protocol is "tcp" or "udp" or "sctp"
            ? (port, protocol)
            : null;
    }

    /// <summary>
    /// A container's ID, as Docker's are: 64 hex digits, the SHA-256 of what makes it this container and no other, on this
    /// engine (<paramref name="engine"/>), node and number: Proxmox's own creation time for it (meta's ctime), or, for a
    /// container older than that, its root disk's volume. Neither changes while the container is there; a container made
    /// again under the same number has a creation time of its own.
    /// </summary>
    public static string ContainerId(string engine, string node, int vmid, string made) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{engine}/{node}/{vmid.ToString(CultureInfo.InvariantCulture)}/{made}")));

    /// <summary>
    /// The containers' names, by number: each one's host name, but where two or more have the same one, theirs is
    /// hostname-vmid; again until no two share a name (a host name can look like another's hostname-vmid). One without a host
    /// name is CT&lt;vmid&gt;, as Proxmox calls it.
    /// </summary>
    public static IReadOnlyDictionary<int, string> Names(IEnumerable<(int Vmid, string Hostname)> containers)
    {
        var names = containers.ToDictionary(c => c.Vmid, c => c.Hostname.Length > 0 ? c.Hostname : $"CT{c.Vmid.ToString(CultureInfo.InvariantCulture)}");
        var numbered = new HashSet<int>();
        while (true)
        {
            var shared = names.GroupBy(n => n.Value, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .SelectMany(g => g.Select(n => n.Key)).Where(v => !numbered.Contains(v)).ToList();
            if (shared.Count == 0) return names;
            foreach (var vmid in shared)
            {
                names[vmid] = $"{names[vmid]}-{vmid.ToString(CultureInfo.InvariantCulture)}";
                numbered.Add(vmid);
            }
        }
    }

    /// <summary>
    /// A size as Proxmox writes a disk's ("8G", "512M", "1T", "100K": powers of 1024; a bare number is bytes), in bytes;
    /// null for what isn't one.
    /// </summary>
    public static long? Bytes(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0) return null;
        var unit = char.ToUpperInvariant(text[^1]);
        var shift = unit switch { 'K' => 10, 'M' => 20, 'G' => 30, 'T' => 40, _ => 0 };
        var number = shift == 0 ? text : text[..^1];
        return double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount > 0 && amount < 1L << 20
            ? (long)(amount * (1L << shift))
            : null;
    }

    /// <summary>A size as a screen says it: "8 GiB", "1.5 GiB", "512 MiB", "100 KiB", "900 B".</summary>
    public static string Size(long bytes)
    {
        var (amount, unit) = bytes switch
        {
            >= 1L << 40 => (bytes / (double)(1L << 40), "TiB"),
            >= 1L << 30 => (bytes / (double)(1L << 30), "GiB"),
            >= 1L << 20 => (bytes / (double)(1L << 20), "MiB"),
            >= 1L << 10 => (bytes / (double)(1L << 10), "KiB"),
            _ => (bytes, "B"),
        };
        return $"{amount.ToString(amount >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture)} {unit}";
    }

    /// <summary>A while, in Docker's words ("Up 3 hours", "Exited (0) 2 days ago"): its HumanDuration, as docker ps writes it.</summary>
    public static string Duration(TimeSpan span)
    {
        var seconds = (long)span.TotalSeconds;
        if (seconds < 1) return "Less than a second";
        if (seconds == 1) return "1 second";
        if (seconds < 60) return $"{seconds} seconds";
        var minutes = (long)span.TotalMinutes;
        if (minutes == 1) return "About a minute";
        if (minutes < 60) return $"{minutes} minutes";
        var hours = (long)(span.TotalHours + 0.5);
        if (hours == 1) return "About an hour";
        if (hours < 48) return $"{hours} hours";
        if (hours < 24 * 7 * 2) return $"{hours / 24} days";
        if (hours < 24 * 30 * 2) return $"{hours / 24 / 7} weeks";
        if (hours < 24 * 365 * 2) return $"{hours / 24 / 30} months";
        return $"{(long)span.TotalHours / 24 / 365} years";
    }
}
