using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gitberth.Deploy;

/// <summary>One stage of a rolling release: the share of visitors the new version gets, and for how long.</summary>
/// <param name="Percent">The new version's share of visitors, 1 to 99.</param>
/// <param name="Minutes">How long the stage lasts before the next one (when the release isn't advanced by hand), 1 to 1440.</param>
public sealed record RolloutStage(int Percent, int Minutes);

/// <summary>
/// Rolling releases, as Vercel's: a new version of the app gets a share of its visitors for a few minutes (each stage), then
/// everyone; or it's rolled back, by hand or by itself when its share of server errors (5xx) goes well above the running
/// version's (<see cref="RolloutRule"/>). AppDefinition.RollingRelease keeps it as JSON; null is off. Only a Git app's
/// production deploys roll out, and only when the new version can run next to the old one (<see cref="RolloutRules"/>).
/// </summary>
public sealed record RollingRelease
{
    /// <summary>The most stages a release has.</summary>
    public const int MaxStages = 4;

    /// <summary>The longest stage, in minutes: a day.</summary>
    public const int MaxMinutes = 1440;

    /// <summary>The stages, their shares rising; after the last, everyone. One stage of 10% for 5 minutes unless set.</summary>
    public IReadOnlyList<RolloutStage> Stages { get; init; } = Default;

    /// <summary>Each stage waits for Advance (on the deploy's page, or the API), however long it has lasted.</summary>
    public bool Manual { get; init; }

    /// <summary>Rolled back by itself when the new version's errors go well above the old one's (<see cref="RolloutRule"/>). On unless turned off.</summary>
    public bool AutoRollback { get; init; } = true;

    /// <summary>The stages unless the app says otherwise: 10% of visitors for 5 minutes, then everyone.</summary>
    public static readonly IReadOnlyList<RolloutStage> Default = [new(10, 5)];

    /// <summary>Whether the app's deploys roll out at all; off keeps nothing else (the column is null).</summary>
    public bool On { get; init; } = true;

    /// <summary>Off: every deploy goes live for everyone at once.</summary>
    public static readonly RollingRelease Off = new() { On = false };

    /// <summary>Rolling releases as they're turned on: the default stage, automatic, rolled back by itself.</summary>
    public static readonly RollingRelease Standard = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The column's JSON for a release that's on; null for off.</summary>
    public static string? ToJson(RollingRelease? release) => release is not { On: true } ? null : JsonSerializer.Serialize(release.Normalized(), Json);

    /// <summary>The column's release: null for off, or for JSON that can't be read.</summary>
    public static RollingRelease? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<RollingRelease>(json, Json)?.Normalized();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The same release with the default stage when it has none (the stages themselves are checked by <see cref="Problem"/>).</summary>
    public RollingRelease Normalized() => this with { Stages = Stages is { Count: > 0 } ? Stages.ToList() : Default };

    /// <summary>What's wrong with the release as it would be saved, in plain words; null when it can be.</summary>
    public static string? Problem(RollingRelease? release)
    {
        if (release is not { On: true }) return null;
        var stages = release.Stages ?? [];
        if (stages.Count == 0) return "Rolling releases: give at least one stage.";
        if (stages.Count > MaxStages) return $"Rolling releases: up to {MaxStages} stages, and there are {stages.Count}.";
        for (var n = 0; n < stages.Count; n++)
        {
            var s = stages[n];
            if (s.Percent is < 1 or > 99) return $"Rolling releases: stage {n + 1}'s share is 1 to 99 percent of visitors (everyone comes after the last stage).";
            if (s.Minutes is < 1 or > MaxMinutes) return $"Rolling releases: stage {n + 1} lasts 1 to {MaxMinutes} minutes.";
            if (n > 0 && s.Percent <= stages[n - 1].Percent) return $"Rolling releases: each stage gives the new version more visitors than the one before (stage {n + 1} has {s.Percent}%, stage {n} {stages[n - 1].Percent}%).";
        }
        return null;
    }

    /// <summary>Equal when on and off, the stages, by hand and the rollback rule are (the stages by their values).</summary>
    public bool Equals(RollingRelease? other) =>
        other is not null && On == other.On && Manual == other.Manual && AutoRollback == other.AutoRollback && (Stages ?? []).SequenceEqual(other.Stages ?? []);

    public override int GetHashCode() => HashCode.Combine(On, Manual, AutoRollback, StagesText(Stages ?? []));

    /// <summary>"10% for 5 minutes, then everyone", "10% then 50%, each when advanced, then everyone": the stages in words.</summary>
    public string Words()
    {
        if (!On) return "Off";
        var stages = Normalized().Stages;
        var parts = Manual
            ? string.Join(" then ", stages.Select(s => $"{s.Percent}%")) + (stages.Count == 1 ? " until advanced" : ", each until advanced")
            : string.Join(", then ", stages.Select(s => $"{s.Percent}% for {Rollouts.MinutesWords(s.Minutes)}"));
        return $"{parts}, then everyone{(AutoRollback ? "; rolled back by itself when errors go up" : "")}";
    }

    /// <summary>The stages as one line, "10:5, 50:10" (percent:minutes), as the Settings tab and the API write them.</summary>
    public static string StagesText(IReadOnlyList<RolloutStage> stages) =>
        string.Join(", ", stages.Select(s => $"{s.Percent.ToString(CultureInfo.InvariantCulture)}:{s.Minutes.ToString(CultureInfo.InvariantCulture)}"));

    /// <summary>
    /// Stages written as "10:5, 50:10" (percent:minutes, or "10%:5" and "10% 5m"), commas or new lines between them; null
    /// with why when the text isn't stages.
    /// </summary>
    public static (IReadOnlyList<RolloutStage>? Stages, string? Problem) ParseStages(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, "Rolling releases: give at least one stage, like 10:5 (10% of visitors for 5 minutes).");
        var stages = new List<RolloutStage>();
        foreach (var raw in text.Split([',', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Replace("%", " ", StringComparison.Ordinal).Replace("m", " ", StringComparison.OrdinalIgnoreCase)
                .Split([':', ' ', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var percent)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                return (null, $"Rolling releases: '{(raw.Length > 30 ? raw[..29] + "…" : raw)}' isn't a stage; write percent:minutes, like 10:5.");
            stages.Add(new RolloutStage(percent, minutes));
        }
        return stages.Count == 0 ? (null, "Rolling releases: give at least one stage, like 10:5.") : (stages, null);
    }
}

/// <summary>Both versions' answers so far in a rolling release, as the edge counted them.</summary>
public sealed record RolloutCounts(long NewRequests, long NewErrors, long OldRequests, long OldErrors)
{
    public static readonly RolloutCounts None = new(0, 0, 0, 0);

    /// <summary>The new version's share of server errors (5xx), 0 to 1.</summary>
    [JsonIgnore]
    public double NewShare => NewRequests == 0 ? 0 : (double)NewErrors / NewRequests;

    /// <summary>The running version's share of server errors (5xx), 0 to 1.</summary>
    [JsonIgnore]
    public double OldShare => OldRequests == 0 ? 0 : (double)OldErrors / OldRequests;

    /// <summary>The share of requests the new version got, 0 to 1.</summary>
    [JsonIgnore]
    public double NewPart => NewRequests + OldRequests == 0 ? 0 : (double)NewRequests / (NewRequests + OldRequests);

    /// <summary>"new version: 120 requests, 3 errors (2.5%); running version: 1,080 requests, 1 error (0.1%)".</summary>
    public string Words() =>
        $"new version: {Rollouts.Count(NewRequests, "request")}, {Rollouts.Count(NewErrors, "server error")} ({Rollouts.Percent(NewShare)}); "
        + $"running version: {Rollouts.Count(OldRequests, "request")}, {Rollouts.Count(OldErrors, "server error")} ({Rollouts.Percent(OldShare)})";
}

/// <summary>
/// When a rolling release rolls itself back: the new version had at least <see cref="MinRequests"/> requests, at least
/// <see cref="MinErrors"/> of them answered with a server error (5xx), that's at least <see cref="MinShare"/> of them, and at
/// least <see cref="Factor"/> times the running version's share over the same time (a running version with no requests
/// counts as none of them errors). Both from the start of the release.
/// </summary>
public static class RolloutRule
{
    /// <summary>The fewest requests to the new version that can roll it back: fewer say too little.</summary>
    public const int MinRequests = 20;

    /// <summary>The fewest server errors (5xx) of the new version that can roll it back.</summary>
    public const int MinErrors = 5;

    /// <summary>The lowest share of server errors of the new version that can roll it back (5%).</summary>
    public const double MinShare = 0.05;

    /// <summary>How many times the running version's share it must be.</summary>
    public const double Factor = 3;

    /// <summary>Whether the new version's errors are well above the running one's (see <see cref="RolloutRule"/>).</summary>
    public static bool Breached(RolloutCounts c) =>
        c.NewRequests >= MinRequests && c.NewErrors >= MinErrors && c.NewShare >= MinShare
        // A hair of room, so 30% against 10% (0.3 and 0.30000000000000004 in floating point) is 3 times.
        && c.NewShare + 1e-9 >= c.OldShare * Factor;
}

/// <summary>What a rolling release asks for next.</summary>
public enum RolloutStep { Stay, Next, Everyone, RollBack }

/// <summary>Where a rolling release ended: everyone on the new version, rolled back (by hand or by itself), or cancelled.</summary>
public enum RolloutEnd { Done, RolledBack, Cancelled }

/// <summary>What a person asked of a rolling release under way (the deploy's page, the API): the next stage now, or back.</summary>
public enum RolloutAsk { Advance, RollBack }

/// <summary>
/// A rolling release as it runs, on its deploy's row (Deployment.Rollout, JSON): its stages (a copy of the app's when it
/// started), the stage under way and since when, and how it ended. Saved at each change, so a restart of Gitberth goes on
/// from where it was.
/// </summary>
public sealed record RolloutState
{
    public IReadOnlyList<RolloutStage> Stages { get; init; } = RollingRelease.Default;
    public bool Manual { get; init; }
    public bool AutoRollback { get; init; } = true;

    /// <summary>The stage under way, from 0; equal to the number of stages once everyone goes to the new version.</summary>
    public int Stage { get; init; }

    /// <summary>When the stage under way began (UTC).</summary>
    public DateTime StageAt { get; init; }

    /// <summary>When the release began (UTC): the new version passed its checks and got its first share.</summary>
    public DateTime StartedAt { get; init; }

    /// <summary>The new version's container, running next to the app's own while the release is under way.</summary>
    public string Candidate { get; init; } = "";

    /// <summary>How it ended; null while it's under way.</summary>
    public RolloutEnd? Ended { get; init; }

    /// <summary>When it ended (UTC).</summary>
    public DateTime? EndedAt { get; init; }

    /// <summary>Why it ended so, in a sentence ("Rolled back by itself: …", "Everyone goes to the new version.").</summary>
    public string? Why { get; init; }

    /// <summary>Both versions' answers when it ended (the counts stay with the deploy).</summary>
    public RolloutCounts? Counts { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string ToJson(RolloutState state) => JsonSerializer.Serialize(state, Json);

    public static RolloutState? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<RolloutState>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A release starting now with the app's stages.</summary>
    public static RolloutState Start(RollingRelease release, string candidate, DateTime now) =>
        new() { Stages = release.Normalized().Stages, Manual = release.Manual, AutoRollback = release.AutoRollback, Stage = 0, StageAt = now, StartedAt = now, Candidate = candidate };

    /// <summary>Whether it's still under way.</summary>
    [JsonIgnore]
    public bool Running => Ended is null;

    /// <summary>The new version's share of visitors now, 1 to 100 (100 once everyone goes to it).</summary>
    [JsonIgnore]
    public int Percent => Stage < Stages.Count ? Stages[Stage].Percent : 100;

    /// <summary>When the stage under way ends by itself; null when it waits for Advance (or everyone goes to the new version).</summary>
    public DateTime? StageEnds(TimeSpan minute) => Manual || Stage >= Stages.Count ? null : StageAt + minute * Stages[Stage].Minutes;

    /// <summary>
    /// What comes next at <paramref name="now"/>: back, when someone asked or the new version's errors broke the rule (and it
    /// rolls back by itself); the next stage, when someone asked or the stage's time is up; everyone, after the last; else stay.
    /// </summary>
    /// <param name="minute">How long one of the stages' minutes lasts (a minute, but for the end-to-end rig's).</param>
    public RolloutStep Next(DateTime now, RolloutAsk? asked, RolloutCounts counts, TimeSpan minute)
    {
        // Everyone was to go to the new version already (Gitberth stopped right then): the swap goes on.
        if (Stage >= Stages.Count) return RolloutStep.Everyone;
        if (asked == RolloutAsk.RollBack) return RolloutStep.RollBack;
        if (AutoRollback && RolloutRule.Breached(counts)) return RolloutStep.RollBack;
        var due = asked == RolloutAsk.Advance || (StageEnds(minute) is { } ends && now >= ends);
        if (!due) return RolloutStep.Stay;
        return Stage + 1 >= Stages.Count ? RolloutStep.Everyone : RolloutStep.Next;
    }

    /// <summary>The stage after this one, starting at <paramref name="now"/>.</summary>
    public RolloutState Advanced(DateTime now) => this with { Stage = Math.Min(Stage + 1, Stages.Count), StageAt = now };

    /// <summary>"Stage 1 of 2: 10% of visitors, until 12:05 UTC" for the log and the page.</summary>
    public string StageWords(TimeSpan minute) =>
        Stage >= Stages.Count ? "Everyone goes to the new version."
        : $"Stage {Stage + 1} of {Stages.Count}: {Stages[Stage].Percent}% of visitors go to the new version"
          + (Manual ? ", until it's advanced." : $", for {Rollouts.MinutesWords(Stages[Stage].Minutes)}{(minute == TimeSpan.FromMinutes(1) ? "" : $" ({Rollouts.Seconds(minute * Stages[Stage].Minutes)} on this Gitberth)")}.");
}

/// <summary>
/// Whether an app's deploys can roll out (<see cref="RollingRelease"/>): a Git app's production, deployed on this host as one
/// container that can run next to its new version (the same rule as the swap that keeps visitors on the old version while
/// the new one is checked: no volume, a web port, a domain), whose domains go through Gitberth's edge, which splits its
/// visitors between the two. Pure, so the Settings tab and the deploy say the same.
/// </summary>
public static class RolloutRules
{
    /// <summary>Why the app's deploys can't roll out, in a phrase ("it has a volume…"); null when they can, as far as its settings go.</summary>
    public static string? WhyNot(Data.AppDefinition app, bool hasDomain)
    {
        if (app.IsCompose) return "it's a Compose app, whose services docker compose replaces in place";
        if (!app.Deployed) return "only the deploys of an app Gitberth builds (from a repo or an uploaded folder) roll out";
        if (app.ParentAppId is not null) return "a preview or an environment goes live at once; rolling releases are production's";
        if (app.OnServer) return "it runs on a server, where two of its containers can't run at once";
        if (app.Volumes.Count > 0) return "it has a volume, and two copies writing the same files at once isn't safe";
        if (Services.PortRules.WebOf(app.Ports) is not { } web) return "it has no web port";
        if (web.Access == Network.PortAccess.Internal) return "its web port is Internal, and the new version starts next to the old one on a host port";
        if (!hasDomain) return "it has no domain: a release splits the visitors of its domains";
        if (!app.ThroughEdge) return "its domains don't go through Gitberth's edge (Domains card), which splits the visitors";
        return null;
    }
}

/// <summary>Words the rolling release's log lines, page and notifications share.</summary>
public static class Rollouts
{
    /// <summary>"5 minutes", "1 minute", "2 hours", "1 hour 30 minutes".</summary>
    public static string MinutesWords(int minutes)
    {
        if (minutes < 60) return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return (hours == 1 ? "1 hour" : $"{hours} hours") + (rest == 0 ? "" : rest == 1 ? " 1 minute" : $" {rest} minutes");
    }

    /// <summary>"40 seconds", "2 minutes 10 seconds": a short time as it really lasts.</summary>
    public static string Seconds(TimeSpan time)
    {
        var s = (int)Math.Round(time.TotalSeconds);
        return s < 60 ? $"{s} second{(s == 1 ? "" : "s")}" : $"{s / 60} minute{(s / 60 == 1 ? "" : "s")}{(s % 60 == 0 ? "" : $" {s % 60} seconds")}";
    }

    public static string Count(long n, string what) => $"{n.ToString("N0", CultureInfo.InvariantCulture)} {what}{(n == 1 ? "" : "s")}";

    public static string Percent(double share) => share == 0 ? "0%" : share < 0.001 ? "under 0.1%" : (share * 100).ToString(share < 0.1 ? "0.#" : "0", CultureInfo.InvariantCulture) + "%";

    /// <summary>Whether a deploy's error is a rolling release's rollback ("Rolled back by hand…", "Rolled back by itself…", "Rolled back: …").</summary>
    public static bool RolledBack(string? error) => error?.StartsWith("Rolled back", StringComparison.Ordinal) == true;

    /// <summary>The bucket list nginx gets for a share: the visitors whose bucket (0 to 99) is below it go to the new version.</summary>
    public static IEnumerable<int> Buckets(int percent) => Enumerable.Range(0, Math.Clamp(percent, 0, 100));
}
