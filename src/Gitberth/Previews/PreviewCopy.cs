using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Services;

namespace Gitberth.Previews;

/// <summary>
/// A preview's settings, copied from its parent when it's made and again before each of its deploys: the source, the
/// build, the build filters, the limits, the health URL, Vercel's switch, the settings beyond the classic ones, the ports, the volumes and
/// the networks. Some are never copied, so a preview can't take anything production holds: bind mounts (host folders
/// production writes into), host devices and privileged mode, which gives a container every device (a serial stick is
/// one container's at a time), fixed addresses on networks and own LAN addresses (two containers can't hold one), the
/// names production answers to on its networks (Docker would split their traffic), and the parent's domains. Nor what
/// reaches past the container into the host (capabilities beyond Docker's own, security options but no-new-privileges,
/// sysctls and GPUs), unless an Owner or Admin gave those to the app's previews and environments, and never to a pull
/// request from a fork (<see cref="Extras"/>). Its web port gets a host port of its own; the parent's other ports stay
/// inside Docker. Its named volumes are its own already: they're named after its slug, and it keeps each one it has
/// (<see cref="SyncVolumes"/>), even where the parent has a tmpfs now (<see cref="TmpfsUnderVolumes"/>).
/// </summary>
public static class PreviewCopy
{
    public static void Sync(AppDefinition preview, AppDefinition parent, PreviewInfo info)
    {
        preview.Source = AppSource.Git;
        // A Compose app's preview is a project of its own (gb-<preview's slug>), its container its web service's.
        preview.ComposeFile = parent.ComposeFile;
        preview.WebService = parent.ComposeFile is null ? null : parent.WebService;
        preview.Container = parent.ComposeFile is not null && parent.WebService is { Length: > 0 } web ? Compose.ComposeNames.Member(preview.Slug, web) : null;
        // An environment deploys on every push to its branch, as production does (the watcher's); a preview is deployed by its parent's previews.
        preview.AutoDeploy = info.IsEnvironment;
        preview.PreviewMode = PreviewMode.Off;
        preview.Owner = parent.Owner;
        preview.Repo = parent.Repo;
        preview.Branch = info.Branch;
        preview.Subdirectory = parent.Subdirectory;
        preview.DockerfileMode = parent.DockerfileMode;
        preview.CustomDockerfile = parent.CustomDockerfile;
        preview.ProjectHint = parent.ProjectHint;
        // Its install, build and start commands and the rest: built as production is.
        preview.BuildSettings = parent.BuildSettings;
        preview.RestartPolicy = parent.RestartPolicy;
        preview.MemoryLimitMb = parent.MemoryLimitMb;
        preview.CpuLimit = parent.CpuLimit;
        preview.HealthCheckPath = parent.HealthCheckPath;
        preview.VercelVariables = parent.VercelVariables;
        // A preview's new commits go through its parent's build filters: copied before each deploy, which reads them.
        preview.WatchPaths = parent.WatchPaths;
        preview.IgnoredPaths = parent.IgnoredPaths;
        // So do its parent's Wait for checks: a preview waits for its commit's checks when the parent's say previews wait too.
        preview.ChecksGate = parent.ChecksGate;
        // [builder B, B2] The parent's release command runs before each of the preview's versions takes over too (with the
        // preview's own variables and databases), as the parent's start-time migrations run in it.
        preview.ReleaseCommand = parent.ReleaseCommand;
        preview.ReleaseTimeoutMinutes = parent.ReleaseTimeoutMinutes;
        preview.ReleaseService = parent.ReleaseService;

        var ports = Ports(parent.Ports, preview.Ports, preview.DetectedPort, preview.OnServer);
        if (PortsKey(ports) != PortsKey(preview.Ports.OrderBy(p => p.Id)))
        {
            preview.Ports.Clear();
            preview.Ports.AddRange(ports);
        }
        SyncVolumes(preview.Volumes, parent.Volumes);
        // After the volumes: a tmpfs the parent has where the preview keeps a volume isn't copied (Docker mounts one thing at a path).
        preview.RuntimeExtras = GitExtras.Write(WithoutTmpfsUnder(Extras(GitExtras.Parse(parent.RuntimeExtras), info.FromFork, parent.PreviewHostAccess), preview.Volumes));
        // A fork's code joins none of the parent's networks, where its other services (a database that trusts its network)
        // wait: only Gitberth's own, which every app is on.
        var networks = info.FromFork ? [] : Networks(parent.Networks);
        if (!networks.Select(n => n.Network).SequenceEqual(preview.Networks.OrderBy(n => n.Id).Select(n => n.Network), StringComparer.Ordinal)
            || preview.Networks.Any(n => n.Alias is not null || n.IPv4Address is not null))
        {
            preview.Networks.Clear();
            preview.Networks.AddRange(networks);
        }
    }

    /// <summary>
    /// The preview's ports: the parent's, each by its container port, all inside Docker but the web port, which is on the
    /// LAN on the preview's own host port (<paramref name="current"/>'s, or none yet: its maker picks one). The web port's
    /// container port is the parent's, unless the preview's own code moved it (a build found the app listens elsewhere).
    /// </summary>
    /// <param name="detectedPort">The port the preview's last build found its app listens on.</param>
    /// <param name="onServer">The preview runs on a server, where each port is reached at its container's own address, as its parent's are: none is published.</param>
    public static List<PortMapping> Ports(IEnumerable<PortMapping> parentPorts, IReadOnlyCollection<PortMapping> current, int? detectedPort, bool onServer = false)
    {
        var parentList = parentPorts.OrderBy(p => p.Id).ToList();
        var parentWeb = PortRules.WebOf(parentList);
        var ownWeb = PortRules.WebOf(current);
        var list = new List<PortMapping>();
        if (parentWeb is not null)
        {
            var port = ownWeb is not null && detectedPort == ownWeb.ContainerPort ? ownWeb.ContainerPort : parentWeb.ContainerPort;
            list.Add(onServer
                ? new PortMapping { ContainerPort = port, Protocol = "tcp", Access = PortAccess.Internal, IsWeb = true }
                : new PortMapping { ContainerPort = port, Protocol = "tcp", Access = PortAccess.Lan, HostPort = ownWeb?.HostPort, IsWeb = true });
        }
        foreach (var p in parentList.Where(p => p != parentWeb))
        {
            var protocol = PortRules.ProtocolOf(p.Protocol);
            if (list.Any(x => x.ContainerPort == p.ContainerPort && PortRules.ProtocolOf(x.Protocol) == protocol)) continue;
            list.Add(new PortMapping { ContainerPort = p.ContainerPort, Protocol = protocol, Access = PortAccess.Internal });
        }
        return list;
    }

    /// <summary>The parent's named volumes (the preview's own once named after its slug); never a host folder.</summary>
    public static List<VolumeMount> Volumes(IEnumerable<VolumeMount> parentVolumes) =>
        parentVolumes.Where(v => !VolumeNames.IsBind(v.Source)).OrderBy(v => v.Id)
            .Select(v => new VolumeMount { Source = v.Source, Target = v.Target, ReadOnly = v.ReadOnly }).ToList();

    /// <summary>
    /// Brings a preview's volumes in step with its parent's, in place: each of the parent's named volumes at a path the
    /// preview has no volume at is added, and the preview's volume at a path the parent has one at follows its read-only.
    /// No named volume the preview has goes, even when the parent's has gone, moved or been renamed, or its image no longer
    /// declares it: its container may still mount it (a deploy that fails leaves the old one running), and only its row
    /// keeps another app from taking its name (VolumeOwners) and has it deleted with the preview. A host folder never stays.
    /// </summary>
    public static void SyncVolumes(List<VolumeMount> volumes, IEnumerable<VolumeMount> parentVolumes)
    {
        volumes.RemoveAll(v => VolumeNames.IsBind(v.Source));
        foreach (var copy in Volumes(parentVolumes))
        {
            // Docker mounts one thing at a path: the preview's own that's there already stays, as the parent mounts that path.
            if (volumes.FirstOrDefault(v => SamePath(v.Target, copy.Target)) is not { } there) volumes.Add(copy);
            else if (there.ReadOnly != copy.ReadOnly) there.ReadOnly = copy.ReadOnly;
        }
    }

    /// <summary>The preview's volumes as <see cref="SyncVolumes"/> would leave them; the ones given aren't touched.</summary>
    public static List<VolumeMount> VolumesAfterSync(IEnumerable<VolumeMount> volumes, IEnumerable<VolumeMount> parentVolumes)
    {
        var list = volumes.OrderBy(v => v.Id).Select(v => new VolumeMount { Source = v.Source, Target = v.Target, ReadOnly = v.ReadOnly }).ToList();
        SyncVolumes(list, parentVolumes);
        return list;
    }

    // "/data/" and "/data" are one place in the container.
    private static bool SamePath(string a, string b) => a.Trim().TrimEnd('/') == b.Trim().TrimEnd('/');

    /// <summary>
    /// The parent's tmpfs mounts at a path the preview keeps a volume of its own at (the parent swapped its volume there for
    /// a tmpfs, say). Docker mounts one thing at a path and refuses a container with both, so the preview's volume stays and
    /// the tmpfs isn't copied: the volume's row is what keeps its name the preview's (<see cref="SyncVolumes"/>).
    /// </summary>
    public static List<(GitTmpfs Tmpfs, VolumeMount Volume)> TmpfsUnderVolumes(GitExtras? parent, IEnumerable<VolumeMount> volumes)
    {
        var list = volumes.ToList();
        return (parent?.Tmpfs ?? []).Select(t => (Tmpfs: t, Volume: list.FirstOrDefault(v => SamePath(v.Target, t.Target))))
            .Where(x => x.Volume is not null).Select(x => (x.Tmpfs, x.Volume!)).ToList();
    }

    private static GitExtras? WithoutTmpfsUnder(GitExtras? extras, IEnumerable<VolumeMount> volumes)
    {
        var under = TmpfsUnderVolumes(extras, volumes).Select(x => x.Tmpfs).ToList();
        return under.Count == 0 ? extras : extras! with { Tmpfs = extras.Tmpfs!.Where(t => !under.Contains(t)).ToList() };
    }

    /// <summary>The parent's host folders, which a preview leaves out.</summary>
    public static List<VolumeMount> LeftOut(IEnumerable<VolumeMount> parentVolumes) => parentVolumes.Where(v => VolumeNames.IsBind(v.Source)).OrderBy(v => v.Id).ToList();

    /// <summary>
    /// The parent's settings beyond the classic ones as a preview or an environment gets them: never its host devices, nor
    /// privileged mode, which gives a container every device of the host; and its extra permissions (capabilities beyond
    /// Docker's own, security options but no-new-privileges, sysctls and GPUs) only when an Owner or Admin gave them to its
    /// previews and environments (<paramref name="hostAccess"/>, <see cref="AppDefinition.PreviewHostAccess"/>), never to a
    /// pull request from a fork. Docker's own capabilities stay (an app that drops ALL adds back what it needs), and so does
    /// the rest (dropped capabilities, no-new-privileges, a read-only root, limits and the like).
    /// </summary>
    public static GitExtras? Extras(GitExtras? parent, bool fromFork, bool hostAccess) => parent is null ? null
        : hostAccess && !fromFork ? parent with { Devices = null, Privileged = null }
        : parent with
        {
            Devices = null,
            Privileged = null,
            CapAdd = NoneIfEmpty(parent.CapAdd?.Where(c => !Security.HostReach.BeyondDefault(c)).ToList()),
            Gpus = null,
            SecurityOpt = NoneIfEmpty(parent.SecurityOpt?.Where(NoNewPrivileges).ToList()),
            Sysctls = null,
        };

    private static IReadOnlyList<string>? NoneIfEmpty(List<string>? list) => list is { Count: > 0 } ? list : null;

    /// <summary>
    /// The parent's extra permissions, which its previews and environments get only when an Owner or Admin gives them, a
    /// phrase each ("added capabilities (NET_ADMIN)", "sysctls (net.core.somaxconn)"); empty when it has none.
    /// </summary>
    public static List<string> ExtraPermissions(GitExtras? parent)
    {
        var parts = new List<string>();
        if (parent is null) return parts;
        if (parent.CapAdd?.Where(Security.HostReach.BeyondDefault).ToList() is { Count: > 0 } caps) parts.Add($"added capabilities ({string.Join(", ", caps)})");
        if (parent.SecurityOpt?.Where(o => !NoNewPrivileges(o)).ToList() is { Count: > 0 } options) parts.Add($"security options ({string.Join(", ", options)})");
        if (parent.Sysctls is { Count: > 0 } sysctls) parts.Add($"sysctls ({string.Join(", ", sysctls.Keys)})");
        if (!string.IsNullOrWhiteSpace(parent.Gpus)) parts.Add($"GPUs ({parent.Gpus.Trim()})");
        return parts;
    }

    /// <summary>Phrases as one: "a", "a and b", "a, b and c" (or "or").</summary>
    public static string Said(IReadOnlyList<string> parts, string last = "and") =>
        parts.Count <= 1 ? string.Join("", parts) : string.Join(", ", parts.Take(parts.Count - 1)) + $" {last} " + parts[^1];

    /// <summary>What <see cref="Extras"/> leaves out of the parent's settings, as the preview's deploy log says it; empty when nothing.</summary>
    public static List<string> ExtrasLeftOut(GitExtras? parent, bool fromFork, bool hostAccess)
    {
        var lines = new List<string>();
        if (parent is null) return lines;
        if (parent.Devices is { Count: > 0 } devices)
            lines.Add($"Not given the host's {(devices.Count == 1 ? "device" : "devices")}, because a preview never takes production's: {string.Join(", ", devices.Select(d => d.HostPath))}.");
        if (parent.Privileged == true)
            lines.Add("Runs without privileged mode, because it would give the preview every device of the host, and a preview never takes production's.");
        if (hostAccess && !fromFork) return lines;
        if (ExtraPermissions(parent) is { Count: > 0 } parts)
            lines.Add($"Runs without {Said(parts, "or")}, " + (fromFork
                ? "because the pull request comes from a fork and its code mustn't reach the host."
                : "because previews and environments get them only when an Owner or Admin turns on Previews and environments get extra permissions in the app's Previews settings."));
        return lines;
    }

    /// <summary>
    /// Whether a preview's deploy leaves the app's secrets out: a pull request from a fork, while the app doesn't give forks'
    /// previews its secrets (<see cref="AppDefinition.PreviewForkSecrets"/>). Its own secret values, the shared ones and the
    /// repo's secret ones are left out then, by name.
    /// </summary>
    public static bool WithoutSecrets(AppDefinition? parent, PreviewInfo? preview) => preview is { FromFork: true } && parent is { PreviewForkSecrets: false };

    /// <summary>What a fork's preview's deploy log says of the secrets it wasn't given; null when none was left out.</summary>
    public static string? SecretsLeftOut(IReadOnlyCollection<string> names) => names.Count == 0 ? null
        : $"Not given {(names.Count == 1 ? "this secret" : "these secrets")}, because the pull request comes from a fork: {string.Join(", ", names)}. "
          + $"To give {(names.Count == 1 ? "it" : "them")}, turn on Forks' previews get secrets in the app's Previews settings.";

    // no-new-privileges, as Docker takes it (alone, or :true / =true): it only takes rights away, so a fork keeps it.
    private static bool NoNewPrivileges(string option) =>
        option.Trim().ToLowerInvariant() is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true";

    /// <summary>The parent's networks, without the names it answers to there, and without the one it has its own address on.</summary>
    public static List<AppNetwork> Networks(IEnumerable<AppNetwork> parentNetworks) =>
        parentNetworks.Where(n => string.IsNullOrWhiteSpace(n.IPv4Address)).OrderBy(n => n.Id)
            .DistinctBy(n => n.Network, StringComparer.Ordinal)
            .Select(n => new AppNetwork { Network = n.Network }).ToList();

    private static string PortsKey(IEnumerable<PortMapping> ports) =>
        string.Join('|', ports.Select(p => $"{p.ContainerPort}/{PortRules.ProtocolOf(p.Protocol)}:{p.Access}:{p.HostPort}:{p.HostIp}:{p.IsWeb}"));
}
