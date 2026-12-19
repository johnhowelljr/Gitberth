using Bunit;
using Gitberth.Components.MoveIn;
using Gitberth.Components.Shared;
using Gitberth.MoveIn;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Settings › Features: Move in's hosts, each off until it's turned on (the owner: "a setting to disable all of the
/// different hosting providers you added. Disable them for now, they won't even be visible under add app unless they are
/// turned on"). Off, a host isn't on New app or Move in, and no move starts from it; each change is in the audit log.
/// The page rig turns every host on for the other tests: these turn them off first, as a new Gitberth has them.
/// </summary>
public sealed class MoveInFeaturesTests
{
    private static async Task<(PageRig Page, MoveInFeatures Features)> AllOffAsync()
    {
        var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.MoveInHosts, null);
        return (page, page.Services.GetRequiredService<MoveInFeatures>());
    }

    [Fact]
    public async Task Every_host_is_off_until_turned_on_and_each_change_is_in_the_audit_log()
    {
        var (page, features) = await AllOffAsync();
        await using var _ = page;
        Assert.Empty(await features.OnAsync());
        var changed = 0;
        features.Changed += () => changed++;

        await features.SetAsync(HostKind.Vercel, true);
        await features.SetAsync(HostKind.Vercel, true);
        await features.SetAsync(HostKind.Fly, true);
        Assert.Equal([HostKind.Vercel, HostKind.Fly], (await features.OnAsync()).Order());
        Assert.Equal("vercel,fly", await page.Rig.Settings.GetAsync(SettingKeys.MoveInHosts));
        await features.SetAsync(HostKind.Vercel, false);
        await features.SetAsync(HostKind.Fly, false);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.MoveInHosts));

        // Only the real changes: told and recorded, by host.
        Assert.Equal(4, changed);
        Assert.Equal(["Move in offers Vercel now.", "Move in offers Fly.io now.", "Move in no longer offers Vercel.", "Move in no longer offers Fly.io."],
            page.Audit.Entries.Where(e => e.Action == "settings.features.changed").Select(e => e.Summary));
    }

    [Fact]
    public void A_hand_edited_setting_never_turns_on_something_unknown()
    {
        Assert.Equal([HostKind.Vercel, HostKind.Netlify, HostKind.Fly], MoveInFeatures.Parse("vercel, NETLIFY ,nope,7,,fly").Order());
        Assert.Empty(MoveInFeatures.Parse(null));
        Assert.Equal("netlify,repo", MoveInFeatures.Text([HostKind.Repo, HostKind.Netlify]));
        Assert.Equal(("A repository", "Fly.io"), (MoveInFeatures.NameOf(HostKind.Repo), MoveInFeatures.NameOf(HostKind.Fly)));
    }

    [Fact]
    public async Task Settings_features_has_a_switch_per_host_each_off_and_turning_one_on_saves_it()
    {
        var (page, _) = await AllOffAsync();
        await using var _ = page;
        var cut = page.Show<FeaturesSection>();

        var switches = cut.FindAll("#features [role=switch]");
        Assert.Equal(["Vercel", "Netlify", "Heroku", "Render", "Railway", "Fly.io", "A repository"], switches.Select(s => s.GetAttribute("aria-label")));
        Assert.All(switches, s => Assert.Equal("false", s.GetAttribute("aria-checked")));

        await page.PressAsync(() => cut.Find("#features [role=switch][aria-label='Vercel']"));
        Assert.Equal("true", cut.Find("#features [role=switch][aria-label='Vercel']").GetAttribute("aria-checked"));
        Assert.Equal("vercel", await page.Rig.Settings.GetAsync(SettingKeys.MoveInHosts));
    }

    [Fact]
    public async Task New_app_shows_no_move_in_hosts_until_one_is_on_then_only_those()
    {
        await using var rig = new NewAppRig();
        await rig.Page.Rig.Settings.SetAsync(SettingKeys.MoveInHosts, null);
        var cut = rig.Open();

        // As a new Gitberth: New app as it was, its own sources only.
        Assert.Empty(cut.FindAll(".gb-mv-from"));

        // Vercel turned on (from another browser, say): its button alone, and no way in without a token yet.
        await rig.Page.Services.GetRequiredService<MoveInFeatures>().SetAsync(HostKind.Vercel, true);
        cut.WaitForAssertion(() => Assert.Equal(["Vercel"], cut.FindAll(".gb-mv-from a.gb-srccard .gb-srccard-t").Select(t => t.TextContent)));
        Assert.Empty(cut.FindAll("a.gb-mv-from-repo"));
    }

    [Fact]
    public async Task Move_in_with_every_host_off_says_so_and_an_address_for_an_off_host_picks_nothing()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.MoveInHosts, null);
        page.Services.AddSingleton(new MoveInService([], new MoveInServiceTests.FakeSteps(), NullLogger<MoveInService>.Instance, page.Audit));
        var features = page.Services.GetRequiredService<MoveInFeatures>();

        var off = page.Show<MoveInPage>();
        Assert.Contains("Move in is off", off.Markup);
        Assert.Empty(off.FindAll(".gb-mv-hosts"));
        Assert.Equal("settings#features", off.Find(".gb-banner a.gb-btn").GetAttribute("href"));

        // Netlify on, Vercel off: an address naming Vercel opens on the hosts, which list Netlify alone.
        await features.SetAsync(HostKind.Netlify, true);
        page.Nav.NavigateTo("apps/move-in?host=vercel");
        var cut = page.Show<MoveInPage>();
        Assert.Empty(cut.FindAll("#mv-token"));
        Assert.Equal(["Netlify"], cut.FindAll(".gb-mv-hosts .gb-srccard .gb-srccard-t").Select(t => t.TextContent));
    }

    [Fact]
    public async Task A_move_from_a_host_thats_off_isnt_started()
    {
        var (page, features) = await AllOffAsync();
        await using var _ = page;
        var mover = new MoveInService([], new MoveInServiceTests.FakeSteps(), NullLogger<MoveInService>.Instance, page.Audit) { Features = features };

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => mover.StartAsync(new HostAccess(HostKind.Vercel, "test-token-not-real"), [MoveInServiceTests.Inkwell()]));
        Assert.Equal("Move in from Vercel is off: turn it on in Settings › Features first.", refused.Message);
        Assert.Null(mover.Newest);

        await features.SetAsync(HostKind.Vercel, true);
        var started = await mover.StartAsync(new HostAccess(HostKind.Vercel, "test-token-not-real"), [MoveInServiceTests.Inkwell()]);
        Assert.NotNull(started.Job);
        await started.Job!.Completion;
    }
}
