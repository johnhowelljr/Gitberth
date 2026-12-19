using System.Globalization;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Databases;

namespace Gitberth.Backup;

// ---- A Postgres server's dump loaded back: a database at a time, each with only its owner's rights (PostgresApart) ----
public sealed partial class RestoreService
{
    // What a restore loads a Postgres server's databases into: the server, its roles, and its databases' names.
    private sealed record PgTarget(DatabasePlan Server, PgRoles Roles, HashSet<string> Databases);

    // A Postgres server's dump into it, once it takes connections (made fresh, or by a pick): a database at a time from a
    // backup that saved it so; an older backup's pg_dumpall through a throwaway server when apps shared the server.
    private Task<string> LoadPostgresAsync(DatabasePlan server, SavedDatabase saved, SavedContainer savedServer, BackupKey key, CancellationToken ct) =>
        saved.Apart is { } apart ? LoadApartAsync(server, saved, apart, key, ct) : LoadWholeAsync(server, saved, savedServer, key, ct);

    // Its roles first (pg_dumpall --globals-only, as the superuser: roles hold no code), then each database from its own part
    // (RestoreApartAsync), in the file's order; what a restore that stopped left of its own goes before them. One database
    // that fails doesn't stop the others: the step fails after them, naming it.
    private async Task<string> LoadApartAsync(DatabasePlan server, SavedDatabase saved, IReadOnlyList<SavedPostgresDatabase> apart, BackupKey key, CancellationToken ct)
    {
        var byPart = apart.ToDictionary(d => d.Part, StringComparer.Ordinal);
        var said = new List<string>();
        var failed = new List<string>();
        PgTarget? at = null;
        await using (var file = OpenUpload())
        using (var reader = await BackupReader.OpenAsync(file, key, ct))
        {
            while (await reader.NextPartAsync(ct) is { } part)
            {
                if (part.Kind != BackupPartKind.Dump) continue;
                if (part.Name == saved.Part)
                {
                    var r = await _engine.ExecAsync(server.Container, LoadCommand(server), BackupInventory.DumpEnv(server), part.Content, Stream.Null, ct);
                    if (!r.Ok)
                        throw new InvalidOperationException($"Loading its roles failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}): {Errors(r.StdErr).FirstOrDefault() ?? "it said nothing"}");
                    if (Errors(r.StdErr) is [var complaint, ..]) said.Add($"Its roles' load said: {complaint.TrimEnd('.')}.");
                    at = await TargetAsync(server, ct);
                    await DropLeftoversAsync(at, ct);
                    continue;
                }
                if (!byPart.Remove(part.Name, out var db)) continue;
                if (at is null) throw new InvalidOperationException("Its roles aren't in the file before its databases.");
                try
                {
                    var (read, archive) = await PeekAsync(part.Content, ct);
                    said.Add(read == 0 ? $"{db.Name} was dropped while the backup was saved: it isn't in the file." : await RestoreApartAsync(at, db, archive, null, false, ct));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    failed.Add($"{db.Name}: {OneLine(ex)}");
                    _logger.LogWarning(ex, "Restoring the database {Database} on {Server} failed", db.Name, server.Container);
                }
            }
        }
        if (at is null) throw new InvalidOperationException("Its dump isn't in the file.");
        failed.AddRange(byPart.Values.Select(d => $"{d.Name}: its dump isn't in the file."));
        var text = "its databases restored a database at a time" + (said.Count > 0 ? ". " + string.Join(" ", said) : ".");
        if (failed.Count > 0) throw new InvalidOperationException($"{string.Join(" ", failed)} The rest: {text}");
        return text;
    }

    // An older backup's pg_dumpall (before 2026-12-18): its roles first, from its start up to its first database. A server
    // whose every role has more than an app's rights takes the whole dump, as before: nothing in it can reach more than they
    // have. One that apps shared takes it through a throwaway server of its image (a volume of its own, no network): each
    // database copied out of it, loaded with its owner's rights as one saved apart is. One whose owner has more isn't, as
    // the throwaway server loaded the dump as its superuser, so anything in it could have changed it there.
    private async Task<string> LoadWholeAsync(DatabasePlan server, SavedDatabase saved, SavedContainer savedServer, BackupKey key, CancellationToken ct)
    {
        byte[]? globals = null;
        await using (var file = OpenUpload())
        using (var reader = await BackupReader.OpenAsync(file, key, ct))
            while (globals is null && await reader.NextPartAsync(ct) is { } part)
                if (part.Kind == BackupPartKind.Dump && part.Name == saved.Part)
                    globals = await PostgresApart.GlobalsAsync(part.Content, ct);
        if (globals is null) throw new InvalidOperationException("Its dump isn't in the file.");
        var loaded = await _engine.ExecAsync(server.Container, LoadCommand(server), BackupInventory.DumpEnv(server), new MemoryStream(globals), Stream.Null, ct);
        if (!loaded.Ok)
            throw new InvalidOperationException($"Loading its roles failed (exit code {loaded.ExitCode.ToString(CultureInfo.InvariantCulture)}): {Errors(loaded.StdErr).FirstOrDefault() ?? "it said nothing"}");
        var at = await TargetAsync(server, ct);
        if (at.Roles.SingleTenant) return await LoadDumpAsync(server, saved, key, ct);

        Log.Line($"{server.Container}: the backup saved it whole (before databases were saved apart), and apps shared it, so its dump is loaded into a "
            + "throwaway server first, and each database copied out of it with only its owner's rights. Apps that shared it could have changed each "
            + "other's data in that saved copy: they can't be kept fully apart.");
        var said = new List<string>();
        var failed = new List<string>();
        await InThrowawayAsync(savedServer, saved, key, async helper =>
        {
            var databases = PostgresApart.ParseDatabases(await PgAsync(helper, "postgres", PostgresApart.Databases([]), ct))
                ?? throw new InvalidOperationException("Its databases couldn't be read out of its dump.");
            foreach (var info in databases)
            {
                if (at.Roles.Privileged(info.Owner))
                {
                    // An empty one (postgres, template1, as a fresh server has them) is no loss.
                    if (PostgresSql.ParseNumber(await PgAsync(helper, PostgresApart.DbArg(info.Name), PostgresSql.Relations, ct)) is 0) continue;
                    said.Add($"{info.Name} wasn't restored: its owner {info.Owner} has more than an app's rights, and the dump of this older backup was "
                        + "loaded as the superuser, so it can't be told from what an app's code made of it there.");
                    continue;
                }
                try
                {
                    var inside = PostgresApart.ParseInside(await PgAsync(helper, PostgresApart.DbArg(info.Name), PostgresApart.Inside(info.Owner), ct));
                    said.Add(await CopyApartAsync(at, helper, PostgresApart.ToSaved(info, "", info.Owner, inside?.Extensions ?? []), ct));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    failed.Add($"{info.Name}: {OneLine(ex)}");
                    _logger.LogWarning(ex, "Restoring the database {Database} on {Server} failed", info.Name, server.Container);
                }
            }
        }, ct);
        var text = "its databases copied out of its dump one at a time" + (said.Count > 0 ? ". " + string.Join(" ", said) : ".");
        if (failed.Count > 0) throw new InvalidOperationException($"{string.Join(" ", failed)} The rest: {text}");
        return text;
    }

    // A dump loaded whole on the standard input of the server's own client: a MySQL's, or a Postgres's (an older backup's)
    // whose every role has more than an app's rights.
    private async Task<string> LoadDumpAsync(DatabasePlan plan, SavedDatabase database, BackupKey key, CancellationToken ct)
    {
        await using var file = OpenUpload();
        using var reader = await BackupReader.OpenAsync(file, key, ct);
        while (await reader.NextPartAsync(ct) is { } part)
        {
            if (part.Kind != BackupPartKind.Dump || part.Name != database.Part) continue;
            var r = await _engine.ExecAsync(plan.Container, LoadCommand(plan), BackupInventory.DumpEnv(plan), part.Content, Stream.Null, ct);
            var errors = Errors(r.StdErr);
            if (!r.Ok) throw new InvalidOperationException($"Loading its dump failed (exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}): {errors.FirstOrDefault() ?? "it said nothing"}");
            return errors.Count == 0 ? "its dump loaded." : $"its dump loaded; it said: {errors[0]}";
        }
        throw new InvalidOperationException("Its dump isn't in the file.");
    }

    // A database copied out of a throwaway server into this one: pg_dump there, its archive put in a file in this server's
    // container (read to its end, so a dump that stopped is told), then loaded as RestoreApartAsync loads one, its
    // privileges and settings made again with its owner's rights alone (the throwaway server's catalog is the dump's word).
    private async Task<string> CopyApartAsync(PgTarget at, DatabasePlan helper, SavedPostgresDatabase db, CancellationToken ct)
    {
        var spool = $"/tmp/{PostgresApart.Restoring}{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}.pgdump";
        var pipe = new Pipe();
        var dumping = Task.Run(async () =>
        {
            await using var output = pipe.Writer.AsStream();
            return await _engine.ExecAsync(helper.Container, PostgresApart.Dump(helper.User, db.Name), BackupInventory.DumpEnv(helper), null, output, ct);
        }, CancellationToken.None);
        ExecResult put;
        try
        {
            put = await _engine.ExecAsync(at.Server.Container, Spool(spool), null, pipe.Reader.AsStream(), Stream.Null, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await RemoveSpoolQuietlyAsync(at.Server, spool);
            throw;
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
        }
        ExecResult dumped;
        try
        {
            dumped = await dumping;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            dumped = new ExecResult(1, ex.Message);
        }
        if (!dumped.Ok || !put.Ok)
        {
            await RemoveSpoolQuietlyAsync(at.Server, spool);
            throw new InvalidOperationException(!dumped.Ok
                ? $"taking it out of the dump failed: {FirstLine(dumped.StdErr) ?? "it said nothing"}"
                : $"its dump couldn't be put in {at.Server.Container}: {FirstLine(put.StdErr) ?? "it said nothing"}");
        }
        return await RestoreApartAsync(at, db, null, spool, true, ct);
    }

    // sh writing its standard input to a file of the restore's own (no one else's to read).
    private static IReadOnlyList<string> Spool(string path) => ["sh", "-c", "umask 077 && cat > \"$1\"", "sh", path];

    // One saved database into the server: made fresh as gitberth_restoring_…, loaded, what pg_restore doesn't make again made
    // again, then given its name; a restore that stops before that leaves nothing under it (DropLeftoversAsync takes the
    // rest). pg_restore signs in as a throwaway role that may act only as its owner, when the owner has no more than an
    // app's rights: nothing in it can do more than its owner could. When the owner has more (a superuser), as the superuser,
    // with its owners as saved, if no role on the server has only an app's rights, or nothing in it is such a role's
    // (pg_restore -l's list of it says): else not at all, as its load would run that role's code with the owner's rights.
    // postgres and template1, which a fresh server has, are loaded in place while they're empty. The archive comes from
    // the file (<paramref name="archive"/>) or a file in the server's container (<paramref name="spooled"/>, removed after);
    // <paramref name="ownerRights"/> makes its privileges and settings again as its owner, not as the superuser.
    private async Task<string> RestoreApartAsync(PgTarget at, SavedPostgresDatabase db, Stream? archive, string? spooled, bool ownerRights, CancellationToken ct)
    {
        var server = at.Server;
        var hex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var spool = spooled;
        try
        {
            var inPlace = db.Name is "postgres" or "template1";
            if (inPlace != at.Databases.Contains(db.Name))
                return inPlace ? $"{db.Name} isn't on this server, so it wasn't restored." : $"{db.Name} is here already: it's left as it is.";
            if (inPlace && PostgresSql.ParseNumber(await PgAsync(server, PostgresApart.DbArg(db.Name), PostgresSql.Relations, ct)) is not 0)
                return $"{db.Name} holds tables here already: it's left as it is.";
            if (!at.Roles.Has(db.Owner)) throw new InvalidOperationException($"its owner {db.Owner} isn't on the server");
            var asOwner = !at.Roles.Privileged(db.Owner);
            if (!asOwner && !at.Roles.SingleTenant)
            {
                if (spool is null)
                {
                    spool = $"/tmp/{PostgresApart.Restoring}{hex}.pgdump";
                    var put = await _engine.ExecAsync(server.Container, Spool(spool), null, archive, Stream.Null, ct);
                    if (!put.Ok) throw new InvalidOperationException($"its dump couldn't be put in {server.Container}: {FirstLine(put.StdErr) ?? "it said nothing"}");
                }
                var list = new MemoryStream();
                var listed = await _engine.ExecAsync(server.Container, ["pg_restore", "-l", spool], null, null, list, ct);
                if (!listed.Ok) throw new InvalidOperationException($"its dump couldn't be read: {FirstLine(listed.StdErr) ?? "it said nothing"}");
                if (PostgresApart.HeldBy(Encoding.UTF8.GetString(list.ToArray()), at.Roles.Tenants))
                    return $"{db.Name} wasn't restored: its owner {db.Owner} has more than an app's rights, and it holds what a role with only an app's "
                        + "rights made, whose code its load would run with the owner's.";
            }

            var name = inPlace ? db.Name : PostgresApart.Restoring + hex;
            var target = PostgresApart.DbArg(name);
            var notes = new List<string>();
            (string Name, string Password)? loader = null;
            try
            {
                if (!inPlace) await CreateApartAsync(server, db, name, notes, ct);
                ExecResult r;
                if (asOwner)
                {
                    // Its extensions a superuser made first (its owner can't), while no role but the superuser may connect to it.
                    if (db.Extensions is { Count: > 0 } extensions) notes.AddRange(await PgEachAsync(server, target, PostgresApart.Extensions(extensions, db.Owner), ct));
                    var made = (Name: PostgresApart.Loading + hex, Password: DatabaseService.NewPassword());
                    loader = made;
                    await PgAsync(server, "postgres", $"CREATE ROLE {PostgresSql.Ident(made.Name)} LOGIN PASSWORD {PostgresSql.Literal(Scram.Verifier(made.Password))};\n"
                        + $"GRANT {PostgresSql.Ident(db.Owner)} TO {PostgresSql.Ident(made.Name)};\n"
                        + $"ALTER DATABASE {PostgresSql.Ident(name)} OWNER TO {PostgresSql.Ident(db.Owner)};\n", ct);
                    r = await _engine.ExecAsync(server.Container, ["pg_restore", "-w", "-U", made.Name, "-d", target, "--no-owner", "--role=" + db.Owner, .. spool is null ? [] : new[] { spool }],
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["PGPASSWORD"] = made.Password }, spool is null ? archive : null, Stream.Null, ct);
                }
                else
                    r = await _engine.ExecAsync(server.Container, ["pg_restore", "-w", "-U", server.User, "-d", target, .. spool is null ? [] : new[] { spool }],
                        BackupInventory.DumpEnv(server), spool is null ? archive : null, Stream.Null, ct);
                var problems = PostgresApart.Problems(r, out var fatal);
                if (fatal) throw new InvalidOperationException($"its load failed: {problems[0]}");
                if (loader is { } l)
                {
                    // The throwaway role goes: what SQL in the dump made as it (having stepped out of the owner's role) becomes the
                    // owner's, who could have made it, and what it was granted there goes; then it can't sign in or act as the
                    // owner, and it's dropped.
                    await PgAsync(server, target, $"REASSIGN OWNED BY {PostgresSql.Ident(l.Name)} TO {PostgresSql.Ident(db.Owner)};\nDROP OWNED BY {PostgresSql.Ident(l.Name)};\n", ct);
                    await PgAsync(server, "postgres", Disarm(l.Name, db.Owner), ct);
                    await PgAsync(server, "postgres", $"DROP ROLE {PostgresSql.Ident(l.Name)};\n", ct);
                    loader = null;
                }
                else await PgAsync(server, "postgres", $"ALTER DATABASE {PostgresSql.Ident(name)} OWNER TO {PostgresSql.Ident(db.Owner)};\n", ct);
                var replay = PostgresApart.Replay(db, name);
                notes.AddRange(await PgEachAsync(server, "postgres", ownerRights ? $"\\set ON_ERROR_STOP on\nSET ROLE {PostgresSql.Ident(db.Owner)};\n\\set ON_ERROR_STOP off\n{replay}" : replay, ct));
                if (!inPlace) await PgAsync(server, "postgres", PostgresSql.Rename(name, db.Name), ct);
                at.Databases.Add(db.Name);
                var all = problems.Concat(notes).Take(2).ToList();
                return (asOwner ? $"{db.Name}: restored with {db.Owner}'s rights" : $"{db.Name}: restored") + (all.Count > 0 ? $"; it said: {string.Join("; ", all)}" : ".");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (loader is { } l) await ForgetLoaderAsync(server, l.Name, db.Owner, name);
                if (!inPlace) await DropDatabaseQuietlyAsync(server, name);
                throw;
            }
        }
        finally
        {
            if (spool is not null) await RemoveSpoolQuietlyAsync(server, spool);
        }
    }

    // The database a restore makes for a saved one: its encoding and locale as saved, or this server's own when those aren't
    // this server's to make (an image without the locale), said in the step.
    private async Task CreateApartAsync(DatabasePlan server, SavedPostgresDatabase db, string name, List<string> notes, CancellationToken ct)
    {
        try
        {
            await PgAsync(server, "postgres", PostgresApart.Create(db, name, true), ct);
        }
        catch (InvalidOperationException ex)
        {
            await PgAsync(server, "postgres", PostgresApart.Create(db, name, false), ct);
            notes.Add($"it's made with this server's own locale, as its own wasn't made ({OneLine(ex).TrimEnd('.')})");
        }
    }

    // The server's roles and databases now.
    private async Task<PgTarget> TargetAsync(DatabasePlan server, CancellationToken ct)
    {
        var roles = PostgresApart.ParseRoles(await PgAsync(server, "postgres", PostgresApart.Roles, ct)) ?? throw new InvalidOperationException("Its roles couldn't be read.");
        return new PgTarget(server, roles, (await PgNamesAsync(server, ct)).Databases);
    }

    // What a restore that stopped left of its own on the server: the databases it was loading, then their loading roles
    // (made harmless first). Never anything else: only names of PostgresApart's own.
    private async Task DropLeftoversAsync(PgTarget at, CancellationToken ct)
    {
        var (databases, roles) = await PgNamesAsync(at.Server, ct);
        foreach (var db in databases.Where(d => PostgresApart.Leftover(d, PostgresApart.Restoring)))
        {
            await PgAsync(at.Server, "postgres", $"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = {PostgresSql.Literal(db)} AND pid <> pg_backend_pid();\n"
                + $"DROP DATABASE IF EXISTS {PostgresSql.Ident(db)};\n", ct);
            at.Databases.Remove(db);
        }
        foreach (var role in roles.Where(r => PostgresApart.Leftover(r, PostgresApart.Loading)))
            await ForgetLoaderAsync(at.Server, role, null, null);
    }

    // A loading role gone, made harmless first (no sign-in, nothing it was granted, nothing it owns), each step on its own;
    // what it made in the database being loaded becomes its owner's first. Said in the log when it stays.
    private async Task ForgetLoaderAsync(DatabasePlan server, string loader, string? owner, string? database)
    {
        var who = PostgresSql.Ident(loader);
        try
        {
            if (database is not null && owner is not null)
                await PgEachAsync(server, PostgresApart.DbArg(database), $"REASSIGN OWNED BY {who} TO {PostgresSql.Ident(owner)};\nDROP OWNED BY {who};\n", CancellationToken.None);
            await PgEachAsync(server, "postgres", $"ALTER ROLE {who} NOLOGIN PASSWORD NULL;\n" + (owner is null ? "" : $"REVOKE {PostgresSql.Ident(owner)} FROM {who};\n")
                + $"DROP OWNED BY {who};\n", CancellationToken.None);
            await PgAsync(server, "postgres", $"DROP ROLE IF EXISTS {who};\n", CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Couldn't drop the restore's role {Role}", loader);
            Log.Line($"The role {loader} a restore made couldn't be removed (it can't sign in or act as another role any more): remove it on {server.Container}.");
        }
    }

    private async Task DropDatabaseQuietlyAsync(DatabasePlan server, string name)
    {
        try
        {
            await PgAsync(server, "postgres", $"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = {PostgresSql.Literal(name)} AND pid <> pg_backend_pid();\n"
                + $"DROP DATABASE IF EXISTS {PostgresSql.Ident(name)};\n", CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Couldn't drop the restore's database {Database}", name);
            Log.Line($"The database {name} a restore made couldn't be removed: remove it on {server.Container}.");
        }
    }

    private async Task RemoveSpoolQuietlyAsync(DatabasePlan server, string path)
    {
        try
        {
            await _engine.ExecAsync(server.Container, ["rm", "-f", "--", path], null, null, Stream.Null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Couldn't remove the restore's file {Path} in {Container}", path, server.Container);
        }
    }

    // psql as the server's superuser going on past each error, its names pg_catalog's: what it said went wrong, a message each.
    private async Task<List<string>> PgEachAsync(DatabasePlan login, string database, string sql, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(BackupInventory.DumpEnv(login) ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [PostgresSql.CatalogOnlyOptions.Key] = PostgresSql.CatalogOnlyOptions.Value,
        };
        var r = await _engine.ExecAsync(login.Container, PostgresApart.PsqlEach(login.User, database), env, new MemoryStream(Encoding.UTF8.GetBytes(sql)), Stream.Null, ct);
        if (!r.Ok) throw new InvalidOperationException($"{login.Container} refused it: {FirstLine(r.StdErr) ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
        return r.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.IndexOf("ERROR:", StringComparison.Ordinal) is var i and >= 0 ? l[(i + "ERROR:".Length)..].Trim() : null).OfType<string>().ToList();
    }

    // The first bytes of a dump's part, and the part with them still at its start: none when it's empty (a database dropped
    // while the backup was saved).
    private static async Task<(int Read, Stream Archive)> PeekAsync(Stream content, CancellationToken ct)
    {
        var head = new byte[5];
        var read = 0;
        int n;
        while (read < head.Length && (n = await content.ReadAsync(head.AsMemory(read), ct)) > 0) read += n;
        return (read, new PrefixedStream(head[..read], content));
    }

    // A stream read with bytes read from it already put back at its start.
    private sealed class PrefixedStream(byte[] prefix, Stream rest) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_at >= prefix.Length) return rest.Read(buffer);
            var n = Math.Min(buffer.Length, prefix.Length - _at);
            prefix.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= prefix.Length) return await rest.ReadAsync(buffer, cancellationToken);
            var n = Math.Min(buffer.Length, prefix.Length - _at);
            prefix.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
