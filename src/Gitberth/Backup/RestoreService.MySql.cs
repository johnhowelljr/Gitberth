using System.Globalization;
using System.Text;
using Gitberth.Data;
using Gitberth.Databases;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Backup;

// ---- A MySQL or MariaDB server's dump loaded back a database at a time, each with only its app's user's rights ----
public sealed partial class RestoreService
{
    // The client as root on a restored server whichever it is (mariadb where there's one), the script on its standard input.
    private static IReadOnlyList<string> AnyRootClient(bool each) =>
        ["sh", "-c", "if command -v mariadb >/dev/null 2>&1; then exec mariadb \"$@\"; else exec mysql \"$@\"; fi", "sh", "-uroot", "-N", "-B", "-r",
            .. each ? new[] { "--force" } : []];

    // Which a server is, asked as root: MariaDB when its version says so.
    private async Task<DatabaseKind> MySqlKindAsync(DatabasePlan server, CancellationToken ct)
    {
        var version = await MyRootAsync(server, "SELECT VERSION();\n", ct);
        return version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? DatabaseKind.MariaDb : DatabaseKind.MySql;
    }

    // The client as root, stopping at the first error: what it printed; it throws with what it said when it failed.
    private async Task<string> MyRootAsync(DatabasePlan server, string sql, CancellationToken ct, bool each = false)
    {
        var output = new MemoryStream();
        var r = await _engine.ExecAsync(server.Container, AnyRootClient(each), BackupInventory.DumpEnv(server), new MemoryStream(Encoding.UTF8.GetBytes(sql)), output, ct);
        if (!r.Ok && !each)
            throw new InvalidOperationException($"{server.Container} refused it: {MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? FirstLine(r.StdErr) ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>
    /// A MySQL or MariaDB server saved apart, into the server just made (or here already): its accounts first, as root (each
    /// made when it isn't there, with its saved password, and its grants: accounts hold no code); then each database from its
    /// own part, in the file's order: one an app's user dumped is loaded as that user (its password set to one of the
    /// restore's own for the while), in the client's binary mode through <see cref="MySqlDumpFilter"/>, so nothing in it runs
    /// with more than that user's rights and it can't reach another app's database; one root dumped (no app's) as root. A
    /// database here already that holds tables is left as it is. Last, the accounts again: each saved password back. One
    /// database that fails doesn't stop the others: the step fails after them, naming it.
    /// </summary>
    private async Task<string> LoadMySqlApartAsync(DatabasePlan server, SavedDatabase saved, IReadOnlyList<SavedMySqlDatabase> apart, BackupKey key, CancellationToken ct)
    {
        var byPart = apart.ToDictionary(d => d.Part, StringComparer.Ordinal);
        var said = new List<string>();
        var failed = new List<string>();
        byte[]? accounts = null;
        DatabaseKind kind = DatabaseKind.MySql;
        HashSet<string> here = [];
        await using (var file = OpenUpload())
        using (var reader = await BackupReader.OpenAsync(file, key, ct))
        {
            while (await reader.NextPartAsync(ct) is { } part)
            {
                if (part.Kind != BackupPartKind.Dump) continue;
                if (part.Name == saved.Part)
                {
                    var bytes = new MemoryStream();
                    await part.Content.CopyToAsync(bytes, ct);
                    accounts = bytes.ToArray();
                    kind = await MySqlKindAsync(server, ct);
                    await MyRootAsync(server, Encoding.UTF8.GetString(accounts), ct, each: true);
                    here = MySqlSql.ParseNames(await MyRootAsync(server, MySqlSql.Names, ct)).Databases;
                    continue;
                }
                if (!byPart.Remove(part.Name, out var db)) continue;
                if (accounts is null) throw new InvalidOperationException("Its accounts aren't in the file before its databases.");
                try
                {
                    var (read, dump) = await PeekAsync(part.Content, ct);
                    said.Add(read == 0 ? $"{db.Name} was dropped while the backup was saved: it isn't in the file." : await RestoreMySqlPartAsync(server, kind, db, dump, here, ct));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    failed.Add($"{db.Name}: {OneLine(ex)}");
                    _logger.LogWarning(ex, "Restoring the database {Database} on {Server} failed", db.Name, server.Container);
                }
            }
        }
        if (accounts is null) throw new InvalidOperationException("Its dump isn't in the file.");
        // Each saved password back (a user loaded its database with the restore's own for the while).
        await MyRootAsync(server, Encoding.UTF8.GetString(accounts), CancellationToken.None, each: true);
        failed.AddRange(byPart.Values.Select(d => $"{d.Name}: its dump isn't in the file."));
        var text = "its databases restored a database at a time" + (said.Count > 0 ? ". " + string.Join(" ", said) : ".");
        if (failed.Count > 0) throw new InvalidOperationException($"{string.Join(" ", failed)} The rest: {text}");
        return text;
    }

    // One saved database into the server: made (when it isn't there, or is empty), then loaded as its app's user, or as root
    // for one root dumped.
    private async Task<string> RestoreMySqlPartAsync(DatabasePlan server, DatabaseKind kind, SavedMySqlDatabase db, Stream dump, HashSet<string> here, CancellationToken ct)
    {
        if (here.Contains(db.Name))
        {
            var tables = MySqlSql.ParseNumber(await MyRootAsync(server, $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = {MySqlSql.Literal(db.Name)};\n", ct));
            if (tables is not 0) return $"{db.Name} holds tables here already: it's left as it is.";
        }
        await MyRootAsync(server, MySqlSql.CreateDatabase(db.Name), ct);
        here.Add(db.Name);
        Gitberth.Backup.ExecResult r;
        MySqlDumpFilter? filter = null;
        if (db.ByRoot)
            r = await _engine.ExecAsync(server.Container, MySqlSql.LoadAsRoot(kind),
                new Dictionary<string, string>(BackupInventory.DumpEnv(server) ?? new Dictionary<string, string>(), StringComparer.Ordinal) { ["DB_NAME"] = db.Name }, dump, Stream.Null, ct);
        else
        {
            // Its user signs in with a password of the restore's own for the while: the saved one goes back with the accounts.
            var password = DatabaseService.NewPassword();
            Log.Secret(password);
            await MyRootAsync(server, MySqlSql.SetPassword(db.DumpedAs, db.Host, password), ct);
            filter = new MySqlDumpFilter(dump);
            r = await _engine.ExecAsync(server.Container, MySqlSql.Load(kind), MySqlAdmin.UserEnv(db.Name, db.DumpedAs, password), filter, Stream.Null, ct);
        }
        if (MySqlSql.Fatal(r.StdErr)) throw new InvalidOperationException($"its load failed: {MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? "the client couldn't sign in"}");
        var problems = MySqlSql.Errors(r.StdErr).Take(2).ToList();
        if (filter?.Said() is { } left && filter.LeftOutCount > 0) problems.Insert(0, left.TrimEnd('.'));
        return (db.ByRoot ? $"{db.Name}: restored" : $"{db.Name}: restored with {db.DumpedAs}'s rights") + (problems.Count > 0 ? $"; it said: {string.Join("; ", problems)}." : ".");
    }

    // ---- One app's MySQL database out of its server's saved parts (a pick) ----

    /// <summary>
    /// A picked app's MySQL or MariaDB database, from its own part of a backup that saved its server apart, into the server
    /// here (running): as saved (Restore, Replace: its name, user and password) or as the copy's own (Copy: a database and user
    /// named after it, a new password). Its user is made when it isn't there (its password set either way) with every right on
    /// its database and none beyond; what the database holds here is kept first in a file of Gitberth's data folder, and the
    /// database made again empty; then its dump is loaded as its user, in the client's binary mode, through
    /// <see cref="MySqlDumpFilter"/>: never as root, and never into another app's database.
    /// </summary>
    private async Task<string> PickMySqlDatabaseAsync(PickPlan plan, ManagedDatabase saved, BackupManifest manifest, BackupKey key, CancellationToken ct)
    {
        if (await _engine.InspectContainerAsync(saved.Server, ct) is not { } live || !BackupInventory.Running(live))
            throw new InvalidOperationException($"Its database server {saved.Server} isn't running here: restore or start it first.");
        var dump = manifest.Databases.FirstOrDefault(d => d.Container == saved.Server)
            ?? throw new InvalidOperationException($"The backup has no dump of {saved.Server}, so its database can't come back.");
        var part = dump.MySqlApart is { } apart
            ? apart.FirstOrDefault(d => d.Name == saved.Name) ?? throw new InvalidOperationException($"The backup has no dump of {saved.Name} on {saved.Server}, so it can't come back.")
            : throw new InvalidOperationException($"The backup saved {saved.Server} whole, before its databases were saved one at a time: restore {saved.Server} itself from it, then take {saved.Name} from there.");
        var login = BackupInventory.DatabasePlanOf(live, await _engine.InspectImageAsync(BackupInventory.Str(live, "Image"), ct), [])
            ?? throw new InvalidOperationException($"{saved.Server} isn't a MySQL or MariaDB server here.");
        if (login.Engine != "mysql") throw new InvalidOperationException($"{saved.Server} isn't a MySQL or MariaDB server here.");
        var kind = await MySqlKindAsync(login, ct);
        var (databases, users) = MySqlSql.ParseNames(await MyRootAsync(login, MySqlSql.Names, ct));

        string name, user, password;
        if (plan.Pick.Action == RestoreAction.Copy)
        {
            var taken = databases.Concat(users).Concat(MySqlSql.SystemDatabases).ToHashSet(StringComparer.OrdinalIgnoreCase);
            name = user = DatabaseNames.ForApp(plan.Slug, taken, MySqlSql.MaxName);
            password = DatabaseService.NewPassword();
        }
        else
        {
            name = saved.Name;
            user = saved.Role ?? saved.Name;
            password = _protector!.TryUnprotect(saved.ProtectedPassword);
            if (password.Length == 0) password = DatabaseService.NewPassword();
        }
        Log.Secret(password);
        // A grant the user has on its database's name as a pattern (an older Gitberth's) goes as its own is given.
        var granted = MySqlSql.ParseDatabaseGrants(await MyRootAsync(login, MySqlSql.DatabaseGrants([user]), ct)).Select(g => g.Database).ToList();
        await MyRootAsync(login, MySqlSql.EnsureUser(name, user, password, granted), ct);

        // What's here under its name is kept first (dumped as its user), then the database is made again, empty.
        string? kept = null;
        if (databases.Contains(name))
        {
            var tables = MySqlSql.ParseNumber(await MyRootAsync(login, $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = {MySqlSql.Literal(name)};\n", ct));
            if (tables is not 0)
            {
                var file = Path.Combine(_options.DataDir, "dumps", KeptName(saved.Server), $"{KeptName(name)}-before-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.sql");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                Gitberth.Backup.ExecResult r;
                await using (var to = File.Create(file))
                    r = await _engine.ExecAsync(login.Container, MySqlSql.Dump(kind), MySqlAdmin.UserEnv(name, user, password), null, to, ct);
                if (!r.Ok)
                {
                    TryDelete(file);
                    throw new InvalidOperationException($"what {name} holds here couldn't be kept first ({MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? "the dump failed"}), so it wasn't restored");
                }
                kept = file;
            }
            await MyRootAsync(login, MySqlSql.Remake(name), ct);
        }
        else await MyRootAsync(login, MySqlSql.CreateDatabase(name), ct);

        await using (var file = OpenUpload())
        using (var reader = await BackupReader.OpenAsync(file, key, ct))
        {
            var loaded = false;
            while (!loaded && await reader.NextPartAsync(ct) is { } p)
            {
                if (p.Kind != BackupPartKind.Dump || p.Name != part.Part) continue;
                var (read, content) = await PeekAsync(p.Content, ct);
                if (read == 0) throw new InvalidOperationException($"{part.Name} was dropped while the backup was saved, so it isn't in the file.");
                await using var filter = new MySqlDumpFilter(content);
                var r = await _engine.ExecAsync(login.Container, MySqlSql.Load(kind), MySqlAdmin.UserEnv(name, user, password), filter, Stream.Null, ct);
                if (MySqlSql.Fatal(r.StdErr)) throw new InvalidOperationException($"Restoring {name} failed: {MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? "the client couldn't sign in"}");
                foreach (var problem in MySqlSql.Errors(r.StdErr).Take(3)) Log.Line($"{plan.Name}: loading {name} said: {problem}");
                loaded = true;
            }
            if (!loaded) throw new InvalidOperationException($"{part.Name}'s dump isn't in the file.");
        }
        if (kept is not null) Log.Line($"{plan.Name}: what {name} held here is kept in {kept} (Gitberth's data folder) until you delete it.");
        plan.Databases.Add(new ManagedDatabase
        {
            Kind = saved.Kind, Server = saved.Server, Name = name, Role = user, Variable = saved.Variable, Created = true,
            ProtectedPassword = _protector!.Protect(password),
        });
        return $"{name}: restored from {saved.Server}'s dump with {user}'s rights" + (kept is not null ? $" (what it held here is kept in {kept})." : ".");
    }

    // A name as a file's: anything but letters, digits, '-', '_' and '.' an '_'.
    private static string KeptName(string name)
    {
        var text = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('.');
        return text.Length == 0 ? "_" : text;
    }
}
