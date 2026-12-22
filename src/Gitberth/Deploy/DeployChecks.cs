using System.Text.Json;
using System.Text.Json.Serialization;
using Gitberth.Data;

namespace Gitberth.Deploy;

/// <summary>Which of a commit's checks a deploy waits for: none, every one it has, or the ones named.</summary>
public enum ChecksMode { Off, All, Named }

/// <summary>
/// Wait for checks before going live, as Vercel's deployment checks: an automatic deploy of a new commit is built as usual,
/// then waits for the commit's checks on its Git host (GitHub's check runs and commit statuses, GitLab's pipelines and their
/// jobs, Forgejo's and Gitea's commit statuses, Bitbucket's build statuses) before it takes over. All of the wanted ones
/// passed: it goes live. One failed or was cancelled: it ends Failed and the running version stays. Not all done after
/// <see cref="Minutes"/>: it ends Failed too. Gitberth's own status never counts. AppDefinition.ChecksGate keeps it as JSON.
/// </summary>
public sealed record ChecksGate
{
    /// <summary>How long a deploy waits unless the app says otherwise.</summary>
    public const int DefaultMinutes = 60;

    /// <summary>The longest wait an app can ask for: 12 hours.</summary>
    public const int MaxMinutes = 720;

    /// <summary>The most checks one app names.</summary>
    public const int MaxNames = 20;

    /// <summary>The longest name of a check.</summary>
    public const int MaxNameLength = 100;

    /// <summary>Off, every check the commit has, or the ones <see cref="Names"/> lists.</summary>
    public ChecksMode Mode { get; init; }

    /// <summary>The checks' names, one per line, as kept (<see cref="NormalizeNames"/>); null when there are none.</summary>
    public string? Names { get; init; }

    /// <summary>Previews wait for their commit's checks too. Off unless chosen: a preview is there to be looked at.</summary>
    public bool Previews { get; init; }

    /// <summary>How long it waits before it gives up and the deploy ends Failed.</summary>
    public int Minutes { get; init; } = DefaultMinutes;

    /// <summary>Doesn't wait.</summary>
    public static readonly ChecksGate Off = new();

    /// <summary>The names as a list, in the order they were written.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> NameList => string.IsNullOrEmpty(Names) ? [] : Names.Split('\n');

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The same gate with its names kept as they're saved, and minutes the default when they're out of range.</summary>
    public ChecksGate Normalized() => this with
    {
        Names = NormalizeNames(Names),
        Minutes = Minutes is >= 1 and <= MaxMinutes ? Minutes : DefaultMinutes,
    };

    /// <summary>
    /// Names as kept: each line trimmed, blank lines and repeats (in any case) left out, Unix line ends; null when none is
    /// left. Commas stay: a matrix job's name has them (build (ubuntu-latest, 22)).
    /// </summary>
    public static string? NormalizeNames(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Select(n => n.Trim()).Where(n => n.Length > 0 && seen.Add(n)).ToList();
        return names.Count == 0 ? null : string.Join('\n', names);
    }

    /// <summary>The column's JSON: null when it doesn't wait (Off, whatever else it kept).</summary>
    public static string? ToJson(ChecksGate? gate) =>
        gate?.Normalized() is { Mode: not ChecksMode.Off } g ? JsonSerializer.Serialize(g, Json) : null;

    /// <summary>The column's gate: Off for none, or for JSON that can't be read.</summary>
    public static ChecksGate FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Off;
        try
        {
            return (JsonSerializer.Deserialize<ChecksGate>(json, Json) ?? Off).Normalized();
        }
        catch (JsonException)
        {
            return Off;
        }
    }

    /// <summary>What's wrong with the gate as it would be saved, in plain words; null when it can be.</summary>
    public static string? Problem(ChecksGate gate)
    {
        if (gate.Mode == ChecksMode.Off) return null;
        if (gate.Minutes is < 1 or > MaxMinutes) return $"Wait for checks: it gives up after 1 to {MaxMinutes} minutes.";
        if (gate.Mode != ChecksMode.Named) return null;
        var names = NormalizeNames(gate.Names) is { } kept ? kept.Split('\n') : [];
        if (names.Length == 0) return "Wait for checks: name the checks to wait for, one per line, as your Git host shows them (like build).";
        if (names.Length > MaxNames) return $"Wait for checks: up to {MaxNames} checks, and there are {names.Length}.";
        if (names.FirstOrDefault(n => n.Length > MaxNameLength) is { } longName) return $"Wait for checks: {Cut(longName)} is longer than {MaxNameLength} characters.";
        if (names.FirstOrDefault(n => n.Any(char.IsControl)) is { } odd) return $"Wait for checks: {Cut(odd.Replace('\t', ' '))} has a control character in it.";
        // It would wait for itself until the time ran out.
        if (names.FirstOrDefault(ChecksWords.Ours) is { } ours) return $"Wait for checks: {Cut(ours)} is Gitberth's own status, which never counts.";
        return null;
    }

    /// <summary>
    /// Whether a deploy waits: only one that builds a new commit by itself (the watcher's or a webhook's, or the watcher's
    /// retry of one, which would go live by itself just the same), or one a person asked to wait. A manual deploy, a
    /// promote, a rollback, a restart, a settings change, a deploy hook and a base image rebuild go live at once. A preview
    /// waits only when its app's gate says previews wait too.
    /// </summary>
    public static bool Waits(ChecksGate gate, DeployTrigger trigger, bool preview, bool asked) =>
        gate.Mode != ChecksMode.Off && (!preview || gate.Previews)
        && (asked || trigger is DeployTrigger.Poll or DeployTrigger.Webhook or DeployTrigger.Retry);

    /// <summary>The gate in the words of a change's line: "Off", "All checks", "These checks: build, test", with previews and the minutes.</summary>
    public string Words()
    {
        if (Mode == ChecksMode.Off) return "Off";
        var what = Mode == ChecksMode.All ? "All checks" : $"These checks: {ChecksWords.List(NameList)}";
        return $"{what}{(Previews ? ", previews too" : "")}, up to {Minutes} minutes";
    }

    private static string Cut(string text) => text.Length <= 40 ? text : text[..39] + "…";
}

/// <summary>Where a check is: not done yet, passed (or skipped, or neutral), or failed (or cancelled, or timed out).</summary>
public enum CheckState { Pending, Passed, Failed }

/// <summary>One of a commit's checks, as Gitberth reads it from the commit's Git host.</summary>
/// <param name="Name">Its name: a GitHub check run's or a GitLab job's, a commit status's context, a Bitbucket build status's name.</param>
/// <param name="Said">The host's word for where it is, in plain words: queued, in progress, success, failure, cancelled…</param>
/// <param name="Alias">Another name it answers to: a Bitbucket build status's key.</param>
public sealed record CommitCheck(string Name, CheckState State, string Said, string? Alias = null);

/// <summary>What the wanted checks say together.</summary>
public enum ChecksOutcome { Waiting, Passed, Failed }

/// <param name="Wanted">The checks the gate waits for, as they are now; a named one that isn't there yet is Pending, "not there yet".</param>
/// <param name="Line">The line the deploy's log and page show: "Waiting for checks: build (in progress)", "CI didn't pass: build (failure)".</param>
public sealed record ChecksVerdict(ChecksOutcome Outcome, IReadOnlyList<CommitCheck> Wanted, string Line);

/// <summary>A commit's checks into one verdict, and its words: pure, so each rule is tested on its own.</summary>
public static class ChecksWords
{
    /// <summary>The most checks a line names; the rest are counted.</summary>
    public const int Shown = 6;

    /// <summary>What a named check that hasn't appeared says.</summary>
    public const string NotThere = "not there yet";

    /// <summary>
    /// Whether a name is Gitberth's own: the status it posts on every commit it deploys (its context, "Gitberth: shop" or
    /// "Gitberth preview: shop", any app's), or the key of its Bitbucket build status. It never counts: waiting on it would
    /// wait on itself, and on another app's deploy of the same repo.
    /// </summary>
    public static bool Ours(string? name) =>
        name is not null && (name.StartsWith("Gitberth: ", StringComparison.Ordinal) || name.StartsWith("Gitberth preview: ", StringComparison.Ordinal)
            || name.StartsWith("gitberth-", StringComparison.Ordinal));

    /// <summary>
    /// Whether a check answers to a name someone wrote: the same name in any case, or the name as GitHub's pages show a
    /// workflow's job (CI / build (push)), whose check is called build.
    /// </summary>
    public static bool Matches(string wanted, CommitCheck check)
    {
        if (Same(wanted, check.Name) || (check.Alias is { } alias && Same(wanted, alias))) return true;
        var bare = Bare(wanted);
        return bare != wanted && (Same(bare, check.Name) || (check.Alias is { } a && Same(bare, a)));
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // "CI / build (push)" → "build": the workflow's name before the last " / ", and the event GitHub adds in brackets.
    private static readonly string[] Events = [" (push)", " (pull_request)", " (pull_request_target)", " (merge_group)", " (workflow_dispatch)", " (schedule)"];

    private static string Bare(string name)
    {
        var text = name.Trim();
        foreach (var e in Events)
            if (text.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            {
                text = text[..^e.Length].TrimEnd();
                break;
            }
        var slash = text.LastIndexOf(" / ", StringComparison.Ordinal);
        return slash >= 0 ? text[(slash + 3)..].Trim() : text;
    }

    /// <summary>
    /// The verdict on a commit's checks (Gitberth's own already left out): failed as soon as one wanted check failed;
    /// passed once every wanted one passed, and there's at least one; waiting otherwise. A named check that isn't there
    /// counts as not finished, and so does a commit with no checks at all when every check is wanted.
    /// </summary>
    public static ChecksVerdict Judge(ChecksGate gate, IReadOnlyList<CommitCheck> checks)
    {
        var mine = checks.Where(c => !Ours(c.Name) && !Ours(c.Alias)).ToList();
        List<CommitCheck> wanted;
        if (gate.Mode == ChecksMode.Named)
        {
            wanted = [];
            foreach (var name in gate.NameList)
            {
                var found = mine.Where(c => Matches(name, c)).ToList();
                if (found.Count == 0) wanted.Add(new CommitCheck(name, CheckState.Pending, NotThere));
                // One check two names answer to is listed once (by itself: two checks can say the same).
                foreach (var c in found)
                    if (!wanted.Any(w => ReferenceEquals(w, c))) wanted.Add(c);
            }
        }
        else
        {
            wanted = mine;
        }
        var failed = wanted.Where(c => c.State == CheckState.Failed).ToList();
        if (failed.Count > 0) return new ChecksVerdict(ChecksOutcome.Failed, wanted, $"CI didn't pass: {States(failed)}");
        if (wanted.Count > 0 && wanted.All(c => c.State == CheckState.Passed))
            return new ChecksVerdict(ChecksOutcome.Passed, wanted, $"Checks passed: {Passed(wanted)}");
        return new ChecksVerdict(ChecksOutcome.Waiting, wanted, wanted.Count == 0
            ? "Waiting for checks: the commit has none yet"
            // The ones still going first, then the ones that passed.
            : $"Waiting for checks: {States(wanted.Where(c => c.State != CheckState.Passed).Concat(wanted.Where(c => c.State == CheckState.Passed)).ToList())}");
    }

    /// <summary>Why a wait that ran out of time failed: the checks that weren't done, and what stood in the way when the host couldn't be read.</summary>
    /// <param name="last">The last verdict, when the checks could be read at least once.</param>
    /// <param name="problem">What went wrong reading them the last time, when it did.</param>
    public static string TimedOut(int minutes, ChecksVerdict? last, string? problem)
    {
        var head = $"CI didn't finish in {minutes} minute{(minutes == 1 ? "" : "s")}";
        var undone = last?.Wanted.Where(c => c.State != CheckState.Passed).ToList() ?? [];
        var what = undone.Count > 0 ? $": {States(undone)}"
            : last is not null ? ": the commit has no checks"
            : "";
        return problem is null ? head + what : $"{head}{what}. The checks couldn't be read: {problem}";
    }

    /// <summary>"build (in progress), test (queued)": each check with what its host says, the first few by name.</summary>
    public static string States(IReadOnlyList<CommitCheck> checks) =>
        List(checks.Select(c => $"{c.Name} ({c.Said})").ToList());

    // "build, test, docs (skipped)": a check that passed without running says so.
    private static string Passed(IReadOnlyList<CommitCheck> checks) =>
        List(checks.Select(c => c.Said is "success" or "successful" ? c.Name : $"{c.Name} ({c.Said})").ToList());

    /// <summary>The first few, by name, and how many more.</summary>
    public static string List(IReadOnlyList<string> items) =>
        string.Join(", ", items.Take(Shown)) + (items.Count > Shown ? $" and {items.Count - Shown} more" : "");
}
