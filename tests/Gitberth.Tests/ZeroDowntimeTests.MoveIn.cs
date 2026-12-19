using System.Text.Json;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app Move in made, at its deploy: what the move set (its own values in their scopes, its database's other URLs), what
/// it had already, the repo's GitHub variables and the database Gitberth keeps for it meet, and it gets one value of each
/// name, by Gitberth's rule: the database's first, then the app's own (a scoped one over one for every deploy), then GitHub's.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    [Fact]
    public async Task A_moved_apps_variables_meet_githubs_and_its_databases_at_deploy_with_one_value_of_each_name()
    {
        const string password = "Pw3xampleMovedPasswordAbCdEfGhIj";
        await using (var db = _db.CreateDbContext())
        {
            // What it had (a value for every deploy), what the move set over it for production and beside it (its database's
            // other URL, with its own options), and the database Gitberth keeps for DATABASE_URL, made with the old URL's options.
            db.EnvVars.Add(new EnvVar { AppId = _appId, Key = "API_KEY", ProtectedValue = _protector.Protect("suggested-not-real") });
            db.EnvVars.Add(new EnvVar { AppId = _appId, Key = "API_KEY", Scope = EnvScope.Production, ProtectedValue = _protector.Protect("moved-not-real") });
            db.EnvVars.Add(new EnvVar { AppId = _appId, Key = "POSTGRES_PRISMA_URL", ProtectedValue = _protector.Protect($"postgres://web:{password}@postgres:5432/web?pgbouncer=true&sslmode=disable") });
            var row = new ManagedDatabase
            {
                AppId = _appId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "web", Role = "web", ProtectedPassword = _protector.Protect(password), Variable = "DATABASE_URL",
            };
            db.ManagedDatabases.Add(row);
            await db.SaveChangesAsync();
            db.Settings.Add(new Setting { Key = DatabaseService.OptionsKey(row.Id), Value = "connect_timeout=15&sslmode=disable" });
            await db.SaveChangesAsync();
        }
        // The repo's GitHub variables: the same names, and one of their own.
        await _settings.SetSecretAsync(RepoVariables.SavedKey("acme", "web"), JsonSerializer.Serialize(new[]
        {
            new RepoVariable("DATABASE_URL", "postgres://gh:ghpass@github-db:5432/gh"), new RepoVariable("API_KEY", "github-not-real"), new RepoVariable("ONLY_GITHUB", "yes"),
        }));
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: docker), _settings, _options, NullLogger<DatabaseServers>.Instance);
        var databases = new DatabaseService(_db, TestEngines.Home(cli: docker), _protector, servers, _options, NullLogger<DatabaseService>.Instance);
        var pipeline = new DeployPipeline(_db, Git(), TestEngines.Of(cli: docker), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options,
            new Factory(_cloudflare), new RepoVariables(new GitHubApi(new Factory(_cloudflare)), _settings), _domains, new WatchState(), new Lifetime(),
            NullLogger<DeployPipeline>.Instance, databases: databases)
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
        var env = _docker.Containers.Single(c => c.Name == "gb-web").Env;
        // One value of each name: the database's, with the options it was made with; the app's own production value; GitHub's
        // only where Gitberth has none.
        Assert.Equal([$"DATABASE_URL=postgres://web:{password}@postgres:5432/web?connect_timeout=15&sslmode=disable"], env.Where(e => e.StartsWith("DATABASE_URL=", StringComparison.Ordinal)));
        Assert.Equal(["API_KEY=moved-not-real"], env.Where(e => e.StartsWith("API_KEY=", StringComparison.Ordinal)));
        Assert.Contains($"POSTGRES_PRISMA_URL=postgres://web:{password}@postgres:5432/web?pgbouncer=true&sslmode=disable", env);
        Assert.Contains("ONLY_GITHUB=yes", env);
        Assert.DoesNotContain(env, e => e.Contains("ghpass", StringComparison.Ordinal) || e.Contains("github-not-real", StringComparison.Ordinal) || e.Contains("suggested-not-real", StringComparison.Ordinal));
        var log = File.ReadAllText(DeployPaths.LogFile(_options, id));
        Assert.Contains("Set in Gitberth for this app, so the GitHub value isn't used: DATABASE_URL, API_KEY", log);
    }
}
