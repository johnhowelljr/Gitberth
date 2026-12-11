namespace Gitberth.Agent;

/// <summary>One exec: made, then started once (running), then ended with its exit code.</summary>
internal sealed class ExecInstance(string id, ExecConfig config, DateTime created)
{
    private readonly object _gate = new();

    public string Id { get; } = id;
    public ExecConfig Config { get; } = config;
    public DateTime Created { get; } = created;

    public bool Started { get; private set; }
    public bool Running { get; private set; }
    public int? ExitCode { get; private set; }
    public int Pid { get; private set; }
    public DateTime? Ended { get; private set; }
    public IExecProcess? Process { get; private set; }

    /// <summary>A size asked for before it started, or since: the terminal gets it.</summary>
    public (int Rows, int Cols)? Size { get; set; }

    /// <summary>Marks it started, once: false when it was started already.</summary>
    public bool TryStart()
    {
        lock (_gate)
        {
            if (Started) return false;
            Started = true;
            return true;
        }
    }

    public void Begin(IExecProcess process)
    {
        lock (_gate)
        {
            Process = process;
            Pid = process.Pid;
            Running = true;
        }
    }

    /// <summary>It ended with <paramref name="code"/>: what GET exec/{id}/json says from now on.</summary>
    public void Finish(int code, DateTime at)
    {
        lock (_gate)
        {
            Running = false;
            ExitCode = code;
            Ended = at;
        }
    }
}

/// <summary>
/// The execs made in this container, by ID (64 hex characters, as Docker's): kept while they run, and for
/// <see cref="Keep"/> after they ended (or were made and never started), and never more than <see cref="MaxEntries"/>:
/// the oldest of those that ended or never started goes first.
/// </summary>
internal sealed class ExecTable(TimeProvider? clock = null)
{
    public const int MaxEntries = 256;
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, ExecInstance> _all = new(StringComparer.Ordinal);

    public DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public int Count
    {
        get
        {
            lock (_all) return _all.Count;
        }
    }

    /// <summary>A new exec; null when the table holds <see cref="MaxEntries"/> that all still run.</summary>
    public ExecInstance? Add(ExecConfig config)
    {
        var now = Now;
        lock (_all)
        {
            foreach (var old in _all.Values.Where(e => Done(e, now)).Select(e => e.Id).ToList()) _all.Remove(old);
            if (_all.Count >= MaxEntries)
            {
                var oldest = _all.Values.Where(e => !e.Running).OrderBy(e => e.Ended ?? e.Created).FirstOrDefault();
                if (oldest is null) return null;
                _all.Remove(oldest.Id);
            }
            var exec = new ExecInstance(NewId(), config, now);
            _all[exec.Id] = exec;
            return exec;
        }
    }

    /// <summary>
    /// A new ID: 64 random hex characters, as Docker's. From Guid's random source (the system's own): System.Security.Cryptography
    /// would go through OpenSSL, which a static program can't load.
    /// </summary>
    internal static string NewId() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    public ExecInstance? Get(string id)
    {
        lock (_all) return _all.TryGetValue(id, out var exec) ? exec : null;
    }

    // Ended (or made and never started) longer than Keep ago.
    private static bool Done(ExecInstance e, DateTime now) =>
        !e.Running && (e.Ended is { } ended ? now - ended > Keep : !e.Started && now - e.Created > Keep);
}
