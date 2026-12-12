using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared.Network;
using Gitberth.Docker;
using Gitberth.Network;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// A container's Own LAN address card as someone uses it, with own LAN addresses on (block 10.1.1.224/28) on CT 101's LAN
/// kept in memory: an address given automatically, changed to a static one, and taken away only after asking; a static
/// address a device answers on refused; and what the card says when Docker or Gitberth's database won't do it, read only,
/// or while the container is being changed.
/// </summary>
public sealed class LanAddressCardComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string Focus = "Blazor._internal.domWrapper.focus";

    [Fact]
    public async Task An_address_is_given_automatically_changed_to_a_static_one_and_taken_away_after_asking()
    {
        await using var page = new PageRig();
        var (_, lan, _) = await OnAsync(page);
        var changed = 0;
        var cut = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.Domains, true).Add(x => x.OnChanged, () => changed++)));
        var title = cut.Find("#gb-lanaddr-title").GetAttribute("blazor:elementReference");

        Assert.Equal("Off", Tag(cut));
        Assert.Equal("Block 10.1.1.224/28 ›", cut.Find(".gb-card-actions a").TextContent);
        Assert.Equal(["Off", "Automatic", "Static"], Choices(cut).Select(c => c.QuerySelector(".gb-choice-title")!.TextContent).ToList());
        Assert.Contains("so its domains keep using its port on 10.1.1.80", PageRig.Text(cut.Find(".gb-lanbox")));
        Assert.Equal("10.1.1.___", cut.Find("input[aria-label='Static address for sample-index']").GetAttribute("placeholder"));
        Assert.Empty(cut.FindAll(".gb-lanbox button"));

        // Automatic: the next free address of the block.
        await Choices(cut)[1].ClickAsync(new MouseEventArgs());
        await PageRig.Button(cut, "Apply").PressAsync();
        Assert.Matches(@"^sample-index has its own address 10\.1\.1\.2\d\d now\.$", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal("Automatic", Tag(cut)), Wait);
        var automatic = cut.Find(".gb-lanhave-ip").TextContent;
        Assert.Equal("Automatic · kept when it's recreated", cut.Find(".gb-lanhave .gb-help").TextContent);
        Assert.Equal(1, changed);
        // The card's title took the focus back; from now on it can't (the page went meanwhile), and the card carries on.
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == Focus && i.Arguments.FirstOrDefault() is ElementReference e && e.Id == title);
        page.JSInterop.SetupVoid(Focus, i => i.Arguments.FirstOrDefault() is ElementReference e && e.Id == title).SetException(new JSException("Not focusable"));

        // Change, then not: back as it was.
        await PageRig.Button(cut, "Change").PressAsync();
        Assert.Equal("true", Choices(cut)[1].GetAttribute("aria-checked"));
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Equal(automatic, cut.Find(".gb-lanhave-ip").TextContent);

        // Static, picked by the keyboard: nothing to apply until an address is typed.
        await PageRig.Button(cut, "Change").PressAsync();
        await Choices(cut)[2].KeyDownAsync(new KeyboardEventArgs { Key = "a" });
        Assert.Equal("true", Choices(cut)[1].GetAttribute("aria-checked"));
        await Choices(cut)[2].KeyDownAsync(new KeyboardEventArgs { Key = " " });
        Assert.Equal("true", Choices(cut)[2].GetAttribute("aria-checked"));
        Assert.DoesNotContain(cut.FindAll(".gb-lanbox button"), b => b.TextContent.Trim() == "Apply");
        cut.Find("input[aria-label='Static address for sample-index']").Input("10.1.1.201");
        await PageRig.Button(cut, "Apply").PressAsync();
        Assert.Equal("sample-index has its own address 10.1.1.201 now.", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal("Static", Tag(cut)), Wait);

        // Off from Change asks first; cancelled, it keeps its address.
        await PageRig.Button(cut, "Change").PressAsync();
        Assert.Equal("10.1.1.201", cut.Find("input[aria-label='Static address for sample-index']").GetAttribute("value"));
        await Choices(cut)[0].ClickAsync(new MouseEventArgs());
        await AnswerAsync(page, PageRig.Button(cut, "Remove…"), "Devices using 10.1.1.201 lose it.", "Cancel");
        Assert.Equal("Static", Tag(cut));
        await AnswerAsync(page, PageRig.Button(cut, "Remove…"), "Remove sample-index's own address?", "Remove");
        Assert.Equal("sample-index no longer has its own address 10.1.1.201.", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal("Off", Tag(cut)), Wait);

        // A device answering on the address typed: refused, nothing changes.
        lan.Devices["10.1.1.202"] = [80];
        await Choices(cut)[2].ClickAsync(new MouseEventArgs());
        cut.Find("input[aria-label='Static address for sample-index']").Input("10.1.1.202");
        await PageRig.Button(cut, "Apply").PressAsync();
        Assert.Equal((Severity.Error, "A device answers on 10.1.1.202. Pick another address."), page.Said[^1]);
        Assert.Equal("Off", Tag(cut));
        Assert.Equal(3, changed);
    }

    [Fact]
    public async Task An_address_is_taken_away_from_its_own_button_and_what_docker_or_the_database_wont_do_is_said()
    {
        await using var page = new PageRig();
        var (_, _, api) = await OnAsync(page);
        var addresses = page.Services.GetRequiredService<LanAddresses>();
        Assert.True((await addresses.GiveAsync("sample-index", "10.1.1.205")).Ok);
        Assert.True((await addresses.GiveAsync("gb-kanban", "10.1.1.206")).Ok);
        var cut = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index").Add(x => x.LanHost, "10.1.1.80")));
        Assert.Equal("10.1.1.205", cut.Find(".gb-lanhave-ip").TextContent);

        // Docker doesn't answer: the address stays, and why is said.
        api.Fails = new HttpRequestException("Docker isn't answering");
        await AnswerAsync(page, PageRig.Button(cut, "Remove…"), "Remove sample-index's own address?", "Remove");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("Docker isn't answering", page.Said[^1].Text);
        Assert.Equal("10.1.1.205", cut.Find(".gb-lanhave-ip").TextContent);
        // Nor does the card read: it says so.
        var away = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "gb-kanban").Add(x => x.Title, "Kanban").Add(x => x.LanHost, "10.1.1.80")));
        Assert.Equal("Docker didn't say Whether Kanban has its own address couldn't be read (Docker isn't answering).", PageRig.Text(away.Find(".gb-empty")));

        // Docker back, Gitberth's apps can't be read: an app's address can be neither changed nor taken away.
        api.Fails = null;
        var kanban = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "gb-kanban").Add(x => x.Title, "Kanban").Add(x => x.LanHost, "10.1.1.80").Add(x => x.IsApp, true)));
        Assert.Equal("Static · kept when it's recreated", kanban.Find(".gb-lanhave .gb-help").TextContent);
        await LoseAsync(page, "Apps");
        await AnswerAsync(page, PageRig.Button(kanban, "Remove…"), "Remove Kanban's own address?", "Remove");
        Assert.Contains("no such table: Apps", page.Said[^1].Text);
        await PageRig.Button(kanban, "Change").PressAsync();
        await Choices(kanban)[1].ClickAsync(new MouseEventArgs());
        await PageRig.Button(kanban, "Apply").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Apps", page.Said[^1].Text);
        Assert.False(PageRig.Button(kanban, "Apply").HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_read_only_card_offers_nothing_and_a_busy_container_says_why_nothing_can_change()
    {
        await using var page = new PageRig();
        await OnAsync(page);
        Assert.True((await page.Services.GetRequiredService<LanAddresses>().GiveAsync("gb-kanban", "10.1.1.207")).Ok);

        var none = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.ReadOnly, true)));
        Assert.Equal("No own address.", none.Find(".gb-lanbox p.gb-help").TextContent);
        // Another container in the same card: what was read for the last one goes.
        none.Render(p => p.Add(x => x.Container, "gb-kanban").Add(x => x.Title, "Kanban").Add(x => x.LanHost, "10.1.1.80").Add(x => x.ReadOnly, true));
        none.WaitForAssertion(() => Assert.Equal("10.1.1.207", none.Find(".gb-lanhave-ip").TextContent), Wait);
        // Its address can be copied, not changed.
        Assert.Equal(["Copy 10.1.1.207"], none.FindAll(".gb-lanbox button").Select(b => b.GetAttribute("aria-label") ?? b.TextContent.Trim()).ToList());

        var busy = Shown(page.Show<LanAddressCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.Busy, "Gitberth is already changing sample-index. Try again when that's done.")));
        Assert.Equal("Gitberth is already changing sample-index. Try again when that's done.", busy.Find(".gb-lanbox [role=status]").TextContent);
        await Choices(busy)[1].ClickAsync(new MouseEventArgs());
        Assert.Equal("true", Choices(busy)[0].GetAttribute("aria-checked"));
    }

    // ---- helpers ----

    private static IRenderedComponent<LanAddressCard> Shown(IRenderedComponent<LanAddressCard> cut)
    {
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-skel")), Wait);
        return cut;
    }

    private static string Tag(IRenderedComponent<LanAddressCard> cut) => cut.Find(".gb-card-title .gb-tag").TextContent;

    private static IReadOnlyList<IElement> Choices(IRenderedComponent<LanAddressCard> cut) => cut.FindAll(".gb-choice");

    // Own LAN addresses on CT 101's LAN kept in memory (LanAddressTests' rig), turned on with the block 10.1.1.224/28: the
    // engine its helpers run on, the LAN, and the Engine API over it, which a test can make fail.
    private static async Task<(FakeEngine Engine, LanAddressTests.Lan Lan, Flaky Api)> OnAsync(PageRig page)
    {
        var (engine, lan) = LanAddressTests.NewLan(new FakeClock());
        var flaky = new Flaky { InnerHandler = lan };
        var api = new DockerApi("unix:///var/run/docker.sock", flaky);
        var helpers = new HostHelpers(TestEngines.Home(recreate: engine), page.Rig.Options, NullLogger<HostHelpers>.Instance) { InContainer = true, Image = "gitberth:local" };
        var addresses = new LanAddresses(page.Rig.Settings, page.Scanner, TestEngines.Home(api: api, recreate: engine), helpers,
            new NetworkService(TestEngines.Home(api: api), page.Rig.Db, page.Rig.Options), page.Rig.Db, NullLogger<LanAddresses>.Instance, page.Audit);
        page.Services.AddSingleton(addresses);
        Assert.True((await addresses.TurnOnAsync("10.1.1.224/28")).Passed);
        return (engine, lan, flaky);
    }

    /// <summary>The Engine API's way in, failing with <see cref="Fails"/> while it's set.</summary>
    private sealed class Flaky : DelegatingHandler
    {
        public Exception? Fails { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Fails is { } fails ? Task.FromException<HttpResponseMessage>(fails) : base.SendAsync(request, cancellationToken);
    }

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    // The table is gone: every read and change of it fails.
    private static async Task LoseAsync(PageRig page, string table)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");
    }
}
