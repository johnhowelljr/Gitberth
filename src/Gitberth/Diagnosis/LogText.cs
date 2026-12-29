using System.Text.RegularExpressions;
using Gitberth.Railpack;

namespace Gitberth.Diagnosis;

/// <summary>
/// Who wrote a line of a deploy's log: Gitberth itself, the build, or the app (its container's output, its release
/// command's). Aside is what the build says that isn't about its failure: BuildKit's own words, and the steps that went well.
/// </summary>
public enum LogPart { Gitberth, Build, App, Aside }

public readonly record struct LogEntry(string Text, LogPart Part);

/// <summary>
/// Who says how an app's image is built: Gitberth, from what it found in the repo and the app's build settings; a Dockerfile
/// of the app's own (the repo's, or the one in its settings), which those settings don't change; or Railpack.
/// </summary>
public enum ImageBuilder { Gitberth, Dockerfile, Railpack }

/// <summary>
/// A deploy's log, or a container's output, as the rules read it: each line without its time, and who wrote it. A deploy's
/// log has Gitberth's steps ("==> Starting the new container"), the build's output between them (each line with BuildKit's
/// number of its step and the seconds since that step began), and, when the new version didn't make it, the container's
/// last output, indented.
/// </summary>
public sealed partial class LogText
{
    /// <summary>How a line that's shown as evidence is cut.</summary>
    public const int MaxLine = 240;

    // How much of a line is read: a build may write a whole bundle on one, and what matters is near its start.
    private const int Read = 2000;

    // How many lines of the build and of the app are read: what stopped them is near their end.
    private const int Last = 2000;

    private LogText(IReadOnlyList<LogEntry> lines)
    {
        Lines = lines;
        App = [.. lines.Where(l => l.Part == LogPart.App).TakeLast(Last).Select(l => l.Text)];
        Build = [.. lines.Where(l => l.Part == LogPart.Build).TakeLast(Last).Select(l => l.Text)];
        Said = [.. Build, .. App];
    }

    public static readonly LogText Empty = new([]);

    public IReadOnlyList<LogEntry> Lines { get; }

    /// <summary>The image was built (or there was nothing to build): what failed after that is its start, or a check of it.</summary>
    public bool Started { get; private init; }

    /// <summary>
    /// The docker run line of the container it started: what that container was given, which the settings may have changed
    /// since. Null when the deploy never got that far, and for a container's output.
    /// </summary>
    public string? Ran { get; private init; }

    /// <summary>
    /// The step of the build that failed: the Dockerfile's line ("COPY --from=build /app/dist /srv"), or what BuildKit does
    /// by itself ("load metadata for ghcr.io/acme/base:1"). Null when none did, or the engine doesn't name it.
    /// </summary>
    public string? FailedStep { get; private init; }

    /// <summary>Who said how to build it, as the deploy's own steps tell; null when they don't (the log is cut, or it never got there).</summary>
    public ImageBuilder? Builder { get; private init; }

    /// <summary>What the app wrote.</summary>
    public IReadOnlyList<string> App { get; }

    /// <summary>What the build wrote: the step of it that failed, once one did.</summary>
    public IReadOnlyList<string> Build { get; }

    /// <summary>The build's lines, then the app's.</summary>
    public IReadOnlyList<string> Said { get; }

    /// <summary>Reads a deploy's log, or the end of a long one.</summary>
    public static LogText OfDeploy(IEnumerable<string> lines)
    {
        var read = new List<LogEntry>();
        // A log begins with a step. The end of one that's cut begins in the build, which is what makes it long.
        var part = LogPart.Build;
        var started = false;
        var ran = new List<string>();
        var running = false;
        ImageBuilder? builder = null;
        var build = new BuildReader(read);
        foreach (var raw in lines)
        {
            var text = Plain(Time().Replace(raw, "", 1)).TrimEnd();
            if (text.StartsWith("==> ", StringComparison.Ordinal))
            {
                running = false;
                var step = text[4..];
                builder = BuilderOf(step) ?? builder;
                if (Starting().IsMatch(step)) started = true;
                part = AppsOwn().IsMatch(step) ? LogPart.App
                    : started ? LogPart.Gitberth : LogPart.Build;
                read.Add(new(step, LogPart.Gitberth));
                continue;
            }
            if (text.Length == 0) continue;
            if (started && part == LogPart.Gitberth && text.StartsWith("docker run ", StringComparison.Ordinal))
            {
                // A second try's (the web port moved) stands for the first's.
                running = true;
                ran.Clear();
            }
            if (running) ran.Add(text.Trim());
            if (text.StartsWith("warning: ", StringComparison.Ordinal)) read.Add(new(text, LogPart.Gitberth));
            else if (part == LogPart.Build) build.Add(text.Trim());
            else read.Add(new(text.Trim(), part));
        }
        build.End();
        return new LogText(read) { Started = started, Ran = ran.Count > 0 ? string.Join(' ', ran) + " " : null, FailedStep = build.FailedStep, Builder = builder };
    }

    private static ImageBuilder? BuilderOf(string step) =>
        step.StartsWith("Using the repo's ", StringComparison.Ordinal) || step == "Using your custom Dockerfile" ? ImageBuilder.Dockerfile
        : step is RailpackText.Chosen or RailpackText.Fallback ? ImageBuilder.Railpack
        : step.StartsWith("Detected ", StringComparison.Ordinal) ? ImageBuilder.Gitberth : null;

    // The build's lines, without what BuildKit puts before them. It runs steps side by side, so their lines are mixed: once
    // one failed, the others' say nothing about it. An engine without BuildKit has none of this, and its lines stay as they are.
    private sealed class BuildReader(List<LogEntry> read)
    {
        // The lines that say nothing about a step that failed, unless they're its own; no step for what's outside BuildKit's.
        private readonly List<(int Line, string? Step)> wrote = [];
        private readonly HashSet<string> failed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> named = new(StringComparer.Ordinal);
        private bool numbered;
        private bool repeats;

        /// <summary>The first step that failed, as BuildKit named it, without the "[build 3/5]" before it.</summary>
        public string? FailedStep { get; private set; }

        public void Add(string text)
        {
            if (Step().Match(text) is { Success: true } m)
            {
                var step = m.Groups["step"].Value;
                (numbered, repeats) = (true, false);
                if (m.Groups["wrote"] is { Success: true } line)
                {
                    if (line.Value.Trim() is not { Length: > 0 } said) return;
                    wrote.Add((read.Count, step));
                    read.Add(new(said, LogPart.Build));
                }
                else if (m.Groups["failed"] is { Success: true } why)
                {
                    failed.Add(step);
                    FailedStep ??= named.GetValueOrDefault(step);
                    read.Add(new(why.Value, LogPart.Build));
                }
                else
                {
                    var own = m.Groups["own"].Value;
                    if (own.StartsWith('[') && own.IndexOf("] ", StringComparison.Ordinal) is > 0 and var end) named[step] = own[(end + 2)..];
                    // Compose builds each service's image: this one's begins, so the one before it was built.
                    if (own.StartsWith("[internal] load build definition", StringComparison.Ordinal)) SetAside(_ => true);
                    read.Add(new(text, LogPart.Aside));
                }
                return;
            }
            // It ends with the last lines again and the Dockerfile around the step, between dashes. Only its last words are new.
            var last = text.StartsWith("ERROR: ", StringComparison.Ordinal);
            repeats |= numbered && text.StartsWith("------", StringComparison.Ordinal);
            if (!last) wrote.Add((read.Count, null));
            read.Add(new(text, repeats && !last ? LogPart.Aside : LogPart.Build));
        }

        public void End()
        {
            if (failed.Count > 0) SetAside(step => step is null || !failed.Contains(step));
        }

        private void SetAside(Func<string?, bool> which)
        {
            foreach (var (line, step) in wrote.Where(w => which(w.Step)))
                read[line] = read[line] with { Part = LogPart.Aside };
            wrote.Clear();
        }
    }

    /// <summary>Reads a container's own output.</summary>
    public static LogText OfContainer(IEnumerable<string> lines) =>
        new([.. lines.Select(l => Plain(l).Trim()).Where(l => l.Length > 0).Select(l => new LogEntry(l, LogPart.App))]) { Started = true };

    /// <summary>A line without a terminal's colors, and no more of it than is read.</summary>
    internal static string Plain(string line)
    {
        var text = Colors().Replace(line.Length > Read ? line[..Read] : line, "");
        // .NET's JSON logs write quotes by their number.
        return text.Contains(@"\u00", StringComparison.Ordinal) ? text.Replace(@"\u0027", "'", StringComparison.Ordinal).Replace(@"\u0022", "\"", StringComparison.Ordinal) : text;
    }

    /// <summary>The line as evidence: around the match when it's long, so what matters is in it.</summary>
    public static string Quote(string line, Match? match = null)
    {
        var text = line.Trim();
        if (text.Length <= MaxLine) return text;
        var at = Math.Max(0, (match?.Index ?? 0) - 40);
        if (at + MaxLine >= text.Length) return "…" + text[^(MaxLine - 1)..];
        return (at == 0 ? "" : "…") + text.Substring(at, MaxLine - 1) + "…";
    }

    // Every line starts with its time: 14:12:07.
    [GeneratedRegex(@"^\d\d:\d\d:\d\d ")]
    private static partial Regex Time();

    // A terminal's colors, which build tools and apps write to their logs.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Colors();

    // BuildKit's number of a step, then what its command wrote after so many seconds, or BuildKit's own words about it:
    // "#8 10.46 added 212 packages", "#8 [build 3/5] RUN npm ci", "#8 DONE 63.2s", "#8 ERROR: process …".
    [GeneratedRegex(@"^#(?<step>\d+) (?:\d+\.\d+(?<wrote>(?: .*)?)|(?<failed>ERROR: .*)|(?<own>.*))$")]
    private static partial Regex Step();

    // The steps that come once there's an image to run.
    [GeneratedRegex(@"^(Starting |Stopping the |Sending |Checking |Recreating |Running the release command)")]
    private static partial Regex Starting();

    // The steps whose lines are the app's own: its container's last output (a Compose service's too), its release command's.
    [GeneratedRegex(@"^(Last output from |Running the release command)")]
    private static partial Regex AppsOwn();
}
