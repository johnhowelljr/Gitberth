using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Gitberth.Agent;

/// <summary>
/// What a GET containers/{id}/logs asks for, as Docker reads it: which streams (stdout, stderr), the last N lines (tail, or
/// all), those written at or after since and at or before until (Unix seconds with up to nine decimals, or RFC 3339),
/// each with its time stamp (timestamps), and whether to go on as lines come (follow).
/// </summary>
internal sealed record LogQuery(bool Stdout, bool Stderr, int Tail, long Since, long Until, bool Timestamps, bool Follow)
{
    /// <summary>The query's parameters read; null and why when they can't be.</summary>
    public static (LogQuery? Query, string? Problem) From(IReadOnlyDictionary<string, string> query)
    {
        var stdout = Flag(query, "stdout");
        var stderr = Flag(query, "stderr");
        if (!stdout && !stderr) return (null, "Bad parameters: you must choose at least one stream");
        var tail = query.TryGetValue("tail", out var t) && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : -1;
        long since = 0, until = 0;
        if (query.TryGetValue("since", out var s) && s.Length > 0)
        {
            if (ParseTime(s) is not { } parsed) return (null, $"invalid value for \"since\": {s}");
            since = parsed;
        }
        if (query.TryGetValue("until", out var u) && u.Length > 0)
        {
            if (ParseTime(u) is not { } parsed) return (null, $"invalid value for \"until\": {u}");
            until = parsed;
        }
        return (new LogQuery(stdout, stderr, tail, since, until, Flag(query, "timestamps"), Flag(query, "follow")), null);
    }

    // Docker's booleans in a query: 1, true (any case); anything else is false.
    private static bool Flag(IReadOnlyDictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var v) && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>A time as Docker takes one: Unix seconds with up to nine decimals ("1733750000.123456789"), or RFC 3339; in nanoseconds.</summary>
    public static long? ParseTime(string text)
    {
        var dot = text.IndexOf('.');
        var whole = dot < 0 ? text : text[..dot];
        if (long.TryParse(whole, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds))
        {
            var fraction = dot < 0 ? "" : text[(dot + 1)..];
            if (fraction.Length > 9 || fraction.Any(c => !char.IsAsciiDigit(c))) return null;
            var nanos = fraction.Length == 0 ? 0 : long.Parse(fraction.PadRight(9, '0'), CultureInfo.InvariantCulture);
            return seconds * 1_000_000_000 + nanos;
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? LogRecord.Nanos(at.UtcDateTime)
            : null;
    }

    /// <summary>Whether a time is past the query's until: a follow ends there, as Docker's does. Never without one.</summary>
    public bool Over(long nanos) => Until > 0 && nanos > Until;

    /// <summary>Whether a record is one the query wants (its stream and time); the tail is taken after.</summary>
    public bool Wants(LogRecord r) =>
        (r.Stream == 1 ? Stdout : Stderr) && (Since <= 0 || r.Time >= Since) && (Until <= 0 || r.Time <= Until);

    /// <summary>The records the query wants of those given, oldest first: the last <see cref="Tail"/> of them when it says.</summary>
    public IEnumerable<LogRecord> Select(IEnumerable<LogRecord> records)
    {
        if (Tail < 0) return records.Where(Wants);
        if (Tail == 0) return [];
        var last = new Queue<LogRecord>(Math.Min(Tail, 4096));
        foreach (var r in records)
        {
            if (!Wants(r)) continue;
            if (last.Count == Tail) last.Dequeue();
            last.Enqueue(r);
        }
        return last;
    }

    /// <summary>One record as Docker's frame: the 8-byte header (stream, three zeros, big-endian size), then the line, with its stamp when asked.</summary>
    public void WriteFrame(Stream to, LogRecord r)
    {
        Span<byte> stamp = stackalloc byte[40];
        var stampLength = Timestamps ? Stamp(r.Time, stamp) : 0;
        Span<byte> header = stackalloc byte[8];
        header.Clear();
        header[0] = r.Stream;
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)(stampLength + r.Payload.Length));
        to.Write(header);
        if (stampLength > 0) to.Write(stamp[..stampLength]);
        to.Write(r.Payload);
    }

    /// <summary>Docker's stamp for a log line and its space: RFC 3339 with nine decimals, in UTC ("2026-12-09T15:04:05.123456789Z ").</summary>
    public static int Stamp(long nanos, Span<byte> into)
    {
        var seconds = Math.DivRem(nanos, 1_000_000_000L, out var rest);
        if (rest < 0)
        {
            seconds--;
            rest += 1_000_000_000L;
        }
        var at = DateTime.UnixEpoch.AddSeconds(seconds);
        var text = at.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "." + rest.ToString("D9", CultureInfo.InvariantCulture) + "Z ";
        return Encoding.ASCII.GetBytes(text, into);
    }
}
