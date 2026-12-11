using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Docker;

/// <summary>
/// Every container (stopped ones too) as Docker last listed it, shared by the background loops that look at all of them
/// (Health's stats, the logs, the down page, keep running, unhealthy restarts, the deploys' leftovers) and by the pages
/// (NetworkService's snapshot, which the app list, the menu and search are made from). The ones that ask while a list is
/// being read share that call. Docker's events make the list stale (a container made, started, stopped, gone, renamed,
/// paused, updated, or its health changed): the stream the event watcher follows (<see cref="DockerApi.StreamEventsAsync"/>)
/// says each one here before anyone hears of it, so the first ask after a change reads the list again. So do the changes
/// Gitberth makes itself, once made (<see cref="Touched"/>), whose events may not be heard yet. While the events aren't
/// followed (Gitberth starting, the stream down) nothing is kept, and every ask reads it again; when the stream starts again,
/// everything kept is stale, since whatever happened meanwhile wasn't heard of. A container's inspect is kept the same way,
/// until that container's next event. Each asker says how old a list may be (<see cref="Followed"/>, for most): that only
/// bounds how long a change no event told of stays hidden.
/// </summary>
public sealed class ContainerSnapshot
{
    /// <summary>
    /// How long a list or an inspect is kept while the events are followed, for the loops and pages that look often. A change
    /// heard of makes it stale at once, and so does one Gitberth makes itself, so this only bounds how long a change no event
    /// told of stays hidden: Docker drops events for a reader that falls behind, and a network connected outside Gitberth is a
    /// network's event, not a container's.
    /// </summary>
    public static readonly TimeSpan Followed = TimeSpan.FromMinutes(1);

    private readonly Reader _list;
    private readonly Lock _gate = new();
    // The inspects kept, as Docker's JSON with when it was asked for, by container ID: each caller gets its own copy to read.
    private readonly Dictionary<string, (string Json, DateTime Asked)> _inspects = new(StringComparer.Ordinal);
    // Bumped by every change heard of or made, and when the events start or stop being followed: a list or inspect read
    // since the last bump is current.
    private long _changes;
    // How many event streams follow now (one, the event watcher's, or none).
    private int _following;
    private Read? _last, _reading;

    private delegate Task<Listing> Reader(CancellationToken ct);

    /// <param name="list">How every container is listed (the Engine API's GET containers/json?all=true).</param>
    public ContainerSnapshot(Func<CancellationToken, Task<List<RunningContainer>>> list) =>
        _list = async ct => new Listing(await list(ct), null);

    private ContainerSnapshot(Reader list) => _list = list;

    /// <summary>
    /// Over Docker's own answer to GET containers/json?all=true: each read gives the loops' list and, when it's asked for, the
    /// pages' list with ports and networks (<see cref="ListWithNetworksAsync"/>), from the one call.
    /// </summary>
    internal static ContainerSnapshot OverAnswer(Func<CancellationToken, Task<string>> answer) =>
        new(new Reader(async ct => Listing.Of(await answer(ct))));

    /// <summary>The clock the lists' ages go by; the tests' own.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    private sealed record Read(Task<Listing> Task, DateTime Asked, long Changes);

    // One read: the loops' list, and the pages' made from the same answer only when one asks for it (none without the answer).
    private sealed record Listing(List<RunningContainer> Containers, Lazy<List<NetworkContainer>>? Networked)
    {
        public static Listing Of(string answer) =>
            new(DockerApi.ParseContainers(answer), new Lazy<List<NetworkContainer>>(() => NetworkContainer.ParseList(answer)));
    }

    /// <summary>Whether Docker's events are followed now: only then is anything kept between asks.</summary>
    public bool Following
    {
        get
        {
            lock (_gate) return _following > 0;
        }
    }

    /// <summary>
    /// Where the changes stand while Docker's events are followed: it moves on with every change heard of or made (and when
    /// the events start or stop being followed), so whatever was read when it stood where it stands now is still current
    /// as far as Gitberth knows; for what Gitberth keeps besides this list (a tag's image). Null while the events aren't
    /// followed, when a change could go unheard.
    /// </summary>
    public long? Mark
    {
        get
        {
            lock (_gate) return _following > 0 ? _changes : null;
        }
    }

    /// <summary>
    /// A container that changed, by its ID, as Docker's event about it is heard; null when anything kept could be stale (the
    /// events started or stopped being followed). For what's kept of one container elsewhere that only its own changes make
    /// stale (its CPU limit), and isn't worth reading again after every change Gitberth makes: those come with events of
    /// their own, so <see cref="Touched"/> doesn't raise it. A handler returns at once; one that throws is passed over, as
    /// the event stream isn't its to stop.
    /// </summary>
    public event Action<string?>? Stale;

    private void Tell(string? id)
    {
        if (Stale is not { } stale) return;
        foreach (var handler in stale.GetInvocationList().Cast<Action<string?>>())
            try
            {
                handler(id);
            }
            catch (Exception)
            {
                // The others are still told, and the stream goes on.
            }
    }

    /// <summary>
    /// Every container, from a list asked for no more than <paramref name="maxAge"/> ago and since the last change heard of;
    /// else read now. A list being read when it's asked for is shared, whether or not the events are followed. The list is
    /// shared with the other loops: it isn't changed.
    /// </summary>
    public async Task<IReadOnlyList<RunningContainer>> ListAsync(TimeSpan maxAge, CancellationToken ct = default) =>
        (await ReadAsync(maxAge, ct)).Containers;

    /// <summary>
    /// Every container with its ports and networks as Docker structures them, as the pages show them: the same list as
    /// <see cref="ListAsync"/>, kept and shared the same way, from the same reads. Only over Docker's own answer
    /// (<see cref="OverAnswer"/>). The list is shared: it isn't changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">This snapshot isn't over Docker's answer, so it has no networks to give.</exception>
    public async Task<IReadOnlyList<NetworkContainer>> ListWithNetworksAsync(TimeSpan maxAge, CancellationToken ct = default) =>
        (await ReadAsync(maxAge, ct)).Networked?.Value ?? throw new InvalidOperationException("This list of containers has no networks: it isn't Docker's own answer.");

    private async Task<Listing> ReadAsync(TimeSpan maxAge, CancellationToken ct)
    {
        Read read;
        TaskCompletionSource<Listing>? mine = null;
        lock (_gate)
        {
            var now = Time.GetUtcNow().UtcDateTime;
            if (_following > 0 && _last is { } last && last.Changes == _changes && now - last.Asked <= maxAge) read = last;
            else if (_reading is { } reading && reading.Changes == _changes && now - reading.Asked <= maxAge) read = reading;
            else
            {
                mine = new TaskCompletionSource<Listing>(TaskCreationOptions.RunContinuationsAsynchronously);
                _reading = read = new Read(mine.Task, now, _changes);
            }
        }
        // Read outside the lock, in this caller's flow: the call is counted as the first asker's.
        if (mine is not null) _ = FillAsync(read, mine);
        return await read.Task.WaitAsync(ct);
    }

    // One read for everyone who asked for it: not cut short by any one of them, so one that gives up doesn't fail the others
    // (every call to Docker has a timeout of its own). What it read is kept unless a newer read is.
    private async Task FillAsync(Read read, TaskCompletionSource<Listing> done)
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
        Tell(null);
    }

    /// <summary>An event stream ended: nothing kept is current from now on, nor kept until one follows again.</summary>
    internal void StoppedFollowing()
    {
        lock (_gate)
        {
            _following = Math.Max(0, _following - 1);
            ForgetLocked();
        }
        Tell(null);
    }

    /// <summary>
    /// Gitberth changed containers itself (a change DockerApi or DockerCli made, once it's made): whatever is kept may be from
    /// before it, and its events may not be heard yet, so the next ask reads again, as after an event. A page that shows the
    /// app it just stopped never shows it running.
    /// </summary>
    public void Touched()
    {
        lock (_gate) ForgetLocked();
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
        Tell(id);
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
            // By Docker's name: Podman says a container's removal is "remove", where Docker says "destroy".
            return id.Length > 0 && action.Length > 0 ? (id, Engines.EngineEvents.DockerAction("container", action.Trim())) : null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}
