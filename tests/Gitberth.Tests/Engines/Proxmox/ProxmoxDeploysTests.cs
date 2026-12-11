using System.Text.Json.Nodes;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// A Proxmox server's deploys face over a stand-in server: what a create and its configuration send (the template, the
/// app's host name, a disk of its own, its card with the app's address, its notes with Gitberth's block; then the agent
/// as what it runs, its environment, its limits and new volumes), which number it takes (every guest counted, VMs too,
/// another one's taken meanwhile passed over), the guard that leaves every container Gitberth didn't make for the app
/// alone whatever its name, moves, renames and destroys (never one that holds the app's data, but with the app), and the
/// app's templates: shipped once, streamed, listed and deleted by their own names only.
/// </summary>
public sealed class ProxmoxDeploysTests : IDisposable
{
    private const string Install = "4f1c2b3a-0000-4000-8000-00000000abcd";
    private static readonly ServerAppRef Shop = new(7, "shop", Install);

    private readonly ProxmoxStandIn _server = new();
    private readonly ProxmoxEngine _engine;
    private readonly string _archive = Path.Combine(Path.GetTempPath(), "gitberth-deploys-" + Guid.NewGuid().ToString("N") + ".tar");

    public ProxmoxDeploysTests()
    {
        _engine = _server.Engine();
        Face.LeftoverWaits = [TimeSpan.Zero, TimeSpan.Zero];
        File.WriteAllBytes(_archive, new byte[4096]);
    }

    public void Dispose()
    {
        _engine.Dispose();
        File.Delete(_archive);
    }

    private ProxmoxDeploys Face => (ProxmoxDeploys)_engine.Deploys;

    private IEngineDeploys Deploys => _engine.Deploys;

    private const string Template = "local:vztmpl/gitberth-shop-4f1c2b3a-0123456789ab.tar";

    private static ServerContainerSpec Spec(string name = "gb-shop--next", int? memory = 256, double? cpus = 1.5, IReadOnlyList<NewVolume>? volumes = null) =>
        new(name, Template, "BC:24:11:0A:0B:0C", ["PATH=/usr/bin:/bin", "GREETING=hello there", "GITBERTH_AGENT_KEY=" + new string('a', 64)],
            new Dictionary<string, string> { [ServerNames.DeploymentLabel] = "41", [ServerNames.TemplateLabel] = Template },
            [(8080, "tcp"), (8125, "udp")], "gitberth/shop:1a2b3c4", 2, memory, cpus, volumes ?? [], [], "Shop, deployed by Gitberth.");

    private Dictionary<string, string> Form(string call) => _server.Forms.Last(f => f.Call == call).Form;

    // A container of the app, as a create makes it: its template there first.
    private async Task<ServerContainer> MadeAsync(ServerContainerSpec? spec = null)
    {
        _server.Templates[Template] = 4096;
        return await Deploys.CreateAsync(Shop, spec ?? Spec());
    }

    [Fact]
    public async Task A_create_sends_the_template_the_apps_name_its_card_and_notes_then_the_agent_its_environment_limits_and_new_volumes()
    {
        var made = await MadeAsync(Spec(volumes: [new NewVolume("/data", false, 8), new NewVolume("/config", true, 1)]));

        var create = Form("POST nodes/pve/lxc");
        Assert.Equal("9000", create["vmid"]);
        Assert.Equal(Template, create["ostemplate"]);
        Assert.Equal("gb-shop--next", create["hostname"]);
        Assert.Equal("local-lvm:2", create["rootfs"]);
        Assert.Equal("name=eth0,bridge=vmbr0,hwaddr=BC:24:11:0A:0B:0C,ip=dhcp,host-managed=1", create["net0"]);
        Assert.Equal(("1", "0", "gitberth"), (create["unprivileged"], create["onboot"], create["tags"]));
        // The notes: its sentence, then Gitberth's block with its image, its labels (the app's three always) and ports.
        var notes = ProxmoxNotes.Read(create["description"]);
        Assert.StartsWith("Shop, deployed by Gitberth.\n\n```gitberth\n", create["description"], StringComparison.Ordinal);
        Assert.Equal("gitberth/shop:1a2b3c4", notes.Image);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["gitberth.app"] = "7", ["gitberth.deployment"] = "41", ["gitberth.install"] = Install, ["gitberth.managed"] = "true", ["gitberth.slug"] = "shop",
                ["gitberth.template"] = Template,
            }, notes.Labels);
        Assert.Equal([(8080, "tcp"), (8125, "udp")], notes.Ports);

        // Then what Proxmox takes from the image at create, whatever the create says: set after it.
        var config = Form("PUT nodes/pve/lxc/9000/config");
        Assert.Equal("/.gitberth/gitberth-agent run", config["entrypoint"]);
        Assert.Equal("PATH=/usr/bin:/bin\0GREETING=hello there\0GITBERTH_AGENT_KEY=" + new string('a', 64), config["env"]);
        Assert.Equal(("256", "256", "2", "1.5"), (config["memory"], config["swap"], config["cores"], config["cpulimit"]));
        Assert.Equal(("local-lvm:8,mp=/data", "local-lvm:1,mp=/config,ro=1"), (config["mp0"], config["mp1"]));
        Assert.Equal(["POST nodes/pve/lxc", "PUT nodes/pve/lxc/9000/config"], _server.Calls.Where(c => !c.StartsWith("GET", StringComparison.Ordinal)));

        Assert.Equal((9000, "gb-shop--next", false, "BC:24:11:0A:0B:0C"), (made.Vmid, made.Name, made.Running, made.Mac));
        Assert.Equal([("mp0", "/data", false), ("mp1", "/config", true)], made.Volumes.Select(v => (v.Key, v.Path, v.ReadOnly)));
        Assert.Equal((41, Template, "local-lvm:vm-9000-disk-0"), (made.Deployment, made.Template, made.RootVolume));
        Assert.Contains("local-lvm:vm-9000-disk-1", _server.Disks);
    }

    [Fact]
    public async Task Without_limits_it_may_use_all_of_the_nodes_memory_and_cpus_with_no_swap()
    {
        await MadeAsync(Spec(memory: null, cpus: null));

        var config = Form("PUT nodes/pve/lxc/9000/config");
        // The node has 31.1 GiB: Docker's "no limit".
        Assert.Equal(("31849", "0"), (config["memory"], config["swap"]));
        Assert.False(config.ContainsKey("cores"));
        Assert.False(config.ContainsKey("cpulimit"));
    }

    [Fact]
    public async Task Its_number_is_the_first_free_one_counting_every_guest_and_one_taken_meanwhile_is_passed_over()
    {
        // A VM at 9000 (the cluster lists it), a container at 9001 the cluster doesn't list yet (made a moment ago), and 9002
        // taken by someone else between the ask and the create.
        _server.Guests[9000] = new ProxmoxStandIn.Guest(9000) { Type = "qemu" };
        _server.App(9001, "fresh");
        _server.Guests[9001].Unread = true;
        _server.TakenOnCreate.Add(9002);

        var made = await MadeAsync();

        Assert.Equal(9003, made.Vmid);
        Assert.Contains("GET cluster/nextid?vmid=9002", _server.Calls);
        Assert.Equal(["9002", "9003"], _server.Forms.Where(f => f.Call == "POST nodes/pve/lxc").Select(f => f.Form["vmid"]));
    }

    [Fact]
    public async Task A_range_with_no_number_left_is_said_in_words()
    {
        foreach (var vmid in Enumerable.Range(9000, 100)) _server.Guests[vmid] = new ProxmoxStandIn.Guest(vmid) { Type = "qemu" };

        var full = await Assert.ThrowsAsync<EngineException>(() => MadeAsync());

        Assert.Equal(409, full.Status);
        Assert.Equal("Every container number Gitberth may use on Rack (9000-9099) is taken. Free one, or widen the range in Settings › Engines.", full.Message);
        Assert.DoesNotContain(_server.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_container_without_the_apps_labels_is_left_alone_whatever_its_name()
    {
        // gb-shop in the range, but made by someone else (no labels), by another Gitberth (another install), for another app
        // of this one, and one of the app's own outside the range.
        _server.App(9010, "gb-shop", running: true, notes: null);
        _server.App(9011, "gb-shop", running: false, notes: Notes("0000aaaa-0000-4000-8000-000000000000", 7));
        _server.App(9012, "gb-shop", running: false, notes: Notes(Install, 8));
        _server.App(120, "gb-shop", running: false, notes: Notes(Install, 7));
        var before = _server.CallsNow.Count;

        Assert.Empty(await Deploys.ContainersAsync(Shop));
        foreach (var vmid in new[] { 9010, 9011, 9012, 120 })
        {
            Assert.Equal(403, (await Assert.ThrowsAsync<EngineException>(() => Deploys.StopAsync(Shop, vmid, 10))).Status);
            await Assert.ThrowsAsync<EngineException>(() => Deploys.StartAsync(Shop, vmid));
            await Assert.ThrowsAsync<EngineException>(() => Deploys.DestroyAsync(Shop, vmid, withVolumes: true));
            await Assert.ThrowsAsync<EngineException>(() => Deploys.RenameAsync(Shop, vmid, "gb-shop--prev", false));
            await Assert.ThrowsAsync<EngineException>(() => Deploys.MoveVolumeAsync(Shop, vmid, "mp0", 9011));
        }
        var refused = await Assert.ThrowsAsync<EngineException>(() => Deploys.StopAsync(Shop, 9010, 10));
        Assert.Equal("Container 9010 on Rack isn't one Gitberth made for shop, so it's left alone.", refused.Message);
        // Nothing was asked to change: only reads.
        Assert.All(_server.CallsNow.Skip(before), c => Assert.StartsWith("GET ", c, StringComparison.Ordinal));
        Assert.True(_server.Guests[9010].Running);
    }

    private static string Notes(string install, int app) =>
        ProxmoxNotes.Write("A container.", "x", new Dictionary<string, string> { ["gitberth.install"] = install, ["gitberth.app"] = app.ToString(System.Globalization.CultureInfo.InvariantCulture) }, []);

    [Fact]
    public async Task The_apps_containers_are_listed_read_now_with_their_volumes_and_labels()
    {
        var made = await MadeAsync(Spec(volumes: [new NewVolume("/data", false, 1)]));
        _server.App(9050, "gb-other", notes: Notes(Install, 8));

        var listed = Assert.Single(await Deploys.ContainersAsync(Shop));

        Assert.Equal((made.Vmid, "gb-shop--next", false), (listed.Vmid, listed.Name, listed.Running));
        Assert.Equal("/data", Assert.Single(listed.Volumes).Path);
        Assert.Contains("GET nodes/pve/lxc", _server.Calls);
        Assert.True(await Deploys.RunningAsync(Shop, made.Vmid) is false);
    }

    [Fact]
    public async Task Start_stop_and_its_address_go_through_the_server_with_a_clean_shutdown()
    {
        var made = await MadeAsync();

        Assert.Null(await Deploys.AddressAsync(Shop, made.Vmid));
        await Deploys.StartAsync(Shop, made.Vmid);
        var address = await Deploys.AddressAsync(Shop, made.Vmid);
        Assert.StartsWith("10.1.1.", address, StringComparison.Ordinal);
        Assert.True(await Deploys.RunningAsync(Shop, made.Vmid));
        // Started again: nothing to do.
        await Deploys.StartAsync(Shop, made.Vmid);
        Assert.Single(_server.Calls, c => c == "POST nodes/pve/lxc/9000/status/start");

        await Deploys.StopAsync(Shop, made.Vmid, 25);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "25", ["forceStop"] = "1" }, Form("POST nodes/pve/lxc/9000/status/shutdown"));
        await Deploys.StartAsync(Shop, made.Vmid);
        await Deploys.StopAsync(Shop, made.Vmid, 0);
        Assert.Contains("POST nodes/pve/lxc/9000/status/stop", _server.Calls);
        // The same card, the same address, from a container made after it.
        var again = await Deploys.CreateAsync(Shop, Spec("gb-shop"));
        await Deploys.StartAsync(Shop, again.Vmid);
        Assert.Equal(address, await Deploys.AddressAsync(Shop, again.Vmid));
    }

    [Fact]
    public async Task A_volume_moves_between_two_stopped_containers_of_the_app()
    {
        var old = await MadeAsync(Spec("gb-shop", volumes: [new NewVolume("/data", false, 1)]));
        var next = await Deploys.CreateAsync(Shop, Spec());

        await Deploys.MoveVolumeAsync(Shop, old.Vmid, "mp0", next.Vmid);

        Assert.Equal(new Dictionary<string, string> { ["volume"] = "mp0", ["target-vmid"] = "9001", ["target-volume"] = "mp0" },
            Form("POST nodes/pve/lxc/9000/move_volume"));
        var after = await Deploys.ContainersAsync(Shop);
        Assert.Empty(after.Single(c => c.Vmid == old.Vmid).Volumes);
        Assert.Equal("local-lvm:vm-9001-disk-1", Assert.Single(after.Single(c => c.Vmid == next.Vmid).Volumes).Volume);

        // Not while either runs.
        await Deploys.StartAsync(Shop, next.Vmid);
        var running = await Assert.ThrowsAsync<EngineException>(() => Deploys.MoveVolumeAsync(Shop, next.Vmid, "mp0", old.Vmid));
        Assert.Equal("A volume moves between stopped containers only: gb-shop--next runs.", running.Message);
        await Assert.ThrowsAsync<EngineException>(() => Deploys.MoveVolumeAsync(Shop, old.Vmid, "mp3", next.Vmid));
    }

    [Fact]
    public async Task A_rename_gives_one_of_the_apps_names_and_says_whether_it_starts_at_boot()
    {
        var made = await MadeAsync();

        await Deploys.RenameAsync(Shop, made.Vmid, "gb-shop", startsAtBoot: true);

        Assert.Equal(new Dictionary<string, string> { ["hostname"] = "gb-shop", ["onboot"] = "1" }, Form("PUT nodes/pve/lxc/9000/config"));
        Assert.Equal("gb-shop", Assert.Single(await Deploys.ContainersAsync(Shop)).Name);
        // Only the app's own names.
        await Assert.ThrowsAsync<EngineException>(() => Deploys.RenameAsync(Shop, made.Vmid, "gb-other", false));
        await Assert.ThrowsAsync<EngineException>(() => Deploys.CreateAsync(Shop, Spec("db")));
    }

    [Fact]
    public async Task A_container_that_holds_the_apps_data_is_destroyed_only_with_the_app()
    {
        var made = await MadeAsync(Spec(volumes: [new NewVolume("/data", false, 1)]));
        await Deploys.StartAsync(Shop, made.Vmid);

        var kept = await Assert.ThrowsAsync<EngineException>(() => Deploys.DestroyAsync(Shop, made.Vmid, withVolumes: false));
        Assert.Equal("gb-shop--next holds shop's data (/data), so it isn't destroyed.", kept.Message);
        Assert.True(_server.Guests.ContainsKey(made.Vmid));

        await Deploys.DestroyAsync(Shop, made.Vmid, withVolumes: true);

        // Stopped at once, then destroyed with its disks.
        Assert.Contains("POST nodes/pve/lxc/9000/status/stop", _server.Calls);
        Assert.Contains("DELETE nodes/pve/lxc/9000?purge=1&destroy-unreferenced-disks=1", _server.Calls);
        Assert.False(_server.Guests.ContainsKey(made.Vmid));
        Assert.Empty(_server.Disks);
    }

    [Fact]
    public async Task A_disk_a_destroy_left_in_use_is_deleted_again()
    {
        var made = await MadeAsync();
        // The destroy leaves its own disk (its file system still in use), and the first delete of it fails the same way.
        _server.DiskInUse = 2;

        await Deploys.DestroyAsync(Shop, made.Vmid, withVolumes: false);

        Assert.Contains("DELETE nodes/pve/lxc/9000?purge=1", _server.Calls);
        Assert.Equal(2, _server.Calls.Count(c => c == "DELETE nodes/pve/storage/local-lvm/content/local-lvm:vm-9000-disk-0"));
        Assert.Empty(_server.Disks);
    }

    [Fact]
    public async Task A_disk_that_stays_in_use_is_said()
    {
        var made = await MadeAsync();
        _server.DiskInUse = 10;

        var left = await Assert.ThrowsAsync<EngineException>(() => Deploys.DestroyAsync(Shop, made.Vmid, withVolumes: false));

        Assert.Equal("Container 9000 is gone from Rack, but local-lvm:vm-9000-disk-0 stayed there (still in use): delete it in Proxmox.", left.Message);
    }

    [Fact]
    public async Task A_config_the_server_refuses_takes_the_new_container_away_again()
    {
        _server.Templates[Template] = 4096;
        var spec = Spec(volumes: [new NewVolume("/data", false, 1)]) with { Env = ["BAD=line one\nline two"] };

        var refused = await Assert.ThrowsAsync<EngineException>(() => Deploys.CreateAsync(Shop, spec));

        Assert.Equal(400, refused.Status);
        Assert.Contains("DELETE nodes/pve/lxc/9000?purge=1&destroy-unreferenced-disks=1", _server.Calls);
        Assert.Empty(_server.Guests);
        Assert.Empty(_server.Disks);
    }

    [Fact]
    public async Task Notes_longer_than_proxmox_keeps_are_refused_before_anything_is_made()
    {
        _server.Templates[Template] = 4096;
        var labels = new Dictionary<string, string> { ["big"] = new string('x', 9000) };

        var refused = await Assert.ThrowsAsync<EngineException>(() => Deploys.CreateAsync(Shop, Spec() with { Labels = labels }));

        Assert.StartsWith("The container's notes would be ", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Calls, c => !c.StartsWith("GET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_template_is_shipped_once_streamed_and_only_under_the_apps_own_names()
    {
        var file = ServerNames.TemplateFile(Shop, "sha256:0123456789abcdef");

        var shipped = await Deploys.ShipAsync(Shop, _archive, file);

        Assert.Equal("local:vztmpl/gitberth-shop-4f1c2b3a-0123456789ab.tar", shipped);
        Assert.Equal(4096, _server.Templates[shipped]);
        Assert.Contains("POST nodes/pve/storage/local/upload", _server.Calls);
        // As pveproxy reads it: the boundary unquoted, the length first, and each part with its Content-Disposition alone (a
        // part whose first header is another is dropped there), its name and the file's quoted (no filename*).
        Assert.Equal(4, _server.UploadHeaders.Count);
        Assert.Matches("^multipart/form-data; boundary=gitberth[0-9a-f]{32}$", _server.UploadHeaders[0]);
        Assert.Matches("^Content-Length: [0-9]+$", _server.UploadHeaders[1]);
        Assert.True(long.Parse(_server.UploadHeaders[1]["Content-Length: ".Length..], System.Globalization.CultureInfo.InvariantCulture) > 4096);
        Assert.Equal(["Content-Disposition: form-data; name=\"content\"", "Content-Disposition: form-data; name=\"filename\"; filename=\"gitberth-shop-4f1c2b3a-0123456789ab.tar\""],
            _server.UploadHeaders[2..]);
        // There already: nothing is sent again.
        Assert.Equal(shipped, await Deploys.ShipAsync(Shop, _archive, file));
        Assert.Single(_server.Calls, c => c == "POST nodes/pve/storage/local/upload");

        // Another app's name, or another Gitberth's, is refused.
        await Assert.ThrowsAsync<EngineException>(() => Deploys.ShipAsync(Shop, _archive, "gitberth-other-4f1c2b3a-0123456789ab.tar"));
        await Assert.ThrowsAsync<EngineException>(() => Deploys.ShipAsync(Shop, _archive, "gitberth-shop-99999999-0123456789ab.tar"));
        await Assert.ThrowsAsync<EngineException>(() => Deploys.ShipAsync(Shop, _archive, "../gitberth-shop-4f1c2b3a-x.tar"));
    }

    [Fact]
    public async Task Only_the_apps_own_templates_are_listed_and_deleted()
    {
        _server.Templates["local:vztmpl/gitberth-shop-4f1c2b3a-aaaaaaaaaaaa.tar"] = 1;
        _server.Templates["local:vztmpl/gitberth-shop-4f1c2b3a-bbbbbbbbbbbb.tar"] = 1;
        // Another Gitberth's app of the same slug, another app of this one, and the owner's own template.
        _server.Templates["local:vztmpl/gitberth-shop-99999999-aaaaaaaaaaaa.tar"] = 1;
        _server.Templates["local:vztmpl/gitberth-shopping-4f1c2b3a-aaaaaaaaaaaa.tar"] = 1;
        _server.Templates["local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst"] = 1;

        Assert.Equal(["local:vztmpl/gitberth-shop-4f1c2b3a-aaaaaaaaaaaa.tar", "local:vztmpl/gitberth-shop-4f1c2b3a-bbbbbbbbbbbb.tar"], await Deploys.TemplatesAsync(Shop));

        await Deploys.DeleteTemplateAsync(Shop, "local:vztmpl/gitberth-shop-4f1c2b3a-aaaaaaaaaaaa.tar");
        foreach (var theirs in new[] { "local:vztmpl/gitberth-shop-99999999-aaaaaaaaaaaa.tar", "local:vztmpl/gitberth-shopping-4f1c2b3a-aaaaaaaaaaaa.tar", "local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst" })
            Assert.Equal(403, (await Assert.ThrowsAsync<EngineException>(() => Deploys.DeleteTemplateAsync(Shop, theirs))).Status);

        Assert.Equal(4, _server.Templates.Count);
        Assert.DoesNotContain("local:vztmpl/gitberth-shop-4f1c2b3a-aaaaaaaaaaaa.tar", _server.Templates.Keys);
    }

    [Fact]
    public void A_variable_proxmox_would_change_or_refuse_is_named_never_said()
    {
        Assert.Null(Deploys.EnvProblem("GREETING", "say \"hi\", it's $5 #1; a=b\tc"));
        Assert.Null(Deploys.EnvProblem("EMPTY", ""));
        Assert.Null(Deploys.EnvProblem("LEAD", " lead"));
        Assert.Equal("its value has a line break or another control character, which Proxmox refuses", Deploys.EnvProblem("NL", "a\nb"));
        Assert.Equal("its value has a line break or another control character, which Proxmox refuses", Deploys.EnvProblem("CR", "a\rb"));
        Assert.Equal("its value has a line break or another control character, which Proxmox refuses", Deploys.EnvProblem("DEL", "a\u007fb"));
        Assert.Equal("its value has a character outside ASCII, which Proxmox doesn't keep as it is", Deploys.EnvProblem("UTF", "héllo"));
        Assert.Equal("its value ends with a space or a tab, which Proxmox drops", Deploys.EnvProblem("TRAIL", "trail "));
        Assert.Equal("its value ends with a space or a tab, which Proxmox drops", Deploys.EnvProblem("TRAIL", "trail\t"));
        Assert.StartsWith("its name isn't one Proxmox can keep", Deploys.EnvProblem("A=B", "x"));
        Assert.StartsWith("its name isn't one Proxmox can keep", Deploys.EnvProblem("", "x"));
        Assert.StartsWith("its name isn't one Proxmox can keep", Deploys.EnvProblem("A B", "x"));
        Assert.Equal("A=1\0B=2", ProxmoxEnv.Encode(["A=1", "B=2"]));
    }

    [Fact]
    public async Task Its_inspect_lists_the_containers_volumes_as_dockers_mounts()
    {
        await MadeAsync(Spec("gb-shop", volumes: [new NewVolume("/data", false, 1), new NewVolume("/etc/app", true, 1)]));

        var inspect = await _engine.Api.InspectContainerAsync("gb-shop");

        var mounts = Assert.IsType<JsonArray>(inspect!["Mounts"]);
        Assert.Equal(
            [("volume", "local-lvm:vm-9000-disk-1", "/data", true), ("volume", "local-lvm:vm-9000-disk-2", "/etc/app", false)],
            mounts.Select(m => ((string)m!["Type"]!, (string)m["Name"]!, (string)m["Destination"]!, (bool)m["RW"]!)));
    }

    [Fact]
    public async Task No_container_of_the_app_is_made_beside_another_with_its_card_nor_started_beside_one_that_runs_with_it()
    {
        // One of the app's own, outside its range now (the range changed), still running with the app's card.
        _server.App(120, "gb-shop", running: true, notes: Notes(Install, 7)).Config["net0"] =
            "name=eth0,bridge=vmbr0,host-managed=1,hwaddr=BC:24:11:0A:0B:0C,ip=dhcp,type=veth";
        _server.Templates[Template] = 4096;

        var beside = await Assert.ThrowsAsync<EngineException>(() => Deploys.CreateAsync(Shop, Spec("gb-shop")));

        Assert.Equal(409, beside.Status);
        Assert.Contains("120", beside.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("POST nodes/pve/lxc", _server.Calls);

        // Two of the app's own with its card (the one that runs and the next): the second isn't started while the first runs.
        _server.Guests.Remove(120);
        var running = await Deploys.CreateAsync(Shop, Spec("gb-shop"));
        var next = await Deploys.CreateAsync(Shop, Spec());
        await Deploys.StartAsync(Shop, running.Vmid);

        var twin = await Assert.ThrowsAsync<EngineException>(() => Deploys.StartAsync(Shop, next.Vmid));

        Assert.Equal(409, twin.Status);
        Assert.Contains(running.Vmid.ToString(System.Globalization.CultureInfo.InvariantCulture), twin.Message, StringComparison.Ordinal);
        Assert.False(_server.Guests[next.Vmid].Running);
        Assert.DoesNotContain($"POST nodes/pve/lxc/{next.Vmid}/status/start", _server.Calls);
        // Once that one stops, it starts.
        await Deploys.StopAsync(Shop, running.Vmid, 0);
        await Deploys.StartAsync(Shop, next.Vmid);
        Assert.True(_server.Guests[next.Vmid].Running);
    }
}
