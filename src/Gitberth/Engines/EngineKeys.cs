namespace Gitberth.Engines;

/// <summary>
/// The keys of the apps on another engine than this host's (a Proxmox server's containers): &lt;engine ID&gt;~&lt;name&gt;,
/// such as pve-1~web. "~" can't appear in a container's name (Docker's are [a-zA-Z0-9][a-zA-Z0-9_.-]*) nor in a host
/// name, so such a key never names a container of this host's, and a container of this host's and another engine's with
/// the same name stay two apps. Anything that reaches this host's Docker by an app's key or name refuses one
/// (<see cref="IsOther"/>): another engine's containers are only ever reached through their own engine.
/// </summary>
public static class EngineKeys
{
    /// <summary>What sets an engine's ID apart from the container's name in a key.</summary>
    public const char Separator = '~';

    /// <summary>The key of a container on another engine.</summary>
    public static string Of(string engineId, string name) => $"{engineId}{Separator}{name}";

    /// <summary>Whether the key (or name) is another engine's: anything with a "~" in it, which no container of this host's has.</summary>
    public static bool IsOther(string? key) => key?.Contains(Separator, StringComparison.Ordinal) == true;

    /// <summary>A key's engine and the container's name there; false for this host's keys and for a key with either part missing.</summary>
    public static bool TryParse(string? key, out string engineId, out string name)
    {
        var at = key?.IndexOf(Separator, StringComparison.Ordinal) ?? -1;
        if (at > 0 && at < key!.Length - 1)
        {
            (engineId, name) = (key[..at], key[(at + 1)..]);
            return true;
        }
        (engineId, name) = ("", "");
        return false;
    }

    /// <summary>The container's name in a key: the part after the engine's ID, or the key itself for this host's.</summary>
    public static string NameOf(string key) => TryParse(key, out _, out var name) ? name : key;
}
