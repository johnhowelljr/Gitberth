using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared.Network;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's Networks card as someone uses it: a container joins a network under a name of its own (said when another
/// container there answers to it), Docker refusing first; it leaves one only after the card says who loses its name; a
/// network only kept for it, or saved for an app's next deploy, waits for it; and what the card says when Docker or
/// Gitberth's database can't be read, when the container has no networks of its own, and when a leave is refused.
/// </summary>
public sealed class NetworksCardComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string Focus = "Blazor._internal.domWrapper.focus";

    [Fact]
    public async Task A_container_joins_under_a_name_of_its_own_and_leaves_only_after_the_card_says_who_loses_it()
    {
        await using var page = new PageRig();
        // On gitberth: a client that calls sample-index "web" in its settings, and enough others to fold the list.
        page.Rig.Engine.AddLike("postgres", "api-client", state: "running");
        page.Rig.Engine.Inspect("api-client")["Config"]!["Env"] = new JsonArray("UPSTREAM=http://web:80");
        page.Rig.Engine.AddLike("postgres", "db-a");
        page.Rig.Engine.AddLike("postgres", "db-b");
        var changed = 0;
        var cut = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index").Add(x => x.OnChanged, () => changed++)));
        // Its title can't take the focus back after a leave (the page went meanwhile): the card carries on.
        var title = cut.Find("#gb-networks-title").GetAttribute("blazor:elementReference");
        page.JSInterop.SetupVoid(Focus, i => i.Arguments.FirstOrDefault() is Microsoft.AspNetCore.Components.ElementReference e && e.Id == title)
            .SetException(new JSException("Not focusable"));
        Assert.Equal(["bridge"], Rows(cut));
        Assert.Equal(["", "gitberth", "gitberth_default"], cut.FindAll("select[aria-label='Join a network'] option").Select(o => o.GetAttribute("value")).ToList());

        // Picked, with a name another container has there: said before joining.
        var join = () => PageRig.Button(cut, "Join");
        Assert.True(join().HasAttribute("disabled"));
        await cut.Find("select[aria-label='Join a network']").ChangeToAsync("gitberth");
        await cut.Find("input[aria-label='Extra name (optional)']").ChangeToAsync(" postgres ");
        Assert.Equal("Another container on gitberth is already called postgres. Both would answer to postgres.", cut.Find(".gb-netplan").TextContent);
        await cut.Find("input[aria-label='Extra name (optional)']").ChangeToAsync("web");
        Assert.Equal("", cut.Find(".gb-netplan").TextContent);

        // Docker refuses: said, and nothing changes.
        await join().PressAsync();
        Assert.Equal((Severity.Error, "Couldn't join gitberth: refused: the tests never change a container"), page.Said[^1]);
        Assert.Equal(["bridge"], Rows(cut));

        page.Rig.Engine.Joins = true;
        await join().PressAsync();
        Assert.Contains("sample-index joined gitberth. Containers there reach it as sample-index or web.", page.Snacks);
        Assert.Equal(1, changed);
        Assert.Equal(["gitberth", "bridge"], Rows(cut));
        Assert.Contains("Kept: if sample-index is recreated (docker run, compose up, an image update), Gitberth joins it to gitberth again when it starts.",
            PageRig.Text(cut.Find(".gb-card-foot")));
        Assert.Matches(@"\+\d+ more$", PageRig.Text(Row(cut, "gitberth").QuerySelector(".gb-alsohere")!));

        // Another network, which nothing there calls it by: leaving says so.
        await cut.Find("select[aria-label='Join a network']").ChangeToAsync("gitberth_default");
        await join().PressAsync();
        Assert.Contains("Kept: if sample-index is recreated (docker run, compose up, an image update), Gitberth joins it to gitberth and gitberth_default again when it starts.",
            PageRig.Text(cut.Find(".gb-card-foot")));
        await AnswerAsync(page, PageRig.Button(Row(cut, "gitberth_default"), "Leave…gitberth_default"),
            "Containers on gitberth_default stop reaching sample-index by name. Nothing on gitberth_default names sample-index in its settings.", "Leave network");
        Assert.Contains("sample-index left gitberth_default.", page.Snacks);

        // Leaving gitberth: api-client loses the name; asked first, and cancelled nothing goes.
        await AnswerAsync(page, PageRig.Button(Row(cut, "gitberth"), "Leave…gitberth"), "api-client uses it and loses it now.", "Cancel");
        Assert.Equal(["gitberth", "bridge"], Rows(cut));
        await AnswerAsync(page, PageRig.Button(Row(cut, "gitberth"), "Leave…gitberth"), "Leave gitberth?", "Leave network");
        Assert.Contains("sample-index left gitberth.", page.Snacks);
        Assert.Equal(["bridge"], Rows(cut));
        Assert.Equal(4, changed);
        Assert.NotNull(title);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == Focus && i.Arguments.FirstOrDefault() is Microsoft.AspNetCore.Components.ElementReference e && e.Id == title);
    }

    [Fact]
    public async Task A_network_kept_or_saved_for_a_next_deploy_waits_for_it_and_an_app_without_a_container_is_on_none()
    {
        await using var page = new PageRig();
        var shop = await page.Rig.AddAsync(new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" });
        var app = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "gb-shop").Add(x => x.Title, "Shop").Add(x => x.IsApp, true)));
        Assert.Equal("On no network Shop has no container now. Its next deploy puts it on gitberth.", PageRig.Text(app.Find(".gb-empty")));

        // Saved for its next deploy: it says so, and leaving it only stops saving it.
        await page.Rig.AddAsync(new AppNetwork { AppId = shop, Network = "gitberth_default" });
        app.Render(p => p.Add(x => x.Refresh, "saved"));
        app.WaitForAssertion(() => Assert.Equal(["gitberth_default"], Rows(app)), Wait);
        Assert.Contains("Joins with the next deploy", PageRig.Text(Row(app, "gitberth_default")));
        await AnswerAsync(page, PageRig.Button(Row(app, "gitberth_default"), "Leave…gitberth_default"),
            "Shop isn't on gitberth_default now, and its next deploys leave it off too.", "Leave network");
        Assert.Contains("Shop left gitberth_default.", page.Snacks);
        Assert.Empty(Rows(app));

        // Any other container's kept network: it's joined again when it starts.
        await page.Rig.AddAsync(new KeptNetwork { ContainerName = "sample-index", Network = "gitberth_default" });
        var kept = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index")));
        Assert.Contains("Joins again when it starts", PageRig.Text(Row(kept, "gitberth_default")));
        await AnswerAsync(page, PageRig.Button(Row(kept, "gitberth_default"), "Leave…gitberth_default"),
            "Gitberth stops joining sample-index to gitberth_default when it starts.", "Cancel");

        // Forgotten meanwhile: leaving it now is refused with the reason.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.KeptNetworks.Where(k => k.ContainerName == "sample-index").ExecuteDeleteAsync();
        await PageRig.Button(Row(kept, "gitberth_default"), "Leave…gitberth_default").PressAsync();
        Assert.Equal((Severity.Error, "sample-index isn't on gitberth_default."), page.Said[^1]);
    }

    [Fact]
    public async Task A_card_without_networks_of_its_own_or_without_docker_says_so()
    {
        await using var page = new PageRig();
        var host = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "cloudflare-tunnel").Add(x => x.Title, "cloudflare-tunnel")));
        Assert.Equal("No networks of its own Uses the host's network: there are no Docker networks to join.", PageRig.Text(host.Find(".gb-empty")));
        Assert.Empty(host.FindAll(".gb-njoin"));

        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused (/var/run/docker.sock)");
        var away = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index")));
        Assert.Equal("Docker didn't say Which networks sample-index is on couldn't be read (Connection refused (/var/run/docker.sock)).", PageRig.Text(away.Find(".gb-empty")));
    }

    [Fact]
    public async Task What_the_database_wont_read_is_said_and_the_rest_of_the_card_shows()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new AppNetwork { AppId = page.Rig.OrbId, Network = "gitberth_default" });
        var cut = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "gb-orb").Add(x => x.Title, "orb").Add(x => x.IsApp, true)));
        Assert.Equal(["gitberth", "gitberth_default"], Rows(cut));
        Assert.NotEmpty(cut.FindAll(".gb-alsohere"));

        // Gitberth's apps can't be read any more: joining and leaving say why.
        await LoseAsync(page, "Apps");
        await PageRig.Button(Row(cut, "gitberth_default"), "Leave…gitberth_default").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Apps", page.Said[^1].Text);

        // Who else is on a network is a nicety: without it the rows still show.
        var other = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "sample-index").Add(x => x.Title, "sample-index")));
        Assert.Equal(["bridge"], Rows(other));
        Assert.Empty(other.FindAll(".gb-alsohere"));
    }

    [Fact]
    public async Task A_join_whose_container_cant_be_read_any_more_says_why()
    {
        await using var page = new PageRig();
        var cut = Shown(page.Show<NetworksCard>(p => p.Add(x => x.Container, "gb-orb").Add(x => x.Title, "orb").Add(x => x.IsApp, true)));
        await cut.Find("select[aria-label='Join a network']").ChangeToAsync("gitberth_default");
        // Nothing picked again: nothing to plan.
        await cut.Find("select[aria-label='Join a network']").ChangeToAsync("");
        Assert.True(PageRig.Button(cut, "Join").HasAttribute("disabled"));
        await cut.Find("select[aria-label='Join a network']").ChangeToAsync("gitberth_default");

        await LoseAsync(page, "Apps");
        await PageRig.Button(cut, "Join").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Apps", page.Said[^1].Text);
        Assert.False(PageRig.Button(cut, "Join").HasAttribute("disabled"));
    }

    // ---- helpers ----

    // The card once it has read the container's networks.
    private static IRenderedComponent<NetworksCard> Shown(IRenderedComponent<NetworksCard> cut)
    {
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-skel")), Wait);
        return cut;
    }

    private static List<string> Rows(IRenderedComponent<NetworksCard> cut) => cut.FindAll(".gb-nrow .gb-nrow-name").Select(n => n.TextContent).ToList();

    private static IElement Row(IRenderedComponent<NetworksCard> cut, string network) =>
        cut.FindAll(".gb-nrow").Single(r => r.QuerySelector(".gb-nrow-name")!.TextContent == network);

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
