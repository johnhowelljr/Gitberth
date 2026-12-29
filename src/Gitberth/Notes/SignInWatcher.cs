using Gitberth.Logs;

namespace Gitberth.Notes;

/// <summary>
/// Reads the first output of each new or restarted container, as the log collector follows it, for what the app prints about
/// signing in to it (<see cref="SignInReader"/>), and saves it in the app's notes: a password an app makes at its first
/// start is said once, and is gone with its log. Gitberth's own container and an app's database server aren't read.
/// </summary>
public sealed class SignInWatcher(NotesService notes, ILogger<SignInWatcher> logger)
{
    /// <summary>How long after a start its output is read: GitLab says where its password is after about five minutes.</summary>
    public static readonly TimeSpan For = TimeSpan.FromMinutes(10);

    /// <summary>How many lines of a start are read.</summary>
    public const int Lines = 5000;

    /// <summary>A container started: what reads its first lines; null for one that isn't read.</summary>
    public SignInWatch? Begin(LogSource source, DateTime started) =>
        source.Own || source.Key.Contains("/db:", StringComparison.Ordinal) ? null : new SignInWatch(this, source, started + For);

    internal async Task SaveAsync(LogSource source, IReadOnlyList<FoundDetail> found)
    {
        try
        {
            await notes.SaveFoundAsync(source, found);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't save what {Container} printed about signing in to it; it's in its log", source.Container);
        }
    }
}

/// <summary>One start of a container, read until its time or its lines are up. Saving never holds up the one that reads.</summary>
public sealed class SignInWatch(SignInWatcher watcher, LogSource source, DateTime until)
{
    private readonly SignInReader _reader = new();
    private int _lines;

    /// <summary>What's found is saved in the order it was said.</summary>
    internal Task Saving { get; private set; } = Task.CompletedTask;

    /// <summary>Reads a line. False once no more of this start is read.</summary>
    public bool Read(RawLine line)
    {
        if (line.Time > until || ++_lines > SignInWatcher.Lines) return false;
        if (line.Stream != LogStreamKind.Marker && _reader.Read(line.Text) is { Count: > 0 } found)
            Saving = Saving.ContinueWith(_ => watcher.SaveAsync(source, found), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        return true;
    }
}
