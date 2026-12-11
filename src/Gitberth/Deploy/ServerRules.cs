using System.Globalization;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Engines;

namespace Gitberth.Deploy;

/// <summary>
/// What an app on a server carries of its settings, and what it can't yet, in the words the deploy's refusal and the screens
/// share: New app and the app's Settings leave out or name what a server can't carry, so a deploy is never refused for
/// something a form let through. Its own entrypoint, command, folder, user, stop signal and timeout, health check, labels,
/// environment, named volumes, memory and CPU limits are carried; Gitberth's agent is its first process and keeps its
/// logs, so an init and a log driver are the agent's, and it starts with its server (its restart policy).
/// </summary>
public static class ServerRules
{
    /// <summary>The fields an app on a server keeps, which its Settings tab shows: the rest is hidden or said once.</summary>
    public static readonly IReadOnlySet<SettingField> Carried = new HashSet<SettingField>
    {
        SettingField.Image, SettingField.Entrypoint, SettingField.Command, SettingField.WorkingDir, SettingField.User, SettingField.Env,
        SettingField.Ports, SettingField.Mounts, SettingField.Memory, SettingField.Cpu, SettingField.Health, SettingField.Labels, SettingField.Stop,
    };

    /// <summary>The settings beyond the classic ones that a server's container can't take yet, by what Settings calls them.</summary>
    public static IEnumerable<string> NotCarried(GitExtras x)
    {
        if (x.Tmpfs is { Count: > 0 }) yield return "tmpfs mounts";
        if (x.Hostname is not null || x.Domainname is not null) yield return "a host name";
        if (x.ExtraHosts is { Count: > 0 }) yield return "extra hosts";
        if (x.Dns is { Count: > 0 } || x.DnsSearch is { Count: > 0 } || x.DnsOptions is { Count: > 0 }) yield return "DNS settings";
        if (x.RestartRetries is not null) yield return "restart retries";
        if (x.MemoryReservation is not null || x.MemorySwap is not null) yield return "a memory reservation or swap";
        if (x.CpuShares is not null || x.CpusetCpus is not null) yield return "CPU shares or pinned CPUs";
        if (x.PidsLimit is not null) yield return "a process limit";
        if (x.ShmSize is not null) yield return "a shared memory size";
        if (x.Ulimits is { Count: > 0 }) yield return "ulimits";
        if (x.Devices is { Count: > 0 } || x.Gpus is not null) yield return "devices or GPUs";
        if (x.CapAdd is { Count: > 0 } || x.CapDrop is { Count: > 0 } || x.Privileged == true || x.SecurityOpt is { Count: > 0 }) yield return "security settings";
        if (x.ReadOnlyRootfs == true) yield return "a read-only file system";
        if (x.Sysctls is { Count: > 0 }) yield return "sysctls";
        if (x.LogDriver is not null || x.LogOptions is { Count: > 0 }) yield return "a log driver";
        if (x.Tty == true || x.OpenStdin == true) yield return "a terminal or open stdin";
    }

    /// <summary>
    /// The same, of settings as a form holds them (New app's Configure, an app's Settings), with its mounts and network
    /// mode: what <paramref name="settings"/> asks that a server's container can't take, each with the field it's in.
    /// </summary>
    public static IReadOnlyList<(SettingField Field, string What)> NotCarried(ContainerSettings settings)
    {
        var s = settings;
        var found = new List<(SettingField, string)>();
        if (s.Mounts.FirstOrDefault(m => m.Kind == MountKind.Bind) is { } bind) found.Add((SettingField.Mounts, $"a folder of this host ({bind.Source}) mounted at {bind.Target}"));
        if (s.Mounts.Any(m => m.Kind == MountKind.Tmpfs)) found.Add((SettingField.Mounts, "tmpfs mounts"));
        if (s.NetworkMode.Trim().Length > 0) found.Add((SettingField.NetworkMode, "a network mode of its own"));
        if (s.Hostname is { Length: > 0 } || s.Domainname is { Length: > 0 }) found.Add((SettingField.Hostname, "a host name"));
        if (s.ExtraHosts.Count > 0) found.Add((SettingField.ExtraHosts, "extra hosts"));
        if (s.Dns.Count > 0 || s.DnsSearch.Count > 0 || s.DnsOptions.Count > 0) found.Add((SettingField.Dns, "DNS settings"));
        if (s.Restart.Name == "on-failure") found.Add((SettingField.RestartPolicy, "restart retries"));
        if (s.Resources.MemoryReservationBytes is not null || s.Resources.MemorySwapBytes is not null) found.Add((SettingField.Memory, "a memory reservation or swap"));
        if (s.Resources.CpuShares is not null || s.Resources.CpusetCpus is { Length: > 0 }) found.Add((SettingField.Cpu, "CPU shares or pinned CPUs"));
        if (s.Resources.PidsLimit is not null) found.Add((SettingField.PidsLimit, "a process limit"));
        if (s.ShmSizeBytes is not null) found.Add((SettingField.ShmSize, "a shared memory size"));
        if (s.Ulimits.Count > 0) found.Add((SettingField.Ulimits, "ulimits"));
        if (s.Devices.Count > 0 || s.Gpus is { Length: > 0 }) found.Add((SettingField.Devices, "devices or GPUs"));
        if (s.CapAdd.Count > 0 || s.CapDrop.Count > 0 || s.Privileged || s.SecurityOpt.Count > 0) found.Add((SettingField.Capabilities, "security settings"));
        if (s.ReadOnlyRootfs) found.Add((SettingField.ReadOnlyRootfs, "a read-only file system"));
        if (s.Sysctls.Count > 0) found.Add((SettingField.Sysctls, "sysctls"));
        if (s.Logging.Driver.Length > 0 || s.Logging.Options is { Count: > 0 }) found.Add((SettingField.Logging, "a log driver"));
        if (s.Tty || s.OpenStdin) found.Add((SettingField.Terminal, "a terminal or open stdin"));
        return found;
    }

    /// <summary>
    /// A new app's settings as a server takes them: its logs are the agent's (no log driver), the agent is its init, and it
    /// starts with its server, so its restart policy is Unless stopped. Anything else stays, for <see cref="NotCarried(ContainerSettings)"/> to name.
    /// </summary>
    public static ContainerSettings ForServer(ContainerSettings settings) => settings with
    {
        Logging = new LogSetting(),
        Init = false,
        Restart = settings.Restart.Name == "on-failure" ? settings.Restart : new RestartSetting(),
    };

    /// <summary>
    /// One thing a server can't run, said as a deploy refuses it (and its page warns before): "Shop has tmpfs mounts, which
    /// Rack can't run yet: clear them in its Settings." An app stays on the engine it was made on, so the fix is the app's.
    /// </summary>
    public static string Refusal(string app, string what, string server, string fix) => $"{app} has {what}, which {server} can't run yet: {fix}.";

    /// <summary>
    /// What a new app asks that a server can't run yet, as New app says it (where it can still be kept on this host): "A
    /// server can't run a process limit yet: take it out, or keep it on this host."
    /// </summary>
    public static string NotOnNewServer(IReadOnlyList<string> what) =>
        $"A server can't run {Join(what)} yet: take {(what.Count == 1 ? "it" : "them")} out, or keep it on this host.";

    /// <summary>
    /// Why something a server can't run yet isn't added to an app on a server (a release command, scheduled commands, config
    /// files, Docker networks, databases, previews), said wherever it's asked for (a page, an agent's tool, the API), so its
    /// next deploy is never refused for it: "Shop runs on a server, and release commands don't reach a server yet."
    /// </summary>
    public static string NotOnServer(string app, string what) => $"{app} runs on a server, and {what} don't reach a server yet.";

    /// <summary>
    /// A variable a server can't keep as it is, by its name and never its value, as its deploy refuses it (and its page,
    /// New app and its Settings say before): "The variable SITE_NAME can't go to Rack as it is: its value has a character
    /// outside ASCII, which Proxmox doesn't keep as it is." Each adds its fix.
    /// </summary>
    /// <param name="why">The engine's words (<see cref="IEngineDeploys.EnvProblem"/>).</param>
    /// <param name="fromImage">The image sets it, and the app doesn't.</param>
    public static string Variable(string name, string server, string why, bool fromImage = false) =>
        $"The variable {name}{(fromImage ? ", which the image sets," : "")} can't go to {server} as it is: {why}.";

    /// <summary>
    /// The same, as a deploy refuses it and the app's page says it before: an app stays on its server, so the fix is in its
    /// Environment tab.
    /// </summary>
    public static string VariableRefusal(string name, string server, string why, bool fromImage = false) =>
        Variable(name, server, why, fromImage) + (fromImage ? " Give it a value of its own in its Environment tab." : " Change it in its Environment tab.");

    /// <summary>
    /// The first of an app's own variables a server can't keep, as its deploy refuses it: the ones its deploys there get
    /// (every deploy's and production's, with a value), in their order. Null when it can keep them all.
    /// </summary>
    public static string? VariablesProblem(IEngineDeploys server, IEnumerable<(EnvScope Scope, string Key, string Value)> own)
    {
        var vars = own.Where(v => v.Value.Length > 0).Select(v => new EnvSetting(v.Key, v.Value, Scope: v.Scope));
        foreach (var v in EnvScopes.ForDeploy(vars, preview: false))
            if (server.EnvProblem(v.Key, v.Value) is { } why)
                return VariableRefusal(v.Key, server.Name, why);
        return null;
    }

    /// <summary>"tmpfs mounts and extra hosts", for a sentence.</summary>
    public static string Join(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    /// <summary>
    /// What an app's volumes ask that moving its current container's on the server can't give: one the container has at a
    /// path the app has no volume at any more (it went, or moved to another path), or one whose read-only differs. Null when
    /// moving them does: a volume the app has that the container hasn't is made new at the deploy.
    /// </summary>
    public static string? VolumesProblem(string slug, string server, ServerContainer current, IReadOnlyList<NewVolume> volumes)
    {
        foreach (var v in current.Volumes)
        {
            if (volumes.FirstOrDefault(n => SamePath(n.Path, v.Path)) is not { } wanted)
                return $"{slug}'s container {Number(current)} on {server} has a volume at {v.Path}, which the app's settings don't have any more, and Gitberth doesn't move a volume to another path or let one go on a server yet: put a volume at {v.Path} back in its Settings › Volumes, so its data is kept, then deploy again.";
            if (wanted.ReadOnly != v.ReadOnly)
                return $"The volume at {v.Path} is {(wanted.ReadOnly ? "read-only" : "writable")} in {slug}'s settings and {(v.ReadOnly ? "read-only" : "writable")} in its container {Number(current)} on {server}, and Gitberth doesn't change that on a server yet: set it back in its Settings › Volumes, then deploy again.";
        }
        return null;
    }

    /// <summary>
    /// The same, said where the change is made (the Settings tab's Volumes, before it's saved): what this edit of the volumes
    /// would make the next deploy refuse; null when it wouldn't.
    /// </summary>
    public static string? VolumesChange(string server, IReadOnlyList<ServerVolume> current, IReadOnlyList<MountSetting> wanted)
    {
        foreach (var v in current)
        {
            var named = wanted.Where(m => m.Kind == MountKind.Volume).ToList();
            if (named.FirstOrDefault(m => SamePath(m.Target, v.Path)) is not { } kept)
                return $"Its data at {v.Path} is in a volume on {server}, which Gitberth can't move to another path or let go of there yet: keep a volume at {v.Path}, or its next deploy is refused.";
            if (kept.ReadOnly != v.ReadOnly)
                return $"The volume at {v.Path} is {(v.ReadOnly ? "read-only" : "writable")} on {server}, and Gitberth can't change that there yet: set it back, or its next deploy is refused.";
        }
        return null;
    }

    /// <summary>One path, written with or without its last "/".</summary>
    public static bool SamePath(string a, string b) => string.Equals(Trimmed(a), Trimmed(b), StringComparison.Ordinal);

    private static string Trimmed(string path) => path.Length > 1 ? path.TrimEnd('/') : path;

    private static string Number(ServerContainer c) => c.Vmid.ToString(CultureInfo.InvariantCulture);
}
