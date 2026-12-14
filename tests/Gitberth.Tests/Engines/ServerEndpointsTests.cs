using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Uptime;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Where an app on a server is reached: its container's own address on the LAN, each of its ports there (nothing is
/// published on this host). A domain routes straight to it (http://address:port), whichever network cloudflared is on;
/// its uptime is checked there when it has no domain; its addresses are listed there; and while its container doesn't run
/// there, it has none of them.
/// </summary>
public sealed class ServerEndpointsTests
{
    private const string Account = "0123456789abcdef0123456789abcdef";
    private const string Tunnel = "11111111-2222-4333-8444-555555555555";
    private static readonly TunnelInfo HostTunnel = new("cloudflare-tunnel", Account, Tunnel, HostNetwork: true, OnAppNetwork: false);
    private static readonly TunnelInfo NamedTunnel = new("cloudflare-tunnel", Account, Tunnel, HostNetwork: false, OnAppNetwork: true);

    // The app on a server, its web port 3000 and a UDP one.
    private static AppDefinition Shop()
    {
        var app = new AppDefinition { Id = 7, Name = "Shop", Slug = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2" };
        app.Ports.Add(new PortMapping { Id = 1, ContainerPort = 3000, IsWeb = true, Access = PortAccess.Internal });
        app.Ports.Add(new PortMapping { Id = 2, ContainerPort = 8125, Protocol = "udp", Access = PortAccess.Internal });
        app.Domains.Add(new CustomDomain { Id = 1, Hostname = "shop.example.com" });
        return app;
    }

    // Its ports as the server's engine lists them: each published on the container's own address.
    private const string Ports = "10.1.1.50:3000->3000/tcp, 10.1.1.50:8125->8125/udp";

    [Fact]
    public void A_domain_routes_to_its_own_address_whichever_network_cloudflared_is_on()
    {
        Assert.Equal("http://10.1.1.50:3000", TunnelRoutes.ServiceFor(Shop(), Ports, HostTunnel));
        Assert.Equal("http://10.1.1.50:3000", TunnelRoutes.ServiceFor(Shop(), Ports, NamedTunnel));
        // Not running there (no ports), no web port there, or a binding that isn't its own address: nowhere to route.
        Assert.Null(TunnelRoutes.ServiceFor(Shop(), null, HostTunnel));
        Assert.Null(TunnelRoutes.ServiceFor(Shop(), "10.1.1.50:8125->8125/udp", HostTunnel));
        Assert.Null(TunnelRoutes.ServiceFor(Shop(), "0.0.0.0:3000->3000/tcp", HostTunnel));
        Assert.Null(TunnelRoutes.ServiceFor(Shop(), "127.0.0.1:3000->3000/tcp", HostTunnel));
        // An IPv6 address, bracketed.
        Assert.Equal("http://[fd00::50]:3000", TunnelRoutes.ServiceFor(Shop(), "[fd00::50]:3000->3000/tcp", HostTunnel));
        // The same ports on an app of this host are a host binding, or its name on the shared network, as before.
        var here = Shop();
        here.EngineId = null;
        Assert.Equal("http://10.1.1.50:3000", TunnelRoutes.ServiceFor(here, Ports, HostTunnel));
        Assert.Equal("http://shop:3000", TunnelRoutes.ServiceFor(here, Ports, NamedTunnel));
    }

    [Fact]
    public void Its_route_is_described_as_its_own_address()
    {
        Assert.Equal("Port 3000, at its own address on the LAN (10.1.1.50:3000)", TunnelRoutes.Describe(Shop(), "http://10.1.1.50:3000"));
    }

    [Fact]
    public void A_route_to_its_address_is_planned_and_replaces_the_one_before()
    {
        var app = Shop();
        var ingress = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["hostname"] = "shop.example.com", ["service"] = "http://10.1.1.49:3000" },
            new System.Text.Json.Nodes.JsonObject { ["service"] = "http_status:404" });

        var plan = TunnelRoutes.Plan(ingress, [app], [new DomainRoute("shop.example.com", app.Id, "http://10.1.1.50:3000", Previous: "http://10.1.1.49:3000")], []);

        Assert.True(plan.Changed);
        Assert.Equal("""[{"hostname":"shop.example.com","service":"http://10.1.1.50:3000"},{"service":"http_status:404"}]""", plan.Ingress.ToJsonString());
    }

    [Fact]
    public void Its_uptime_is_checked_at_its_own_address_when_it_has_no_domain()
    {
        var app = Shop();
        app.UptimePath = "/health";

        Assert.Equal("https://shop.example.com/health", UptimeMonitor.TargetOf(app, domainsOn: true, "192.168.1.10", "10.1.1.50").Address);
        Assert.Equal("http://10.1.1.50:3000/health", UptimeMonitor.TargetOf(app, domainsOn: false, "192.168.1.10", "10.1.1.50").Address);
        var down = UptimeMonitor.TargetOf(app, domainsOn: false, "192.168.1.10", null);
        Assert.Null(down.Address);
        Assert.Equal("It has no domain, and its container on its server isn't running.", down.Why);
        app.Ports.Clear();
        Assert.Equal("It has no domain, and no web port to check.", UptimeMonitor.TargetOf(app, domainsOn: false, "192.168.1.10", "10.1.1.50").Why);
    }

    [Fact]
    public void Its_addresses_are_its_domains_and_its_ports_at_its_own_address()
    {
        var running = new NetworkContainer("id", "gb-shop", "gitberth/shop:2", "", "running", "Up 1 minute", "", new Dictionary<string, string>(),
            [new NetworkPort("10.1.1.50", 3000, 3000, "tcp")], "vmbr0", [new NetworkEndpoint("vmbr0", "10.1.1.50", "BC:24:11:0A:0B:0C", [], [], 0)]);

        var live = AddressBook.ForServerApp(Shop(), running, domainsOn: true);

        Assert.True(live.Running);
        Assert.Equal(3000, live.WebPort);
        Assert.Equal(
        [
            (AddressKind.Domain, "https://shop.example.com", true), (AddressKind.OwnLan, "http://10.1.1.50:3000", true), (AddressKind.OwnLan, "10.1.1.50:8125", true),
        ], live.Addresses.Select(a => (a.Kind, a.Text, a.Live)));

        // Stopped: its domain isn't live, and its address isn't known.
        var stopped = AddressBook.ForServerApp(Shop(), running with { State = "exited", Networks = [new NetworkEndpoint("vmbr0", null, null, [], [], 0)] }, domainsOn: true);
        Assert.Equal([(AddressKind.Domain, false)], stopped.Addresses.Select(a => (a.Kind, a.Live)));
        Assert.Equal([(AddressKind.Domain, false)], AddressBook.ForServerApp(Shop(), null, domainsOn: true).Addresses.Select(a => (a.Kind, a.Live)));
    }
}
