using System.Globalization;

namespace Gitberth.Sites;

/// <summary>
/// The sites' time to live: a site of files goes <see cref="MaxHours"/> after it was put up, or once it has had no visit
/// for <see cref="IdleHours"/>, whichever comes first; 0 is no limit. A change (a new version, a roll back, a new name)
/// counts as a visit, but never makes a site older than <see cref="MaxHours"/>. An app's site name has no time to live:
/// it goes with the app, or when it's taken off.
/// </summary>
public sealed record SiteLifetime(int MaxHours, int IdleHours)
{
    /// <summary>24 hours at most, and 6 without a visit.</summary>
    public static readonly SiteLifetime Default = new(24, 6);

    /// <summary>The most either limit can be: a year.</summary>
    public const int MostHours = 24 * 365;

    /// <summary>Whether sites go on their own at all.</summary>
    public bool Limited => MaxHours > 0 || IdleHours > 0;

    /// <summary>Why a limit can't be saved, or null: whole hours, 0 (no limit) to a year.</summary>
    public static string? Problem(int hours) =>
        hours is < 0 or > MostHours ? $"A time to live is 0 (no limit) to {MostHours.ToString("N0", CultureInfo.InvariantCulture)} hours." : null;

    /// <summary>A site's last use: its last visit or its last change, whichever is later.</summary>
    public static DateTime LastUse(DateTime updatedAt, DateTime? visitedAt) => visitedAt is { } v && v > updatedAt ? v : updatedAt;

    /// <summary>When a site goes and why, or null when it doesn't on its own.</summary>
    public SiteExpiry? Of(DateTime createdAt, DateTime updatedAt, DateTime? visitedAt)
    {
        DateTime? max = MaxHours > 0 ? createdAt.AddHours(MaxHours) : null;
        DateTime? idle = IdleHours > 0 ? LastUse(updatedAt, visitedAt).AddHours(IdleHours) : null;
        if (idle is { } i && (max is null || i < max))
        {
            // Counted from its last visit, else its last change (a site's first version comes a moment after the site).
            var since = visitedAt is { } v && v >= updatedAt ? "its last visit" : updatedAt - createdAt < TimeSpan.FromMinutes(1) ? "it was put up" : "its last change";
            return new SiteExpiry(i, Idle: true, $"{Hours(IdleHours)} after {since}");
        }
        return max is { } m ? new SiteExpiry(m, Idle: false, $"{Hours(MaxHours)} after it was put up") : null;
    }

    /// <summary>
    /// Whether a site is due to go at <paramref name="now"/>, and why ("24 hours since it was put up", "6 hours without a
    /// visit"); null when it isn't. Without the edge's visits (<paramref name="visitsKnown"/> false), a recent visit may be
    /// missing, so only its age counts.
    /// </summary>
    public string? Due(DateTime createdAt, DateTime updatedAt, DateTime? visitedAt, DateTime now, bool visitsKnown)
    {
        if (MaxHours > 0 && createdAt.AddHours(MaxHours) <= now) return $"{Hours(MaxHours)} since it was put up";
        if (IdleHours > 0 && visitsKnown && LastUse(updatedAt, visitedAt).AddHours(IdleHours) <= now) return $"{Hours(IdleHours)} without a visit";
        return null;
    }

    /// <summary>"1 hour", "24 hours", "7 days" (whole days from 2 on).</summary>
    public static string Hours(int hours) =>
        hours >= 48 && hours % 24 == 0 ? $"{(hours / 24).ToString(CultureInfo.InvariantCulture)} days"
        : hours == 1 ? "1 hour" : $"{hours.ToString(CultureInfo.InvariantCulture)} hours";

    /// <summary>What the Sites page says of it.</summary>
    public string Sentence => (MaxHours > 0, IdleHours > 0) switch
    {
        (true, true) => $"A site goes {Hours(MaxHours)} after it's put up, or once it's had no visit for {Hours(IdleHours)}.",
        (true, false) => $"A site goes {Hours(MaxHours)} after it's put up, visited or not.",
        (false, true) => $"A site goes once it's had no visit for {Hours(IdleHours)}.",
        _ => "Sites stay until they're deleted.",
    };

    /// <summary>For the audit log's changes: "24 hours at most, 6 hours without a visit"; "No limit".</summary>
    public string Short => (MaxHours > 0, IdleHours > 0) switch
    {
        (true, true) => $"{Hours(MaxHours)} at most, {Hours(IdleHours)} without a visit",
        (true, false) => $"{Hours(MaxHours)} at most",
        (false, true) => $"{Hours(IdleHours)} without a visit",
        _ => "No limit",
    };
}

/// <summary>
/// When a site of files goes on its own, whether that's for having had no visit (else for its age), and why in words: "6
/// hours after its last visit", "6 hours after its last change", "24 hours after it was put up".
/// </summary>
public sealed record SiteExpiry(DateTime At, bool Idle, string Why)
{

    /// <summary>How long is left, in words: "in 5 h 12 min", "in 3 d 4 h", "in under a minute", "any moment now".</summary>
    public static string In(TimeSpan left)
    {
        if (left <= TimeSpan.Zero) return "any moment now";
        if (left < TimeSpan.FromMinutes(1)) return "in under a minute";
        var minutes = (int)left.TotalMinutes;
        if (minutes < 60) return $"in {minutes} min";
        if (left < TimeSpan.FromHours(24)) return minutes % 60 == 0 ? $"in {minutes / 60} h" : $"in {minutes / 60} h {minutes % 60} min";
        var hours = (int)left.TotalHours;
        return hours % 24 == 0 ? $"in {hours / 24} d" : $"in {hours / 24} d {hours % 24} h";
    }
}
