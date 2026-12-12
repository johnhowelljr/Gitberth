using Gitberth.Data;

namespace Gitberth.Engines;

/// <summary>
/// Every engine Gitberth runs containers on (the home engine, and the Proxmox servers added in Settings › Engines), and which
/// one each app is on: the home engine, unless the app runs on a server (<see cref="AppDefinition.EngineId"/>).
/// </summary>
public interface IEngines
{
    /// <summary>
    /// The engine Gitberth itself runs and builds on: Docker or Podman, through Gitberth's own clients. What only ever works
    /// on this host (builds, Gitberth's own container and helpers, the edge, Compose, save and restore) takes this one.
    /// </summary>
    HomeEngine Home { get; }

    /// <summary>Every engine, the home engine first.</summary>
    IReadOnlyList<IEngine> All { get; }

    /// <summary>The engine with that ID; null when there's none.</summary>
    IEngine? Get(string id);

    /// <summary>
    /// The engine the app runs on: the server its <see cref="AppDefinition.EngineId"/> names, else the home engine. An app on
    /// a server that isn't in Settings › Engines any more is never taken for one of this host's: that's an
    /// <see cref="EngineMissingException"/>.
    /// </summary>
    IEngine For(AppDefinition app);

    /// <summary>Raised when the engines changed (a server added, changed or removed), once they're read again: a handler returns at once.</summary>
    event Action? Changed;
}

/// <summary>An app runs on a server that isn't in Settings › Engines any more: nothing of it is reached until it's back.</summary>
public sealed class EngineMissingException(AppDefinition app)
    : InvalidOperationException($"{app.Name} runs on a server that isn't in Settings › Engines any more ({app.EngineId}). Add it again to reach the app.")
{
    /// <summary>The server's ID the app names.</summary>
    public string EngineId { get; } = app.EngineId ?? "";
}
