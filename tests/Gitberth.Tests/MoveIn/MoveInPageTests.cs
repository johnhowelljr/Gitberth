using System.Net;
using System.Text;
using Bunit;
using Gitberth.Components.MoveIn;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.MoveIn;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// The Move in page as the owner uses it (bUnit, on PageRig): the hosts' cards, the token box (a password field, where to
/// make one, used once and forgotten), a token the host refuses, the team and the projects, the review (a box for a
/// value the host never shows again, Copy / Empty / Keep for a database), then the move's steps as they fill in; and New
/// app's host buttons, each opening Move in on its token with the steps to make one.
/// </summary>
public sealed class MoveInPageTests
{
    private const string Token = "test-token-not-real";

    /// <summary>A host that answers from memory: two teams, two projects, and the shop project read whole.</summary>
    private sealed class FakeSource : IMoveSource
    {
        public HostKind Host => HostKind.Vercel;
        public string Name => "Vercel";
        public string? TokenPage => "https://vercel.example/account/tokens";
        public string TokenHelp => "A token of your account's, which can read its projects.";
        /// <summary>Every call refused with this.</summary>
        public HostRefusedException? Refuse { get; init; }
        public HostAccess? LastAccess { get; private set; }

        public Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
        {
            LastAccess = access;
            if (Refuse is { } refused) throw refused;
            return Task.FromResult<IReadOnlyList<HostTeam>>([new HostTeam("", "you (your own account)"), new HostTeam("team_acme", "Acme")]);
        }

        /// <summary>The team's projects, as the pick list has them.</summary>
        public IReadOnlyList<RemoteProject> Listed { get; init; } = [new RemoteProject("prj_1", "shop", "https://github.com/acme/shop", "Next.js"), new RemoteProject("prj_2", "blog")];

        public Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
        {
            LastAccess = access;
            return Task.FromResult(Listed);
        }

        public Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
        {
            LastAccess = access;
            return Task.FromResult(Project());
        }

        /// <summary>The project read whole: the shop as its host gives it (nothing picked for its database), unless a test gives its own.</summary>
        public Func<MoveProject> Project { get; init; } = () => MoveInServiceTests.AsHostGivesIt(MoveInServiceTests.Shop());
    }

    // From the hosts' cards to the review of a project (the shop), as the owner gets there.
    private static async Task<IRenderedComponent<MoveInPage>> ReviewAsync(PageRig page, string project = "shop")
    {
        var cut = page.Show<MoveInPage>();
        await page.PressAsync(() => cut.Find("button[data-tip='movein.host.vercel']"));
        await page.TypeAsync(() => cut.Find("#mv-token"), Token);
        await page.PressAsync(() => PageRig.Button(cut, "Continue"));
        await page.PressAsync(() => cut.FindAll(".gb-choice").Single(b => b.TextContent.Contains("Acme", StringComparison.Ordinal)));
        await page.PressAsync(() => PageRig.Button(cut, "List its projects"));
        await page.PressAsync(() => cut.FindAll(".gb-mv-row").Single(r => r.TextContent.Contains(project, StringComparison.Ordinal)));
        await page.PressAsync(() => PageRig.Button(cut, "Review it"));
        return cut;
    }

    // An element's text as a browser shows it: its text nodes as they are, runs of spaces as one. Unlike PageRig.Text, words
    // the markup runs together stay together.
    private static string Shown(AngleSharp.Dom.IElement element) => System.Text.RegularExpressions.Regex.Replace(element.TextContent, @"\s+", " ").Trim();

    // Vercel's list with the owner's project on it.
    private static readonly IReadOnlyList<RemoteProject> Inkwells =
        [new RemoteProject("prj_9", "inkwell", "https://github.com/lanternworks/inkwell", "Next.js"), new RemoteProject("prj_2", "blog")];

    // inkwell (its repo private, and Gitberth with no GitHub token) and docs (a public repo), as Vercel has them.
    private static MoveProject InkwellAndDocs()
    {
        var project = MoveInServiceTests.Inkwell();
        project.Services.Add(new MoveService { Key = "svc-docs", Name = "docs", Code = new MoveCode("https://github.com/lanternworks/docs", "main") });
        return project;
    }

    // Reading a repo as GitClient does with no GitHub token: inkwell's wants one; every other repo is public.
    private static Exception? NoTokenForInkwell(string url, string? token) =>
        url.Contains("/inkwell", StringComparison.Ordinal) && token is null ? MoveInServiceTests.Refusal(url, MoveInServiceTests.NeedsToken) : null;

    [Fact]
    public async Task The_review_asks_for_access_to_a_repo_gitberth_cant_read_and_move_in_waits_for_it()
    {
        // The owner's move (2026-12-16) went ahead without a way to read inkwell's repo, and made nothing.
        var steps = new MoveInServiceTests.FakeSteps { Reads = NoTokenForInkwell };
        var (page, _, _) = Rig(new FakeSource { Listed = Inkwells, Project = InkwellAndDocs }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");

        // Above the projects: the repo Gitberth can't read, and how to give it access, step by step.
        var card = cut.Find("section.gb-mv-access");
        Assert.Contains("gb-mv-access", cut.FindAll(".gb-stack > section")[0].ClassName);
        Assert.Contains("Gitberth can't read lanternworks/inkwell yet.", PageRig.Text(card));
        var how = card.QuerySelectorAll("ol > li").Select(PageRig.Text).ToList();
        Assert.Equal(4, how.Count);
        Assert.StartsWith("Open GitHub's fine-grained tokens page, or your profile picture › Settings › Developer settings › Personal access tokens › Fine-grained tokens › Generate new token", how[0], StringComparison.Ordinal);
        Assert.Contains("under Repository access pick Only select repositories and choose lanternworks/inkwell", how[1], StringComparison.Ordinal);
        Assert.StartsWith("Under Permissions › Repository permissions set Contents to Read-only", how[2], StringComparison.Ordinal);
        Assert.Equal("Generate token, and copy it.", how[3]);
        // As a browser shows them, every word apart (a look at the page found "then underRepository access").
        Assert.Equal(how, card.QuerySelectorAll("ol > li").Select(Shown));
        var open = card.QuerySelector("ol a")!;
        Assert.Equal(("https://github.com/settings/personal-access-tokens/new", "_blank", "noopener"), (open.GetAttribute("href"), open.GetAttribute("target"), open.GetAttribute("rel")));
        // A box for the token that never shows what's typed, and Check and save.
        var box = card.QuerySelector("#mv-gh-token")!;
        Assert.Equal(("password", null), (box.GetAttribute("type"), box.GetAttribute("value")));
        Assert.True(PageRig.Button(card, "Check and save").HasAttribute("disabled"));

        // Move in waits, and says why beside it.
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Equal("Gitberth can't read 1 repository yet: give it access above, or untick inkwell.", Shown(cut.Find(".gb-mv-why")));

        // Unticking inkwell lifts it: docs can be read, and moves in on its own.
        await page.PressAsync(() => cut.Find("button[aria-label='Bring inkwell over']"));
        Assert.False(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".gb-mv-why"));
    }

    // inkwell and notes, both in private GitHub repos.
    private static MoveProject InkwellAndNotes()
    {
        var project = MoveInServiceTests.Inkwell();
        project.Services.Add(new MoveService { Key = "svc-notes", Name = "notes", Code = new MoveCode("https://github.com/lanternworks/notes", "main") });
        return project;
    }

    [Fact]
    public async Task Check_and_save_tries_the_token_on_the_repos_first_and_saves_it_only_once_it_reads_them_all()
    {
        const string InkwellOnly = "tok-inkwell-only";
        var steps = new MoveInServiceTests.FakeSteps();
        steps.Reads = (url, token) => (token ?? steps.Saved.LastOrDefault().Token) switch
        {
            MoveInServiceTests.GoodToken => null,
            InkwellOnly when url.Contains("/inkwell", StringComparison.Ordinal) => null,
            null => MoveInServiceTests.Refusal(url),
            _ => MoveInServiceTests.Refusal(url, "GitHub can't find it, or your token can't see it.", RepoRefusal.NotFound, hadToken: true),
        };
        var (page, _, _) = Rig(new FakeSource { Listed = Inkwells, Project = InkwellAndNotes }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");
        var card = () => cut.Find("section.gb-mv-access");
        Assert.Contains("Gitberth can't read 2 repositories yet: lanternworks/inkwell and lanternworks/notes.", PageRig.Text(card()));
        Assert.Equal("Gitberth can't read 2 repositories yet: give it access above, or untick inkwell and notes.", Shown(cut.Find(".gb-mv-why")));

        // A token that reads neither: refused with why, the box emptied, nothing saved.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), "tok-other");
        await page.PressAsync(() => PageRig.Button(card(), "Check and save"));
        Assert.Equal("This token can't read lanternworks/inkwell and lanternworks/notes: pick them under Repository access (step 2), with Contents set to Read-only (step 3). Nothing was saved.",
            cut.Find("section.gb-mv-access .gb-field-error").TextContent.Trim());
        Assert.Null(cut.Find("#mv-gh-token").GetAttribute("value"));
        Assert.True(PageRig.Button(card(), "Check and save").HasAttribute("disabled"));

        // One that reads only inkwell's: which is still missing.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), InkwellOnly);
        await page.PressAsync(() => PageRig.Button(card(), "Check and save"));
        Assert.Equal("This token reads lanternworks/inkwell, but lanternworks/notes is still missing from it: add it under Repository access (step 2). Nothing was saved.",
            cut.Find("section.gb-mv-access .gb-field-error").TextContent.Trim());
        Assert.Empty(steps.Saved);
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));

        // One that reads both: saved, every repo read again, and the card is one line that says so; Move in can go.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), MoveInServiceTests.GoodToken);
        await page.PressAsync(() => PageRig.Button(card(), "Check and save"));
        Assert.Equal([(GitHost.GitHub, MoveInServiceTests.GoodToken)], steps.Saved);
        Assert.Empty(cut.FindAll("section.gb-mv-access"));
        Assert.Equal("Token saved for octocat. Gitberth can read lanternworks/inkwell and lanternworks/notes now.", Shown(cut.Find(".gb-mv-access-ok")));
        Assert.False(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".gb-mv-why"));
        foreach (var typed in new[] { "tok-other", InkwellOnly, MoveInServiceTests.GoodToken })
            Assert.DoesNotContain(typed, cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_and_save_saves_the_github_token_as_settings_does_and_the_repo_is_read_with_it()
    {
        // The mover as Gitberth has it (GitAppFactory, GitTokens), with a GitHub whose git reads inkwell's repo only with
        // the right token, and whose API says who the token is.
        await using var page = new PageRig();
        page.Services.AddSingleton<IMoveSource>(new FakeSource { Listed = Inkwells, Project = MoveInServiceTests.Inkwell });
        var git = new GitServerStandIn();
        git.Branch("main", ("package.json", """{"name":"inkwell"}"""));
        var good = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + MoveInServiceTests.GoodToken));
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings)
        {
            Runner = (args, options, ct) => options.Environment?.GetValueOrDefault("GIT_CONFIG_VALUE_0") is var header && (args[0] != "ls-remote" || header == good)
                ? git.RunAsync(args, options, ct)
                : Task.FromResult(new ProcessResult(128, "", header is null ? "fatal: could not read Username for 'https://github.com': terminal prompts disabled"
                    : "remote: Repository not found.\nfatal: repository 'https://github.com/lanternworks/inkwell.git/' not found")),
        });
        page.Http.Answer = request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user" && request.Headers.Authorization?.Parameter == MoveInServiceTests.GoodToken
            ? FakeHttp.Json("""{"login":"lanternworks"}""") : FakeHttp.Json("{}", HttpStatusCode.NotFound);
        var cut = await ReviewAsync(page, "inkwell");
        var card = () => cut.Find("section.gb-mv-access");
        Assert.Contains("Gitberth can't read lanternworks/inkwell yet.", PageRig.Text(card()));

        // One that can't read it isn't saved: Settings has none, and the audit log nothing of one.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), "tok-other");
        await page.PressAsync(() => PageRig.Button(card(), "Check and save"));
        Assert.StartsWith("This token can't read lanternworks/inkwell: pick it under Repository access (step 2)", cut.Find("section.gb-mv-access .gb-field-error").TextContent.Trim(), StringComparison.Ordinal);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));
        Assert.DoesNotContain(page.Audit.Entries, e => e.Action.StartsWith("settings.github", StringComparison.Ordinal));

        // One that can is saved as Settings › GitHub access saves it: encrypted, who it signs in as, and its audit entry.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), MoveInServiceTests.GoodToken);
        await page.PressAsync(() => PageRig.Button(card(), "Check and save"));
        Assert.Equal(MoveInServiceTests.GoodToken, await page.Rig.Settings.GetSecretAsync(SettingKeys.GitHubToken));
        Assert.NotEqual(MoveInServiceTests.GoodToken, await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));
        Assert.Equal("lanternworks", await page.Rig.Settings.GetAsync(SettingKeys.GitHubLogin));
        var saved = Assert.Single(page.Audit.Entries, e => e.Action == "settings.github.token.saved");
        Assert.Equal(("Saved the GitHub token for lanternworks.", "GitHub token", Audit.AuditOutcome.Succeeded), (saved.Summary, saved.Target, saved.Outcome));
        Assert.Equal([("Signs in as", (string?)null, (string?)"lanternworks")], saved.Changes.Select(c => (c.Field, c.From, c.To)));
        // Then read with it: the card is the one line, and Move in can go.
        Assert.Equal("Token saved for lanternworks. Gitberth can read lanternworks/inkwell now.", Shown(cut.Find(".gb-mv-access-ok")));
        Assert.False(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.DoesNotContain(MoveInServiceTests.GoodToken, cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Move_in_reads_every_repo_again_and_doesnt_start_when_one_cant_be_read_any_more()
    {
        var gone = false;
        var steps = new MoveInServiceTests.FakeSteps { Reads = (url, _) => gone ? MoveInServiceTests.Refusal(url, MoveInServiceTests.NeedsToken) : null };
        var (page, mover, _) = Rig(new FakeSource { Listed = Inkwells, Project = MoveInServiceTests.Inkwell }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");
        // Read from the start: nothing to say about it.
        Assert.Empty(cut.FindAll("section.gb-mv-access, .gb-mv-access-ok, .gb-mv-why"));
        Assert.False(PageRig.Button(cut, "Move in").HasAttribute("disabled"));

        // The token was removed in Settings meanwhile: Move in reads the repo again, and nothing starts.
        gone = true;
        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        Assert.Null(mover.Newest);
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
        var banner = cut.FindAll(".gb-banner").Single(b => b.TextContent.Contains("It didn't start", StringComparison.Ordinal));
        Assert.Equal("Gitberth read the repositories again as the move was to start, and can't read lanternworks/inkwell any more, so nothing was made: see Repository access above.",
            PageRig.Text(banner.QuerySelector(".gb-banner-sub")!));
        Assert.Contains("Gitberth can't read lanternworks/inkwell yet.", PageRig.Text(cut.Find("section.gb-mv-access")));
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_repo_typed_on_the_review_is_read_at_once()
    {
        // Fly.io doesn't say where an app's code is: the owner types it, and Gitberth reads it as soon as it's typed.
        var steps = new MoveInServiceTests.FakeSteps { Reads = NoTokenForInkwell };
        var project = new MoveProject { Host = HostKind.Vercel, Id = "prj_9", Name = "inkwell", Services = [new MoveService { Key = "svc", Name = "inkwell", Code = new MoveCode(null) }] };
        var (page, _, _) = Rig(new FakeSource { Listed = Inkwells, Project = () => project }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");
        Assert.Empty(steps.ReadCalls);
        Assert.Empty(cut.FindAll("section.gb-mv-access"));

        await page.ChangeToAsync(() => cut.Find("#mv-0-0-repo"), "https://github.com/lanternworks/inkwell");
        Assert.Equal(["https://github.com/lanternworks/inkwell"], steps.ReadCalls);
        Assert.Contains("Gitberth can't read lanternworks/inkwell yet.", PageRig.Text(cut.Find("section.gb-mv-access")));
        // A change that isn't a repo's reads nothing again.
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-branch"), "release");
        Assert.Single(steps.ReadCalls);
    }

    [Fact]
    public async Task A_gitlab_project_another_hosts_repo_and_a_host_out_of_reach_each_say_their_own_way_in()
    {
        var steps = new MoveInServiceTests.FakeSteps
        {
            Reads = (url, _) => url switch
            {
                _ when url.Contains("gitlab.com", StringComparison.Ordinal) =>
                    MoveInServiceTests.Refusal(url, "acme/api needs a GitLab token. Add one in Settings › GitLab (read_api and read_repository scopes)."),
                _ when url.Contains("bitbucket.org", StringComparison.Ordinal) =>
                    MoveInServiceTests.Refusal(url, "acme/site needs a sign-in. Add Bitbucket in Settings › Git hosts, with an API token or app password."),
                _ => MoveInServiceTests.Refusal(url, "Can't reach github.com. Check the host's internet connection and DNS.", refusal: null),
            },
        };
        var project = new MoveProject
        {
            Host = HostKind.Vercel, Id = "prj_3", Name = "acme",
            Services =
            [
                new MoveService { Key = "api", Name = "api", Code = new MoveCode("https://gitlab.com/acme/api") },
                new MoveService { Key = "site", Name = "site", Code = new MoveCode("https://bitbucket.org/acme/site") },
                new MoveService { Key = "web", Name = "web", Code = new MoveCode("https://github.com/acme/web") },
            ],
        };
        var (page, _, _) = Rig(new FakeSource { Listed = [new RemoteProject("prj_3", "acme"), new RemoteProject("prj_2", "blog")], Project = () => project }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "acme");
        var card = cut.Find("section.gb-mv-access");
        var text = PageRig.Text(card);

        Assert.Contains("Gitberth can't read 3 repositories yet: acme/api, acme/site and acme/web.", text, StringComparison.Ordinal);
        // Out of reach: why, and no token to give for it (no GitHub steps).
        Assert.Contains("acme/web: Can't reach github.com. Check the host's internet connection and DNS.", text, StringComparison.Ordinal);
        Assert.Empty(card.QuerySelectorAll("#mv-gh-token"));
        // GitLab: its steps and scopes, its tokens page on Gitberth's GitLab, and a box of its own.
        var how = card.QuerySelectorAll("ol > li").Select(Shown).ToList();
        Assert.Equal(
        [
            "Open GitLab's personal access tokens page, or your avatar › Edit profile › Access tokens › Add new token.",
            "Name it, and tick the read_api and read_repository scopes (or api, for deploys reported on GitLab and its project hook too). Its user must be a member of acme/api.",
            "Create personal access token, and copy it.",
        ], how);
        Assert.Equal("https://gitlab.com/-/user_settings/personal_access_tokens", card.QuerySelector("ol a")!.GetAttribute("href"));
        Assert.Equal("password", card.QuerySelector("#mv-gl-token")!.GetAttribute("type"));
        // Another Git host: its sign-in in Settings › Git hosts, in a new tab, with no box.
        Assert.Equal("acme/site is on Bitbucket: add its token in Settings › Git hosts, then press Check again.", Shown(card.QuerySelector(".gb-mv-access-elsewhere")!));
        var hosts = card.QuerySelector("a[href='settings#git-hosts']")!;
        Assert.Equal(("_blank", "noopener"), (hosts.GetAttribute("target"), hosts.GetAttribute("rel")));
        Assert.Equal("Gitberth can't read 3 repositories yet: give it access above, or untick api, site and web.", Shown(cut.Find(".gb-mv-why")));

        // Check again reads every one again.
        steps.ReadCalls.Clear();
        await page.PressAsync(() => PageRig.Button(cut.Find("section.gb-mv-access"), "Check again"));
        Assert.Equal(["https://gitlab.com/acme/api", "https://bitbucket.org/acme/site", "https://github.com/acme/web"], steps.ReadCalls);
    }

    [Fact]
    public async Task A_move_that_made_nothing_says_so_first_with_why_and_never_moved_in()
    {
        // The owner's move (2026-12-16) ended "Moved in from Vercel", "Moved in, with some steps left", and the reason
        // under Left for you: it had made nothing.
        var (page, mover, _) = Rig(new FakeSource(), new MoveInServiceTests.FakeSteps { Fails = ("inkwell", new GitException(MoveInServiceTests.NeedsToken)) });
        await using var _ = page;
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [MoveInServiceTests.Inkwell()]);
        await job.Completion;
        page.Nav.NavigateTo($"apps/move-in?job={job.Id}");
        var cut = page.Show<MoveInPage>();

        // A red, plain headline, with the reason first.
        var card = cut.Find(".gb-mv-job section");
        Assert.Contains("gb-sec--failed", card.ClassName);
        Assert.Contains("gb-mv-nothing", card.ClassName);
        Assert.Equal("inkwell wasn't moved in", PageRig.Text(card.QuerySelector(".gb-h3")!));
        Assert.Equal(MoveInServiceTests.NeedsToken, PageRig.Text(card.QuerySelector(".gb-sec-head p")!));
        // Never "Moved in", and nothing left to finish of what isn't here; only Move in more.
        Assert.DoesNotContain("Moved in", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Left for you", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Check each app on its LAN address", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(["Move in more"], cut.FindAll(".gb-mv-job .gb-row .gb-btn").Select(b => b.TextContent.Trim()));

        // Opened again without its address: the hosts, under a red line that says it made nothing, and why.
        page.Nav.NavigateTo("apps/move-in");
        var again = page.Show<MoveInPage>();
        var banner = again.Find(".gb-banner");
        Assert.Contains("gb-tone-critical", banner.ClassName);
        Assert.Equal("Your last move made nothing: inkwell wasn't moved in", PageRig.Text(banner.QuerySelector(".gb-banner-title")!));
        Assert.Equal(MoveInServiceTests.NeedsToken, PageRig.Text(banner.QuerySelector(".gb-banner-sub")!));
        Assert.DoesNotContain("0 apps made", again.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_that_made_some_apps_moved_in_and_says_which_project_wasnt()
    {
        var (page, mover, _) = Rig(new FakeSource(), new MoveInServiceTests.FakeSteps { Fails = ("inkwell", new GitException(MoveInServiceTests.NeedsToken)) });
        await using var _ = page;
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [MoveInServiceTests.Shop(), MoveInServiceTests.Inkwell()]);
        await job.Completion;
        page.Nav.NavigateTo($"apps/move-in?job={job.Id}");
        var cut = page.Show<MoveInPage>();

        // The shop came over: it moved in, with steps left; inkwell says why it didn't, under its name.
        Assert.Equal("Moved in from Vercel", PageRig.Text(cut.Find(".gb-mv-job section .gb-h3")));
        Assert.Contains("Moved in, with some steps left", cut.Markup, StringComparison.Ordinal);
        Assert.Equal($"inkwell wasn't moved in: {MoveInServiceTests.NeedsToken}", Shown(cut.Find(".gb-mv-unmoved")));
        // Left for you is the shop's: nothing of inkwell's.
        Assert.DoesNotContain(job.Todo, t => t.StartsWith("inkwell:", StringComparison.Ordinal));
        Assert.Contains("Left for you", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_review_changes_each_apps_role_port_health_path_release_command_and_schedules_and_the_move_makes_them_so()
    {
        var source = new FakeSource
        {
            Project = () =>
            {
                var shop = MoveInServiceTests.Shop();
                var web = shop.Services[0];
                web.Port = 3000;
                web.Schedules.AddRange([new MoveSchedule("digest", "0 8 * * 1", "npm run digest"), new MoveSchedule("sitemap", "0 1 * * *", "npm run sitemap", "America/New_York")]);
                shop.Services[1] = new MoveService
                {
                    Key = "svc-jobs", Name = "jobs", Role = ServiceRole.Worker, Code = shop.Services[1].Code, Variables = shop.Services[1].Variables,
                    MemoryMb = 512, Cpus = 1, Domains = [new MoveDomain { Hostname = "jobs.shop.example.com" }],
                };
                shop.Services.Add(new MoveService { Key = "svc-search", Name = "search", Code = new MoveCode(null, Image: "getmeili/meilisearch:v1.12"), Port = 7700 });
                return shop;
            },
        };
        var (page, mover, steps) = Rig(source);
        await using var _ = page;
        var cut = await ReviewAsync(page);

        // What each app runs as: a web app, private or a worker as the owner chooses; a scheduled job stays one.
        var roles = cut.FindAll(".gb-mv-svc").Select(s => s.QuerySelectorAll(".gb-seg-btn.on").Select(b => b.TextContent.Trim()).FirstOrDefault()).ToList();
        Assert.Equal(new string?[] { "Web app", "Worker", null, "Web app" }, roles);
        Assert.Equal("A scheduled job", cut.Find("input[aria-label='What nightly runs as']").GetAttribute("value"));
        // The host's port, health path and release command, each in a box of its own; a worker has no port, and its
        // domains aren't added; its limits are only listed, changed on the app's Settings once it's made.
        Assert.Equal(("3000", "/health", "npm run migrate"), (cut.Find("#mv-0-0-port").GetAttribute("value"), cut.Find("#mv-0-0-health").GetAttribute("value"), cut.Find("#mv-0-0-release").GetAttribute("value")));
        Assert.Empty(cut.FindAll("#mv-0-1-port"));
        Assert.Contains("A worker answers no visitors, so its domains (jobs.shop.example.com) aren't added.", cut.Markup);
        Assert.Contains("512 MB of memory, 1 CPU", cut.Markup);
        Assert.Contains("change them on its Settings › Resources once it's made", cut.Markup);
        Assert.Empty(cut.FindAll("input[id^='mv-0-1-mem'], input[id^='mv-0-1-cpu']"));
        Assert.Contains("check the hours of the ones that ran in another", cut.Markup);
        // A service that ran an image shows it, with nothing of a repo's to fill in or build.
        Assert.Equal(("getmeili/meilisearch:v1.12", true), (cut.Find("#mv-0-3-image").GetAttribute("value"), cut.Find("#mv-0-3-image").HasAttribute("readonly")));
        Assert.Empty(cut.FindAll("#mv-0-3-repo, #mv-0-3-branch, #mv-0-3-build"));
        Assert.Equal("7700", cut.Find("#mv-0-3-port").GetAttribute("value"));

        // Changed: the port, the health path, the release command; the worker made a web app (its port shows), the web app
        // a private one (its domains then aren't added).
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-port"), "8080");
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-release"), "npm run db:migrate");
        await page.PressAsync(() => cut.FindAll(".gb-mv-svc")[1].QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Web app"));
        Assert.NotEmpty(cut.FindAll("#mv-0-1-port"));
        await page.PressAsync(() => cut.FindAll(".gb-mv-svc")[0].QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Private"));
        Assert.Contains("A private web app answers no visitors, so its domains (shop.example.com and www.shop.example.com) aren't added.", cut.Markup);

        // What can't be is said where it is, and holds the move back until it's fixed.
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-health"), "ready");
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-sched-0-cron"), "every monday");
        await page.ChangeToAsync(() => cut.Find("#mv-0-1-port"), "70000");
        Assert.Contains("A health path starts with /, like /health, and has no spaces.", cut.Markup);
        Assert.Contains("A port is from 1 to 65535.", cut.Markup);
        Assert.Contains("3 things to fill in", cut.Markup);
        Assert.Contains("shop of shop: a health path starts with /", cut.Markup);
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-health"), "/ready");
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-sched-0-cron"), "30 7 * * 1");
        await page.ChangeToAsync(() => cut.Find("#mv-0-1-port"), "9000");
        Assert.DoesNotContain("to fill in", cut.Markup);

        // A schedule changed, one left out; the scheduled job's own changed too.
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-sched-0-command"), "npm run weekly-digest");
        await page.PressAsync(() => cut.Find("button[aria-label='Leave out the schedule sitemap']"));
        Assert.Empty(cut.FindAll("#mv-0-0-sched-1-name"));
        await page.ChangeToAsync(() => cut.Find("#mv-0-2-sched-0-cron"), "0 4 * * *");
        await page.ChangeToAsync(() => cut.Find("#mv-0-2-sched-0-name"), "purge");

        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        await mover.Newest!.Completion;

        // The move made them so: the port and health path, the release command, the roles, the schedules as left.
        var (shop, jobs) = (steps.Requests[0], steps.Requests[1]);
        Assert.Equal((8080, "/ready", true), (shop.Port, shop.HealthPath, shop.Web));
        Assert.Equal((9000, true), (jobs.Port, jobs.Web));
        Assert.Contains("release gb-shop npm run db:migrate", steps.Calls);
        Assert.Contains("schedule gb-shop digest 30 7 * * 1 npm run weekly-digest", steps.Calls);
        Assert.Contains("schedule gb-shop purge 0 4 * * * npm run cleanup", steps.Calls);
        Assert.DoesNotContain(steps.Calls, c => c.Contains("sitemap", StringComparison.Ordinal));
        // The private web app's domains weren't added; the worker made a web app had none to add but its own.
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("domain 1 ", StringComparison.Ordinal) || c.StartsWith("redirect", StringComparison.Ordinal));
        Assert.Contains("domain 2 jobs.shop.example.com", steps.Calls);
        // The image's app: made from it, started last.
        Assert.Contains("image search getmeili/meilisearch:v1.12", steps.Calls);
        Assert.Equal("start 3", steps.Calls[^1]);
        Assert.Equal(7700, steps.Images.Single().Service.Port);
    }

    private static (PageRig Page, MoveInService Mover, MoveInServiceTests.FakeSteps Steps) Rig(FakeSource source, MoveInServiceTests.FakeSteps? steps = null)
    {
        var page = new PageRig();
        steps ??= new MoveInServiceTests.FakeSteps();
        var mover = new MoveInService([source], steps, NullLogger<MoveInService>.Instance, page.Audit);
        page.Services.AddSingleton(mover);
        return (page, mover, steps);
    }

    [Fact]
    public async Task The_owner_picks_the_host_gives_a_token_picks_a_team_and_a_project_reviews_it_and_follows_the_move()
    {
        var source = new FakeSource();
        var (page, mover, steps) = Rig(source);
        await using var _ = page;
        var cut = page.Show<MoveInPage>();

        // Every host has its card, with a plain mark; one without a source in this build can't be picked yet.
        Assert.Equal(7, cut.FindAll(".gb-mv-hosts .gb-srccard").Count);
        Assert.True(cut.Find("button[data-tip='movein.host.heroku']").HasAttribute("disabled"));
        await page.PressAsync(() => cut.Find("button[data-tip='movein.host.vercel']"));

        // The token: a password box that never shows what's typed, where to make one (a new tab), used once and forgotten.
        var box = cut.Find("#mv-token");
        Assert.Equal(("password", null), (box.GetAttribute("type"), box.GetAttribute("value")));
        var make = cut.Find("a[data-tip='movein.token.page']");
        Assert.Equal(("https://vercel.example/account/tokens", "_blank", "noopener"), (make.GetAttribute("href"), make.GetAttribute("target"), make.GetAttribute("rel")));
        Assert.Contains("Used once and forgotten", cut.Markup);
        Assert.Contains(source.TokenHelp, cut.Markup);
        Assert.True(PageRig.Button(cut, "Continue").HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#mv-token"), Token);
        await page.PressAsync(() => PageRig.Button(cut, "Continue"));

        // Two teams: one is picked, then its projects are listed.
        Assert.True(PageRig.Button(cut, "List its projects").HasAttribute("disabled"));
        await page.PressAsync(() => cut.FindAll(".gb-choice").Single(b => b.TextContent.Contains("Acme", StringComparison.Ordinal)));
        await page.PressAsync(() => PageRig.Button(cut, "List its projects"));
        Assert.Equal(new HostAccess(HostKind.Vercel, Token, "team_acme"), source.LastAccess);
        Assert.Equal(2, cut.FindAll(".gb-mv-row").Count);
        Assert.Contains("https://github.com/acme/shop · Next.js", cut.Markup);
        await page.PressAsync(() => cut.FindAll(".gb-mv-row").Single(r => r.TextContent.Contains("shop", StringComparison.Ordinal)));
        Assert.Equal("true", cut.FindAll(".gb-mv-row").Single(r => r.TextContent.Contains("shop", StringComparison.Ordinal)).GetAttribute("aria-checked"));
        await page.PressAsync(() => PageRig.Button(cut, "Review it"));

        // The review: each app's code and how it's built, editable; a secret masked; a box for the value the host never
        // shows again; the database's choice; the domains with their DNS left alone; the notes.
        Assert.Equal("https://github.com/acme/shop", cut.Find("#mv-0-0-repo").GetAttribute("value"));
        Assert.Equal("npm run build", cut.Find("#mv-0-0-build").GetAttribute("value"));
        Assert.DoesNotContain("prod-value-not-real", cut.Markup);
        Assert.Contains("DNS stays where it is", cut.Markup);
        await page.ChangeToAsync(() => cut.Find("#mv-0-0-branch"), "release");
        await page.TypeAsync(() => cut.Find("input[aria-label=\"MAIL_TOKEN's value\"]"), "typed-mail-not-real");
        // The database: none of its choices picked, the host's suggestion beside them, and Move in waiting for one.
        var store = () => cut.Find(".gb-mv-store");
        Assert.Equal(["Copy it here", "Start empty here", "Leave it where it is"], store().QuerySelectorAll(".gb-seg-btn").Select(b => b.TextContent.Trim()));
        Assert.Empty(store().QuerySelectorAll(".gb-seg-btn.on"));
        Assert.Equal("Suggested: Copy it here. Vercel gave an address Gitberth can copy its data from.", Shown(store().QuerySelector(".gb-mv-hint")!));
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Equal("Pick what happens to shop-db.", Shown(cut.Find(".gb-mv-why--pick")));
        Assert.Contains("Pick what happens to shop-db.", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("#mv-0-db-0-where"));
        // Start empty here: where it goes. This Gitberth has no Postgres server yet, so a new one is all there is: picked, and shown.
        await page.PressAsync(() => store().QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Start empty here"));
        Assert.Equal("true", store().QuerySelector(".gb-seg-btn.on")!.GetAttribute("aria-checked"));
        Assert.Equal(["A new Postgres server"], cut.FindAll("#mv-0-db-0-where option").Select(o => o.TextContent.Trim()));
        Assert.StartsWith("Set up by the move first", Shown(store().QuerySelector(".gb-mv-where .gb-help")!), StringComparison.Ordinal);
        Assert.Equal("Gitberth sets DATABASE_URL of shop from the new database at every deploy; PGHOST and PGPASSWORD of jobs get its address too, in every scope they had. " +
                     "Each URL keeps its own options, without the old host's TLS: Gitberth's network has none.", Shown(store().QuerySelector(".gb-mv-db-vars")!));
        Assert.Equal("shop-db Postgres · used by shop (DATABASE_URL) and jobs (PGHOST and PGPASSWORD)", Shown(store().QuerySelector(".gb-mv-db-head")!).Split(" Copy it here")[0]);
        // Each variable that held its address says what it gets, under its old value.
        string Gets(string key) => Shown(cut.FindAll(".gb-mv-var").Single(r => r.QuerySelector(".gb-mv-var-k")!.TextContent == key).QuerySelector(".gb-mv-var-db")!);
        Assert.Equal(("Gitberth sets it from the new database at every deploy.", "Gets the new database's host.", "Gets the new database's password."),
            (Gets("DATABASE_URL"), Gets("PGHOST"), Gets("PGPASSWORD")));
        Assert.Empty(cut.FindAll(".gb-mv-var").Single(r => r.QuerySelector(".gb-mv-var-k")!.TextContent == "NEXT_PUBLIC_SITE").QuerySelectorAll(".gb-mv-var-db"));
        Assert.Empty(cut.FindAll(".gb-mv-why--pick"));

        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        var job = mover.Newest!;
        await job.Completion;
        cut.WaitForAssertion(() => Assert.Contains("Check each app on its LAN address, then switch each domain over with Point it here, on its app's Network tab.", cut.Markup));
        Assert.EndsWith($"apps/move-in?job={job.Id}", page.Nav.Uri, StringComparison.Ordinal);
        Assert.Contains("Make shop (a web app)", cut.Markup);
        Assert.Contains("First deploy of shop", cut.Markup);
        Assert.NotEmpty(cut.FindAll("a[href='apps/gb-shop']"));
        // What the review said is what was moved: the branch changed, the value typed, an empty database (no copy) on a new
        // server, set up first.
        Assert.Equal("release", steps.Requests[0].Branch);
        Assert.Contains(steps.Requests[0].Variables, v => v is { Key: "MAIL_TOKEN", Value: "typed-mail-not-real" });
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("import", StringComparison.Ordinal));
        Assert.True(steps.Calls.IndexOf("new server") < steps.Calls.IndexOf("database gb-shop Postgres DATABASE_URL on postgres-2"));
        Assert.Contains("Set up a new Postgres server", cut.Markup);
        Assert.DoesNotContain(Token, cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_the_host_refuses_sends_the_owner_back_to_the_token_box_with_its_message()
    {
        var source = new FakeSource { Refuse = new HostRefusedException("Vercel didn't accept the token: it's wrong, expired or can't read projects.", tokenProblem: true) };
        var (page, _, _) = Rig(source);
        await using var _ = page;
        var cut = page.Show<MoveInPage>();
        await page.PressAsync(() => cut.Find("button[data-tip='movein.host.vercel']"));
        await page.TypeAsync(() => cut.Find("#mv-token"), Token);
        await page.PressAsync(() => PageRig.Button(cut, "Continue"));

        Assert.Equal("Vercel didn't accept the token: it's wrong, expired or can't read projects.", cut.Find(".gb-field-error").TextContent.Trim());
        // The box is there to try another, emptied: Continue waits for one.
        Assert.Null(cut.Find("#mv-token").GetAttribute("value"));
        Assert.True(PageRig.Button(cut, "Continue").HasAttribute("disabled"));
        Assert.DoesNotContain(Token, cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_move_under_way_shows_when_the_page_is_opened_again()
    {
        var (page, mover, _) = Rig(new FakeSource());
        await using var _ = page;
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [MoveInServiceTests.Shop()]);
        await job.Completion;
        page.Nav.NavigateTo($"apps/move-in?job={job.Id}");
        var cut = page.Show<MoveInPage>();
        Assert.Contains("Moved in from Vercel", cut.Markup);
        Assert.Contains("shop: 2 apps made.", cut.Markup);

        // Opened without its address once it ended: the hosts, with a line about it and a way back to its steps.
        page.Nav.NavigateTo("apps/move-in");
        var again = page.Show<MoveInPage>();
        Assert.Contains("Your last move ended", again.Markup);
        Assert.NotEmpty(again.FindAll($"a[href='apps/move-in?job={job.Id}']"));
    }

    [Fact]
    public async Task New_app_has_a_button_per_host_under_the_sources_each_opening_move_in_on_its_token()
    {
        await using var rig = new NewAppRig();
        var cut = rig.Open();

        // No bar under the sources any more (the owner: "front and center like the others"): a card per host, the
        // sources' own card, each with its name, what comes over, and Move in on that host's token.
        Assert.Empty(cut.FindAll(".gb-srccard--wide"));
        var cards = cut.FindAll(".gb-mv-from a.gb-srccard");
        Assert.Equal(
            [
                ("Vercel", "apps/move-in?host=vercel", "movein.host.vercel"), ("Netlify", "apps/move-in?host=netlify", "movein.host.netlify"),
                ("Heroku", "apps/move-in?host=heroku", "movein.host.heroku"), ("Render", "apps/move-in?host=render", "movein.host.render"),
                ("Railway", "apps/move-in?host=railway", "movein.host.railway"), ("Fly.io", "apps/move-in?host=fly", "movein.host.fly"),
            ],
            cards.Select(c => (c.QuerySelector(".gb-srccard-t")!.TextContent, c.GetAttribute("href"), c.GetAttribute("data-tip"))).ToArray());
        Assert.All(cards, c => Assert.False(string.IsNullOrWhiteSpace(c.QuerySelector(".gb-srccard-d")!.TextContent)));
        // Each shows its logo; Heroku, which the icon set doesn't have, its first letter.
        Assert.Equal(5, cut.FindAll(".gb-mv-from svg.gb-mv-logo").Count);
        Assert.Equal("H", cut.Find(".gb-mv-from .gb-mv-letter").TextContent);
        // The group's heading with its tip, and the way in without a token: a repo's own host files.
        Assert.Contains("Move in from another host", cut.Find("#gb-mv-from-t").TextContent);
        Assert.Single(cut.FindAll("#gb-mv-from-t [data-tip='newapp.source.move-in']"));
        var repo = cut.Find("a.gb-mv-from-repo");
        Assert.Equal(("apps/move-in?host=repo", "movein.host.repo"), (repo.GetAttribute("href"), repo.GetAttribute("data-tip")));
    }

    [Fact]
    public async Task Move_in_opened_from_a_hosts_button_starts_on_its_token_with_the_steps_to_make_one()
    {
        var (page, _, _) = Rig(new FakeSource());
        await using var _ = page;
        page.Nav.NavigateTo("apps/move-in?host=vercel");
        var cut = page.Show<MoveInPage>();

        // Straight to the token: the box, and where to make one, step by step, the first step linking the host's page.
        Assert.Equal("password", cut.Find("#mv-token").GetAttribute("type"));
        Assert.Contains("Where from · Vercel", cut.Markup);
        var steps = cut.FindAll(".gb-mv-howto-steps li");
        Assert.Equal(3, steps.Count);
        Assert.Contains("Account Settings › Tokens", steps[0].TextContent);
        Assert.Equal("https://vercel.example/account/tokens", steps[0].QuerySelector("a[data-tip='movein.token.page']")!.GetAttribute("href"));
        Assert.Contains("Scope", steps[1].TextContent);
        Assert.Contains("Vercel shows it only once", steps[2].TextContent);

        // Where from still leads back to the hosts; the address doesn't pick the host again.
        await page.PressAsync(() => PageRig.Button(cut, "Back"));
        Assert.Equal(7, cut.FindAll(".gb-mv-hosts .gb-srccard").Count);
        Assert.Empty(cut.FindAll("#mv-token"));
    }

    [Fact]
    public async Task An_address_that_names_no_host_or_one_not_in_this_build_opens_on_the_hosts()
    {
        var (page, _, _) = Rig(new FakeSource());
        await using var _ = page;
        page.Nav.NavigateTo("apps/move-in?host=nowhere");
        var cut = page.Show<MoveInPage>();
        Assert.Equal(7, cut.FindAll(".gb-mv-hosts .gb-srccard").Count);
        // Heroku has no source in this rig: its card can't be picked, and its address leaves the hosts shown.
        page.Nav.NavigateTo("apps/move-in?host=heroku");
        var heroku = page.Show<MoveInPage>();
        Assert.Empty(heroku.FindAll("#mv-token"));
        Assert.Equal(7, heroku.FindAll(".gb-mv-hosts .gb-srccard").Count);
    }

    [Theory]
    [InlineData(HostKind.Vercel, "Account Settings › Tokens", "Vercel shows it only once")]
    [InlineData(HostKind.Netlify, "User settings › Applications", "Netlify shows it only once")]
    [InlineData(HostKind.Heroku, "Account settings › Applications", "Heroku shows it only once")]
    [InlineData(HostKind.Render, "Account Settings › API Keys", "Render shows it only once")]
    [InlineData(HostKind.Railway, "Account Settings › Tokens", "Railway shows it only once")]
    [InlineData(HostKind.Fly, "fly orgs list", "starting with FlyV1")]
    public async Task Every_hosts_token_comes_with_three_steps_the_first_on_the_hosts_own_page(HostKind kind, string first, string last)
    {
        var (page, _, _) = Rig(new FakeSource());
        await using var _ = page;
        var cut = page.Show<TokenSteps>(p => p.Add(x => x.Kind, kind).Add(x => x.Page, "https://host.example/tokens"));
        var steps = cut.FindAll(".gb-mv-howto-steps li");
        Assert.Equal(3, steps.Count);
        Assert.Contains(first, steps[0].TextContent);
        Assert.Contains(last, steps[2].TextContent);
        // The host's page opens in a new tab, from the first step (Fly's from the second: its first is the command line).
        var link = cut.Find("a[data-tip='movein.token.page']");
        Assert.Equal(("https://host.example/tokens", "_blank", "noopener"), (link.GetAttribute("href"), link.GetAttribute("target"), link.GetAttribute("rel")));
    }

    // ---- Will it come right up: the database a driver ties to Neon, the values the host didn't give, the first deploy ----

    // inkwell's code talks to Neon with Neon's own driver; any other repo's uses pg.
    private static IReadOnlyList<HostDriver>? NeonForInkwell(string url, string? branch, string? folder) =>
        url.Contains("/inkwell", StringComparison.Ordinal) ? [ComesUpTests.NeonDriver] : [];

    [Fact]
    public async Task Inkwells_neon_driver_is_a_hint_to_copy_its_database_never_a_pick_and_copy_says_gitberth_stands_in()
    {
        // The owner's inkwell (2026-12-17) talks to its Neon database with @neondatabase/serverless. The review used to pick
        // for the owner, then hinted to leave it at Neon (copied, inkwell couldn't reach it): now Gitberth stands in for
        // Neon's endpoint in front of a copy, so the hint is to copy it, and nothing is picked until the owner picks.
        var steps = new MoveInServiceTests.FakeSteps { Drivers = NeonForInkwell };
        var (page, mover, _) = Rig(new FakeSource { Listed = Inkwells, Project = ComesUpTests.InkwellAtNeon }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");

        // Its code read at its branch, once, before the review shows: nothing picked, the hint says why to copy it.
        Assert.Equal(["https://github.com/lanternworks/inkwell main -"], steps.CodeReads);
        var store = () => cut.Find(".gb-mv-store");
        Assert.Empty(store().QuerySelectorAll(".gb-seg-btn.on"));
        const string hint = "Suggested: Copy it here. inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): copied here, Gitberth stands in for Neon's " +
                            "endpoint, so it works unchanged.";
        Assert.Equal(hint, Shown(store().QuerySelector(".gb-mv-hint")!));
        Assert.Empty(store().QuerySelectorAll(".gb-mv-tie"));
        Assert.Contains("Pick what happens to neondb.", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Equal("Pick what happens to neondb.", Shown(cut.Find(".gb-mv-why--pick")));

        // Copy it here (the hint's): the line under it says inkwell works unchanged, as nothing at the top says otherwise.
        await page.PressAsync(() => store().QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Copy it here"));
        Assert.Empty(store().QuerySelectorAll(".gb-mv-hint"));
        Assert.Empty(store().QuerySelectorAll(".gb-mv-tie--warn"));
        Assert.Equal("Copied here, Gitberth stands in for Neon's endpoint, so inkwell works unchanged with Neon's own driver (@neondatabase/serverless).",
            Shown(store().QuerySelector(".gb-mv-tie")!));
        Assert.DoesNotContain("would be made here", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);
        Assert.Single(steps.CodeReads);

        // Left where it is: the hint is back beside it, the line says inkwell comes right up and a copy would work too; the
        // move makes no database, and inkwell keeps its Neon address, for its build too: no stand-in is asked.
        await page.PressAsync(() => store().QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Leave it where it is"));
        Assert.Equal(hint, Shown(store().QuerySelector(".gb-mv-hint")!));
        Assert.Equal("inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): the database stays at Neon, so inkwell comes right up. Copied here, it would " +
                     "work unchanged too: Gitberth stands in for Neon's endpoint.", Shown(store().QuerySelector(".gb-mv-tie")!));
        Assert.Contains("neondb stays at Neon: inkwell reaches it over the internet, as now.", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);
        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        await mover.Newest!.Completion;
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("database", StringComparison.Ordinal) || c.StartsWith("import", StringComparison.Ordinal));
        Assert.Contains(steps.Requests[0].Variables, v => v is { Key: "POSTGRES_URL", Value: ComesUpTests.NeonUrl, BuildTime: true });
        Assert.Empty(steps.StandInAsks);
    }

    [Fact]
    public async Task A_repo_gitberth_can_read_only_once_access_is_given_is_read_for_its_drivers_then()
    {
        var steps = new MoveInServiceTests.FakeSteps { Drivers = NeonForInkwell };
        steps.Reads = (url, token) => (token ?? steps.Saved.LastOrDefault().Token) == MoveInServiceTests.GoodToken ? null : MoveInServiceTests.Refusal(url);
        var (page, _, _) = Rig(new FakeSource { Listed = Inkwells, Project = ComesUpTests.InkwellAtNeon }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");

        // Its repo can't be read yet, so neither can its code: the host's Copy is the hint, with nothing said of a driver.
        Assert.Empty(steps.CodeReads);
        Assert.StartsWith("Suggested: Copy it here.", Shown(cut.Find(".gb-mv-store .gb-mv-hint")), StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".gb-mv-store .gb-seg-btn.on"));
        Assert.Contains("Gitberth can't read lanternworks/inkwell yet: give it access above.", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);

        // Access given with Check and save: its code is read, and the hint is to copy it, as Gitberth stands in for the
        // driver; still nothing picked.
        await page.TypeAsync(() => cut.Find("#mv-gh-token"), MoveInServiceTests.GoodToken);
        await page.PressAsync(() => PageRig.Button(cut.Find("section.gb-mv-access"), "Check and save"));
        Assert.Equal(["https://github.com/lanternworks/inkwell main -"], steps.CodeReads);
        Assert.StartsWith("Suggested: Copy it here. inkwell talks to Neon with Neon's own driver", Shown(cut.Find(".gb-mv-store .gb-mv-hint")), StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".gb-mv-store .gb-seg-btn.on"));
        Assert.DoesNotContain("can't read", Shown(cut.Find(".gb-mv-ready")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_review_reads_an_apps_package_json_from_a_clone_of_its_branch_and_deletes_the_clone()
    {
        // The mover as Gitberth has it, with a git server that has inkwell's code: its package.json names Neon's driver.
        await using var page = new PageRig();
        page.Services.AddSingleton<IMoveSource>(new FakeSource { Listed = Inkwells, Project = ComesUpTests.InkwellAtNeon });
        var git = new GitServerStandIn();
        // It has a Dockerfile of its own, which its build uses as it is: the review says that build can't reach the copy.
        git.Branch("main", ("package.json", """{"name":"inkwell","dependencies":{"next":"15.1.0","@neondatabase/serverless":"1.0.0"}}"""),
            ("Dockerfile", "FROM node:22-slim\nCOPY . .\nRUN npm ci && npm run build\nCMD [\"npm\", \"start\"]\n"));
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = (args, options, ct) => git.RunAsync(args, options, ct) });
        var cut = await ReviewAsync(page, "inkwell");

        Assert.Empty(cut.FindAll(".gb-mv-store .gb-seg-btn.on"));
        var hint = Shown(cut.Find(".gb-mv-store .gb-mv-hint"));
        Assert.StartsWith("Suggested: Copy it here. inkwell talks to Neon with Neon's own driver (@neondatabase/serverless)", hint, StringComparison.Ordinal);
        Assert.EndsWith(ComesUp.OwnDockerfileLine("inkwell"), hint, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(page.Rig.Options.WorkDir, "movein-code-*"));
    }

    [Fact]
    public async Task Where_a_copy_goes_is_picked_from_gitberths_servers_or_a_new_one_with_a_warning_for_an_older_one()
    {
        // A Gitberth with two Postgres servers: postgres (15) and pg18. neondb is Postgres 17, which Vercel doesn't say: the
        // review asks it, through a server here, once Copy it here is picked. A third, on Gitberth's network, holds neondb
        // itself (the rig found its stand-in for the old database listed): no place to move it to.
        var steps = new MoveInServiceTests.FakeSteps { SourceVersions = url => url == ComesUpTests.NeonUrl ? 170004 : null };
        steps.Servers.AddRange([new MoveServer("postgres", 150004, 3), new MoveServer("pg18", 180001, 0),
            new MoveServer("old-neon", 170004, 0, ["old-neon", "ep-quiet-lab-123456.us-east-2.aws.neon.tech"])]);
        var (page, mover, _) = Rig(new FakeSource { Listed = Inkwells, Project = ComesUpTests.InkwellAtNeon }, steps);
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");
        await page.TypeAsync(() => cut.Find("input[aria-label=\"SESSION_SECRET's value\"]"), "typed-session-not-real");
        await page.TypeAsync(() => cut.Find("input[aria-label=\"STRIPE_KEY's value\"]"), "stripe-key-not-real");
        Assert.Empty(steps.VersionAsks);

        await page.PressAsync(() => cut.FindAll(".gb-mv-store .gb-seg-btn").Single(b => b.TextContent.Trim() == "Copy it here"));
        // Every server Gitberth can use, then a new one; none picked, and Move in waits for it.
        Assert.Equal(["Pick a server…", "postgres · Postgres 15.4, 3 databases", "pg18 · Postgres 18.1, 0 databases", "A new Postgres server"],
            cut.FindAll("#mv-0-db-0-where option").Select(o => o.TextContent.Trim()));
        Assert.Equal([ComesUpTests.NeonUrl], steps.VersionAsks);
        Assert.Equal("Pick where neondb goes.", Shown(cut.Find(".gb-mv-why--pick")));
        Assert.True(PageRig.Button(cut, "Move in").HasAttribute("disabled"));
        Assert.Contains("Postgres 17.4", Shown(cut.Find(".gb-mv-store .gb-mv-svc-s")), StringComparison.Ordinal);

        // The older one: said plainly.
        await page.ChangeToAsync(() => cut.Find("#mv-0-db-0-where"), "postgres");
        Assert.Equal("neondb is Postgres 17; postgres is 15: the copy may fail. Pick another, or a new server.", Shown(cut.Find(".gb-mv-where ~ .gb-mv-tie--warn")));
        // pg18: no warning, and Move in can go (inkwell's Neon driver aside: it's only warned of).
        await page.ChangeToAsync(() => cut.Find("#mv-0-db-0-where"), "pg18");
        Assert.Empty(cut.FindAll(".gb-mv-where ~ .gb-mv-tie--warn"));
        Assert.Empty(cut.FindAll(".gb-mv-why--pick"));
        Assert.Single(steps.VersionAsks);
        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        await mover.Newest!.Completion;
        Assert.Contains("database gb-inkwell Postgres POSTGRES_URL on pg18", steps.Calls);
        Assert.DoesNotContain("new server", steps.Calls);
    }

    [Fact]
    public async Task The_values_vercel_didnt_give_are_named_once_above_the_variables_and_a_pasted_env_fills_them_without_showing_them()
    {
        var (page, mover, steps) = Rig(new FakeSource { Listed = Inkwells, Project = ComesUpTests.InkwellAtNeon });
        await using var _ = page;
        var cut = await ReviewAsync(page, "inkwell");
        var missing = () => cut.Find(".gb-mv-svc .gb-mv-missing");
        var head = () => Shown(missing().QuerySelector(".gb-mv-missing-head .gb-tipped")!);

        // Named once, above inkwell's variables; the rows' own line about typing each is gone. The line at the top says so too,
        // and that the database's choice is still to pick.
        Assert.Equal("2 values Vercel didn't give: SESSION_SECRET and STRIPE_KEY. Type each, or paste a .env.", head());
        Assert.DoesNotContain("Vercel never shows this value again", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("What would stop inkwell coming right up:", Shown(cut.Find(".gb-mv-ready-t")));
        Assert.Equal(["SESSION_SECRET and STRIPE_KEY have no value yet: Vercel didn't give them. Type them below, or paste a .env.", "Pick what happens to neondb."],
            cut.FindAll(".gb-mv-ready-list li").Select(Shown));
        // How many it gets: the ones that have a value so far. Copied (to a new server, the only place on a Gitberth with none).
        Assert.Equal("inkwell gets 3 variables, in the scopes they had, beside Gitberth's own (PORT and the rest).", Shown(cut.Find(".gb-mv-count")));
        await page.PressAsync(() => cut.FindAll(".gb-mv-store .gb-seg-btn").Single(b => b.TextContent.Trim() == "Copy it here"));
        // One typed: one left.
        await page.TypeAsync(() => cut.Find("input[aria-label=\"SESSION_SECRET's value\"]"), "typed-by-hand-not-real");
        Assert.Equal("1 value Vercel didn't give: STRIPE_KEY. Type it, or paste a .env.", head());

        // A .env pasted: each box it names filled, what it did said by name, and none of it shown again.
        await page.PressAsync(() => PageRig.Button(missing(), "Paste a .env"));
        Assert.True(PageRig.Button(missing(), "Fill in").HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#mv-0-0-var-env"), "# from vercel env pull\nexport SESSION_SECRET=\"typed-session-not-real\"\nSTRIPE_KEY='stripe-key-not-real' \nDEBUG=1\n");
        await page.PressAsync(() => PageRig.Button(missing(), "Fill in"));
        Assert.Equal("Filled in SESSION_SECRET and STRIPE_KEY. Not used, as no value here is missing by that name: DEBUG.", Shown(missing().QuerySelector(".gb-mv-pasted")!));
        Assert.Equal("Every value Vercel didn't give is filled in.", head());
        Assert.Empty(cut.FindAll("#mv-0-0-var-env"));
        foreach (var key in new[] { "SESSION_SECRET", "STRIPE_KEY" })
        {
            var box = cut.Find($"input[aria-label=\"{key}'s value\"]");
            Assert.Equal(("password", null, "Filled in from the .env"), (box.GetAttribute("type"), box.GetAttribute("value"), box.GetAttribute("placeholder")));
        }
        Assert.DoesNotContain("not-real", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("Everything inkwell needs comes over: it should come right up.", Shown(cut.Find(".gb-mv-ready")));

        // The move takes what was pasted.
        await page.PressAsync(() => PageRig.Button(cut, "Move in"));
        await mover.Newest!.Completion;
        Assert.Contains(steps.Requests[0].Variables, v => v is { Key: "SESSION_SECRET", Value: "typed-session-not-real" });
        Assert.Contains(steps.Requests[0].Variables, v => v is { Key: "STRIPE_KEY", Value: "stripe-key-not-real" });
    }

    [Fact]
    public async Task The_moves_first_deploy_says_where_the_app_came_up_with_its_address_a_link_and_a_failed_one_links_its_log()
    {
        // shop came up; jobs' build failed.
        var steps = new MoveInServiceTests.FakeSteps();
        steps.Deploys[42] = new([new(DeployStatus.Failed, "The image build failed; the log above shows why.")]);
        var (page, mover, _) = Rig(new FakeSource(), steps);
        await using var _ = page;
        mover.PollEvery = TimeSpan.FromMilliseconds(1);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [MoveInServiceTests.Shop()], "http://192.168.50.10:8080/");
        await job.Completion;
        page.Nav.NavigateTo($"apps/move-in?job={job.Id}");
        var cut = page.Show<MoveInPage>();

        var up = cut.FindAll(".gb-cstep").Single(s => s.TextContent.Contains("First deploy of shop", StringComparison.Ordinal));
        Assert.Equal("shop came up on http://192.168.50.10:3001.", Shown(up.QuerySelector(".gb-cstep-next")!));
        var address = up.QuerySelector(".gb-cstep-next a")!;
        Assert.Equal(("http://192.168.50.10:3001", "http://192.168.50.10:3001", "_blank", "noopener"),
            (address.TextContent, address.GetAttribute("href"), address.GetAttribute("target"), address.GetAttribute("rel")));
        var failed = cut.FindAll(".gb-cstep").Single(s => s.TextContent.Contains("First deploy of jobs", StringComparison.Ordinal));
        Assert.Contains("gb-cstep--failed", failed.ClassName);
        Assert.Equal("jobs didn't come up: deploy #42 failed (The image build failed). Its log says why.", Shown(failed.QuerySelector(".gb-cstep-next")!));
        var log = failed.QuerySelector(".gb-cstep-next a")!;
        Assert.Equal(("Its log", "apps/2/deployments/42", null), (log.TextContent, log.GetAttribute("href"), log.GetAttribute("target")));
        Assert.Contains("Moved in, with some steps left", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("shop: jobs didn't come up (deploy #42 failed (The image build failed))", cut.Markup, StringComparison.Ordinal);
    }
}
