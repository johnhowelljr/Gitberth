using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// The calls a recreate makes (<see cref="IContainerEngine"/>) on a Proxmox server, with Docker's JSON and Proxmox's
/// errors as <see cref="EngineException"/>s: its version, inspect and list, start and stop, and a container's memory and
/// the host's size. Making, changing and removing containers isn't available on Proxmox LXC yet, and says so.
/// </summary>
internal sealed class ProxmoxRecreate(ProxmoxEngine engine) : IContainerEngine
{
    /// <summary>Proxmox VE's version, with the Docker API version its answers are shaped by.</summary>
    public async Task<EngineVersion> VersionAsync(CancellationToken ct) =>
        new((await engine.VersionAsync(ct)).Version, DockerApi.NewestApi.ToString(2));

    public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct) => engine.InspectAsync(idOrName, ct);

    public Task<JsonArray> ListContainersAsync(CancellationToken ct) => engine.ListJsonAsync(all: true, ct);

    public async Task StopAsync(string id, int timeoutSeconds, CancellationToken ct) =>
        await engine.StopAsync(await engine.FindAsync(id, ct) ?? throw ProxmoxEngine.NoSuch(id), timeoutSeconds, ct);

    public async Task StartAsync(string id, CancellationToken ct) =>
        await engine.StartAsync(await engine.FindAsync(id, ct) ?? throw ProxmoxEngine.NoSuch(id), ct);

    /// <summary>The memory it uses now; null when it isn't running or can't be read.</summary>
    public async Task<ulong?> MemoryUsageAsync(string id, CancellationToken ct)
    {
        try
        {
            return await engine.StatsAsync(id, ct) is { MemoryBytes: > 0 } reading ? reading.MemoryBytes : null;
        }
        catch (EngineException)
        {
            return null;
        }
    }

    /// <summary>The engine's node's CPUs and memory; null when they can't be read.</summary>
    public async Task<EngineHost?> HostAsync(CancellationToken ct)
    {
        try
        {
            var node = await engine.NodeAsync(ct);
            return node.Cpus > 0 ? new EngineHost(node.Cpus, node.MemoryBytes) : null;
        }
        catch (EngineException)
        {
            return null;
        }
    }

    private static Task<T> NotYet<T>(string what) => Task.FromException<T>(ProxmoxEngine.NotYet(what));

    private static Task NotYet(string what) => Task.FromException(ProxmoxEngine.NotYet(what));

    public Task<JsonObject?> InspectImageAsync(string nameOrId, CancellationToken ct) => NotYet<JsonObject?>("Reading an image");

    public Task<JsonArray> ListNetworksAsync(CancellationToken ct) => NotYet<JsonArray>("Listing networks");

    public Task<string> CreateAsync(string name, JsonObject body, CancellationToken ct) => NotYet<string>("Making a container");

    public Task UpdateRestartPolicyAsync(string id, JsonObject policy, CancellationToken ct) => NotYet("Changing a container's restart policy");

    public Task<JsonObject> UpdateAsync(string id, JsonObject resources, CancellationToken ct) => NotYet<JsonObject>("Changing a container's CPUs and memory");

    public Task RenameAsync(string id, string name, CancellationToken ct) => NotYet("Renaming a container");

    public Task<int> WaitAsync(string id, CancellationToken ct) => NotYet<int>("Waiting for a container to stop");

    public Task<byte[]> LogsAsync(string id, int tail, CancellationToken ct) => NotYet<byte[]>("Reading a container's logs");

    public Task<JsonArray> ChangesAsync(string id, CancellationToken ct) => NotYet<JsonArray>("Listing the files a container changed");

    public Task RemoveAsync(string id, bool force, CancellationToken ct) => NotYet("Removing a container");

    public Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct) => NotYet<string>("Making a network");

    public Task RemoveNetworkAsync(string idOrName, CancellationToken ct) => NotYet("Removing a network");
}
