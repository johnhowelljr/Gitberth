using System.Globalization;
using System.IO.Pipelines;
using Gitberth.Docker;

namespace Gitberth.Databases;

/// <summary>
/// Gitberth's work on a MongoDB server, inside the server's own container (mongosh, mongodump and mongorestore through docker
/// exec), every value in the exec's environment (<see cref="MongoScripts"/>). The admin signs in only to make and drop
/// databases and users and to read their names and sizes: whatever reads or writes an app's own database (a count, a dump, a
/// restore, a copy) signs in as that database's own user, whose one role is readWrite on it, so nothing in it ever runs with
/// more than that user's rights, and a restore can't reach another database.
/// </summary>
/// <param name="streams">The engine's exec that streams (Docker's API), for a dump or a restore: the docker CLI's exec carries text only.</param>
internal sealed class MongoAdmin(IDockerCli docker, Func<Backup.IBackupEngine>? streams = null)
{
    private Task<ProcessResult> AdminAsync(MongoLogin login, string script, IReadOnlyDictionary<string, string>? env, CancellationToken ct) =>
        docker.ExecAsync(login.Container, MongoScripts.Shell(script), null, MongoScripts.AdminEnv(login, env), ct, maxCapture: 256 * 1024);

    private Backup.IBackupEngine Engine => streams?.Invoke() ?? throw new InvalidOperationException("Gitberth can't stream a dump in or out of a container here.");

    // What a script said went wrong, the admin's password masked should it be in it.
    private static string Why(ProcessResult r, MongoLogin login, string fallback = "mongosh failed") =>
        MongoScripts.Scrub(MongoScripts.Error(r.StdOut, r.ErrorText) ?? fallback, login.Password);

    /// <summary>Every database and user name on the server, and the databases its users are kept in.</summary>
    /// <exception cref="InvalidOperationException">mongosh failed: what it said.</exception>
    public async Task<HashSet<string>> NamesAsync(MongoLogin login, CancellationToken ct)
    {
        var r = await AdminAsync(login, MongoScripts.Names, null, ct);
        if (MongoScripts.ParseNames(r.StdOut) is not { } names) throw new InvalidOperationException($"Gitberth couldn't read the names on {login.Container}: {Why(r, login)}.");
        var all = new HashSet<string>(names.Databases, StringComparer.Ordinal);
        foreach (var (user, db) in names.Users)
        {
            all.Add(user);
            all.Add(db);
        }
        return all;
    }

    /// <summary>The app's user, kept in its database, with readWrite on it alone. Null when it's made, else why not.</summary>
    public async Task<string?> CreateAsync(MongoLogin login, string database, string user, string password, CancellationToken ct)
    {
        var r = await AdminAsync(login, MongoScripts.Create, new Dictionary<string, string> { ["GB_DB"] = database, ["GB_USER"] = user, ["GB_PASSWORD"] = password }, ct);
        return MongoScripts.Answer(r.StdOut) is not null ? null : $"{login.Container} refused the database {database}: {MongoScripts.Scrub(Why(r, login), password)}.";
    }

    /// <summary>The user made when it isn't there, its password and its one role set either way. Null when done, else why not.</summary>
    public async Task<string?> EnsureUserAsync(MongoLogin login, string database, string user, string password, CancellationToken ct)
    {
        var r = await AdminAsync(login, MongoScripts.EnsureUser, new Dictionary<string, string> { ["GB_DB"] = database, ["GB_USER"] = user, ["GB_PASSWORD"] = password }, ct);
        return MongoScripts.Answer(r.StdOut) is not null ? null : MongoScripts.Scrub(Why(r, login), password);
    }

    /// <summary>The database dropped, and its user with it. Null when they're gone, else why not.</summary>
    public async Task<string?> DropAsync(MongoLogin login, string database, string? user, CancellationToken ct)
    {
        var env = new Dictionary<string, string> { ["GB_DB"] = database };
        if (user is not null) env["GB_USER"] = user;
        var r = await AdminAsync(login, MongoScripts.Drop, env, ct);
        return MongoScripts.Answer(r.StdOut) is not null ? null : $"{login.Container} didn't drop {database}: {Why(r, login)}.";
    }

    /// <summary>The database emptied (dropped as the admin; its user stays). Null when done, else why not.</summary>
    public async Task<string?> RemakeAsync(MongoLogin login, string database)
    {
        var r = await AdminAsync(login, MongoScripts.Remake, new Dictionary<string, string> { ["GB_DB"] = database }, CancellationToken.None);
        return MongoScripts.Answer(r.StdOut) is not null ? null : Why(r, login);
    }

    /// <summary>Each database's size in bytes, and whether a user is kept in it; the ones that can't be read are left out.</summary>
    public async Task<Dictionary<string, (long Bytes, bool User)>> SizesAsync(MongoLogin login, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        if (databases.Count == 0) return new Dictionary<string, (long, bool)>(StringComparer.Ordinal);
        var r = await AdminAsync(login, MongoScripts.Sizes, new Dictionary<string, string> { ["GB_DBS"] = MongoScripts.NamesJson(databases) }, ct);
        return MongoScripts.ParseSizes(r.StdOut);
    }

    /// <summary>How many collections and views the database holds, asked as its own user; else why it couldn't be read.</summary>
    public async Task<(long? Count, string? Error)> CollectionsAsync(MongoLogin login, string database, string user, string password, CancellationToken ct)
    {
        var r = await docker.ExecAsync(login.Container, MongoScripts.Shell(MongoScripts.Collections), null, MongoScripts.UserEnv(database, user, password), ct, maxCapture: 16 * 1024);
        if (MongoScripts.ParseNumber(r.StdOut) is long count) return (count, null);
        return (null, MongoScripts.Scrub(MongoScripts.Error(r.StdOut, r.ErrorText) ?? "mongosh failed", password));
    }

    /// <summary>
    /// What the database holds now, as a gzipped archive, dumped as its own user and streamed out of the server's container:
    /// written beside <paramref name="file"/> first, given that name once the dump is done, never over a file that's there
    /// (then -2, -3…). (Where it's kept, null), else (null, why not).
    /// </summary>
    public async Task<(string? Kept, string? Error)> KeepAsync(MongoLogin login, string database, string user, string password, string file, CancellationToken ct)
    {
        var partial = file + ".partial";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Backup.ExecResult r;
            await using (var to = File.Create(partial))
                r = await Engine.ExecAsync(login.Container, MongoScripts.Dump(gzip: true), DumpEnv(database, user, password), null, to, ct);
            if (!r.Ok) return (null, $"mongodump failed: {MongoScripts.Scrub(MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}", password)}");
            if (new FileInfo(partial).Length == 0) return (null, "mongodump wrote nothing");
            for (var n = 1; ; n++)
            {
                var kept = n == 1 ? file : KeptName(file, n);
                if (File.Exists(kept)) continue;
                try
                {
                    File.Move(partial, kept, overwrite: false);
                    return (kept, null);
                }
                catch (IOException) when (File.Exists(kept))
                {
                    // Taken meanwhile: the next name.
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.Message.TrimEnd('.'));
        }
        finally
        {
            try
            {
                File.Delete(partial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left beside the kept ones.
            }
        }
    }

    // shop-20261220T120000Z.archive.gz, then shop-20261220T120000Z-2.archive.gz…
    private static string KeptName(string file, int n)
    {
        var name = Path.GetFileName(file);
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = dot < 0 ? name : name[..dot];
        var ending = dot < 0 ? "" : name[dot..];
        return Path.Combine(Path.GetDirectoryName(file)!, $"{stem}-{n.ToString(CultureInfo.InvariantCulture)}{ending}");
    }

    /// <summary>A dump's environment as an app's user: its database, name and password, the password in the tool's config.</summary>
    internal static Dictionary<string, string> DumpEnv(string database, string user, string password)
    {
        var env = MongoScripts.UserEnv(database, user, password);
        env[MongoScripts.ConfigVariable] = MongoScripts.PasswordConfig(password);
        return env;
    }

    /// <summary>A restore's environment as an app's user, the archive's database (<paramref name="from"/>) named for --nsInclude.</summary>
    internal static Dictionary<string, string> RestoreEnv(string database, string user, string password, string from)
    {
        var env = DumpEnv(database, user, password);
        env["FROM_NS"] = MongoScripts.Namespaces(from);
        return env;
    }

    /// <summary>
    /// One database's data into another on the same server, each signed in as its own user (never the admin): the dump of
    /// <paramref name="from"/> as its user, streamed into a restore as <paramref name="to"/>'s user that takes only that
    /// database's collections and renames them into its own.
    /// </summary>
    public Task<CopyResult> CopyAsync(MongoLogin login, (string Database, string User, string Password) from, (string Database, string User, string Password) to, CancellationToken ct) =>
        PipeAsync(login, MongoScripts.Dump(gzip: false), DumpEnv(from.Database, from.User, from.Password), from.Database, to, null, ct);

    /// <summary>
    /// Import data's source asked from inside the server's container (its connection string in the exec's environment only,
    /// 15 seconds to answer): its version and how many collections its user sees; else why it couldn't be asked, its password masked.
    /// </summary>
    public async Task<(string? Version, IReadOnlyList<string> Databases, long Collections, string? Error)> SourceVersionAsync(MongoLogin login, MongoSource source, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SOURCE_URI"] = WithTimeouts(source.Uri), ["SOURCE_DB"] = source.Database };
        var r = await docker.ExecAsync(login.Container, MongoScripts.Shell(MongoScripts.SourceProbe), null, env, ct, maxCapture: 16 * 1024);
        if (MongoScripts.ParseSourceProbe(r.StdOut) is { } answer) return (answer.Version, answer.Databases, answer.Collections, null);
        return (null, [], 0, Scrub(MongoScripts.Error(r.StdOut, r.ErrorText) ?? $"mongosh failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})", source));
    }

    // The connection string with 15 seconds to find a server and to connect, unless it says its own.
    internal static string WithTimeouts(string uri)
    {
        var text = uri.Trim();
        var hash = text.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0) text = text[..hash];
        var extra = new List<string>();
        if (!text.Contains("serverSelectionTimeoutMS=", StringComparison.OrdinalIgnoreCase)) extra.Add("serverSelectionTimeoutMS=15000");
        if (!text.Contains("connectTimeoutMS=", StringComparison.OrdinalIgnoreCase)) extra.Add("connectTimeoutMS=15000");
        if (extra.Count == 0) return text;
        var query = text.IndexOf('?', StringComparison.Ordinal);
        if (query < 0)
        {
            // mongodb://host or mongodb://host/db: the options go after the path's slash.
            var afterScheme = text.IndexOf("://", StringComparison.Ordinal) + 3;
            return text.IndexOf('/', afterScheme) < 0 ? $"{text}/?{string.Join('&', extra)}" : $"{text}?{string.Join('&', extra)}";
        }
        return text + (text.EndsWith('?') || text.EndsWith('&') ? "" : "&") + string.Join('&', extra);
    }

    /// <summary>
    /// The import's source copied into the database: mongodump reads the source from inside the server's container (its whole
    /// connection string in its config, through the exec's environment), and mongorestore writes it signed in as the
    /// database's own user, taking only the source database's collections, renamed into the app's.
    /// </summary>
    public Task<CopyResult> ImportAsync(MongoLogin login, MongoSource source, string database, string user, string password, CancellationToken ct) =>
        PipeAsync(login, MongoScripts.SourceDump(), new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MongoScripts.ConfigVariable] = MongoScripts.UriConfig(source.Uri), ["SOURCE_DB"] = source.Database,
            }, source.Database, (database, user, password), source, ct);

    // A dump made in the server's container streamed into a restore signed in as the target's user.
    private async Task<CopyResult> PipeAsync(MongoLogin login, IReadOnlyList<string> dump, IReadOnlyDictionary<string, string> dumpEnv, string fromDatabase,
        (string Database, string User, string Password) to, MongoSource? source, CancellationToken ct)
    {
        if (!MongoScripts.Plain(to.Password)) return new CopyResult(false, [], "the database's password isn't one Gitberth made");
        var engine = Engine;
        var pipe = new Pipe();
        var dumping = Task.Run(async () =>
        {
            try
            {
                await using var output = pipe.Writer.AsStream();
                return await engine.ExecAsync(login.Container, dump, dumpEnv, null, output, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await pipe.Writer.CompleteAsync(ex);
                return new Backup.ExecResult(1, ex.Message);
            }
        }, CancellationToken.None);
        Backup.ExecResult restored;
        try
        {
            await using var input = pipe.Reader.AsStream();
            restored = await engine.ExecAsync(login.Container, MongoScripts.Restore(gzip: false), RestoreEnv(to.Database, to.User, to.Password, fromDatabase), input, Stream.Null, ct);
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
        }
        var dumped = await dumping;
        string Clean(string text) => MongoScripts.Scrub(source is null ? text : Scrub(text, source), to.Password);
        if (!dumped.Ok)
            return new CopyResult(false, [], $"mongodump stopped: {Clean(MongoScripts.Errors(dumped.StdErr).FirstOrDefault() ?? $"exit code {dumped.ExitCode.ToString(CultureInfo.InvariantCulture)}")}");
        if (!restored.Ok)
            return new CopyResult(false, [], $"mongorestore stopped: {Clean(MongoScripts.Errors(restored.StdErr).FirstOrDefault() ?? $"exit code {restored.ExitCode.ToString(CultureInfo.InvariantCulture)}")}");
        return new CopyResult(true, Warnings(restored.StdErr).Select(Clean).ToList(), null);
    }

    // What a restore that worked said it left out: documents it couldn't write.
    internal static IReadOnlyList<string> Warnings(string stderr) =>
        MongoScripts.FailedDocuments(stderr) is var failed and > 0
            ? [$"{failed.ToString(CultureInfo.InvariantCulture)} document{(failed == 1 ? "" : "s")} couldn't be written ({MongoScripts.Errors(stderr).FirstOrDefault() ?? "see the server's log"})"]
            : [];

    /// <summary>
    /// An uploaded archive (mongodump --archive, gzipped or not) restored into the database as its own user: only the
    /// collections of <paramref name="from"/> (the one database the archive holds besides the server's own) are taken, renamed
    /// into the app's database. A file that couldn't be read whole is an error.
    /// </summary>
    public async Task<CopyResult> LoadArchiveAsync(MongoLogin login, string database, string user, string password, string from, bool gzip, Stream archive, CancellationToken ct)
    {
        if (!MongoScripts.Plain(password)) return new CopyResult(false, [], "the database's password isn't one Gitberth made");
        await using var input = new DumpFiles.Watched(archive);
        var r = await Engine.ExecAsync(login.Container, MongoScripts.Restore(gzip), RestoreEnv(database, user, password, from), input, Stream.Null, ct);
        if (input.Failed is { } unread)
            return new CopyResult(false, [], $"the file couldn't be read to its end ({unread.Message.TrimEnd('.')}): part of it may have gone in");
        if (!r.Ok)
            return new CopyResult(false, [], MongoScripts.Scrub(MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? $"mongorestore failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)})", password));
        return new CopyResult(true, Warnings(r.StdErr).Select(w => MongoScripts.Scrub(w, password)).ToList(), null);
    }

    /// <summary>The text with the source's password masked wherever it's in it, and its whole connection string too.</summary>
    internal static string Scrub(string text, MongoSource source)
    {
        text = text.Replace(source.Uri, Security.Masking.Mask, StringComparison.Ordinal);
        if (source.Password is { Length: >= 4 } password)
        {
            text = text.Replace(password, Security.Masking.Mask, StringComparison.Ordinal);
            text = text.Replace(Uri.EscapeDataString(password), Security.Masking.Mask, StringComparison.Ordinal);
        }
        return text;
    }
}
