namespace Gitberth.Tests.Patterns;

/// <summary>
/// src/Gitberth/Network/HostScanner.cs: the ID of the container Gitberth runs in, from the folders its hostname, hosts and
/// resolv.conf are mounted from (lines of /proc/self/mountinfo): Docker's, then Podman's.
/// </summary>
public sealed class HostScannerPatterns : IPatternTable
{
    private const string Type = "Gitberth.Network.HostScanner";

    private const string Id = "455b8ea31b6d686dbf8c70b3b35d65f4f0633c59d43a45d446b77b7b041976ce";

    public static IEnumerable<PatternCase> Cases =>
    [
        // Docker's: /var/lib/docker/containers/<id>/, or /containers/<id>/ when /var/lib/docker is a file system of its own.
        PatternCase.For(Type, "ContainerId", "6518cb00")
            .Matches($"996 987 252:11 /var/lib/docker/containers/{Id}/hostname /etc/hostname ro,relatime - ext4 /dev/mapper/pve-vm--101--disk--0 rw", ("1", Id))
            .Matches($"612 590 8:17 /containers/{Id}/hosts /etc/hosts rw,relatime - ext4 /dev/sdb1 rw", ("1", Id))
            .FindsAll($"/containers/{Id}/resolv.conf /containers/{Id[..63]}0/hosts", $"/containers/{Id}/", $"/containers/{Id[..63]}0/")
            // Podman's folders, a layer's, and IDs a digit short or long, in capitals, or at the end of the line.
            .Rejects($"1434 1512 0:123 /run/containers/storage/overlay-containers/{Id}/userdata/hostname /etc/hostname rw - overlay overlay rw")
            .Rejects($"612 590 0:47 / / rw - overlay overlay rw,upperdir=/var/lib/docker/overlay2/{Id}/diff")
            .Rejects($"/containers/{Id[..63]}/hostname")
            .Rejects($"/containers/{Id}0/hostname")
            .Rejects($"/containers/{Id.ToUpperInvariant()}/hostname")
            .Rejects($"/containers/{Id}")
            .Rejects($"/container/{Id}/hostname")
            .Rejects(""),

        // Podman's: <its storage>/<driver>-containers/<id>/userdata/ (overlay, vfs, btrfs…), rootful or rootless.
        PatternCase.For(Type, "PodmanContainerId", "a62fdc5c")
            .Matches($"1434 1512 0:123 /run/containers/storage/overlay-containers/{Id}/userdata/hostname /etc/hostname rw,relatime - overlay overlay rw", ("1", Id))
            .Matches($"624 612 0:22 /containers/storage/overlay-containers/{Id}/userdata/hostname /etc/hostname rw,nosuid,nodev - tmpfs tmpfs rw", ("1", Id))
            .Matches($"700 650 252:1 /var/lib/containers/storage/vfs-containers/{Id}/userdata/hosts /etc/hosts rw,relatime - ext4 /dev/sda1 rw", ("1", Id))
            .Matches($"/home/ada/.local/share/containers/storage/btrfs-containers/{Id}/userdata/resolv.conf /etc/resolv.conf", ("1", Id))
            .Matches($"/zfs2-containers/{Id}/userdata/.containerenv", ("1", Id))
            // A layer's folder, a container's folder without userdata/, Docker's own, and near-misses of each part.
            .Rejects($"612 590 0:47 / / rw - overlay overlay rw,upperdir=/var/lib/containers/storage/overlay/{Id}/diff")
            .Rejects($"/var/lib/containers/storage/overlay-containers/{Id}/ /mnt rw")
            .Rejects($"/var/lib/docker/containers/{Id}/hostname")
            .Rejects($"/-containers/{Id}/userdata/hostname")
            .Rejects($"/Overlay-containers/{Id}/userdata/hostname")
            .Rejects($"/overlay_containers/{Id}/userdata/hostname")
            .Rejects($"/overlay-containers/{Id[..63]}/userdata/hostname")
            .Rejects($"/overlay-containers/{Id}0/userdata/hostname")
            .Rejects($"/overlay-containers/{Id}/userdat/hostname")
            .Rejects($"/overlay-containers/{Id}/userdata")
            .Rejects(""),
    ];
}
