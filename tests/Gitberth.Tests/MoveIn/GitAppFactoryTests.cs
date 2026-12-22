using System.Text;
using Gitberth.Apps;
using Gitberth.Credentials;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;
using Gitberth.MoveIn;
using Gitberth.Network;
using Gitberth.Railpack;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// GitAppFactory with Move in's options, on the services Program.cs registers (PageRig) and a Git server in memory: the
/// app is made without its first deploy, with the host's build settings, its variables in their scopes, its health path,
/// build filters and where it came from; a worker's port stays inside it; a refusal is the factory's own, and nothing is
/// made. (create_app's own tests, unchanged, cover the rest of the path.)
/// </summary>
public sealed class GitAppFactoryTests
{
    private static GitAppFactory Factory(PageRig page)
    {
        var git = new GitServerStandIn();
        git.Branch("main",
            ("web/package.json", """{"name":"web","scripts":{"start":"node server.js"},"dependencies":{"express":"4.19.0"}}"""),
            ("web/server.js", "require('express')().listen(process.env.PORT || 3000);"),
            ("worker/package.json", """{"name":"worker","scripts":{"start":"node index.js"}}"""),
            ("worker/index.js", "setInterval(() => console.log('tick'), 60000);"));
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = git.RunAsync });
        // No Railpack here, as create_app's tests have it.
        return ActivatorUtilities.CreateInstance<GitAppFactory>(new WithoutServices(page.Services, typeof(GitAppFactory), typeof(IRailpackPlanner)));
    }

    [Fact]
    public async Task Move_ins_app_is_made_without_its_first_deploy_with_the_hosts_settings_scoped_variables_and_where_it_came_from()
    {
        await using var page = new PageRig();
        var factory = Factory(page);
        var at = new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);
        var made = await factory.CreateAsync(new GitAppRequest
        {
            Name = "shop", Url = "https://github.com/acme/shop", Subdirectory = "web", UseCompose = false, Deploy = false,
            Build = new BuildSettings { BuildCommand = "npm run build:prod", StartCommand = "node server.js" },
            Variables =
            [
                new GitAppVariable("API_KEY", "prod-value-not-real", Secret: true, Scope: EnvScope.Production),
                new GitAppVariable("API_KEY", "preview-value-not-real", Secret: true, Scope: EnvScope.Preview),
                new GitAppVariable("NEXT_PUBLIC_SITE", "https://shop.example.com", BuildTime: true),
            ],
            HealthPath = "/health", AutoDeploy = false, WatchPaths = "web/**", MemoryMb = 512,
            MovedFrom = new MovedFrom(HostKind.Vercel, "shop", null, at),
        });

        Assert.Null(made.DeploymentId);
        Assert.Equal("shop", made.Name);
        await using var db = page.Rig.Db.CreateDbContext();
        var app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).Include(a => a.Ports).SingleAsync(a => a.Id == made.AppId);
        Assert.False(await db.Deployments.AnyAsync(d => d.AppId == made.AppId));
        Assert.Equal(("main", "web", "/health", false, 512), (app.Branch, app.Subdirectory, app.HealthCheckPath, app.AutoDeploy, app.MemoryLimitMb));
        Assert.Equal("web/**", app.WatchPaths);
        Assert.Equal(new BuildSettings { BuildCommand = "npm run build:prod", StartCommand = "node server.js" }, BuildSettings.FromJson(app.BuildSettings));
        Assert.Equal(new MovedFrom(HostKind.Vercel, "shop", null, at), MovedFrom.FromJson(app.MovedFrom));
        var keys = app.EnvVars.Where(v => v.Key == "API_KEY").OrderBy(v => v.Scope).Select(v => (v.Scope, page.Rig.Protector.Unprotect(v.ProtectedValue), v.IsSecret)).ToList();
        Assert.Equal([(EnvScope.Production, "prod-value-not-real", true), (EnvScope.Preview, "preview-value-not-real", true)], keys);
        Assert.True(app.EnvVars.Single(v => v.Key == "NEXT_PUBLIC_SITE").BuildTime);
        // A web app: its port on the LAN, its web port.
        Assert.Contains(app.Ports, p => p is { IsWeb: true, Access: PortAccess.Lan });
        // Made without its first deploy, the commit it was made from isn't the repo watcher's to deploy by itself: the move
        // deploys it last, once its data is in (the rig found the watcher deploying an app mid-move, so its data copy was
        // refused). A newer commit on its branch is deployed as usual.
        Assert.Equal(GitServerStandIn.Sha, app.LastAttemptedCommit);
        Assert.False(Gitberth.Deploy.RepoWatcher.ShouldDeploy(app, GitServerStandIn.Sha, deployInProgress: false));
        Assert.True(Gitberth.Deploy.RepoWatcher.ShouldDeploy(app, "0123abcd" + GitServerStandIn.Sha[8..], deployInProgress: false));
    }

    [Fact]
    public async Task A_workers_port_stays_inside_it_and_a_refusal_is_the_factorys_own_with_nothing_made()
    {
        await using var page = new PageRig();
        var factory = Factory(page);
        var made = await factory.CreateAsync(new GitAppRequest { Name = "jobs", Url = "https://github.com/acme/shop", Subdirectory = "worker", Deploy = false, Web = false });
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var app = await db.Apps.AsNoTracking().Include(a => a.Ports).SingleAsync(a => a.Id == made.AppId);
            Assert.All(app.Ports, p => Assert.Equal((PortAccess.Internal, false), (p.Access, p.IsWeb)));
        }

        var count = await CountAsync(page);
        var missing = await Assert.ThrowsAsync<GitAppException>(() => factory.CreateAsync(new GitAppRequest { Url = "https://github.com/acme/shop", Subdirectory = "nope", Deploy = false }));
        Assert.Equal(("The subfolder 'nope' doesn't exist on main.", GitAppRefusal.NotFound), (missing.Message, missing.Kind));
        var bad = await Assert.ThrowsAsync<GitAppException>(() => factory.CreateAsync(new GitAppRequest
        {
            Url = "https://github.com/acme/shop", Subdirectory = "web", Deploy = false, WatchPaths = "!web/keep",
        }));
        Assert.Equal(GitAppRefusal.Invalid, bad.Kind);
        Assert.StartsWith("Watch paths: every pattern starts with !", bad.Message, StringComparison.Ordinal);
        Assert.Equal(count, await CountAsync(page));
    }

    [Fact]
    public async Task A_repo_is_read_as_making_its_app_reads_it_and_a_token_typed_is_tried_in_place_of_the_saved_one_never_reported()
    {
        await using var page = new PageRig();
        var git = new GitServerStandIn();
        git.Branch("main", ("package.json", "{}"));
        string Header(string token) => "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        var headers = new List<string?>();
        var signals = new CredentialSignals();
        var heard = new List<CredentialAnswer>();
        signals.Answered += heard.Add;
        // GitHub as git sees it: the repo for the right token; a sign-in asked for without one; a token turned away.
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings, signals)
        {
            Runner = (args, options, ct) =>
            {
                var header = options.Environment?.GetValueOrDefault("GIT_CONFIG_VALUE_0");
                lock (headers) headers.Add(header);
                return header == Header(MoveInServiceTests.GoodToken) ? git.RunAsync(args, options, ct)
                    : Task.FromResult(new ProcessResult(128, "", header is null ? "fatal: could not read Username for 'https://github.com': terminal prompts disabled"
                        : "remote: Invalid username or password.\nfatal: Authentication failed for 'https://github.com/acme/shop.git/'"));
            },
        });
        var factory = ActivatorUtilities.CreateInstance<GitAppFactory>(new WithoutServices(page.Services, typeof(GitAppFactory), typeof(IRailpackPlanner)));

        // No token saved: GitHub wants one, said as making the app would say it, with how and of which repo.
        var none = await Assert.ThrowsAsync<GitException>(() => factory.ReadRepoAsync("https://github.com/acme/shop"));
        Assert.Equal(("acme/shop needs a GitHub token. Add one in Settings (Contents: Read-only on this repo).", RepoRefusal.SignInNeeded, false, "acme/shop"),
            (none.Message, none.Refusal, none.HadToken, none.Repo?.FullName));
        var bad = await Assert.ThrowsAsync<GitAppException>(() => factory.ReadRepoAsync("not a repo"));
        Assert.Equal("That doesn't look like a Git URL.", bad.Message);

        // A token typed is tried in its place, and nothing is saved.
        var (repo, remote) = await factory.ReadRepoAsync("https://github.com/acme/shop.git", MoveInServiceTests.GoodToken);
        Assert.Equal(("acme/shop", "main"), (repo.FullName, remote.DefaultBranch));
        Assert.Equal(Header(MoveInServiceTests.GoodToken), headers[^1]);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));

        // In place of a saved one too; GitHub turning it away is the caller's alone, never the token watch's, while the
        // saved token's own refusal is reported as ever.
        await page.Rig.Settings.SetSecretAsync(SettingKeys.GitHubToken, "tok-saved");
        var refused = await Assert.ThrowsAsync<GitException>(() => factory.ReadRepoAsync("https://github.com/acme/shop", "tok-typed"));
        Assert.Equal((RepoRefusal.SignInRefused, true), (refused.Refusal, refused.HadToken));
        Assert.Equal(Header("tok-typed"), headers[^1]);
        Assert.Empty(heard);
        await Assert.ThrowsAsync<GitException>(() => factory.ReadRepoAsync("https://github.com/acme/shop"));
        Assert.Equal(Header("tok-saved"), headers[^1]);
        Assert.Equal(CredentialWatch.GitHubKey, Assert.Single(heard).Kind);
        // Only GitHub's and GitLab's tokens are tried this way.
        await Assert.ThrowsAsync<GitException>(() => page.Services.GetRequiredService<GitClient>().LsRemoteWithAsync(new BitbucketRepoRef("acme", "shop"), "tok-typed"));
    }

    [Theory]
    [InlineData("https://github.com/acme/shop", "fatal: could not read Username for 'https://github.com': terminal prompts disabled", false, RepoRefusal.SignInNeeded)]
    [InlineData("https://github.com/acme/shop", "remote: Invalid username or password.\nfatal: Authentication failed for 'https://github.com/acme/shop.git/'", true, RepoRefusal.SignInRefused)]
    [InlineData("https://github.com/acme/shop", "remote: Repository not found.\nfatal: repository 'https://github.com/acme/shop.git/' not found", true, RepoRefusal.NotFound)]
    [InlineData("https://github.com/acme/shop", "fatal: unable to access 'https://github.com/acme/shop.git/': Could not resolve host: github.com", false, null)]
    [InlineData("https://gitlab.com/acme/shop", "remote: HTTP Basic: Access denied\nfatal: Authentication failed for 'https://gitlab.com/acme/shop.git/'", true, RepoRefusal.SignInRefused)]
    [InlineData("https://gitlab.com/acme/shop", "fatal: unable to access 'https://gitlab.com/acme/shop.git/': The requested URL returned error: 403", true, RepoRefusal.SignInRefused)]
    [InlineData("https://gitlab.com/acme/shop", "remote: The project you were looking for could not be found or you don't have permission to view it.\nfatal: repository 'https://gitlab.com/acme/shop.git/' not found", true, RepoRefusal.NotFound)]
    [InlineData("https://gitlab.com/acme/shop", "fatal: unable to access 'https://gitlab.com/acme/shop.git/': The requested URL returned error: 429", true, null)]
    [InlineData("https://git.example.com/acme/shop.git", "fatal: unable to access 'https://git.example.com/acme/shop.git/': The requested URL returned error: 401", false, RepoRefusal.SignInNeeded)]
    [InlineData("https://git.example.com/acme/shop.git", "fatal: 'https://git.example.com/acme/shop.git' does not appear to be a git repository", true, RepoRefusal.NotFound)]
    [InlineData("ssh://git@git.example.com/acme/shop.git", "git@git.example.com: Permission denied (publickey).", true, RepoRefusal.SignInRefused)]
    [InlineData("ssh://git@git.example.com/acme/shop.git", "Host key verification failed.", true, null)]
    public void How_a_repos_host_said_no_is_read_from_gits_error(string url, string stderr, bool hasToken, RepoRefusal? expected)
    {
        Assert.True(RepoUrls.TryParse(url, GitLabRepoRef.DefaultInstance, out var repo, out _));
        Assert.Equal(expected, GitClient.Refusal(stderr, repo!, hasToken));
    }

    private static async Task<int> CountAsync(PageRig page)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Apps.CountAsync();
    }
}
