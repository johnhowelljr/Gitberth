using Gitberth.Engines;

namespace Gitberth.Data;

/// <summary>
/// An engine added in Settings › Engines, besides the home engine (which has no row): for now a Proxmox server, whose LXC
/// containers Gitberth shows as apps. Its token's secret is encrypted with SecretProtector and never shown again, and the
/// server's certificate is trusted by its fingerprint alone, pinned when the server was added. Its kind is stored as a
/// string: members are only ever appended.
/// </summary>
public class EngineDefinition
{
    /// <summary>Its ID, as the registry knows it: pve-1, pve-2 and so on, never "home".</summary>
    public string Id { get; set; } = "";

    public EngineKind Kind { get; set; } = EngineKind.ProxmoxLxc;

    /// <summary>Its name, as the screens show it.</summary>
    public string Name { get; set; } = "";

    /// <summary>Where its API answers: host:port, such as proxmox.lan:8006.</summary>
    public string Address { get; set; } = "";

    /// <summary>The API token's ID: user@realm!name.</summary>
    public string TokenId { get; set; } = "";

    /// <summary>The API token's secret, encrypted with SecretProtector.</summary>
    public string ProtectedTokenSecret { get; set; } = "";

    /// <summary>The SHA-256 fingerprint of the server's certificate (AB:CD:…, upper case): the one certificate trusted there.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>The node Gitberth's own containers go on, by Proxmox's name for it.</summary>
    public string Node { get; set; } = "";

    /// <summary>The storage the images Gitberth ships go to, as container templates.</summary>
    public string TemplateStorage { get; set; } = "";

    /// <summary>The storage the containers' disks go on.</summary>
    public string DiskStorage { get; set; } = "";

    /// <summary>The bridge the containers' network cards join.</summary>
    public string Bridge { get; set; } = "";

    /// <summary>The first container number (VMID) Gitberth's own containers take.</summary>
    public int VmidFrom { get; set; } = 9000;

    /// <summary>The last container number (VMID) Gitberth's own containers take.</summary>
    public int VmidTo { get; set; } = 9099;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
