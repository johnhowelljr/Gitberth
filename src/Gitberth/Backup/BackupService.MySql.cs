using System.Globalization;
using System.Text;
using Gitberth.Data;
using Gitberth.Databases;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Backup;

// ---- A MySQL or MariaDB server saved a database at a time (as a Postgres one is: PostgresApart) ----
public sealed partial class BackupService
{
    // What a save keeps of a MySQL server it saves apart: the manifest's entry, its accounts' script (part of the file), what
    // it is, and the passwords of the apps' users that dump their own databases (by database).
    private sealed record MySqlSave(SavedDatabase Saved, string Accounts, DatabaseKind Kind, IReadOnlyDictionary<string, string> Passwords);

    // The client as root whichever server it is: mariadb where there's one, else mysql.
    private static readonly IReadOnlyList<string> AnyClient =
        ["sh", "-c", "if command -v mariadb >/dev/null 2>&1; then exec mariadb \"$@\"; else exec mysql \"$@\"; fi", "sh", "-uroot", "-N", "-B", "-r"];

    /// <summary>
    /// Each MySQL or MariaDB server's databases, read before the manifest says them: its accounts (SHOW CREATE USER and SHOW
    /// GRANTS of each but the server's own, as root: accounts hold no code), and each database with who dumps it, its app's
    /// own user when Gitberth keeps it for an app (with that user's password), else root. Previews' databases are left out
    /// (previews are made again, never restored). A server that can't be read so is dumped whole, as before.
    /// </summary>
    private async Task<Dictionary<string, MySqlSave>> MySqlApartAsync(List<DatabasePlan> dumps, SaveJob job, CancellationToken ct)
    {
        var result = new Dictionary<string, MySqlSave>(StringComparer.Ordinal);
        var servers = dumps.Where(d => d.Engine == "mysql").ToList();
        if (servers.Count == 0) return result;
        List<ManagedDatabase> rows;
        HashSet<int> previews;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MySql || d.Kind == DatabaseKind.MariaDb).ToListAsync(ct);
            previews = (await db.Apps.AsNoTracking().Where(a => a.ParentAppId != null).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        }
        foreach (var dump in servers)
        {
            job.Report("Reading the database servers", dump.Container);
            var env = BackupInventory.DumpEnv(dump);
            var (ok, version, error) = await MyAsync(dump.Container, AnyClient, env, "SELECT VERSION();\n", ct);
            if (!ok)
            {
                logger.LogInformation("Save: {Server} is dumped whole: its version couldn't be read ({Why})", dump.Container, error);
                continue;
            }
            var kind = version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? DatabaseKind.MariaDb : DatabaseKind.MySql;
            var excluded = rows.Where(r => previews.Contains(r.AppId) && r.Server == dump.Container).Select(r => r.Name).ToList();
            var (listed, names, why) = await MyAsync(dump.Container, MySqlSql.AsRoot(kind), env, MySqlSql.Databases(excluded), ct);
            var (read, accounts, _) = listed ? await MyAsync(dump.Container, MySqlSql.AsRoot(kind), env, MySqlSql.Accounts, ct) : (false, "", "");
            if (!listed || !read)
            {
                logger.LogInformation("Save: {Server} is dumped whole: its databases or accounts couldn't be listed ({Why})", dump.Container, why);
                continue;
            }
            var list = MySqlSql.ParseAccounts(accounts);
            var script = "";
            if (list.Count > 0)
            {
                var (shown, text, problem) = await MyAsync(dump.Container, MySqlSql.AsRoot(kind), env, MySqlSql.ShowAccounts(kind, list), ct);
                if (!shown)
                {
                    logger.LogInformation("Save: {Server} is dumped whole: its accounts couldn't be read ({Why})", dump.Container, problem);
                    continue;
                }
                script = MySqlSql.AccountsScript(text);
            }
            var each = new List<SavedMySqlDatabase>();
            var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
            var i = 0;
            foreach (var name in names.Split('\n').Select(n => n.TrimEnd('\r')).Where(n => n.Length > 0))
            {
                i++;
                var row = rows.FirstOrDefault(r => r.Server == dump.Container && r.Name == name && !previews.Contains(r.AppId));
                var password = row is null || protector is null ? "" : protector.TryUnprotect(row.ProtectedPassword);
                var user = row is not null && password.Length > 0 ? row.Role ?? row.Name : null;
                if (user is not null) passwords[name] = password;
                each.Add(new SavedMySqlDatabase(name, $"dump/{dump.Container}/{i.ToString(CultureInfo.InvariantCulture)}", user ?? "root"));
            }
            result[dump.Container] = new MySqlSave(new SavedDatabase(dump.Container, dump.Engine, dump.User,
                $"its accounts (SHOW CREATE USER, SHOW GRANTS), then {MySqlSql.DumpTool(kind)} of each database as its app's own user", "dump/" + dump.Container, dump.DataVolumes)
            {
                MySqlApart = each,
            }, script, kind, passwords);
        }
        return result;
    }

    // A MySQL server a database at a time: its accounts' script, then each database's dump, signed in as the manifest says.
    // One dropped since the save read it leaves its part empty, and the save says so.
    private async Task WriteMySqlApartAsync(BackupWriter writer, DatabasePlan dump, MySqlSave save, SaveJob job, CancellationToken ct)
    {
        await writer.WritePartAsync(BackupPartKind.Dump, save.Saved.Part, 0, new MemoryStream(Encoding.UTF8.GetBytes(save.Accounts)), ct);
        foreach (var db in save.Saved.MySqlApart ?? [])
        {
            job.Report("Databases", $"database {dump.Container}: {db.Name}");
            var gone = false;
            await writer.WritePartAsync(BackupPartKind.Dump, db.Part, 0, async (sink, token) =>
            {
                var counted = new CountingStream(sink);
                Gitberth.Backup.ExecResult r;
                if (!db.ByRoot && save.Passwords.TryGetValue(db.Name, out var password))
                {
                    r = await _engine.ExecAsync(dump.Container, MySqlSql.Dump(save.Kind), MySqlAdmin.UserEnv(db.Name, db.DumpedAs, password), null, counted, token);
                    // Its user may read less than it did (a right taken away by hand): root dumps it then, while nothing of it is
                    // written yet. It's still loaded back as its user.
                    if (!r.Ok && counted.Written == 0 && !Unknown(r.StdErr))
                    {
                        logger.LogInformation("Save: {Database} on {Server} is dumped as root: its user's dump stopped ({Why})", db.Name, dump.Container, MySqlSql.Errors(r.StdErr).FirstOrDefault());
                        job.Notes.Add($"{db.Name} on {dump.Container} was dumped as root: its user {db.DumpedAs} couldn't dump it ({MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? "it said nothing"}). It's loaded back as its user all the same.");
                        r = await _engine.ExecAsync(dump.Container, MySqlSql.DumpAsRoot(save.Kind), RootEnv(dump, db.Name), null, counted, token);
                    }
                }
                else r = await _engine.ExecAsync(dump.Container, MySqlSql.DumpAsRoot(save.Kind), RootEnv(dump, db.Name), null, counted, token);
                if (r.Ok) return;
                if (counted.Written == 0 && Unknown(r.StdErr))
                {
                    gone = true;
                    return;
                }
                throw new BackupSaveException($"The dump of {db.Name} on {dump.Container} failed (exit code {r.ExitCode}): {MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? FirstLine(r.StdErr) ?? "it said nothing"}");
            }, ct);
            if (gone) job.Notes.Add($"The database {db.Name} on {dump.Container} was dropped while the save ran, so it isn't in the file.");
        }
    }

    // The dump tool's word for a database that isn't there (any more).
    private static bool Unknown(string stderr) => stderr.Contains("Unknown database", StringComparison.OrdinalIgnoreCase) || stderr.Contains("1049", StringComparison.Ordinal);

    // Root's environment for a dump of one database: its password, and the database's name.
    private static Dictionary<string, string> RootEnv(DatabasePlan dump, string database) =>
        new(BackupInventory.DumpEnv(dump) ?? new Dictionary<string, string>(), StringComparer.Ordinal) { ["DB_NAME"] = database };

    // The client as root, the script on its standard input: whether it worked, what it printed, and the first thing it said.
    private async Task<(bool Ok, string Output, string Error)> MyAsync(string container, IReadOnlyList<string> client, IReadOnlyDictionary<string, string>? env, string sql,
        CancellationToken ct)
    {
        var output = new MemoryStream();
        var r = await _engine.ExecAsync(container, client, env, new MemoryStream(Encoding.UTF8.GetBytes(sql)), output, ct);
        return (r.Ok, Encoding.UTF8.GetString(output.ToArray()), MySqlSql.Errors(r.StdErr).FirstOrDefault() ?? FirstLine(r.StdErr) ?? "");
    }
}
