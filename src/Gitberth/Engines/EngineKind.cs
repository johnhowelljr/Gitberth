namespace Gitberth.Engines;

/// <summary>Which kind of engine runs an app's containers.</summary>
public enum EngineKind
{
    /// <summary>Docker, over its socket: the engine Gitberth has always used.</summary>
    Docker,

    /// <summary>Podman, which serves Docker's API on its own socket.</summary>
    Podman,

    /// <summary>A Proxmox server's LXC containers, through Proxmox's API.</summary>
    ProxmoxLxc,
}
