using System.Text.RegularExpressions;

namespace Gitberth.Diagnosis;

/// <summary>Paths inside a container: which folder a volume belongs at, and which folders are the image's own. Pure.</summary>
public static partial class Folders
{
    // Where images keep their program: a volume there would keep today's code for good, over every later deploy's.
    private static readonly HashSet<string> Code = new(StringComparer.Ordinal)
    {
        "/app", "/src", "/code", "/workspace", "/srv", "/opt", "/home", "/root", "/usr/app", "/usr/src", "/usr/src/app", "/var/www", "/var/www/html", "/rails", "/project",
    };

    // Folders of the program's under one of those that hold what the build made.
    private static readonly HashSet<string> Built = new(StringComparer.Ordinal)
    {
        "wwwroot", "public", "dist", "build", "out", "bin", "obj", "src", "lib", "app", "static", "node_modules", "vendor", ".next", ".nuxt", ".output", "www", "views", "templates",
    };

    // The system's own, and what a container gets fresh on every start.
    private static readonly string[] OfSystem =
        ["/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/proc", "/run", "/sbin", "/sys", "/tmp", "/usr", "/var/cache", "/var/log", "/var/run", "/var/tmp"];

    /// <summary>The path without a slash at its end; "/" for the root.</summary>
    public static string Clean(string path) => path.Length > 1 ? path.TrimEnd('/') is { Length: > 0 } p ? p : "/" : path;

    public static string Parent(string path)
    {
        var p = Clean(path);
        var slash = p.LastIndexOf('/');
        return slash <= 0 ? "/" : p[..slash];
    }

    public static string Name(string path) => Clean(path)[(Clean(path).LastIndexOf('/') + 1)..];

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or something in it.</summary>
    public static bool Within(string path, string folder)
    {
        var (p, f) = (Clean(path), Clean(folder));
        return f == "/" || p == f || p.StartsWith(f + "/", StringComparison.Ordinal);
    }

    /// <summary>A name with an ending is a file's: app.db, but not .cache or v1.</summary>
    public static bool LooksLikeFile(string path) => FileName().IsMatch(Name(path));

    /// <summary>The folder a path names: itself, or the one its file is in.</summary>
    public static string Of(string path) => LooksLikeFile(path) ? Parent(path) : Clean(path);

    /// <summary>The program's own folder, or one of its that a build fills: a volume there would hide the next build's.</summary>
    public static bool IsCode(string folder)
    {
        var f = Clean(folder);
        return f == "/" || Code.Contains(f) || Code.Contains(Parent(f)) && Built.Contains(Name(f)) || Parent(f) == "/home";
    }

    public static bool IsSystem(string folder) =>
        !Within(folder, "/usr/src") && !Within(folder, "/usr/app") && !Within(folder, "/usr/share") && OfSystem.Any(s => Within(folder, s));

    /// <summary>A folder a volume can go at.</summary>
    public static bool CanBeVolume(string folder) => folder.StartsWith('/') && !IsCode(folder) && !IsSystem(folder);

    /// <summary>
    /// The folders to keep on volumes so <paramref name="folder"/> and every one of <paramref name="others"/> is on one: the
    /// folder they share where it's one a volume can go at (/data for /data/files and /data/mail), else each its own.
    /// </summary>
    public static IReadOnlyList<string> ForVolumes(string folder, IEnumerable<string> others)
    {
        var result = new List<string>();
        foreach (var path in others.Select(Clean).Prepend(Clean(folder)).Where(CanBeVolume).Distinct(StringComparer.Ordinal))
        {
            var at = result.FindIndex(r => CanBeVolume(Shared(r, path)));
            if (at < 0) result.Add(path);
            else result[at] = Shared(result[at], path);
        }
        // Two that met further up may cover one that was there before.
        return [.. result.Distinct(StringComparer.Ordinal).Where(r => !result.Any(o => o != r && Within(r, o)))];
    }

    // The deepest folder both are in.
    private static string Shared(string a, string b)
    {
        var (x, y) = (a.Split('/'), b.Split('/'));
        var n = 0;
        while (n < x.Length && n < y.Length && x[n] == y[n]) n++;
        return n <= 1 ? "/" : string.Join('/', x[..n]);
    }

    /// <summary>A volume's name for a folder: its own last word, in what Docker allows, one the app doesn't have yet.</summary>
    public static string VolumeName(string folder, IReadOnlyCollection<string> taken)
    {
        var name = NotInName().Replace(Name(folder).ToLowerInvariant(), "-").Trim('-', '.', '_');
        if (name.Length == 0) name = "data";
        var free = name;
        for (var n = 2; taken.Contains(free); n++) free = $"{name}-{n}";
        return free;
    }

    [GeneratedRegex(@"^[^.].*\.[A-Za-z][A-Za-z0-9]{0,7}$")]
    private static partial Regex FileName();

    [GeneratedRegex("[^a-z0-9_.-]+")]
    private static partial Regex NotInName();
}
