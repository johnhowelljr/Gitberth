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

    // ---- The docker commands Gitberth runs outside the engines, each by what it does. Each is the docker CLI's command,
    // run through RunAsync: Docker's and Podman's faces take it as it is, and a face that isn't the CLI's (a Proxmox
    // server's) answers through RunAsync what it can, and says what it can't. Nothing outside the engines runs RunAsync.

    /// <summary>docker logs [-f] [--timestamps] [--since S] [--tail N]: each line to the options' OnLine as it comes.</summary>
    Task<ProcessResult> LogsAsync(string container, LogsQuery query, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        RunAsync(LogsQuery.Args(container, query), processOptions, ct);

    /// <summary>docker container inspect [--format F]: the containers' JSON, or what the format prints for each.</summary>
    Task<ProcessResult> ContainerInspectAsync(IEnumerable<string> containers, string? format = null, ProcessOptions? processOptions = null,
        CancellationToken ct = default) =>
        RunAsync(["container", "inspect", .. format is null ? Array.Empty<string>() : ["--format", format], .. containers], processOptions, ct);

    /// <summary>docker exec: the command in the running container, its output to the options' OnLine as it comes.</summary>
    Task<ProcessResult> ExecLinesAsync(string container, IReadOnlyList<string> command, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        RunAsync(["exec", container, .. command], processOptions, ct);

    /// <summary>docker events: how a container ended in the last hour (its die and oom events, one JSON object a line, the oldest first).</summary>
    Task<ProcessResult> EndingsAsync(string containerId, CancellationToken ct = default) =>
        RunAsync(["events", "--since", "1h", "--until", "0s", "--filter", $"container={containerId}", "--filter", "event=die", "--filter", "event=oom", "--format", "{{json .}}"], null, ct);

    /// <summary>docker diff: what changed in the container's own files since it was made, a line each (A /data/app.db); its mounts aren't in it.</summary>
    Task<ProcessResult> DiffAsync(string container, CancellationToken ct = default) => RunAsync(["diff", container], null, ct);

    /// <summary>docker rm -f -v: the containers go, with their anonymous volumes (a helper's).</summary>
    Task<ProcessResult> RemoveWithVolumesAsync(IReadOnlyList<string> containers, CancellationToken ct = default) =>
        RunAsync(["rm", "-f", "-v", .. containers], null, ct);

    /// <summary>docker ps -aq with the filters: the IDs of the containers, of any state, they let through.</summary>
    Task<ProcessResult> ContainerIdsAsync(IReadOnlyList<string> filters, CancellationToken ct = default) =>
        RunAsync(["ps", "-aq", .. filters.SelectMany(f => new[] { "--filter", f })], null, ct);

    /// <summary>docker port: where the container publishes <paramref name="port"/> (80/tcp) on the host.</summary>
    Task<ProcessResult> PortAsync(string container, string port, CancellationToken ct = default) => RunAsync(["port", container, port], null, ct);

    /// <summary>docker pull [--platform P], its progress to the options' OnLine.</summary>
    Task<ProcessResult> PullAsync(string image, string? platform = null, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        RunAsync(["pull", .. platform is null ? Array.Empty<string>() : ["--platform", platform], image], processOptions, ct);

    /// <summary>docker tag: another name for an image.</summary>
    Task<ProcessResult> TagAsync(string image, string name, CancellationToken ct = default) => RunAsync(["tag", image, name], null, ct);

    /// <summary>docker image inspect: the image's JSON.</summary>
    Task<ProcessResult> ImageInspectAsync(string image, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        RunAsync(["image", "inspect", image], processOptions, ct);

    /// <summary>docker save [--platform P] -o: the image into a file, as docker save writes it.</summary>
    Task<ProcessResult> SaveImageAsync(string image, string file, string? platform = null, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        RunAsync(["save", .. platform is null ? Array.Empty<string>() : ["--platform", platform], "-o", file, image], processOptions, ct);

    /// <summary>docker network inspect [--format F].</summary>
    Task<ProcessResult> NetworkInspectAsync(string network, string? format = null, CancellationToken ct = default) =>
        RunAsync(["network", "inspect", .. format is null ? Array.Empty<string>() : ["--format", format], network], null, ct);

    /// <summary>docker network connect [--alias A] [--gw-priority -1]: the container joins the network.</summary>
    /// <param name="lowPriority">Joined at gateway priority -1 (API 1.48, Docker 28), so it never becomes the container's gateway.</param>
    Task<ProcessResult> NetworkConnectAsync(string network, string container, string? alias = null, bool lowPriority = false, CancellationToken ct = default) =>
        RunAsync(["network", "connect", .. alias is null ? Array.Empty<string>() : ["--alias", alias], .. lowPriority ? ["--gw-priority", "-1"] : Array.Empty<string>(),
            network, container], null, ct);

    /// <summary>docker network disconnect, not forced.</summary>
    Task<ProcessResult> NetworkDisconnectAsync(string network, string container, CancellationToken ct = default) =>
        RunAsync(["network", "disconnect", network, container], null, ct);

    // ---- Three families of docker commands whose arguments are their features' own: a container made and started from
    // docker run's arguments (an engine that makes containers: EngineCan.Creates), a build or buildx's own commands (one
    // that builds: EngineCan.Builds, EngineCan.BuildKit; see Engines.EngineBuilds) and a Compose project's commands (one
    // that runs Compose: EngineCan.Compose). Each takes its command line as its feature wrote it, verb first.

    /// <summary>docker run …: <paramref name="run"/> starts with run.</summary>
    Task<ProcessResult> RunContainerAsync(IReadOnlyList<string> run, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        run is ["run", ..] ? RunAsync(run, processOptions, ct) : throw new ArgumentException($"Not a docker run: docker {string.Join(' ', run.Take(1))}.", nameof(run));

    /// <summary>docker build … or docker buildx …: <paramref name="build"/> starts with build or buildx.</summary>
    Task<ProcessResult> BuildAsync(IReadOnlyList<string> build, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        build is ["build" or "buildx", ..] ? RunAsync(build, processOptions, ct)
        : throw new ArgumentException($"Not a docker build: docker {string.Join(' ', build.Take(1))}.", nameof(build));

    /// <summary>docker compose …: <paramref name="compose"/> starts with compose.</summary>
    Task<ProcessResult> ComposeAsync(IReadOnlyList<string> compose, ProcessOptions? processOptions = null, CancellationToken ct = default) =>
        compose is ["compose", ..] ? RunAsync(compose, processOptions, ct)
        : throw new ArgumentException($"Not a docker compose: docker {string.Join(' ', compose.Take(1))}.", nameof(compose));
}

/// <summary>What docker logs is asked for (<see cref="IDockerCli.LogsAsync"/>).</summary>
/// <param name="Tail">Its last lines (--tail); every line when null.</param>
/// <param name="Since">From when (--since): a time, or a duration back from now (10m); from its start when null.</param>
/// <param name="Timestamps">Each line with Docker's time stamp first (--timestamps).</param>
/// <param name="Follow">Then the rest as it's written, until the container stops (-f).</param>
/// <param name="Until">Up to when (--until): a time, or a duration back from now; until now when null.</param>
public sealed record LogsQuery(int? Tail = null, string? Since = null, bool Timestamps = false, bool Follow = false, string? Until = null)
{
    /// <summary>docker logs' arguments for the query: logs [-f] [--timestamps] [--since S] [--until U] [--tail N] container.</summary>
    public static List<string> Args(string container, LogsQuery query)
    {
        var args = new List<string> { "logs" };
        if (query.Follow) args.Add("-f");
        if (query.Timestamps) args.Add("--timestamps");
        if (query.Since is { } since) args.AddRange(["--since", since]);
        if (query.Until is { } until) args.AddRange(["--until", until]);
        if (query.Tail is { } tail) args.AddRange(["--tail", tail.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        args.Add(container);
        return args;
    }
}
