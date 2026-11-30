using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// [B6] A deploy sets Settings › Shared variables beside the app's own: the ones that reach it for production, the app's
/// own value of a name winning; a secret one never on docker's command line or in the log; and what it set is kept, so a
/// change made afterwards shows as not live yet.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    [Fact]
    public async Task A_deploy_sets_the_shared_variables_that_reach_the_app_its_own_value_winning_and_keeps_what_it_set()
    {
        const string secret = "s3cr3t-api-key";
        await using (var db = _db.CreateDbContext())
        {
            db.EnvVars.Add(new EnvVar { AppId = _appId, Key = "OWN", ProtectedValue = _protector.Protect("the app's own") });
            db.SharedVariables.AddRange(
                new SharedVariable { Key = "TZ", ProtectedValue = _protector.Protect("Europe/Berlin"), EveryApp = true },
                new SharedVariable { Key = "OWN", ProtectedValue = _protector.Protect("shared"), EveryApp = true },
                new SharedVariable { Key = "MAIL_PASSWORD", ProtectedValue = _protector.Protect(secret), IsSecret = true, EveryApp = true },
                new SharedVariable { Key = "PREVIEWS_GET", ProtectedValue = _protector.Protect("only previews"), Scope = EnvScope.Preview, EveryApp = true },
                new SharedVariable { Key = "NOT_PICKED", ProtectedValue = _protector.Protect("another app's"), EveryApp = false });
            await db.SaveChangesAsync();
        }
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var store = new SharedStore(_db, _protector);
        var pipeline = new DeployPipeline(_db, new GitClient(_options, _settings), docker, new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options,
            new Factory(_cloudflare), new RepoVariables(new GitHubApi(new Factory(_cloudflare)), _settings), _domains, new WatchState(), new Lifetime(),
            NullLogger<DeployPipeline>.Instance, sharedVariables: store)
        {
            StableFor = TimeSpan.FromMilliseconds(40),
            StatePoll = TimeSpan.FromMilliseconds(5),
            TunnelWait = Eventually.Limit,
            ListenWait = TimeSpan.Zero,
        };
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.ConfigChange, ImageTag = "gitberth/web:2", CommitSha = NewCommit };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await pipeline.RunAsync(new DeployRequest(_appId, id, Build: false, Image: "gitberth/web:2"), CancellationToken.None);

        await using (var db = _db.CreateDbContext())
            Assert.Equal(DeployStatus.Succeeded, db.Deployments.Single(d => d.Id == id).Status);
        var container = _docker.Containers.Single(c => c.Name == "gb-web");
        Assert.Contains("TZ=Europe/Berlin", container.Env);
        Assert.Contains("OWN=the app's own", container.Env);
        Assert.Contains("MAIL_PASSWORD=" + secret, container.Env);
        Assert.DoesNotContain(container.Env, e => e.StartsWith("PREVIEWS_GET=", StringComparison.Ordinal) || e.StartsWith("NOT_PICKED=", StringComparison.Ordinal));
        // A secret one goes through the CLI's environment, never its command line, and never into the log.
        Assert.DoesNotContain(_docker.Runs.SelectMany(r => r), a => a.Contains(secret, StringComparison.Ordinal));
        var log = File.ReadAllText(DeployPaths.LogFile(_options, id));
        Assert.Contains("Using 2 shared variables from Settings › Shared variables: TZ, MAIL_PASSWORD", log);
        Assert.Contains("The app's own value wins over the shared one: OWN.", log);
        Assert.DoesNotContain(secret, log, StringComparison.Ordinal);

        // What it set is kept (encrypted), so nothing is pending; a change afterwards is, and says what changed.
        AppDefinition app;
        await using (var db = _db.CreateDbContext())
            app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).SingleAsync(a => a.Id == _appId);
        Assert.False(app.ConfigChangePending);
        Assert.DoesNotContain(secret, app.SharedApplied!, StringComparison.Ordinal);
        Assert.Equal(new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["MAIL_PASSWORD"] = secret }, store.Applied(app));
        var shared = new SharedVariableService(_db, _protector, store, NullLogger<SharedVariableService>.Instance);
        var tz = (await shared.ListAsync()).Single(v => v.Key == "TZ");
        await shared.SaveAsync(new SharedEdit(tz.Id, "TZ", "Europe/Paris", false, false, EnvScope.All, true));
        await using (var db = _db.CreateDbContext())
        {
            app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).SingleAsync(a => a.Id == _appId);
            Assert.True(app.ConfigChangePending);
        }
        var state = Assert.Single(await shared.StatesAsync());
        Assert.Equal(("TZ changed", "a deploy without a build"), (state.Diff.Text, state.How));
    }
}
