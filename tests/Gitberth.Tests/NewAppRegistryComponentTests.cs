using System.Net;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Docker;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Gitberth.Tests;

/// <summary>
/// New app › Registry image as someone uses it: Docker Hub searched as they type (moved through with the arrows, hidden and
/// cleared with Escape), a pasted reference or a popular tile picked, the credential chosen, and the image checked with its
/// registry before going on; and what it says when Docker or the database can't help. The tag picker is its own test's.
/// </summary>
public class NewAppRegistryComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static IReadOnlyList<IElement> Results<T>(IRenderedComponent<T> cut) where T : IComponent => cut.FindAll("#gb-reg-results [role=option]");

    private static IElement Box<T>(IRenderedComponent<T> cut) where T : IComponent => cut.Find("#gb-reg-search");

    private static string Status<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find(".gb-dh-foot [role=status]"));

    // Docker Hub's search answers with nginx's results, whatever is asked; anything else isn't found.
    private static HttpResponseMessage Hub(HttpRequestMessage request) =>
        request.RequestUri is { Host: "hub.docker.com", AbsolutePath: "/api/search/v4" }
            ? FakeHttp.Json(ImageKit.Fixture("DockerHub", "search-v4-nginx.json"))
            : FakeHttp.Json("{}", HttpStatusCode.NotFound);

    private static NewAppRig Rig()
    {
        var app = new NewAppRig();
        app.Page.ComponentFactories.AddStub<TagPicker>();
        app.Page.Http.Answer = Hub;
        return app;
    }

    [Fact]
    public async Task Docker_hub_is_searched_moved_through_hidden_and_cleared_and_the_image_picked_is_checked_with_its_registry()
    {
        await using var app = Rig();
        app.Image('6', ["nginx:1.27"], exposed: ["80/tcp"]);
        await app.Page.Rig.AddAsync(new RegistryCredential { Host = "docker.io", Username = "acme", ProtectedSecret = app.Page.Rig.Protector.Protect("dckr_pat_1") });
        await app.Page.Rig.AddAsync(new RegistryCredential { Host = "ghcr.io", Username = "octo", ProtectedSecret = app.Page.Rig.Protector.Protect("ghp_1") });
        app.Page.JSInterop.SetupVoid("gitberth.focusIn", _ => true).SetException(new JSException("The box is gone."));

        // Opened on a search: Docker Hub's results, the first one highlighted, nginx marked as on this host.
        var cut = app.Open("apps/new?image=nginx");
        cut.WaitForAssertion(() => Assert.True(Results(cut).Count > 3), Wait);
        Assert.Equal("nginx", Box(cut).GetAttribute("value"));
        Assert.Equal("true", Results(cut)[0].GetAttribute("aria-selected"));
        Assert.Contains("On this host: nginx:1.27", PageRig.Text(Results(cut).Single(r => r.QuerySelector(".gb-resrow-t")!.TextContent == "nginx")));

        // ↓ then ↑: back on the first.
        await Box(cut).KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("true", Results(cut)[1].GetAttribute("aria-selected"));
        await Box(cut).KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        Assert.Equal("true", Results(cut)[0].GetAttribute("aria-selected"));
        Assert.Equal("gb-reg-opt-0", Box(cut).GetAttribute("aria-activedescendant"));

        // Escape hides the results, then empties the box.
        await Box(cut).KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(Results(cut));
        Assert.Equal("false", Box(cut).GetAttribute("aria-expanded"));
        Assert.Equal("nginx", Box(cut).GetAttribute("value"));
        await Box(cut).KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal("", Box(cut).GetAttribute("value"));

        // A reference typed in full: its own row, used as typed; this host has it, so nothing is pulled.
        await Box(cut).TypeAsync("nginx:1.27");
        var typed = Assert.Single(Results(cut));
        Assert.Equal("nginx On this host: nginx:1.27 Docker Hub · as typed Use", PageRig.Text(typed));
        await PageRig.Button(typed, "Use").PressAsync();
        Assert.Equal("nginx:1.27 is on this host already: no pull.", Status(cut));
        var credential = cut.Find("#gb-reg-cred");
        Assert.Equal(["Automatic: acme on docker.io", "acme on docker.io", "octo on ghcr.io"], credential.QuerySelectorAll("option").Select(o => o.TextContent.Trim()));
        Assert.Contains("Matched by the registry's host.", PageRig.Text(cut.Find(".gb-dh-foot")));

        // Another image: back to the results (the box keeps its focus as best it can), then a popular tile.
        await PageRig.Button(cut, "Change image").PressAsync();
        Assert.Single(Results(cut));
        Assert.Empty(cut.FindAll(".gb-dh-picked"));
        await cut.FindAll(".gb-tile").Single(t => t.QuerySelector(".gb-tile-t")!.TextContent == "postgres").ClickAsync(new MouseEventArgs());
        Assert.Contains("postgres", PageRig.Text(cut.Find(".gb-dh-picked")));
        Assert.Equal("", Box(cut).GetAttribute("value"));

        // Signed in as octo on ghcr.io, by choice: said so.
        await cut.Find("#gb-reg-cred").ChangeToAsync(cut.FindAll("#gb-reg-cred option").Single(o => o.TextContent.Trim() == "octo on ghcr.io").GetAttribute("value")!);
        Assert.Contains("Used to pull it and to check for updates.", PageRig.Text(cut.Find(".gb-dh-foot")));
        await cut.Find("#gb-reg-cred").ChangeToAsync("");

        // Checked: asked while the registry thinks, then found; then refused; then not there.
        var held = new TaskCompletionSource();
        app.Engine.BeforeDistribution = () => held.Task;
        app.Docker.Distribution["docker.io/library/postgres:18"] = () => JsonNode.Parse(ImageKit.Fixture("Images", "distribution-postgres-18.json"))!.AsObject();
        var check = PageRig.Button(cut, "Check").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("Asking docker.io for postgres:18…", Status(cut)), Wait);
        held.SetResult();
        await check.WaitAsync(Wait);
        Assert.Matches(@"^Found · \d+ platforms · sha256:[0-9a-f]{12}… · pulled when it's created$", Status(cut));
        app.Docker.Distribution["docker.io/library/postgres:18"] = () => throw new DockerApiException(401, "unauthorized: authentication required");
        await PageRig.Button(cut, "Check").PressAsync();
        Assert.Equal("docker.io refused the sign-in: add a credential in Settings › Registries.", Status(cut));
        app.Docker.Distribution.Remove("docker.io/library/postgres:18");
        await PageRig.Button(cut, "Check").PressAsync();
        Assert.Contains("postgres:18", Status(cut));
        Assert.DoesNotContain("Found", Status(cut));

        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("postgres", cut.Find("#cfg-name").GetAttribute("value")), Wait);
    }

    [Fact]
    public async Task Docker_hub_asking_to_wait_is_counted_down_and_the_search_is_made_again_by_itself()
    {
        await using var app = Rig();
        var asked = 0;
        app.Page.Http.Answer = request =>
        {
            if (request.RequestUri is not { Host: "hub.docker.com", AbsolutePath: "/api/search/v4" }) return FakeHttp.Json("{}", HttpStatusCode.NotFound);
            if (Interlocked.Increment(ref asked) > 1) return Hub(request);
            var limited = FakeHttp.Json("""{"message":"Too Many Requests"}""", HttpStatusCode.TooManyRequests);
            limited.Headers.TryAddWithoutValidation("Retry-After", "1");
            return limited;
        };
        var cut = app.Open("apps/new?image=nginx");

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-dh-problem")), Wait);
        Assert.Empty(Results(cut));
        cut.WaitForAssertion(() => Assert.True(Results(cut).Count > 3), Wait);
        Assert.Empty(cut.FindAll(".gb-dh-problem"));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task Without_the_hosts_images_or_the_saved_sign_ins_it_still_searches_and_a_search_overtaken_by_typing_is_let_go()
    {
        await using var app = Rig();
        app.Engine.ListFails = new DockerApiException(500, "Docker's image store is busy.");
        await PageSteps.LoseAsync(app.Page, "Registries");
        // Docker can't say what it runs on, so each search asks it again, and the test holds that question.
        var gate = new TaskCompletionSource();
        gate.SetResult();
        app.Engine.InfoFails = true;
        app.Engine.BeforeInfo = ct => gate.Task.WaitAsync(ct);

        // One letter is no search: nothing is asked.
        var cut = app.Open("apps/new?image=n");
        cut.WaitForAssertion(() => Assert.Equal("n", Box(cut).GetAttribute("value")), Wait);
        Assert.Empty(Results(cut));
        Assert.DoesNotContain(app.Page.Http.Urls, u => u.Contains("search", StringComparison.Ordinal));

        // A search held, overtaken by more typing: the first is let go, the second answers.
        gate = new TaskCompletionSource();
        var first = Box(cut).TypeAsync("ng");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-dh-busy")), Wait);
        var second = Box(cut).TypeAsync("ngi");
        await first.WaitAsync(Wait);
        gate.SetResult();
        await second.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.True(Results(cut).Count > 3), Wait);
        Assert.Equal("ngi", Box(cut).GetAttribute("value"));
        Assert.Empty(cut.FindAll(".gb-dh-busy"));
        Assert.DoesNotContain(cut.FindAll(".gb-tag--good"), t => t.TextContent.Contains("On this host", StringComparison.Ordinal));

        // Picked: no sign-in to offer.
        await PageRig.Button(Results(cut)[1], "Use").PressAsync();
        Assert.Equal(["No credential (public image)"], cut.FindAll("#gb-reg-cred option").Select(o => o.TextContent.Trim()));
        await PageSteps.FindAsync(app.Page, "Registries");
    }
}
