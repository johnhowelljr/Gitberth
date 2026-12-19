using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Gitberth.Domains;

/// <summary>
/// The other sites the edge's rewrites proxy to, looked up by Gitberth and checked: only public IPv4 addresses are kept,
/// and the edge connects to those alone (<see cref="Detection.ProxyTarget"/>), so a rewrite to a public name that leads to
/// a private address (a machine on the LAN, a container, the host) reaches nothing (the security review of 2026-12-17).
/// Each is looked up again every <see cref="Kept"/> (<see cref="RewriteRecheck"/>): a name switched to a private address
/// later stops being proxied then. A look-up that fails keeps what the last one found.
/// </summary>
public sealed class RewriteTargets(ILogger<RewriteTargets> logger)
{
    /// <summary>How long a look-up is kept, and how often every host is looked up again.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(5);

    /// <summary>How long a host no rewrite has asked for is still looked up again.</summary>
    internal static readonly TimeSpan Forgotten = TimeSpan.FromDays(1);

    /// <summary>The look-up (the system's resolver); a stand-in in tests.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } = (host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private readonly ConcurrentDictionary<string, (IReadOnlyList<IPAddress> Addresses, DateTimeOffset At, DateTimeOffset Used)> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The checked public addresses of each host (none: it isn't proxied): looked up now, or within <see cref="Kept"/>.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>> AddressesAsync(IEnumerable<string> hosts, CancellationToken ct)
    {
        var now = Time.GetUtcNow();
        var found = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            found[host] = _known.TryGetValue(host, out var known) && now - known.At < Kept ? known.Addresses : await LookUpAsync(host, ct);
            if (_known.TryGetValue(host, out var kept)) _known[host] = kept with { Used = now };
        }
        return found;
    }

    /// <summary>
    /// Every host a rewrite asked for within <see cref="Forgotten"/> looked up again (the others forgotten): whether any's
    /// checked addresses changed, so the edge's configuration is written again.
    /// </summary>
    public async Task<bool> RecheckAsync(CancellationToken ct)
    {
        var changed = false;
        var now = Time.GetUtcNow();
        foreach (var (host, known) in _known.ToArray())
        {
            if (now - known.Used > Forgotten)
            {
                _known.TryRemove(host, out _);
                continue;
            }
            if (!(await LookUpAsync(host, ct)).SequenceEqual(known.Addresses)) changed = true;
        }
        return changed;
    }

    private async Task<IReadOnlyList<IPAddress>> LookUpAsync(string host, CancellationToken ct)
    {
        var now = Time.GetUtcNow();
        (IReadOnlyList<IPAddress> Addresses, DateTimeOffset At, DateTimeOffset Used) before = _known.TryGetValue(host, out var known) ? known : ([], now, now);
        IReadOnlyList<IPAddress> kept;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var all = await Lookup(host, timeout.Token);
            kept = all.Where(Public).Distinct().OrderBy(a => a.ToString(), StringComparer.Ordinal).ToList();
            if (kept.Count == 0 && (before.Addresses.Count > 0 || known.At == default))
                logger.LogWarning("Rewrites to {Host} aren't proxied: it leads to no public address ({Addresses})", host,
                    all.Length == 0 ? "none" : string.Join(", ", all.Select(a => a.ToString())));
        }
        catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Its DNS didn't answer: what the last look-up found stays (a name that never resolved stays unproxied).
            logger.LogInformation("{Host} couldn't be looked up for a rewrite: {Why}", host, ex.Message);
            kept = before.Addresses;
        }
        _known[host] = (kept, now, before.Used);
        return kept;
    }

    /// <summary>
    /// Whether an address is one the edge may proxy to: IPv4, and none of the private, shared, loopback, link-local,
    /// documentation, benchmark, multicast or reserved blocks.
    /// </summary>
    public static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return !(b[0] is 0 or 10 or 127 || b[0] >= 224
            || b[0] == 100 && b[1] is >= 64 and <= 127
            || b[0] == 169 && b[1] == 254
            || b[0] == 172 && b[1] is >= 16 and <= 31
            || b[0] == 192 && b[1] == 168
            || b[0] == 192 && b[1] == 0 && b[2] is 0 or 2
            || b[0] == 192 && b[1] == 88 && b[2] == 99
            || b[0] == 198 && b[1] is 18 or 19
            || b[0] == 198 && b[1] == 51 && b[2] == 100
            || b[0] == 203 && b[1] == 0 && b[2] == 113);
    }
}

/// <summary>
/// Every <see cref="RewriteTargets.Kept"/>, the rewrites' other sites looked up again; when one's public addresses
/// changed, the domains are synced (the edge's configuration with them written again).
/// </summary>
public sealed class RewriteRecheck(RewriteTargets targets, DomainService domains, ILogger<RewriteRecheck> logger) : BackgroundService
{
    internal TimeSpan Interval { get; init; } = RewriteTargets.Kept;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var auditActor = Gitberth.Audit.AuditScope.Begin(Gitberth.Audit.AuditActor.System(Gitberth.Audit.AuditVia.Sync));
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                try
                {
                    if (await targets.RecheckAsync(stoppingToken)) await domains.SyncAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Looking the rewrites' other sites up again failed");
                }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
