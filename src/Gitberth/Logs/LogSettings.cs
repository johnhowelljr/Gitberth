using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gitberth.Audit;
using Gitberth.Services;

namespace Gitberth.Logs;

/// <summary>
/// Settings › Logs, held in memory (the collector and the destinations read it all the time) and saved as settings: how
/// long logs are kept and how much room they may take, in clear, and the destinations, encrypted as one value. Every
/// change is in the audit log by names and kinds only, never an address's secret, a password or a token.
/// </summary>
public sealed class LogSettings(SettingsService settings, AuditLog? audit = null)
{
    public const string KeepDaysKey = "logs.keepDays";
    public const string MaxGbKey = "logs.maxGb";
    public const string DrainsKey = "logs.drains";

    public const int DefaultKeepDays = 14, MinKeepDays = 1, MaxKeepDays = 365;
    public const double DefaultMaxGb = 2, MinMaxGb = 0.1, MaxMaxGb = 1000;
    public const int MaxDrains = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImmutableList<LogDrain> _drains = [];

    public int KeepDays { get; private set; } = DefaultKeepDays;
    public double MaxGb { get; private set; } = DefaultMaxGb;
    public long MaxBytes => (long)(MaxGb * 1024 * 1024 * 1024);
    public IReadOnlyList<LogDrain> Drains => _drains;

    /// <summary>Raised after any change is saved: the collector trims at once, the destinations follow, open pages refresh.</summary>
    public event Action? Changed;

    /// <summary>Called once at start-up, before anything reads the settings.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        KeepDays = int.TryParse(await settings.GetAsync(KeepDaysKey, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days)
                   && days is >= MinKeepDays and <= MaxKeepDays ? days : DefaultKeepDays;
        MaxGb = double.TryParse(await settings.GetAsync(MaxGbKey, ct), NumberStyles.Float, CultureInfo.InvariantCulture, out var gb)
                && gb is >= MinMaxGb and <= MaxMaxGb ? gb : DefaultMaxGb;
        _drains = ParseDrains(await settings.GetSecretAsync(DrainsKey, ct));
    }

    /// <summary>What's wrong with how long and how much, or null when they can be saved.</summary>
    public static string? RetentionProblem(int days, double gb)
    {
        if (days is < MinKeepDays or > MaxKeepDays) return $"Keep logs {MinKeepDays} to {MaxKeepDays} days.";
        if (double.IsNaN(gb) || gb < MinMaxGb || gb > MaxMaxGb) return $"Let logs take {MinMaxGb.ToString(CultureInfo.InvariantCulture)} to {MaxMaxGb.ToString(CultureInfo.InvariantCulture)} GB.";
        return null;
    }

    /// <summary>Saves how long logs are kept and how much room they may take. Throws with the reason when they can't be.</summary>
    public Task SaveRetentionAsync(int days, double gb, CancellationToken ct = default)
    {
        gb = Math.Round(gb, 1);
        if (RetentionProblem(days, gb) is { } problem) throw new ArgumentException(problem);
        return UpdateAsync(async () =>
        {
            if (days == KeepDays && gb.Equals(MaxGb)) return;
            var (beforeDays, beforeGb) = (KeepDays, MaxGb);
            await settings.SetAsync(KeepDaysKey, days == DefaultKeepDays ? null : days.ToString(CultureInfo.InvariantCulture), ct);
            await settings.SetAsync(MaxGbKey, gb.Equals(DefaultMaxGb) ? null : gb.ToString(CultureInfo.InvariantCulture), ct);
            (KeepDays, MaxGb) = (days, gb);
            audit?.Record(new AuditEntry("settings.logs.changed", $"Logs are kept {Days(days)}, in at most {Gb(gb)} now.")
            {
                Target = "logs",
                Changes = [new("Keep", Days(beforeDays), Days(days)), new("At most", Gb(beforeGb), Gb(gb))],
            });
        });
    }

    /// <summary>Adds the destination, or replaces the one with its id. Throws with the reason when it can't be used.</summary>
    public Task SaveDrainAsync(LogDrain drain, CancellationToken ct = default)
    {
        var clean = DrainText.Clean(drain);
        if (DrainText.Problem(clean) is { } problem) throw new ArgumentException(problem, nameof(drain));
        return UpdateAsync(async () =>
        {
            var at = _drains.FindIndex(d => d.Id == clean.Id);
            if (at < 0 && _drains.Count >= MaxDrains) throw new ArgumentException($"Gitberth sends logs to at most {MaxDrains} places.", nameof(drain));
            var next = at < 0 ? _drains.Add(clean) : _drains.SetItem(at, clean);
            await settings.SetSecretAsync(DrainsKey, JsonSerializer.Serialize(next, Json), ct);
            _drains = next;
            audit?.Record(new AuditEntry(at < 0 ? "settings.logs.destination.added" : "settings.logs.destination.changed",
                at < 0 ? $"Logs are sent to {clean.Title} ({DrainText.KindName(clean.Kind)}) now: {DrainText.Covered(clean)}."
                    : $"Changed where logs go: {clean.Title} ({DrainText.KindName(clean.Kind)}), {DrainText.Covered(clean)}.")
            {
                Target = clean.Title,
                Changes = [new("Apps", null, DrainText.Covered(clean))],
            });
        });
    }

    public Task RemoveDrainAsync(string id, CancellationToken ct = default) => UpdateAsync(async () =>
    {
        var gone = _drains.FirstOrDefault(d => d.Id == id);
        if (gone is null) return;
        var next = _drains.Remove(gone);
        await settings.SetSecretAsync(DrainsKey, next.IsEmpty ? null : JsonSerializer.Serialize(next, Json), ct);
        _drains = next;
        audit?.Record(new AuditEntry("settings.logs.destination.removed", $"Logs aren't sent to {gone.Title} ({DrainText.KindName(gone.Kind)}) any more.")
        {
            Target = gone.Title,
        });
    });

    private async Task UpdateAsync(Func<Task> change)
    {
        await _gate.WaitAsync();
        try
        {
            await change();
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }

    internal static ImmutableList<LogDrain> ParseDrains(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<LogDrain>>(json, Json) ?? []).Where(d => d.Id.Length > 0 && Enum.IsDefined(d.Kind)).ToImmutableList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Days(int days) => days == 1 ? "1 day" : $"{days} days";

    public static string Gb(double gb) => $"{gb.ToString("0.#", CultureInfo.InvariantCulture)} GB";
}
