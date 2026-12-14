using System.Globalization;

namespace Gitberth.Agent;

/// <summary>
/// On a server a container's card gets its address from DHCP once the container has started (Proxmox runs the client from
/// the host), so for a moment after the agent starts there's no network: an app that reaches its database as it starts
/// (most do) would find none, and end. The agent waits for a route through a card of its own (the subnet of the address it
/// got, in /proc/net/route) before the release command and the app, for <see cref="Limit"/> at most; then it starts them
/// anyway. Where the routes can't be read, or a card has one already (Docker gives it before the first process), there's no
/// wait.
/// </summary>
internal static class NetworkWait
{
    /// <summary>How long the agent waits for the network before the app starts without it.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public const string RoutesPath = "/proc/net/route";

    /// <summary>Whether a routes table as /proc/net/route has it lists a route through a card other than lo.</summary>
    public static bool HasCard(string routes) =>
        routes.Split('\n').Skip(1).Select(l => l.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries)).Any(f => f.Length > 1 && f[0] != "lo");

    /// <summary>/proc/net/route; null when it can't be read.</summary>
    public static string? ReadRoutes()
    {
        try
        {
            return File.ReadAllText(RoutesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Waits until <paramref name="read"/> lists a card's route (or can't be read), for <paramref name="limit"/> at most, or
    /// until the container is stopped. True when the network is there (or can't be told), false when it gave up.
    /// </summary>
    public static bool Until(Func<string?> read, TimeSpan limit, ManualResetEventSlim stopped, TimeSpan? poll = null)
    {
        var until = DateTime.UtcNow + limit;
        var waited = false;
        while (true)
        {
            if (read() is not { } routes || HasCard(routes))
            {
                if (waited) AgentThreads.Say("the container has its network: the app starts");
                return true;
            }
            if (stopped.IsSet || DateTime.UtcNow >= until)
            {
                AgentThreads.Say($"no network after {limit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s: the app starts without it");
                return false;
            }
            if (!waited) AgentThreads.Say("waiting for the container's network (its address comes from DHCP) before the app starts");
            waited = true;
            stopped.Wait(poll ?? TimeSpan.FromMilliseconds(200));
        }
    }
}
