using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Health;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Domains;

/// <summary>
/// The rewrites to other sites of the static sites Gitberth builds, whose domains (and LAN port) reach the site's own nginx
/// straight. Its nginx looks nothing up: each other site has an upstream in its upstreams file
/// (<see cref="NginxRouting.ProxiesFile"/>), at the addresses its deploy found and checked are public, and on this host
/// Gitberth writes the ones it finds now into its container (<see cref="RewriteTargets"/>): as the container starts, at
/// Gitberth's start, and every <see cref="RewriteTargets.Kept"/> when they changed; nginx reloads, which drops no request.
/// So a public name that leads to a private address reaches nothing there either (the security review of 2026-12-17).
/// This host's alone, as the edge and the domains are: nothing that runs by itself reaches another engine, so a static
/// site on a server keeps its deploy's. The containers are found by their image's label (<see cref="ImageLabels.Proxies"/>),
/// and only a container of an app Gitberth serves with nginx is ever touched (its own, or a deploy's or a settings
/// change's copy of it): an image's label alone, which a repo's own Dockerfile or any image could carry, never has Gitberth
/// run a command in a container. A static site whose nginx proxies rewrites without it (built before) looks the other
/// sites up itself: it's on the attention board until it's built again.
/// </summary>
/// <param name="home">This host's engine.</param>
public sealed partial class StaticProxies(Engines.HomeEngine home, ContainerEventWatcher events, RewriteTargets targets, AttentionBoard board,
    IDbContextFactory<GitberthDb> dbFactory, ILogger<StaticProxies> logger) : BackgroundService
{
    /// <summary>The attention board's source for the sites built before (<see cref="AttentionItem.Source"/>).</summary>
    public const string Source = "static-rewrites";

    // A new upstreams file from stdin: checked with nginx -t (one nginx refuses is put back, and its words told), then
    // reloaded. A container that has only just started may not run nginx yet: the reload is tried for ten seconds.
    internal const string Push =
        "f=" + NginxRouting.ProxiesFile + "; t=/tmp/gitberth-proxies; cat > \"$t.next\" || exit 1; cp \"$f\" \"$t.prev\" 2>/dev/null; "
        + "cp \"$t.next\" \"$f\" || exit 1; "
        + "if ! out=$(nginx -t 2>&1); then cp \"$t.prev\" \"$f\" 2>/dev/null; echo \"$out\" | grep -v -e 'syntax is ok' -e 'test failed' >&2; exit 3; fi; "
        + "n=0; until nginx -s reload 2>/dev/null; do n=$((n+1)); [ $n -ge 20 ] && { nginx -s reload; exit 4; }; sleep 0.5; done";

    /// <summary>The nginx config of a static site Gitberth built (NginxRouting.StaticConfig), where its routing is.</summary>
    internal const string SiteConfig = "/etc/nginx/conf.d/default.conf";

    /// <summary>The kinds of app Gitberth serves with nginx, routing and all (ProjectAnalyzer's WithRouting).</summary>
    internal static readonly IReadOnlySet<string> NginxKinds = new HashSet<string>(StringComparer.Ordinal)
        { nameof(ProjectKind.Static), nameof(ProjectKind.NodeSpa), nameof(ProjectKind.DotNetWasm) };

    internal TimeSpan Every { get; init; } = RewriteTargets.Kept;

    /// <summary>How long writing one container's upstreams may take.</summary>
    internal TimeSpan ExecTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // What each container was last given, by its ID: written again only when it changes.
    private readonly ConcurrentDictionary<string, string> _given = new(StringComparer.Ordinal);
    // Whether each container's nginx looks its rewrites' other sites up itself, by its ID: its image doesn't change.
    private readonly ConcurrentDictionary<string, bool> _looksUp = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _passing = new(1, 1);
    private CancellationToken _stopping;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var auditActor = Gitberth.Audit.AuditScope.Begin(Gitberth.Audit.AuditActor.System(Gitberth.Audit.AuditVia.Sync));
        _stopping = stoppingToken;
        events.Started += OnStarted;
        try
        {
            using var timer = new PeriodicTimer(Every);
            do
            {
                try
                {
                    await PassAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Writing the static sites' rewrites' addresses failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            events.Started -= OnStarted;
        }
    }

    // A container on this host started: off the event loop, which goes on to the next event at once.
    private void OnStarted(string container) => _ = Task.Run(async () =>
    {
        try
        {
            await StartedAsync(container, _stopping);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing the addresses of {Container}'s rewrites into its nginx failed", container);
        }
    }, CancellationToken.None);

    /// <summary>A container on this host that started: given its upstreams at once when it's a static site's and its image has them.</summary>
    internal async Task StartedAsync(string container, CancellationToken ct)
    {
        if (SiteOf(container, await NginxSitesAsync(ct)) is null) return;
        var r = await home.Cli.ContainerInspectAsync([container], "{{.Id}}\t{{index .Config.Labels \"" + ImageLabels.Proxies + "\"}}", ct: ct);
        if (!r.Ok || r.StdOut.Trim().Split('\t') is not [var id, var label] || NginxRouting.ProxiesOfLabel(label) is not { Count: > 0 } proxies) return;
        await GiveAsync(id.Length > 0 ? id : container, container, proxies, again: true, ct);
    }

    /// <summary>
    /// Every running container on this host: a static site's whose image has upstreams given the addresses now (written
    /// when they changed), and the static sites whose nginx looks the other sites up itself on the attention board.
    /// </summary>
    internal async Task PassAsync(CancellationToken ct)
    {
        await _passing.WaitAsync(ct);
        try
        {
            var sites = await NginxSitesAsync(ct);
            var older = new List<AttentionItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var (containers, error) = await home.Cli.ListContainersAsync(managedOnly: true, ct);
            if (error is not null)
            {
                // Looked at again at the next pass; the board keeps what it had.
                logger.LogDebug("The containers couldn't be listed for their rewrites: {Why}", error);
                return;
            }
            foreach (var c in containers.Where(c => c.State == "running"))
            {
                var target = c.Id.Length > 0 ? c.Id : c.Name;
                seen.Add(target);
                // Only a static site's container: whatever another's image says, nothing is run in it.
                if (SiteOf(c.Name, sites) is not { } site) continue;
                if (await ProxiesOfAsync(c, site, ct) is { Count: > 0 } proxies)
                    await GiveAsync(target, c.Name, proxies, again: false, ct);
                else if (c.Name == site.ContainerName && await LooksUpAsync(target, ct))
                    older.Add(Older(site));
            }
            // A container that's gone is forgotten (a deploy's next one is another).
            foreach (var key in _given.Keys.Where(k => !seen.Contains(k)).ToList()) _given.TryRemove(key, out _);
            foreach (var key in _looksUp.Keys.Where(k => !seen.Contains(k)).ToList()) _looksUp.TryRemove(key, out _);
            board.Replace(Source, older.DistinctBy(i => i.Key));
        }
        finally
        {
            _passing.Release();
        }
    }

    // The other sites a container's nginx has upstreams for: its image's label, which a container carries itself on Docker
    // and Podman; on an engine whose containers carry only the labels they were given, its app's image's.
    private async Task<IReadOnlyList<ProxyTarget>> ProxiesOfAsync(ContainerSummary c, AppDefinition site, CancellationToken ct)
    {
        if (NginxRouting.ProxiesOfLabel(c.Labels.GetValueOrDefault(ImageLabels.Proxies)) is { Count: > 0 } carried) return carried;
        if (site.CurrentImage is not { } image) return [];
        return NginxRouting.ProxiesOfLabel(await home.Cli.ImageLabelAsync(image, ImageLabels.Proxies, ct));
    }

    // Writes the upstreams at the other sites' checked addresses into the container, unless it has them already (again: it
    // just started, so whatever it was given before is gone).
    private async Task GiveAsync(string target, string name, IReadOnlyList<ProxyTarget> proxies, bool again, CancellationToken ct)
    {
        var key = target;
        var addresses = await targets.AddressesAsync(proxies.Select(t => t.Host), ct);
        var config = NginxRouting.ProxiesConfig(proxies, addresses);
        if (!again && _given.TryGetValue(key, out var had) && had == config) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ExecTimeout);
        ProcessResult r;
        try
        {
            r = await home.Cli.ExecAsync(target, ["sh", "-c", Push], config, ct: timeout.Token, maxCapture: 16 * 1024);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            r = new ProcessResult(-1, "", $"it took longer than {ExecTimeout.TotalSeconds:0} s");
        }
        if (r.Ok)
        {
            _given[key] = config;
            logger.LogInformation("{Container}'s rewrites to {Hosts} go to the addresses Gitberth checked", name,
                string.Join(", ", proxies.Select(t => t.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
        }
        else
        {
            // Tried again at the next pass; until then, its rewrites go to the addresses it had (its deploy's, or the last written).
            _given.TryRemove(key, out _);
            logger.LogWarning("The addresses of {Container}'s rewrites couldn't be written into its nginx, so it keeps the ones it had: {Why}", name, Words(r));
        }
    }

    // Whether a static site's container proxies rewrites with its nginx looking the other site up itself (a resolver in it):
    // built before Gitberth checked them. Read once per container; one that can't be read is taken as not.
    private async Task<bool> LooksUpAsync(string target, CancellationToken ct)
    {
        if (_looksUp.TryGetValue(target, out var known)) return known;
        var config = await home.Cli.ReadContainerFileAsync(target, SiteConfig, ct);
        if (config is null) return false;
        var looksUp = LooksUp(config);
        _looksUp[target] = looksUp;
        return looksUp;
    }

    /// <summary>Whether a static site's nginx config proxies rewrites to other sites and looks them up itself.</summary>
    internal static bool LooksUp(string config) =>
        config.Contains(NginxRouting.Marker, StringComparison.Ordinal)
        && config.Contains("location = /.gitberth-proxy", StringComparison.Ordinal)
        && config.Split('\n').Any(l => l.TrimStart().StartsWith("resolver ", StringComparison.Ordinal));

    /// <summary>
    /// The static site a container is: its app's own container, or a copy of it a deploy (_next, _prev) or a settings change
    /// (_new_…, _old_…) made, by the names Gitberth gave them; null for any other.
    /// </summary>
    internal static AppDefinition? SiteOf(string container, IReadOnlyDictionary<string, AppDefinition> sites) =>
        sites.GetValueOrDefault(Copies().Replace(container, ""));

    // A copy's name ending: a deploy's (DeployPipeline.BridgeSuffix, PreviousSuffix) or a settings change's (PortChanger).
    [GeneratedRegex("(?:_(?:new|old)_[0-9a-f]{12}|_(?:next|prev))$")]
    private static partial Regex Copies();

    /// <summary>The static sites' apps, by their container's name: the ones Gitberth serves with nginx, or with a Dockerfile in their settings that has its routing.</summary>
    private async Task<IReadOnlyDictionary<string, AppDefinition>> NginxSitesAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var apps = await db.Apps.AsNoTracking().ToListAsync(ct);
        return apps.Where(a => !a.IsCompose && (a.DetectedKind is { } kind && NginxKinds.Contains(kind)
                || a.DockerfileMode == DockerfileMode.Custom && a.CustomDockerfile?.Contains(NginxRouting.Marker, StringComparison.Ordinal) == true))
            .GroupBy(a => a.ContainerName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    /// <summary>The attention board's item for a static site whose nginx looks its rewrites' other sites up itself.</summary>
    internal static AttentionItem Older(AppDefinition app)
    {
        var own = app.DockerfileMode == DockerfileMode.Custom;
        var exposed = "so its nginx looks the sites its rewrites proxy to up itself, and a public name that leads to an address on your network would be reached.";
        return new AttentionItem($"{Source}:{app.Slug}", Source, AttentionLevel.Warn,
            own ? $"{app.Name}'s Dockerfile has Gitberth's older rewrites" : $"{app.Name} needs a rebuild for its rewrites",
            own
                ? $"Its Dockerfile in Settings has the nginx config Gitberth wrote before it checked other sites' addresses, {exposed} Take the routing part from the Dockerfile Gitberth writes now, then redeploy it."
                : $"It was built before Gitberth checked other sites' addresses, {exposed} Redeploy it to build it again.",
            Href: $"apps/{app.Slug}", Actions: [new AttentionAction($"Open {app.Name}", $"apps/{app.Slug}")])
        {
            Problem = $"{app.Name}'s nginx looks the sites its rewrites proxy to up itself (built before Gitberth checked their addresses): redeploy it.",
        };
    }

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode}";
}
