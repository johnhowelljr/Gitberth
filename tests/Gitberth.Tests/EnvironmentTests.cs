using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Previews;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Environments that last (staging), like Vercel's custom environments: their names and the branches they follow, which
/// variables win, adding one, the watcher's deploys on a push to its branch, previews leaving them alone, Promote and Remove.
/// No deploy runs: the rig's queue never starts one.
/// </summary>
public sealed class EnvironmentTests : IDisposable
{
    private const string Main = "1d2948cc693a1d2948cc693a1d2948cc693a1d29";
    private const string S1 = "5151515151515151515151515151515151515151";
    private const string S2 = "5252525252525252525252525252525252525252";

    private readonly AppsRig _rig = new();
    private readonly PreviewService _previews;
    private readonly int _orb;

    public EnvironmentTests()
    {
        _previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new NoNetwork(), _rig.Settings),
            new GitClient(_rig.Options, _rig.Settings), _rig.Home, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate);
        using var db = _rig.Db.CreateDbContext();
        _orb = db.Apps.Single(a => a.Slug == "orb").Id;
    }

    public void Dispose() => _rig.Dispose();

    // GitHub, as far as previews ask it: the repo has no open pull requests.
    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NoPulls(), disposeHandler: true);

        private sealed class NoPulls : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(request.RequestUri!.AbsolutePath == "/repos/acme/orb/pulls"
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    // ---- Names and branches ----

    [Theory]
    [InlineData("staging", null)]
    [InlineData("qa-2", null)]
    [InlineData("", "Give the environment a name")]
    [InlineData("Staging", "lower-case")]
    [InlineData("2nd", "starts with a letter")]
    [InlineData("production", "taken by Gitberth's own scopes")]
    [InlineData("preview", "taken by Gitberth's own scopes")]
    [InlineData("a-very-long-environment-name", "at most 20")]
    public void An_environments_name_is_lower_case_and_never_a_scope_of_its_own(string name, string? problem)
    {
        var said = EnvironmentNames.Problem(name);
        if (problem is null) Assert.Null(said);
        else Assert.Contains(problem, said);
        Assert.Equal("my-staging", EnvironmentNames.Normalize(" My Staging "));
    }

    [Fact]
    public void A_branch_or_a_glob_is_matched_as_git_names_it()
    {
        Assert.True(EnvironmentNames.Matches("staging", "staging"));
        Assert.False(EnvironmentNames.Matches("staging", "staging-2"));
        Assert.True(EnvironmentNames.Matches("release/*", "release/1.2"));
        Assert.True(EnvironmentNames.Matches("release/*", "release/1.2/hotfix"));
        Assert.False(EnvironmentNames.Matches("release/*", "releases/1"));
        Assert.True(EnvironmentNames.Matches("qa-?", "qa-1"));
        Assert.False(EnvironmentNames.Matches("qa-?", "qa-12"));
        // Characters a regex would take are plain here.
        Assert.False(EnvironmentNames.Matches("v1.0", "v1x0"));

        Assert.Null(EnvironmentNames.BranchProblem("release/*"));
        Assert.Contains("every branch", EnvironmentNames.BranchProblem("*"));
        Assert.Contains("refs/heads", EnvironmentNames.BranchProblem("refs/heads/staging"));
        Assert.Contains("no spaces", EnvironmentNames.BranchProblem("my branch"));
    }

    [Fact]
    public void An_environments_domain_is_one_level_below_the_zone()
    {
        Assert.Equal("app-staging.example.com", EnvironmentNames.Hostname("app.example.com", "orb", "staging"));
        Assert.Equal("orb-staging.example.com", EnvironmentNames.Hostname("example.com", "orb", "staging"));
        Assert.Null(EnvironmentNames.Hostname("localhost", "orb", "staging"));
    }

    [Fact]
    public void A_glob_follows_the_matching_branch_that_got_a_new_commit_last_and_never_productions()
    {
        RemoteBranch[] Branches(string r1, string r2) => [new("main", Main), new("release/1", r1), new("release/2", r2)];

        // The first look: two match and none has moved, so it waits; one of them alone would be followed.
        var (branch, seen) = EnvironmentNames.Follow("release/*", null, "main", Branches(S1, S1), null);
        Assert.Null(branch);
        Assert.Equal("release/1", EnvironmentNames.Follow("release/*", null, "main", [new("main", Main), new("release/1", S1)], null).Branch);

        // release/2 gets a commit: followed.
        (branch, seen) = EnvironmentNames.Follow("release/*", null, "main", Branches(S1, S2), seen);
        Assert.Equal("release/2", branch);
        // Nothing moves: it stays.
        (branch, seen) = EnvironmentNames.Follow("release/*", branch, "main", Branches(S1, S2), seen);
        Assert.Equal("release/2", branch);
        // release/1 gets one: followed now.
        (branch, seen) = EnvironmentNames.Follow("release/*", branch, "main", Branches(S2, S2), seen);
        Assert.Equal("release/1", branch);
        // After a restart (nothing remembered) it keeps its branch while that's still there.
        Assert.Equal("release/1", EnvironmentNames.Follow("release/*", "release/1", "main", Branches(S2, S2), null).Branch);
        // Production's branch is never followed, even when the glob matches it.
        Assert.Null(EnvironmentNames.Follow("*n", null, "main", [new("main", Main)], null).Branch);
    }

    // ---- Which variables win ----

    private static EnvVar Var(int id, string key, EnvScope scope, string value, string environment = "") =>
        new() { Id = id, Key = key, Scope = scope, Environment = environment, ProtectedValue = value };

    [Fact]
    public void An_environment_gets_the_values_for_all_deploys_and_its_own_which_win_and_never_productions_or_previews()
    {
        List<EnvVar> vars =
        [
            Var(1, "API_URL", EnvScope.All, "all"), Var(2, "API_URL", EnvScope.Production, "prod"), Var(3, "API_URL", EnvScope.Preview, "preview"),
            Var(4, "API_URL", EnvScope.Environment, "staging", "staging"), Var(5, "FLAG", EnvScope.All, "on"), Var(6, "FLAG", EnvScope.Environment, "qa", "qa"),
            Var(7, "ONLY_PROD", EnvScope.Production, "x"),
        ];
        string Got(EnvTarget target) => string.Join(",", EnvScopes.ForDeploy(vars, target).OrderBy(v => v.Key).Select(v => $"{v.Key}={v.ProtectedValue}"));

        Assert.Equal("API_URL=staging,FLAG=on", Got(EnvTarget.For("staging")));
        Assert.Equal("API_URL=all,FLAG=qa", Got(EnvTarget.For("qa")));
        Assert.Equal("API_URL=prod,FLAG=on,ONLY_PROD=x", Got(EnvTarget.Production));
        Assert.Equal("API_URL=preview,FLAG=on", Got(EnvTarget.Preview));
        Assert.Equal("API_URL (staging)", EnvScopes.Named("API_URL", EnvScope.Environment, "staging"));
    }

    [Fact]
    public void Shared_variables_follow_the_same_rule_for_an_environment()
    {
        List<SharedVariable> rows =
        [
            new() { Id = 1, Key = "SENTRY_ENV", Scope = EnvScope.All, EveryApp = true, ProtectedValue = "a" },
            new() { Id = 2, Key = "SENTRY_ENV", Scope = EnvScope.Environment, Environment = "staging", EveryApp = true, ProtectedValue = "b" },
            new() { Id = 3, Key = "SENTRY_ENV", Scope = EnvScope.Preview, EveryApp = true, ProtectedValue = "c" },
        ];
        Assert.Equal(2, Assert.Single(SharedEnv.InScope(rows, 7, EnvTarget.For("staging"))).Id);
        Assert.Equal(1, Assert.Single(SharedEnv.InScope(rows, 7, EnvTarget.For("qa"))).Id);
        Assert.Equal(3, Assert.Single(SharedEnv.InScope(rows, 7, EnvTarget.Preview)).Id);
    }

    [Fact]
    public void A_GitLab_variable_scoped_to_the_environments_name_reaches_it_over_the_one_for_every_deploy()
    {
        List<RepoVariable> all =
        [
            new("API_URL", "everywhere", Scope: "*"), new("API_URL", "on-staging", Scope: "staging"), new("API_URL", "on-previews", Scope: "preview/*"),
            new("DEPLOY_KEY", "k", Scope: "*", Protected: true),
        ];
        var (used, notes) = RepoVariables.Scoped(all, preview: true, environment: "staging");
        Assert.Equal("on-staging", Assert.Single(used).Value);
        Assert.Contains(notes, n => n.Contains("Not given to the staging environment: DEPLOY_KEY", StringComparison.Ordinal));
        Assert.Equal("everywhere", Assert.Single(RepoVariables.Scoped(all, preview: true, environment: "qa").Used).Value);
    }

    [Fact]
    public void Vercels_target_env_is_the_environments_name_and_its_env_is_preview()
    {
        var facts = new DeployFacts("app-staging.example.com", "acme", "orb", "staging", Main, "m", "a", AppTraits.None, Production: false,
            ProductionDomain: "app.example.com", Preview: true, TargetEnv: "staging");
        var vars = VercelEnv.For(facts).ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(("preview", "staging", "app.example.com"), (vars["VERCEL_ENV"], vars["VERCEL_TARGET_ENV"], vars["VERCEL_PROJECT_PRODUCTION_URL"]));
    }

    [Fact]
    public void An_environments_commit_status_is_gitberths_own_to_wait_for_checks()
    {
        // The status an environment's deploy posts ("Gitberth: shop (staging)") never counts as a check it waits for.
        Assert.True(ChecksWords.Ours("Gitberth: shop (staging)"));
        Assert.False(ChecksWords.Ours("staging / build"));
    }

    [Fact]
    public void A_variable_that_would_give_an_environment_productions_database_stops_it_unless_it_has_its_own()
    {
        var target = EnvTarget.For("staging");
        var shared = PreviewDatabases.Find([("DATABASE_URL", "postgres://u:p@db/prod", EnvScope.All, "")], [], [], target);
        Assert.Equal("DATABASE_URL", Assert.Single(shared).Name);
        Assert.Contains("would reach the staging environment with production's value", PreviewDatabases.Refusal(shared, "orb", environment: "staging"));
        Assert.Empty(PreviewDatabases.Find([("DATABASE_URL", "postgres://u:p@db/prod", EnvScope.All, ""), ("DATABASE_URL", "postgres://u:p@db/staging", EnvScope.Environment, "staging")],
            [], [], target));
        // Another environment's value is no help to this one.
        Assert.Single(PreviewDatabases.Find([("DATABASE_URL", "postgres://u:p@db/prod", EnvScope.All, ""), ("DATABASE_URL", "postgres://u:p@db/qa", EnvScope.Environment, "qa")],
            [], [], target));
    }

    // ---- Adding, deploying, previews, promote, remove ----

    private async Task<(AppDefinition Row, PreviewInfo Info)> EnvironmentAsync(string name)
    {
        await using var db = _rig.Db.CreateDbContext();
        var info = await db.Previews.AsNoTracking().SingleAsync(p => p.Environment == name);
        var row = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Domains).SingleAsync(a => a.Id == info.AppId);
        return (row, info);
    }

    [Fact]
    public async Task Adding_an_environment_makes_an_app_of_its_own_that_deploys_on_push_with_its_own_port_and_domain()
    {
        await _rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _rig.AddAsync(new CustomDomain { AppId = _orb, Hostname = "app.example.com" });

        var added = await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("Staging", "staging", PreviewDatabaseMode.CopyOfProduction));

        Assert.Null(added.Problem);
        var (row, info) = await EnvironmentAsync("staging");
        Assert.Equal(added.AppId, row.Id);
        Assert.Equal(("orb-staging", "orb · staging", _orb, true, "staging"), (row.Slug, row.Name, row.ParentAppId, row.AutoDeploy, row.Branch));
        Assert.Equal((PreviewKind.Environment, "refs/heads/staging", (string?)null, PreviewDatabaseMode.CopyOfProduction), (info.Kind, info.Ref, info.Pattern, info.Databases));
        var web = Assert.Single(row.Ports);
        Assert.Equal((PortAccess.Lan, true), (web.Access, web.IsWeb));
        Assert.NotNull(web.HostPort);
        Assert.Equal("app-staging.example.com", Assert.Single(row.Domains).Hostname);
        // The watcher takes it: it deploys on a push to its branch.
        await using (var db = _rig.Db.CreateDbContext())
            Assert.Contains(row.Id, await RepoWatcher.Watched(db.Apps.AsNoTracking(), db.Previews.AsNoTracking()).Select(a => a.Id).ToListAsync());

        // What can't be added.
        Assert.Contains("already", (await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("staging", "other"))).Problem);
        Assert.Contains("production's branch", (await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("qa", "main"))).Problem);
        Assert.Contains("follows staging already", (await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("qa", "staging"))).Problem);
        Assert.Contains("taken", (await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("production", "prod"))).Problem);
        // A glob: no branch until one matches.
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("rc", "release/*"))).Problem);
        var (glob, globInfo) = await EnvironmentAsync("rc");
        Assert.Equal(("", "release/*"), (glob.Branch, globInfo.Pattern));

        var list = await _previews.ListEnvironmentsAsync(_orb, "192.168.1.10");
        Assert.Equal(["rc", "staging"], list.Select(e => e.Environment));
        Assert.Equal("Waiting for a push to a branch that matches release/*", list[0].StateText);
        Assert.Equal(0, await _previews.CountAsync(_orb));
        Assert.Equal(2, await _previews.CountEnvironmentsAsync(_orb));
    }

    [Fact]
    public async Task The_watcher_deploys_an_environment_on_a_push_to_its_branch_even_when_production_is_deployed_by_hand()
    {
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.AutoDeploy, false));
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("staging", "staging"))).Problem);
        var (row, _) = await EnvironmentAsync("staging");
        var remote = new Remote { Branches = { ["main"] = Main, ["staging"] = S1 } };
        var git = new GitClient(_rig.Options, _rig.Settings) { Runner = remote.RunAsync };
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, new WatchState(), NullLogger<RepoWatcher>.Instance, _previews);

        await watcher.CheckAsync(CancellationToken.None);

        await using (var db = _rig.Db.CreateDbContext())
        {
            var deploy = Assert.Single(await db.Deployments.AsNoTracking().Where(d => d.AppId == row.Id).ToListAsync());
            Assert.Equal((S1, DeployTrigger.Poll), (deploy.CommitSha, deploy.Trigger));
            Assert.Empty(await db.Deployments.AsNoTracking().Where(d => d.AppId == _orb).ToListAsync());
        }
    }

    [Fact]
    public async Task A_glob_environment_moves_to_the_branch_that_got_the_newest_commit()
    {
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("rc", "release/*"))).Problem);
        var (row, _) = await EnvironmentAsync("rc");

        // First look: two branches match, none moved yet.
        Assert.Null(await _previews.FollowAsync(row.Id, "release/*", "", "main", [new("main", Main), new("release/1", S1), new("release/2", S1)]));
        // release/2 gets a commit: its rows follow it (what its deploys fetch).
        Assert.Equal("release/2", await _previews.FollowAsync(row.Id, "release/*", "", "main", [new("main", Main), new("release/1", S1), new("release/2", S2)]));
        var (after, info) = await EnvironmentAsync("rc");
        Assert.Equal(("release/2", "release/2", "refs/heads/release/2"), (after.Branch, info.Branch, info.Ref));
    }

    [Fact]
    public async Task Previews_turned_off_their_tidying_and_branch_previews_leave_an_environment_alone()
    {
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("staging", "staging"))).Problem);
        var (row, _) = await EnvironmentAsync("staging");

        Assert.Null((await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.PullRequestsAndBranches, 3, 7, false, true))).Problem);
        // Branch previews are on: staging is the environment's, so it gets no preview of its own, even with a new commit.
        List<AppDefinition> watched;
        await using (var db = _rig.Db.CreateDbContext())
            watched = await RepoWatcher.Watched(db.Apps.AsNoTracking(), db.Previews.AsNoTracking()).Where(a => a.Owner == "acme" && a.Repo == "orb").ToListAsync();
        await _previews.CheckRepoAsync("acme", "orb", new RemoteInfo("main", [new("main", Main), new("staging", S1)], []), false, watched, new HashSet<int>());
        await _previews.CheckRepoAsync("acme", "orb", new RemoteInfo("main", [new("main", Main), new("staging", S2)], []), false, watched, new HashSet<int>());
        await using (var db = _rig.Db.CreateDbContext())
            Assert.Equal([row.Id], await db.Apps.AsNoTracking().Where(a => a.ParentAppId == _orb).Select(a => a.Id).ToListAsync());

        // Previews off, and the watcher's tidying after: the environment stays.
        Assert.Null((await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.Off, 3, 7, false, true))).Problem);
        await _previews.TidyAsync();
        await using (var db = _rig.Db.CreateDbContext())
            Assert.True(await db.Apps.AnyAsync(a => a.Id == row.Id));
    }

    [Fact]
    public async Task Promote_builds_the_environments_commit_as_production()
    {
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("staging", "staging"))).Problem);
        var (row, _) = await EnvironmentAsync("staging");
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentCommit, S1));
        _previews.ProductionHead = (_, _) => Task.FromResult<string?>(Main);

        var deployment = await _previews.PromoteAsync(row.Id);

        await using (var db = _rig.Db.CreateDbContext())
        {
            var dep = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == deployment);
            Assert.Equal((_orb, DeployTrigger.Promote, S1), (dep.AppId, dep.Trigger, dep.CommitSha));
            Assert.Equal(Main, (await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _orb)).PromotedOverCommit);
            Assert.Contains(await db.Activity.AsNoTracking().Where(a => a.AppId == _orb).Select(a => a.Text).ToListAsync(),
                t => t.StartsWith("Environment staging promoted", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Removing_an_environment_takes_its_app_and_its_variables_and_leaves_the_rest()
    {
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("staging", "staging"))).Problem);
        Assert.Null((await _previews.AddEnvironmentAsync(_orb, new EnvironmentRequest("qa", "qa"))).Problem);
        var (row, _) = await EnvironmentAsync("staging");
        await _rig.AddAsync(new EnvVar { AppId = _orb, Key = "API_URL", Scope = EnvScope.Environment, Environment = "staging", ProtectedValue = _rig.Protector.Protect("s") });
        await _rig.AddAsync(new EnvVar { AppId = _orb, Key = "API_URL", Scope = EnvScope.Environment, Environment = "qa", ProtectedValue = _rig.Protector.Protect("q") });
        await _rig.AddAsync(new EnvVar { AppId = _orb, Key = "API_URL", Scope = EnvScope.All, ProtectedValue = _rig.Protector.Protect("a") });
        Assert.Equal(1, await _previews.EnvironmentVariablesAsync(_orb, "staging"));

        await _previews.RemoveEnvironmentAsync(row.Id);

        await using var db = _rig.Db.CreateDbContext();
        Assert.False(await db.Apps.AnyAsync(a => a.Id == row.Id));
        Assert.Equal(["qa"], await db.Previews.AsNoTracking().Select(p => p.Environment!).ToListAsync());
        Assert.Equal([(EnvScope.All, ""), (EnvScope.Environment, "qa")],
            (await db.EnvVars.AsNoTracking().Where(v => v.AppId == _orb).ToListAsync()).Select(v => (v.Scope, v.Environment)).OrderBy(x => x.Scope).ToList());
        Assert.Contains(await db.Activity.AsNoTracking().Where(a => a.AppId == _orb).Select(a => a.Text).ToListAsync(), t => t == "Environment staging removed.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _previews.RemoveEnvironmentAsync(row.Id));
    }

    // git ls-remote's answer for acme/orb: these branches at these commits.
    private sealed class Remote
    {
        public Dictionary<string, string> Branches { get; } = new(StringComparer.Ordinal);

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct) =>
            Task.FromResult(new ProcessResult(0, "ref: refs/heads/main\tHEAD\n" + string.Concat(Branches.Select(b => $"{b.Value}\trefs/heads/{b.Key}\n")), ""));
    }
}
