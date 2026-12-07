using System.Net;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Credentials;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Settings › Git hosts as someone uses it: a Forgejo instance added once it answers and takes its token (an address that
/// isn't one, a refused token and a database that can't save are said, and what was typed stays), and Gitea without a
/// token, with what that means; a host's panel, with its token, what deploys tell it, its webhook's URL and what the host
/// refused; Test on each row, a refused token said on its row until it's taken again; a Git server's panel, with its
/// password, SSH key, webhook URL and a test with one of its apps' repositories; adding Bitbucket again opens the one
/// there; and removing a host asks first.
/// </summary>
public sealed class GitHostsSectionComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Added = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
    private const string Forgejo = "abcdef1234", Gitea = "gtgtgt1234", Bitbucket = "bbbbbb1234";

    [Fact]
    public async Task A_Forgejo_instance_is_added_once_it_answers_and_takes_its_token_and_what_stops_a_save_is_said()
    {
        await using var page = new PageRig();
        page.Http.Answer = new HostAnswers().Answer;
        var cut = Shown(page);
        Assert.Contains("No Git hosts yet", PageRig.Text(cut.Find("#git-hosts")));

        // Add a host: Forgejo or Gitea is the kind picked; Cancel puts it away.
        await PageRig.Button(cut, "Add a host").PressAsync();
        Assert.Equal(["Forgejo or Gitea"], cut.FindAll("button[role=radio][aria-checked=true] .gb-choice-title").Select(t => t.TextContent).ToList());
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Empty(cut.FindAll(".gb-gith-add"));
        Assert.Contains("No Git hosts yet", PageRig.Text(cut.Find("#git-hosts")));

        // An address that isn't Forgejo's or Gitea's: said, and what was typed stays.
        await PageRig.Button(cut, "Add a host").PressAsync();
        var save = () => PageRig.Button(cut, "Check and save");
        Assert.True(save().HasAttribute("disabled"));
        await cut.Find("#gh-address").TypeAsync("www.example.org");
        await save().PressAsync();
        Assert.Equal("Not saved www.example.org didn't answer like Forgejo or Gitea (HTTP 404 for its version). Check the address.", Banner(cut));
        Assert.Equal("www.example.org", cut.Find("#gh-address").GetAttribute("value"));

        // Forgejo refuses the token: said, and nothing is saved.
        await cut.Find("#gh-address").TypeAsync("https://git.example.com/");
        await cut.Find("#gh-token").TypeAsync("tok-wrong");
        await save().PressAsync();
        Assert.Equal("Not saved Forgejo says this token is invalid, or it was deleted.", Banner(cut));
        Assert.Equal("tok-wrong", cut.Find("#gh-token").GetAttribute("value"));
        Assert.Empty(await Store(page).ListAsync());

        // It takes the right one: saved, and its row says what it is and whose the token is.
        await cut.Find("#gh-token").TypeAsync("tok-9f8e7d6c5b4a");
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved: Forgejo at git.example.com (Forgejo 11.0.16)."), page.Said[^1]);
        Assert.Empty(cut.FindAll(".gb-gith-add"));
        Assert.Empty(cut.FindAll("#git-hosts .gb-banner"));
        Assert.Equal(["Forgejo at git.example.com"], Titles(cut));
        Assert.Equal("Forgejo 11.0.16 · token for e2e-admin", State(cut, "Forgejo at git.example.com"));

        // Gitea without a token: saved, with what that means.
        await PageRig.Button(cut, "Add a host").PressAsync();
        Assert.Equal("", cut.Find("#gh-address").GetAttribute("value") ?? "");
        await cut.Find("#gh-address").TypeAsync("https://gitea.example.net");
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved: Gitea at gitea.example.net (Gitea 1.22.3)."), page.Said[^1]);
        Assert.Equal("Worth knowing Without a token, Gitberth clones public repositories only, and can't add webhooks, statuses or comments: it checks for new commits instead.",
            Banner(cut));
        Assert.Equal("Gitea 1.22.3 · no token: public repositories only", State(cut, "Gitea at gitea.example.net"));

        // The database can't keep another: said, nothing is added, and what was typed stays.
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(cut, "Add a host").PressAsync();
        Assert.Empty(cut.FindAll("#git-hosts .gb-banner"));
        await cut.Find("#gh-address").TypeAsync("https://forge.example.com");
        await cut.Find("#gh-token").TypeAsync("tok-1a2b3c4d5e6f");
        await save().PressAsync();
        Assert.Equal("Not saved The database refused the change, so it wasn't saved. Gitberth's log says why.", Banner(cut));
        Assert.Equal("https://forge.example.com", cut.Find("#gh-address").GetAttribute("value"));
        Assert.Equal(["Forgejo at git.example.com", "Gitea at gitea.example.net"], Titles(cut));
        Assert.False(save().HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_hosts_panel_changes_its_token_and_what_deploys_tell_it_and_shows_its_webhook_and_what_it_refused()
    {
        await using var page = new PageRig();
        page.Http.Answer = new HostAnswers().Answer;
        await SeedForgejoAsync(page);
        await Store(page).SaveAsync(new GitHostRecord { Id = Gitea, Kind = GitHostKind.Gitea, Address = "https://gitea.example.net", Flavor = "Gitea", Version = "1.22.3", AddedAt = Added });
        var cut = Shown(page);
        Assert.Equal("Gitea 1.22.3 · no token: public repositories only", State(cut, "Gitea at gitea.example.net"));

        // Opened: its sign-in, what deploys tell it, and how it can tell Gitberth of a push (no host name for webhooks yet).
        var change = () => PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Change");
        await change().PressAsync();
        var panel = () => cut.Find(".gb-gith-panel");
        Assert.Equal("true", PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Close").GetAttribute("aria-expanded"));
        Assert.Equal("https://git.example.com", cut.Find("#gh-address").GetAttribute("value"));
        Assert.Contains("Replace the token", PageRig.Text(panel()));
        Assert.True(PageRig.Button(panel(), "Save").HasAttribute("disabled"));
        Assert.Contains("What deploys tell Forgejo", PageRig.Text(panel()));
        Assert.Contains("Forgejo can tell Gitberth about a push or a pull request at once, through the host name for webhooks in GitHub integration › Instant deploys. "
            + "Until one is set, Gitberth checks for new commits every 30 seconds.", PageRig.Text(panel()));

        // Its commit statuses and its comments turned off.
        await Switch(cut, "Commit statuses").PressAsync();
        Assert.Equal((Severity.Info, "Deploys don't set commit statuses on Forgejo at git.example.com any more."), page.Said[^1]);
        Assert.Equal("false", Switch(cut, "Commit statuses").GetAttribute("aria-checked"));
        await Switch(cut, "Comments on pull requests").PressAsync();
        Assert.Equal((Severity.Info, "Previews don't comment on pull requests on Forgejo at git.example.com any more."), page.Said[^1]);
        Assert.Equal("false", Switch(cut, "Comments on pull requests").GetAttribute("aria-checked"));
        Assert.Equal((false, false), await Store(page).GetAsync(Forgejo) is { } kept ? (kept.Statuses, kept.Comments) : (true, true));

        // A new token: saved once Forgejo takes it, and the panel closes.
        await cut.Find("#gh-token").TypeAsync("tok-0a1b2c3d4e5f");
        await PageRig.Button(panel(), "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved: Forgejo at git.example.com (Forgejo 11.0.16)."), page.Said[^1]);
        Assert.Empty(cut.FindAll(".gb-gith-panel"));

        // Opened and closed again.
        await change().PressAsync();
        Assert.Single(cut.FindAll(".gb-gith-panel"));
        Assert.Equal("", cut.Find("#gh-token").GetAttribute("value") ?? "");
        await PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Close").PressAsync();
        Assert.Empty(cut.FindAll(".gb-gith-panel"));
        Assert.Equal("false", change().GetAttribute("aria-expanded"));

        // With a host name for webhooks: the webhook's URL, what Forgejo refused (the token, or on one repo), and each repo's webhook.
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        var hooked = Shown(page);
        await PageRig.Button(Row(hooked, "Forgejo at git.example.com"), "Change").PressAsync();
        Assert.Equal("https://hooks.example.com/hooks/gitea/abcdef1234", hooked.Find(".gb-gith-panel dd code").TextContent);
        Assert.Contains("Gitberth adds this webhook to every repository on Forgejo at git.example.com it deploys, each with a secret of its own that it checks on every delivery. "
            + "The token needs to be allowed to manage webhooks.", PageRig.Text(hooked.Find(".gb-gith-panel")));
        Assert.Empty(hooked.FindAll(".gb-gith-panel .gb-banner"));
        var state = page.Services.GetRequiredService<GitHostStates>().For(Forgejo);
        var now = DateTime.UtcNow;
        state.Report(GitHubFeature.Statuses, "Forgejo refused the token.", now);
        state.Report(GitHubFeature.Comments, "Forgejo refused the token.", now);
        state.Report(GitHubFeature.Webhooks, "Forgejo refused the token.", now);
        state.Refused(GitHubFeature.Statuses, "acme/web", "The token can't write statuses on acme/web.", now);
        state.Refused(GitHubFeature.Comments, "acme/web", "The token can't comment on acme/web.", now);
        state.Hook(new HookResult("acme/web", true, "added", now));
        state.Hook(new HookResult("acme/api", false, "the token can't manage its webhooks", now));
        hooked.WaitForAssertion(() => Assert.Equal(2, hooked.FindAll(".gb-gith-panel ul.gb-dnotes li").Count), Wait);
        Assert.Equal(
        [
            "Commit statuses aren't set: the token was refused",
            "Pull request comments aren't made: the token was refused",
            "The webhook isn't added to your repositories: the token was refused",
            "Commit statuses aren't set on acme/web",
            "Pull request comments aren't made on acme/web",
        ], hooked.FindAll(".gb-gith-panel .gb-banner-title").Select(t => PageRig.Text(t)).ToList());
        Assert.Equal("The token can't write statuses on acme/web.", PageRig.Text(hooked.FindAll(".gb-gith-panel .gb-banner-sub")[3]));
        Assert.Equal(["acme/api: the token can't manage its webhooks", "acme/web: added"], hooked.FindAll(".gb-gith-panel ul.gb-dnotes li").Select(PageRig.Text).ToList());
        Assert.NotNull(hooked.FindAll(".gb-gith-panel ul.gb-dnotes li")[0].GetAttribute("style"));
        Assert.Null(hooked.FindAll(".gb-gith-panel ul.gb-dnotes li")[1].GetAttribute("style"));

        // Gitea's, without a token: its webhook comes once a token is saved.
        await PageRig.Button(Row(hooked, "Gitea at gitea.example.net"), "Change").PressAsync();
        Assert.Single(hooked.FindAll(".gb-gith-panel"));
        Assert.Equal("https://hooks.example.com/hooks/gitea/gtgtgt1234", hooked.Find(".gb-gith-panel dd code").TextContent);
        Assert.Contains("Access token", PageRig.Text(hooked.Find(".gb-gith-panel")));
        Assert.Contains("Save a token, and Gitberth adds this webhook to every repository it deploys there.", PageRig.Text(hooked.Find(".gb-gith-panel")));
    }

    [Fact]
    public async Task Test_asks_each_host_at_once_and_a_refused_token_is_said_on_its_row_until_one_is_taken()
    {
        await using var page = new PageRig();
        var net = new HostAnswers { BitbucketRefuses = true };
        page.Http.Answer = net.Answer;
        await SeedForgejoAsync(page);
        await SeedBitbucketAsync(page);
        var cut = Shown(page);
        Assert.Equal("token saved · ops@example.com", State(cut, "Bitbucket"));

        // Forgejo answers and takes its token.
        await PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Test").PressAsync();
        Assert.Equal((Severity.Success, "Forgejo at git.example.com answers (Forgejo 11.0.16), and took the token: it's e2e-admin's."), page.Said[^1]);

        // Bitbucket refuses its token: said, and its row says so from then on.
        await PageRig.Button(Row(cut, "Bitbucket"), "Test").PressAsync();
        Assert.Equal((Severity.Error, "Bitbucket refused the user name and token: check both (an API token goes with your Atlassian account's email, an app password with your Bitbucket user name)."),
            page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Matches("^The token was refused at [0-2][0-9]:[0-5][0-9]: save a new one$", State(cut, "Bitbucket")), Wait);

        // It takes the token again: its row says whose it is.
        net.BitbucketRefuses = false;
        await PageRig.Button(Row(cut, "Bitbucket"), "Test").PressAsync();
        Assert.Equal((Severity.Success, "Bitbucket took the token: it's acme-ops's."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Equal("token for acme-ops · ops@example.com", State(cut, "Bitbucket")), Wait);

        // The database can't keep what Test found: said, and Test can be pressed again.
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Test").PressAsync();
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.False(PageRig.Button(Row(cut, "Forgejo at git.example.com"), "Test").HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_Git_server_keeps_its_panel_open_for_its_password_its_SSH_key_its_webhook_and_a_test_with_one_of_its_repositories()
    {
        await using var page = new PageRig();
        var git = new GitRuns();
        page.Services.AddSingleton(sp => new GitClient(sp.GetRequiredService<GitberthOptions>(), sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<CredentialSignals>(), sp.GetRequiredService<GitHostStore>()) { Runner = git.RunAsync });
        await page.Rig.AddAsync(new AppDefinition { Name = "web", Slug = "web", Owner = "git:https://git.example.net/team/web.git", Repo = "web" });
        var cut = Shown(page);

        // Added by its host name, with a user name and password for https: its panel stays open.
        await PageRig.Button(cut, "Add a host").PressAsync();
        await Choice(cut, "Another Git server").PressAsync();
        Assert.Equal(["Another Git server"], cut.FindAll("button[role=radio][aria-checked=true] .gb-choice-title").Select(t => t.TextContent).ToList());
        var add = () => PageRig.Button(cut.Find(".gb-gith-add"), "Save");
        Assert.True(add().HasAttribute("disabled"));
        await cut.Find("#gh-server").TypeAsync("git.example.net");
        await cut.Find("#gh-user").TypeAsync("deploy");
        await cut.Find("#gh-password").TypeAsync("s3cr3t-pass");
        await add().PressAsync();
        Assert.Equal((Severity.Success, "Saved."), page.Said[^1]);
        Assert.Empty(cut.FindAll(".gb-gith-add"));
        var panel = () => cut.Find(".gb-gith-panel");
        Assert.Equal("git.example.net", cut.Find("#gh-server").GetAttribute("value"));
        Assert.Equal("deploy", cut.Find("#gh-user").GetAttribute("value"));
        Assert.Equal("https as deploy", State(cut, "git.example.net"));
        var id = (await Store(page).PlainAsync("git.example.net"))!.Id;

        // Its password forgotten.
        await PageRig.Button(panel(), "Forget the password").PressAsync();
        Assert.Equal((Severity.Success, "Saved."), page.Said[^1]);
        Assert.Equal("https as deploy, no password", State(cut, "git.example.net"));
        Assert.DoesNotContain(panel().QuerySelectorAll("button"), b => b.TextContent.Trim() == "Forget the password");

        // Its SSH key: made, and made again only after asking.
        await PageRig.Button(panel(), "Make an SSH key").PressAsync();
        Assert.Equal((Severity.Success, "SSH key made. Add its public key to your repositories as a deploy key."), page.Said[^1]);
        var key = cut.Find("#gh-public-key").TextContent;
        Assert.NotEmpty(key);
        Assert.Equal("https as deploy, no password · SSH key", State(cut, "git.example.net"));
        await AnswerAsync(page, PageRig.Button(panel(), "Make a new key"), "Make a new SSH key?", "Cancel");
        Assert.Equal(key, cut.Find("#gh-public-key").TextContent);
        await AnswerAsync(page, PageRig.Button(panel(), "Make a new key"), "The key git.example.net has now stops working", "Make a new key");
        Assert.Equal((Severity.Success, "A new SSH key is made. Add its public key where the old one was."), page.Said[^1]);
        Assert.NotEqual(key, cut.Find("#gh-public-key").TextContent);

        // Its webhook's URL on your network: a new one only after asking.
        var url = () => cut.Find(".gb-gith-panel dd code").TextContent;
        var first = url();
        Assert.StartsWith($"http://localhost/hooks/git/{id}/", first);
        Assert.Contains("To call it from outside your network, give the webhooks a host name in GitHub integration › Instant deploys.", PageRig.Text(panel()));
        await AnswerAsync(page, PageRig.Button(panel(), "Make a new URL"), "Make a new webhook URL?", "Cancel");
        Assert.Equal(first, url());
        await AnswerAsync(page, PageRig.Button(panel(), "Make a new URL"), "The URL the hooks on git.example.net call now stops working at once", "Make a new URL");
        Assert.Equal((Severity.Success, "A new URL is made. Put it in the hooks on the server: the old one stops working now."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.NotEqual(first, url()), Wait);
        Assert.StartsWith($"http://localhost/hooks/git/{id}/", url());

        // Tested with a repository typed in: busy while git asks the server, then what it found.
        var test = () => PageRig.Button(panel(), "Test");
        Assert.True(test().HasAttribute("disabled"));
        await cut.Find("#gh-test-repo").TypeAsync("https://git.example.net/team/web.git");
        git.Hold = true;
        var testing = test().PressAsync();
        Eventually(() => Assert.NotNull(git.Held));
        cut.WaitForAssertion(() => Assert.True(test().HasAttribute("disabled")), Wait);
        Assert.True(PageRig.Button(Row(cut, "git.example.net"), "Test").HasAttribute("disabled"));
        git.Held!.SetResult(git.Next);
        await testing.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "git.example.net answered: git.example.net/team/web has 1 branch."), page.Said[^1]);
        Assert.Equal("ls-remote", git.Runs[^1][0]);
        Assert.Equal("https://git.example.net/team/web.git", git.Runs[^1][^1]);
        Assert.Equal("https://git.example.net/team/web.git", cut.Find("#gh-test-repo").GetAttribute("value"));
        Assert.False(test().HasAttribute("disabled"));

        // Closed, its row's Test opens it with its app's repository, and says what git found.
        await PageRig.Button(Row(cut, "git.example.net"), "Close").PressAsync();
        Assert.Empty(cut.FindAll(".gb-gith-panel"));
        git.Next = new ProcessResult(128, "", "remote: Repository not found.\nfatal: repository 'https://git.example.net/team/web.git/' not found");
        await PageRig.Button(Row(cut, "git.example.net"), "Test").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("team/web", page.Said[^1].Text);
        Assert.Equal(2, git.Runs.Count);
        Assert.Equal("https://git.example.net/team/web.git", cut.Find("#gh-test-repo").GetAttribute("value"));

        // The database can't keep a new key: said, and the key stays as it was.
        var kept = cut.Find("#gh-public-key").TextContent;
        await RefuseWritesAsync(page, "Settings");
        await AnswerAsync(page, PageRig.Button(panel(), "Make a new key"), "Make a new SSH key?", "Make a new key");
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.Equal(kept, cut.Find("#gh-public-key").TextContent);
        Assert.False(PageRig.Button(panel(), "Make a new key").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Adding_Bitbucket_again_opens_the_one_there_and_a_host_is_removed_only_after_asking()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await SeedForgejoAsync(page);
        await SeedBitbucketAsync(page);
        var cut = Shown(page);

        // Bitbucket is there already: picking it opens its panel, with its user name, rather than adding another.
        await PageRig.Button(cut, "Add a host").PressAsync();
        await Choice(cut, "Bitbucket").PressAsync();
        Assert.Empty(cut.FindAll(".gb-gith-add"));
        Assert.Equal("true", PageRig.Button(Row(cut, "Bitbucket"), "Close").GetAttribute("aria-expanded"));
        Assert.Equal("ops@example.com", cut.Find("#gh-bb-user").GetAttribute("value"));
        var panel = PageRig.Text(cut.Find(".gb-gith-panel"));
        Assert.Contains("Replace the token", panel);
        Assert.Contains("What deploys tell Bitbucket", panel);
        Assert.Contains("Each deploy marks its commit with a build status: in progress, then successful (with a link) or failed.", panel);
        Assert.Equal("https://hooks.example.com/hooks/bitbucket", cut.Find(".gb-gith-panel dd code").TextContent);
        Assert.False(PageRig.Button(cut.Find(".gb-gith-panel"), "Save").HasAttribute("disabled"));

        // Removing it asks first: cancelled, it stays; removed, it goes with its panel.
        await AnswerAsync(page, PageRig.Button(Row(cut, "Bitbucket"), "Remove"), "Remove Bitbucket?", "Cancel");
        Assert.Equal(["Forgejo at git.example.com", "Bitbucket"], Titles(cut));
        Assert.Single(cut.FindAll(".gb-gith-panel"));
        await AnswerAsync(page, PageRig.Button(Row(cut, "Bitbucket"), "Remove"), "Gitberth forgets its token, password and SSH key.", "Remove");
        Assert.Equal((Severity.Info, "Bitbucket is removed."), page.Said[^1]);
        Assert.Equal(["Forgejo at git.example.com"], Titles(cut));
        Assert.Empty(cut.FindAll(".gb-gith-panel"));
        Assert.Null(await Store(page).GetAsync(Bitbucket));
        Assert.NotNull(await Store(page).GetAsync(Forgejo));
    }

    // ---- helpers ----

    /// <summary>
    /// The Git hosts' APIs as these tests have them: Forgejo at git.example.com and forge.example.com (refusing tok-wrong),
    /// Gitea at gitea.example.net, and Bitbucket's (refusing while <see cref="BitbucketRefuses"/>); anything else isn't one.
    /// </summary>
    private sealed class HostAnswers
    {
        public bool BitbucketRefuses { get; set; }

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var token = request.Headers.TryGetValues("Authorization", out var values) ? values.First() : null;
            return (request.RequestUri!.Host, request.RequestUri.AbsolutePath) switch
            {
                ("git.example.com" or "forge.example.com", "/api/forgejo/v1/version") => FakeHttp.Json("""{"version":"11.0.16+gitea-1.22.0"}"""),
                ("gitea.example.net", "/api/v1/version") => FakeHttp.Json("""{"version":"1.22.3"}"""),
                ("git.example.com" or "forge.example.com" or "gitea.example.net", "/api/v1/user") => token == "token tok-wrong"
                    ? FakeHttp.Json("""{"message":"invalid token"}""", HttpStatusCode.Unauthorized)
                    : FakeHttp.Json("""{"login":"e2e-admin"}"""),
                ("api.bitbucket.org", "/2.0/user") => BitbucketRefuses
                    ? FakeHttp.Json("""{"type":"error"}""", HttpStatusCode.Unauthorized)
                    : FakeHttp.Json("""{"username":"acme-ops","display_name":"Acme Ops"}"""),
                _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
            };
        }
    }

    /// <summary>git as the Git server answers it: each command's arguments, and an answer the test can hold.</summary>
    private sealed class GitRuns
    {
        public List<IReadOnlyList<string>> Runs { get; } = [];

        public ProcessResult Next { get; set; } = new(0, "ref: refs/heads/main\tHEAD\n1d2948cc693a1d2948cc693a1d2948cc693a1d29\trefs/heads/main\n", "");

        /// <summary>The next command waits for <see cref="Held"/>'s result.</summary>
        public bool Hold { get; set; }

        public TaskCompletionSource<ProcessResult>? Held { get; private set; }

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
        {
            lock (Runs) Runs.Add([.. args]);
            if (!Hold) return Task.FromResult(Next);
            Hold = false;
            Held = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            return Held.Task;
        }
    }

    private static GitHostStore Store(PageRig page) => page.Services.GetRequiredService<GitHostStore>();

    private static Task SeedForgejoAsync(PageRig page) => Store(page).SaveAsync(new GitHostRecord
    {
        Id = Forgejo, Kind = GitHostKind.Gitea, Address = "https://git.example.com", Flavor = "Forgejo", Version = "11.0.16+gitea-1.22.0", Login = "e2e-admin", AddedAt = Added,
    }, "tok-9f8e7d6c5b4a");

    private static Task SeedBitbucketAsync(PageRig page) => Store(page).SaveAsync(new GitHostRecord
    {
        Id = Bitbucket, Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "ops@example.com", AddedAt = Added,
    }, "s3cr3t-api-key");

    // The section once it has read its hosts.
    private static IRenderedComponent<GitHostsSection> Shown(PageRig page)
    {
        var cut = page.Show<GitHostsSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#git-hosts .gb-sec-body > .gb-skel")), Wait);
        return cut;
    }

    private static List<string> Titles(IRenderedComponent<GitHostsSection> cut) => cut.FindAll(".gb-regrow .gb-regrow-t").Select(t => t.TextContent).ToList();

    private static IElement Row(IRenderedComponent<GitHostsSection> cut, string title) =>
        cut.FindAll(".gb-regrow").Single(r => r.QuerySelector(".gb-regrow-t")!.TextContent == title);

    private static string State(IRenderedComponent<GitHostsSection> cut, string title) => PageRig.Text(Row(cut, title).QuerySelector(".gb-regrow-s")!);

    private static string Banner(IRenderedComponent<GitHostsSection> cut) => PageRig.Text(cut.Find("#git-hosts .gb-banner"));

    private static IElement Choice(IRenderedComponent<GitHostsSection> cut, string title) =>
        cut.FindAll("button[role=radio]").Single(b => b.QuerySelector(".gb-choice-title")!.TextContent == title);

    private static IElement Switch(IRenderedComponent<GitHostsSection> cut, string title) => cut.Find($".gb-gith-panel button[role=switch][aria-label='{title}']");

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    // The database refuses every change to the table from now on, as a full disk would; it reads as before.
    private static async Task RefuseWritesAsync(PageRig page, string table)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));
    }

    // What happens without a render (git called on its own thread): asked again until it holds.
    private static void Eventually(Action holds)
    {
        var until = DateTime.UtcNow + Wait;
        while (true)
        {
            try
            {
                holds();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(20);
            }
        }
    }
}
