using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gitberth.Docker;
using Gitberth.Services;

namespace Gitberth.Domains;

/// <summary>
/// gitberth-edge: Gitberth's edge, one small nginx container that applies vercel.json's routing on the domains of apps that
/// serve themselves, and answers the www (or apex) name of a domain with a redirect to it. Gitberth makes it when a domain
/// first needs it and removes it when none does. It's on Gitberth's network, where it reaches each app by its container's
/// name (through Docker's DNS, at request time, so a stopped app is a 502, never a refused configuration), and it's
/// published on 127.0.0.1 only, for cloudflared on the host's network. Its configuration is Gitberth's
/// (<see cref="Detection.NginxRouting.EdgeConfig"/>): each change is checked with nginx -t and then reloaded, which drops no
/// request; one nginx refuses is put back. It never serves Gitberth's own pages: any other host gets a 404.
/// </summary>
/// <param name="home">This host's engine: the edge runs beside Gitberth, where cloudflared reaches it.</param>
public sealed partial class EdgeService(Engines.HomeEngine home, SettingsService settings, GitberthOptions options, ILogger<EdgeService> logger)
{
    private readonly IDockerCli _docker = home.Cli;

    public const string Container = "gitberth-edge";

    /// <summary>The image the static sites Gitberth builds are served with, so it's usually on the host already.</summary>
    public const string Image = "nginx:stable-alpine";

    /// <summary>Its gitberth.helper label: Gitberth's lists, counts and logs leave it out.</summary>
    public const string HelperKind = "edge";

    /// <summary>The volume that holds the sites' files (<see cref="Detection.NginxRouting.SitesRoot"/>): it outlives the edge.</summary>
    public const string SitesVolume = "gitberth-sites";

    private const string ConfigFile = "/etc/nginx/conf.d/gitberth-edge.conf";

    /// <summary>nginx's own configuration in the edge: written by Gitberth with each configuration (<see cref="MainConfig"/>).</summary>
    private const string MainFile = "/etc/nginx/nginx.conf";

    /// <summary>How many connections each of the edge's workers takes (the image's own nginx.conf took 1,024).</summary>
    public const int WorkerConnections = 16384;

    /// <summary>
    /// The edge's nginx.conf, in place of the image's: every domain goes through the edge, so each worker takes
    /// <see cref="WorkerConnections"/> connections (a request holds two, four behind a password) with the files to match,
    /// a request's headers must come within 15 seconds, and nothing is logged but what a server says
    /// (<see cref="Detection.NginxRouting.EdgeConfig"/>: no address ever, the security review of 2026-12-21). The rest is as
    /// the image has it (its user, pid file and error log, which is the container's output), so a reload finds nginx.
    /// </summary>
    internal static readonly string MainConfig =
        "# Gitberth's edge: nginx's own configuration, written by Gitberth with each change. Don't edit it here.\n"
        + "user nginx;\n"
        + "worker_processes auto;\n"
        + "worker_rlimit_nofile " + (WorkerConnections * 4).ToString(CultureInfo.InvariantCulture) + ";\n"
        + "error_log /var/log/nginx/error.log notice;\n"
        + "pid /run/nginx.pid;\n"
        + "events {\n    worker_connections " + WorkerConnections.ToString(CultureInfo.InvariantCulture) + ";\n}\n"
        + "http {\n"
        + "    include /etc/nginx/mime.types;\n"
        + "    default_type application/octet-stream;\n"
        + "    access_log off;\n"
        + "    sendfile on;\n"
        + "    keepalive_timeout 65;\n"
        + "    client_header_timeout 15s;\n"
        + "    include /etc/nginx/conf.d/*.conf;\n"
        + "}\n";

    /// <summary>How a configuration nginx refused is said: the edge runs the one it had, and trying again won't change that.</summary>
    public const string Refused = "nginx refused the new configuration";

    // What it runs: the image's own default site goes, and until Gitberth writes its configuration, a 404 for every host.
    // A restart keeps the last configuration Gitberth wrote.
    internal const string Boot =
        "rm -f /etc/nginx/conf.d/default.conf; "
        + "[ -f " + ConfigFile + " ] || printf 'server {\\n    listen 80 default_server;\\n    return 404;\\n}\\n' > " + ConfigFile + "; "
        + "exec nginx -g 'daemon off;'";

    // A new configuration from stdin, nginx's own (MainConfig) on its first line in base64 and the edge's after it: both
    // checked with nginx -t, then reloaded (new workers take the new limits); what nginx refuses is put back, both files,
    // and its words told.
    internal const string Push =
        "f=" + ConfigFile + "; m=" + MainFile + "; IFS= read -r main || exit 1; "
        + "printf '%s' \"$main\" | base64 -d > /tmp/gitberth-nginx.next || exit 1; cat > /tmp/gitberth-edge.next || exit 1; "
        + "cp \"$f\" /tmp/gitberth-edge.prev 2>/dev/null; cp \"$m\" /tmp/gitberth-nginx.prev || exit 1; "
        + "cp /tmp/gitberth-nginx.next \"$m\" && cp /tmp/gitberth-edge.next \"$f\" || { cp /tmp/gitberth-nginx.prev \"$m\"; exit 1; }; "
        + "if ! out=$(nginx -t 2>&1); then cp /tmp/gitberth-nginx.prev \"$m\"; cp /tmp/gitberth-edge.prev \"$f\" 2>/dev/null; echo \"$out\" | grep -v -e 'syntax is ok' -e 'test failed' >&2; exit 3; fi; "
        + "nginx -s reload";

    /// <summary>What <see cref="Push"/> is given: nginx's own configuration in base64 on the first line, then the edge's.</summary>
    internal static string PushInput(string config) => Convert.ToBase64String(Encoding.UTF8.GetBytes(MainConfig)) + "\n" + config;

    // Configurations on their own, one a line in base64 on stdin: each in place of the edge's own (the image's nginx.conf,
    // its include of conf.d swapped for the one checked), with nginx -t. "N ok", or "N refused " and nginx's words in base64.
    internal const string Check =
        "w=/tmp/gitberth-edge-check.conf; c=/tmp/gitberth-edge.check; "
        + "sed 's#include /etc/nginx/conf.d/\\*.conf;#include /tmp/gitberth-edge.check;#' /etc/nginx/nginx.conf > \"$w\" || exit 1; "
        + "grep -q gitberth-edge.check \"$w\" || exit 4; n=0; "
        + "while IFS= read -r line; do n=$((n+1)); "
        + "if ! printf '%s' \"$line\" | base64 -d > \"$c\" 2>/dev/null; then echo \"$n bad\"; continue; fi; "
        + "if out=$(nginx -t -c \"$w\" 2>&1); then echo \"$n ok\"; "
        + "else echo \"$n refused $(printf '%s' \"$out\" | grep -v -e 'syntax is ok' -e 'test failed' | head -n 1 | base64 | tr -d '\\n')\"; fi; "
        + "done; rm -f \"$w\" \"$c\"";

    private readonly SemaphoreSlim _gate = new(1, 1);

    // The DNS of Gitberth's network as last read (an engine without Docker's own DNS), and when: kept a few minutes.
    private (string Dns, DateTime At)? _networkDns;

    /// <summary>How long the network's DNS address is kept between reads.</summary>
    internal static readonly TimeSpan NetworkDnsKept = TimeSpan.FromMinutes(5);

    // The configuration the edge runs now, and the container it was written to.
    private (string Id, string Config)? _written;

    // The last configuration nginx refused, in that container, and what nginx said: asked again, it isn't pushed again.
    private (string Id, string Config, string Error)? _refused;

    // What nginx said of configurations checked on their own (CheckAsync), by their text: they're checked once.
    private readonly Dictionary<string, string?> _checked = new(StringComparer.Ordinal);

    /// <summary>Where cloudflared reaches the edge: its port on 127.0.0.1 from the host's network, its name on Gitberth's.</summary>
    public static string? ServiceFor(TunnelInfo tunnel, int? port) =>
        tunnel.HostNetwork ? port is int p ? $"http://127.0.0.1:{p.ToString(CultureInfo.InvariantCulture)}" : null
        : tunnel.OnAppNetwork ? $"http://{Container}:80" : null;

    private sealed record Found(string Id, bool Running, bool HasSites);

    /// <summary>
    /// Where the edge looks the apps' names up (<see cref="Detection.NginxRouting.EdgeConfig"/>'s DNS): Docker's own DNS
    /// (127.0.0.11) on an engine that has it; on one without it (Podman), the DNS of Gitberth's network, which answers at
    /// the network's gateway (aardvark-dns), as every container's own resolv.conf there says. Docker's address when the
    /// network can't be read, so the edge's configuration still takes.
    /// </summary>
    public async Task<string> DnsAsync(CancellationToken ct = default)
    {
        if ((await home.ReadCanAsync(ct)).HasFlag(Engines.EngineCan.EmbeddedDns)) return Detection.NginxRouting.DockerDns;
        if (_networkDns is { } kept && DateTime.UtcNow - kept.At < NetworkDnsKept) return kept.Dns;
        var r = await _docker.NetworkInspectAsync(options.Network, "{{range .IPAM.Config}}{{.Gateway}} {{end}}", ct);
        if (!r.Ok || GatewayOf(r.StdOut) is not { } gateway)
        {
            logger.LogWarning("The gateway of the {Network} network couldn't be read, so Gitberth's edge may not find the apps by name: {Why}",
                options.Network, r.Ok ? "it has none" : Words(r));
            return Detection.NginxRouting.DockerDns;
        }
        _networkDns = (gateway, DateTime.UtcNow);
        return gateway;
    }

    /// <summary>The network's gateway from docker network inspect's list of them: its IPv4 one first; null when it has none.</summary>
    internal static string? GatewayOf(string output)
    {
        var gateways = output.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(g => System.Net.IPAddress.TryParse(g, out _)).ToList();
        return gateways.FirstOrDefault(g => !g.Contains(':')) ?? gateways.FirstOrDefault();
    }

    /// <summary>The edge as it is: whether it exists, and its port on 127.0.0.1. Looking changes nothing.</summary>
    public async Task<(bool Exists, int? Port)> FindAsync(CancellationToken ct = default)
    {
        if (await InspectAsync(ct) is null) return (false, null);
        return (true, await PortAsync(ct));
    }

    /// <summary>
    /// Makes the edge run this configuration: made when it's missing (its image pulled first, once), started when it's
    /// stopped, and the configuration written when it isn't the one it runs. Returns its port on 127.0.0.1, or why it can't.
    /// </summary>
    /// <param name="sites">
    /// Sites are on: an edge made before sites were (without <see cref="SitesVolume"/>) is made again, on its port, with it.
    /// </param>
    public async Task<(int? Port, string? Error)> ApplyAsync(string config, CancellationToken ct = default, bool sites = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var found = await InspectAsync(ct);
            if (found is { HasSites: false } && sites)
            {
                // Made before sites were: made again with their volume, on the port it had (the tunnel's routes go there).
                logger.LogInformation("Making {Container} again with the sites' volume", Container);
                var removed = await _docker.RemoveAsync(Container, ct);
                if (!removed.Ok) return (null, $"{Container} couldn't be made again for the sites ({Words(removed)}).");
                _written = null;
                _refused = null;
                found = null;
            }
            if (found is null)
            {
                if (await CreateAsync(ct) is { } failed) return (null, failed);
                found = await InspectAsync(ct);
                if (found is null) return (null, $"{Container} wasn't there after it was made.");
                Made?.Invoke();
            }
            else if (!found.Running)
            {
                var start = await _docker.StartAsync(Container, ct);
                if (!start.Ok) return (null, $"{Container} didn't start ({Words(start)}).");
            }
            var port = await PortAsync(ct);
            if (port is int p && await settings.GetAsync(SettingKeys.EdgePort, ct) != p.ToString(CultureInfo.InvariantCulture))
                await settings.SetAsync(SettingKeys.EdgePort, p.ToString(CultureInfo.InvariantCulture), ct);
            if (_written is { } w && w.Id == found.Id && w.Config == config) return (port, null);
            // nginx refused this very configuration already: it keeps the one it had, as it did then.
            if (_refused is { } r && r.Id == found.Id && r.Config == config) return (port, r.Error);
            var pushed = await _docker.ExecAsync(Container, ["sh", "-c", Push], PushInput(config), ct: ct, maxCapture: 64 * 1024);
            if (!pushed.Ok)
            {
                var error = pushed.ExitCode == 3 ? $"{Refused} ({Words(pushed)}), so the edge keeps the one it had."
                    : $"the configuration couldn't be written to {Container} ({Words(pushed)}).";
                // Only nginx's refusal is remembered: a write that failed may work next time. After a refusal the edge
                // still runs what it had (the push put it back); after a failed write, that isn't known.
                if (pushed.ExitCode == 3) _refused = (found.Id, config, error);
                if (pushed.ExitCode != 3 || _written is { } kept && kept.Id != found.Id) _written = null;
                return (port, error);
            }
            // What nginx refused stays refused in this container (_refused), whatever runs now.
            _written = (found.Id, config);
            return (port, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// What nginx makes of each of these configurations on its own, in place of the edge's (nginx -t in the edge's
    /// container, which keeps running what it runs): null for one it takes, nginx's words for one it refuses. Each text is
    /// checked once. Null when the check can't run (the edge isn't there, say).
    /// </summary>
    public async Task<IReadOnlyList<string?>?> CheckAsync(IReadOnlyList<string> configs, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var verdicts = new string?[configs.Count];
            var todo = new List<int>();
            for (var n = 0; n < configs.Count; n++)
            {
                if (_checked.TryGetValue(configs[n], out var known)) verdicts[n] = known;
                else todo.Add(n);
            }
            if (todo.Count == 0) return verdicts;
            var input = string.Concat(todo.Select(n => Convert.ToBase64String(Encoding.UTF8.GetBytes(configs[n])) + "\n"));
            var r = await _docker.ExecAsync(Container, ["sh", "-c", Check], input, ct: ct, maxCapture: 1024 * 1024);
            if (!r.Ok) return null;
            var said = ParseCheck(r.StdOut);
            if (_checked.Count > 512) _checked.Clear();
            for (var k = 0; k < todo.Count; k++)
            {
                // A line that's missing or unreadable: the check didn't finish.
                if (!said.TryGetValue(k + 1, out var verdict)) return null;
                verdicts[todo[k]] = verdict;
                _checked[configs[todo[k]]] = verdict;
            }
            return verdicts;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// <see cref="Check"/>'s output, by the configuration's number: null when nginx took it, its first words when it
    /// refused it. A number not there wasn't checked.
    /// </summary>
    internal static Dictionary<int, string?> ParseCheck(string output)
    {
        var said = new Dictionary<int, string?>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 3);
            if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) continue;
            if (parts[1] == "ok") said[n] = null;
            else if (parts[1] == "refused")
            {
                string words;
                try
                {
                    words = parts.Length == 3 ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])) : "";
                }
                catch (FormatException)
                {
                    continue;
                }
                said[n] = NginxWords(words);
            }
        }
        return said;
    }

    /// <summary>
    /// nginx's line as a sentence for people: without its time, level and process ("2026/11/30 15:29:34 [emerg] 46#46: "),
    /// and without the file and line it names ("in /tmp/…:5"), which are Gitberth's.
    /// </summary>
    internal static string NginxWords(string line)
    {
        var words = NginxPrefix().Replace(line.Trim(), "");
        words = NginxPlace().Replace(words, "");
        if (words.Length == 0) words = "nginx -t failed";
        if (words.Length > 300) words = words[..300] + "…";
        return words.EndsWith('.') ? words : words + ".";
    }

    [GeneratedRegex(@"^(?:nginx: )?(?:\d{4}/\d\d/\d\d \d\d:\d\d:\d\d )?(?:\[\w+\] )?(?:\d+#\d+: )?")]
    private static partial Regex NginxPrefix();

    [GeneratedRegex(@" in /[^ ]*:\d+$")]
    private static partial Regex NginxPlace();

    /// <summary>Runs a command in the edge's container with this input: what it wrote, or null when it couldn't run.</summary>
    public async Task<string?> ExecAsync(IReadOnlyList<string> command, string input, CancellationToken ct = default)
    {
        var r = await _docker.ExecAsync(Container, [.. command], input, ct: ct, maxCapture: 256 * 1024);
        return r.Ok ? r.StdOut : null;
    }

    /// <summary>Takes the edge away: nothing needs it any more. Nothing happens when there's none.</summary>
    public async Task RemoveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await InspectAsync(ct) is null) return;
            var removed = await _docker.RemoveAsync(Container, ct);
            if (removed.Ok) logger.LogInformation("Removed {Container}: no domain needs Gitberth's edge any more", Container);
            else logger.LogWarning("Removing {Container} failed: {Why}", Container, Words(removed));
            _written = null;
            _refused = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Made on the port it had before (the tunnel's routes go there), or on one Docker picks when that one is taken.
    private async Task<string?> CreateAsync(CancellationToken ct)
    {
        if (!await _docker.ImageExistsAsync(Image, ct))
        {
            var pull = await _docker.PullAsync(Image, null, new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
            if (!pull.Ok) return $"its image {Image} couldn't be pulled ({Words(pull)}).";
        }
        var logs = await _docker.GetLogOptionsAsync(ct);
        var saved = int.TryParse(await settings.GetAsync(SettingKeys.EdgePort, ct), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : (int?)null;
        var run = await _docker.RunContainerAsync(RunArgs(options.Network, saved, logs), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!run.Ok && saved is not null)
        {
            // Its old port is someone else's now: Docker picks another, and the next sync points the tunnel there.
            await _docker.RemoveAsync(Container, ct);
            run = await _docker.RunContainerAsync(RunArgs(options.Network, null, logs), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        }
        if (run.Ok)
        {
            logger.LogInformation("Made {Container}, Gitberth's edge for vercel.json's routing and www redirects", Container);
            return null;
        }
        await _docker.RemoveAsync(Container, ct);
        return $"{Container} couldn't be made ({Words(run)}).";
    }

    /// <summary>
    /// Its docker run: on Gitberth's network, published on 127.0.0.1 only, back after a reboot, with the sites' files in
    /// their own volume.
    /// </summary>
    internal static List<string> RunArgs(string network, int? port, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", Container, "--label", $"{HostScanHelper.Label}={HelperKind}",
            "--restart", "unless-stopped", "--network", network,
            "-p", port is int p ? $"127.0.0.1:{p.ToString(CultureInfo.InvariantCulture)}:80" : "127.0.0.1::80",
            "-v", $"{SitesVolume}:{Detection.NginxRouting.SitesRoot}",
        ];
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange([Image, "sh", "-c", Boot]);
        return args;
    }

    private async Task<Found?> InspectAsync(CancellationToken ct)
    {
        var r = await _docker.ContainerInspectAsync([Container], InspectFormat, ct: ct);
        return r.Ok ? ParseFound(r.StdOut) : null;
    }

    // Its ID, whether it runs, and where its mounts are (the sites' volume among them, or not).
    internal const string InspectFormat = "{{.Id}} {{.State.Running}} {{range .Mounts}}{{.Destination}};{{end}}";

    private static Found? ParseFound(string output)
    {
        var parts = output.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var mounts = parts.Length == 3 ? parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries) : [];
        return new Found(parts[0], parts[1] == "true", mounts.Contains(Detection.NginxRouting.SitesRoot));
    }

    /// <summary>Whether the edge's container is there and running.</summary>
    public async Task<bool> RunningAsync(CancellationToken ct = default) => await InspectAsync(ct) is { Running: true };

    /// <summary>Whether the edge is there and running with the sites' volume, so the sites' files can be written into it.</summary>
    public async Task<bool> ServesSitesAsync(CancellationToken ct = default) => await InspectAsync(ct) is { Running: true, HasSites: true };

    /// <summary>Raised when the edge is made (again): the sites' files are checked, since its volume may be new.</summary>
    public event Action? Made;

    // `docker port gitberth-edge 80/tcp`: "127.0.0.1:49153".
    private async Task<int?> PortAsync(CancellationToken ct)
    {
        var r = await _docker.PortAsync(Container, "80/tcp", ct);
        return r.Ok ? ParsePort(r.StdOut) : null;
    }

    internal static int? ParsePort(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = line.LastIndexOf(':');
            if (at > 0 && int.TryParse(line[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536) return port;
        }
        return null;
    }

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode}";
}
