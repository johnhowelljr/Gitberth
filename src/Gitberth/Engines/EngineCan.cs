namespace Gitberth.Engines;

/// <summary>
/// What an engine can do (<see cref="IEngine.Can"/>): Gitberth asks this, never which engine it is, and the screens hide or
/// explain what an engine can't do.
/// </summary>
[Flags]
public enum EngineCan
{
    /// <summary>None of these.</summary>
    None = 0,

    /// <summary>Publishes a container's ports on the host's own addresses.</summary>
    PublishHostPorts = 1 << 0,

    /// <summary>Containers on a network reach each other by name and alias.</summary>
    NetworkNames = 1 << 1,

    /// <summary>Runs Compose apps (docker compose up, down and ps).</summary>
    Compose = 1 << 2,

    /// <summary>Builds with BuildKit (buildx and Railpack's builds).</summary>
    BuildKit = 1 << 3,

    /// <summary>Builds an image from a Dockerfile.</summary>
    Builds = 1 << 4,

    /// <summary>Changes a running container's CPUs, memory and restart policy without a restart.</summary>
    LiveUpdate = 1 << 5,

    /// <summary>Takes a snapshot of a container before a deploy, to go back to.</summary>
    Snapshots = 1 << 6,

    /// <summary>Gives each container an address of its own on the LAN.</summary>
    OwnLanAddress = 1 << 7,

    /// <summary>Runs commands and a terminal in a container, and copies files in and out of it.</summary>
    ExecAndFiles = 1 << 8,

    /// <summary>Gives a container's output: its last lines, and the rest as it writes it.</summary>
    Logs = 1 << 9,

    /// <summary>Tells each container's events (started, died, removed, renamed…) as they happen.</summary>
    EventStream = 1 << 10,

    /// <summary>Runs a container's health check and says whether it's healthy.</summary>
    HealthChecks = 1 << 11,

    /// <summary>Keeps named volumes that outlast a container, and that several containers can mount at once.</summary>
    SharedVolumes = 1 << 12,

    /// <summary>Runs Gitberth's helper containers beside the apps (the probes, the stats helper, the files' helper).</summary>
    HostHelpers = 1 << 13,

    /// <summary>
    /// Has BuildKit of its own (buildx's docker driver): what a build makes is one of the engine's images at once, a build can
    /// start FROM one of them, and it can use the host's network. Without it (Podman), buildx builds in a BuildKit container it
    /// makes on the engine, whose result is loaded into the engine (see <see cref="EngineBuilds"/>).
    /// </summary>
    OwnBuildKit = 1 << 14,

    /// <summary>
    /// Answers names on its networks at 127.0.0.11 in each container (Docker's embedded DNS), which BuildKit won't hand on to
    /// a build's RUN steps unless it's told to. Without it (Podman's aardvark-dns, at each network's gateway), a container's
    /// own resolv.conf already says where names are answered.
    /// </summary>
    EmbeddedDns = 1 << 15,

    /// <summary>
    /// Makes containers, and renames, changes and removes them: what deploys and settings changes do. Without it (a Proxmox
    /// server, until Gitberth deploys there) its containers are looked at, started, stopped and restarted, and that's all.
    /// </summary>
    Creates = 1 << 16,

    /// <summary>
    /// Its container list names a container's image by its ID once the tag it was made from names another image (Docker's
    /// does), so the list alone says the tag has moved on. Without it (Podman, whose list keeps the name), the image ID the
    /// tag names now is looked up and compared with the container's.
    /// </summary>
    ListsMovedTags = 1 << 17,

    /// <summary>
    /// Copies a folder through its archive calls as Docker does, for a container that isn't running too: a read names the
    /// folder's entries after it (v/…) and keeps each file's owner, and a write puts what goes through a mount into the
    /// mount's volume. Without it (Podman, whose read gives every file the container's own user, and whose write into a
    /// container that isn't running goes beside its mounts), a volume's or a host folder's files are read and written by
    /// tar in a running helper (see <see cref="Backup.VolumeFiles"/>).
    /// </summary>
    ArchiveKeepsOwners = 1 << 18,
}
