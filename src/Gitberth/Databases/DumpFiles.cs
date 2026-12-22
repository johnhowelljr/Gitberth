using System.Globalization;

namespace Gitberth.Databases;

/// <summary>What an uploaded dump holds: told by its first bytes, whatever it's called.</summary>
public enum DumpFormat
{
    /// <summary>Plain SQL, as pg_dump writes it by default (psql loads it).</summary>
    Sql,
    /// <summary>Plain SQL, gzipped (psql loads it as it's unpacked).</summary>
    GzipSql,
    /// <summary>pg_dump's custom format (-Fc): "PGDMP" first (pg_restore loads it).</summary>
    Custom,
    /// <summary>pg_dump's tar format (-Ft): a tar (pg_restore loads it).</summary>
    Tar,
}

/// <summary>An uploaded dump waiting for Import data: its ID, the database it's for, its name and size, when it came.</summary>
public sealed record UploadedDump(string Id, int AppId, int DatabaseId, string Name, long Size, DateTime At);

/// <summary>
/// Import data's uploaded dumps: the names taken (.sql, .sql.gz, .dump, .backup, .tar), the most one may be (the same as
/// every other upload Gitberth takes, <see cref="Sources.UploadLimits.MaxUpload"/>), what a file holds by its first bytes,
/// and a stream that remembers why reading it failed (a gzip cut short), so a load that took part of a file isn't taken for
/// one that took all of it. Pure but for the stream.
/// </summary>
public static class DumpFiles
{
    /// <summary>The most an uploaded dump may be: 2 GiB, as New app's and the Sites' uploads.</summary>
    public const long MaxSize = Sources.UploadLimits.MaxUpload;

    /// <summary>What the file picker offers.</summary>
    public const string Accept = ".sql,.gz,.dump,.backup,.tar";

    /// <summary>How long an upload waits for its import before it's removed.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromHours(1);

    private static readonly string[] Endings = [".sql", ".sql.gz", ".dump", ".backup", ".tar"];

    /// <summary>Why a file by this name isn't taken; null when it is.</summary>
    public static string? NameProblem(string name) =>
        Endings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ? null
            : "Upload a .sql, .sql.gz, .dump, .backup or .tar file: plain SQL, gzipped SQL, or pg_dump's custom or tar format.";

    /// <summary>What the file picker offers for a MySQL or MariaDB database: its dump tool's SQL, plain or gzipped.</summary>
    public const string MySqlAccept = ".sql,.gz";

    /// <summary>Why a file by this name isn't taken for a MySQL or MariaDB database; null when it is.</summary>
    public static string? MySqlNameProblem(string name) =>
        name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase) ? null
            : "Upload a .sql or .sql.gz file: mysqldump's (or mariadb-dump's) SQL, plain or gzipped.";

    /// <summary>
    /// What the file holds by its first bytes (up to 512): "PGDMP" is pg_dump's custom format, gzip's magic number a gzipped
    /// SQL file, a tar header (ustar at 257) its tar format, anything else plain SQL.
    /// </summary>
    public static DumpFormat Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("PGDMP"u8)) return DumpFormat.Custom;
        if (head.Length >= 2 && head[0] == 0x1f && head[1] == 0x8b) return DumpFormat.GzipSql;
        if (head.Length >= 262 && head.Slice(257, 5).SequenceEqual("ustar"u8)) return DumpFormat.Tar;
        return DumpFormat.Sql;
    }

    /// <summary>Its format as the page and the audit log say it.</summary>
    public static string Words(DumpFormat format) => format switch
    {
        DumpFormat.GzipSql => "gzipped SQL",
        DumpFormat.Custom => "pg_dump's custom format",
        DumpFormat.Tar => "pg_dump's tar format",
        _ => "plain SQL",
    };

    /// <summary>A size as people say it: 12.3 MB.</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    /// <summary>A random key psql's restricted mode is entered with: letters and digits only, as \restrict takes it.</summary>
    public static string RestrictKey() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// The file as it's read for a load, remembering why a read failed (a gzip cut short, a disk error): the exec that feeds
    /// it to the container ends its input early on such a failure, which the command alone can't tell from the file's end.
    /// </summary>
    public sealed class Watched(Stream inner) : Stream
    {
        /// <summary>Why reading it failed, or null.</summary>
        public Exception? Failed { get; private set; }

        /// <summary>How much was read from it (unpacked, for a gzip).</summary>
        public long Count { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                var n = inner.Read(buffer, offset, count);
                Count += n;
                return n;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Failed ??= ex;
                throw;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                var n = await inner.ReadAsync(buffer, cancellationToken);
                Count += n;
                return n;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Failed ??= ex;
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The lines of what a load printed on stderr, as they're shown: trimmed, the empty ones left out.</summary>
    internal static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
