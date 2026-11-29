using System.Globalization;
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
public sealed class EdgeService(DockerCli docker, SettingsService settings, GitberthOptions options, ILogger<EdgeService> logger)
{
    public const string Container = "gitberth-edge";

    /// <summary>The image the static sites Gitberth builds are served with, so it's usually on the host already.</summary>
    public const string Image = "nginx:stable-alpine";

    /// <summary>Its gitberth.helper label: Gitberth's lists, counts and logs leave it out.</summary>
    public const string HelperKind = "edge";

    private const string ConfigFile = "/etc/nginx/conf.d/gitberth-edge.conf";

    /// <summary>How a configuration nginx refused is said: the edge runs the one it had, and trying again won't change that.</summary>
    public const string Refused = "nginx refused the new configuration";

    // What it runs: the image's own default site goes, and until Gitberth writes its configuration, a 404 for every host.
    // A restart keeps the last configuration Gitberth wrote.
    internal const string Boot =
        "rm -f /etc/nginx/conf.d/default.conf; "
        + "[ -f " + ConfigFile + " ] || printf 'server {\\n    listen 80 default_server;\\n    return 404;\\n}\\n' > " + ConfigFile + "; "
        + "exec nginx -g 'daemon off;'";

    // A new configuration from stdin: checked with nginx -t, then reloaded; one nginx refuses is put back, and its words told.
    internal const string Push =
        "f=" + ConfigFile + "; cat > /tmp/gitberth-edge.next || exit 1; cp \"$f\" /tmp/gitberth-edge.prev 2>/dev/null; "
        + "cp /tmp/gitberth-edge.next \"$f\" || exit 1; "
        + "if ! out=$(nginx -t 2>&1); then cp /tmp/gitberth-edge.prev \"$f\" 2>/dev/null; echo \"$out\" | grep -v -e 'syntax is ok' -e 'test failed' >&2; exit 3; fi; "
        + "nginx -s reload";

    private readonly SemaphoreSlim _gate = new(1, 1);

    // The configuration the edge runs now, and the container it was written to.
    private (string Id, string Config)? _written;

    /// <summary>Where cloudflared reaches the edge: its port on 127.0.0.1 from the host's network, its name on Gitberth's.</summary>
    public static string? ServiceFor(TunnelInfo tunnel, int? port) =>
        tunnel.HostNetwork ? port is int p ? $"http://127.0.0.1:{p.ToString(CultureInfo.InvariantCulture)}" : null
        : tunnel.OnAppNetwork ? $"http://{Container}:80" : null;

    private sealed record Found(string Id, bool Running);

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
    public async Task<(int? Port, string? Error)> ApplyAsync(string config, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var found = await InspectAsync(ct);
            if (found is null)
            {
                if (await CreateAsync(ct) is { } failed) return (null, failed);
                found = await InspectAsync(ct);
                if (found is null) return (null, $"{Container} wasn't there after it was made.");
            }
            else if (!found.Running)
            {
                var start = await docker.StartAsync(Container, ct);
                if (!start.Ok) return (null, $"{Container} didn't start ({Words(start)}).");
            }
            var port = await PortAsync(ct);
            if (port is int p && await settings.GetAsync(SettingKeys.EdgePort, ct) != p.ToString(CultureInfo.InvariantCulture))
                await settings.SetAsync(SettingKeys.EdgePort, p.ToString(CultureInfo.InvariantCulture), ct);
            if (_written is { } w && w.Id == found.Id && w.Config == config) return (port, null);
            var pushed = await docker.ExecAsync(Container, ["sh", "-c", Push], config, ct: ct, maxCapture: 64 * 1024);
            if (!pushed.Ok)
            {
                _written = null;
                return (port, pushed.ExitCode == 3 ? $"{Refused} ({Words(pushed)}), so the edge keeps the one it had."
                    : $"the configuration couldn't be written to {Container} ({Words(pushed)}).");
            }
            _written = (found.Id, config);
            return (port, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes the edge away: nothing needs it any more. Nothing happens when there's none.</summary>
    public async Task RemoveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await InspectAsync(ct) is null) return;
            var removed = await docker.RemoveAsync(Container, ct);
            if (removed.Ok) logger.LogInformation("Removed {Container}: no domain needs Gitberth's edge any more", Container);
            else logger.LogWarning("Removing {Container} failed: {Why}", Container, Words(removed));
            _written = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Made on the port it had before (the tunnel's routes go there), or on one Docker picks when that one is taken.
    private async Task<string?> CreateAsync(CancellationToken ct)
    {
        if (!await docker.ImageExistsAsync(Image, ct))
        {
            var pull = await docker.RunAsync(["pull", Image], new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
            if (!pull.Ok) return $"its image {Image} couldn't be pulled ({Words(pull)}).";
        }
        var logs = await docker.GetLogOptionsAsync(ct);
        var saved = int.TryParse(await settings.GetAsync(SettingKeys.EdgePort, ct), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : (int?)null;
        var run = await docker.RunAsync(RunArgs(options.Network, saved, logs), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!run.Ok && saved is not null)
        {
            // Its old port is someone else's now: Docker picks another, and the next sync points the tunnel there.
            await docker.RemoveAsync(Container, ct);
            run = await docker.RunAsync(RunArgs(options.Network, null, logs), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        }
        if (run.Ok)
        {
            logger.LogInformation("Made {Container}, Gitberth's edge for vercel.json's routing and www redirects", Container);
            return null;
        }
        await docker.RemoveAsync(Container, ct);
        return $"{Container} couldn't be made ({Words(run)}).";
    }

    /// <summary>Its docker run: on Gitberth's network, published on 127.0.0.1 only, back after a reboot.</summary>
    internal static List<string> RunArgs(string network, int? port, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", Container, "--label", $"{HostScanHelper.Label}={HelperKind}",
            "--restart", "unless-stopped", "--network", network,
            "-p", port is int p ? $"127.0.0.1:{p.ToString(CultureInfo.InvariantCulture)}:80" : "127.0.0.1::80",
        ];
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange([Image, "sh", "-c", Boot]);
        return args;
    }

    private async Task<Found?> InspectAsync(CancellationToken ct)
    {
        var r = await docker.RunAsync(["container", "inspect", "--format", "{{.Id}} {{.State.Running}}", Container], null, ct);
        if (!r.Ok) return null;
        var parts = r.StdOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? new Found(parts[0], parts[1] == "true") : null;
    }

    // `docker port gitberth-edge 80/tcp`: "127.0.0.1:49153".
    private async Task<int?> PortAsync(CancellationToken ct)
    {
        var r = await docker.RunAsync(["port", Container, "80/tcp"], null, ct);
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
