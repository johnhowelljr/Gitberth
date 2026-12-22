using System.Globalization;
using System.Text;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Databases;

namespace Gitberth.Backup;

// ---- A MongoDB server's archives restored a database at a time, each with only its app's user's rights ----
public sealed partial class RestoreService
{
    // A script as the server's admin (its sign-in from its own settings), with more of the environment; what it printed, or
    // it throws with what it said.
    private async Task<string> MongoAdminAsync(DatabasePlan server, string script, IReadOnlyDictionary<string, string>? more, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(BackupInventory.DumpEnv(server) ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (k, v) in more ?? new Dictionary<string, string>()) env[k] = v;
        var output = new MemoryStream();
        var r = await _engine.ExecAsync(server.Container, MongoScripts.Shell(script), env, null, output, ct);
        var text = Encoding.UTF8.GetString(output.ToArray());
        if (MongoScripts.Answer(text) is null)
            throw new InvalidOperationException($"{server.Container} refused it: {MongoScripts.Scrub(MongoScripts.Error(text, r.StdErr) ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}", server.Password)}");
        return text;
    }

    // How many collections and views a database holds here, asked as the admin.
    private async Task<long> MongoCollectionsAsync(DatabasePlan server, string database, CancellationToken ct)
    {
        const string script = "const c = gbAdmin();\ngbOut(c.getDB(process.env.GB_DB).getCollectionNames().filter(n => !n.startsWith('system.')).length);";
        return MongoScripts.ParseNumber(await MongoAdminAsync(server, script, new Dictionary<string, string> { ["GB_DB"] = database }, ct)) ?? 0;
    }

    /// <summary>
    /// A MongoDB server saved apart, into the server just made (or here already): its apps' users first, as the admin (each
    /// made when it isn't there, with its saved password and readWrite on its own database alone: users hold no data); then
    /// each database from its own archive, in the file's order: one an app's user dumped is restored as that user, taking only
    /// that database's collections, so nothing in it runs with more than that user's rights and it can't reach another app's
    /// database; one the admin dumped (no app's) as the admin. A database here already that holds collections is left as it
    /// is. One database that fails doesn't stop the others: the step fails after them, naming it.
    /// </summary>
    private async Task<string> LoadMongoApartAsync(DatabasePlan server, SavedDatabase saved, IReadOnlyList<SavedMongoDatabase> apart, BackupKey key, CancellationToken ct)
    {
        var byPart = apart.ToDictionary(d => d.Part, StringComparer.Ordinal);
        var said = new List<string>();
        var failed = new List<string>();
        Dictionary<string, BackupService.SavedMongoUser>? users = null;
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
                    users = (JsonSerializer.Deserialize<List<BackupService.SavedMongoUser>>(bytes.ToArray()) ?? []).ToDictionary(u => u.Db, StringComparer.Ordinal);
                    foreach (var u in users.Values)
                    {
                        Log.Secret(u.Password);
                        await MongoAdminAsync(server, MongoScripts.EnsureUser, new Dictionary<string, string> { ["GB_DB"] = u.Db, ["GB_USER"] = u.User, ["GB_PASSWORD"] = u.Password }, ct);
                    }
                    continue;
                }
                if (!byPart.Remove(part.Name, out var db)) continue;
                if (users is null) throw new InvalidOperationException("Its users aren't in the file before its databases.");
                try
                {
                    var (read, archive) = await PeekAsync(part.Content, ct);
                    said.Add(read == 0 ? $"{db.Name} held nothing when the backup was saved." : await RestoreMongoPartAsync(server, db, users.GetValueOrDefault(db.Name), archive, ct));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    failed.Add($"{db.Name}: {OneLine(ex)}");
                    _logger.LogWarning(ex, "Restoring the database {Database} on {Server} failed", db.Name, server.Container);
                }
            }
        }
        if (users is null) throw new InvalidOperationException("Its dump isn't in the file.");
        failed.AddRange(byPart.Values.Select(d => $"{d.Name}: its archive isn't in the file."));
        var text = "its databases restored a database at a time" + (said.Count > 0 ? ". " + string.Join(" ", said) : ".");
        if (failed.Count > 0) throw new InvalidOperationException($"{string.Join(" ", failed)} The rest: {text}");
        return text;
    }

    // One saved database into the server, restored as its app's user (or as the admin for one the admin dumped).
    private async Task<string> RestoreMongoPartAsync(DatabasePlan server, SavedMongoDatabase db, BackupService.SavedMongoUser? user, Stream archive, CancellationToken ct)
    {
        if (await MongoCollectionsAsync(server, db.Name, ct) > 0) return $"{db.Name} holds collections here already: it's left as it is.";
        ExecResult r;
        if (db.ByAdmin || user is null)
            r = await _engine.ExecAsync(server.Container, MongoScripts.RestoreAsAdmin(gzip: true),
                new Dictionary<string, string>(BackupInventory.DumpEnv(server) ?? new Dictionary<string, string>(), StringComparer.Ordinal)
                {
                    ["DB_NAME"] = db.Name, ["FROM_NS"] = MongoScripts.Namespaces(db.Name),
                }, archive, Stream.Null, ct);
        else r = await _engine.ExecAsync(server.Container, MongoScripts.Restore(gzip: true), MongoAdmin.RestoreEnv(db.Name, user.User, user.Password, db.Name), archive, Stream.Null, ct);
        if (!r.Ok)
            throw new InvalidOperationException($"its restore failed: {MongoScripts.Scrub(MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}", server.Password, user?.Password)}");
        var left = MongoAdmin.Warnings(r.StdErr);
        return (db.ByAdmin || user is null ? $"{db.Name}: restored" : $"{db.Name}: restored with {user.User}'s rights") + (left.Count > 0 ? $"; {left[0]}." : ".");
    }

    // ---- One app's MongoDB database out of its server's saved parts (a pick) ----

    /// <summary>
    /// A picked app's MongoDB database, from its own archive in a backup that saved its server apart, into the server here
    /// (running): as saved (Restore, Replace: its name, user and password) or as the copy's own (Copy: a database and user named
    /// after it, a new password). Its user is made when it isn't there (its password set either way) with readWrite on its
    /// database alone; what the database holds here is kept first in a file of Gitberth's data folder, and the database
    /// dropped; then its archive is restored as its user, taking only that database's collections: never as the admin, and
    /// never into another app's database.
    /// </summary>
    private async Task<string> PickMongoDatabaseAsync(PickPlan plan, ManagedDatabase saved, BackupManifest manifest, BackupKey key, CancellationToken ct)
    {
        if (await _engine.InspectContainerAsync(saved.Server, ct) is not { } live || !BackupInventory.Running(live))
            throw new InvalidOperationException($"Its database server {saved.Server} isn't running here: restore or start it first.");
        var dump = manifest.Databases.FirstOrDefault(d => d.Container == saved.Server)
            ?? throw new InvalidOperationException($"The backup has no dump of {saved.Server}, so its database can't come back.");
        var part = dump.MongoApart is { } apart
            ? apart.FirstOrDefault(d => d.Name == saved.Name) ?? throw new InvalidOperationException($"The backup has no archive of {saved.Name} on {saved.Server}, so it can't come back.")
            : throw new InvalidOperationException($"The backup saved {saved.Server} whole: restore {saved.Server} itself from it, then take {saved.Name} from there.");
        var login = BackupInventory.DatabasePlanOf(live, await _engine.InspectImageAsync(BackupInventory.Str(live, "Image"), ct), [])
            ?? throw new InvalidOperationException($"{saved.Server} isn't a MongoDB server here.");
        if (login.Engine != "mongo" || !login.CanDump) throw new InvalidOperationException($"{saved.Server} isn't a MongoDB server Gitberth can sign in to here.");

        string name, user, password;
        if (plan.Pick.Action == RestoreAction.Copy)
        {
            var names = MongoScripts.ParseNames(await MongoAdminAsync(login, MongoScripts.Names, null, ct));
            var taken = new HashSet<string>(MongoScripts.SystemDatabases, StringComparer.OrdinalIgnoreCase);
            if (names is { } n)
            {
                taken.UnionWith(n.Databases);
                foreach (var (u, d) in n.Users)
                {
                    taken.Add(u);
                    taken.Add(d);
                }
            }
            name = user = DatabaseNames.ForApp(plan.Slug, taken, MongoScripts.MaxName);
            password = DatabaseService.NewPassword();
        }
        else
        {
            name = saved.Name;
            user = saved.Role ?? saved.Name;
            password = _protector!.TryUnprotect(saved.ProtectedPassword);
            if (!MongoScripts.Plain(password)) password = DatabaseService.NewPassword();
        }
        Log.Secret(password);
        await MongoAdminAsync(login, MongoScripts.EnsureUser, new Dictionary<string, string> { ["GB_DB"] = name, ["GB_USER"] = user, ["GB_PASSWORD"] = password }, ct);

        // What's here under its name is kept first (dumped as its user), then the database is dropped (its user stays).
        string? kept = null;
        if (await MongoCollectionsAsync(login, name, ct) > 0)
        {
            var file = Path.Combine(_options.DataDir, "dumps", KeptName(saved.Server), $"{KeptName(name)}-before-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.archive.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            ExecResult r;
            await using (var to = File.Create(file))
                r = await _engine.ExecAsync(login.Container, MongoScripts.Dump(gzip: true), MongoAdmin.DumpEnv(name, user, password), null, to, ct);
            if (!r.Ok)
            {
                TryDelete(file);
                throw new InvalidOperationException($"what {name} holds here couldn't be kept first ({MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? "the dump failed"}), so it wasn't restored");
            }
            kept = file;
            await MongoAdminAsync(login, MongoScripts.Remake, new Dictionary<string, string> { ["GB_DB"] = name }, ct);
        }

        await using (var file = OpenUpload())
        using (var reader = await BackupReader.OpenAsync(file, key, ct))
        {
            var loaded = false;
            while (!loaded && await reader.NextPartAsync(ct) is { } p)
            {
                if (p.Kind != BackupPartKind.Dump || p.Name != part.Part) continue;
                var (read, content) = await PeekAsync(p.Content, ct);
                if (read > 0)
                {
                    var r = await _engine.ExecAsync(login.Container, MongoScripts.Restore(gzip: true), MongoAdmin.RestoreEnv(name, user, password, part.Name), content, Stream.Null, ct);
                    if (!r.Ok)
                        throw new InvalidOperationException($"Restoring {name} failed: {MongoScripts.Scrub(MongoScripts.Errors(r.StdErr).FirstOrDefault() ?? "mongorestore failed", password)}");
                    foreach (var problem in MongoAdmin.Warnings(r.StdErr)) Log.Line($"{plan.Name}: restoring {name} said: {problem}");
                }
                loaded = true;
            }
            if (!loaded) throw new InvalidOperationException($"{part.Name}'s archive isn't in the file.");
        }
        if (kept is not null) Log.Line($"{plan.Name}: what {name} held here is kept in {kept} (Gitberth's data folder) until you delete it.");
        plan.Databases.Add(new ManagedDatabase
        {
            Kind = DatabaseKind.MongoDb, Server = saved.Server, Name = name, Role = user, Variable = saved.Variable, Created = true,
            ProtectedPassword = _protector!.Protect(password),
        });
        return $"{name}: restored from {saved.Server}'s archive with {user}'s rights" + (kept is not null ? $" (what it held here is kept in {kept})." : ".");
    }
}
