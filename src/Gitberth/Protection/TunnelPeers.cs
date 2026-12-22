namespace Gitberth.Protection;

/// <summary>
/// The addresses cloudflared reaches Gitberth's edge from. Only a request from one of them carries a visitor's address
/// Gitberth believes (Cloudflare's CF-Connecting-IP); any other sender (an app's container on Gitberth's network, say) is
/// counted by its own address, whatever it claims (the security review of 2026-12-21). Read from the engine, kept a
/// minute, and read again, at most every 15 seconds, when a request comes from an address it doesn't know (cloudflared
/// made again has a new one).
/// </summary>
/// <param name="read">Reads the addresses now (<see cref="Domains.DomainService.TunnelPeersAsync"/>).</param>
public sealed class TunnelPeers(Func<CancellationToken, Task<IReadOnlySet<string>>> read, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlySet<string> Peers, DateTimeOffset At)? _known;

    /// <summary>How long what was read is kept.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    /// <summary>How soon an address it doesn't know has it read again.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(15);

    /// <summary>Whether a request from <paramref name="peer"/> came through cloudflared.</summary>
    public async Task<bool> TrustsAsync(string peer, CancellationToken ct = default)
    {
        var key = Exact(peer);
        if (Known(key) is { } answer) return answer;
        await _gate.WaitAsync(ct);
        try
        {
            if (Known(key) is { } again) return again;
            IReadOnlySet<string> peers;
            try
            {
                peers = (await read(ct)).Select(Exact).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The engine can't be asked now: what was known stays.
                peers = _known?.Peers ?? new HashSet<string>();
            }
            _known = (peers, _time.GetUtcNow());
            return peers.Contains(key);
        }
        finally
        {
            _gate.Release();
        }
    }

    // An address exactly, as one form (an IPv4 address written as IPv6 as itself): never by its /64, which every container
    // on an IPv6 network shares with cloudflared.
    private static string Exact(string address) =>
        System.Net.IPAddress.TryParse(address.Trim().Trim('[', ']'), out var ip) ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : address.Trim();

    // What's known of the address without asking the engine: a peer it found, while that's under a minute old; any other,
    // while it's under 15 seconds old, so a sender that isn't cloudflared can't have the engine asked on every request.
    private bool? Known(string key)
    {
        if (_known is not { } known) return null;
        var age = _time.GetUtcNow() - known.At;
        if (known.Peers.Contains(key)) return age < Kept ? true : null;
        return age < Again ? false : null;
    }
}
