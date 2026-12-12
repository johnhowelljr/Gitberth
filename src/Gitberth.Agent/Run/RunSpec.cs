using System.Text.Json;

namespace Gitberth.Agent;

/// <summary>
/// /.gitberth/run.json: how the app runs, as the image says, written next to the agent when the image gets it (Gitberth's
/// M4b). Its fields are the ones of Docker's image inspect Config, with the same names and types, so they're copied from
/// there as they are:
/// <code>
/// {
///   "Entrypoint": ["docker-entrypoint.sh"],          // the image's ENTRYPOINT, or null
///   "Cmd": ["node", "server.js"],                     // its CMD, or null: the entrypoint's arguments, or the command
///   "WorkingDir": "/app",                             // "" or missing: /
///   "User": "node",                                   // "" or missing: root; a name, a uid, name:group or uid:gid
///   "StopSignal": "SIGTERM",                          // "" or missing: SIGTERM; a name (SIGQUIT, QUIT) or a number
///   "Healthcheck": {                                  // null or missing: none
///     "Test": ["CMD-SHELL", "curl -f http://localhost/ || exit 1"],   // or ["CMD", …]; ["NONE"]: none
///     "Interval": 30000000000, "Timeout": 30000000000,                // nanoseconds; 0: Docker's defaults
///     "StartPeriod": 0, "StartInterval": 0, "Retries": 3
///   },
///   "Release": {                                      // null or missing: none (Gitberth's own, not Docker's)
///     "Command": "npm run migrate",                   // through /bin/sh -c, as the app's user, in its folder
///     "TimeoutSeconds": 600                           // 0 or missing: 10 minutes
///   }
/// }
/// </code>
/// Anything else in it is ignored. The environment isn't in it: it's the container's own, which the agent passes on. The
/// release command runs only when the agent is started with --release (a deploy's), before the app.
/// </summary>
internal sealed class RunSpec
{
    public const string DefaultPath = "/.gitberth/run.json";

    public List<string>? Entrypoint { get; set; }
    public List<string>? Cmd { get; set; }
    public string? WorkingDir { get; set; }
    public string? User { get; set; }
    public string? StopSignal { get; set; }
    public HealthConfig? Healthcheck { get; set; }
    public ReleaseSpec? Release { get; set; }

    /// <summary>The release command, when run.json has one.</summary>
    public string? ReleaseCommand() => Release?.Command is { Length: > 0 } command && !string.IsNullOrWhiteSpace(command) ? command : null;

    /// <summary>The app's command line: the entrypoint followed by the command (its arguments), as Docker joins them.</summary>
    public IReadOnlyList<string> Command() => [.. Entrypoint ?? [], .. Cmd ?? []];

    /// <summary>The signal a stop sends the app (TERM, INT and LXC's PWR all become it): the image's, or SIGTERM.</summary>
    public int StopSignalNumber() => Signals.Parse(StopSignal) ?? Libc.SIGTERM;

    /// <summary>The folder the app starts in: the image's, or /.</summary>
    public string Folder() => WorkingDir is { Length: > 0 } dir ? dir : "/";

    /// <summary>The health check the image has; null when it has none (no Healthcheck, an empty Test, or NONE).</summary>
    public HealthConfig? Health() =>
        Healthcheck is { Test: { Count: > 1 } test } check && test[0] is "CMD" or "CMD-SHELL" ? check : null;

    /// <summary>run.json's text read; a <see cref="RunSpecException"/> says why it can't be.</summary>
    public static RunSpec Parse(string json)
    {
        RunSpec? spec;
        try
        {
            spec = JsonSerializer.Deserialize(json, AgentJson.Default.RunSpec);
        }
        catch (JsonException ex)
        {
            throw new RunSpecException($"run.json isn't valid JSON: {ex.Message}");
        }
        if (spec is null) throw new RunSpecException("run.json is empty (null).");
        if (spec.Command().Count == 0) throw new RunSpecException("run.json has no command: neither Entrypoint nor Cmd.");
        if (spec.StopSignal is { Length: > 0 } stop && Signals.Parse(stop) is null) throw new RunSpecException($"run.json's StopSignal {stop} isn't a signal.");
        return spec;
    }

    public static RunSpec Load(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RunSpecException($"{path} can't be read: {ex.Message}");
        }
        return Parse(json);
    }
}

/// <summary>An image's health check, as Docker's image inspect gives it (durations in nanoseconds; 0 for Docker's default).</summary>
internal sealed class HealthConfig
{
    public List<string>? Test { get; set; }
    public long Interval { get; set; }
    public long Timeout { get; set; }
    public long StartPeriod { get; set; }
    public long StartInterval { get; set; }
    public int Retries { get; set; }

    // Docker's defaults (daemon/health.go).
    public TimeSpan IntervalOr30s => Nanos(Interval, TimeSpan.FromSeconds(30));
    public TimeSpan TimeoutOr30s => Nanos(Timeout, TimeSpan.FromSeconds(30));
    public TimeSpan StartPeriodOr0 => Nanos(StartPeriod, TimeSpan.Zero);
    public TimeSpan StartIntervalOr5s => Nanos(StartInterval, TimeSpan.FromSeconds(5));
    public int RetriesOr3 => Retries > 0 ? Retries : 3;

    /// <summary>The probe's command line: CMD's own, or CMD-SHELL's through /bin/sh -c.</summary>
    public IReadOnlyList<string> Command() =>
        Test is { Count: > 1 } t ? t[0] == "CMD-SHELL" ? ["/bin/sh", "-c", string.Join(' ', t.Skip(1))] : t.Skip(1).ToList() : [];

    private static TimeSpan Nanos(long nanos, TimeSpan fallback) => nanos > 0 ? TimeSpan.FromTicks(nanos / 100) : fallback;
}

/// <summary>
/// A deploy's release command (Gitberth's, like npm run migrate): run once for the deploy that made the container, before
/// the app starts, through /bin/sh -c, with its time limit.
/// </summary>
internal sealed class ReleaseSpec
{
    public string? Command { get; set; }
    public int TimeoutSeconds { get; set; }

    /// <summary>Its time limit: its own, or 10 minutes.</summary>
    public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds > 0 ? TimeoutSeconds : 600);
}

/// <summary>run.json can't be used: why, in a sentence.</summary>
internal sealed class RunSpecException(string message) : Exception(message);
