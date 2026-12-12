using System.Globalization;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Tests.Engines.Proxmox;

namespace Gitberth.Tests.Engines;

/// <summary>
/// An app's container on a server swapped for a new one (<see cref="ServerSwap"/>), over a stand-in Proxmox server and its
/// real deploys face: the order of the steps (the new one made beside the old, the old stopped cleanly, the volumes moved,
/// the names swapped, the new one started and checked, the one before the one before destroyed), the way back when the
/// new one fails or a step fails, what a crash at each point leaves and how the next look settles it, an app's first
/// container, and its removal. The app's data is always in exactly one of its containers.
/// </summary>
public sealed class ServerSwapTests : IDisposable
{
    private const string Install = "4f1c2b3a-0000-4000-8000-00000000abcd";
    private static readonly ServerAppRef Shop = new(7, "shop", Install);

    private readonly ProxmoxStandIn _server = new();
    private readonly ProxmoxEngine _engine;
    private readonly HashSet<int> _succeeded = [];
    private readonly List<string> _said = [];

    public ServerSwapTests()
    {
        _engine = _server.Engine();
        ((ProxmoxDeploys)_engine.Deploys).LeftoverWaits = [];
    }

    public void Dispose() => _engine.Dispose();

    private IEngineDeploys Deploys => _engine.Deploys;

    private ServerSwap Swap => new(Deploys, Shop, (id, _) => Task.FromResult(_succeeded.Contains(id)), s => _said.Add("step: " + s), l => _said.Add(l));

    private static string TemplateOf(int deployment) => $"local:vztmpl/gitberth-shop-4f1c2b3a-{deployment.ToString("D12", CultureInfo.InvariantCulture)}.tar";

    private static ServerContainerSpec Spec(int deployment, string name = "gb-shop--next", params string[] volumes) =>
        new(name, TemplateOf(deployment), "BC:24:11:0A:0B:0C", ["GITBERTH_AGENT_KEY=" + new string('a', 64)],
            new Dictionary<string, string> { [ServerNames.DeploymentLabel] = deployment.ToString(CultureInfo.InvariantCulture), [ServerNames.TemplateLabel] = TemplateOf(deployment) },
            [(8080, "tcp")], "gitberth/shop:" + deployment.ToString(CultureInfo.InvariantCulture), 2, 256, null, [.. volumes.Select(v => new NewVolume(v, false, 1))], [], "Shop.");

    // One of the app's containers as an earlier deploy left it.
    private async Task<ServerContainer> ExistingAsync(string name, int deployment, bool running, params string[] volumes)
    {
        _server.Templates[TemplateOf(deployment)] = 1;
        var made = await Deploys.CreateAsync(Shop, Spec(deployment, name, volumes));
        if (running) await Deploys.StartAsync(Shop, made.Vmid);
        _succeeded.Add(deployment);
        return made;
    }

    // What changed on the server from here on (its tasks and PUTs), in order.
    private Func<List<string>> ChangesFromNow()
    {
        var from = _server.CallsNow.Count;
        return () => [.. _server.CallsNow.Skip(from).Where(c => !c.StartsWith("GET ", StringComparison.Ordinal))];
    }

    private static Func<ServerContainer, CancellationToken, Task<ServerCheck>> Check(string? failure = null) =>
        (_, _) => Task.FromResult(new ServerCheck(failure, failure is null ? DateTime.UtcNow : null));

    private async Task<Dictionary<string, ServerContainer>> ByNameAsync() => (await Deploys.ContainersAsync(Shop)).ToDictionary(c => c.Name);

    [Fact]
    public async Task A_swap_makes_the_new_one_first_then_stops_the_old_moves_its_volumes_swaps_names_starts_and_checks_it()
    {
        var current = await ExistingAsync("gb-shop", 40, running: true, "/data");
        var previous = await ExistingAsync("gb-shop--prev", 39, running: false);
        _server.Templates[TemplateOf(41)] = 1;
        var changes = ChangesFromNow();
        var stops = new List<string>();

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], stopTimeout: 25, Check(),
            beforeStop: () => { stops.Add("down page"); return Task.FromResult(true); },
            afterSwap: running => { stops.Add($"back ({running})"); return Task.CompletedTask; });

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.NotNull(result.Downtime);
        Assert.Equal(
        [
            "POST nodes/pve/lxc", "PUT nodes/pve/lxc/9002/config",
            // The one before the one before steps aside while the swap runs.
            "PUT nodes/pve/lxc/9001/config",
            "POST nodes/pve/lxc/9000/status/shutdown", "POST nodes/pve/lxc/9000/move_volume",
            "PUT nodes/pve/lxc/9000/config", "PUT nodes/pve/lxc/9002/config",
            "POST nodes/pve/lxc/9002/status/start",
            // It works: the one before the one before goes, and so does its template.
            "DELETE nodes/pve/lxc/9001?purge=1",
            $"DELETE nodes/pve/storage/local/content/{TemplateOf(39)}",
        ], changes());
        Assert.Equal(["down page", "back (True)"], stops);
        // A clean shutdown, waited for as long as the app's stop timeout.
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "25", ["forceStop"] = "1" },
            _server.Forms.Last(f => f.Call == "POST nodes/pve/lxc/9000/status/shutdown").Form);
        // The new one gets no new volume: the old one's moves to it.
        Assert.False(_server.Forms.Single(f => f.Call == "PUT nodes/pve/lxc/9002/config" && f.Form.ContainsKey("env")).Form.ContainsKey("mp0"));

        var after = await ByNameAsync();
        Assert.Equal([("gb-shop", 9002, true), ("gb-shop--prev", 9000, false)], after.Values.OrderBy(c => c.Name).Select(c => (c.Name, c.Vmid, c.Running)));
        Assert.Equal("/data", Assert.Single(after["gb-shop"].Volumes).Path);
        Assert.Empty(after["gb-shop--prev"].Volumes);
        // The one that runs starts at boot; the one before doesn't (the same card would come up twice).
        Assert.Equal(1, (int)_server.Guests[9002].Config["onboot"]!);
        Assert.Equal(0, (int)_server.Guests[9000].Config["onboot"]!);
        Assert.Equal([TemplateOf(40), TemplateOf(41)], _server.Templates.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(previous.Vmid, 9001);
        Assert.Equal(current.Vmid, 9000);
        Assert.Contains(_said, s => s.StartsWith("The app was down for ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_one_that_fails_its_checks_is_taken_back_and_the_old_one_runs_again_with_its_volumes()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 39, running: false);
        _server.Templates[TemplateOf(41)] = 1;
        var changes = ChangesFromNow();
        bool? back = null;

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], stopTimeout: 10, Check("It didn't open port 8080."),
            beforeStop: () => Task.FromResult(true), afterSwap: running => { back = running; return Task.CompletedTask; });

        Assert.False(result.Ok);
        Assert.True(result.RolledBack);
        Assert.Equal("It didn't open port 8080.", result.Error);
        Assert.Equal(
        [
            "POST nodes/pve/lxc", "PUT nodes/pve/lxc/9002/config", "PUT nodes/pve/lxc/9001/config",
            "POST nodes/pve/lxc/9000/status/shutdown", "POST nodes/pve/lxc/9000/move_volume",
            "PUT nodes/pve/lxc/9000/config", "PUT nodes/pve/lxc/9002/config", "POST nodes/pve/lxc/9002/status/start",
            // Back: the new one stops cleanly, gives the volume back, and both names go back; it goes, and so does its template.
            "POST nodes/pve/lxc/9002/status/shutdown", "POST nodes/pve/lxc/9002/move_volume",
            "PUT nodes/pve/lxc/9002/config", "PUT nodes/pve/lxc/9000/config", "DELETE nodes/pve/lxc/9002?purge=1",
            "PUT nodes/pve/lxc/9001/config",
            "POST nodes/pve/lxc/9000/status/start",
            $"DELETE nodes/pve/storage/local/content/{TemplateOf(41)}",
        ], changes());
        Assert.True(back);
        var after = await ByNameAsync();
        Assert.Equal([("gb-shop", 9000, true), ("gb-shop--prev", 9001, false)], after.Values.OrderBy(c => c.Name).Select(c => (c.Name, c.Vmid, c.Running)));
        Assert.Equal("/data", Assert.Single(after["gb-shop"].Volumes).Path);
        Assert.Equal(1, (int)_server.Guests[9000].Config["onboot"]!);
        Assert.Equal([TemplateOf(39), TemplateOf(40)], _server.Templates.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_step_the_server_refuses_mid_swap_is_undone_as_a_crashs_would_be()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data", "/cache");
        _server.Templates[TemplateOf(41)] = 1;
        // The second volume's move fails.
        var moves = 0;
        _server.Answer = (request, call) => call == "POST nodes/pve/lxc/9000/move_volume" && ++moves == 2
            ? ProxmoxStandIn.Fail(System.Net.HttpStatusCode.InternalServerError, "lvrename failed: device busy")
            : null;

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8), new NewVolume("/cache", false, 8)], 10, Check());

        Assert.False(result.Ok);
        Assert.True(result.RolledBack);
        Assert.Contains("device busy", result.Error);
        var after = await ByNameAsync();
        var shop = Assert.Single(after.Values);
        Assert.Equal(("gb-shop", 9000, true), (shop.Name, shop.Vmid, shop.Running));
        Assert.Equal(["/cache", "/data"], shop.Volumes.Select(v => v.Path).Order(StringComparer.Ordinal));
        Assert.Contains("A deploy was cut short before its new container 9001 took over: gb-shop gets the app's volumes back, and the new one goes.", _said);
    }

    [Fact]
    public async Task A_new_one_that_works_stays_even_when_what_is_left_to_tidy_fails_which_the_next_deploy_finishes()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 39, running: false);
        _server.Templates[TemplateOf(41)] = 1;
        // One of the app's templates no container uses any more.
        _server.Templates[TemplateOf(38)] = 1;
        // The server refuses to destroy the one before the one before, and to delete templates.
        _server.Answer = (_, call) => call == "DELETE nodes/pve/lxc/9001?purge=1" || call.StartsWith("DELETE nodes/pve/storage/", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(System.Net.HttpStatusCode.InternalServerError, "storage is busy")
            : null;

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check());

        Assert.True(result.Ok);
        Assert.Contains(_said, s => s.StartsWith("warning: the container before the previous one (9001) couldn't be destroyed yet: storage is busy", StringComparison.Ordinal));
        Assert.Contains(_said, s => s.StartsWith("warning: the app's older templates couldn't be deleted yet:", StringComparison.Ordinal));
        _succeeded.Add(41);
        var after = await ByNameAsync();
        Assert.Equal((9002, true), (after["gb-shop"].Vmid, after["gb-shop"].Running));
        Assert.Equal(9001, after["gb-shop--old"].Vmid);

        // The next look finishes it.
        _server.Answer = null;
        await Swap.SettleAsync();
        Assert.Equal(["gb-shop", "gb-shop--prev"], (await ByNameAsync()).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_apps_first_container_takes_its_name_and_new_volumes_and_starts_at_boot_once_it_works()
    {
        _server.Templates[TemplateOf(41)] = 1;
        var changes = ChangesFromNow();

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check());

        Assert.True(result.Ok);
        Assert.Equal(["POST nodes/pve/lxc", "PUT nodes/pve/lxc/9000/config", "POST nodes/pve/lxc/9000/status/start", "PUT nodes/pve/lxc/9000/config"], changes());
        Assert.Equal("gb-shop", _server.Forms.First(f => f.Call == "POST nodes/pve/lxc").Form["hostname"]);
        Assert.Equal("local-lvm:8,mp=/data", _server.Forms.First(f => f.Call == "PUT nodes/pve/lxc/9000/config").Form["mp0"]);
        Assert.Equal(1, (int)_server.Guests[9000].Config["onboot"]!);
        Assert.True(_server.Guests[9000].Running);
    }

    [Fact]
    public async Task An_apps_first_container_that_fails_stays_stopped_with_its_volumes_and_the_next_deploy_takes_them()
    {
        _server.Templates[TemplateOf(41)] = 1;

        var failed = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check("It exited."));

        Assert.False(failed.Ok);
        Assert.False(failed.RolledBack);
        Assert.Equal(("gb-shop", false), (failed.Container!.Name, _server.Guests[9000].Running));
        Assert.Contains("It stays on Rack, stopped, with its volumes: the next deploy takes the app's data from it.", _said);
        Assert.Contains("local-lvm:vm-9000-disk-1", _server.Disks);

        // The next deploy moves its volume to the new one; the one that never worked is no way back, so it goes.
        _server.Templates[TemplateOf(42)] = 1;
        var next = await Swap.RunAsync(Spec(42), [new NewVolume("/data", false, 8)], 10, Check());

        Assert.True(next.Ok);
        var after = await ByNameAsync();
        Assert.Equal("local-lvm:vm-9001-disk-1", Assert.Single(after["gb-shop"].Volumes).Volume);
        Assert.Equal(["gb-shop"], after.Keys);
        Assert.False(_server.Guests.ContainsKey(9000));
    }

    // ---- M6a3: nothing that never worked is a way back ----

    [Fact]
    public async Task A_deploy_that_fails_after_a_first_container_that_never_worked_keeps_its_own_stopped_with_the_volumes_and_starts_nothing()
    {
        _server.Templates[TemplateOf(41)] = 1;
        var first = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check("It exited."));
        Assert.False(first.Ok);
        _server.Templates[TemplateOf(42)] = 1;
        var changes = ChangesFromNow();

        var second = await Swap.RunAsync(Spec(42), [new NewVolume("/data", false, 8)], 10, Check("It exited again."));

        Assert.False(second.Ok);
        Assert.False(second.RolledBack);
        Assert.Equal("It exited again.", second.Error);
        // The first container, which never worked, is never started again; the new one has the app's name and its data, stopped.
        Assert.DoesNotContain("POST nodes/pve/lxc/9000/status/start", changes());
        var after = await ByNameAsync();
        Assert.Equal(["gb-shop"], after.Keys);
        Assert.Equal((9001, false, "/data"), (after["gb-shop"].Vmid, after["gb-shop"].Running, Assert.Single(after["gb-shop"].Volumes).Path));
        Assert.Equal(0, (int)_server.Guests[9001].Config["onboot"]!);
        Assert.Equal((9001, false), (second.Container!.Vmid, second.Container.Running));
        Assert.Contains("It stays on Rack, stopped, with its volumes: the next deploy takes the app's data from it.", _said);
    }

    [Fact]
    public async Task A_step_that_fails_mid_swap_after_a_first_container_that_never_worked_gives_it_the_volumes_back_but_never_starts_it()
    {
        _server.Templates[TemplateOf(41)] = 1;
        await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check("It exited."));
        _server.Templates[TemplateOf(42)] = 1;
        // The volume's move is refused: the swap is undone as a crash's would be.
        _server.Answer = (request, call) => call == "POST nodes/pve/lxc/9000/move_volume"
            ? ProxmoxStandIn.Fail(System.Net.HttpStatusCode.InternalServerError, "lvrename failed: device busy")
            : null;
        var changes = ChangesFromNow();

        var second = await Swap.RunAsync(Spec(42), [new NewVolume("/data", false, 8)], 10, Check());

        Assert.False(second.Ok);
        Assert.False(second.RolledBack);
        Assert.DoesNotContain("POST nodes/pve/lxc/9000/status/start", changes());
        var after = await ByNameAsync();
        Assert.Equal(["gb-shop"], after.Keys);
        Assert.Equal((9000, false, "/data"), (after["gb-shop"].Vmid, after["gb-shop"].Running, Assert.Single(after["gb-shop"].Volumes).Path));
        Assert.Equal(0, (int)_server.Guests[9000].Config["onboot"]!);
    }

    [Fact]
    public async Task A_cut_short_swap_whose_one_before_never_worked_keeps_the_new_one_and_the_one_before_goes()
    {
        // Deploy 41 (the app's first) failed its checks; deploy 42's swap was cut short after the renames.
        await ExistingAsync("gb-shop", 42, running: false, "/data");
        _succeeded.Remove(42);
        await ExistingAsync("gb-shop--prev", 41, running: false);
        _succeeded.Remove(41);
        var changes = ChangesFromNow();

        var settled = await Swap.SettleAsync();

        Assert.Equal((9000, false), (settled.Current!.Vmid, settled.Current.Running));
        Assert.Null(settled.Previous);
        Assert.Equal(["gb-shop"], (await ByNameAsync()).Keys);
        Assert.DoesNotContain(changes(), c => c.Contains("/status/start", StringComparison.Ordinal));
        Assert.Contains(_said, s => s.Contains("never worked either, so there's nothing to go back to", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_crash_before_the_old_one_stopped_leaves_it_running_and_the_new_one_goes()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        await ExistingAsync("gb-shop--next", 41, running: false);

        var settled = await Swap.SettleAsync();

        Assert.Equal((9000, true), (settled.Current!.Vmid, settled.Current.Running));
        Assert.Null(settled.Previous);
        Assert.False(_server.Guests.ContainsKey(9001));
        Assert.True(_server.Guests[9000].Running);
        Assert.DoesNotContain(_server.Calls, c => c.Contains("9000/status", StringComparison.Ordinal) && c.StartsWith("POST", StringComparison.Ordinal) && !c.EndsWith("start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_crash_mid_move_gives_the_moved_volumes_back_to_the_old_one()
    {
        var old = await ExistingAsync("gb-shop", 40, running: false, "/data", "/cache");
        var next = await ExistingAsync("gb-shop--next", 41, running: false);
        await ExistingAsync("gb-shop--old", 39, running: false);
        // One of the two volumes had moved.
        await Deploys.MoveVolumeAsync(Shop, old.Vmid, "mp0", next.Vmid);

        var settled = await Swap.SettleAsync();

        Assert.Equal(["/cache", "/data"], settled.Current!.Volumes.Select(v => v.Path).Order(StringComparer.Ordinal));
        var after = await ByNameAsync();
        Assert.Equal(["gb-shop", "gb-shop--prev"], after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(9000, after["gb-shop"].Vmid);
        Assert.Equal(9002, after["gb-shop--prev"].Vmid);
        Assert.False(after["gb-shop"].Running);
    }

    [Fact]
    public async Task A_crash_between_the_two_renames_puts_the_old_one_back_under_the_apps_name()
    {
        // The old one was renamed --prev and holds nothing; the new one, still --next, has its volume; the one before is --old.
        var next = await ExistingAsync("gb-shop--next", 41, running: false, "/data");
        await ExistingAsync("gb-shop--prev", 40, running: false);
        await ExistingAsync("gb-shop--old", 39, running: false);

        var settled = await Swap.SettleAsync();

        var after = await ByNameAsync();
        Assert.Equal(["gb-shop", "gb-shop--prev"], after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((9001, "/data"), (after["gb-shop"].Vmid, Assert.Single(after["gb-shop"].Volumes).Path));
        Assert.Equal(9002, after["gb-shop--prev"].Vmid);
        Assert.False(_server.Guests.ContainsKey(next.Vmid));
        Assert.Equal(9001, settled.Current!.Vmid);
        Assert.Equal(9002, settled.Previous!.Vmid);
    }

    [Fact]
    public async Task A_crash_after_the_renames_before_the_deploy_said_it_works_goes_back_to_the_one_before()
    {
        // The new one has the app's name and its volume; its deploy never recorded success.
        await ExistingAsync("gb-shop", 41, running: true, "/data");
        _succeeded.Remove(41);
        await ExistingAsync("gb-shop--prev", 40, running: false);
        await ExistingAsync("gb-shop--old", 39, running: false);

        var settled = await Swap.SettleAsync();

        var after = await ByNameAsync();
        Assert.Equal([("gb-shop", 9001), ("gb-shop--prev", 9002)], after.Values.OrderBy(c => c.Name).Select(c => (c.Name, c.Vmid)));
        Assert.Equal("/data", Assert.Single(after["gb-shop"].Volumes).Path);
        Assert.False(_server.Guests.ContainsKey(9000));
        Assert.Contains("Deploy #41 didn't finish, and its container 9000 was never found to work: 9001 gets the app's name and volumes back.", _said);
        // Nothing is started: whether the app should run is the caller's to say.
        Assert.False(settled.Current!.Running);
    }

    [Fact]
    public async Task A_settled_app_is_left_as_it_is()
    {
        await ExistingAsync("gb-shop", 41, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 40, running: false);
        var changes = ChangesFromNow();

        var settled = await Swap.SettleAsync();

        Assert.Empty(changes());
        Assert.Equal((9000, 9001), (settled.Current!.Vmid, settled.Previous!.Vmid));
    }

    [Fact]
    public async Task A_first_deploy_cut_short_keeps_its_container_and_volumes_under_the_apps_name()
    {
        await ExistingAsync("gb-shop--next", 41, running: true, "/data");

        var settled = await Swap.SettleAsync();

        Assert.Equal(("gb-shop", false, "/data"), (settled.Current!.Name, _server.Guests[9000].Running, Assert.Single(settled.Current.Volumes).Path));
    }

    [Fact]
    public async Task Another_of_the_apps_containers_goes_unless_it_holds_volumes_which_is_said()
    {
        await ExistingAsync("gb-shop", 41, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 40, running: false);
        await ExistingAsync("gb-shop--old", 39, running: false);
        // One of the app's under a name Gitberth doesn't give (made by hand, its labels copied), with a volume.
        var stray = _server.App(9003, "gb-shop--stray", running: false, notes: ProxmoxNotes.Write("By hand.", "x", ServerNames.LabelsOf(Shop), []));
        stray.Config["mp0"] = "local-lvm:vm-9003-disk-1,mp=/stray,size=1G";
        _server.Disks.Add("local-lvm:vm-9003-disk-1");

        await Swap.SettleAsync();

        var after = await ByNameAsync();
        Assert.Equal(["gb-shop", "gb-shop--prev", "gb-shop--stray"], after.Keys.Order(StringComparer.Ordinal));
        Assert.Contains(_said, s => s.StartsWith("warning: 9003 (gb-shop--stray) is shop's and holds volumes (/stray)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removing_the_app_destroys_its_containers_with_their_volumes_and_its_templates_and_nothing_else()
    {
        await ExistingAsync("gb-shop", 41, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 40, running: false);
        _server.App(9050, "gb-shop", running: true, notes: null);
        _server.Templates["local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst"] = 1;

        var gone = await Swap.RemoveAsync();

        Assert.Equal(
        [
            "container 9000 (gb-shop) with its volumes at /data", "container 9001 (gb-shop--prev)", $"template {TemplateOf(40)}", $"template {TemplateOf(41)}",
        ], gone);
        Assert.Equal([9050], _server.Guests.Keys);
        Assert.True(_server.Guests[9050].Running);
        Assert.Equal(["local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst"], _server.Templates.Keys);
        Assert.DoesNotContain(_server.Disks, d => d.Contains("vm-9000-", StringComparison.Ordinal) || d.Contains("vm-9001-", StringComparison.Ordinal));
    }

    // ---- What an independent review found (M4b) ----

    [Fact]
    public async Task A_volume_the_app_got_after_its_first_deploy_is_made_on_the_new_container_and_moves_with_the_app_from_then_on()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        _server.Templates[TemplateOf(41)] = 1;
        NewVolume[] volumes = [new("/data", false, 8), new("/uploads", false, 8)];

        var result = await Swap.RunAsync(Spec(41), volumes, 10, Check());

        Assert.True(result.Ok, result.Error);
        var after = await ByNameAsync();
        Assert.Equal(["/data", "/uploads"], after["gb-shop"].Volumes.Select(v => v.Path).Order(StringComparer.Ordinal));
        Assert.Empty(after["gb-shop--prev"].Volumes);

        // The next deploy moves both.
        _succeeded.Add(41);
        _server.Templates[TemplateOf(42)] = 1;
        var next = await Swap.RunAsync(Spec(42), volumes, 10, Check());

        Assert.True(next.Ok, next.Error);
        after = await ByNameAsync();
        Assert.Equal(["/data", "/uploads"], after["gb-shop"].Volumes.Select(v => v.Path).Order(StringComparer.Ordinal));
        Assert.Equal(9002, after["gb-shop"].Vmid);
        Assert.Empty(after["gb-shop--prev"].Volumes);
    }

    [Fact]
    public async Task A_volume_that_went_from_the_apps_settings_moved_to_another_path_or_changed_its_read_only_is_refused_before_anything_is_made()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        _server.Templates[TemplateOf(41)] = 1;
        var changes = ChangesFromNow();

        var moved = await Swap.RunAsync(Spec(41), [new NewVolume("/srv/data", false, 8)], 10, Check());
        var gone = await Swap.RunAsync(Spec(41), [], 10, Check());
        var readOnly = await Swap.RunAsync(Spec(41), [new NewVolume("/data", true, 8)], 10, Check());

        foreach (var refused in new[] { moved, gone, readOnly })
        {
            Assert.False(refused.Ok);
            Assert.False(refused.RolledBack);
            Assert.Contains("/data", refused.Error, StringComparison.Ordinal);
        }
        // Nothing was made or stopped: the app runs as it did, with its data.
        Assert.DoesNotContain(changes(), c => c.StartsWith("POST", StringComparison.Ordinal) || c.StartsWith("PUT", StringComparison.Ordinal));
        var shop = Assert.Single((await ByNameAsync()).Values);
        Assert.Equal((9000, true, "/data"), (shop.Vmid, shop.Running, Assert.Single(shop.Volumes).Path));
    }

    [Fact]
    public async Task A_container_of_the_app_renamed_on_the_server_is_said_and_no_second_one_with_its_card_is_made()
    {
        // Its container, renamed by hand (its labels still say it's the app's), with its data.
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        _server.Guests[9000].Config["hostname"] = "shop-old";
        _server.Templates[TemplateOf(41)] = 1;
        var changes = ChangesFromNow();

        var withData = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check());

        Assert.False(withData.Ok);
        Assert.Equal("shop's data is in its container 9000 on Rack, which is called shop-old there, not gb-shop: rename it back to gb-shop there, then deploy again.",
            withData.Error);
        Assert.DoesNotContain(changes(), c => c.StartsWith("POST", StringComparison.Ordinal));
        Assert.Equal([9000], _server.Guests.Keys);
        Assert.True(_server.Guests[9000].Running);

        // One without volumes that runs: left running too, never destroyed.
        _server.Guests.Clear();
        await ExistingAsync("gb-shop", 40, running: true);
        _server.Guests[9000].Config["hostname"] = "shop-old";

        var running = await Swap.RunAsync(Spec(41), [], 10, Check());

        Assert.False(running.Ok);
        Assert.Equal("shop's container 9000 runs on Rack as shop-old, not gb-shop: rename it back to gb-shop there, or stop it, then deploy again.", running.Error);
        Assert.Equal([9000], _server.Guests.Keys);
        Assert.True(_server.Guests[9000].Running);
    }

    [Fact]
    public async Task A_failure_of_any_kind_mid_swap_puts_the_old_one_back_and_ends_what_was_done_before_the_stop()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        _server.Templates[TemplateOf(41)] = 1;
        // The engine is let go of mid-swap (its server's row changed in Settings › Engines): the move never answers.
        _server.Answer = (_, call) => call == "POST nodes/pve/lxc/9000/move_volume" ? throw new ObjectDisposedException("System.Net.Http.HttpClient") : null;
        bool? back = null;

        var result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check(),
            beforeStop: () => Task.FromResult(true), afterSwap: running => { back = running; return Task.CompletedTask; });

        Assert.False(result.Ok);
        Assert.True(result.RolledBack);
        Assert.True(back);
        var shop = Assert.Single((await ByNameAsync()).Values);
        Assert.Equal(("gb-shop", 9000, true, "/data"), (shop.Name, shop.Vmid, shop.Running, Assert.Single(shop.Volumes).Path));
    }

    [Fact]
    public async Task The_container_whose_swap_is_undone_gets_a_clean_shutdown_before_its_volumes_go_back()
    {
        // A crash after the renames: the new one runs under the app's name with its volume; its deploy never said it works.
        await ExistingAsync("gb-shop", 41, running: true, "/data");
        _succeeded.Remove(41);
        await ExistingAsync("gb-shop--prev", 40, running: false);

        await Swap.SettleAsync();

        Assert.DoesNotContain("POST nodes/pve/lxc/9000/status/stop", _server.Calls);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "10", ["forceStop"] = "1" },
            _server.Forms.Last(f => f.Call == "POST nodes/pve/lxc/9000/status/shutdown").Form);
        Assert.Equal((9001, "/data"), ((await ByNameAsync())["gb-shop"].Vmid, Assert.Single((await ByNameAsync())["gb-shop"].Volumes).Path));
    }

    [Fact]
    public async Task A_cancel_while_the_new_container_is_made_leaves_the_running_one_untouched_and_the_new_one_goes()
    {
        await ExistingAsync("gb-shop", 40, running: true, "/data");
        await ExistingAsync("gb-shop--prev", 39, running: false);
        _server.Templates[TemplateOf(41)] = 1;
        using var cancel = new CancellationTokenSource();
        _server.Answer = (_, call) =>
        {
            if (call == "POST nodes/pve/lxc") cancel.Cancel();
            return null;
        };
        var changes = ChangesFromNow();

        ServerSwapResult? result = null;
        try
        {
            result = await Swap.RunAsync(Spec(41), [new NewVolume("/data", false, 8)], 10, Check(), ct: cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // Cut short in the create itself: as good as a result that says so.
        }

        Assert.True(result is null or { Ok: false, Cancelled: true });
        Assert.DoesNotContain(changes(), c => c.Contains("/status/", StringComparison.Ordinal) || c.Contains("move_volume", StringComparison.Ordinal));
        Assert.True(_server.Guests[9000].Running);
        var after = await ByNameAsync();
        Assert.Equal(["gb-shop", "gb-shop--prev"], after.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((9000, "/data"), (after["gb-shop"].Vmid, Assert.Single(after["gb-shop"].Volumes).Path));
    }
}
