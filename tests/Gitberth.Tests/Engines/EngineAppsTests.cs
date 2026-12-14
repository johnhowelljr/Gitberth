using System.Net;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Engines;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Another engine's containers (a Proxmox server's) as apps in the catalogue, on CT 101's rig with the stand-in server
/// added: keyed &lt;engine&gt;~&lt;name&gt; beside this host's apps (a container of the same name on each stays two apps), only
/// for the screens that ask (every other list and lookup sees this host's alone, and asks nothing of the server), read
/// through their own engine with what it knows of them; and a server that's down, refuses its token or is slow never
/// breaks or holds up the list.
/// </summary>
public sealed class EngineAppsTests
{
    private const string Lan = "10.1.1.80";

    // A container Gitberth made from an image, with its notes block naming the image and the port its app listens on.
    internal const string ShopNotes = "Made by Gitberth.\n\n```gitberth\n{\"Image\":\"nginx:1.29-alpine\",\"ExposedPorts\":{\"8080/tcp\":{}}}\n```\n";

    // The rig with the stand-in server added as pve-1 ("Rack"): shop (an app container, port 8080), postgres (a system
    // container named as this host's own postgres is) and cache (stopped).
    internal static async Task<AppsRig> WithServerAsync()
    {
        var rig = new AppsRig();
        rig.Proxmox.App(101, "shop", notes: ShopNotes);
        rig.Proxmox.System(102, "postgres");
        rig.Proxmox.App(103, "cache", running: false);
        await rig.AddServerAsync();
        return rig;
    }

    [Fact]
    public async Task Another_engines_containers_are_apps_in_the_same_list_keyed_by_their_engine_and_name()
    {
        using var rig = await WithServerAsync();

        var list = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);

        var keys = list.Apps.Select(a => a.Key).ToList();
        Assert.Contains("postgres", keys);
        Assert.Contains("pve-1~postgres", keys);
        Assert.Contains("pve-1~shop", keys);
        Assert.Contains("pve-1~cache", keys);
        Assert.Empty(list.EngineProblems);
        // The same list, by title: the server's containers among this host's apps, not after them.
        Assert.Equal(list.Apps.OrderBy(a => a.Pinned ? 0 : 1).ThenBy(a => a.Title, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key), keys);

        var shop = list.Apps.Single(a => a.Key == "pve-1~shop");
        Assert.Equal(("shop", "shop", "pve-1~shop", AppSource.Existing, (int?)null), (shop.Title, shop.Name, shop.Container, shop.Source, shop.AppId));
        Assert.Equal(new AppEngine("pve-1", "Rack", EngineKind.ProxmoxLxc, EngineCan.OwnLanAddress | EngineCan.Creates), shop.Engine);
        Assert.Equal("Proxmox", shop.Engine!.Product);
        Assert.Equal(("nginx:1.29-alpine", AppState.Running), (shop.Image, shop.State));
        Assert.Null(shop.Update);
        Assert.Equal("apps/pve-1~shop", shop.Href);
        // Its own address, for the port its notes name: a web port opens.
        var chip = Assert.Single(shop.Chips);
        Assert.Equal(("8080", AddressChipKind.Open, "http://10.1.1.121:8080", (int?)null, 8080), (chip.Label, chip.Kind, chip.Value, chip.HostPort, chip.ContainerPort));

        // Two containers called postgres, this host's and the server's: two apps, each its own.
        var mine = list.Apps.Single(a => a.Key == "postgres");
        var theirs = list.Apps.Single(a => a.Key == "pve-1~postgres");
        Assert.Null(mine.Engine);
        Assert.Equal("postgres", mine.Name);
        Assert.NotEqual(mine.ContainerId, theirs.ContainerId);
        Assert.Equal(("postgres", "postgres", AppState.Running), (theirs.Title, theirs.Name, theirs.State));
        // No port known: its address alone, as a chip of no port.
        var own = Assert.Single(theirs.Chips);
        Assert.Equal(("10.1.2.102", AddressChipKind.Copy, "10.1.2.102", 0), (own.Label, own.Kind, own.Value, own.ContainerPort));

        var cache = list.Apps.Single(a => a.Key == "pve-1~cache");
        Assert.Equal(AppState.Stopped, cache.State);
        Assert.False(cache.Running);
    }

    [Fact]
    public async Task Every_other_list_and_lookup_sees_this_hosts_apps_alone_and_asks_nothing_of_the_server()
    {
        using var rig = await WithServerAsync();

        var plain = await rig.Catalog.ListAsync(Lan);
        var noBadges = await rig.Catalog.ListAsync(Lan, badges: false);
        var view = await rig.Catalog.GetAsync("pve-1~shop", Lan);
        var asked = await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: false);

        Assert.DoesNotContain(plain.Apps, a => a.Engine is not null || a.Key.Contains('~'));
        Assert.DoesNotContain(noBadges.Apps, a => a.Engine is not null);
        Assert.Contains(plain.Apps, a => a.Key == "postgres");
        Assert.Null(view);
        Assert.Null(asked);
        Assert.Empty(rig.Proxmox.Calls);
        // And never went to this host's Docker with it either.
        Assert.DoesNotContain(rig.Engine.Requests, r => r.Contains('~') || r.Contains("shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_asks_its_own_engine_and_gets_what_the_engine_knows_of_it()
    {
        using var rig = await WithServerAsync();
        var requests = rig.Engine.Requests.Count;

        var view = await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: true);

        Assert.NotNull(view);
        Assert.Equal("pve-1~shop", view.Summary.Key);
        Assert.Null(view.Row);
        Assert.NotNull(view.Details);
        Assert.NotNull(view.Summary.StartedAt);
        Assert.Equal("shop", view.Details!.Name);
        Assert.Equal("https://pve.test:8006/#v1:0:=lxc%2F101", view.OnEngine?.ConsoleUrl);
        Assert.Equal("pve.test:8006", view.OnEngine?.Address);
        Assert.Null(view.OnEngine?.Problem);
        Assert.Equal(
            [("Server", "Rack (pve.test:8006)"), ("Node", "pve"), ("VMID", "101"), ("Tags", "gitberth"), ("CPUs", "1"), ("Memory", "512 MiB"),
                ("Disk", "1 GiB on local-lvm"), ("Starts at boot", "No")],
            view.OnEngine!.Facts.Select(f => (f.Label, f.Value)));
        Assert.Contains(view.Addresses!.Addresses, a => a is { Kind: AddressKind.OwnLan, Text: "http://10.1.1.121:8080" });
        // Nothing of this host's Docker was asked about it.
        Assert.Equal(requests, rig.Engine.Requests.Count);

        // A system container of the server's: started at boot, with its own disk.
        var postgres = await rig.Catalog.GetAsync("pve-1~postgres", Lan, otherEngines: true);
        Assert.Contains(("Starts at boot", "Yes"), postgres!.OnEngine!.Facts.Select(f => (f.Label, f.Value)));
        Assert.Contains(("Disk", "8 GiB on local-lvm"), postgres.OnEngine.Facts.Select(f => (f.Label, f.Value)));
        Assert.Contains(("CPUs", "2"), postgres.OnEngine.Facts.Select(f => (f.Label, f.Value)));

        // No such container there, no such server, and this host's engine by another name: nothing.
        Assert.Null(await rig.Catalog.GetAsync("pve-1~gone", Lan, otherEngines: true));
        Assert.Null(await rig.Catalog.GetAsync("pve-9~shop", Lan, otherEngines: true));
        Assert.Null(await rig.Catalog.GetAsync("home~postgres", Lan, otherEngines: true));
        Assert.Null(await rig.Catalog.GetAsync("~shop", Lan, otherEngines: true));
        // This host's own apps are found as ever with the same overload.
        Assert.Equal("postgres", (await rig.Catalog.GetAsync("postgres", Lan, otherEngines: true))?.Summary.Key);
    }

    [Fact]
    public async Task A_server_that_refuses_its_token_or_cant_be_reached_is_said_once_and_this_hosts_list_is_all_there()
    {
        using var rig = await WithServerAsync();
        rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;

        var list = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);

        Assert.DoesNotContain(list.Apps, a => a.Engine is not null);
        Assert.Contains(list.Apps, a => a.Key == "postgres");
        var problem = Assert.Single(list.EngineProblems);
        Assert.Equal(("pve-1", "Rack"), (problem.EngineId, problem.Name));
        Assert.Contains("authentication failure", problem.Message);
        Assert.Equal(problem.Message, rig.Catalog.EngineProblem("pve-1"));
        Assert.Null(await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: true));

        // Back: its containers are there again, and its problem gone.
        rig.Proxmox.Answer = null;
        var back = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);
        Assert.Contains(back.Apps, a => a.Key == "pve-1~shop");
        Assert.Empty(back.EngineProblems);
        Assert.Null(rig.Catalog.EngineProblem("pve-1"));
    }

    [Fact]
    public async Task A_slow_server_never_holds_up_the_list_and_its_last_list_stands_in_for_it()
    {
        using var rig = await WithServerAsync();
        rig.Catalog.EngineWait = TimeSpan.FromMilliseconds(300);
        var held = new SemaphoreSlim(0);
        rig.Proxmox.Answer = (_, call) =>
        {
            if (call.StartsWith("GET cluster/resources", StringComparison.Ordinal)) held.Wait(TimeSpan.FromSeconds(20));
            return null;
        };

        // Nothing read lately: the list comes without it, in its time, and says so.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var first = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the list took {watch.Elapsed}");
        Assert.Contains(first.Apps, a => a.Key == "postgres");
        Assert.DoesNotContain(first.Apps, a => a.Engine is not null);
        Assert.Equal("Rack didn't answer within a second.", Assert.Single(first.EngineProblems).Message);

        // Once it has answered, a read that's slow again shows what it listed then, quietly; so does its page.
        rig.Proxmox.Answer = null;
        held.Release(10);
        await Eventually.UntilAsync(async () => (await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true)).Apps.Any(a => a.Key == "pve-1~shop"), "the server's containers to show again");
        var again = new SemaphoreSlim(0);
        rig.Proxmox.Answer = (_, call) =>
        {
            if (call.StartsWith("GET cluster/resources", StringComparison.Ordinal)) again.Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        var slow = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);
        Assert.Contains(slow.Apps, a => a.Key == "pve-1~shop");
        Assert.Empty(slow.EngineProblems);

        // The server changed in Settings (another engine for it, as the registry makes one): its old list isn't the new one's.
        await using (var db = rig.Db.CreateDbContext())
        {
            (await db.Engines.SingleAsync(e => e.Id == "pve-1")).Name = "Rack 2";
            await db.SaveChangesAsync();
        }
        await rig.Engines.LoadAsync();
        var changed = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);
        Assert.DoesNotContain(changed.Apps, a => a.Engine is not null);
        Assert.Equal("Rack 2 didn't answer within a second.", Assert.Single(changed.EngineProblems).Message);
        again.Release(20);
        Assert.Equal("3 seconds", AppCatalog.Seconds(TimeSpan.FromSeconds(3)));
        Assert.Equal("a second", AppCatalog.Seconds(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task A_page_of_a_server_that_cant_be_read_now_shows_what_it_listed_lately_and_says_why()
    {
        using var rig = await WithServerAsync();
        Assert.NotNull(await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: true));
        rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "pveproxy is restarting")
            : null;

        var stale = await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: true);

        Assert.NotNull(stale);
        Assert.Equal("shop", stale.Summary.Title);
        Assert.Contains("pveproxy is restarting", stale.OnEngine?.Problem);
        // Nothing read from it now: no inspect, nor what it knows; its own page is still a link.
        Assert.Null(stale.Inspect);
        Assert.Empty(stale.OnEngine!.Facts);
        Assert.Equal("https://pve.test:8006/#v1:0:=lxc%2F101", stale.OnEngine.ConsoleUrl);
        Assert.Null(await rig.Catalog.GetAsync("pve-1~gone", Lan, otherEngines: true));
    }

    [Fact]
    public async Task A_container_whose_inspect_fails_still_has_its_page_without_what_the_server_knows()
    {
        using var rig = await WithServerAsync();
        rig.Proxmox.Answer = (_, call) => call == "GET nodes/pve/lxc/101/status/current"
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "got timeout")
            : null;

        var view = await rig.Catalog.GetAsync("pve-1~shop", Lan, otherEngines: true);

        Assert.NotNull(view);
        Assert.Null(view.Details);
        Assert.Null(view.Inspect);
        Assert.Empty(view.OnEngine!.Facts);
        Assert.Null(view.OnEngine.Problem);
        Assert.Null(view.Summary.StartedAt);
    }

    [Fact]
    public async Task The_lists_cpu_and_memory_come_from_the_one_sampler_under_each_apps_key()
    {
        using var rig = await WithServerAsync();
        // A reading kept from before (Gitberth started again): the sampler's hour carries it.
        await rig.Store.AddPointsAsync([("pve-1~shop", new Gitberth.Health.StatsPoint(DateTime.UtcNow.AddSeconds(-5), 12.5, 10, 20, 41_943_040))]);
        await rig.Stats.RestoreAsync(default);
        await rig.Stats.SampleEnginesAsync(default);

        var list = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);

        var shop = list.Apps.Single(a => a.Key == "pve-1~shop");
        Assert.Equal((41_943_040UL, 12.5), (shop.MemoryBytes, shop.CpuPercent));
        // One read once: its memory, and no CPU until a second reading.
        var postgres = list.Apps.Single(a => a.Key == "pve-1~postgres");
        Assert.Equal((41_943_040UL, (double?)null), (postgres.MemoryBytes, postgres.CpuPercent));
        // This host's postgres isn't the server's.
        Assert.Null(list.Apps.Single(a => a.Key == "postgres").MemoryBytes);
    }

    [Fact]
    public async Task A_catalogue_without_engines_lists_and_finds_this_hosts_apps_alone()
    {
        using var rig = await WithServerAsync();
        var bare = new AppCatalog(rig.Db, rig.Network, rig.Book, rig.Apps, rig.Stats, rig.Titles, rig.Health, rig.Restarts, rig.Journal, rig.Domains,
            rig.Protector, rig.Options, rig.Activity, new Lazy<Gitberth.Images.UpdateService>(() => throw new InvalidOperationException("No updates here.")),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AppCatalog>.Instance);

        var list = await bare.ListAsync(Lan, badges: false, otherEngines: true);

        Assert.DoesNotContain(list.Apps, a => a.Engine is not null);
        Assert.Empty(list.EngineProblems);
        Assert.Null(await bare.GetAsync("pve-1~shop", Lan, otherEngines: true));
        Assert.Empty(rig.Proxmox.CallsNow.Where(c => c.StartsWith("GET cluster", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_container_on_another_engine_never_gets_a_row_a_title_or_a_schedule_of_gitberths()
    {
        using var rig = await WithServerAsync();
        var (requests, commands) = (rig.Engine.Requests.Count, rig.Engine.Commands.Count);

        var adopt = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Catalog.AdoptAsync("pve-1~postgres"));
        Assert.Equal("postgres runs on another engine: Gitberth keeps nothing of its own for it yet, and only starts, stops or restarts it from its page.", adopt.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Catalog.SaveOptionsAsync("pve-1~postgres", new AppOptions { Name = "db", Pinned = true }));
        var schedule = await Assert.ThrowsAsync<ArgumentException>(() => rig.Restarts.SetAsync("pve-1~postgres", RestartInterval.FromMinutes(60)));
        Assert.Equal("postgres runs on another engine: Gitberth doesn't restart it on a schedule.", schedule.Message);
        // Taking a schedule away is never refused.
        await rig.Restarts.SetAsync("pve-1~postgres", null);

        Assert.Equal(0, await rig.CountAppsAsync() - 2);
        Assert.Null(rig.Restarts.For("pve-1~postgres"));
        Assert.Null(rig.Titles.For("pve-1~postgres"));
        Assert.Equal((requests, commands), (rig.Engine.Requests.Count, rig.Engine.Commands.Count));
        Assert.Empty(rig.Proxmox.Calls.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal)));
    }
}
