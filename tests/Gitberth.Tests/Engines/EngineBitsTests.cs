using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Tests.Engines.Proxmox;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The small parts the screens of another engine's containers stand on: the apps' keys, what an engine says of a container
/// (its own page, its facts, its address) whatever the engine, the sizes Proxmox writes and how they're said, and the
/// addresses of a container that has one of its own on the LAN.
/// </summary>
public sealed class EngineBitsTests
{
    [Theory]
    [InlineData("pve-1~web", true, "pve-1", "web")]
    [InlineData("pve-12~my.app-2", true, "pve-12", "my.app-2")]
    [InlineData("web", false, "", "")]
    [InlineData("~web", false, "", "")]
    [InlineData("pve-1~", false, "", "")]
    [InlineData("", false, "", "")]
    public void A_key_names_its_engine_and_the_containers_own_name(string key, bool other, string engine, string name)
    {
        Assert.Equal(other, EngineKeys.TryParse(key, out var e, out var n));
        Assert.Equal((engine, name), (e, n));
        Assert.Equal(key.Contains('~'), EngineKeys.IsOther(key));
        Assert.Equal(other ? name : key, EngineKeys.NameOf(key));
    }

    [Fact]
    public void Keys_are_made_and_never_mistaken_for_this_hosts_names()
    {
        Assert.Equal("pve-1~web", EngineKeys.Of("pve-1", "web"));
        Assert.False(EngineKeys.IsOther(null));
        Assert.False(EngineKeys.TryParse(null, out _, out _));
        // A name as Docker allows it never has the separator.
        Assert.DoesNotMatch("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$", EngineKeys.Of("pve-1", "web"));
        var summary = new AppSummary("pve-1~web", null, "web", "pve-1~web", AppSource.Existing, Services.ContainerRole.Other, ImageOrigin.Local, "lxc", null,
            AppState.Running, "Running", "id", [], null, null, null, false, false, null) { Engine = new AppEngine("pve-1", "Rack", EngineKind.ProxmoxLxc, EngineCan.OwnLanAddress) };
        Assert.Equal("web", summary.Name);
        Assert.Equal("postgres", (summary with { Key = "postgres", Container = "postgres", Engine = null }).Name);
        Assert.Equal(["Docker", "Podman", "Proxmox"],
            new[] { EngineKind.Docker, EngineKind.Podman, EngineKind.ProxmoxLxc }.Select(k => new AppEngine("x", "x", k, EngineCan.None).Product));
        // A terminal and files only on an engine that runs commands and gives files.
        Assert.False(Workbench.TerminalSessions.Offered(summary));
        Assert.True(Workbench.TerminalSessions.Offered(summary with { Engine = summary.Engine! with { Can = EngineCan.ExecAndFiles } }));
        Assert.True(Workbench.TerminalSessions.Offered(summary with { Engine = null }));
    }

    [Fact]
    public async Task Docker_has_no_page_of_its_own_no_facts_and_no_address()
    {
        var home = TestEngines.Docker().Home;

        Assert.Null(home.Address);
        Assert.Null(home.ConsoleUrl(new Dictionary<string, string> { ["proxmox.vmid"] = "101" }));
        Assert.Empty(home.Facts(new JsonObject { ["Id"] = "x" }));
        Assert.Equal(EngineKind.Docker, await Task.FromResult(home.Kind));
    }

    [Fact]
    public async Task A_proxmox_container_has_its_page_and_what_proxmox_knows_of_it()
    {
        var server = new ProxmoxStandIn();
        server.App(101, "shop", notes: EngineAppsTests.ShopNotes);
        using var engine = server.Engine();

        Assert.Equal("pve.test:8006", engine.Address);
        Assert.Equal("https://pve.test:8006/#v1:0:=lxc%2F101", engine.ConsoleUrl(new Dictionary<string, string> { [ProxmoxShapes.VmidLabel] = "101" }));
        Assert.Null(engine.ConsoleUrl(new Dictionary<string, string>()));
        Assert.Null(engine.ConsoleUrl(new Dictionary<string, string> { [ProxmoxShapes.VmidLabel] = "a1" }));
        Assert.Null(engine.ConsoleUrl(new Dictionary<string, string> { [ProxmoxShapes.VmidLabel] = "0" }));

        // Before anything is kept of it: what its inspect says alone, without its disk.
        var bare = new JsonObject
        {
            ["Config"] = new JsonObject { ["Labels"] = new JsonObject { [ProxmoxShapes.NodeLabel] = "pve", [ProxmoxShapes.VmidLabel] = "101", [ProxmoxShapes.TagsLabel] = "web;prod" } },
            ["HostConfig"] = new JsonObject { ["NanoCpus"] = 0, ["Memory"] = 0, ["RestartPolicy"] = new JsonObject { ["Name"] = "no" } },
        };
        Assert.Equal([("Server", "Rack (pve.test:8006)"), ("Node", "pve"), ("VMID", "101"), ("Tags", "web, prod"), ("CPUs", "All of the node's"), ("Starts at boot", "No")],
            engine.Facts(bare).Select(f => (f.Label, f.Value)));
        // Nothing in it at all: the server, its CPUs and whether it starts at boot.
        Assert.Equal([("Server", "Rack (pve.test:8006)"), ("CPUs", "All of the node's"), ("Starts at boot", "No")],
            engine.Facts(new JsonObject()).Select(f => (f.Label, f.Value)));

        // Once inspected (its configuration kept): its disk, and its CPUs and memory as configured.
        var inspect = (await engine.Api.InspectContainerAsync("shop"))!;
        Assert.Equal([("Server", "Rack (pve.test:8006)"), ("Node", "pve"), ("VMID", "101"), ("Tags", "gitberth"), ("CPUs", "1"), ("Memory", "512 MiB"),
                ("Disk", "1 GiB on local-lvm"), ("Starts at boot", "No")],
            engine.Facts(inspect).Select(f => (f.Label, f.Value)));
        // A root disk Proxmox gives no size of: no disk said.
        server.Guests[101].Config["rootfs"] = "local-lvm:vm-101-disk-0";
        Assert.DoesNotContain(engine.Facts((await engine.Api.InspectContainerAsync("shop"))!), f => f.Label == "Disk");
        // One with a size but no storage of its own: its size alone.
        server.Guests[101].Config["rootfs"] = "size=4G";
        Assert.Contains(engine.Facts((await engine.Api.InspectContainerAsync("shop"))!), f => f is { Label: "Disk", Value: "4 GiB" });
    }

    [Theory]
    [InlineData("8G", 8L << 30)]
    [InlineData("512M", 512L << 20)]
    [InlineData("1.5T", 3L << 39)]
    [InlineData("100K", 100L << 10)]
    [InlineData("4096", 4096L)]
    [InlineData(" 2g ", 2L << 30)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("G", null)]
    [InlineData("-1G", null)]
    [InlineData("lots", null)]
    public void A_size_as_proxmox_writes_it_is_read_in_bytes(string? text, long? bytes) => Assert.Equal(bytes, ProxmoxText.Bytes(text));

    [Theory]
    [InlineData(8L << 30, "8 GiB")]
    [InlineData(3L << 29, "1.5 GiB")]
    [InlineData(512L << 20, "512 MiB")]
    [InlineData(100L << 10, "100 KiB")]
    [InlineData(900L, "900 B")]
    [InlineData(2L << 40, "2 TiB")]
    [InlineData(150L << 30, "150 GiB")]
    public void A_size_is_said_as_a_screen_says_it(long bytes, string said) => Assert.Equal(said, ProxmoxText.Size(bytes));

    [Fact]
    public void A_containers_root_disk_says_its_size_and_storage()
    {
        var config = new ProxmoxConfig(new JsonObject { ["rootfs"] = "local-lvm:vm-101-disk-0,size=8G" });
        Assert.Equal((8L << 30, "local-lvm"), (config.RootSize, config.RootStorage));
        var none = new ProxmoxConfig(new JsonObject());
        Assert.Equal(((long?)null, (string?)null), (none.RootSize, none.RootStorage));
        Assert.Null(new ProxmoxConfig(new JsonObject { ["rootfs"] = "vm-101-disk-0,size=8G" }).RootStorage);
    }

    [Fact]
    public void A_container_made_from_no_image_has_a_logo_by_its_own_name()
    {
        // Not "LX" for every one: its name's letters, or the mark its name's words give, as for a container with no image.
        Assert.Equal("SH", Gitberth.Components.Shared.LogoCatalog.Resolve(ProxmoxShapes.Lxc, "shop").Monogram);
        Assert.Equal("redis", Gitberth.Components.Shared.LogoCatalog.Resolve(ProxmoxShapes.Lxc, "redis-cache").Slug);
        // An image keeps its own.
        Assert.Equal("nginx", Gitberth.Components.Shared.LogoCatalog.Resolve("nginx:1.29-alpine", "shop").Slug);
    }

    // ---- The addresses of a container with one of its own on the LAN ----

    private static NetworkContainer Container(string state, string? ip, string? fixedIp, params NetworkPort[] ports) =>
        new("id", "shop", "lxc", "", state, state == "running" ? "Up 2 hours" : "Exited (0)", "/sbin/init", new Dictionary<string, string>(), ports, "vmbr0",
            [new NetworkEndpoint("vmbr0", ip, "BC:24:11:00:00:01", [], [], 0, fixedIp)]);

    [Fact]
    public void A_running_containers_ports_are_on_its_own_address()
    {
        var a = AddressBook.ForEngineContainer(Container("running", "10.1.1.50", null,
            new NetworkPort("10.1.1.50", 5432, 5432, "tcp"), new NetworkPort("10.1.1.50", 8080, 8080, "tcp"), new NetworkPort("10.1.1.50", 53, 53, "udp")));

        Assert.Equal(["53/udp", "5432", "8080"], a.Chips.Select(c => c.Label));
        var web = a.Chips.Single(c => c.ContainerPort == 8080);
        Assert.Equal((AddressChipKind.Open, "http://10.1.1.50:8080", (int?)null), (web.Kind, web.Value, web.HostPort));
        Assert.Equal("10.1.1.50:8080: its own address on the LAN", web.Tooltip);
        var db = a.Chips.Single(c => c.ContainerPort == 5432);
        Assert.Equal((AddressChipKind.Copy, "10.1.1.50:5432"), (db.Kind, db.Value));
        Assert.All(a.Addresses, x => Assert.Equal(AddressKind.OwnLan, x.Kind));
        Assert.Equal((false, (string?)null, (string?)null), (a.HostNetwork, a.Network, a.SharesNetworkOf));
    }

    [Fact]
    public void A_stopped_one_keeps_its_fixed_address_and_one_without_an_address_has_its_ports_unpublished()
    {
        var stopped = AddressBook.ForEngineContainer(Container("exited", null, "10.1.2.50", new NetworkPort(null, 8080, null, "tcp")));
        var chip = Assert.Single(stopped.Chips);
        Assert.Equal(("8080", AddressChipKind.Copy, "http://10.1.2.50:8080"), (chip.Label, chip.Kind, chip.Value));
        Assert.Equal("10.1.2.50:8080: its own address on the LAN · stopped", chip.Tooltip);
        Assert.Equal("Stopped", Assert.Single(stopped.Addresses).Note);

        var dhcp = AddressBook.ForEngineContainer(Container("exited", null, null, new NetworkPort(null, 8080, null, "tcp")));
        var unpublished = Assert.Single(dhcp.Chips);
        Assert.Equal((AddressChipKind.Unpublished, (string?)null), (unpublished.Kind, unpublished.Value));
        Assert.Empty(dhcp.Addresses);

        // No port known: the address alone, a chip of no port; stopped, still there to copy.
        var bare = AddressBook.ForEngineContainer(Container("exited", null, "10.1.2.51"));
        var own = Assert.Single(bare.Chips);
        Assert.Equal(("10.1.2.51", AddressChipKind.Copy, 0), (own.Label, own.Kind, own.ContainerPort));
        Assert.EndsWith("· stopped", own.Tooltip);
        Assert.Empty(AddressBook.ForEngineContainer(Container("running", null, null)).Chips);
    }
}
