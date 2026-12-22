namespace Gitberth.Security;

/// <summary>
/// Locks sign-ins out for a while after repeated failures: a user name from one address after <see cref="MaxFailures"/> in a
/// row, and the address as a whole after <see cref="MaxAddressFailures"/> (so trying many names from one place stops too). An
/// IPv6 address is counted with its whole /64, which one device or network has to itself. A try is taken before it's
/// checked (<see cref="Take"/>), in one step for the address and the name, so many sent at the same moment get no more tries
/// than one after another; a right password gives its try back (the security review of 2026-12-21).
/// </summary>
public sealed class LoginThrottle
{
    /// <summary>Failed sign-ins in a row that lock a user name out from one address.</summary>
    public const int MaxFailures = 5;

    /// <summary>Failed sign-ins in a row, whatever the names, that lock an address out.</summary>
    public const int MaxAddressFailures = 20;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (int Failures, DateTime WindowStart)> _state = new(StringComparer.Ordinal);

    /// <summary>What an address is counted as: an IPv6 address by its /64 (2001:db8:1:2::/64), anything else as it is.</summary>
    public static string AddressKey(string client) => Protection.ProtectionThrottle.KeyOf(client);

    /// <summary>What a user name's failures from an address are counted under.</summary>
    public static string Key(string client, string? user) => AddressKey(client) + "|" + (user ?? "").Trim().ToLowerInvariant();

    /// <summary>Whether an address is locked out as a whole (<see cref="MaxAddressFailures"/>), or for one user name (<paramref name="key"/>).</summary>
    public bool IsLocked(string client, string key)
    {
        lock (_state) return Locked(AddressKey(client), MaxAddressFailures) || Locked(key, MaxFailures);
    }

    /// <summary>Whether an address is locked out as a whole (<see cref="MaxAddressFailures"/>), whatever the name: a passkey's sign-in names none.</summary>
    public bool IsAddressLocked(string client)
    {
        lock (_state) return Locked(AddressKey(client), MaxAddressFailures);
    }

    /// <summary>Whether an address is locked out as a whole, or (as before users) after <see cref="MaxFailures"/> of its own.</summary>
    public bool IsLocked(string client)
    {
        lock (_state) return Locked(AddressKey(client), MaxFailures);
    }

    // With the lock held.
    private bool Locked(string key, int max) =>
        _state.TryGetValue(key, out var s) && s.Failures >= max && DateTime.UtcNow - s.WindowStart < Window;

    /// <summary>
    /// Takes a try for a user name from an address, before it's checked: false when the address or the name is locked out
    /// (nothing is counted then); else the try counts as a failure for both until it's given back (<see cref="Undo"/>) or the
    /// sign-in is done (<see cref="Succeed(string, string)"/>).
    /// </summary>
    public bool Take(string client, string key)
    {
        var address = AddressKey(client);
        lock (_state)
        {
            if (Locked(address, MaxAddressFailures) || Locked(key, MaxFailures)) return false;
            Count(address);
            Count(key);
            return true;
        }
    }

    /// <summary>A try that didn't fail after all (a right password, whose sign-in may still want its second step): given back.</summary>
    public void Undo(string client, string key)
    {
        lock (_state)
        {
            Uncount(AddressKey(client));
            Uncount(key);
        }
    }

    /// <summary>One more failure for the address and for the user name from it.</summary>
    public void Fail(string client, string key)
    {
        lock (_state)
        {
            Count(AddressKey(client));
            Count(key);
        }
    }

    public void Fail(string client)
    {
        lock (_state) Count(AddressKey(client));
    }

    // With the lock held: one more in the current window, or the first of a new one.
    private void Count(string key)
    {
        var now = DateTime.UtcNow;
        _state[key] = _state.TryGetValue(key, out var s) && now - s.WindowStart < Window ? (s.Failures + 1, s.WindowStart) : (1, now);
    }

    private void Uncount(string key)
    {
        if (!_state.TryGetValue(key, out var s)) return;
        if (s.Failures <= 1) _state.Remove(key);
        else _state[key] = (s.Failures - 1, s.WindowStart);
    }

    /// <summary>A good sign-in clears the user name's failures from that address and the address's own.</summary>
    public void Succeed(string client, string key)
    {
        lock (_state)
        {
            _state.Remove(AddressKey(client));
            _state.Remove(key);
        }
    }

    public void Succeed(string client)
    {
        lock (_state) _state.Remove(AddressKey(client));
    }

    /// <summary>Every lock-out ends: a password was reset.</summary>
    public void Clear()
    {
        lock (_state) _state.Clear();
    }
}
