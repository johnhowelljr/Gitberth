namespace Gitberth.Agent;

/// <summary>
/// Paths as the container's file system resolves them: `realpath -m`, every link followed (a relative target from the
/// link's folder), . and .. taken after that, and parts that aren't there kept as written. Past 40 links (a loop), the
/// link at hand is kept as written too, as realpath -m keeps it.
/// </summary>
internal static class RealPath
{
    private const int MaxLinks = 40;

    /// <summary>The path resolved, absolute; a relative one from the current folder.</summary>
    public static string Resolve(string path)
    {
        if (!path.StartsWith('/')) path = Directory.GetCurrentDirectory().TrimEnd('/') + "/" + path;
        var resolved = new List<string>();
        var pending = new LinkedList<string>(path.Split('/'));
        var links = 0;
        while (pending.First is { } next)
        {
            var part = next.Value;
            pending.RemoveFirst();
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (resolved.Count > 0) resolved.RemoveAt(resolved.Count - 1);
                continue;
            }
            var candidate = "/" + string.Join('/', resolved.Append(part));
            if (Libc.LinkTarget(candidate) is not { } target)
            {
                resolved.Add(part);
                continue;
            }
            if (++links > MaxLinks)
            {
                resolved.Add(part);
                continue;
            }
            if (target.StartsWith('/')) resolved.Clear();
            var parts = target.Split('/');
            for (var i = parts.Length - 1; i >= 0; i--) pending.AddFirst(parts[i]);
        }
        return "/" + string.Join('/', resolved);
    }

    /// <summary>
    /// Whether a resolved path is <paramref name="root"/> or under it (the helper scripts' `inside`); every absolute path
    /// is under / (an archive put at /, as save and restore put theirs).
    /// </summary>
    public static bool Within(string? resolved, string root) =>
        resolved is not null && (resolved == root || resolved.StartsWith(root == "/" ? "/" : root + "/", StringComparison.Ordinal));

    /// <summary>Whether the path resolves (links followed) to <paramref name="root"/> or under it.</summary>
    public static bool Inside(string path, string root) => Within(Resolve(path), root);

    /// <summary>A path's folder and last name, as the shell splits "$d/$name".</summary>
    public static (string Dir, string Name) Split(string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? (".", trimmed) : (slash == 0 ? "/" : trimmed[..slash], trimmed[(slash + 1)..]);
    }
}
