using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.Previews;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Previews of a Forgejo or Gitea repo's pull requests (security review 1): a pull request counts as the repo's own only
/// when its head is one of the repo's branches. One pushed for review (AGit: git push origin HEAD:refs/for/main/topic),
/// which anyone who can read the repo can open without a fork, is previewed only as a fork's is: while the app allows
/// forks, and then as a fork. So is one whose answer names a branch the repo doesn't have. No deploy runs: the rig's queue
/// never starts one.
/// </summary>
public sealed class GiteaPreviewTests : IDisposable
{
    private const string Instance = "https://git.example.com";
    private const string Owner = "gitea:https://git.example.com/acme";
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string C = "cccccccccccccccccccccccccccccccccccccccc";
    private const string Main = "1d2948cc693a1d2948cc693a1d2948cc693a1d29";

    private readonly AppsRig _rig = new();
    private readonly GitLabStub _forgejo = new();
    private readonly PreviewService _previews;
    private readonly int _orb;
    private string _open = "[]";

    public GiteaPreviewTests()
    {
        _previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings),
            new GitClient(_rig.Options, _rig.Settings), _rig.Home, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate,
            gitea: new GiteaApi(new GitLabStub.Factory(_forgejo), new GitHostStore(_rig.Settings)));
        _forgejo.Respond = r => r.RequestUri!.AbsolutePath == "/api/v1/repos/acme/orb/pulls"
            ? GitLabStub.Json(HttpStatusCode.OK, _open)
            : GitLabStub.Json(HttpStatusCode.NotFound, """{"message":"not found"}""");
        using var db = _rig.Db.CreateDbContext();
        var orb = db.Apps.Single(a => a.Slug == "orb");
        // The rig's orb, from a Forgejo repo: acme/orb on git.example.com.
        orb.Owner = Owner;
        db.SaveChanges();
        _orb = orb.Id;
    }

    public void Dispose() => _rig.Dispose();

    // A pull request as Forgejo lists it: the repo is id 7.
    private static string Pull(int number, string title, string label, string headRef, string sha) => new JsonObject
    {
        ["number"] = number, ["title"] = title, ["html_url"] = $"{Instance}/acme/orb/pulls/{number}",
        ["head"] = new JsonObject { ["label"] = label, ["ref"] = headRef, ["sha"] = sha, ["repo_id"] = 7, ["repo"] = new JsonObject { ["id"] = 7 } },
        ["base"] = new JsonObject { ["label"] = "main", ["ref"] = "main", ["repo_id"] = 7, ["repo"] = new JsonObject { ["id"] = 7 } },
    }.ToJsonString();

    private async Task TurnOnAsync(bool forks)
    {
        await using var db = _rig.Db.CreateDbContext();
        await db.Apps.Where(a => a.Id == _orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviewMode, PreviewMode.PullRequests).SetProperty(a => a.PreviewForks, forks));
    }

    private async Task CheckAsync()
    {
        List<AppDefinition> watched;
        await using (var db = _rig.Db.CreateDbContext())
            watched = await RepoWatcher.Watched(db.Apps.AsNoTracking()).Where(a => a.Id == _orb).ToListAsync();
        // The repo's branches are main and feature; each pull request's head is advertised as refs/pull/<n>/head.
        var remote = new RemoteInfo("main", [new RemoteBranch("feature", A), new RemoteBranch("main", Main)],
            [new RemotePull(1, A), new RemotePull(2, B), new RemotePull(3, C)]);
        await _previews.CheckRepoAsync(Owner, "orb", remote, poked: true, watched, new HashSet<int>());
    }

    private async Task<List<PreviewInfo>> PreviewsAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Previews.AsNoTracking().OrderBy(p => p.PullRequest).ToListAsync();
    }

    [Fact]
    public async Task A_pull_request_pushed_for_review_is_previewed_only_as_a_forks_is()
    {
        _open = $"[{Pull(1, "A feature", "feature", "feature", A)}, {Pull(2, "Pushed for review", "", "refs/pull/2/head", B)}, {Pull(3, "Names a branch", "gone", "gone", C)}]";

        // Forks off: only the pull request from one of the repo's branches.
        await TurnOnAsync(forks: false);
        await CheckAsync();
        var info = Assert.Single(await PreviewsAsync());
        Assert.Equal((1, false, "refs/pull/1/head"), (info.PullRequest, info.FromFork, info.Ref));

        // Forks on: the other two are previewed as forks' are, so they run without the parent's added capabilities,
        // security options and GPUs.
        await TurnOnAsync(forks: true);
        await CheckAsync();
        Assert.Equal([(1, false), (2, true), (3, true)], (await PreviewsAsync()).Select(p => (p.PullRequest ?? 0, p.FromFork)));
    }
}
