using System.Globalization;

namespace Gitberth.Agent;

/// <summary>A user that can't be run as: why, in Docker's words ("unable to find user app: no matching entries in passwd file").</summary>
internal sealed class UserException(string message) : Exception(message);

/// <summary>
/// The user a process runs as, from an image's USER or an exec's User, as Docker (runc) works it out from the container's
/// own /etc/passwd and /etc/group: a name or a uid, with a group by name or gid after a colon. A name must be in passwd; a
/// uid needn't be. The group is the user's own unless one is given; the supplementary groups are those that list the user
/// by name, unless a group is given (then there are none). Without passwd's entry the home is /.
/// </summary>
internal static class Users
{
    public const string PasswdPath = "/etc/passwd", GroupPath = "/etc/group";

    /// <summary>The user <paramref name="spec"/> names, from the files' texts (null for a file that isn't there).</summary>
    public static UserIds Resolve(string spec, string? passwd, string? group)
    {
        var colon = spec.IndexOf(':');
        var userArg = colon < 0 ? spec : spec[..colon];
        var groupArg = colon < 0 ? "" : spec[(colon + 1)..];
        var uidGiven = uint.TryParse(userArg, NumberStyles.None, CultureInfo.InvariantCulture, out var uidArg);
        var gidGiven = uint.TryParse(groupArg, NumberStyles.None, CultureInfo.InvariantCulture, out var gidArg);

        uint uid = 0, gid = 0;
        var home = "/";
        string? matched = null;
        var entry = Lines(passwd).FirstOrDefault(f => f.Length >= 4 && (userArg.Length == 0
            ? Id(f[2]) == 0
            : uidGiven ? Id(f[2]) == uidArg : f[0] == userArg));
        if (entry is not null)
        {
            matched = entry[0];
            uid = Id(entry[2]) ?? 0;
            gid = Id(entry[3]) ?? 0;
            if (entry.Length > 5 && entry[5].Length > 0) home = entry[5];
        }
        else if (userArg.Length > 0)
        {
            if (!uidGiven) throw new UserException($"unable to find user {userArg}: no matching entries in passwd file");
            uid = uidArg;
        }

        var groups = new List<uint>();
        if (groupArg.Length > 0 || matched is not null)
        {
            var found = Lines(group).Where(f => f.Length >= 3 && (groupArg.Length == 0
                ? f.Length > 3 && f[3].Split(',').Contains(matched ?? "")
                : gidGiven ? Id(f[2]) == gidArg : f[0] == groupArg)).ToList();
            if (groupArg.Length > 0)
            {
                if (found.Count > 0) gid = Id(found[0][2]) ?? 0;
                else if (gidGiven) gid = gidArg;
                else throw new UserException($"unable to find group {groupArg}: no matching entries in group file");
            }
            else
            {
                groups.AddRange(found.Select(f => Id(f[2]) ?? 0));
            }
        }
        return new UserIds(uid, gid, [.. groups], home);
    }

    /// <summary>The user from the container's own files.</summary>
    public static UserIds Resolve(string spec) => Resolve(spec, ReadOrNull(PasswdPath), ReadOrNull(GroupPath));

    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The file's entries, split at their colons; comments and blank lines left out.
    private static IEnumerable<string[]> Lines(string? text) =>
        (text ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.Split(':'));

    private static uint? Id(string text) => uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
