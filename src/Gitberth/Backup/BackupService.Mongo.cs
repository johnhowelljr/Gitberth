using System.Globalization;
using System.Text;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Databases;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Backup;

// ---- A MongoDB server saved a database at a time (as a MySQL one is: MySqlApart) ----
public sealed partial class BackupService
{
    // What a save keeps of a MongoDB server it saves apart: the manifest's entry, its apps' users (part of the file), and the
    // passwords of the apps' users that dump their own databases (by database).
    private sealed record MongoSave(SavedDatabase Saved, string Users, IReadOnlyDictionary<string, string> Passwords);

    /// <summary>One app's user as a save keeps it, to make it again before its database comes back.</summary>
    internal sealed record SavedMongoUser(string Db, string User, string Password);

    /// <summary>
    /// Each MongoDB server's databases, read before the manifest says them (as its admin: their names only), each with who
    /// dumps it: its app's own user when Gitberth keeps it for an app (that user's name and password kept in the server's own
    /// part, to make it again on a restore), else the admin. Previews' databases are left out (previews are made again, never
    /// restored). A server that can't be read so is dumped whole, as its admin.
    /// </summary>
    private async Task<Dictionary<string, MongoSave>> MongoApartAsync(List<DatabasePlan> dumps, SaveJob job, CancellationToken ct)
    {
        var result = new Dictionary<string, MongoSave>(StringComparer.Ordinal);
        var servers = dumps.Where(d => d.Engine == "mongo").ToList();
        if (servers.Count == 0) return result;
        List<ManagedDatabase> rows;
        HashSet<int> previews;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MongoDb).ToListAsync(ct);
            previews = (await db.Apps.AsNoTracking().Where(a => a.ParentAppId != null).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        }
        foreach (var dump in servers)
        {
            job.Report("Reading the database servers", dump.Container);
            var output = new MemoryStream();
            var r = await _engine.ExecAsync(dump.Container, MongoScripts.Shell(MongoScripts.Names), BackupInventory.DumpEnv(dump), null, output, ct);
            var text = Encoding.UTF8.GetString(output.ToArray());
            if (MongoScripts.ParseNames(text) is not { } names)
            {
                logger.LogInformation("Save: {Server} is dumped whole: its databases couldn't be listed ({Why})", dump.Container,
                    MongoScripts.Scrub(MongoScripts.Error(text, r.StdErr) ?? "mongosh failed", dump.Password));
                continue;
            }
            var excluded = rows.Where(x => previews.Contains(x.AppId) && x.Server == dump.Container).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            var appRows = rows.Where(x => x.Server == dump.Container && !previews.Contains(x.AppId)).ToList();
            // Every database the server lists, and every app's even when it holds nothing yet (it comes to be with its first write).
            var all = names.Databases.Concat(appRows.Select(x => x.Name)).Where(n => !MongoScripts.SystemDatabases.Contains(n) && !excluded.Contains(n))
                .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var each = new List<SavedMongoDatabase>();
            var users = new List<SavedMongoUser>();
            var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
            var i = 0;
            foreach (var name in all)
            {
                i++;
                var row = appRows.FirstOrDefault(x => x.Name == name);
                var password = row is null || protector is null ? "" : protector.TryUnprotect(row.ProtectedPassword);
                var user = row is not null && MongoScripts.Plain(password) ? row.Role ?? row.Name : null;
                if (user is not null)
                {
                    passwords[name] = password;
                    users.Add(new SavedMongoUser(name, user, password));
                }
                each.Add(new SavedMongoDatabase(name, $"dump/{dump.Container}/{i.ToString(CultureInfo.InvariantCulture)}", user));
            }
            result[dump.Container] = new MongoSave(new SavedDatabase(dump.Container, dump.Engine, dump.User,
                "its apps' users, then mongodump --archive --gzip of each database as its app's own user", "dump/" + dump.Container, dump.DataVolumes)
            {
                MongoApart = each,
            }, JsonSerializer.Serialize(users), passwords);
        }
        return result;
    }

    // A MongoDB server a database at a time: its apps' users, then each database's archive, signed in as the manifest says.
    // One that holds nothing (an app's not written to yet) leaves its part empty.
    private async Task WriteMongoApartAsync(BackupWriter writer, DatabasePlan dump, MongoSave save, SaveJob job, CancellationToken ct)
    {
        await writer.WritePartAsync(BackupPartKind.Dump, save.Saved.Part, 0, new MemoryStream(Encoding.UTF8.GetBytes(save.Users)), ct);
        foreach (var db in save.Saved.MongoApart ?? [])
        {
            job.Report("Databases", $"database {dump.Container}: {db.Name}");
            await writer.WritePartAsync(BackupPartKind.Dump, db.Part, 0, async (sink, token) =>
            {
                ExecResult r;
                if (!db.ByAdmin && save.Passwords.TryGetValue(db.Name, out var password))
                    r = await _engine.ExecAsync(dump.Container, MongoScripts.Dump(gzip: true), MongoAdmin.DumpEnv(db.Name, db.DumpedAs!, password), null, sink, token);
                else
                    r = await _engine.ExecAsync(dump.Container, MongoScripts.DumpAsAdmin(gzip: true),
                        new Dictionary<string, string>(BackupInventory.DumpEnv(dump) ?? new Dictionary<string, string>(), StringComparer.Ordinal) { ["DB_NAME"] = db.Name }, null, sink, token);
                if (!r.Ok)
                    throw new BackupSaveException($"The dump of {db.Name} on {dump.Container} failed (exit code {r.ExitCode}): "
                                                  + MongoScripts.Scrub(MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? FirstLine(r.StdErr) ?? "it said nothing", dump.Password,
                                                      save.Passwords.GetValueOrDefault(db.Name)));
            }, ct);
        }
    }
}
