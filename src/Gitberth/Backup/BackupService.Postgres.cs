using System.Globalization;
using System.Text;
using Gitberth.Databases;

namespace Gitberth.Backup;

// ---- A Postgres server saved a database at a time (the security review of 2026-12-17; PostgresApart) ----
public sealed partial class BackupService
{
    // Each Postgres server's databases, with what pg_restore doesn't make again of each and who dumps each, read before the
    // manifest says them. A server that can't be read so (older than Postgres 10) is dumped whole with pg_dumpall, as before
    // 2026-12-18: a restore loads such a dump's databases with their owners' rights through a throwaway server.
    private async Task<Dictionary<string, SavedDatabase>> PostgresApartAsync(List<DatabasePlan> dumps, SaveJob job, CancellationToken ct)
    {
        var apart = new Dictionary<string, SavedDatabase>(StringComparer.Ordinal);
        foreach (var dump in dumps.Where(d => d.Engine == "postgres"))
        {
            job.Report("Reading the database servers", dump.Container);
            var (ok, output, error) = await PsqlAsync(dump, "postgres", PostgresApart.Databases(dump.Excluded), ct);
            if (!ok || PostgresApart.ParseDatabases(output) is not { } databases)
            {
                logger.LogInformation("Save: {Server} is dumped whole with pg_dumpall: its databases couldn't be listed ({Why})", dump.Container, error);
                continue;
            }
            var each = new List<SavedPostgresDatabase>();
            foreach (var (db, i) in databases.Select((d, i) => (d, i + 1)))
            {
                var (read, inside, _) = await PsqlAsync(dump, PostgresApart.DbArg(db.Name), PostgresApart.Inside(db.Owner), ct);
                var info = read ? PostgresApart.ParseInside(inside) : null;
                // Signed in as its owner (an app's role) when it can, so nothing of another role's in it runs with more than the
                // owner's rights while it's read (CVE-2024-7348's kind); as the superuser when its owner is one, may not read all
                // of it, can't sign in on the server's own socket without a password, or it has subscriptions (only a
                // superuser's pg_dump reads them).
                var asOwner = !db.OwnerSuper && info is { Unreadable: 0 } && !db.Subscriptions
                    && (await _engine.ExecAsync(dump.Container, PostgresApart.SignIn(db.Owner, db.Name), null, null, Stream.Null, ct)).Ok;
                if (!asOwner && !db.OwnerSuper)
                    logger.LogInformation("Save: {Database} on {Server} is dumped as the superuser, not as its owner {Owner}", db.Name, dump.Container, db.Owner);
                each.Add(PostgresApart.ToSaved(db, $"dump/{dump.Container}/{i.ToString(CultureInfo.InvariantCulture)}", asOwner ? db.Owner : dump.User, info?.Extensions ?? []));
            }
            apart[dump.Container] = new SavedDatabase(dump.Container, dump.Engine, dump.User,
                string.Join(' ', PostgresApart.Globals(dump.User)) + ", then pg_dump -Fc of each database as its owner", "dump/" + dump.Container, dump.DataVolumes)
            {
                Apart = each,
            };
        }
        return apart;
    }

    // A Postgres server a database at a time: its roles (pg_dumpall --globals-only, as its superuser), then each database's
    // pg_dump, signed in as the manifest says. One dropped since the save read it leaves its part empty, and the save says so.
    private async Task WriteApartAsync(BackupWriter writer, DatabasePlan dump, SavedDatabase saved, IReadOnlyList<SavedPostgresDatabase> each, SaveJob job,
        CancellationToken ct)
    {
        await writer.WritePartAsync(BackupPartKind.Dump, saved.Part, 0, async (sink, token) =>
        {
            var r = await _engine.ExecAsync(dump.Container, PostgresApart.Globals(dump.User), BackupInventory.DumpEnv(dump), null, sink, token);
            if (!r.Ok) throw new BackupSaveException($"The dump of {dump.Container}'s roles failed (exit code {r.ExitCode}): {FirstLine(r.StdErr) ?? "it said nothing"}");
        }, ct);
        foreach (var db in each)
        {
            job.Report("Databases", $"database {dump.Container}: {db.Name}");
            var gone = false;
            await writer.WritePartAsync(BackupPartKind.Dump, db.Part, 0, async (sink, token) =>
            {
                var counted = new CountingStream(sink);
                var asOwner = db.DumpedAs != dump.User;
                var r = await _engine.ExecAsync(dump.Container, PostgresApart.Dump(db.DumpedAs, db.Name), asOwner ? null : BackupInventory.DumpEnv(dump), null, counted, token);
                // Its owner may read less than it did a moment ago (another role's table made since): the superuser dumps it then,
                // while nothing of it is written yet.
                if (!r.Ok && asOwner && counted.Written == 0 && !Gone(r.StdErr))
                {
                    logger.LogInformation("Save: {Database} on {Server} is dumped as the superuser: its owner's dump stopped ({Why})", db.Name, dump.Container, FirstLine(r.StdErr));
                    r = await _engine.ExecAsync(dump.Container, PostgresApart.Dump(dump.User, db.Name), BackupInventory.DumpEnv(dump), null, counted, token);
                }
                if (r.Ok) return;
                if (counted.Written == 0 && Gone(r.StdErr))
                {
                    gone = true;
                    return;
                }
                throw new BackupSaveException($"The dump of {db.Name} on {dump.Container} failed (exit code {r.ExitCode}): {FirstLine(r.StdErr) ?? "it said nothing"}");
            }, ct);
            if (gone) job.Notes.Add($"The database {db.Name} on {dump.Container} was dropped while the save ran, so it isn't in the file.");
        }
    }

    // pg_dump's word for a database that isn't there (any more).
    private static bool Gone(string stderr) => stderr.Contains("database \"", StringComparison.Ordinal) && stderr.Contains("\" does not exist", StringComparison.Ordinal);

    // psql as a Postgres server's superuser, the script on its standard input, its names pg_catalog's: whether it worked, what
    // it printed, and the first thing it said.
    private async Task<(bool Ok, string Output, string Error)> PsqlAsync(DatabasePlan server, string database, string sql, CancellationToken ct)
    {
        var output = new MemoryStream();
        var env = new Dictionary<string, string>(BackupInventory.DumpEnv(server) ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [PostgresSql.CatalogOnlyOptions.Key] = PostgresSql.CatalogOnlyOptions.Value,
        };
        var r = await _engine.ExecAsync(server.Container, PostgresSql.Psql(server.User, database), env, new MemoryStream(Encoding.UTF8.GetBytes(sql)), output, ct);
        return (r.Ok, Encoding.UTF8.GetString(output.ToArray()), FirstLine(r.StdErr) ?? "");
    }

    // A part's sink, with what's been written to it counted.
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Written { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => Written;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Written += count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            Written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
