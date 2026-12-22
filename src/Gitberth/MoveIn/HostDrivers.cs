using System.Text.Json;
using Gitberth.Detection;

namespace Gitberth.MoveIn;

/// <summary>
/// A database driver an app's code uses that reaches its database over HTTP or a WebSocket, through its own host's proxy,
/// instead of Postgres's own protocol: Neon's serverless driver and the ones built on it. It only ever reaches that host,
/// so the database it talks to can't move without the app changing first.
/// </summary>
/// <param name="Package">The npm package that says so (@neondatabase/serverless).</param>
/// <param name="Name">What it is, in a sentence: "Neon's own driver".</param>
/// <param name="Host">The only host it reaches: Neon.</param>
public sealed record HostDriver(string Package, string Name, string Host = "Neon")
{
    /// <summary>"Neon's own driver (@neondatabase/serverless)".</summary>
    public string Said => $"{Name} ({Package})";
}

/// <summary>What the review read of an app's code: the drivers it found (none: none of them), or why it couldn't read it.</summary>
/// <param name="OwnDockerfile">
/// Its folder has a Dockerfile of its own (Dockerfile, dockerfile or Containerfile), which Gitberth builds it with as it is:
/// nothing Gitberth adds to a build of its own Dockerfiles (a file a step needs, like a stand-in's CA) reaches that one.
/// </param>
/// <param name="FileStore">The package of a host's own file store its code uses (`@netlify/blobs`), which works only on that host as it is; null for none.</param>
/// <param name="MySqlDriver">The package of a driver that reaches its MySQL only at PlanetScale (`@planetscale/database`, over HTTP); null for none.</param>
public sealed record AppCode(IReadOnlyList<HostDriver> Drivers, string? Why = null, bool OwnDockerfile = false, string? FileStore = null, string? MySqlDriver = null)
{
    public static readonly AppCode None = new([]);

    /// <summary>The driver the review names: the most telling one (a Prisma or Drizzle setup names the Neon driver it rides on too).</summary>
    public HostDriver? Driver => Drivers.Count == 0 ? null : Drivers[0];
}

/// <summary>
/// Finds the database drivers that only reach their own host in an app's package.json: Vercel Postgres's driver, Prisma's
/// Neon adapter, Drizzle over Neon's driver, Neon's serverless driver. An app in a folder of a monorepo is read with the
/// repo's own packages it uses (a packages/db that holds the driver), however its dependency names them.
/// </summary>
public static class HostDrivers
{
    /// <summary>The largest package.json read; a bigger one is left out.</summary>
    private const int MaxBytes = 512 * 1024;

    /// <summary>How many package.json files of a repo are read, and how many of its folders looked in, at most, to find its own packages.</summary>
    private const int MaxPackages = 400, MaxFolders = 5000;

    private const string Neon = "@neondatabase/serverless";

    /// <summary>
    /// The drivers a set of dependencies names, the most telling first. Drizzle is named for Neon's driver only when it's
    /// there too (drizzle-orm/neon-http and neon-serverless need it), so Drizzle over pg isn't taken for it.
    /// </summary>
    public static IReadOnlyList<HostDriver> In(IReadOnlyCollection<string> dependencies)
    {
        bool Has(string package) => dependencies.Contains(package);
        var found = new List<HostDriver>();
        if (Has("@vercel/postgres")) found.Add(new("@vercel/postgres", "Vercel Postgres's driver"));
        if (Has("@prisma/adapter-neon")) found.Add(new("@prisma/adapter-neon", "Prisma's Neon adapter"));
        if (Has("drizzle-orm") && Has(Neon)) found.Add(new($"drizzle-orm with {Neon}", "Drizzle's Neon driver"));
        if (Has(Neon)) found.Add(new(Neon, "Neon's own driver"));
        return found;
    }

    /// <summary>
    /// The drivers of the app at <paramref name="folder"/> of a clone: its package.json's (the repo root's when the folder
    /// has none), and each of the repo's own packages it depends on, theirs too, each read once. Nothing outside the clone
    /// is read, and neither is a package.json that's a link.
    /// </summary>
    public static IReadOnlyList<HostDriver> InClone(string root, string? folder) => In(DependenciesInClone(root, folder));

    /// <summary>The package of a host's own file store a set of dependencies names: Netlify Blobs' (`@netlify/blobs`); null for none.</summary>
    public static string? FileStoreIn(IReadOnlyCollection<string> dependencies) => dependencies.Contains(NetlifyBlobs) ? NetlifyBlobs : null;

    /// <summary>PlanetScale's serverless driver, which speaks HTTP to PlanetScale alone: it can't reach a plain MySQL.</summary>
    public const string PlanetScaleDriver = "@planetscale/database";

    /// <summary>The package of a driver that reaches its MySQL only at PlanetScale a set of dependencies names; null for none.</summary>
    public static string? MySqlDriverIn(IReadOnlyCollection<string> dependencies) => dependencies.Contains(PlanetScaleDriver) ? PlanetScaleDriver : null;

    /// <summary>Netlify Blobs' client, which finds its store through Netlify's own runtime unless it's given a site and a token.</summary>
    public const string NetlifyBlobs = "@netlify/blobs";

    /// <summary>
    /// Every package the app at <paramref name="folder"/> of a clone depends on: its package.json's (the repo root's when the
    /// folder has none), and each of the repo's own packages it depends on, theirs too, each read once.
    /// </summary>
    public static IReadOnlySet<string> DependenciesInClone(string root, string? folder)
    {
        var start = Read(root, Path.Combine(root, (folder ?? "").Trim('/').Replace('/', Path.DirectorySeparatorChar), "package.json"))
                    ?? Read(root, Path.Combine(root, "package.json"));
        if (start is null) return new HashSet<string>(StringComparer.Ordinal);
        var all = new HashSet<string>(start.Dependencies, StringComparer.Ordinal);
        Dictionary<string, Package> local = start.Dependencies.Count == 0 ? new() : Packages(root);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new Queue<string>(start.Dependencies.Where(local.ContainsKey));
        while (next.Count > 0)
        {
            var name = next.Dequeue();
            if (!seen.Add(name)) continue;
            foreach (var dependency in local[name].Dependencies)
            {
                all.Add(dependency);
                if (local.ContainsKey(dependency)) next.Enqueue(dependency);
            }
        }
        return all;
    }

    /// <summary>
    /// Whether the app at <paramref name="folder"/> of a clone has a Dockerfile of its own there, as Gitberth's detection
    /// finds one (Dockerfile, dockerfile or Containerfile): its build is that file's, as it is. A link isn't one.
    /// </summary>
    public static bool OwnDockerfile(string root, string? folder)
    {
        var dir = Path.Combine(root, (folder ?? "").Trim('/').Replace('/', Path.DirectorySeparatorChar));
        return new[] { "Dockerfile", "dockerfile", "Containerfile" }.Any(name =>
        {
            var file = new FileInfo(Path.Combine(dir, name));
            return file.Exists && file.LinkTarget is null && !Compose.ComposeTransform.LinksOut(root, file.FullName);
        });
    }

    /// <summary>One package.json: its name and every package it depends on (dependencies, devDependencies, optional and peer ones).</summary>
    internal sealed record Package(string? Name, IReadOnlyCollection<string> Dependencies);

    /// <summary>A package.json's name and dependencies; null when it isn't JSON or isn't an object.</summary>
    internal static Package? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var dependencies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
                if (root.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                    foreach (var d in deps.EnumerateObject()) dependencies.Add(d.Name);
            return new Package(name, dependencies);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Package? Read(string root, string path) => RepoFiles.ReadInside(root, path, MaxBytes) is { } text ? Parse(text) : null;

    // The repo's own packages by name (a monorepo's apps/* and packages/*), from its package.json files outside node_modules.
    private static Dictionary<string, Package> Packages(string root)
    {
        var found = new Dictionary<string, Package>(StringComparer.Ordinal);
        var (looked, visited) = (0, 0);
        var folders = new Queue<(string Path, int Depth)>([(root, 0)]);
        while (folders.Count > 0 && looked < MaxPackages && visited++ < MaxFolders)
        {
            var (dir, depth) = folders.Dequeue();
            if (Read(root, Path.Combine(dir, "package.json")) is { Name: { Length: > 0 } name } package)
            {
                looked++;
                found.TryAdd(name, package);
            }
            if (depth >= 4) continue;
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var child in children)
            {
                var leaf = Path.GetFileName(child);
                if (leaf is "node_modules" || leaf.StartsWith('.') || new DirectoryInfo(child).LinkTarget is not null) continue;
                folders.Enqueue((child, depth + 1));
            }
        }
        return found;
    }
}
