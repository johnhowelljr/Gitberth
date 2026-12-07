using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Docker;

/// <summary>
/// Every container (stopped ones too) as Docker last listed it, shared by the background loops that look at all of them:
/// Health's stats, the logs, the down page, keep running and unhealthy restarts. Each asks for a list no older than its
/// own interval, and the ones that ask while a list is being read share that call. Docker's events make the list stale (a
/// container made, started, stopped, gone, renamed, paused, updated, or its health changed): the stream the event watcher
/// follows (<see cref="DockerApi.StreamEventsAsync"/>) says each one here before anyone hears of it, so the first ask after
/// a change reads the list again. While the events aren't followed (Gitberth starting, the stream down) nothing is kept,
/// and every ask reads it again; when the stream starts again, everything kept is stale, since whatever happened meanwhile
/// wasn't heard of. A container's inspect is kept the same way, until that container's next event, and no longer than its
/// asker's interval: so an event Docker never sent (it drops them for a reader that falls behind) hides a change for one
/// interval at most, as it would from the list.
/// </summary>
public sealed class ContainerSnapshot
{
    private readonly Func<CancellationToken, Task<List<RunningContainer>>> _list;
    private readonly Lock _gate = new();
    // The inspects kept, as Docker's JSON with when it was asked for, by container ID: each caller gets its own copy to read.
    private readonly Dictionary<string, (string Json, DateTime Asked)> _inspects = new(StringComparer.Ordinal);
    // Bumped by every change heard of, and when the events start or stop being followed: a list or inspect read since the
    // last bump is current.
    private long _changes;
    // How many event streams follow now (one, the event watcher's, or none).
    private int _following;
    private Read? _last, _reading;

    /// <param name="list">How every container is listed (the Engine API's GET containers/json?all=true).</param>
    public ContainerSnapshot(Func<CancellationToken, Task<List<RunningContainer>>> list) => _list = list;

    /// <summary>The clock the lists' ages go by; the tests' own.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    private sealed record Read(Task<List<RunningContainer>> Task, DateTime Asked, long Changes);

    /// <summary>Whether Docker's events are followed now: only then is anything kept between asks.</summary>
    public bool Following
    {
        get
        {
            lock (_gate) return _following > 0;
        }
    }

    /// <summary>
    /// Every container, from a list asked for no more than <paramref name="maxAge"/> ago and since the last change heard of;
    /// else read now. A list being read when it's asked for is shared, whether or not the events are followed. The list is
    /// shared with the other loops: it isn't changed.
    /// </summary>
    public async Task<IReadOnlyList<RunningContainer>> ListAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        Read read;
        TaskCompletionSource<List<RunningContainer>>? mine = null;
        lock (_gate)
        {
            var now = Time.GetUtcNow().UtcDateTime;
            if (_following > 0 && _last is { } last && last.Changes == _changes && now - last.Asked <= maxAge) read = last;
            else if (_reading is { } reading && reading.Changes == _changes && now - reading.Asked <= maxAge) read = reading;
            else
            {
                mine = new TaskCompletionSource<List<RunningContainer>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _reading = read = new Read(mine.Task, now, _changes);
            }
        }
        // Read outside the lock, in this caller's flow: the call is counted as the first asker's.
        if (mine is not null) _ = FillAsync(read, mine);
        return await read.Task.WaitAsync(ct);
    }

    // One read for everyone who asked for it: not cut short by any one of them, so one that gives up doesn't fail the others
    // (every call to Docker has a timeout of its own). What it read is kept unless a newer read is.
    private async Task FillAsync(Read read, TaskCompletionSource<List<RunningContainer>> done)
    {
        try
        {
            var listed = await _list(CancellationToken.None);
            lock (_gate)
            {
                if (ReferenceEquals(_reading, read)) _reading = null;
                // One read from before a change that ends after a read from since doesn't take its place.
                if (_last is null || read.Changes > _last.Changes || (read.Changes == _last.Changes && read.Asked >= _last.Asked)) _last = read;
            }
            done.SetResult(listed);
        }
        catch (Exception ex)
        {
            lock (_gate)
                if (ReferenceEquals(_reading, read)) _reading = null;
            done.SetException(ex);
            // Its askers may all have given up: the failure is theirs to see, not the finalizer's.
            _ = done.Task.Exception;
        }
    }

    /// <summary>
    /// A container's inspect, kept since its last event (by its ID, as the lists give it) while the events are followed, if
    /// it was asked for no more than <paramref name="maxAge"/> ago; else read with <paramref name="read"/>, the caller's own
    /// way to Docker, whose failures stay the caller's. None for a container that isn't there. Each caller gets its own copy.
    /// </summary>
    public async Task<JsonObject?> InspectAsync(string id, TimeSpan maxAge, Func<string, CancellationToken, Task<JsonObject?>> read, CancellationToken ct = default)
    {
        string? kept = null;
        long changes;
        DateTime asked;
        lock (_gate)
        {
            asked = Time.GetUtcNow().UtcDateTime;
            if (_following > 0 && _inspects.TryGetValue(id, out var known) && asked - known.Asked <= maxAge) kept = known.Json;
            changes = _changes;
        }
        if (kept is not null) return JsonNode.Parse(kept) as JsonObject;
        var fresh = await read(id, ct);
        if (fresh is null) return null;
        var text = fresh.ToJsonString();
        // Kept only when nothing changed while it was read: it could be from before the change.
        lock (_gate)
            if (_following > 0 && _changes == changes) _inspects[id] = (text, asked);
        return fresh;
    }

    /// <summary>An event stream follows from now on: whatever happened before isn't known to be in what's kept.</summary>
    internal void StartedFollowing()
    {
        lock (_gate)
        {
            _following++;
            ForgetLocked();
        }
    }

    /// <summary>An event stream ended: nothing kept is current from now on, nor kept until one follows again.</summary>
    internal void StoppedFollowing()
    {
        lock (_gate)
        {
            _following = Math.Max(0, _following - 1);
            ForgetLocked();
        }
    }

    /// <summary>A container's event: the list is stale, and so is that container's inspect, unless it changed nothing they say.</summary>
    internal void Changed(string id, string action)
    {
        if (!MakesStale(action)) return;
        lock (_gate)
        {
            _changes++;
            _inspects.Remove(id);
        }
    }

    /// <summary>
    /// The actions that change what a list or an inspect says of a container. Not exec_* (a health check's run, every few
    /// seconds), attach, resize, top, copy and the like: they change neither.
    /// </summary>
    internal static bool MakesStale(string action) =>
        action is "create" or "start" or "restart" or "die" or "kill" or "stop" or "oom" or "pause" or "unpause" or "destroy"
            or "rename" or "update" or "health_status";

    private void ForgetLocked()
    {
        _changes++;
        _inspects.Clear();
    }

    /// <summary>
    /// A line of Docker's event stream as a change: the container's ID and the action, without what follows its colon
    /// ("health_status: healthy", "exec_start: sh -c true"); null for anything else.
    /// </summary>
    internal static (string Id, string Action)? ChangeOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Text(root, "Type") is { Length: > 0 } type && type != "container") return null;
            var action = Text(root, "Action") is { Length: > 0 } a ? a : Text(root, "status");
            var id = root.TryGetProperty("Actor", out var actor) && Text(actor, "ID") is { Length: > 0 } i ? i : Text(root, "id");
            if (action.IndexOf(':') is >= 0 and var colon) action = action[..colon];
            return id.Length > 0 && action.Length > 0 ? (id, action.Trim()) : null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}
