using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Deploy;

/// <summary>
/// The cache mounts of a Dockerfile Gitberth writes (a generated one, an app's custom one) made the app's own. BuildKit keys
/// a cache mount by its id alone, for every build on the engine, and mounts it read-write: with the templates' plain ids
/// (id=npm, id=gomod, id=nuget…) one repo's build, a fork's preview included, could leave files there that the next
/// production build of every other app takes as downloaded packages, and compiles in (the security review, 2026-12-17).
/// Each id gets a prefix of the app's (<see cref="Scope"/>): an HMAC of its ID under this installation's key
/// (<see cref="BuildSecrets.KeyAsync"/>), so no other build can name it. A preview is an app of its own, with a scope of
/// its own. The repo's own Dockerfile is built as it's written.
/// </summary>
public static partial class CacheMounts
{
    /// <summary>
    /// The app's namespace for its builds' cache mounts (BuildKit's BUILDKIT_CACHE_MOUNT_NS): 16 hex digits of an HMAC of its
    /// ID under the installation's key. Never in a Dockerfile, so never in a build's log.
    /// </summary>
    public static string Scope(byte[] key, int appId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("gitberth cache mounts\n" + appId.ToString(CultureInfo.InvariantCulture))))[..16];

    /// <summary>
    /// The app's prefix for the ids of the cache mounts Gitberth writes: an HMAC of its own (not <see cref="Scope"/>), as a
    /// build's log shows every RUN line, which a Read token reads; the namespace itself never shows there.
    /// </summary>
    public static string IdPrefix(byte[] key, int appId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("gitberth cache mount ids\n" + appId.ToString(CultureInfo.InvariantCulture))))[..16];

    /// <summary>
    /// The Dockerfile with every cache mount of its RUN instructions' flags (continued lines included) under
    /// <paramref name="scope"/>: id=npm becomes id=&lt;scope&gt;-npm, and one without an id (BuildKit then takes its target's
    /// path for one) gets id=&lt;scope&gt;-&lt;target&gt;. Nothing else changes, a command's own words included.
    /// </summary>
    public static string Apply(string dockerfile, string scope) =>
        RunFlags().Replace(dockerfile, run => run.Groups[1].Value
            + Mount().Replace(run.Groups[2].Value, m => Scoped(m.Groups[1].Value, scope) is { } scoped ? "--mount=" + scoped : m.Value));

    // A cache mount's options with its id the app's own; null for a mount of another type.
    private static string? Scoped(string options, string scope)
    {
        var parts = options.Split(',');
        if (!parts.Any(p => p.Equals("type=cache", StringComparison.OrdinalIgnoreCase))) return null;
        var id = Array.FindIndex(parts, p => p.StartsWith("id=", StringComparison.OrdinalIgnoreCase));
        if (id >= 0)
        {
            parts[id] = $"id={scope}-{parts[id][3..]}";
            return string.Join(',', parts);
        }
        var target = parts.FirstOrDefault(p => p.StartsWith("target=", StringComparison.OrdinalIgnoreCase) || p.StartsWith("dst=", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("destination=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1] ?? "";
        return $"{options},id={scope}-{target}";
    }

    // A RUN instruction and its flags: each after spaces (and a line's continuation), up to its command.
    [GeneratedRegex(@"^([ \t]*RUN)((?:[ \t]+(?:\\\r?\n[ \t]*)?--\S+)+)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunFlags();

    [GeneratedRegex(@"--mount=(\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex Mount();
}
