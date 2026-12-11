namespace Gitberth.Docker;

/// <summary>
/// An engine's command face, shaped like the docker CLI (<see cref="DockerCli"/>'s commands): containers, images,
/// networks and volumes by name, exec, logs and the engine's versions, each with the command's exit code and output.
/// Every engine has one.
/// </summary>
public interface IDockerCli
{
    /// <summary>Gitberth's shared network, which apps reach each other on by name.</summary>
    string Network { get; }

    /// <summary>Log rotation flags for new containers: only the json-file driver needs them.</summary>
    Task<IReadOnlyList<string>> GetLogOptionsAsync(CancellationToken ct = default);

    /// <summary>A docker command, counted, and registered first as Gitberth's own change when it makes one.</summary>
    Task<ProcessResult> RunAsync(IEnumerable<string> args, ProcessOptions? processOptions = null, CancellationToken ct = default);

    /// <summary>docker exec in a running container: <paramref name="stdin"/> piped in, the environment's values never on its command line.</summary>
    Task<ProcessResult> ExecAsync(string container, IReadOnlyList<string> command, string? stdin = null,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default, int maxCapture = 1024 * 1024);

    /// <summary>Events Gitberth is about to cause on things its next command doesn't name: its own until the lease is disposed.</summary>
    IDisposable Expect(string type, IReadOnlyCollection<string> actions, params string[] subjects);

    /// <summary>The engine's and CLI's versions as asked no more than <paramref name="maxAge"/> ago, shared by every page.</summary>
    Task<DockerInfo> GetInfoAsync(TimeSpan maxAge, CancellationToken ct = default);

    /// <summary>The engine's and CLI's versions (docker version).</summary>
    Task<DockerInfo> GetInfoAsync(CancellationToken ct = default);

    /// <summary>Gitberth's shared network, made when it isn't there.</summary>
    Task EnsureNetworkAsync(CancellationToken ct = default);

    /// <summary>Attaches a container (normally Gitberth itself) to the shared network; null once it's on it, else why not.</summary>
    Task<string?> ConnectToNetworkAsync(string container, CancellationToken ct = default);

    /// <summary>The Engine API version the daemon speaks, read once; null while it can't be read.</summary>
    Task<Version?> ServerApiVersionAsync(CancellationToken ct = default);

    /// <summary>The running containers on Gitberth's network, by name and alias, with their addresses.</summary>
    Task<List<(string Host, string Ip)>> NetworkHostsAsync(CancellationToken ct = default);

    /// <summary>Every container (Gitberth's only, with <paramref name="managedOnly"/>) as docker ps lists them, or why it couldn't.</summary>
    Task<(List<ContainerSummary> Containers, string? Error)> ListContainersAsync(bool managedOnly, CancellationToken ct = default);

    /// <summary>The named containers in full, in one call; ones that don't exist are left out.</summary>
    Task<List<ContainerDetails>> InspectContainersAsync(IReadOnlyCollection<string> names, CancellationToken ct = default);

    /// <summary>A container's state; null when it doesn't exist or can't be read.</summary>
    Task<ContainerState?> InspectStateAsync(string name, CancellationToken ct = default);

    /// <summary>When a running container last started, in UTC; null when it isn't running or doesn't exist.</summary>
    Task<DateTime?> StartedAtAsync(string name, CancellationToken ct = default);

    /// <summary>Whether there's a container of that name or ID.</summary>
    Task<bool> ContainerExistsAsync(string name, CancellationToken ct = default);

    /// <summary>Whether the image is here.</summary>
    Task<bool> ImageExistsAsync(string image, CancellationToken ct = default);

    /// <summary>A label on an image, or null when it's missing (or the image is).</summary>
    Task<string?> ImageLabelAsync(string image, string label, CancellationToken ct = default);

    /// <summary>docker update --restart: the container's restart policy.</summary>
    Task<ProcessResult> UpdateRestartPolicyAsync(string name, string policy, CancellationToken ct = default);

    /// <summary>Gives a container on Gitberth's network an alias there; null once it has it, else why not.</summary>
    Task<string?> AddNetworkAliasAsync(string container, string alias, CancellationToken ct = default);

    /// <summary>All of an image's labels; empty when it has none or the image is gone.</summary>
    Task<IReadOnlyDictionary<string, string>> ImageLabelsAsync(string image, CancellationToken ct = default);

    /// <summary>The paths an image declares as VOLUMEs; empty when it declares none or the image can't be read.</summary>
    Task<IReadOnlyList<string>> ImageVolumesAsync(string image, CancellationToken ct = default);

    /// <summary>docker start.</summary>
    Task<ProcessResult> StartAsync(string name, CancellationToken ct = default);

    /// <summary>docker stop, with a kill once <paramref name="timeoutSeconds"/> have passed.</summary>
    Task<ProcessResult> StopAsync(string name, int timeoutSeconds = 20, CancellationToken ct = default);

    /// <summary>docker restart, with a kill 20 s into the stop.</summary>
    Task<ProcessResult> RestartAsync(string name, CancellationToken ct = default);

    /// <summary>docker stop for a container Gitberth didn't deploy, which waits as long as the container asks.</summary>
    Task<ProcessResult> StopStandaloneAsync(string name, Func<string, bool> isDatabase, CancellationToken ct = default);

    /// <summary>docker restart for a container Gitberth didn't deploy, with the stop <see cref="StopStandaloneAsync"/> gives it.</summary>
    Task<ProcessResult> RestartStandaloneAsync(string name, Func<string, bool> isDatabase, CancellationToken ct = default);

    /// <summary>A container's own stop timeout and the image it was created from; (null, "") when it can't be read.</summary>
    Task<(int? StopTimeout, string Image)> StopSettingsAsync(string name, CancellationToken ct = default);

    /// <summary>docker rm -f: the container goes, its volumes stay.</summary>
    Task<ProcessResult> RemoveAsync(string name, CancellationToken ct = default);

    /// <summary>docker rename.</summary>
    Task<ProcessResult> RenameAsync(string from, string to, CancellationToken ct = default);

    /// <summary>docker logs --tail: a container's last <paramref name="lines"/> lines.</summary>
    Task<ProcessResult> LogsTailAsync(string name, int lines, CancellationToken ct = default);

    /// <summary>The tags (repository:tag) of a repository's images; untagged ones left out.</summary>
    Task<List<string>> ListImageTagsAsync(string repository, CancellationToken ct = default);

    /// <summary>The tags whose repository starts with <paramref name="prefix"/>, whatever their labels; untagged ones left out.</summary>
    Task<List<string>> ListImageTagsUnderAsync(string prefix, CancellationToken ct = default);

    /// <summary>The ID of the image a reference names; null when there's none here.</summary>
    Task<string?> ImageIdAsync(string reference, CancellationToken ct = default);

    /// <summary>The names of the containers, of any state, made from an image (by its ID) or from one built on it.</summary>
    Task<List<string>> ContainersOfImageAsync(string imageId, CancellationToken ct = default);

    /// <summary>docker image rm, never forced.</summary>
    Task<ProcessResult> RemoveImageAsync(string image, CancellationToken ct = default);

    /// <summary>docker image prune of an app's dangling images (its gitberth.app label).</summary>
    Task<ProcessResult> PruneDanglingImagesAsync(string slug, CancellationToken ct = default);

    /// <summary>docker volume rm.</summary>
    Task<ProcessResult> RemoveVolumeAsync(string name, CancellationToken ct = default);

    /// <summary>The names of the volumes the engine has; null when it can't be asked.</summary>
    Task<IReadOnlySet<string>?> VolumeNamesAsync(CancellationToken ct = default);

    /// <summary>A small text file from inside a container, copied out as a tar stream; null when it can't be read.</summary>
    Task<string?> ReadContainerFileAsync(string container, string path, CancellationToken ct = default);
}
