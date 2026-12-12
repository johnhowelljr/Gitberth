using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Health;
using Gitberth.Images;

namespace Gitberth.Docker;

/// <summary>
/// An engine's API face, shaped like Docker's Engine API (<see cref="DockerApi"/>'s calls): containers, images, networks,
/// volumes, exec, files, logs, stats and events, with Docker's JSON in and out and Docker's errors as
/// <see cref="DockerApiException"/>. Every engine has one. It's an <see cref="IImageEngine"/> too: the calls the two share
/// are declared again here, with Docker's defaults.
/// </summary>
public interface IDockerApi : IImageEngine
{
    /// <summary>The engine's address, in DOCKER_HOST form.</summary>
    string Endpoint { get; }

    /// <summary>Every container as last listed, shared by the background loops; kept while the event stream follows.</summary>
    ContainerSnapshot Containers { get; }

    /// <summary>The API version every path uses: the engine's own, up to the newest Gitberth knows; asked once.</summary>
    Task<Version> ApiVersionAsync(CancellationToken ct = default);

    /// <summary>The engine's own version, such as 29.9.2; empty when it didn't say.</summary>
    Task<string> EngineVersionAsync(CancellationToken ct = default);

    /// <summary>GET /version's answer as the engine gave it (its components say which engine it is), from the ask for the API version.</summary>
    Task<string> VersionAnswerAsync(CancellationToken ct = default);

    /// <summary>One call on the negotiated API version (<paramref name="path"/> is everything after it); returns the answer's body.</summary>
    Task<string> SendAsync(HttpMethod method, string path, JsonNode? body = null, TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>The running containers.</summary>
    Task<List<RunningContainer>> ListRunningAsync(CancellationToken ct = default);

    /// <summary>Every container, stopped ones too.</summary>
    Task<List<RunningContainer>> ListAllAsync(CancellationToken ct = default);

    /// <summary>Every container, stopped ones too, with its ports and networks as Docker structures them.</summary>
    new Task<List<NetworkContainer>> ListContainersAsync(CancellationToken ct = default);

    /// <summary>A container as `docker container inspect` gives it, untouched; null when there's no such container.</summary>
    Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct = default);

    /// <summary>An image as `docker image inspect` gives it, untouched; null when there's no such image.</summary>
    new Task<JsonObject?> InspectImageAsync(string idOrName, CancellationToken ct = default);

    /// <summary>Every network on the host.</summary>
    Task<List<NetworkInfo>> ListNetworksAsync(CancellationToken ct = default);

    /// <summary>One network by name or ID; null when there's none.</summary>
    Task<NetworkInfo?> InspectNetworkAsync(string idOrName, CancellationToken ct = default);

    /// <summary>POST networks/create: a network as <paramref name="body"/> describes it. Returns its ID.</summary>
    Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct = default);

    /// <summary>DELETE networks/{id}: the one network, which Docker refuses while a running container is on it.</summary>
    Task RemoveNetworkAsync(string idOrName, CancellationToken ct = default);

    /// <summary>POST networks/{network}/connect: the container joins it with <paramref name="endpoint"/> (aliases, address, gateway priority).</summary>
    Task ConnectNetworkAsync(string network, string container, JsonObject endpoint, CancellationToken ct = default);

    /// <summary>POST networks/{network}/disconnect, not forced: Docker says why it can't.</summary>
    Task DisconnectNetworkAsync(string network, string container, CancellationToken ct = default);

    /// <summary>Containers' events from <paramref name="since"/> on, then as they happen: the ones the Health page marks.</summary>
    IAsyncEnumerable<ContainerEvent> StreamEventsAsync(DateTime since, CancellationToken ct = default);

    /// <summary>Every event <paramref name="filters"/> (Docker's filters JSON) lets through, from <paramref name="since"/> on, as raw lines.</summary>
    IAsyncEnumerable<string> StreamEventLinesAsync(DateTime since, string filters, CancellationToken ct = default);

    /// <summary>One stats reading, without the second sample `docker stats` waits for.</summary>
    Task<StatsReading> GetStatsAsync(string containerId, CancellationToken ct = default);

    /// <summary>The host's name, CPUs, memory and engine version (GET info).</summary>
    Task<DockerHostInfo> GetHostInfoAsync(CancellationToken ct = default);

    /// <summary>POST containers/create?name=: the container is made, not started. Returns its ID.</summary>
    Task<string> CreateContainerAsync(string name, JsonObject body, CancellationToken ct = default);

    /// <summary>POST containers/{id}/update with the restart policy alone.</summary>
    Task UpdateRestartPolicyAsync(string idOrName, JsonObject policy, CancellationToken ct = default);

    /// <summary>POST containers/{id}/update: only what <paramref name="update"/> names changes, live. Returns Docker's {"Warnings":[…]}.</summary>
    Task<JsonObject> UpdateContainerAsync(string idOrName, JsonObject update, CancellationToken ct = default);

    /// <summary>POST containers/{id}/stop?t=: its stop signal, then a kill after <paramref name="timeoutSeconds"/>; one not running counts as stopped.</summary>
    Task StopContainerAsync(string idOrName, int timeoutSeconds, CancellationToken ct = default);

    /// <summary>POST containers/{id}/rename?name=. A name another container has is Docker's 409.</summary>
    Task RenameContainerAsync(string idOrName, string name, CancellationToken ct = default);

    /// <summary>POST containers/{id}/start. One that runs already counts as started.</summary>
    Task StartContainerAsync(string idOrName, CancellationToken ct = default);

    /// <summary>POST containers/{id}/wait?condition=not-running: its exit code, once it isn't running.</summary>
    Task<int> WaitContainerAsync(string idOrName, CancellationToken ct = default);

    /// <summary>GET containers/{id}/logs: the last <paramref name="tail"/> lines of stdout and stderr, as the bytes Docker sent.</summary>
    Task<byte[]> ContainerLogsAsync(string idOrName, int tail, CancellationToken ct = default);

    /// <summary>GET containers/{id}/changes: the files written outside its volumes, as [{"Path","Kind"}].</summary>
    Task<JsonArray> ContainerChangesAsync(string idOrName, CancellationToken ct = default);

    /// <summary>DELETE containers/{id}: the container goes, its volumes always stay; <paramref name="force"/> kills it first.</summary>
    Task RemoveContainerAsync(string idOrName, bool force, CancellationToken ct = default);

    /// <summary>GET images/json: every image on the host, dangling ones too.</summary>
    new Task<JsonArray> ListImagesAsync(CancellationToken ct = default);

    /// <summary>GET distribution/{reference}/json: the registry's descriptor and platforms for the reference, without pulling it.</summary>
    new Task<JsonObject> DistributionAsync(string reference, string? registryAuth = null, CancellationToken ct = default);

    /// <summary>POST images/create: pulls the image, with each line of Docker's progress as it comes.</summary>
    new IAsyncEnumerable<JsonObject> PullAsync(string fromImage, string tagOrDigest, string? platform = null, string? registryAuth = null, CancellationToken ct = default);

    /// <summary>POST auth: whether the registry takes the credentials.</summary>
    new Task<JsonObject> AuthAsync(JsonObject credentials, CancellationToken ct = default);

    /// <summary>DELETE images/{id}, never forced: Docker refuses one a container uses.</summary>
    new Task<JsonArray> RemoveImageAsync(string idOrName, CancellationToken ct = default);

    /// <summary>GET info, as Docker wrote it.</summary>
    new Task<JsonObject> InfoAsync(CancellationToken ct = default);

    /// <summary>GET containers/{id}/logs?follow=1: the container's output from <paramref name="since"/> on, stamped, then as it writes it.</summary>
    Task<HttpResponseMessage> FollowLogsAsync(string id, DateTime since, CancellationToken ct = default);

    /// <summary>POST containers/{id}/attach: what the container writes from then on, as it writes it, until it ends.</summary>
    Task<Stream> AttachAsync(string id, CancellationToken ct = default);

    /// <summary>docker exec -it: a command in the container with a terminal of <paramref name="cols"/> by <paramref name="rows"/>.</summary>
    Task<TerminalExec> OpenTerminalAsync(string container, IReadOnlyList<string> command, string? user, int cols, int rows, CancellationToken ct = default);

    /// <summary>POST exec/{id}/resize: the terminal's new size.</summary>
    Task ResizeTerminalAsync(string execId, int cols, int rows, CancellationToken ct = default);

    /// <summary>The exec's exit code once it has ended; null while it runs (or when Docker can't say).</summary>
    Task<int?> ExecExitCodeAsync(string execId, CancellationToken ct = default);

    /// <summary>GET system/df?type=build-cache: the build cache's size and how many records it holds.</summary>
    Task<BuildCacheUsage> BuildCacheAsync(CancellationToken ct = default);

    /// <summary>GET system/df?type=build-cache, each record as it is.</summary>
    Task<IReadOnlyList<BuildCacheRecord>> BuildCacheRecordsAsync(CancellationToken ct = default);

    /// <summary>POST build/prune?all=true: every record of the build cache goes. Returns the bytes it freed.</summary>
    Task<long> PruneBuildCacheAsync(CancellationToken ct = default);

    /// <summary>POST build/prune: the records no build used for <paramref name="unusedFor"/> go (or, with none, the unused ones). Returns the bytes it freed.</summary>
    Task<long> PruneUnusedBuildCacheAsync(TimeSpan? unusedFor, CancellationToken ct = default);

    /// <summary>GET system/df?type=image: what every image on the host takes; null on an engine older than API 1.42.</summary>
    Task<long?> ImagesSizeAsync(CancellationToken ct = default);

    /// <summary>GET system/df?type=volume: what one volume takes; null when it isn't there or the engine doesn't say.</summary>
    Task<long?> VolumeSizeAsync(string name, CancellationToken ct = default);

    /// <summary>GET volumes: every volume, as Docker lists them.</summary>
    Task<JsonArray> ListVolumesAsync(CancellationToken ct = default);

    /// <summary>GET system/df?type=volume: each volume's size, by name.</summary>
    Task<IReadOnlyDictionary<string, long>> VolumeSizesAsync(CancellationToken ct = default);

    /// <summary>GET networks, as Docker wrote them.</summary>
    Task<JsonArray> ListNetworksJsonAsync(CancellationToken ct = default);

    /// <summary>POST containers/{id}/pause: its processes frozen until unpaused.</summary>
    Task PauseContainerAsync(string idOrName, CancellationToken ct = default);

    /// <summary>POST containers/{id}/unpause.</summary>
    Task UnpauseContainerAsync(string idOrName, CancellationToken ct = default);

    /// <summary>POST volumes/create. A volume of that name made already is returned as it is.</summary>
    Task CreateVolumeAsync(JsonObject body, CancellationToken ct = default);

    /// <summary>DELETE volumes/{name}: only a throwaway volume, never one with anyone's data; one that's gone counts as removed.</summary>
    Task RemoveVolumeAsync(string name, CancellationToken ct = default);

    /// <summary>GET containers/{id}/archive?path=: a tar of the path, streamed.</summary>
    Task<Stream> GetArchiveAsync(string container, string path, CancellationToken ct = default);

    /// <summary>PUT containers/{id}/archive?path=: the tar extracted into the path, which must exist.</summary>
    Task PutArchiveAsync(string container, string path, Stream tar, CancellationToken ct = default);

    /// <summary>GET images/get?names=…: the images as docker save writes them, streamed.</summary>
    Task<Stream> SaveImagesAsync(IReadOnlyList<string> names, CancellationToken ct = default);

    /// <summary>POST images/load?quiet=1: a docker save tar loaded. Returns Docker's lines ("Loaded image: …").</summary>
    Task<string> LoadImagesAsync(Stream tar, CancellationToken ct = default);

    /// <summary>POST images/create, read to its end: a line with an error throws it.</summary>
    Task PullImageAsync(string fromImage, string tagOrDigest, string? registryAuth, CancellationToken ct = default);

    /// <summary>GET distribution/{reference}/json, anonymously: the registry's digest for it; null when it hasn't it or can't say.</summary>
    Task<string?> RegistryDigestAsync(string reference, CancellationToken ct = default);

    /// <summary>POST images/{name}/tag?repo=&amp;tag=.</summary>
    Task TagImageAsync(string image, string repository, string tag, CancellationToken ct = default);

    /// <summary>
    /// docker exec: the command with its environment, as <paramref name="user"/> (Docker's User: "0" is root; null, the
    /// container's own user), stdin fed in and stdout written out as they come. Returns its exit code and stderr's end.
    /// </summary>
    Task<ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
        Stream? stdout, CancellationToken ct = default, string? user = null);
}
