using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Health;

/// <summary>One network interface of a container's, with the bytes it received and sent.</summary>
public readonly record struct HostInterface(string Name, ulong RxBytes, ulong TxBytes);

/// <summary>
/// One container's counters as the stats helper read them: from its cgroup (v2), and from /proc/&lt;pid&gt;/net/dev of a
/// process of its. A null part is one the helper couldn't read.
/// </summary>
/// <param name="CpuMicros">cpu.stat's usage_usec: the CPU time it used, in microseconds.</param>
/// <param name="MemoryCurrent">memory.current.</param>
/// <param name="InactiveFile">memory.stat's inactive_file: page cache the kernel can take back.</param>
/// <param name="MemoryMax">memory.max; <see cref="ulong.MaxValue"/> for "max", no limit.</param>
/// <param name="Interfaces">Its network's interfaces, lo left out; null when they couldn't be read.</param>
public sealed record HostCounters(ulong? CpuMicros, ulong? MemoryCurrent, ulong? InactiveFile, ulong? MemoryMax, IReadOnlyList<HostInterface>? Interfaces)
{
    /// <summary>
    /// The reading Docker's stats API gives for the same counters (DockerApi.ParseStats on cgroup v2): CPU in nanoseconds,
    /// memory without the inactive file cache, the limit no higher than the host's memory (<paramref name="hostMemory"/>,
    /// as Docker clamps it), and the bytes of the interfaces Docker made summed (<see cref="DockerMade"/>). There's none on
    /// the host's network (<paramref name="networkMode"/> "host"), whose interfaces are the host's, nor without a network
    /// ("none"), nor with no interface of Docker's, as Docker gives none then. Null when a part it needs couldn't be read:
    /// Docker's API is asked instead.
    /// </summary>
    public StatsReading? Reading(DateTime readAt, string? networkMode, ulong hostMemory)
    {
        if (CpuMicros is not { } cpu || cpu > ulong.MaxValue / 1000 || MemoryCurrent is not { } usage || InactiveFile is not { } cache
            || MemoryMax is not { } max) return null;
        NetCounters? network = null;
        if (networkMode is not ("host" or "none"))
        {
            if (Interfaces is null) return null;
            ulong rx = 0, tx = 0;
            var counted = false;
            foreach (var nic in Interfaces.Where(n => DockerMade(n.Name)))
            {
                rx += nic.RxBytes;
                tx += nic.TxBytes;
                counted = true;
            }
            if (counted) network = new NetCounters(rx, tx);
        }
        var limit = hostMemory > 0 && max > hostMemory ? hostMemory : max;
        return new StatsReading(cpu * 1000, cache < usage ? usage - cache : usage, limit, network, readAt);
    }

    /// <summary>
    /// Whether Docker made the interface, so its stats API counts it: Docker names the ones it puts in a container eth0,
    /// eth1… A tunnel a container makes itself (wg0, tun0, tailscale0) is the container's own, and Docker counts none of it.
    /// </summary>
    public static bool DockerMade(string name) =>
        name.Length > 3 && name.StartsWith("eth", StringComparison.Ordinal) && name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;
}

/// <summary>One reading of the stats helper's: when it was taken, and each container's counters by its full ID.</summary>
public sealed record HostStatsBlock(DateTime ReadAt, IReadOnlyDictionary<string, HostCounters> Containers)
{
    /// <summary>The container's reading (see <see cref="HostCounters.Reading"/>); null when the helper has none of it.</summary>
    public StatsReading? Reading(string id, string? networkMode, ulong hostMemory) =>
        Containers.TryGetValue(id, out var counters) ? counters.Reading(ReadAt, networkMode, hostMemory) : null;
}

/// <summary>
/// The stats helper: a container of Gitberth's own image (nothing to pull) that reads every container's counters from the
/// host's cgroup files every 5 seconds and prints them, so Health's readings cost Docker no calls (HostStats follows it). It
/// sees the host's processes and cgroups (the host's PID and cgroup namespaces, /sys/fs/cgroup read-only), and nothing
/// else: no network, no capabilities, nobody's user, a read-only root, 32 MiB of memory, and no log, so its output goes
/// only to Gitberth, attached, and is kept nowhere. It ends by itself after its readings are done (an hour), and Docker
/// removes it.
/// </summary>
public static class StatsHelper
{
    /// <summary>Its <see cref="HostScanHelper.Label"/>: gitberth-helper-stats-1a2b3c4d5e6f.</summary>
    public const string Kind = "stats";

    /// <summary>What it is, after "This is" or "&lt;name&gt; is".</summary>
    public const string What =
        "a Gitberth helper: it reads every container's CPU, memory and network from the host for Health. Gitberth starts the next one every hour.";

    // A container's cgroup is named by its full ID: <id> (Docker's cgroupfs driver, Docker inside Docker), libpod-<id>
    // (Podman's cgroupfs driver, under libpod_parent), or <prefix>-<id>.scope (systemd's driver: docker-<id>.scope or
    // libpod-<id>.scope, under system.slice, machine.slice or wherever an LXC or a cgroup parent puts it). Podman's
    // libpod-conmon-<id>.scope is its monitor's, not the container's.
    internal static readonly string Hex = string.Concat(Enumerable.Repeat("[0-9a-f]", 64));

    /// <summary>
    /// The helper's main process: $1 readings, at whole multiples of $3 ms of the clock plus $2 (the first at once), each
    /// a "T &lt;nanoseconds since 1970&gt;" line, a "C" line for each container's cgroup it finds ($4 the pattern of an ID, $5
    /// the awk program that reads one), then "."; then "Z", and it ends. On cgroup v1, "! v1" and it ends.
    /// </summary>
    internal const string Script =
        """
        [ -f /sys/fs/cgroup/cgroup.controllers ] || { echo '! v1'; exit 0; }
        cd /sys/fs/cgroup || exit 0
        n=0
        while :; do
          t=$(date +%s%N)
          find . -mindepth 1 -maxdepth 12 -type d \( -name "$4" -o -name "*-$4.scope" -o -name "libpod-$4" \) ! -name "*-conmon-*" 2>/dev/null | awk -v t="$t" "$5"
          n=$((n + 1))
          [ "$n" -lt "$1" ] || break
          w=$(( $3 - ($(date +%s%3N) - $2) % $3 ))
          sleep "$((w / 1000)).$(printf %03d $((w % 1000)))"
        done
        echo Z
        """;

    /// <summary>
    /// One reading, from the cgroups find lists (one a line): "C &lt;id&gt; &lt;usage_usec&gt; &lt;memory.current&gt;
    /// &lt;inactive_file&gt; &lt;memory.max&gt;", then each interface but lo as &lt;name&gt;:&lt;rx&gt;:&lt;tx&gt;, or "-" when there's no
    /// process to read them from. "-" for a number it couldn't read. The process is the first in the container's own cgroup;
    /// when it has none (systemd, or Docker, inside it: their processes are in cgroups of their own below), the first of
    /// init's or of one below. Nothing is added up: the numbers are printed as the files have them (awk's numbers are
    /// doubles), and Gitberth sums them.
    /// </summary>
    internal const string Awk =
        """
        function first(f,  s) { s = ""; if ((getline s < f) <= 0) s = ""; close(f); return s }
        function key(f, k,  s, a) {
          while ((getline s < f) > 0) if (split(s, a, " ") >= 2 && a[1] == k) { close(f); return a[2] }
          close(f); return ""
        }
        function num(s) { return s ~ /^[0-9]+$/ ? s : "-" }
        function pid(d,  s, c, p) {
          s = first(d "/cgroup.procs")
          if (s ~ /^[1-9][0-9]*$/) return s
          if (index(d, "'") > 0) return ""
          c = "cat '" d "/init/cgroup.procs' '" d "/init.scope/cgroup.procs' '" d "'/*/cgroup.procs 2>/dev/null"
          s = ""
          while ((c | getline p) > 0) if (s == "" && p ~ /^[1-9][0-9]*$/) s = p
          close(c)
          return s
        }
        function net(p,  f, s, c, a, nm, out, got) {
          if (p == "") return " -"
          f = "/proc/" p "/net/dev"; out = ""; got = 0
          while ((getline s < f) > 0) {
            got = 1
            c = index(s, ":"); if (c == 0) continue
            nm = substr(s, 1, c - 1); gsub(/[ \t]/, "", nm)
            if (nm == "lo" || split(substr(s, c + 1), a, " ") < 9) continue
            out = out " " nm ":" a[1] ":" a[9]
          }
          close(f)
          return got ? out : " -"
        }
        BEGIN { print "T " t }
        {
          d = $0; id = d; sub(/.*\//, "", id); sub(/^.*-/, "", id); sub(/\.scope$/, "", id)
          if (length(id) != 64) next
          m = first(d "/memory.max"); if (m != "max") m = num(m)
          c = num(key(d "/cpu.stat", "usage_usec")); u = num(first(d "/memory.current")); i = num(key(d "/memory.stat", "inactive_file"))
          print "C " id " " c " " u " " i " " m net(pid(d))
        }
        END { print "." }
        """;

    /// <summary>The most memory it may use.</summary>
    public const long Memory = 32L * 1024 * 1024;

    /// <summary>
    /// POST containers/create for the helper: Gitberth's own image (<paramref name="image"/>), the host's PID and cgroup
    /// namespaces (and its user namespace, which an engine that remaps users asks of a container that shares the host's
    /// PIDs; elsewhere it's every container's anyway), no network, user nobody, no capabilities, no new privileges and no
    /// SELinux label (other containers' files are another label's), a read-only root, 32 MiB, at most 32 processes, no
    /// log, removed once it ends. The image's VOLUME paths (<paramref name="imageVolumes"/>: Gitberth's /data) get a tmpfs
    /// each, so Docker makes no volume for them. <paramref name="readings"/> readings every <paramref name="periodMs"/> ms
    /// of the clock, at whole multiples of it plus <paramref name="phaseMs"/>.
    /// </summary>
    public static JsonObject Body(string image, IEnumerable<string> imageVolumes, int readings, int phaseMs, int periodMs) => new()
    {
        ["Image"] = image,
        ["Entrypoint"] = new JsonArray("/bin/sh", "-c"),
        ["Cmd"] = new JsonArray(Script, "sh", Text(readings), Text(phaseMs), Text(periodMs), Hex, Awk),
        ["User"] = "65534:65534",
        ["WorkingDir"] = "/",
        ["AttachStdout"] = true,
        ["AttachStderr"] = true,
        ["Labels"] = new JsonObject { [HostScanHelper.Label] = Kind },
        ["HostConfig"] = new JsonObject
        {
            ["PidMode"] = "host",
            ["CgroupnsMode"] = "host",
            ["UsernsMode"] = "host",
            ["NetworkMode"] = "none",
            ["ReadonlyRootfs"] = true,
            ["CapDrop"] = new JsonArray("ALL"),
            ["SecurityOpt"] = new JsonArray("no-new-privileges", "label=disable"),
            ["Memory"] = Memory,
            ["PidsLimit"] = 32,
            ["LogConfig"] = new JsonObject { ["Type"] = "none" },
            ["AutoRemove"] = true,
            ["RestartPolicy"] = new JsonObject { ["Name"] = "no" },
            ["Tmpfs"] = new JsonObject(imageVolumes.Distinct(StringComparer.Ordinal)
                .Select(v => KeyValuePair.Create(v, (JsonNode?)JsonValue.Create("size=1m")))),
        },
    };

    /// <summary>What the helper's "! …" line means, in words.</summary>
    internal static string Problem(string said) => said switch
    {
        "v1" => "this host's cgroups are version 1, which the stats helper doesn't read",
        _ => $"the stats helper says: {said}",
    };

    /// <summary>A "C …" line: the container's full ID and its counters; null for a line that isn't one.</summary>
    internal static (string Id, HostCounters Counters)? Container(string line)
    {
        var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length < 6 || f[0] != "C" || !IsId(f[1])) return null;
        List<HostInterface>? interfaces = null;
        if (f.Length != 7 || f[6] != "-")
        {
            interfaces = new List<HostInterface>(f.Length - 6);
            foreach (var part in f.AsSpan(6))
            {
                var p = part.Split(':');
                if (p.Length != 3 || p[0].Length == 0 || Number(p[1]) is not { } rx || Number(p[2]) is not { } tx)
                {
                    interfaces = null;
                    break;
                }
                interfaces.Add(new HostInterface(p[0], rx, tx));
            }
        }
        return (f[1], new HostCounters(Number(f[2]), Number(f[3]), Number(f[4]), f[5] == "max" ? ulong.MaxValue : Number(f[5]), interfaces));
    }

    private static bool IsId(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static ulong? Number(string s) => ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The stats helper's output, a line at a time (<see cref="StatsHelper.Script"/>): "T &lt;ns&gt;" starts a reading, each "C"
/// line gives a container's counters, "." ends it. A container that comes twice in one reading isn't taken from it at all:
/// which one is its own can't be told. "! &lt;why&gt;" says the helper can't read here; "Z" that its readings are done.
/// Anything else is left alone.
/// </summary>
internal sealed class StatsHelperOutput
{
    private DateTime? _at;
    private Dictionary<string, HostCounters>? _containers;
    private readonly HashSet<string> _twice = new(StringComparer.Ordinal);

    /// <summary>Why it can't read here, as it said ("! …"); null while it hasn't said.</summary>
    public string? Problem { get; private set; }

    /// <summary>Its readings are done ("Z"): it ends now.</summary>
    public bool Ended { get; private set; }

    /// <summary>Readings that ended without a time they were taken at: never shown.</summary>
    public int Unreadable { get; private set; }

    /// <summary>Takes one line; a reading it completes is returned.</summary>
    public HostStatsBlock? Line(string line)
    {
        if (line.StartsWith("T ", StringComparison.Ordinal))
        {
            _at = long.TryParse(line.AsSpan(2).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ns) && ns > 0
                ? DateTime.UnixEpoch.AddTicks(ns / 100)
                : null;
            _containers = new Dictionary<string, HostCounters>(StringComparer.Ordinal);
            _twice.Clear();
            return null;
        }
        if (line.StartsWith("C ", StringComparison.Ordinal))
        {
            if (_containers is not null && StatsHelper.Container(line) is var (id, counters) && !_containers.TryAdd(id, counters)) _twice.Add(id);
            return null;
        }
        if (line == ".")
        {
            var (at, containers) = (_at, _containers);
            (_at, _containers) = (null, null);
            if (containers is null) return null;
            if (at is not { } time)
            {
                Unreadable++;
                return null;
            }
            foreach (var id in _twice) containers.Remove(id);
            return new HostStatsBlock(time, containers);
        }
        if (line.StartsWith("! ", StringComparison.Ordinal)) Problem = line[2..].Trim();
        else if (line == "Z") Ended = true;
        return null;
    }
}

/// <summary>
/// The helper's attached output as Docker sends it for a container without a TTY: frames of [stream (1 stdout, 2 stderr),
/// 0, 0, 0, length (4 bytes, big-endian)] and that many bytes. Gives stdout's lines as they complete, and keeps stderr's
/// last line, which says why when something went wrong. A stream that isn't framed is read as it comes; a line longer
/// than <see cref="MaxLine"/> is dropped.
/// </summary>
internal sealed class StatsHelperFrames
{
    public const int MaxLine = 64 * 1024;
    private const int MaxFrame = 1024 * 1024;

    private readonly List<byte> _pending = [];
    private readonly List<byte> _out = [], _err = [];
    private bool _outTooLong, _errTooLong, _raw;

    /// <summary>The last line it wrote to stderr; null for none.</summary>
    public string? LastError { get; private set; }

    /// <summary>Takes the next bytes of the stream and adds every stdout line they complete to <paramref name="lines"/>.</summary>
    public void Push(ReadOnlySpan<byte> data, List<string> lines)
    {
        if (_raw)
        {
            Payload(1, data, lines);
            return;
        }
        _pending.AddRange(data);
        var span = CollectionsMarshal.AsSpan(_pending);
        var start = 0;
        while (span.Length - start >= 8)
        {
            var header = span.Slice(start, 8);
            var size = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            if (header[0] > 2 || header[1] != 0 || header[2] != 0 || header[3] != 0 || size > MaxFrame)
            {
                // Not framed after all: the rest as it comes.
                _raw = true;
                Payload(1, span[start..], lines);
                start = span.Length;
                break;
            }
            if (span.Length - start - 8 < size) break;
            Payload(header[0], span.Slice(start + 8, (int)size), lines);
            start += 8 + (int)size;
        }
        _pending.RemoveRange(0, start);
    }

    private void Payload(byte stream, ReadOnlySpan<byte> payload, List<string> lines)
    {
        var err = stream == 2;
        var line = err ? _err : _out;
        foreach (var b in payload)
        {
            if (b != (byte)'\n')
            {
                if (line.Count < MaxLine) line.Add(b);
                else if (err) _errTooLong = true;
                else _outTooLong = true;
                continue;
            }
            var tooLong = err ? _errTooLong : _outTooLong;
            var text = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(line)).TrimEnd('\r');
            line.Clear();
            if (err)
            {
                _errTooLong = false;
                if (!tooLong && text.Trim().Length > 0) LastError = text.Trim();
            }
            else
            {
                _outTooLong = false;
                if (!tooLong) lines.Add(text);
            }
        }
    }
}
