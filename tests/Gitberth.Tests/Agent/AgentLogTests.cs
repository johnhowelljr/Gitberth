using System.Buffers.Binary;
using System.Text;
using Gitberth.Agent;
using Gitberth.Logs;
using Gitberth.Network;
using LogQuery = Gitberth.Agent.LogQuery;
using LogStore = Gitberth.Agent.LogStore;

namespace Gitberth.Tests.Agent;

/// <summary>The app's output as the agent keeps it (its store, cut into lines, capped and rotated) and gives it back in Docker's shapes.</summary>
public sealed class AgentLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gbagent-logs-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static long At(int second) => LogRecord.Nanos(new DateTime(2026, 12, 9, 15, 0, second, DateTimeKind.Utc));

    private static List<string> Texts(IEnumerable<LogRecord> records) => [.. records.Select(r => $"{r.Stream}:{Encoding.UTF8.GetString(r.Payload)}")];

    [Fact]
    public void Keeps_each_line_with_its_stream_and_time_and_reads_them_back_in_order()
    {
        using var store = LogStore.Open(_dir);
        store.Append(1, At(1), "one\n"u8);
        store.Append(2, At(2), "two\n"u8);
        store.Append(1, At(3), "three"u8);

        using var snapshot = store.Snapshot(follow: false);
        var kept = snapshot.Kept().ToList();
        Assert.Equal(["1:one\n", "2:two\n", "1:three"], Texts(kept));
        Assert.Equal(new DateTime(2026, 12, 9, 15, 0, 2, DateTimeKind.Utc), kept[1].At);
        Assert.Null(snapshot.Follow);

        // The file is Docker's frame header with the time after it: [stream, 0, 0, 0, size][time].
        var bytes = File.ReadAllBytes(Path.Combine(_dir, LogStore.CurrentName));
        Assert.Equal(3 * LogStore.HeaderSize + 4 + 4 + 5, bytes.Length);
        Assert.Equal((byte)1, bytes[0]);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)));
        Assert.Equal(At(1), BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(8)));
    }

    [Fact]
    public void Becomes_the_previous_file_at_its_cap_and_keeps_only_one_before()
    {
        using var store = LogStore.Open(_dir, cap: 3 * (LogStore.HeaderSize + 4));
        for (var i = 0; i < 10; i++) store.Append(1, At(i), Encoding.ASCII.GetBytes($"l{i:D2}\n"));
        store.Flush();

        Assert.True(File.Exists(Path.Combine(_dir, LogStore.PreviousName)));
        Assert.True(new FileInfo(Path.Combine(_dir, LogStore.CurrentName)).Length <= store.Cap);
        using var snapshot = store.Snapshot(follow: false);
        // Two files of three lines at most: the newest six, oldest first, nothing lost between them.
        Assert.Equal(["1:l06\n", "1:l07\n", "1:l08\n", "1:l09\n"], Texts(snapshot.Kept()).TakeLast(4));
        Assert.InRange(snapshot.Kept().Count(), 4, 6);
    }

    [Fact]
    public void Leaves_out_a_record_cut_short_and_writes_after_the_last_whole_one()
    {
        using (var store = LogStore.Open(_dir))
        {
            store.Append(1, At(1), "whole\n"u8);
            store.Append(2, At(2), "cut\n"u8);
        }
        var path = Path.Combine(_dir, LogStore.CurrentName);
        var length = new FileInfo(path).Length;
        using (var file = new FileStream(path, FileMode.Open)) file.SetLength(length - 2);

        using (var again = LogStore.Open(_dir))
        {
            using (var before = again.Snapshot(follow: false)) Assert.Equal(["1:whole\n"], Texts(before.Kept()));
            again.Append(1, At(3), "after\n"u8);
            using var after = again.Snapshot(follow: false);
            Assert.Equal(["1:whole\n", "1:after\n"], Texts(after.Kept()));
        }

        // A damaged header ends the records there.
        var bytes = File.ReadAllBytes(path);
        bytes[LogStore.HeaderSize + 6 + 1] = 9;
        Assert.Equal(["1:whole\n"], Texts(LogStore.Records(new MemoryStream(bytes), bytes.Length)));
    }

    [Fact]
    public async Task Gives_a_follower_what_comes_after_its_snapshot_until_the_app_ends()
    {
        using var store = LogStore.Open(_dir);
        store.Append(1, At(1), "before\n"u8);
        using var snapshot = store.Snapshot(follow: true);
        store.Append(2, At(2), "after\n"u8);

        Assert.Equal(["1:before\n"], Texts(snapshot.Kept()));
        var next = await snapshot.Follow!.ReadAsync();
        Assert.Equal("2:after\n", Texts([next])[0]);

        store.Close();
        Assert.False(await snapshot.Follow.WaitToReadAsync());
        // Closed: nothing more is kept, and a new follower ends at once.
        store.Append(1, At(3), "too late\n"u8);
        using var late = store.Snapshot(follow: true);
        Assert.False(await late.Follow!.WaitToReadAsync());
        Assert.Equal(["1:before\n", "2:after\n"], Texts(late.Kept()));
    }

    [Fact]
    public async Task Lets_go_of_a_follower_that_falls_too_far_behind()
    {
        using var store = LogStore.Open(_dir);
        using var snapshot = store.Snapshot(follow: true);
        for (var i = 0; i <= LogStore.FollowerBacklog; i++) store.Append(1, At(1), "x\n"u8);

        var reader = snapshot.Follow!;
        while (reader.TryRead(out _))
        {
        }
        await Assert.ThrowsAsync<TimeoutException>(async () => await reader.WaitToReadAsync());
        // One that's let go is gone; a snapshot's end lets go of its own.
        snapshot.Dispose();
        store.Append(1, At(2), "more\n"u8);
    }

    [Fact]
    public async Task Lets_go_of_a_follower_whose_backlog_passes_its_bytes()
    {
        using var store = LogStore.Open(_dir);
        using var snapshot = store.Snapshot(follow: true);
        // Long lines come in 16 KiB parts: 4 MiB of them and one more, for a follower that reads nothing meanwhile (its host
        // frozen, say).
        var part = new byte[LineSplitter.MaxLine];
        for (var i = 0; i <= 4 * 1024 * 1024 / part.Length; i++) store.Append(1, At(1), part);

        var reader = snapshot.Follow!;
        var held = 0;
        while (reader.TryRead(out _)) held++;
        var next = reader.WaitToReadAsync().AsTask();
        Assert.True(next.IsCompleted, $"A follower more than 4 MiB behind is still held ({held} parts of 16 KiB).");
        await Assert.ThrowsAsync<TimeoutException>(() => next);
        Assert.InRange(held * part.Length, 1, 4 * 1024 * 1024);
    }

    [Fact]
    public void Drops_what_the_console_has_no_room_for_while_it_takes_nothing()
    {
        using var stuck = new ManualResetEventSlim();
        long written = 0;
        var console = new ConsoleCopy((_, bytes) =>
        {
            stuck.Wait();
            Interlocked.Add(ref written, bytes.Length);
        });
        // 12.5 MiB of output, read 64 KiB at a time, while the console takes nothing (a paused console).
        var read = new byte[64 * 1024];
        for (var i = 0; i < 200; i++) console.Copy(1, read);
        stuck.Set();
        console.Complete(TimeSpan.FromSeconds(30));

        Assert.InRange(Interlocked.Read(ref written), read.Length, 4 * 1024 * 1024 + read.Length);
    }

    [Fact]
    public void Cuts_output_into_lines_and_long_ones_into_dockers_parts()
    {
        var splitter = new LineSplitter(maxLine: 8);
        var lines = new List<string>();
        void Take(ReadOnlySpan<byte> line) => lines.Add(Encoding.ASCII.GetString(line));

        splitter.Push("a\nbb\nc"u8, Take);
        Assert.Equal(["a\n", "bb\n"], lines);
        splitter.Push("cc\n0123456789abcdefXY"u8, Take);
        Assert.Equal(["a\n", "bb\n", "ccc\n", "01234567", "89abcdef"], lines);
        splitter.Push("Z\n12345678"u8, Take);
        Assert.Equal(["a\n", "bb\n", "ccc\n", "01234567", "89abcdef", "XYZ\n", "12345678"], lines);
        splitter.Flush(Take);
        splitter.Push("end"u8, Take);
        splitter.Flush(Take);
        splitter.Flush(Take);
        Assert.Equal(["a\n", "bb\n", "ccc\n", "01234567", "89abcdef", "XYZ\n", "12345678", "end"], lines);
        Assert.Equal(16 * 1024, LineSplitter.MaxLine);
    }

    [Fact]
    public void Pumps_a_stream_into_the_store_line_by_line_and_onto_the_console()
    {
        using var store = LogStore.Open(_dir);
        var before = LogRecord.Nanos(DateTime.UtcNow);
        LogPump.Run(new MemoryStream("first\nsecond\nno end"u8.ToArray()), 2, store, console: null);

        using var snapshot = store.Snapshot(follow: false);
        var kept = snapshot.Kept().ToList();
        Assert.Equal(["2:first\n", "2:second\n", "2:no end"], Texts(kept));
        Assert.All(kept, r => Assert.InRange(r.Time, before, LogRecord.Nanos(DateTime.UtcNow)));

        // A stream that fails ends the pump as its end would.
        LogPump.Run(new Failing(), 1, store, null);
        var console = new ConsoleCopy();
        console.Copy(1, ""u8);
        console.Complete(TimeSpan.FromSeconds(5));
    }

    private sealed class Failing : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("gone");
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public void Reads_a_logs_query_as_docker_does()
    {
        LogQuery Q(params (string, string)[] p) => LogQuery.From(p.ToDictionary(x => x.Item1, x => x.Item2)).Query!;

        Assert.Equal(new LogQuery(true, true, 10, 0, 0, false, false), Q(("stdout", "1"), ("stderr", "true"), ("tail", "10")));
        Assert.Equal(new LogQuery(true, false, -1, 1_733_750_000_123_456_789, 0, true, true),
            Q(("stdout", "True"), ("tail", "all"), ("since", "1733750000.123456789"), ("timestamps", "1"), ("follow", "1")));
        Assert.Equal(1_733_750_000_500_000_000, Q(("stdout", "1"), ("since", "1733750000.5")).Since);
        Assert.Equal(LogRecord.Nanos(new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc)), Q(("stderr", "1"), ("until", "2026-12-09T15:00:00Z")).Until);
        Assert.Equal(-1, Q(("stdout", "1"), ("tail", "-5")).Tail);

        Assert.Equal("Bad parameters: you must choose at least one stream", LogQuery.From(new Dictionary<string, string> { ["stdout"] = "0" }).Problem);
        Assert.Contains("since", LogQuery.From(new Dictionary<string, string> { ["stdout"] = "1", ["since"] = "soon" }).Problem);
        Assert.Contains("until", LogQuery.From(new Dictionary<string, string> { ["stdout"] = "1", ["until"] = "1.2345678901" }).Problem);
        Assert.Null(LogQuery.ParseTime("12.3x"));
        Assert.Equal(1_000_000_000, LogQuery.ParseTime("1"));
    }

    [Fact]
    public void Selects_by_stream_time_and_tail_and_writes_dockers_frames()
    {
        var records = new[]
        {
            new LogRecord(1, At(1), "a\n"u8.ToArray()), new LogRecord(2, At(2), "b\n"u8.ToArray()),
            new LogRecord(1, At(3), "c\n"u8.ToArray()), new LogRecord(1, At(4), "d\n"u8.ToArray()),
        };
        Assert.Equal(["1:c\n", "1:d\n"], Texts(new LogQuery(true, true, 2, 0, 0, false, false).Select(records)));
        Assert.Equal(["2:b\n"], Texts(new LogQuery(false, true, -1, 0, 0, false, false).Select(records)));
        Assert.Equal(["2:b\n", "1:c\n"], Texts(new LogQuery(true, true, -1, At(2), At(3), false, false).Select(records)));
        Assert.Empty(new LogQuery(true, true, 0, 0, 0, false, false).Select(records));
        Assert.Equal(["1:d\n"], Texts(new LogQuery(true, false, 1, At(2), 0, false, false).Select(records)));

        // Frames, as LogStream.Text and LogFrames read them: without and with Docker's stamps.
        using var plain = new MemoryStream();
        foreach (var r in records) new LogQuery(true, true, -1, 0, 0, false, false).WriteFrame(plain, r);
        Assert.Equal("a\nb\nc\nd\n", LogStream.Text(plain.ToArray(), tty: false));
        using var stamped = new MemoryStream();
        new LogQuery(true, true, -1, 0, 0, true, false).WriteFrame(stamped, new LogRecord(2, At(5) + 123_456_789, "e\n"u8.ToArray()));
        Assert.Equal("2026-12-09T15:00:05.123456789Z e\n", Encoding.ASCII.GetString(stamped.ToArray(), 8, (int)stamped.Length - 8));
        Assert.Equal(2, stamped.ToArray()[0]);
        var lines = new List<RawLine>();
        var frames = new LogFrames(tty: false);
        frames.Push(stamped.ToArray(), lines);
        Assert.Equal((LogStreamKind.Stderr, "e"), (lines.Single().Stream, lines.Single().Text));
        Assert.Equal(new DateTime(2026, 12, 9, 15, 0, 5, DateTimeKind.Utc).AddTicks(1_234_567), lines.Single().Time);

        // Before 1970 the stamp still counts back from it.
        Span<byte> early = stackalloc byte[40];
        Assert.Equal("1969-12-31T23:59:59.500000000Z ", Encoding.ASCII.GetString(early[..LogQuery.Stamp(-500_000_000, early)]));
    }
}
