using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;

namespace Gitberth.Sites;

/// <summary>The edge's own copy of the sites' files (its volume, <see cref="NginxRouting.SitesRoot"/>): what SiteService asks of it.</summary>
public interface ISitesEdge
{
    /// <summary>Whether the edge runs with the sites' volume, so files can be put there.</summary>
    Task<bool> ReadyAsync(CancellationToken ct = default);

    /// <summary>A version's files (the tar Gitberth keeps) in place as the site's, switched to in one step. Null when done, else why not.</summary>
    Task<string?> PutAsync(string name, string sha, string tarPath, CancellationToken ct = default);

    /// <summary>A site's folder takes its new name. Null when done (or when it had none), else why not.</summary>
    Task<string?> RenameAsync(string from, string to, CancellationToken ct = default);

    /// <summary>A site's folder goes. Null when done, else why not.</summary>
    Task<string?> RemoveAsync(string name, CancellationToken ct = default);

    /// <summary>Each site's folder in the edge, and the version its link names (.v-0123456789ab, or ""); null when it can't be read.</summary>
    Task<Dictionary<string, string>?> ListAsync(CancellationToken ct = default);

    /// <summary>When each site visited since its files came was last visited (UTC), as the edge noted it; null when that can't be read.</summary>
    Task<Dictionary<string, DateTime>?> VisitsAsync(CancellationToken ct = default);
}

/// <summary>
/// The sites' files in Gitberth's edge, through docker exec as root: a version unpacked from stdin beside the one the site
/// serves, then switched to by renaming a link over the old one (so a visitor never gets half of each), then the others
/// removed. A site's folder is /srv/sites/&lt;name&gt;, its versions .v-&lt;first 12 of the SHA-256&gt;, and "current" the link.
/// </summary>
public sealed class SitesEdge(Engines.HomeEngine home, EdgeService edge) : ISitesEdge
{
    // The visits' folder, there and nginx's to write in (its workers run as the user nginx).
    internal const string VisitsFolder =
        "mkdir -p " + NginxRouting.SitesVisits + " && { chown nginx:nginx " + NginxRouting.SitesVisits + " 2>/dev/null || :; }; ";

    internal const string PutScript =
        "set -e; " + VisitsFolder + "d=" + NginxRouting.SitesRoot + "/$1; v=.v-$2; mkdir -p \"$d\"; "
        + "if [ \"$(readlink \"$d/current\" 2>/dev/null)\" = \"$v\" ] && [ -d \"$d/$v\" ]; then cat > /dev/null; exit 0; fi; "
        + "rm -rf \"$d/$v.new\"; mkdir \"$d/$v.new\"; tar -x -m -f - -C \"$d/$v.new\"; chmod -R a+rX \"$d/$v.new\"; "
        + "rm -rf \"$d/$v\"; mv \"$d/$v.new\" \"$d/$v\"; ln -sfn \"$v\" \"$d/.current.new\"; mv -fT \"$d/.current.new\" \"$d/current\"; "
        + "for o in \"$d\"/.v-*; do [ \"$o\" = \"$d/$v\" ] || rm -rf \"$o\"; done";

    // The old name's visits go with it: a rename is a change, which counts as a visit (the site's VisitedAt stays).
    internal const string RenameScript =
        "set -e; r=" + NginxRouting.SitesRoot + "; rm -f " + NginxRouting.SitesVisits + "/\"$1\"; [ -e \"$r/$1\" ] || exit 0; rm -rf \"$r/$2\"; mv \"$r/$1\" \"$r/$2\"";

    internal const string RemoveScript = "rm -rf " + NginxRouting.SitesRoot + "/\"$1\" " + NginxRouting.SitesVisits + "/\"$1\"";

    // Each site's last visit: "1797357829 ./my-site" (seconds since 1970, then the file). A file past 1 MiB (a million
    // visits) is emptied with its time kept first. No folder (a new volume) is made and read as no visits; one that can't
    // be read is exit code 3.
    internal const string VisitsScript =
        VisitsFolder + "cd " + NginxRouting.SitesVisits + " || exit 3; "
        + "find . -maxdepth 1 -type f -size +1024k ! -name '*.t' -exec sh -c 'for f; do touch -r \"$f\" \"$f.t\" && : > \"$f\" && touch -r \"$f.t\" \"$f\"; rm -f \"$f.t\"; done' sh {} +; "
        + "find . -maxdepth 1 -type f ! -name '*.t' -exec stat -c '%Y %n' {} +";

    // Each site in the edge, with the version its link names: "my-site .v-0123456789ab".
    internal const string ListScript =
        "cd " + NginxRouting.SitesRoot + " 2>/dev/null || exit 0; for d in */; do n=${d%/}; [ \"$n\" = '*' ] && continue; "
        + "printf '%s %s\\n' \"$n\" \"$(readlink \"$n/current\" 2>/dev/null)\"; done";

    /// <summary>The folder of a version in the edge: .v- and the first 12 characters of its SHA-256.</summary>
    public static string VersionDir(string sha) => ".v-" + sha[..12];

    public Task<bool> ReadyAsync(CancellationToken ct = default) => edge.ServesSitesAsync(ct);

    public async Task<string?> PutAsync(string name, string sha, string tarPath, CancellationToken ct = default)
    {
        try
        {
            await using var input = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            var r = await home.Api.ExecAsync(EdgeService.Container, ["sh", "-c", PutScript, "sh", name, sha[..12]], null, input, null, ct, user: "0");
            return r.ExitCode == 0 ? null : $"unpacking it there failed ({FirstLine(r.StdErr) ?? $"exit code {r.ExitCode}"}).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return $"it couldn't be written there ({ex.Message.TrimEnd('.')}).";
        }
    }

    public async Task<string?> RenameAsync(string from, string to, CancellationToken ct = default) => Said(await ExecAsync(["sh", "-c", RenameScript, "sh", from, to], ct));

    public async Task<string?> RemoveAsync(string name, CancellationToken ct = default) => Said(await ExecAsync(["sh", "-c", RemoveScript, "sh", name], ct));

    public async Task<Dictionary<string, string>?> ListAsync(CancellationToken ct = default)
    {
        var r = await ExecAsync(["sh", "-c", ListScript], ct);
        return r.ExitCode == 0 ? ParseListing(r.StdOut) : null;
    }

    public async Task<Dictionary<string, DateTime>?> VisitsAsync(CancellationToken ct = default)
    {
        var r = await ExecAsync(["sh", "-c", VisitsScript], ct);
        return r.ExitCode == 0 ? ParseVisits(r.StdOut) : null;
    }

    /// <summary><see cref="VisitsScript"/>'s output: each site's last visit (UTC). Lines that aren't a site's are left out.</summary>
    internal static Dictionary<string, DateTime> ParseVisits(string output)
    {
        var found = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length != 2 || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)) continue;
            var name = parts[1].StartsWith("./", StringComparison.Ordinal) ? parts[1][2..] : parts[1];
            if (SiteNames.Problem(name) is not null || seconds > 253402300799) continue;
            found[name] = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        }
        return found;
    }

    /// <summary><see cref="ListScript"/>'s output: each site's folder in the edge, and the version its link names ("" for none).</summary>
    internal static Dictionary<string, string> ParseListing(string output)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts[0].Length > 0) found[parts[0]] = parts.Length == 2 ? parts[1].Trim() : "";
        }
        return found;
    }

    private Task<ProcessResult> ExecAsync(IReadOnlyList<string> command, CancellationToken ct) =>
        home.Cli.ExecAsync(EdgeService.Container, command, ct: ct, maxCapture: 4 * 1024 * 1024);

    private static string? Said(ProcessResult r) => r.ExitCode == 0 ? null : FirstLine(r.StdErr) ?? $"exit code {r.ExitCode}";

    private static string? FirstLine(string text) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}
