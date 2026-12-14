namespace Gitberth.Engines;

/// <summary>
/// The keys of Gitberth's agents (src/Gitberth.Agent), one for each of its apps on a server, as an engine sends them with
/// each call to a container's agent. A container is known by what its labels say of it (<see cref="ServerNames"/>: this
/// install's ID and an app's), never by its name. A key is never logged, nor put in a message.
/// </summary>
public interface IAgentKeys
{
    /// <summary>This Gitberth's install ID (a GUID), once it has one; null before its first deploy to a server. Never made here.</summary>
    Task<string?> InstallIdAsync(CancellationToken ct = default);

    /// <summary>
    /// The key of the agent in a container on the engine <paramref name="engineId"/> whose labels are
    /// <paramref name="labels"/>: the key of the app they name, when they carry this install's ID and the ID of one of its
    /// apps that runs on that engine and has a key. Null for any other container: the owner's own, another Gitberth's, one
    /// of an app that's gone or runs elsewhere. What's read is kept for a while; <paramref name="fresh"/> reads it again (an
    /// agent refused the key kept).
    /// </summary>
    Task<string?> KeyAsync(string engineId, IReadOnlyDictionary<string, string> labels, bool fresh = false, CancellationToken ct = default);

    /// <summary>
    /// While the result isn't disposed, the app's containers on the engine <paramref name="engineId"/> get its key though its
    /// row still says it runs here: a move to a server reaches its new containers' agents before the app is switched there.
    /// </summary>
    IDisposable Moving(int appId, string engineId) => NoMove.Instance;

    private sealed class NoMove : IDisposable
    {
        public static readonly NoMove Instance = new();

        public void Dispose()
        {
        }
    }
}
