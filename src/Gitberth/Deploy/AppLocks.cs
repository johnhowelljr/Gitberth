using System.Collections.Concurrent;

namespace Gitberth.Deploy;

/// <summary>Serializes container changes (swap, start, stop, delete) per app.</summary>
public sealed class AppLocks
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    // The apps whose lock this flow holds already (Inside): its own asks for them pass at once.
    private readonly AsyncLocal<System.Collections.Immutable.ImmutableHashSet<int>?> _held = new();

    /// <summary>
    /// Says that this flow (and what it awaits) holds the app's lock already, until the result is disposed: its own asks for
    /// it (<see cref="AcquireAsync"/>, <see cref="TryAcquireAsync"/>) pass at once instead of waiting on themselves. A move
    /// to a server holds the app's lock throughout and runs a deploy's steps, which take it, inside that.
    /// </summary>
    public IDisposable Inside(int appId)
    {
        var before = _held.Value;
        _held.Value = (before ?? []).Add(appId);
        return new Releaser(null, () => _held.Value = before);
    }

    private bool HeldHere(int appId) => _held.Value?.Contains(appId) == true;

    public async Task<IDisposable> AcquireAsync(int appId, CancellationToken ct = default)
    {
        if (HeldHere(appId)) return new Releaser(null);
        var gate = _locks.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    /// <summary>The app's lock when nothing holds it right now, else null.</summary>
    public async Task<IDisposable?> TryAcquireAsync(int appId)
    {
        if (HeldHere(appId)) return new Releaser(null);
        var gate = _locks.GetOrAdd(appId, _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(0) ? new Releaser(gate) : null;
    }

    private sealed class Releaser(SemaphoreSlim? gate, Action? then = null) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            gate?.Release();
            then?.Invoke();
        }
    }
}
