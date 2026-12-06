using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// The watcher's own loop, against a plain Git server of this machine's (a repo by its file:// URL; never GitHub): a commit
/// whose build failed on an older Gitberth is tried once more, a repo it can't read is said and left for five minutes,
/// and a look that fails as a whole is logged without stopping the watcher.
/// </summary>
public sealed class RepoWatcherLoopTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly string _repos = Directory.CreateTempSubdirectory("gitberth-watch-").FullName;

    public void Dispose()
    {
        _rig.Dispose();
        try { Directory.Delete(_repos, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, new ProcessOptions { WorkingDirectory = dir });
        Assert.True(r.Ok, $"git {string.Join(' ', args)}: {r.ErrorText}");
        return r.StdOut;
    }

    private async Task<Deployment?> RetryOfAsync(int appId)
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.AppId == appId && d.Trigger == DeployTrigger.Retry);
    }

    [Fact]
    public async Task The_watcher_retries_a_failed_build_says_which_repo_it_cant_read_and_lives_through_a_look_that_fails()
    {
        var git = new GitClient(_rig.Options, _rig.Settings);
        // git is the runner's (the Linux SDK image has it); a machine without it can't serve a repo either.
        if (await git.VersionAsync() is null) return;

        // The repo: one commit on main.
        var work = Path.Combine(_repos, "web");
        Directory.CreateDirectory(work);
        await GitAsync(work, "init", "--quiet", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(work, "index.html"), "<h1>hi</h1>\n");
        await GitAsync(work, "add", "index.html");
        await GitAsync(work, "-c", "user.name=Ada", "-c", "user.email=ada@example.com", "commit", "--quiet", "-m", "First");
        var sha = (await GitAsync(work, "rev-parse", "HEAD")).Trim();

        // orb and kanban are GitHub's: they aren't watched here.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.AutoDeploy, false));
        // site runs an older commit; its build of the branch's tip failed on an older Gitberth, so it's due one more try.
        var site = await _rig.AddAsync(new AppDefinition
        {
            Name = "site", Slug = "site", Owner = RepoRef.PlainPrefix + new Uri(work).AbsoluteUri, Repo = "web", Branch = "main",
            CurrentImage = "gitberth/site:1111111", CurrentCommit = new string('1', 40), LastAttemptedCommit = sha,
        });
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment
            {
                AppId = site, Trigger = DeployTrigger.Poll, Status = DeployStatus.Failed, CommitSha = sha, GitberthBuild = "an-older-build", FinishedAt = DateTime.UtcNow.AddHours(-1),
            });
            await db.SaveChangesAsync();
        }
        // docs' repo isn't there (moved, or the server is down).
        var gone = new Uri(Path.Combine(_repos, "gone")).AbsoluteUri;
        var docs = await _rig.AddAsync(new AppDefinition { Name = "docs", Slug = "docs", Owner = RepoRef.PlainPrefix + gone, Repo = "gone", Branch = "main" });

        var state = new WatchState();
        var logger = new LogLines<RepoWatcher>();
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, state, logger) { FirstLook = TimeSpan.Zero };
        await watcher.StartAsync(CancellationToken.None);
        try
        {
            var retry = await Eventually.UntilAsync(() => RetryOfAsync(site), "site's retry to be queued");
            Assert.Equal(DeployStatus.Queued, retry.Status);
            Assert.True(logger.Has($"Retrying site at {sha[..7]}, whose last build failed"), string.Join("\n", logger.All));
            Assert.Equal(sha, state.Get(site)!.RemoteSha);

            await Eventually.UntilAsync(() => logger.Has($"Can't check {RepoRef.PlainPrefix}{gone}/gone for changes"), "docs' repo to be said unreadable");
            Assert.Null(state.Get(docs)!.RemoteSha);
            Assert.NotNull(state.Get(docs)!.Error);
            Assert.True(state.InBackoff($"{RepoRef.PlainPrefix}{gone}/gone"));
            Assert.Null(await RetryOfAsync(docs));

            // A look that fails as a whole (the deployments can't be read): said, and the next one still comes.
            await using (var db = _rig.Db.CreateDbContext())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE Deployments RENAME TO DeploymentsGone");
            state.CheckNow();
            await Eventually.UntilAsync(() => logger.Has("Warning: Checking repositories for changes failed"), "the failed look to be logged");
        }
        finally
        {
            await watcher.StopAsync(CancellationToken.None);
        }
        Assert.True(watcher.ExecuteTask!.IsCompletedSuccessfully);
    }
}
