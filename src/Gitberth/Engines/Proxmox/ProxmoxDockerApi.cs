using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// A Proxmox server's API face, shaped like Docker's Engine API (<see cref="IDockerApi"/>), with Proxmox's errors as
/// <see cref="DockerApiException"/>s. What it reads and does: its version and host, the containers (list, inspect with
/// their health, stats), start and stop, and the events, polled. In a container Gitberth made there for one of its apps,
/// its agent answers the rest of what Gitberth asks of a container (<see cref="ProxmoxEngine.ViaAgentAsync"/>): its logs
/// (tail, since, follow), commands (with their output and exit code, as any user), a terminal and its resize, and copying
/// files in and out. Everything else, and those on a container without the agent, isn't available on Proxmox LXC yet, and
/// a <see cref="NotSupportedException"/> says so.
/// </summary>
internal sealed class ProxmoxDockerApi(ProxmoxEngine engine) : IDockerApi
{
    /// <summary>Where the server's API answers.</summary>
    public string Endpoint => $"https://{engine.Server.Address}";

    public ContainerSnapshot Containers => engine.Containers;

    /// <summary>The Docker API version its answers are shaped by: the newest Gitberth knows.</summary>
    public Task<Version> ApiVersionAsync(CancellationToken ct = default) => Task.FromResult(DockerApi.NewestApi);

    /// <summary>Proxmox VE's own version, such as 9.3.1.</summary>
    public Task<string> EngineVersionAsync(CancellationToken ct = default) => CallAsync(async () => (await engine.VersionAsync(ct)).Version);

    /// <summary>GET /version, as Docker answers it: Proxmox VE is its one component.</summary>
    public Task<string> VersionAnswerAsync(CancellationToken ct = default) =>
        CallAsync(async () => ProxmoxShapes.Version(await engine.VersionAsync(ct)).ToJsonString());

    /// <summary>
    /// The Docker API calls it answers: GET version, info, containers/json (with all) and containers/{id}/json. Any other
    /// isn't available on it yet.
    /// </summary>
    public async Task<string> SendAsync(HttpMethod method, string path, JsonNode? body = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var mark = path.IndexOf('?');
        var route = (mark < 0 ? path : path[..mark]).Trim('/');
        var query = mark < 0 ? Array.Empty<string>() : path[(mark + 1)..].Split('&');
        if (method == HttpMethod.Get)
        {
            if (route == "version") return await VersionAnswerAsync(ct);
            if (route == "info") return (await InfoAsync(ct)).ToJsonString();
            if (route == "containers/json")
                return (await CallAsync(() => engine.ListJsonAsync(query.Contains("all=true") || query.Contains("all=1"), ct))).ToJsonString();
            if (route.StartsWith("containers/", StringComparison.Ordinal) && route.EndsWith("/json", StringComparison.Ordinal)
                && route["containers/".Length..^"/json".Length] is { Length: > 0 } id && !id.Contains('/'))
                return (await InspectContainerAsync(Uri.UnescapeDataString(id), ct) ?? throw new DockerApiException(404, ProxmoxEngine.NoSuch(Uri.UnescapeDataString(id)).Message)).ToJsonString();
        }
        throw ProxmoxEngine.NotYet($"Docker's API call {method} {route}");
    }

    public async Task<List<RunningContainer>> ListRunningAsync(CancellationToken ct = default) =>
        DockerApi.ParseContainers((await CallAsync(() => engine.ListJsonAsync(all: false, ct))).ToJsonString());

    public async Task<List<RunningContainer>> ListAllAsync(CancellationToken ct = default) =>
        DockerApi.ParseContainers((await CallAsync(() => engine.ListJsonAsync(all: true, ct))).ToJsonString());

    public async Task<List<NetworkContainer>> ListContainersAsync(CancellationToken ct = default) =>
        NetworkContainer.ParseList((await CallAsync(() => engine.ListJsonAsync(all: true, ct))).ToJsonString());

    Task<JsonArray> IImageEngine.ListContainersAsync(CancellationToken ct) => CallAsync(() => engine.ListJsonAsync(all: true, ct));

    public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct = default) => CallAsync(() => engine.InspectAsync(idOrName, ct));

    /// <summary>
    /// The containers' events from now on, polled (Proxmox keeps none to tell again, so <paramref name="since"/> only reaches
    /// back to the last round an earlier stream read): start, die, stop and restart, as Docker would have sent them. While it
    /// follows, <see cref="Containers"/> keeps what it lists, and each change makes it stale.
    /// </summary>
    public async IAsyncEnumerable<ContainerEvent> StreamEventsAsync(DateTime since, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var line in LinesAsync(ct))
        {
            if (ContainerSnapshot.ChangeOf(line) is { } change) Containers.Changed(change.Id, change.Action);
            if (DockerApi.ParseEvent(line) is { } e) yield return e;
        }
    }

    /// <summary>
    /// Every event <paramref name="filters"/> lets through, as Docker's lines, polled as <see cref="StreamEventsAsync"/>'s
    /// are. Docker's type and event filters are understood; filtering by anything else isn't available on it yet.
    /// </summary>
    public async IAsyncEnumerable<string> StreamEventLinesAsync(DateTime since, string filters, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var passes = Filter(filters);
        await foreach (var line in LinesAsync(ct))
            if (passes(line)) yield return line;
    }

    // The engine's event lines, with its failures as Docker's.
    private async IAsyncEnumerable<string> LinesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var lines = engine.EventLinesAsync(ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool more;
            try
            {
                more = await lines.MoveNextAsync();
            }
            catch (EngineException ex)
            {
                throw new DockerApiException(ex.Status, ex.Message);
            }
            if (!more) yield break;
            yield return lines.Current;
        }
    }

    /// <summary>
    /// Docker's filters for events ({"type":[…],"event":[…]}, or a name's values as {"start":true}) as a test of each line;
    /// all of them for none. Filtering by anything else isn't available on Proxmox LXC yet.
    /// </summary>
    internal static Func<string, bool> Filter(string filters)
    {
        if (string.IsNullOrWhiteSpace(filters)) return _ => true;
        JsonObject parsed;
        try
        {
            parsed = JsonNode.Parse(filters) as JsonObject ?? throw new DockerApiException(400, $"Docker's filters are a JSON object, not {filters}.");
        }
        catch (JsonException)
        {
            throw new DockerApiException(400, $"Docker's filters are a JSON object, not {filters}.");
        }
        if (parsed.Select(p => p.Key).FirstOrDefault(k => k is not ("type" or "event")) is { } other)
            throw ProxmoxEngine.NotYet($"Filtering events by {other}");
        var types = Values(parsed["type"]);
        var actions = Values(parsed["event"]);
        return line =>
        {
            using var doc = JsonDocument.Parse(line);
            // The engine's own lines: each has both.
            var type = doc.RootElement.GetProperty("Type").GetString()!;
            var action = doc.RootElement.GetProperty("Action").GetString()!;
            return (types is null || types.Contains(type)) && (actions is null || actions.Contains(action));
        };

        // A filter's values: a list, or a map of value to true; null when it isn't given.
        static HashSet<string>? Values(JsonNode? node) => node switch
        {
            JsonArray list => [.. list.Select(ProxmoxJson.Text)],
            JsonObject map => [.. map.Where(p => p.Value is JsonValue v && v.TryGetValue<bool>(out var on) && on).Select(p => p.Key)],
            _ => null,
        };
    }

    public async Task<StatsReading> GetStatsAsync(string containerId, CancellationToken ct = default) => await CallAsync(() => engine.StatsAsync(containerId, ct));

    public async Task<DockerHostInfo> GetHostInfoAsync(CancellationToken ct = default) => DockerApi.ParseHostInfo((await InfoAsync(ct)).ToJsonString());

    public Task<JsonObject> InfoAsync(CancellationToken ct = default) => CallAsync(() => engine.InfoAsync(ct));

    /// <summary>Its stop signal, then stopped at once after <paramref name="timeoutSeconds"/>; one not running counts as stopped.</summary>
    public Task StopContainerAsync(string idOrName, int timeoutSeconds, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            await engine.StopAsync(await engine.FindAsync(idOrName, ct) ?? throw ProxmoxEngine.NoSuch(idOrName), timeoutSeconds, ct);
            return true;
        });

    /// <summary>Started; one that runs already counts as started.</summary>
    public Task StartContainerAsync(string idOrName, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            await engine.StartAsync(await engine.FindAsync(idOrName, ct) ?? throw ProxmoxEngine.NoSuch(idOrName), ct);
            return true;
        });

    // Proxmox's failures as Docker's.
    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (EngineException ex)
        {
            throw new DockerApiException(ex.Status, ex.Message);
        }
    }

    private static Task<T> NotYet<T>(string what) => Task.FromException<T>(ProxmoxEngine.NotYet(what));

    private static Task NotYet(string what) => Task.FromException(ProxmoxEngine.NotYet(what));

    public Task<JsonObject?> InspectImageAsync(string idOrName, CancellationToken ct = default) => NotYet<JsonObject?>("Reading an image");

    public Task<List<NetworkInfo>> ListNetworksAsync(CancellationToken ct = default) => NotYet<List<NetworkInfo>>("Listing networks");

    public Task<NetworkInfo?> InspectNetworkAsync(string idOrName, CancellationToken ct = default) => NotYet<NetworkInfo?>("Reading a network");

    public Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct = default) => NotYet<string>("Making a network");

    public Task RemoveNetworkAsync(string idOrName, CancellationToken ct = default) => NotYet("Removing a network");

    public Task ConnectNetworkAsync(string network, string container, JsonObject endpoint, CancellationToken ct = default) =>
        NotYet("Joining a container to a network");

    public Task DisconnectNetworkAsync(string network, string container, CancellationToken ct = default) => NotYet("Taking a container off a network");

    public Task<string> CreateContainerAsync(string name, JsonObject body, CancellationToken ct = default) => NotYet<string>("Making a container");

    public Task UpdateRestartPolicyAsync(string idOrName, JsonObject policy, CancellationToken ct = default) => NotYet("Changing a container's restart policy");

    public Task<JsonObject> UpdateContainerAsync(string idOrName, JsonObject update, CancellationToken ct = default) =>
        NotYet<JsonObject>("Changing a container's CPUs and memory");

    public Task RenameContainerAsync(string idOrName, string name, CancellationToken ct = default) => NotYet("Renaming a container");

    public Task<int> WaitContainerAsync(string idOrName, CancellationToken ct = default) => NotYet<int>("Waiting for a container to stop");

    /// <summary>Its agent's: the last <paramref name="tail"/> lines, in Docker's frames.</summary>
    public Task<byte[]> ContainerLogsAsync(string idOrName, int tail, CancellationToken ct = default) =>
        CallAsync(() => engine.ViaAgentAsync(idOrName, "Reading a container's logs", a => a.Api.ContainerLogsAsync(a.Name, tail, ct), null, ct));

    public Task<JsonArray> ContainerChangesAsync(string idOrName, CancellationToken ct = default) => NotYet<JsonArray>("Listing the files a container changed");

    public Task RemoveContainerAsync(string idOrName, bool force, CancellationToken ct = default) => NotYet("Removing a container");

    public Task<JsonArray> ListImagesAsync(CancellationToken ct = default) => NotYet<JsonArray>("Listing images");

    public Task<JsonObject> DistributionAsync(string reference, string? registryAuth = null, CancellationToken ct = default) =>
        NotYet<JsonObject>("Asking a registry about an image");

    public IAsyncEnumerable<JsonObject> PullAsync(string fromImage, string tagOrDigest, string? platform = null, string? registryAuth = null,
        CancellationToken ct = default) => throw ProxmoxEngine.NotYet("Pulling an image");

    public Task<JsonObject> AuthAsync(JsonObject credentials, CancellationToken ct = default) => NotYet<JsonObject>("Signing in to a registry");

    public Task<JsonArray> RemoveImageAsync(string idOrName, CancellationToken ct = default) => NotYet<JsonArray>("Removing an image");

    /// <summary>Its agent's: its output from <paramref name="since"/> on, stamped, then as it writes it, until its app ends.</summary>
    public Task<HttpResponseMessage> FollowLogsAsync(string id, DateTime since, CancellationToken ct = default) =>
        CallAsync(() => engine.ViaAgentAsync(id, "Following a container's logs", a => a.Api.FollowLogsAsync(a.Name, since, ct), null, ct));

    public Task<Stream> AttachAsync(string id, CancellationToken ct = default) => NotYet<Stream>("Attaching to a container");

    /// <summary>
    /// Its agent's terminal: the command with a terminal of <paramref name="cols"/> by <paramref name="rows"/>, as
    /// <paramref name="user"/>. Its exec's ID names the container too, so its resize and exit code reach the same agent.
    /// </summary>
    public Task<TerminalExec> OpenTerminalAsync(string container, IReadOnlyList<string> command, string? user, int cols, int rows, CancellationToken ct = default) =>
        CallAsync(() => engine.ViaAgentAsync(container, "Opening a terminal in a container", async a =>
        {
            var exec = await a.Api.OpenTerminalAsync(a.Name, command, user, cols, rows, ct);
            return exec.Named(ProxmoxEngine.ExecIdOf(a, exec.Id));
        }, null, ct));

    /// <summary>The terminal's new size, told to the agent that has it.</summary>
    public Task ResizeTerminalAsync(string execId, int cols, int rows, CancellationToken ct = default) =>
        OnExecAsync(execId, "Resizing a terminal", async (a, id) =>
        {
            await a.Api.ResizeTerminalAsync(id, cols, rows, ct);
            return true;
        }, ct);

    /// <summary>The exec's exit code, as the agent that ran it says it; null while it runs.</summary>
    public Task<int?> ExecExitCodeAsync(string execId, CancellationToken ct = default) =>
        OnExecAsync(execId, "Reading a command's exit code", (a, id) => a.Api.ExecExitCodeAsync(id, ct), ct);

    // A call about one of an agent's execs, by the ID the engine gave it: its container's agent, with the agent's own ID.
    private Task<T> OnExecAsync<T>(string execId, string what, Func<AgentLink, string, Task<T>> call, CancellationToken ct) =>
        ProxmoxEngine.TryParseExecId(execId, out var container, out var id)
            ? CallAsync(() => engine.ViaAgentAsync(container, what, a => call(a, id), null, ct))
            : Task.FromException<T>(new DockerApiException(404, $"No such exec instance: {execId}"));

    public Task<BuildCacheUsage> BuildCacheAsync(CancellationToken ct = default) => NotYet<BuildCacheUsage>("Reading the build cache");

    public Task<IReadOnlyList<BuildCacheRecord>> BuildCacheRecordsAsync(CancellationToken ct = default) =>
        NotYet<IReadOnlyList<BuildCacheRecord>>("Reading the build cache");

    public Task<long> PruneBuildCacheAsync(CancellationToken ct = default) => NotYet<long>("Clearing the build cache");

    public Task<long> PruneUnusedBuildCacheAsync(TimeSpan? unusedFor, CancellationToken ct = default) => NotYet<long>("Clearing the build cache");

    public Task<long?> ImagesSizeAsync(CancellationToken ct = default) => NotYet<long?>("Measuring images");

    public Task<long?> VolumeSizeAsync(string name, CancellationToken ct = default) => NotYet<long?>("Measuring a volume");

    public Task<JsonArray> ListVolumesAsync(CancellationToken ct = default) => NotYet<JsonArray>("Listing volumes");

    public Task<IReadOnlyDictionary<string, long>> VolumeSizesAsync(CancellationToken ct = default) => NotYet<IReadOnlyDictionary<string, long>>("Measuring volumes");

    public Task<JsonArray> ListNetworksJsonAsync(CancellationToken ct = default) => NotYet<JsonArray>("Listing networks");

    public Task PauseContainerAsync(string idOrName, CancellationToken ct = default) => NotYet("Pausing a container");

    public Task UnpauseContainerAsync(string idOrName, CancellationToken ct = default) => NotYet("Resuming a paused container");

    public Task CreateVolumeAsync(JsonObject body, CancellationToken ct = default) => NotYet("Making a volume");

    public Task RemoveVolumeAsync(string name, CancellationToken ct = default) => NotYet("Removing a volume");

    /// <summary>Its agent's: a tar of the path, streamed.</summary>
    public Task<Stream> GetArchiveAsync(string container, string path, CancellationToken ct = default) =>
        CallAsync(() => engine.ViaAgentAsync(container, "Copying files out of a container", a => a.Api.GetArchiveAsync(a.Name, path, ct), null, ct));

    /// <summary>Its agent's: the tar extracted into the path; tried again only while none of it was sent.</summary>
    public Task PutArchiveAsync(string container, string path, Stream tar, CancellationToken ct = default)
    {
        var sent = new CountingReadStream(tar);
        return CallAsync(() => engine.ViaAgentAsync(container, "Copying files into a container", async a =>
        {
            await a.Api.PutArchiveAsync(a.Name, path, sent, ct);
            return true;
        }, () => sent.Count == 0, ct));
    }

    public Task<Stream> SaveImagesAsync(IReadOnlyList<string> names, CancellationToken ct = default) => NotYet<Stream>("Saving images");

    public Task<string> LoadImagesAsync(Stream tar, CancellationToken ct = default) => NotYet<string>("Loading images");

    public Task PullImageAsync(string fromImage, string tagOrDigest, string? registryAuth, CancellationToken ct = default) => NotYet("Pulling an image");

    public Task<string?> RegistryDigestAsync(string reference, CancellationToken ct = default) => NotYet<string?>("Asking a registry about an image");

    public Task TagImageAsync(string image, string repository, string tag, CancellationToken ct = default) => NotYet("Tagging an image");

    /// <summary>
    /// Its agent's: the command with its environment, as <paramref name="user"/>, stdin fed in and stdout written out as they
    /// come; tried again only while nothing went either way.
    /// </summary>
    public Task<ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
        Stream? stdout, CancellationToken ct = default, string? user = null)
    {
        var input = stdin is null ? null : new CountingReadStream(stdin);
        var output = stdout is null ? null : new CountingWriteStream(stdout);
        return CallAsync(() => engine.ViaAgentAsync(container, "Running a command in a container", a => a.Api.ExecAsync(a.Name, command, env, input, output, ct, user),
            () => (input?.Count ?? 0) == 0 && (output?.Count ?? 0) == 0, ct));
    }

    /// <summary>A stream read through, counting what was read.</summary>
    internal sealed class CountingReadStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            Count += n;
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            Count += n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stream written through, counting what was written.</summary>
    internal sealed class CountingWriteStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Count += count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            Count += buffer.Length;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
