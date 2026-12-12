using Gitberth.Docker;
using Gitberth.Network;

namespace Gitberth.Engines;

/// <summary>
/// An engine Gitberth runs containers on, reached through the same Docker-shaped faces whatever it is underneath: its API
/// (<see cref="Api"/>), its commands (<see cref="Cli"/>), the calls a recreate makes (<see cref="Recreate"/>) and its
/// containers as last listed. What Gitberth does depends on <see cref="Can"/>; <see cref="Kind"/> is for showing.
/// </summary>
public interface IEngine
{
    /// <summary>Its ID: "home" for the engine Gitberth itself runs on.</summary>
    string Id { get; }

    /// <summary>Its name, as the screens show it.</summary>
    string Name { get; }

    /// <summary>Which kind of engine it is.</summary>
    EngineKind Kind { get; }

    /// <summary>What it can do.</summary>
    EngineCan Can { get; }

    /// <summary>
    /// What it can do, once it has said what it is: <see cref="Can"/> doesn't wait for that, so what must be right the first
    /// time (a build's arguments) asks this. Only a cancelled wait throws.
    /// </summary>
    Task<EngineCan> ReadCanAsync(CancellationToken ct = default);

    /// <summary>
    /// What it can do for one of its containers, by the labels it lists the container with: <see cref="Can"/>, and what the
    /// container itself brings. Gitberth's agent, in a container Gitberth made on a server for one of its apps, gives that
    /// container its logs, commands, a terminal, files and its health check, which the owner's own containers there don't
    /// have. Every container of Docker's or Podman's can do what its engine can. What offers logs, a terminal or files on a
    /// container asks this, never the engine's <see cref="Can"/> alone. Only a cancelled wait throws.
    /// </summary>
    Task<EngineCan> CanForAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct = default) => Task.FromResult(Can);

    /// <summary>Its API face, shaped like Docker's Engine API.</summary>
    IDockerApi Api { get; }

    /// <summary>Its command face, shaped like the docker CLI.</summary>
    IDockerCli Cli { get; }

    /// <summary>The calls a recreate makes, with Docker's JSON and its errors as <see cref="EngineException"/>.</summary>
    IContainerEngine Recreate { get; }

    /// <summary>
    /// What a deploy asks of an engine that runs each app in a machine of its own (a Proxmox server): the image shipped
    /// there, the app's containers made, swapped and removed (<see cref="IEngineDeploys"/>). Null for an engine whose deploys
    /// replace containers through its own faces, as Docker's and Podman's do.
    /// </summary>
    IEngineDeploys? Deploys => null;

    /// <summary>Every container on it as last listed, shared by the background loops and the pages.</summary>
    ContainerSnapshot Containers { get; }

    /// <summary>Where it's reached, as the screens show it (a server's host:port); null for the engine Gitberth runs on.</summary>
    string? Address { get; }

    /// <summary>
    /// Where the engine's own page for a container is (its console, summary and settings: "Open in Proxmox"), from the
    /// container's labels as Gitberth lists them; null for an engine without one (Docker, Podman) or a container it can't
    /// place.
    /// </summary>
    string? ConsoleUrl(IReadOnlyDictionary<string, string> labels);

    /// <summary>
    /// What the engine itself knows of a container that helps its owner and its inspect doesn't say in Docker's words (its
    /// server, node and number, its disk…), in the order to show them, from its inspect; none for Docker and Podman, whose
    /// inspect says it all. Read from what the engine keeps: it asks nothing of the engine.
    /// </summary>
    IReadOnlyList<EngineFact> Facts(System.Text.Json.Nodes.JsonObject inspect);

    /// <summary>
    /// A running container's health check as it stands now, and when the container last started, read as cheaply as the
    /// engine can: for the look that keeps a server's apps' health (<see cref="Keeper.ServerHealth"/>), which mustn't cost
    /// an inspect a time. Null when there's nothing cheaper to read than the engine's list, which says it already (Docker's
    /// and Podman's), and when the container doesn't run there or has no agent to ask.
    /// </summary>
    Task<EngineHealth?> HealthAsync(string containerId, CancellationToken ct = default) => Task.FromResult<EngineHealth?>(null);
}

/// <summary>One thing an engine knows of a container, for its page: "Node" and "pve", say.</summary>
public sealed record EngineFact(string Label, string Value);

/// <summary>A container's health check as its engine read it, and when it last started (as the engine last listed it).</summary>
/// <param name="Status">healthy, unhealthy or starting, as Docker says them; null when it has no health check.</param>
/// <param name="StartedAt">When it last started; null when the engine doesn't know yet.</param>
public sealed record EngineHealth(string? Status, DateTime? StartedAt);
