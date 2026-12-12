namespace Gitberth.Engines.Proxmox;

/// <summary>
/// An app container's environment as Proxmox keeps it (its env setting: NAME=value pairs separated by NUL characters), and
/// what it can't keep as it is. Read on the test server (Proxmox VE 9.3.1): a value of printable ASCII and tabs goes there
/// and back as it is, spaces, quotes, backslashes, =, $, # and ; included; Proxmox refuses line breaks and other control
/// characters (its pattern for env), turns a letter outside ASCII into something else, and drops spaces and tabs at the
/// end of a value. A variable that wouldn't reach the app as it is set is refused, by its name: its value is never said.
/// </summary>
public static class ProxmoxEnv
{
    /// <summary>The environment as the env setting takes it.</summary>
    public static string Encode(IEnumerable<string> pairs) => string.Join('\0', pairs);

    /// <summary>Why a variable can't go to a container as it is, without its value; null when it can.</summary>
    public static string? Problem(string name, string value)
    {
        if (name.Length == 0 || name.Any(c => c is '=' || !Printable(c) || c is ' ' or '\t'))
            return "its name isn't one Proxmox can keep: only letters, digits and signs, without = or spaces";
        if (value.Any(c => c is not '\t' && !Printable(c)))
            return value.Any(c => c > '\u007f')
                ? "its value has a character outside ASCII, which Proxmox doesn't keep as it is"
                : "its value has a line break or another control character, which Proxmox refuses";
        if (value.Length > 0 && value[^1] is ' ' or '\t') return "its value ends with a space or a tab, which Proxmox drops";
        return null;
    }

    private static bool Printable(char c) => c is >= ' ' and <= '~';
}
