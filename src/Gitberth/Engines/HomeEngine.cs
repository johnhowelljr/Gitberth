using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Network;

namespace Gitberth.Engines;

/// <summary>
/// The engine Gitberth itself runs and builds on: the Docker its socket reaches, or Podman, which answers there as Docker
/// does, through the clients Gitberth has always used. Which of the two it is comes from GET /version's answer, the one
/// DockerApi asks for its API version: read when first asked, and kept once read. What works only on this host (builds,
/// Gitberth's own container, its helpers, the edge, Compose, save and restore) takes this engine by name.
/// </summary>
/// <param name="backup">Save and restore's calls on it; its API's when not given (a stand-in in tests).</param>
public sealed class HomeEngine(IDockerApi api, IDockerCli cli, IContainerEngine recreate, IBackupEngine? backup = null) : IEngine
{
    /// <summary>The home engine's ID.</summary>
    public const string HomeId = "home";

    // The component Podman's answer to GET /version names its engine by.
    private const string PodmanComponent = "Podman Engine";

    // What Docker can do: everything but snapshots and an address of each container's own on the LAN.
    private const EngineCan DockerCan = EngineCan.PublishHostPorts | EngineCan.NetworkNames | EngineCan.Compose | EngineCan.BuildKit
        | EngineCan.Builds | EngineCan.LiveUpdate | EngineCan.ExecAndFiles | EngineCan.Logs | EngineCan.EventStream | EngineCan.HealthChecks
        | EngineCan.SharedVolumes | EngineCan.HostHelpers | EngineCan.OwnBuildKit | EngineCan.EmbeddedDns | EngineCan.Creates
        | EngineCan.ListsMovedTags | EngineCan.ArchiveKeepsOwners;

    // What Podman can do: what Docker can, but it has no BuildKit of its own (it answers buildx's /grpc with 404), so buildx
    // builds in a BuildKit container of its own there; its networks' names are answered at their gateways (aardvark-dns);
    // its list keeps the name a container was made from after the tag moves on to another image; and its archive calls give
    // every file the container's own user, and write beside the mounts of a container that isn't running.
    private const EngineCan PodmanCan = DockerCan & ~(EngineCan.OwnBuildKit | EngineCan.EmbeddedDns | EngineCan.ListsMovedTags
        | EngineCan.ArchiveKeepsOwners);

    /// <summary>
    /// Podman's own process limit, which it gives every container that asks for none (containers.conf's pids_limit), and its
    /// inspect says as if it were set: not an app's own.
    /// </summary>
    public const long PodmanPidsLimit = 2048;

    /// <summary>Podman's own shared memory size (containers.conf's shm_size "65536k", which it reads as thousands of bytes), as <see cref="PodmanPidsLimit"/>.</summary>
    public const long PodmanShmSize = 65_536_000;

    /// <summary>
    /// Whether a ulimit is one rootful Podman gives every container that asks for none of its own (open files and processes,
    /// RLIMIT_NOFILE and RLIMIT_NPROC at 1048576, soft and hard), as <see cref="PodmanPidsLimit"/>.
    /// </summary>
    public static bool IsPodmansOwnUlimit(string name, long soft, long hard) =>
        name is "RLIMIT_NOFILE" or "RLIMIT_NPROC" && soft == 1_048_576 && hard == 1_048_576;

    private readonly Lock _gate = new();

    // The read that answered (kept), or the one under way; one that couldn't read it (null) is read again when next asked.
    private Task<EngineKind?>? _read;

    public string Id => HomeId;

    public string Name => "This host";

    /// <summary>Docker or Podman, from GET /version; Docker until that's read, and while it can't be.</summary>
    public EngineKind Kind
    {
        get
        {
            var read = Read();
            return read.IsCompletedSuccessfully && read.Result is { } kind ? kind : EngineKind.Docker;
        }
    }

    public EngineCan Can => CanOf(Kind);

    public IDockerApi Api => api;

    public IDockerCli Cli => cli;

    public IContainerEngine Recreate => recreate;

    /// <summary>What save and restore ask of it: Docker's API, through its archive, volume and image calls.</summary>
    public IBackupEngine Backup => backup ?? api as IBackupEngine
        ?? throw new InvalidOperationException("This host's engine has no calls for save and restore.");

    public ContainerSnapshot Containers => api.Containers;

    /// <summary>None: it's the engine Gitberth itself runs on.</summary>
    public string? Address => null;

    /// <summary>None: Docker and Podman have no page of their own for a container.</summary>
    public string? ConsoleUrl(IReadOnlyDictionary<string, string> labels) => null;

    /// <summary>None: a container's inspect says it all.</summary>
    public IReadOnlyList<EngineFact> Facts(JsonObject inspect) => [];

    /// <summary><see cref="Kind"/> once GET /version's answer is read; Docker when it can't be. Only a cancelled wait throws.</summary>
    public async Task<EngineKind> ReadKindAsync(CancellationToken ct = default) => await Read().WaitAsync(ct) ?? EngineKind.Docker;

    public async Task<EngineCan> ReadCanAsync(CancellationToken ct = default) => CanOf(await ReadKindAsync(ct));

    private Task<EngineKind?> Read()
    {
        lock (_gate)
        {
            if (_read is { } read && (!read.IsCompleted || read.Result is not null)) return read;
            return _read = ReadAsync();
        }
    }

    private async Task<EngineKind?> ReadAsync()
    {
        try
        {
            return KindOf(await api.VersionAnswerAsync());
        }
        catch (Exception)
        {
            // Whatever kept it from being read (the engine down, an answer that isn't readable), it's taken for Docker for now.
            return null;
        }
    }

    /// <summary>Which engine an answer to GET /version is from: Podman when one of its Components is named "Podman Engine", else Docker.</summary>
    public static EngineKind KindOf(string versionJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(versionJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Components", out var components)
                && components.ValueKind == JsonValueKind.Array)
                foreach (var component in components.EnumerateArray())
                    if (component.ValueKind == JsonValueKind.Object && component.TryGetProperty("Name", out var name)
                        && name.ValueKind == JsonValueKind.String && name.GetString() == PodmanComponent)
                        return EngineKind.Podman;
        }
        catch (JsonException)
        {
        }
        return EngineKind.Docker;
    }

    /// <summary>What a home engine of that kind can do.</summary>
    public static EngineCan CanOf(EngineKind kind) => kind switch
    {
        EngineKind.Docker => DockerCan,
        EngineKind.Podman => PodmanCan,
        // A Proxmox server is never the home engine: what it can do is its own engine's to say.
        _ => EngineCan.None,
    };
}
