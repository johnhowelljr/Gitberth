using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Gitberth.Logs;

/// <summary>
/// Reads a followed log stream (GET containers/{id}/logs?follow=1&amp;timestamps=1) into lines, as its bytes come. Without
/// a TTY Docker sends frames: one byte for the stream (1 stdout, 2 stderr), three of padding, a big-endian length, then
/// that many bytes. With a TTY it sends the bytes as they were written, stdout and stderr together. Either way each line
/// starts with Docker's time stamp (RFC 3339, up to nine digits of a second) and a space. A line Docker split (it does past
/// 16 KB) comes in parts, each with a stamp of its own: the parts are joined under the first one's. A line is kept to
/// <see cref="MaxLine"/> characters.
/// </summary>
public sealed class LogFrames(bool tty)
{
    /// <summary>The longest line kept, in characters; the rest is cut, and "…" says so.</summary>
    public const int MaxLine = 16 * 1024;

    // A part waiting for its line's end, by stream, as bytes (a character may be split between frames).
    private readonly List<byte> _out = [], _err = [];
    private readonly List<byte> _frame = [];
    private readonly bool _tty = tty;
    // A frame's parts already given as a line's start, so the next part's own stamp is dropped.
    private bool _outOpen, _errOpen;
    private DateTime _outTime, _errTime;

    /// <summary>Takes the next bytes of the stream and adds every line they complete to <paramref name="lines"/>.</summary>
    public void Push(ReadOnlySpan<byte> data, List<RawLine> lines)
    {
        if (_tty)
        {
            Payload(LogStreamKind.Stdout, data, lines, framed: false);
            return;
        }
        Append(_frame, data);
        var start = 0;
        var span = CollectionsMarshal.AsSpan(_frame);
        while (span.Length - start >= 8)
        {
            var header = span.Slice(start, 8);
            var size = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);
            if (header[0] > 2 || header[1] != 0 || header[2] != 0 || header[3] != 0)
            {
                // Not a frame after all (an engine that didn't frame it): read the rest as it is.
                Payload(LogStreamKind.Stdout, span[start..], lines, framed: false);
                start = span.Length;
                break;
            }
            if (span.Length - start - 8 < size) break;
            var kind = header[0] == 2 ? LogStreamKind.Stderr : LogStreamKind.Stdout;
            Payload(kind, span.Slice(start + 8, (int)size), lines, framed: true);
            start += 8 + (int)size;
        }
        if (start > 0) _frame.RemoveRange(0, start);
    }

    /// <summary>What's left when the stream ends: a last line without its end, given as it is.</summary>
    public void Flush(List<RawLine> lines)
    {
        foreach (var kind in new[] { LogStreamKind.Stdout, LogStreamKind.Stderr })
        {
            var pending = kind == LogStreamKind.Stdout ? _out : _err;
            if (pending.Count > 0) lines.Add(Line(kind, [.. pending]));
            pending.Clear();
            SetOpen(kind, false);
        }
    }

    private void Payload(LogStreamKind kind, ReadOnlySpan<byte> payload, List<RawLine> lines, bool framed)
    {
        var pending = kind == LogStreamKind.Stdout ? _out : _err;
        // A frame that goes on with a line Docker split carries a stamp of its own: the line keeps its first one.
        if (framed && Open(kind) && StampLength(payload) is var stamp and > 0) payload = payload[stamp..];
        while (payload.Length > 0)
        {
            var end = payload.IndexOf((byte)'\n');
            if (end < 0)
            {
                Append(pending, payload);
                SetOpen(kind, framed);
                // A line that never ends is given in pieces of the longest kept, so memory stays bounded.
                if (pending.Count > MaxLine * 4)
                {
                    lines.Add(Line(kind, [.. pending]));
                    pending.Clear();
                    SetOpen(kind, false);
                }
                return;
            }
            Append(pending, payload[..end]);
            lines.Add(Line(kind, [.. pending]));
            pending.Clear();
            SetOpen(kind, false);
            payload = payload[(end + 1)..];
        }
    }

    private static void Append(List<byte> to, ReadOnlySpan<byte> bytes)
    {
        var at = to.Count;
        CollectionsMarshal.SetCount(to, at + bytes.Length);
        bytes.CopyTo(CollectionsMarshal.AsSpan(to)[at..]);
    }

    private bool Open(LogStreamKind kind) => kind == LogStreamKind.Stdout ? _outOpen : _errOpen;

    private void SetOpen(LogStreamKind kind, bool open)
    {
        if (kind == LogStreamKind.Stdout) _outOpen = open; else _errOpen = open;
    }

    private RawLine Line(LogStreamKind kind, byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var time = DateTime.UtcNow;
        if (ParseStamp(text, out var stamped, out var length))
        {
            time = stamped;
            text = text[length..];
        }
        else if ((kind == LogStreamKind.Stdout ? _outTime : _errTime) is { Ticks: > 0 } last)
        {
            time = last;
        }
        if (kind == LogStreamKind.Stdout) _outTime = time; else _errTime = time;
        text = text.TrimEnd('\r');
        if (text.Length > MaxLine) text = text[..(MaxLine - 1)] + "…";
        return new RawLine(kind, time, text);
    }

    // The length of a stamp and its space at the start of a part, or 0.
    private static int StampLength(ReadOnlySpan<byte> payload)
    {
        var space = payload[..Math.Min(payload.Length, 40)].IndexOf((byte)' ');
        if (space < 20) return 0;
        return ParseStamp(Encoding.ASCII.GetString(payload[..(space + 1)]), out _, out var length) ? length : 0;
    }

    /// <summary>
    /// Docker's stamp at the start of a line, "2026-11-28T21:31:00.123456789Z " (Go's RFC 3339 with nanoseconds, trailing
    /// zeros dropped), as UTC to the tenth of a microsecond; <paramref name="length"/> takes its space too.
    /// </summary>
    public static bool ParseStamp(string text, out DateTime time, out int length)
    {
        time = default;
        length = 0;
        var space = text.IndexOf(' ', StringComparison.Ordinal);
        if (space < 20 || space > 40 || text[4] != '-' || text[10] != 'T') return false;
        var stamp = text.AsSpan(0, space);
        if (!DateTime.TryParseExact(stamp[..19], "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var seconds)) return false;
        var rest = stamp[19..];
        long ticks = 0;
        if (rest.Length > 0 && rest[0] == '.')
        {
            var digits = 0;
            var i = 1;
            for (; i < rest.Length && char.IsAsciiDigit(rest[i]); i++, digits++)
                if (digits < 7) ticks = ticks * 10 + (rest[i] - '0');
            for (var pad = Math.Min(digits, 7); pad < 7; pad++) ticks *= 10;
            rest = rest[i..];
        }
        var offset = TimeSpan.Zero;
        if (rest is "Z" or "z") { }
        else if (rest.Length == 6 && rest[0] is '+' or '-' && TimeSpan.TryParseExact(rest[1..], @"hh\:mm", CultureInfo.InvariantCulture, out var o))
            offset = rest[0] == '-' ? -o : o;
        else return false;
        time = DateTime.SpecifyKind(seconds.AddTicks(ticks) - offset, DateTimeKind.Utc);
        length = space + 1;
        return true;
    }
}
