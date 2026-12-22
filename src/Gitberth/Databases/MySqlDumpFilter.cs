using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Databases;

/// <summary>
/// A MySQL or MariaDB dump on its way into an app's database, made fit for the app's own user, as imports into a managed
/// MySQL host do it: each DEFINER clause taken out (a view, trigger, routine or event is then the loading user's, who may
/// make it; naming another user needs a right only root has), the statements only root may run left out (MySQL's GTIDs,
/// binary logging's switch, replication's coordinates, any SET GLOBAL), and with <see cref="OneDatabase"/> a dump of one
/// database made with --databases (CREATE DATABASE, USE) loaded into the app's database instead. What it took out is
/// counted, so the import can say it. It reads a line at a time: the data's lines (INSERT, REPLACE: mysqldump writes every
/// row there, with each newline in a value escaped) go through byte for byte, never decoded, and so does a line too long to
/// hold (past <see cref="MaxLine"/>).
/// </summary>
public sealed partial class MySqlDumpFilter(Stream inner, bool stripDefiners = true) : Stream
{
    /// <summary>The longest line looked at; a longer one goes through as it is.</summary>
    internal const int MaxLine = 16 * 1024 * 1024;

    /// <summary>A dump of one database made with --databases goes into the app's: its CREATE DATABASE and USE lines are left out.</summary>
    public bool OneDatabase { get; init; }

    /// <summary>How many DEFINER clauses it took out.</summary>
    public int Definers { get; private set; }

    /// <summary>The statements only root may run that it left out, each as it began (a few at most).</summary>
    public List<string> LeftOut { get; } = [];

    /// <summary>How many statements it left out.</summary>
    public int LeftOutCount { get; private set; }

    /// <summary>The databases its CREATE DATABASE and USE lines named (with <see cref="OneDatabase"/>).</summary>
    public HashSet<string> Databases { get; } = new(StringComparer.Ordinal);

    private readonly byte[] _read = new byte[128 * 1024];
    private byte[] _line = new byte[64 * 1024];
    private int _lineLength;
    private bool _passing;      // the rest of a line too long to hold, going through as it is
    private bool _dropping;     // the rest of a statement left out, up to its ';'
    private bool _ended;
    private readonly MemoryStream _out = new();
    private int _outAt;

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

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var pending = (int)_out.Length - _outAt;
            if (pending > 0)
            {
                var n = Math.Min(pending, buffer.Length);
                _out.GetBuffer().AsMemory(_outAt, n).CopyTo(buffer);
                _outAt += n;
                if (_outAt == _out.Length)
                {
                    _out.SetLength(0);
                    _outAt = 0;
                }
                return n;
            }
            if (_ended) return 0;
            var read = await inner.ReadAsync(_read, cancellationToken);
            if (read == 0)
            {
                // A last line without its newline.
                if (_lineLength > 0 && !_passing) Line(_line.AsSpan(0, _lineLength), newline: false);
                _lineLength = 0;
                _ended = true;
                continue;
            }
            Take(_read.AsSpan(0, read));
        }
    }

    // What was read, cut into lines.
    private void Take(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length > 0)
        {
            var end = bytes.IndexOf((byte)'\n');
            var part = end < 0 ? bytes : bytes[..end];
            if (_passing)
            {
                _out.Write(part);
                if (end >= 0)
                {
                    _out.WriteByte((byte)'\n');
                    _passing = false;
                }
            }
            else if (_lineLength + part.Length > MaxLine)
            {
                // Too long to look at: what's held goes through, and the rest of the line after it.
                if (!_dropping) _out.Write(_line.AsSpan(0, _lineLength));
                if (!_dropping) _out.Write(part);
                _lineLength = 0;
                if (end >= 0)
                {
                    if (!_dropping) _out.WriteByte((byte)'\n');
                }
                else _passing = !_dropping;
            }
            else
            {
                if (_lineLength + part.Length > _line.Length) Array.Resize(ref _line, Math.Min(MaxLine, Math.Max(_line.Length * 2, _lineLength + part.Length)));
                part.CopyTo(_line.AsSpan(_lineLength));
                _lineLength += part.Length;
                if (end >= 0)
                {
                    Line(_line.AsSpan(0, _lineLength), newline: true);
                    _lineLength = 0;
                }
            }
            if (end < 0) break;
            bytes = bytes[(end + 1)..];
        }
    }

    private static ReadOnlySpan<byte> Insert => "INSERT "u8;
    private static ReadOnlySpan<byte> Replace => "REPLACE "u8;

    // One whole line: the data's as it is, anything else looked at.
    private void Line(ReadOnlySpan<byte> line, bool newline)
    {
        if (!_dropping && (line.StartsWith(Insert) || line.StartsWith(Replace)))
        {
            _out.Write(line);
            if (newline) _out.WriteByte((byte)'\n');
            return;
        }
        var text = Encoding.UTF8.GetString(line);
        if (_dropping)
        {
            if (EndsStatement(text)) _dropping = false;
            return;
        }
        var bare = Bare(text);
        if (RootOnly(bare))
        {
            Leave(text);
            _dropping = !EndsStatement(text);
            return;
        }
        if (OneDatabase && DatabaseLine(bare) is { } named)
        {
            Databases.Add(named);
            if (Databases.Count > 1)
                throw new InvalidDataException($"The file holds more than one database ({string.Join(", ", Databases.Order(StringComparer.Ordinal))}): dump only the one to import (mysqldump name > name.sql).");
            return;
        }
        if (stripDefiners && text.Contains("DEFINER", StringComparison.OrdinalIgnoreCase))
        {
            var count = 0;
            text = DefinerPattern().Replace(text, _ =>
            {
                count++;
                return "";
            });
            Definers += count;
        }
        _out.Write(Encoding.UTF8.GetBytes(text));
        if (newline) _out.WriteByte((byte)'\n');
    }

    private void Leave(string text)
    {
        LeftOutCount++;
        if (LeftOut.Count < 3) LeftOut.Add(text.Length > 80 ? text[..80] + "…" : text);
    }

    // A statement's text without what comes before it: blanks and a version comment's opening (/*!50717 , /*M!100101 ).
    internal static string Bare(string text)
    {
        var t = text.TrimStart();
        if (t.StartsWith("/*!", StringComparison.Ordinal) || t.StartsWith("/*M!", StringComparison.Ordinal))
        {
            var i = t.StartsWith("/*M!", StringComparison.Ordinal) ? 4 : 3;
            while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
            t = t[i..].TrimStart();
        }
        return t;
    }

    // A statement only root may run: global settings, GTIDs, binary logging's switch, replication's coordinates.
    internal static bool RootOnly(string bare) =>
        bare.StartsWith("SET @@GLOBAL.", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("SET GLOBAL ", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("SET @@SESSION.SQL_LOG_BIN", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("SET SQL_LOG_BIN", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("SET SESSION SQL_LOG_BIN", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("CHANGE MASTER ", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("CHANGE REPLICATION SOURCE ", StringComparison.OrdinalIgnoreCase)
        || bare.StartsWith("SET @@GLOBAL ", StringComparison.OrdinalIgnoreCase);

    // The database a CREATE DATABASE or USE line names; null for any other line.
    internal static string? DatabaseLine(string bare)
    {
        if (UsePattern().Match(bare) is { Success: true } use) return Unquote(use.Groups["name"].Value);
        if (CreateDatabasePattern().Match(bare) is { Success: true } create) return Unquote(create.Groups["name"].Value);
        return null;
    }

    private static string Unquote(string name) =>
        name.Length >= 2 && name[0] == '`' && name[^1] == '`' ? name[1..^1].Replace("``", "`", StringComparison.Ordinal) : name;

    // A line that ends its statement (the dropped statement's last line): its ';', maybe a version comment's end before it.
    private static bool EndsStatement(string text) => text.TrimEnd().EndsWith(';');

    [GeneratedRegex(@"DEFINER\s*=\s*(?:`(?:[^`]|``)*`|'(?:[^'\\]|''|\\.)*'|""(?:[^""]|"""")*""|[^\s@*/]+)\s*@\s*(?:`(?:[^`]|``)*`|'(?:[^'\\]|''|\\.)*'|""(?:[^""]|"""")*""|[^\s*/]+)\s?",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex DefinerPattern();

    [GeneratedRegex(@"^USE\s+(?<name>`(?:[^`]|``)+`|[A-Za-z0-9_$]+)\s*;", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex UsePattern();

    [GeneratedRegex(@"^CREATE\s+(?:DATABASE|SCHEMA)\s+(?:/\*!\d+\s+IF\s+NOT\s+EXISTS\s*\*/\s*|IF\s+NOT\s+EXISTS\s+)?(?<name>`(?:[^`]|``)+`|[A-Za-z0-9_$]+)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CreateDatabasePattern();

    /// <summary>What it took out, as a sentence for the import's message; null when it took nothing out.</summary>
    public string? Said()
    {
        var parts = new List<string>();
        if (Definers > 0)
            parts.Add($"{Definers} DEFINER clause{(Definers == 1 ? " was" : "s were")} taken out, so its views, triggers and routines are the app's user's");
        if (LeftOutCount > 0)
            parts.Add($"{LeftOutCount} statement{(LeftOutCount == 1 ? "" : "s")} only root may run {(LeftOutCount == 1 ? "was" : "were")} left out ({string.Join("; ", LeftOut)})");
        return parts.Count == 0 ? null : string.Join("; ", parts) + ".";
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _out.Dispose();
        base.Dispose(disposing);
    }
}
