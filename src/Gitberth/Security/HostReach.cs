using System.Text.Json.Nodes;
using Gitberth.Apps;

namespace Gitberth.Security;

/// <summary>What a container's access to the host is read against: Gitberth's own binds in it, and the volumes that reach the host.</summary>
/// <param name="DataHostDir">
/// Where Gitberth's data folder is on the Docker host. Under it, an app's config files (configs/…, read-only) and a Compose
/// app's own folders (compose/&lt;its slug&gt;/…) are Gitberth's own binds, not the host's. Null when it isn't known: every
/// bind counts then.
/// </param>
/// <param name="Slug">The app's slug, whose Compose folders are its own.</param>
/// <param name="GuardedVolumes">Volumes a container with access to the host mounts too (Gitberth's own data among them), each with that container's name.</param>
/// <param name="Siblings">
/// The app's own other containers (a Compose app's services, by name and ID): sharing one's network, processes or IPC
/// (network_mode: service:web) is the app's own, not another container's.
/// </param>
public sealed record HostReachContext(string? DataHostDir = null, string? Slug = null, IReadOnlyDictionary<string, string>? GuardedVolumes = null,
    IReadOnlySet<string>? Siblings = null)
{
    public static readonly HostReachContext None = new();
}

/// <summary>
/// What a container gets of the host beyond its own (<see cref="Act.Host"/>, an Owner's and an Admin's): a host folder (any:
/// /etc, /root, the Docker socket, Gitberth's data and countless others give the host away, and a read-only one still reads
/// its keys), a volume a container with that access uses (Gitberth's own data volume is one), privileged mode, a device,
/// GPUs, a capability beyond Docker's default ones, the host's or another container's network, processes, IPC or user
/// namespace, a security option but no-new-privileges, a kernel setting (sysctl). Read from settings (a plan, New app) or
/// from a container as Docker has it. Each line says one thing plainly ("the host folder /var/run/docker.sock").
/// </summary>
public static class HostReach
{
    /// <summary>The capabilities Docker gives every container: adding one of them changes nothing.</summary>
    internal static readonly IReadOnlySet<string> DefaultCapabilities = new HashSet<string>(StringComparer.Ordinal)
    {
        "CHOWN", "DAC_OVERRIDE", "FSETID", "FOWNER", "MKNOD", "NET_RAW", "SETGID", "SETUID", "SETFCAP", "SETPCAP", "NET_BIND_SERVICE", "SYS_CHROOT", "KILL",
        "AUDIT_WRITE",
    };

    /// <summary>
    /// The settings a person without <see cref="Act.Host"/> may still change on a container that has access to the host: its
    /// limits, restart policy, ports, logging and how it's stopped. Anything else changes what runs in it, or how.
    /// </summary>
    public static readonly IReadOnlySet<SettingField> Harmless = new HashSet<SettingField>
    {
        SettingField.RestartPolicy, SettingField.Memory, SettingField.Cpu, SettingField.PidsLimit, SettingField.ShmSize, SettingField.Ulimits,
        SettingField.Ports, SettingField.Logging, SettingField.Stop, SettingField.Hostname, SettingField.Init, SettingField.ReadOnlyRootfs, SettingField.Terminal,
    };

    /// <summary>The settings that can give a container access to the host, in the order a problem names them.</summary>
    public static readonly IReadOnlyList<SettingField> Fields =
    [
        SettingField.Mounts, SettingField.Privileged, SettingField.Devices, SettingField.Gpus, SettingField.Capabilities, SettingField.NetworkMode,
        SettingField.SecurityOpt, SettingField.Sysctls,
    ];

    /// <summary>What the settings give a container of the host, a line each; empty for nothing.</summary>
    public static IReadOnlyList<string> Of(ContainerSettings s, HostReachContext? context = null)
    {
        context ??= HostReachContext.None;
        var said = new List<string>();
        foreach (var m in s.Mounts)
        {
            if (m.Kind == MountKind.Bind && !Own(m.Source, m.ReadOnly, context)) said.Add(Folder(m.Source, m.ReadOnly));
            else if (m.Kind == MountKind.Volume && context.GuardedVolumes?.TryGetValue(m.Source, out var user) == true) said.Add(Volume(m.Source, user));
        }
        if (s.Privileged) said.Add("privileged mode");
        foreach (var d in s.Devices) said.Add($"the device {d.HostPath}");
        if (!string.IsNullOrWhiteSpace(s.Gpus)) said.Add($"GPUs ({s.Gpus.Trim()})");
        foreach (var cap in s.CapAdd)
            if (Capability(cap) is { } added) said.Add(added);
        if (Network(s.NetworkMode, context) is { } network) said.Add(network);
        foreach (var option in s.SecurityOpt)
            if (!NoNewPrivileges(option)) said.Add($"the security option {option.Trim()}");
        foreach (var key in s.Sysctls.Keys) said.Add($"the kernel setting {key}");
        return said.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What a container has of the host, as Docker has it (its inspect): the same, and the host's or another container's
    /// processes, IPC, host name or user namespace, which only a container made outside Gitberth can have. Empty for none.
    /// </summary>
    public static IReadOnlyList<string> Of(JsonObject? inspect, HostReachContext? context = null)
    {
        if (inspect is null) return [];
        context ??= HostReachContext.None;
        var said = new List<string>();
        foreach (var m in (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var readOnly = m["RW"] is JsonValue rw && rw.TryGetValue<bool>(out var writable) && !writable;
            switch (Str(m["Type"]))
            {
                case "bind" when Str(m["Source"]) is { Length: > 0 } source && !Own(source, readOnly, context):
                    said.Add(Folder(source, readOnly));
                    break;
                case "volume" when Str(m["Name"]) is { Length: > 0 } name && context.GuardedVolumes?.TryGetValue(name, out var user) == true:
                    said.Add(Volume(name, user));
                    break;
            }
        }
        if (inspect["HostConfig"] is JsonObject host)
        {
            if (host["Privileged"] is JsonValue p && p.TryGetValue<bool>(out var privileged) && privileged) said.Add("privileged mode");
            foreach (var d in (host["Devices"] as JsonArray ?? []).OfType<JsonObject>()) said.Add($"the device {Str(d["PathOnHost"]) ?? "?"}");
            if (host["DeviceRequests"] is JsonArray { Count: > 0 }) said.Add("GPUs");
            foreach (var cap in (host["CapAdd"] as JsonArray ?? []).Select(Str))
                if (cap is not null && Capability(cap) is { } added) said.Add(added);
            if (Network(Str(host["NetworkMode"]) ?? "", context) is { } network) said.Add(network);
            foreach (var (key, label) in new[] { ("PidMode", "processes"), ("IpcMode", "IPC"), ("UTSMode", "host name"), ("UsernsMode", "user namespace") })
            {
                var mode = Str(host[key]) ?? "";
                if (mode == "host") said.Add($"the host's {label}");
                else if (mode.StartsWith("container:", StringComparison.Ordinal) && !Sibling(mode, context)) said.Add($"the {label} of the container {mode["container:".Length..]}");
            }
            foreach (var option in (host["SecurityOpt"] as JsonArray ?? []).Select(Str))
                if (option is { Length: > 0 } && !NoNewPrivileges(option)) said.Add($"the security option {option.Trim()}");
            foreach (var (key, _) in host["Sysctls"] as JsonObject ?? []) said.Add($"the kernel setting {key}");
        }
        return said.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>What <paramref name="after"/> has that <paramref name="before"/> hadn't.</summary>
    public static IReadOnlyList<string> More(IReadOnlyList<string> before, IReadOnlyList<string> after) => after.Except(before, StringComparer.Ordinal).ToList();

    /// <summary>The lines joined as a sentence's end: "the host folder /srv; privileged mode".</summary>
    public static string Say(IReadOnlyList<string> lines) => string.Join("; ", lines);

    /// <summary>
    /// Whether a bind is one of Gitberth's own for the app: one of its config files (read-only, under the data folder's
    /// configs/), or a Compose app's own folder (under compose/&lt;its slug&gt;/), written plainly (no . or .. part, no doubled /).
    /// </summary>
    internal static bool Own(string source, bool readOnly, HostReachContext context)
    {
        if (context.DataHostDir is not { Length: > 0 } data) return false;
        var path = source.Trim();
        if (!path.StartsWith('/') || path.Contains("//", StringComparison.Ordinal) || path.Split('/').Any(p => p is "." or "..")) return false;
        var root = data.TrimEnd('/');
        bool Under(string folder) => path.StartsWith(root + "/" + folder + "/", StringComparison.Ordinal);
        return readOnly && Under("configs") || context.Slug is { Length: > 0 } slug && Under("compose/" + slug);
    }

    private static string Folder(string source, bool readOnly) => $"the host folder {source}{(readOnly ? ", read-only" : "")}";

    private static string Volume(string name, string user) => $"the volume {name}, which {user} uses with access to the host";

    /// <summary>Whether a capability is beyond Docker's default ones (written as Docker takes it: any case, CAP_ or not).</summary>
    public static bool BeyondDefault(string cap) => Capability(cap) is not null;

    // A capability beyond Docker's default ones, as a line; null for one of those (or nothing).
    private static string? Capability(string cap)
    {
        var name = cap.Trim().ToUpperInvariant();
        if (name.StartsWith("CAP_", StringComparison.Ordinal)) name = name[4..];
        if (name.Length == 0 || DefaultCapabilities.Contains(name)) return null;
        return name == "ALL" ? "every capability (ALL)" : $"the capability {name}";
    }

    // The host's network, or another container's (not one of the app's own); null for its own networks (a bridge, none, Gitberth's).
    private static string? Network(string mode, HostReachContext context) =>
        mode == "host" ? "the host's network"
        : mode.StartsWith("container:", StringComparison.Ordinal) && !Sibling(mode, context) ? $"the network of the container {mode["container:".Length..]}"
        : null;

    // "container:<name or ID>" naming one of the app's own other containers (Docker writes a Compose service's service: as its ID).
    private static bool Sibling(string mode, HostReachContext context)
    {
        var target = mode["container:".Length..];
        return target.Length > 0 && context.Siblings is { } siblings
            && siblings.Any(s => s == target || s.Length >= 12 && target.Length >= 12 && (s.StartsWith(target, StringComparison.Ordinal) || target.StartsWith(s, StringComparison.Ordinal)));
    }

    private static bool NoNewPrivileges(string option) =>
        option.Trim().ToLowerInvariant() is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true";

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
