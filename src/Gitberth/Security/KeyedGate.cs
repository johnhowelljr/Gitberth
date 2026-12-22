namespace Gitberth.Security;

/// <summary>
/// Turns at some shared work by key (a sender, a database): so many at once for each key, so many more waiting their
/// turn for a while, and none past those, so one key's requests never take every turn there is (the security review of
/// phase A, 2026-12-20). A key with nothing running or waiting is forgotten.
/// </summary>
/// <param name="atOnce">How many of one key's run at once.</param>
/// <param name="waiting">How many more of one key's may wait their turn.</param>
/// <param name="wait">How long one waits for its turn.</param>
public sealed class KeyedGate(int atOnce, int waiting, TimeSpan wait)
{
    private sealed class Entry(int atOnce)
    {
        public readonly SemaphoreSlim Turns = new(atOnce, atOnce);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// A turn for the key, to dispose of when the work is done; null when the key already has as many waiting as it may,
    /// or its wait ran out.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(string key, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries[key] = entry = new Entry(atOnce);
            if (entry.Users >= atOnce + waiting) return null;
            entry.Users++;
        }
        var entered = false;
        try
        {
            entered = await entry.Turns.WaitAsync(wait, ct);
            return entered ? new Turn(this, key, entry) : null;
        }
        finally
        {
            if (!entered) Leave(key, entry);
        }
    }

    /// <summary>How many keys have work running or waiting.</summary>
    public int Keys
    {
        get
        {
            lock (_entries) return _entries.Count;
        }
    }

    private void Leave(string key, Entry entry)
    {
        lock (_entries)
            if (--entry.Users == 0 && _entries.TryGetValue(key, out var current) && current == entry) _entries.Remove(key);
    }

    private sealed class Turn(KeyedGate gate, string key, Entry entry) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            entry.Turns.Release();
            gate.Leave(key, entry);
        }
    }
}
