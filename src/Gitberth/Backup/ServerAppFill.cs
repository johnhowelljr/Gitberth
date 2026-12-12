using System.Globalization;
using Gitberth.Deploy;
using Gitberth.Engines;

namespace Gitberth.Backup;

/// <summary>
/// A restore's data for an app on a server, as its deploy there asks for it (<see cref="IServerFill"/>): each part read from
/// the uploaded file when its container is ready for it, and sent through that container's agent. Its new container and its
/// Redis's are held (nothing of theirs runs) until their files are back; its Postgres takes its dump once it takes connections,
/// before the app's container is made. Nothing of a part reaches a log: only what went where.
/// </summary>
/// <param name="open">Opens the uploaded file, from its start.</param>
/// <param name="postgres">Who its Postgres's dump is loaded as, and under which names it ends up; null when it has none.</param>
internal sealed class ServerAppFill(SavedServerApp saved, Func<Stream> open, BackupKey key, ServerAppFill.Login? postgres) : IServerFill
{
    /// <summary>
    /// Who its Postgres's dump is loaded as: its user, and its password (given in the client's environment). A copy's own
    /// database and role aren't the saved ones its dump makes (<paramref name="SavedDatabase"/>, <paramref name="SavedRole"/>):
    /// once loaded, the saved database takes the copy's own name (<paramref name="Database"/>, made empty with its container),
    /// and what the saved role owned becomes the copy's role's.
    /// </summary>
    internal sealed record Login(string User, string? Password, string Database, string? SavedDatabase = null, string? SavedRole = null);

    public bool Holds(string? member) => member is null ? saved.Volumes.Count > 0 : member == "redis" && saved.Redis is not null;

    public async Task<string> PutBackAsync(string? member, IEngineDeploys deploys, ServerAppRef app, ServerContainer container, CancellationToken ct)
    {
        switch (member)
        {
            case null:
            {
                var said = new List<string>();
                var wanted = saved.Volumes.ToDictionary(v => v.Part, StringComparer.Ordinal);
                // Its volumes as the server has them now (a deploy adds or moves them after it's made).
                container = (await deploys.ContainersAsync(app, ct)).FirstOrDefault(c => c.Vmid == container.Vmid) ?? container;
                await ReadAsync(wanted.Keys, async (part, content) =>
                {
                    var v = wanted[part];
                    if (container.Volumes.All(c => c.Path != v.Path))
                    {
                        said.Add($"{v.Path}: it has no volume there now, so the files saved from it stay out");
                        return;
                    }
                    await deploys.WriteFilesAsync(app, container.Vmid, Parent(v.Path), content, ct);
                    said.Add($"{v.Path}: its files are back");
                }, ct);
                await deploys.LetStartAsync(app, container.Vmid, ct);
                return string.Join("; ", said) + ". Its app starts now.";
            }
            case "redis" when saved.Redis is { } redis:
                await ReadAsync([redis.Part], (_, content) => deploys.WriteFilesAsync(app, container.Vmid, Parent(redis.Path), content, ct), ct);
                await deploys.LetStartAsync(app, container.Vmid, ct);
                return $"Its Redis's files are back in {redis.Path}; it starts now.";
            case "postgres" when saved.Postgres is { } dump && postgres is { } login:
            {
                ExecResult? r = null;
                IReadOnlyList<string> load = ["psql", "-X", "-q", "-v", "ON_ERROR_STOP=0", "-U", login.User, "-d", "postgres", "-f", "-"];
                var env = login.Password is { Length: > 0 } password ? new Dictionary<string, string> { ["PGPASSWORD"] = password } : null;
                await ReadAsync([dump.Part], async (_, content) => r = await deploys.ExecAsync(app, container.Vmid, load, env, content, Stream.Null, ct), ct);
                if (r is not { } done) throw new InvalidOperationException("Its Postgres's dump isn't in the file.");
                var errors = done.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase) && !l.Contains("already exists", StringComparison.OrdinalIgnoreCase)).ToList();
                if (!done.Ok)
                    throw new InvalidOperationException($"Loading its Postgres's dump failed (exit code {done.ExitCode.ToString(CultureInfo.InvariantCulture)}): {errors.FirstOrDefault() ?? "it said nothing"}");
                var loaded = errors.Count == 0 ? "Its Postgres's dump is loaded." : $"Its Postgres's dump is loaded; it said: {errors[0]}";
                return login.SavedDatabase is null ? loaded : loaded + " " + await RenameAsync(login, deploys, app, container, env, ct);
            }
            default:
                return "Nothing of it is in the backup.";
        }
    }

    // A copy's Postgres: the saved database its dump made takes the copy's own name (the empty one its container made goes
    // first), which is what the copy's variables point at; then what the saved role owns becomes the copy's role's, and the
    // saved role goes, as well as it can (a role left behind changes nothing the copy reaches). What was done, in a sentence.
    private static async Task<string> RenameAsync(Login login, IEngineDeploys deploys, ServerAppRef app, ServerContainer container,
        IReadOnlyDictionary<string, string>? env, CancellationToken ct)
    {
        string from = login.SavedDatabase!, role = login.SavedRole ?? from;
        var rename = $"DROP DATABASE IF EXISTS {Quoted(login.Database)};\nALTER DATABASE {Quoted(from)} RENAME TO {Quoted(login.Database)};\n"
            + $"ALTER DATABASE {Quoted(login.Database)} OWNER TO {Quoted(login.User)};\n";
        var r = await deploys.ExecAsync(app, container.Vmid, Psql(login, "postgres", stop: true), env, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(rename)), Stream.Null, ct);
        if (!r.Ok)
            throw new InvalidOperationException($"Its Postgres's dump is loaded, but its database {from} couldn't take the copy's own name {login.Database}: {Errors(r.StdErr).FirstOrDefault() ?? "it said nothing"}");
        if (role == login.User) return $"Its database {from} is now the copy's own {login.Database}.";
        var owned = $"REASSIGN OWNED BY {Quoted(role)} TO {Quoted(login.User)};\nDROP OWNED BY {Quoted(role)};\n";
        var tidy = await deploys.ExecAsync(app, container.Vmid, Psql(login, login.Database, stop: true), env, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(owned)), Stream.Null, ct);
        if (tidy.Ok)
            tidy = await deploys.ExecAsync(app, container.Vmid, Psql(login, "postgres", stop: true), env,
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(owned + $"DROP ROLE IF EXISTS {Quoted(role)};\n")), Stream.Null, ct);
        return $"Its database {from} is now the copy's own {login.Database}, its objects {login.User}'s"
            + (tidy.Ok ? $"; the saved role {role} is gone." : $"; the saved role {role} stays there ({Errors(tidy.StdErr).FirstOrDefault() ?? "it said nothing"}).");

        static IReadOnlyList<string> Psql(Login login, string database, bool stop) =>
            ["psql", "-X", "-q", "-v", stop ? "ON_ERROR_STOP=1" : "ON_ERROR_STOP=0", "-U", login.User, "-d", database, "-f", "-"];
    }

    // An identifier as SQL quotes it.
    private static string Quoted(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static IEnumerable<string> Errors(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase));

    // The parts named, each handed over as the file is read (once through it); one that isn't in the file is said.
    private async Task ReadAsync(IEnumerable<string> parts, Func<string, Stream, Task> each, CancellationToken ct)
    {
        var left = parts.ToHashSet(StringComparer.Ordinal);
        if (left.Count == 0) return;
        await using var file = open();
        using var reader = await BackupReader.OpenAsync(file, key, ct);
        while (left.Count > 0 && await reader.NextPartAsync(ct) is { } part)
            if (part.Kind is BackupPartKind.Volume or BackupPartKind.Dump && left.Remove(part.Name))
                await each(part.Name, part.Content);
        if (left.Count > 0) throw new InvalidOperationException("Some of its data isn't in the file: it's cut short, or not the file that was read.");
    }

    /// <summary>Where a path's archive goes back: the folder it's in (its entries start with its own name, as the save read them).</summary>
    internal static string Parent(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }
}
