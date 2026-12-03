namespace Gitberth.Logs;

/// <summary>Where a kept line came from: the container's stdout or stderr, or a marker of Gitberth's own (a deploy, a restart, lines skipped).</summary>
public enum LogStreamKind { Marker = 0, Stdout = 1, Stderr = 2 }

/// <summary>Which of an app's streams the History shows. Markers show with either.</summary>
public enum LogStreams { All, Stdout, Stderr }

/// <summary>One line as Docker gave it: its stream, Docker's time stamp and its text.</summary>
public readonly record struct RawLine(LogStreamKind Stream, DateTime Time, string Text);

/// <summary>
/// Whose output a line is, as the log store keeps it: by app, so it lasts through deploys, restarts and recreates.
/// <paramref name="Key"/> is "app:&lt;slug&gt;" (with "/&lt;service&gt;" for a Compose service, "/db:&lt;name&gt;" for an
/// app's own database) for a container Gitberth made, else "ctr:&lt;container name&gt;".
/// </summary>
/// <param name="App">What a destination calls the app: its slug, or the container's name.</param>
/// <param name="Own">
/// Gitberth's own container: its lines are kept like any other's, but a destination for every app leaves them out; one
/// that chose Gitberth's container gets them.
/// </param>
public sealed record LogSource(string Key, string App, string Container, bool Own = false);

/// <summary>A line on its way to the store and to the destinations.</summary>
public sealed record PendingLine(LogSource Source, string ContainerId, DateTime Time, LogStreamKind Stream, string Text)
{
    /// <summary>About what it takes in memory while it waits in a queue: its text, two bytes a character, and the rest of it.</summary>
    public long Memory => 2L * Text.Length + 96;
}

/// <summary>A kept line as the History shows it.</summary>
public sealed record HistoryLine(long Id, DateTime Time, LogStreamKind Stream, string Text);

/// <summary>Where the History's next page (older lines) starts: before this line.</summary>
public readonly record struct LogCursor(long Ticks, long Id);

/// <summary>What the History asks the store for.</summary>
/// <param name="Keys">The app's source keys (<see cref="LogSource.Key"/>): one, or its old and new forms.</param>
/// <param name="From">The range's start, inclusive; null for the oldest kept.</param>
/// <param name="To">The range's end, exclusive; null for now on.</param>
/// <param name="Search">The words and "quoted phrases" typed, or null.</param>
/// <param name="Before">Older than this line: the next page.</param>
public sealed record LogQuery(IReadOnlyList<string> Keys, DateTime? From, DateTime? To, string? Search, LogStreams Streams,
    LogCursor? Before = null, int Limit = 500);

/// <summary>A page of the History: its lines oldest first, and whether older ones match too.</summary>
public sealed record LogPage(IReadOnlyList<HistoryLine> Lines, bool More, LogCursor? Next)
{
    public static readonly LogPage Empty = new([], false, null);
}

/// <summary>How big the store is: what it uses, the file on disk, its oldest line and about how many lines it keeps.</summary>
public sealed record LogStoreSize(long UsedBytes, long FileBytes, DateTime? Oldest, long Lines);

/// <summary>What a trim removed.</summary>
public sealed record TrimResult(long Removed, long UsedBytesAfter);
