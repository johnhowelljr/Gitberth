using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Gitberth.Databases;

/// <summary>What an uploaded file is, read from its first bytes: a mongodump archive, gzipped or not, or neither.</summary>
public enum MongoArchiveFormat { None, Archive, GzipArchive }

/// <summary>
/// A mongodump archive's prelude, read before anything of it is loaded: its magic number, its header, then one document per
/// collection naming its database, up to the prelude's end (0xFFFFFFFF). Import data restores one database's collections from
/// it (more than one is refused, the server's own never), so the databases it holds are known first. Pure.
/// </summary>
public static class MongoArchive
{
    /// <summary>An archive's first four bytes (0x8199e26d, little-endian).</summary>
    public const uint Magic = 0x8199e26d;

    /// <summary>The names a file of a mongodump archive may have: .archive, .gz (an archive written with --gzip), .agz.</summary>
    public const string Accept = ".archive,.gz,.agz";

    /// <summary>Why a file by this name isn't taken for a MongoDB database; null when it is.</summary>
    public static string? NameProblem(string name) =>
        name.EndsWith(".archive", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".agz", StringComparison.OrdinalIgnoreCase)
            ? null
            : "Upload a mongodump archive: a .archive file (mongodump --archive), or a .gz or .agz one (mongodump --archive --gzip).";

    /// <summary>What the first bytes say the file is: gzip's magic number a gzipped archive (its inside is read later), the archive's own an archive.</summary>
    public static MongoArchiveFormat Sniff(ReadOnlySpan<byte> head) =>
        head.Length >= 2 && head[0] == 0x1f && head[1] == 0x8b ? MongoArchiveFormat.GzipArchive
        : head.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(head) == Magic ? MongoArchiveFormat.Archive
        : MongoArchiveFormat.None;

    /// <summary>The databases an archive's prelude names, in order; null when it isn't one (or its prelude can't be read whole).</summary>
    /// <param name="gzip">The stream is gzipped: it's read through gzip.</param>
    public static List<string>? Databases(Stream stream, bool gzip)
    {
        try
        {
            using var input = gzip ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true) : stream;
            Span<byte> four = stackalloc byte[4];
            if (!Read(input, four) || BinaryPrimitives.ReadUInt32LittleEndian(four) != Magic) return null;
            // The header: a document of its own (versions), skipped.
            if (ReadDocument(input) is null) return null;
            var databases = new List<string>();
            for (var i = 0; i < 1_000_000; i++)
            {
                if (!Read(input, four)) return null;
                var length = BinaryPrimitives.ReadInt32LittleEndian(four);
                if (length == -1) return databases;
                if (length < 5 || length > 16 * 1024 * 1024) return null;
                var body = new byte[length - 4];
                if (!Read(input, body)) return null;
                var db = StringField(body, "db");
                if (db is null) return null;
                if (!databases.Contains(db, StringComparer.Ordinal)) databases.Add(db);
            }
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            return null;
        }
    }

    // A whole BSON document's bytes after its length; null when the stream ends first or the length can't be one.
    private static byte[]? ReadDocument(Stream input)
    {
        Span<byte> four = stackalloc byte[4];
        if (!Read(input, four)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(four);
        if (length < 5 || length > 16 * 1024 * 1024) return null;
        var body = new byte[length - 4];
        return Read(input, body) ? body : null;
    }

    private static bool Read(Stream input, Span<byte> into)
    {
        var read = 0;
        while (read < into.Length)
        {
            var n = input.Read(into[read..]);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>A top-level string field of a BSON document (its bytes after the length); null when it has none or can't be read.</summary>
    internal static string? StringField(ReadOnlySpan<byte> body, string name)
    {
        var at = 0;
        while (at < body.Length)
        {
            var type = body[at++];
            if (type == 0) return null;
            var end = body[at..].IndexOf((byte)0);
            if (end < 0) return null;
            var key = Encoding.UTF8.GetString(body.Slice(at, end));
            at += end + 1;
            int size;
            switch (type)
            {
                case 0x02 or 0x0D or 0x0E:
                    if (at + 4 > body.Length) return null;
                    var length = BinaryPrimitives.ReadInt32LittleEndian(body[at..]);
                    if (length < 1 || at + 4 + length > body.Length) return null;
                    if (type == 0x02 && key == name) return Encoding.UTF8.GetString(body.Slice(at + 4, length - 1));
                    size = 4 + length;
                    break;
                case 0x01 or 0x09 or 0x11 or 0x12: size = 8; break;
                case 0x10: size = 4; break;
                case 0x08: size = 1; break;
                case 0x0A or 0x06 or 0x7F or 0xFF: size = 0; break;
                case 0x07: size = 12; break;
                case 0x13: size = 16; break;
                case 0x03 or 0x04:
                    if (at + 4 > body.Length) return null;
                    size = BinaryPrimitives.ReadInt32LittleEndian(body[at..]);
                    break;
                case 0x05:
                    if (at + 4 > body.Length) return null;
                    size = 5 + BinaryPrimitives.ReadInt32LittleEndian(body[at..]);
                    break;
                default: return null;
            }
            if (size < 0 || at + size > body.Length) return null;
            at += size;
        }
        return null;
    }
}
