using System.Net;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Microsoft.AspNetCore.Components.Web;

namespace Gitberth.Tests;

/// <summary>
/// The tag picker as someone uses it on Docker Hub's acme/web (kept in memory): tags newest first, one taken by a click,
/// the keyboard or a chip, the list folded and shown again; the first 200 rows of many, older pages, and the tags that
/// aren't versions; typing filters, and text matching nothing read so far asks Docker Hub by name; a registry asking
/// Gitberth to wait counts down and asks again; and a listing overtaken by another image is dropped.
/// </summary>
public sealed class TagPickerComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_tag_is_taken_by_a_click_the_keyboard_or_a_chip_and_the_list_folds_and_shows_again()
    {
        await using var page = new PageRig();
        var hub = Hub(page);
        hub.Tag("1.3.0", "sha256:c");
        hub.Tag("1.2.3", "sha256:b");
        hub.Tag("1.2", "sha256:b");
        hub.Tag("1.2.2", "sha256:a");
        var chosen = new List<string>();
        var cut = Picker(page, chosen, preset: "1.2");

        Assert.Equal(["1.3.0", "1.2.3", "1.2.2"], Rows(cut));
        // Pointed at, then clicked.
        await cut.FindAll(".gb-tp-row-head")[2].MouseOverAsync(new MouseEventArgs());
        Assert.Contains("gb-tp-row--hl", cut.FindAll(".gb-tp-row")[2].ClassList);
        await cut.FindAll(".gb-tp-row-head")[2].ClickAsync(new MouseEventArgs());
        Assert.Equal("1.2.2", chosen[^1]);

        // From the last row down goes round to the first; down and up again, Enter: the first row.
        var field = () => cut.Find("#gb-tag");
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal("1.3.0", chosen[^1]);
        Assert.Equal("1.3.0", field().GetAttribute("value"));

        // A follow chip takes its own name.
        await cut.FindAll(".gb-tp-chip").Single(c => c.TextContent.Trim() == "1.2").ClickAsync(new MouseEventArgs());
        Assert.Equal("1.2", chosen[^1]);

        // Esc folds the list and keeps what was typed; another key doesn't; the disclosure shows it again.
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll(".gb-tp-list"));
        await field().KeyDownAsync(new KeyboardEventArgs { Key = "a" });
        Assert.Empty(cut.FindAll(".gb-tp-list"));
        await cut.Find(".gb-tp-disclose").ClickAsync(new MouseEventArgs());
        Assert.NotEmpty(cut.FindAll(".gb-tp-list"));
        Assert.Equal("1.2", field().GetAttribute("value"));
    }

    [Fact]
    public async Task Many_tags_show_the_first_200_older_pages_load_and_the_tags_that_arent_versions_are_listed_apart()
    {
        await using var page = new PageRig();
        var hub = Hub(page);
        hub.Tag("edge", "sha256:edge");
        hub.Tag("nightly", "sha256:edge");
        hub.Tag("stable", "sha256:v309");
        hub.Tag("windows", "sha256:win", null, "s390x");
        for (var i = 309; i >= 0; i--) hub.Tag($"2.0.{i}", $"sha256:v{i}");
        var cut = Picker(page, []);

        Assert.Equal(200, Rows(cut).Count);
        Assert.StartsWith("The first 200 of ", cut.Find(".gb-tp-more").TextContent);
        // The others, once shown.
        var other = cut.FindAll(".gb-tp-disclose").Single(b => b.TextContent.Contains("Other tags", StringComparison.Ordinal));
        Assert.Equal("false", other.GetAttribute("aria-expanded"));
        await other.ClickAsync(new MouseEventArgs());
        var rows = cut.FindAll(".gb-tp-orow").Select(PageRig.Text).ToList();
        Assert.True(rows.Any(r => r.Contains("nightly", StringComparison.Ordinal) && r.Contains("edge", StringComparison.Ordinal) && r.Contains("pre-release", StringComparison.Ordinal)),
            string.Join(" | ", rows));
        Assert.Contains(rows, r => r.StartsWith("windows", StringComparison.Ordinal) && r.Contains("No amd64 image", StringComparison.Ordinal));

        var asked = hub.Asked.Count;
        await PageRig.Button(cut, "Load older tags").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains(hub.Asked.Skip(asked), q => q.StartsWith("page=4&", StringComparison.Ordinal)), Wait);
    }

    [Fact]
    public async Task Typing_filters_and_text_matching_nothing_read_asks_docker_hub_by_name()
    {
        await using var page = new PageRig();
        var hub = Hub(page);
        for (var i = 309; i >= 0; i--) hub.Tag($"2.0.{i}", $"sha256:v{i}");
        hub.Tag("0.9.0-zz", "sha256:zz", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var chosen = new List<string>();
        var cut = Picker(page, chosen);
        var field = () => cut.Find("#gb-tag");

        field().Input("2.0.30");
        Assert.Equal("2.0.30", chosen[^1]);
        Assert.Contains("2.0.30", Rows(cut));
        Assert.DoesNotContain("2.0.29", Rows(cut));

        // Typed on before the first asking went: only the last is asked for.
        field().Input("zq");
        field().Input("zz");
        cut.WaitForAssertion(() => Assert.Equal(["0.9.0-zz"], Rows(cut)), Wait);
        Assert.Contains(hub.Asked, q => q.EndsWith("&name=zz", StringComparison.Ordinal));
        Assert.DoesNotContain(hub.Asked, q => q.EndsWith("&name=zq", StringComparison.Ordinal));
        await cut.Find(".gb-tp-row-head").ClickAsync(new MouseEventArgs());
        Assert.Equal("0.9.0-zz", chosen[^1]);
    }

    [Fact]
    public async Task A_tag_typed_before_the_list_arrives_is_kept()
    {
        await using var page = new PageRig();
        var hub = Hub(page);
        hub.Tag("1.0.0", "sha256:a");
        var held = new TaskCompletionSource();
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/info", StringComparison.Ordinal) ? held.Task : Task.CompletedTask;
        var chosen = new List<string>();
        var cut = page.Show<TagPicker>(p => p.Add(x => x.Image, "acme/web").Add(x => x.TagChanged, (string t) => chosen.Add(t)));
        Assert.NotEmpty(cut.FindAll(".gb-tp-listing"));

        cut.Find("#gb-tag").Input("1.0.0");
        Assert.Equal("1.0.0", chosen[^1]);
        page.Rig.Engine.BeforeRequest = null;
        held.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(["1.0.0"], Rows(cut)), Wait);
        Assert.Equal("1.0.0", cut.Find("#gb-tag").GetAttribute("value"));
    }

    [Fact]
    public async Task A_registry_asking_to_wait_is_counted_down_and_asked_again()
    {
        await using var page = new PageRig();
        var hub = Hub(page);
        hub.Tag("1.0.0", "sha256:a");
        hub.LimitedUntil = DateTimeOffset.UtcNow.AddSeconds(3);
        var cut = Picker(page, []);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-tp-problem")), Wait);

        // Listed again meanwhile (another sign-in): still waiting, its own countdown in place of the first.
        cut.Render(p => p.Add(x => x.Image, "acme/web").Add(x => x.RegistryId, 7));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-tp-problem")), Wait);
        cut.WaitForAssertion(() => Assert.Equal(["1.0.0"], Rows(cut)), Wait);
        Assert.Empty(cut.FindAll(".gb-tp-problem"));
    }

    [Fact]
    public async Task A_listing_overtaken_by_another_image_is_dropped()
    {
        await using var page = new PageRig();
        var web = Hub(page);
        web.Tag("1.0.0", "sha256:a");
        var api = new DockerHubStandIn("acme", "api");
        api.Tag("3.1.0", "sha256:b");
        page.Http.Answer = r => web.Answer(r) ?? api.Answer(r) ?? FakeHttp.Json("{}", HttpStatusCode.NotFound);
        var cut = Picker(page, []);
        Assert.Equal(["1.0.0"], Rows(cut));

        // The engine holds the next listing's first question; the image changes meanwhile, and that listing is dropped.
        var once = 0;
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/info", StringComparison.Ordinal) && Interlocked.Exchange(ref once, 1) == 0
            ? new TaskCompletionSource().Task : Task.CompletedTask;
        cut.Render(p => p.Add(x => x.Image, "acme/web").Add(x => x.RegistryId, 7));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref once) == 1, Wait));
        cut.Render(p => p.Add(x => x.Image, "acme/api").Add(x => x.RegistryId, null));
        cut.WaitForAssertion(() => Assert.Equal(["3.1.0"], Rows(cut)), Wait);
        Assert.Empty(cut.FindAll(".gb-tp-problem"));
    }

    // ---- helpers ----

    // Docker Hub's acme/web, the only thing the network answers.
    private static DockerHubStandIn Hub(PageRig page)
    {
        var hub = new DockerHubStandIn("acme", "web");
        page.Http.Answer = r => hub.Answer(r) ?? FakeHttp.Json("{}", HttpStatusCode.NotFound);
        return hub;
    }

    // The picker for acme/web, once it has listed its tags; what it selects goes into chosen.
    private static IRenderedComponent<TagPicker> Picker(PageRig page, List<string> chosen, string? preset = null)
    {
        var cut = page.Show<TagPicker>(p => p.Add(x => x.Image, "acme/web").Add(x => x.Preset, preset).Add(x => x.TagChanged, (string t) => chosen.Add(t)));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-tp-listing")), Wait);
        return cut;
    }

    private static List<string> Rows(IRenderedComponent<TagPicker> cut) => cut.FindAll(".gb-tp-row .gb-tp-tag").Select(t => t.TextContent).ToList();
}
