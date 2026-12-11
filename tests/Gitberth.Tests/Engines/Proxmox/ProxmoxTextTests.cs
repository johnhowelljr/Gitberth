using System.Text.Json.Nodes;
using Gitberth.Engines.Proxmox;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// Proxmox's own formats as the engine reads them (property strings, tags, a configuration, the answers' numbers), what a
/// container's notes say for Gitberth, and Docker's: IDs, names, ports and the words for a while.
/// </summary>
public sealed class ProxmoxTextTests
{
    [Fact]
    public void A_property_string_is_its_keys_and_values()
    {
        Assert.Equal(new Dictionary<string, string>
        {
            ["name"] = "eth0", ["bridge"] = "vmbr0", ["host-managed"] = "1", ["hwaddr"] = "BC:24:11:DA:AA:16", ["ip"] = "dhcp", ["type"] = "veth",
        }, ProxmoxText.PropertyString("name=eth0,bridge=vmbr0,host-managed=1,hwaddr=BC:24:11:DA:AA:16,ip=dhcp,type=veth", "name"));
        // A part without "=" is the bare key's: a disk's volume.
        Assert.Equal(new Dictionary<string, string> { ["volume"] = "local-lvm:vm-9000-disk-0", ["size"] = "1G" },
            ProxmoxText.PropertyString("local-lvm:vm-9000-disk-0,size=1G", "volume"));
        // The first of a key counts; empty parts and spaces go.
        Assert.Equal(new Dictionary<string, string> { ["a"] = "1", ["b"] = "" }, ProxmoxText.PropertyString(" a=1 ,, a=2, b= ", "x"));
        Assert.Empty(ProxmoxText.PropertyString(null, "x"));
        Assert.Empty(ProxmoxText.PropertyString("", "x"));
    }

    [Theory]
    [InlineData("gbprobe;gitberth-test", new[] { "gbprobe", "gitberth-test" })]
    [InlineData("web, prod web", new[] { "web", "prod" })]
    [InlineData(" ", new string[0])]
    [InlineData(null, new string[0])]
    public void Tags_are_read_as_proxmox_writes_them(string? text, string[] tags)
    {
        Assert.Equal(tags, ProxmoxText.Tags(text));
    }

    [Theory]
    [InlineData("8080/tcp", 8080, "tcp")]
    [InlineData("53/UDP", 53, "udp")]
    [InlineData("9/sctp", 9, "sctp")]
    [InlineData("80", 80, "tcp")]
    [InlineData("65535/tcp", 65535, "tcp")]
    public void A_port_is_its_number_and_protocol(string text, int port, string protocol)
    {
        Assert.Equal((port, protocol), ProxmoxText.Port(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0/tcp")]
    [InlineData("65536")]
    [InlineData("80/http")]
    [InlineData("-1")]
    [InlineData("web/tcp")]
    public void What_isnt_a_port_isnt_one(string text)
    {
        Assert.Null(ProxmoxText.Port(text));
    }

    [Fact]
    public void A_containers_id_is_64_hex_digits_that_only_its_engine_node_number_and_making_give()
    {
        var id = ProxmoxText.ContainerId("pve-1", "pve", 101, "1796797335");

        Assert.Matches("^[0-9a-f]{64}$", id);
        Assert.Equal(id, ProxmoxText.ContainerId("pve-1", "pve", 101, "1796797335"));
        Assert.NotEqual(id, ProxmoxText.ContainerId("pve-2", "pve", 101, "1796797335"));
        Assert.NotEqual(id, ProxmoxText.ContainerId("pve-1", "pve2", 101, "1796797335"));
        Assert.NotEqual(id, ProxmoxText.ContainerId("pve-1", "pve", 102, "1796797335"));
        Assert.NotEqual(id, ProxmoxText.ContainerId("pve-1", "pve", 101, "1796797336"));
        // SHA-256 of pve-1/pve/101/1796797335.
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("pve-1/pve/101/1796797335"u8)), id);
    }

    [Fact]
    public void Each_container_is_named_by_its_host_name_and_those_that_share_one_by_their_number_too()
    {
        var names = ProxmoxText.Names([(101, "web"), (102, "web"), (103, "db"), (104, ""), (105, "WEB")]);

        Assert.Equal(new Dictionary<int, string> { [101] = "web-101", [102] = "web-102", [103] = "db", [104] = "CT104", [105] = "WEB" }, names);
    }

    [Fact]
    public void A_host_name_that_looks_like_anothers_numbered_name_is_numbered_too()
    {
        var names = ProxmoxText.Names([(101, "web"), (102, "web"), (103, "web-101"), (104, "web-101-103")]);

        Assert.Equal(new Dictionary<int, string> { [101] = "web-101", [102] = "web-102", [103] = "web-101-103", [104] = "web-101-103-104" }, names);
        Assert.Equal(names.Count, names.Values.Distinct().Count());
    }

    [Theory]
    [InlineData(0, "Less than a second")]
    [InlineData(0.9, "Less than a second")]
    [InlineData(1, "1 second")]
    [InlineData(59, "59 seconds")]
    [InlineData(60, "About a minute")]
    [InlineData(119, "About a minute")]
    [InlineData(120, "2 minutes")]
    [InlineData(59 * 60, "59 minutes")]
    [InlineData(60 * 60, "About an hour")]
    [InlineData(90 * 60 - 1, "About an hour")]
    [InlineData(90 * 60, "2 hours")]
    [InlineData(47 * 3600, "47 hours")]
    [InlineData(48 * 3600, "2 days")]
    [InlineData(13 * 86_400, "13 days")]
    [InlineData(14 * 86_400, "2 weeks")]
    [InlineData(59 * 86_400, "8 weeks")]
    [InlineData(60 * 86_400, "2 months")]
    [InlineData(729 * 86_400, "24 months")]
    [InlineData(730 * 86_400, "2 years")]
    public void A_while_is_in_dockers_words(double seconds, string words)
    {
        Assert.Equal(words, ProxmoxText.Duration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void The_notes_block_says_the_image_labels_and_ports()
    {
        var notes = ProxmoxNotes.Read("""
            The shop, deployed by Gitberth.

            ```gitberth
            {"Image":"ghcr.io/acme/shop:1.4","Labels":{"gitberth.managed":"true","gitberth.app":"shop","count":3,"nested":{"a":"b"}},
             "ExposedPorts":{"8080/tcp":{},"53/udp":{},"nope":{}}}
            ```
            ```gitberth
            {"Image":"the second block doesn't count"}
            ```
            """);

        Assert.Equal("ghcr.io/acme/shop:1.4", notes.Image);
        Assert.Equal(new Dictionary<string, string> { ["gitberth.managed"] = "true", ["gitberth.app"] = "shop" }, notes.Labels);
        Assert.Equal([(8080, "tcp"), (53, "udp")], notes.Ports);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Just notes.\n```json\n{\"Image\":\"x\"}\n```")]
    // Never closed.
    [InlineData("```gitberth\n{\"Image\":\"x\"}")]
    [InlineData("```gitberth\n{\"Image\":\n```")]
    [InlineData("```gitberth\n[\"Image\"]\n```")]
    public void Notes_without_a_readable_block_say_nothing(string? description)
    {
        Assert.Same(ProxmoxNotes.None, ProxmoxNotes.Read(description));
    }

    [Fact]
    public void A_block_may_say_only_some_of_it()
    {
        var notes = ProxmoxNotes.Read("  ```gitberth  \r\n{\"Image\":\"\",\"Labels\":[1],\"ExposedPorts\":[80]}\r\n  ```  \r\n");

        Assert.Null(notes.Image);
        Assert.Empty(notes.Labels);
        Assert.Empty(notes.Ports);
        Assert.NotSame(ProxmoxNotes.None, notes);
    }

    [Fact]
    public void A_configuration_says_what_the_engine_reads_from_it()
    {
        var config = new ProxmoxConfig(new JsonObject
        {
            ["hostname"] = "shop", ["description"] = "notes", ["tags"] = "a;b", ["memory"] = 512, ["cores"] = 2, ["onboot"] = 1,
            ["ostype"] = "unmanaged", ["entrypoint"] = "sh -c 'exec nginx'", ["env"] = "PATH=/bin\0EMPTY=\0X=1",
            ["meta"] = "ctime=1796797335,rtime=1796797335808,uid=qcv7vw445ibwgr34s56y",
            ["rootfs"] = "local-lvm:vm-9000-disk-0,size=1G",
            ["net10"] = "name=eth10,bridge=vmbr1,hwaddr=bc:24:11:00:00:0a,ip=manual",
            ["net0"] = "name=eth0,bridge=vmbr0,host-managed=1,hwaddr=BC:24:11:DA:AA:16,ip=dhcp,type=veth",
            ["net2"] = "bridge=vmbr0,ip=10.1.1.50/24,gw=10.1.1.1",
            ["netmask"] = "not a card",
            ["lxc"] = new JsonArray(new JsonArray("lxc.signal.halt", "SIGTERM"), new JsonArray("lxc.init.cwd", "/srv"), "odd", new JsonArray("lxc.init.cwd")),
        });

        Assert.Equal("shop", config.Hostname);
        Assert.Equal("notes", config.Description);
        Assert.Equal(["a", "b"], config.Tags);
        Assert.Equal((long?)512, config.MemoryMib);
        Assert.Equal((int?)2, config.Cores);
        Assert.True(config.OnBoot);
        Assert.Equal("unmanaged", config.OsType);
        Assert.Equal("sh -c 'exec nginx'", config.Entrypoint);
        Assert.Equal(["PATH=/bin", "EMPTY=", "X=1"], config.Env);
        Assert.Equal((long?)1796797335, config.Created);
        Assert.Equal("local-lvm:vm-9000-disk-0", config.RootVolume);
        Assert.Equal("/srv", config.WorkingDir);
        Assert.Equal("512", config["memory"]);
        Assert.Null(config["nope"]);
        Assert.Equal(
            [
                new ProxmoxNic("net0", "eth0", "vmbr0", "BC:24:11:DA:AA:16", "dhcp", null),
                new ProxmoxNic("net2", "", "vmbr0", "", "10.1.1.50/24", "10.1.1.1"),
                new ProxmoxNic("net10", "eth10", "vmbr1", "BC:24:11:00:00:0A", "manual", null),
            ],
            config.Nics);
    }

    [Fact]
    public void A_configuration_without_them_has_proxmoxs_defaults()
    {
        var config = new ProxmoxConfig(null);

        Assert.Equal("", config.Hostname);
        Assert.Equal("", config.Description);
        Assert.Empty(config.Tags);
        Assert.Null(config.MemoryMib);
        Assert.Null(config.Cores);
        Assert.False(config.OnBoot);
        Assert.Equal("", config.OsType);
        Assert.Null(config.Entrypoint);
        Assert.Empty(config.Env);
        Assert.Null(config.Created);
        Assert.Null(config.RootVolume);
        Assert.Empty(config.Nics);
        Assert.Null(config.WorkingDir);
    }

    [Theory]
    [InlineData("meta", "rtime=1796797335808,uid=x")]
    [InlineData("meta", "ctime=0")]
    [InlineData("meta", "ctime=soon")]
    [InlineData("entrypoint", "")]
    [InlineData("rootfs", "size=8G")]
    [InlineData("rootfs", "")]
    [InlineData("memory", "lots")]
    public void What_a_configuration_doesnt_say_plainly_isnt_read(string key, string value)
    {
        var config = new ProxmoxConfig(new JsonObject { [key] = value, ["lxc"] = new JsonArray(new JsonArray("lxc.init.cwd", "")) });

        Assert.Null(config.Created);
        Assert.Null(config.Entrypoint);
        Assert.Null(config.RootVolume);
        Assert.Null(config.MemoryMib);
        Assert.Null(config.WorkingDir);
    }

    [Fact]
    public void Proxmoxs_numbers_are_read_whether_written_as_numbers_or_as_text()
    {
        var answer = new JsonObject
        {
            ["n"] = 42, ["text"] = "1796797335", ["float"] = -8.78255069163953e-06, ["pressure"] = "0.00", ["word"] = "x", ["flag"] = true, ["nan"] = "NaN",
        };

        Assert.Equal(42, ProxmoxJson.Long(answer, "n"));
        Assert.Equal(1796797335, ProxmoxJson.Long(answer, "text"));
        Assert.Equal(-8.78255069163953e-06, ProxmoxJson.Double(answer, "float"));
        Assert.Equal(0, ProxmoxJson.Double(answer, "pressure"));
        Assert.Equal(0, ProxmoxJson.Long(answer, "word"));
        Assert.Equal(0, ProxmoxJson.Double(answer, "word"));
        Assert.Equal(0, ProxmoxJson.Long(answer, "nan"));
        Assert.Equal(0, ProxmoxJson.Double(answer, "nan"));
        Assert.Equal(0, ProxmoxJson.Long(answer, "missing"));
        Assert.Equal("true", ProxmoxJson.Str(answer, "flag"));
        Assert.Equal("", ProxmoxJson.Str(new JsonArray(), "n"));
        Assert.Equal("", ProxmoxJson.Text(null));
        Assert.Equal("", ProxmoxJson.Text(new JsonObject()));
    }

    [Fact]
    public void A_rows_lock_and_a_bridge_without_an_address_are_read_as_proxmox_gives_them()
    {
        var held = ProxmoxGuest.Of(new JsonObject { ["vmid"] = 101, ["type"] = "lxc", ["status"] = "running", ["lock"] = "backup", ["uid"] = "" });
        Assert.Equal(("backup", null), (held.Lock, held.Uid));

        var bridge = ProxmoxBridge.Of(new JsonObject { ["iface"] = "vmbr1", ["type"] = "OVSBridge", ["active"] = 0 });
        Assert.Equal(new ProxmoxBridge("vmbr1", "OVSBridge", false, null, null), bridge);

        Assert.Null(new ProxmoxConfig(new JsonObject { ["lxc"] = "not a list" }).WorkingDir);
    }

    [Fact]
    public void A_network_cards_addresses_are_read_from_its_cidrs()
    {
        var card = ProxmoxInterface.Of(new JsonObject { ["name"] = "eth0", ["hwaddr"] = "bc:24:11:da:aa:16", ["inet"] = "10.1.1.153/24", ["inet6"] = "fe80::1/64" });
        Assert.Equal(new ProxmoxInterface("eth0", "BC:24:11:DA:AA:16", "10.1.1.153", 24, "fe80::1", 64), card);

        var bare = ProxmoxInterface.Of(new JsonObject { ["name"] = "eth1", ["inet"] = "10.1.1.154", ["inet6"] = "/x" });
        Assert.Equal(new ProxmoxInterface("eth1", "", "10.1.1.154", 0, null, 0), bare);
    }
}
