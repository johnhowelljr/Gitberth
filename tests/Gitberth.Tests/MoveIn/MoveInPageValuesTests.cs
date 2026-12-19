using Bunit;
using Gitberth.Components.MoveIn;
using Gitberth.MoveIn;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// What the Move in page says of the values hosts hide (bUnit, on PageRig): nothing about building anything on a host
/// while it reads (Move in only reads); Fly.io's token steps ask for an organization token with a short expiry, and say why.
/// </summary>
public sealed class MoveInPageValuesTests
{
    /// <summary>A host whose read of a project waits until the test lets it go.</summary>
    private sealed class SlowSource(HostKind host) : IMoveSource
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HostKind Host => host;
        public string Name => MovedFrom.HostName(host);
        public string? TokenPage => "https://host.example/tokens";
        public string TokenHelp => "A token of your account's.";

        public Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<HostTeam>>([]);

        public Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteProject>>([new RemoteProject("prj_1", "shop"), new RemoteProject("prj_2", "blog")]);

        public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
        {
            await Release.Task;
            return new MoveProject { Host = host, Id = projectId, Name = projectId };
        }
    }

    // The page on the host's projects, the ones named ticked.
    private static async Task<(PageRig Page, IRenderedComponent<MoveInPage> Cut)> ProjectsAsync(SlowSource source, params string[] projects)
    {
        var page = new PageRig();
        page.Services.AddSingleton(new MoveInService([source], new MoveInServiceTests.FakeSteps(), NullLogger<MoveInService>.Instance, page.Audit));
        var cut = page.Show<MoveInPage>();
        await page.PressAsync(() => cut.Find($"button[data-tip='{MoveHosts.Of(source.Host).Tip}']"));
        await page.TypeAsync(() => cut.Find("#mv-token"), "test-token-not-real");
        await page.PressAsync(() => PageRig.Button(cut, "Continue"));
        foreach (var name in projects)
            await page.PressAsync(() => cut.FindAll(".gb-mv-row").Single(r => r.TextContent.Contains(name, StringComparison.Ordinal)));
        return (page, cut);
    }

    [Fact]
    public async Task The_review_button_keeps_its_words_while_a_project_is_read()
    {
        var source = new SlowSource(HostKind.Netlify);
        var (page, cut) = await ProjectsAsync(source, "shop");
        await using var _ = page;

        var pressing = page.PressAsync(() => PageRig.Button(cut, "Review it"));

        cut.WaitForAssertion(() => Assert.True(PageRig.Button(cut, "Review it").HasAttribute("disabled")));
        Assert.DoesNotContain("one-time build", cut.Markup);
        source.Release.SetResult();
        await pressing;
    }

    [Fact]
    public async Task Flys_token_steps_ask_for_an_org_token_with_a_short_expiry_and_say_why()
    {
        var page = new PageRig();
        await using var _ = page;
        var cut = page.Show<TokenSteps>(p => p.Add(x => x.Kind, HostKind.Fly).Add(x => x.Page, "https://fly.io/docs/flyctl/tokens-create-org/"));

        var second = cut.FindAll(".gb-mv-howto-steps li")[1].TextContent;
        Assert.Contains("fly tokens create org <organization> --expiry 1h", second);
        Assert.Contains("this token can run env in one of each app's machines, which is how they come over", System.Text.RegularExpressions.Regex.Replace(second, @"\s+", " "));
        Assert.Contains("A read-only token (fly tokens create readonly) brings everything but the secrets' values.", System.Text.RegularExpressions.Regex.Replace(second, @"\s+", " "));
        Assert.Equal("https://fly.io/docs/flyctl/tokens-create-org/", cut.Find("a[data-tip='movein.token.page']").GetAttribute("href"));
        Assert.Equal("Apps with their fly.toml, processes, certificates and secrets.", MoveHosts.Of(HostKind.Fly).Card);
    }
}
