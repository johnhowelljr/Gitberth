using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>
/// The agent waits for the container's network before the app starts (M6b2): on a server DHCP gives the card its address
/// once the container has started, and an app that reaches its database as it starts would find none and end.
/// </summary>
public sealed class AgentNetworkWaitTests
{
    private const string Header = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n";
    private const string Card = "eth0\t0001010A\t00000000\t0001\t0\t0\t0\t00FFFFFF\t0\t0\t0\n";

    [Fact]
    public void A_route_through_a_card_of_its_own_is_the_network_and_lo_or_none_isnt()
    {
        Assert.True(NetworkWait.HasCard(Header + Card));
        Assert.False(NetworkWait.HasCard(Header));
        Assert.False(NetworkWait.HasCard(Header + "lo\t0000007F\t00000000\t0001\t0\t0\t0\t000000FF\t0\t0\t0\n"));
        Assert.False(NetworkWait.HasCard(""));
    }

    [Fact]
    public void The_app_waits_until_the_card_has_its_route_and_no_longer_than_the_limit()
    {
        using var stopped = new ManualResetEventSlim();
        var reads = 0;
        // Its address comes on the third look.
        Assert.True(NetworkWait.Until(() => ++reads < 3 ? Header : Header + Card, TimeSpan.FromSeconds(10), stopped, TimeSpan.FromMilliseconds(5)));
        Assert.Equal(3, reads);

        // None comes: it gives up at the limit, and the app starts anyway.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(NetworkWait.Until(() => Header, TimeSpan.FromMilliseconds(100), stopped, TimeSpan.FromMilliseconds(5)));
        Assert.InRange(clock.ElapsedMilliseconds, 90, 5_000);

        // Routes it can't read, or a stop meanwhile, never hold it up.
        Assert.True(NetworkWait.Until(() => null, TimeSpan.FromSeconds(10), stopped));
        stopped.Set();
        clock.Restart();
        Assert.False(NetworkWait.Until(() => Header, TimeSpan.FromSeconds(10), stopped));
        Assert.InRange(clock.ElapsedMilliseconds, 0, 2_000);
    }
}
