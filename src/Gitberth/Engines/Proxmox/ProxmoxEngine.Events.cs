using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Gitberth.Engines.Proxmox;

// The events: Proxmox has no stream of them, so its list of guests is read every few seconds and each change is told as
// the event Docker would have sent.
public sealed partial class ProxmoxEngine
{
    /// <summary>One container as a round of polling saw it.</summary>
    /// <param name="Complete">Proxmox's status loop had read it (its status is running or stopped, not unknown).</param>
    internal sealed record Polled(string Id, string Name, string Image, IReadOnlyDictionary<string, string> Labels, string Status, long Uptime,
        long MemoryLimit, double Cpus, bool Complete);

    /// <summary>A round of polling: every container, by node and number, as of when the list was read.</summary>
    internal sealed record Round(DateTime At, IReadOnlyDictionary<(string Node, int Vmid), Polled> Containers);

    /// <summary>One change a round saw: the container's ID, Docker's action, when, and the event as Docker would have sent it.</summary>
    internal sealed record Change(string Id, string Action, DateTime At, string Line);

    // The last round any event stream polled: a stream that starts again starts from it, so what changed meanwhile is told.
    private Round? _lastRound;

    /// <summary>
    /// The containers' changes, as the lines of Docker's event stream (one JSON object each, type container), from the list
    /// of guests read every <see cref="PollEvery"/>: one read a round, whatever the number of containers (and a container's
    /// configuration read once, when it's first seen). The first round is where the stream starts, unless an earlier
    /// stream's last round is known: then what changed since that one is told first. Once the first round is read,
    /// <see cref="IEngine.Containers"/> keeps what it lists while the stream lasts. It goes on until it's cancelled, and
    /// cancelled between rounds it simply ends.
    /// </summary>
    internal async IAsyncEnumerable<string> EventLinesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        Round? before;
        lock (_gate) before = _lastRound;
        var following = false;
        try
        {
            while (true)
            {
                var (changes, seen) = Compare(before, await PollAsync(ct));
                lock (_gate)
                {
                    _lastRound = seen;
                    // When it was seen stopped, unless Gitberth stopped it itself just before (then that's the time).
                    foreach (var change in changes.Where(c => c.Action == "die"))
                        if (!_stopped.TryGetValue(change.Id, out var at) || change.At - at > LiveAfterChange) _stopped[change.Id] = change.At;
                }
                if (!following)
                {
                    Containers.StartedFollowing();
                    following = true;
                }
                foreach (var change in changes) yield return change.Line;
                before = seen;
                var stopped = false;
                try
                {
                    await Task.Delay(PollEvery, Time, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    stopped = true;
                }
                if (stopped) yield break;
            }
        }
        finally
        {
            if (following) Containers.StoppedFollowing();
        }
    }

    /// <summary>A round: the list of guests, with each container's ID, name, image and labels from what's kept of it.</summary>
    internal async Task<Round> PollAsync(CancellationToken ct)
    {
        var rows = await RowsAsync(TimeSpan.Zero, ct);
        var known = new Known?[rows.Containers.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Containers.Count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct },
            async (i, token) => known[i] = await KnownAsync(rows.Containers[i], fresh: false, token));
        var present = rows.Containers.Select((row, i) => (Row: row, Known: known[i]!)).Where(p => p.Known is not null).ToList();
        var names = ProxmoxText.Names(present.Select(p => (p.Row.Vmid, Hostname(p.Row, p.Known.Config))));
        return new Round(rows.At, present.ToDictionary(p => (p.Row.Node, p.Row.Vmid), p =>
        {
            var (row, config) = (p.Row, p.Known.Config);
            var notes = ProxmoxNotes.Read(config.Description);
            var tags = row.Tags.Count > 0 ? row.Tags : config.Tags;
            return new Polled(p.Known.Id, names[row.Vmid], notes.Image ?? ProxmoxShapes.Lxc, ProxmoxShapes.Labels(notes, tags, row.Node, row.Vmid),
                row.Status, row.Uptime, row.MemoryLimit, row.Cpus, row.Status is "running" or "stopped");
        }));
    }

    /// <summary>
    /// What changed from one round to the next, as Docker tells it, container by container (by number): made (create, and
    /// start when it runs), started (start, at when its uptime says), stopped (die, then stop), restarted between rounds (its
    /// uptime went back: die, stop, start, restart), renamed, changed (its memory, CPUs or labels: update), or gone (die when
    /// it ran, then destroy). Another container under a number is the old one gone and a new one made. A container Proxmox
    /// hasn't read yet (unknown) is as it was. Nothing is told without an earlier round. Returns the round as it's seen from
    /// now on (unknown ones as they were).
    /// </summary>
    internal static (List<Change> Changes, Round Seen) Compare(Round? before, Round after)
    {
        var changes = new List<Change>();
        var seen = new Dictionary<(string Node, int Vmid), Polled>();
        foreach (var (key, now) in after.Containers.OrderBy(p => p.Key.Vmid).ThenBy(p => p.Key.Node, StringComparer.Ordinal))
        {
            var was = before?.Containers.GetValueOrDefault(key);
            if (was is not null && was.Id != now.Id)
            {
                Gone(was);
                was = null;
            }
            var c = now.Complete || was is null ? now : now with { Status = was.Status, Uptime = was.Uptime, MemoryLimit = was.MemoryLimit, Cpus = was.Cpus, Complete = was.Complete };
            seen[key] = c;
            if (before is null) continue;
            if (was is null)
            {
                Add(c, "create", after.At);
                if (c.Status == "running") Add(c, "start", Started(c));
                continue;
            }
            if (was.Name != c.Name) Add(c, "rename", after.At, was.Name);
            if ((was.Complete && c.Complete && (was.MemoryLimit != c.MemoryLimit || was.Cpus != c.Cpus)) || !SameLabels(was.Labels, c.Labels))
                Add(c, "update", after.At);
            switch (was.Status, c.Status)
            {
                case ("running", "running") when c.Uptime < was.Uptime:
                    var restarted = Started(c);
                    Add(c, "die", restarted.AddMilliseconds(-1));
                    Add(c, "stop", restarted.AddMilliseconds(-1));
                    Add(c, "start", restarted);
                    Add(c, "restart", restarted);
                    break;
                case ("running", not "running"):
                    Add(c, "die", after.At);
                    Add(c, "stop", after.At);
                    break;
                case (not "running", "running"):
                    Add(c, "start", Started(c));
                    break;
            }
        }
        foreach (var (key, was) in before?.Containers ?? new Dictionary<(string Node, int Vmid), Polled>())
            if (!after.Containers.ContainsKey(key)) Gone(was);
        return (changes, new Round(after.At, seen));

        void Add(Polled c, string action, DateTime at, string? oldName = null) => changes.Add(new Change(c.Id, action, at, Line(c, action, at, oldName)));

        void Gone(Polled was)
        {
            if (was.Status == "running") Add(was, "die", after.At);
            Add(was, "destroy", after.At);
        }

        // When it started, by its uptime: no earlier than the round before (when it wasn't running yet), nor later than this one.
        DateTime Started(Polled c)
        {
            var at = after.At - TimeSpan.FromSeconds(c.Uptime);
            return before is not null && at < before.At ? before.At : at > after.At ? after.At : at;
        }
    }

    private static bool SameLabels(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    /// <summary>
    /// A change as the line Docker's event stream would have for it: type container, the action, the container's ID, and
    /// its name, image and labels as the actor's attributes (a rename's old name too, as "/old").
    /// </summary>
    internal static string Line(Polled c, string action, DateTime at, string? oldName = null)
    {
        var attributes = new JsonObject();
        foreach (var (key, value) in c.Labels) attributes[key] = value;
        attributes["image"] = c.Image;
        attributes["name"] = c.Name;
        if (oldName is not null) attributes["oldName"] = "/" + oldName;
        var nanos = (at - DateTime.UnixEpoch).Ticks * 100;
        return new JsonObject
        {
            ["status"] = action,
            ["id"] = c.Id,
            ["from"] = c.Image,
            ["Type"] = "container",
            ["Action"] = action,
            ["Actor"] = new JsonObject { ["ID"] = c.Id, ["Attributes"] = attributes },
            ["scope"] = "local",
            ["time"] = nanos / 1_000_000_000,
            ["timeNano"] = nanos,
        }.ToJsonString();
    }
}
