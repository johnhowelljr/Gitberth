using System.Net;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Previews;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// What the preview tests left: a parent whose previews can't be checked is logged and the others go on; a skip record that
/// isn't JSON is none; a preview that can't be made is logged; Promote when the branch can't be read; a settings save
/// whose fork previews can't get their variables again or whose domains can't be synced says so; closed pull requests of
/// a Forgejo, a Bitbucket and a plain Git parent; a fork no pull request comes from any more is forgotten; a long preview
/// label, three shared database variables, and the words for a copy of production's database.
/// </summary>
public sealed class PreviewLeftoversTests : IDisposable
{
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string F = "ffffffffffffffffffffffffffffffffffffffff";
    private const string Main = "1d2948cc693a1d2948cc693a1d2948cc693a1d29";

    private readonly AppsRig _rig = new();
    private readonly GitLabStub _host = new();
    private readonly AuditLog _audit = new();
    private readonly LogLines<PreviewService> _log = new();
    private readonly PreviewService _previews;
    private readonly int _orb;

    public PreviewLeftoversTests()
    {
        var store = new GitHostStore(_rig.Settings);
        // ls-remote: a Bitbucket fork's main is F; anything else (the orb's own repo on GitHub) can't be read.
        var git = new GitClient(_rig.Options, _rig.Settings, hosts: store)
        {
            Runner = (args, _, _) => Task.FromResult(args[^1] == "https://bitbucket.org/someone/orb.git"
                ? new ProcessResult(0, $"ref: refs/heads/main\tHEAD\n{F}\trefs/heads/main\n", "")
                : new ProcessResult(128, "", "fatal: unable to access the repository: Could not resolve host")),
        };
        var factory = new GitLabStub.Factory(_host);
        _previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(factory, _rig.Settings), git, _rig.Home, _rig.Activity,
            new WatchState(), _log, gate: _rig.PreviewGate, repoVariables: _rig.RepoVariables, protector: _rig.Protector, audit: _audit, databases: _rig.Databases,
            gitea: new GiteaApi(factory, store), bitbucket: new BitbucketApi(factory, store));
        _orb = _rig.OrbId;
    }

    public void Dispose() => _rig.Dispose();

    private async Task OrbAsync(string owner, bool forks = false)
    {
        await using var db = _rig.Db.CreateDbContext();
        await db.Apps.Where(a => a.Id == _orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.Owner, owner).SetProperty(a => a.PreviewMode, PreviewMode.PullRequests)
            .SetProperty(a => a.PreviewForks, forks));
    }

    private async Task CheckAsync(string owner, RemoteInfo? remote = null)
    {
        List<AppDefinition> watched;
        await using (var db = _rig.Db.CreateDbContext())
            watched = await RepoWatcher.Watched(db.Apps.AsNoTracking()).Where(a => a.Id == _orb).ToListAsync();
        await _previews.CheckRepoAsync(owner, "orb", remote ?? new RemoteInfo("main", [new RemoteBranch("main", Main)]), true, watched, new HashSet<int>());
    }

    private async Task SqlAsync(string sql)
    {
        await using var db = _rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    // A preview that runs, as made before (its own row, its container up).
    private async Task<int> RunningPreviewAsync(int number, bool fromFork, string? headRepo = null)
    {
        var id = await _rig.AddAsync(new AppDefinition
        {
            Name = $"orb · PR #{number}", Slug = $"orb-pr-{number}", Owner = "acme", Repo = "orb", ParentAppId = _orb, AutoDeploy = false,
            CurrentImage = $"gitberth/orb-pr-{number}:1", CurrentCommit = Main,
        });
        await _rig.AddAsync(new PreviewInfo
        {
            AppId = id, ParentAppId = _orb, Kind = PreviewKind.PullRequest, Branch = "feature", PullRequest = number, Ref = $"refs/pull/{number}/head", HeadSha = Main,
            FromFork = fromFork, HeadRepo = headRepo, LastActivityAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
        });
        _rig.Engine.AddLike("gb-kanban", $"gb-orb-pr-{number}");
        return id;
    }

    private async Task<List<PreviewInfo>> PreviewsAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Previews.AsNoTracking().OrderBy(p => p.PullRequest).ToListAsync();
    }

    [Fact]
    public async Task A_parent_whose_previews_cant_be_checked_is_logged_and_a_skip_record_that_isnt_json_is_none()
    {
        await OrbAsync("acme");
        await _rig.Settings.SetAsync(PreviewService.SkipsKey(_orb), "{not json");
        await CheckAsync("acme");
        Assert.DoesNotContain(_log.All, l => l.StartsWith("Warning", StringComparison.Ordinal));

        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Previews\" RENAME TO \"PreviewsGone\";");
        await CheckAsync("acme");
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"PreviewsGone\" RENAME TO \"Previews\";");

        Assert.True(_log.Has("Warning: Checking the previews of orb failed | SQLite Error 1: 'no such table: Previews'"), string.Join("\n", _log.All));
    }

    [Fact]
    public async Task A_preview_that_cant_be_made_is_logged()
    {
        await OrbAsync("acme");
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/repos/acme/orb/pulls"
            ? GitLabStub.Json(HttpStatusCode.OK, """[{"number":12,"title":"Add login","html_url":"https://github.com/acme/orb/pull/12","head":{"ref":"feature","sha":"A","repo":{"full_name":"acme/orb"}},"base":{"repo":{"full_name":"acme/orb"}}}]""".Replace("\"A\"", $"\"{A}\"", StringComparison.Ordinal))
            : null;
        await SqlAsync("CREATE TRIGGER no_previews BEFORE INSERT ON \"Previews\" BEGIN SELECT RAISE(ABORT, 'no previews now'); END;");

        await CheckAsync("acme", new RemoteInfo("main", [new RemoteBranch("main", Main), new RemoteBranch("feature", A)], [new RemotePull(12, A)]));

        Assert.Empty(await PreviewsAsync());
        Assert.True(_log.Has("Warning: Couldn't make the preview of orb for PR #12"), string.Join("\n", _log.All));
    }

    [Fact]
    public async Task Promote_says_so_when_neither_the_branch_nor_the_watcher_knows_productions_newest_commit()
    {
        await OrbAsync("acme");
        var preview = await RunningPreviewAsync(8, fromFork: false);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _previews.PromoteAsync(preview));

        Assert.Equal("Gitberth can't see the newest commit on main right now, so production can't be kept on the preview's. Try again in a moment.", refused.Message);
    }

    [Fact]
    public async Task A_settings_save_says_what_it_couldnt_do_and_audits_the_days_previews_last()
    {
        await OrbAsync("acme", forks: true);
        var fork = await RunningPreviewAsync(7, fromFork: true);
        var own = await RunningPreviewAsync(8, fromFork: false);
        await _rig.AddAsync(new CustomDomain { AppId = own, Hostname = "app-pr-8.example.com" });
        var orb = (await _rig.RowAsync(a => a.Id == _orb))!;
        // The fork's preview can't be reached in Docker now.
        _rig.Engine.BeforeRequest = path => path.Contains("gb-orb-pr-7", StringComparison.Ordinal) ? throw new InvalidOperationException("Docker broke off.") : Task.CompletedTask;
        _rig.Engine.BeforeCommand = line => line.Contains("gb-orb-pr-7", StringComparison.Ordinal) ? throw new InvalidOperationException("Docker broke off.") : Task.CompletedTask;

        // Forks' previews get the app's secrets now, and previews last a day.
        var saved = await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.PullRequests, 3, 1, Forks: true, Protect: orb.ProtectPreviews, ForkSecrets: true));

        Assert.Equal(((string?)null, (string?)null), (saved.Problem, saved.Warning));
        Assert.True(_log.Has($"Warning: Couldn't give preview {fork} its settings and variables again | Docker broke off."), string.Join("\n", _log.All));
        var change = Assert.Single(_audit.Entries, e => e.Action == "app.previews.changed");
        Assert.Contains(change.Changes, c => c.Field == "Removed after" && c.To == "1 day");

        // Their domains' protection turned the other way while Gitberth's settings can't be read: the domains can't follow.
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        saved = await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.PullRequests, 3, 1, Forks: true, Protect: !orb.ProtectPreviews, ForkSecrets: true));
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"SettingsGone\" RENAME TO \"Settings\";");

        Assert.Null(saved.Problem);
        Assert.StartsWith("Gitberth couldn't update the previews' domains in Cloudflare (SQLite Error 1: 'no such table: Settings'", saved.Warning);
    }

    [Fact]
    public async Task Closed_pull_requests_of_forgejo_bitbucket_and_plain_git_parents_and_a_fork_no_pull_request_comes_from_any_more()
    {
        // Forgejo says PR #2 was merged.
        await OrbAsync("gitea:https://git.example.com/acme");
        await RunningPreviewAsync(2, fromFork: false);
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/api/v1/repos/acme/orb/pulls/2" ? GitLabStub.Json(HttpStatusCode.OK, """{"number":2,"merged":true}""") : null;
        await CheckAsync("gitea:https://git.example.com/acme");
        Assert.Empty(await PreviewsAsync());
        Assert.Contains(await _rig.Activity.ForAsync("gb-orb", _orb), i => i.Text == "Preview PR #2 removed: the pull request was merged.");

        // Bitbucket: a fork's pull request, read from the fork; then it's declined, and the fork is forgotten.
        await OrbAsync("bitbucket:acme", forks: true);
        var open = """
            {"values":[{"id":5,"title":"From a fork","source":{"branch":{"name":"main"},"commit":{"hash":"ffffffffffff"},"repository":{"full_name":"someone/orb"}},"destination":{"repository":{"full_name":"acme/orb"}}}]}
            """;
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/2.0/repositories/acme/orb/pullrequests" => GitLabStub.Json(HttpStatusCode.OK, open),
            "/2.0/repositories/acme/orb/pullrequests/5" => GitLabStub.Json(HttpStatusCode.OK, """{"id":5,"state":"DECLINED"}"""),
            _ => null,
        };
        await CheckAsync("bitbucket:acme");
        Assert.Equal([(5, true, F)], (await PreviewsAsync()).Select(p => (p.PullRequest ?? 0, p.FromFork, p.HeadSha)));
        open = """{"values":[]}""";
        await CheckAsync("bitbucket:acme");
        Assert.Empty(await PreviewsAsync());
        Assert.Contains(await _rig.Activity.ForAsync("gb-orb", _orb), i => i.Text == "Preview PR #5 removed: the pull request was closed.");

        // A plain Git server has no pull requests: one the app had before is closed, and nobody says whether it was merged.
        await OrbAsync("git:git.example.org/acme");
        await RunningPreviewAsync(3, fromFork: false);
        await CheckAsync("git:git.example.org/acme");
        Assert.Empty(await PreviewsAsync());
        Assert.DoesNotContain(_log.All, l => l.StartsWith("Warning: Checking the previews", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Database_variables_the_previews_page_cant_read_are_logged_and_the_rest_is_shown()
    {
        await OrbAsync("acme");
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\"; ALTER TABLE \"ManagedDatabases\" RENAME TO \"ManagedDatabasesGone\";");

        var view = await _previews.DatabasesAsync(_orb, PreviewDatabaseMode.CopyOfProduction);

        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"SettingsGone\" RENAME TO \"Settings\"; ALTER TABLE \"ManagedDatabasesGone\" RENAME TO \"ManagedDatabases\";");
        Assert.NotNull(view);
        Assert.True(_log.Has("Debug: Couldn't read acme/orb's GitHub variables for its Previews section"), string.Join("\n", _log.All));
        Assert.True(_log.Has("Debug: Couldn't work out the databases of orb's previews | SQLite Error 1: 'no such table: ManagedDatabases'"), string.Join("\n", _log.All));
    }

    [Fact]
    public void A_long_label_is_cut_with_a_hash_three_shared_variables_are_listed_and_a_copy_of_production_is_worded()
    {
        var branch = "feature-with-a-long-name-for-testing-now";
        var host = PreviewNames.Hostname("example.com", "a-forty-character-parent-slug-for-orbs-1", PreviewKind.Branch, branch, null)!;
        var label = host[..host.IndexOf('.', StringComparison.Ordinal)];
        Assert.True(label.Length <= PreviewNames.MaxLabel, host);
        Assert.EndsWith("-" + PreviewNames.Hash("branch/" + branch) + ".example.com", host, StringComparison.Ordinal);

        Assert.StartsWith("A_URL, DATABASE_URL and REDIS_URL would reach this preview with production's value (from Gitberth and the repo's GitHub variables)",
            PreviewDatabases.Refusal([new("A_URL", false), new("DATABASE_URL", false), new("REDIS_URL", true)], "orb"), StringComparison.Ordinal);
        Assert.Equal("a copy of production's", PreviewService.DatabaseWords(PreviewDatabaseMode.CopyOfProduction));
    }
}
