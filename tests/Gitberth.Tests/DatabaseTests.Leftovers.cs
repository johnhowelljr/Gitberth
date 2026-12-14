using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's databases when something fails on the way: a repo's variables or an app's own that can't be read, a leftover
/// Redis, a server that's gone or a drop it refuses, a deploy that can't start, Docker throwing, and a preview's databases
/// that can't be made, copied or taken back. Nothing is left that no one keeps, and each says why.
/// </summary>
public sealed partial class DatabaseServiceTests
{
    // The service as the rig builds it, with the parts a test gives (the docker CLI's answers in front of the host's).
    private DatabaseService With(Func<IReadOnlyList<string>, ProcessResult?>? before = null, Lazy<AppActions>? actions = null,
        Lazy<AppSettingsService>? settings = null, RepoVariables? repoVariables = null)
    {
        var docker = new DockerCli(_options)
        {
            Runner = (args, options, ct) => before?.Invoke(args) is { } answer ? Task.FromResult(answer) : _host.RunAsync(args, options, ct),
        };
        var servers = new DatabaseServers(TestEngines.Home(cli: docker), new SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance, audit: _audit);
        return new DatabaseService(_db, TestEngines.Home(cli: docker), _protector, servers, _options, NullLogger<DatabaseService>.Instance,
            actions: actions, settings: settings, repoVariables: repoVariables, audit: _audit);
    }

    private async Task SqlAsync(string sql)
    {
        await using var db = _db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<int> RowOfAsync(ManagedDatabase row)
    {
        await using var db = _db.CreateDbContext();
        db.ManagedDatabases.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static PostgresHost.ServerContainer RedisContainer(string name, Dictionary<string, string> labels) =>
        new(name, DatabaseService.RedisImage, true, "gitberth", "default", "x", labels);

    [Fact]
    public async Task What_a_variable_replaces_is_nothing_known_when_the_repos_variables_or_the_apps_own_cant_be_read()
    {
        var service = With(repoVariables: new RepoVariables(new GitHubApi(new FakeHttp()), new SettingsService(_db, _protector)));
        // The repo's variables can't be read at all (the settings they're kept in are gone): nothing is known to be replaced.
        await SqlAsync("ALTER TABLE Settings RENAME TO SettingsGone");
        Assert.False((await service.ReplacesAsync(_shopId, "DATABASE_URL")).Any);
        await SqlAsync("ALTER TABLE SettingsGone RENAME TO Settings");

        // The app's own variables can't be read as the database is added: it's kept all the same, replacing nothing known.
        await SqlAsync("ALTER TABLE EnvVars RENAME TO EnvVarsGone");
        var done = await service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        await SqlAsync("ALTER TABLE EnvVarsGone RENAME TO EnvVars");
        Assert.True(done.Ok, done.Message);
        Assert.Equal("Added the database shop on postgres. Its first deploy gets it.", done.Message);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "app.database.added");
        Assert.DoesNotContain(entry.Changes!, c => c.Field == "Replaces");
        Assert.Single(await RowsAsync());
    }

    [Fact]
    public async Task A_leftover_redis_of_the_apps_is_taken_away_and_any_other_container_by_its_name_is_never_touched()
    {
        // A Redis Gitberth made for shop that no row keeps any more (its row went while Docker was away, say).
        _host.Containers.Add(RedisContainer("gb-shop_redis",
            new() { ["gitberth.managed"] = "true", ["gitberth.app"] = "shop", [DatabaseNames.MemberLabel] = "redis" }));
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        Assert.True(done.Ok, done.Message);
        Assert.Contains(_host.Commands, c => c is ["rm", "-f", "gb-shop_redis"]);

        // Someone's own container by the name another app's Redis would take: never removed, and the add says why.
        var blog = await AddAppAsync(new AppDefinition { Name = "Blog", Slug = "blog", Owner = "acme", Repo = "blog" });
        _host.Containers.Add(RedisContainer("gb-blog_redis", []));
        var refused = await _service.AddAsync("gb-blog", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        Assert.Equal((false, "There's a container called gb-blog_redis already."), (refused.Ok, refused.Message));
        Assert.DoesNotContain(_host.Commands, c => c is ["rm", "-f", "gb-blog_redis"]);
        Assert.DoesNotContain(await RowsAsync(), r => r.AppId == blog);
        // An app that isn't there, with no catalog to adopt a container by that name.
        Assert.Equal("There's no app called gb-nothing.", (await _service.AddAsync("gb-nothing", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"))).Message);
    }

    [Fact]
    public async Task A_database_whose_server_is_gone_stays_the_apps_and_any_other_app_keeps_its_variable_when_its_settings_cant_change()
    {
        var added = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        var row = Assert.Single(await RowsAsync());
        // Its server went: the data can't be dropped, so the database stays the app's.
        _host.Containers.RemoveAll(c => c.Name == "postgres");
        var gone = await _service.RemoveAsync(_shopId, row.Id, deleteData: true);
        Assert.Equal((false, "There's no Postgres server called postgres, so shop can't be dropped."), (gone.Ok, gone.Message));
        Assert.Single(await RowsAsync());
        Assert.Contains(_audit.Entries, e => e.Action == "app.database.removed" && e.Outcome == Audit.AuditOutcome.Failed
            && e.Summary == "Couldn't delete the Postgres database shop of Shop: There's no Postgres server called postgres, so shop can't be dropped.");
        // Stopped: Gitberth can't use it now.
        _host.Containers.Add(PostgresHost.Server("postgres", running: false));
        Assert.Equal("Gitberth can't use postgres now: It isn't running.", (await _service.RemoveAsync(_shopId, row.Id, deleteData: true)).Message);

        // Any other app (made from an image) takes a change of its databases through its settings: none can be changed here.
        var cache = await AddAppAsync(new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, Container = "cache" });
        var refused = await _service.AddAsync("cache", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        Assert.Equal((false, "Gitberth can't change cache's environment from here."), (refused.Ok, refused.Message));
        var kept = await RowOfAsync(new ManagedDatabase
        {
            AppId = cache, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "cache", Role = "cache", Variable = "DATABASE_URL", Created = false,
            ProtectedPassword = _protector.Protect("pw"),
        });
        var removed = await _service.RemoveAsync(cache, kept, deleteData: false);
        Assert.True(removed.Ok, removed.Message);
        Assert.Equal("Removed the Postgres database cache: its data stays on postgres, but DATABASE_URL is still in cache's container: "
            + "Gitberth can't change cache's environment from here.", removed.Message);
        Assert.True(added.Ok);
    }

    [Fact]
    public async Task Settings_that_cant_be_read_leave_the_variable_and_say_why()
    {
        var service = With(settings: new Lazy<AppSettingsService>(() => throw new InvalidOperationException("The settings can't be read now.")));
        var cache = await AddAppAsync(new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, Container = "cache" });
        var row = await RowOfAsync(new ManagedDatabase
        {
            AppId = cache, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "cache", Role = "cache", Variable = "DATABASE_URL", Created = false,
            ProtectedPassword = _protector.Protect("pw"),
        });

        var removed = await service.RemoveAsync(cache, row, deleteData: false);

        Assert.True(removed.Ok, removed.Message);
        Assert.EndsWith("but DATABASE_URL is still in cache's container: The settings can't be read now.", removed.Message);
    }

    [Fact]
    public async Task A_deploy_that_cant_start_leaves_the_change_pending_and_letting_go_goes_on_past_docker_throwing()
    {
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, "gitberth/shop:abc1234"));
        var throwing = false;
        var service = With(args => throwing && args is ["rm", ..] ? throw new InvalidOperationException("Docker isn't answering.") : null,
            actions: new Lazy<AppActions>(() => throw new InvalidOperationException("No deploys here.")));

        // Its deploy can't start: the app takes it when it starts again, as for a stopped app.
        var done = await service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        Assert.Equal("Added a Redis, shop-redis. Shop takes it when it starts again.", done.Message);
        await using (var db = _db.CreateDbContext())
            Assert.True((await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _shopId)).ConfigChangePending);

        // Docker throws as the app goes: its Redis is let go of all the same, and the record says what couldn't be done.
        throwing = true;
        await service.DeleteWithAppAsync(_shopId, deleteData: true);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "app.database.removed");
        Assert.Equal((Audit.AuditOutcome.Failed, "Couldn't delete its Redis (shop-redis) of Shop: Docker isn't answering."), (entry.Outcome, entry.Summary));
    }

    [Fact]
    public async Task A_server_just_set_up_is_said_to_be_ready_once_it_takes_connections_over_tcp_or_once_the_wait_is_over()
    {
        // Its first start: Docker can't be asked once, then nothing listens on TCP yet (its own set-up server is on its
        // socket alone), then it takes connections.
        var answers = new Queue<Func<ProcessResult>>(
        [
            () => throw new InvalidOperationException("Docker isn't answering."),
            () => new ProcessResult(2, "", "127.0.0.1:5432 - no response"),
            () => new ProcessResult(0, "", ""),
        ]);
        var asked = new List<string>();
        var docker = new DockerCli(_options)
        {
            Runner = (args, options, ct) =>
            {
                if (args is not ["exec", "postgres", "pg_isready", ..]) return _host.RunAsync(args, options, ct);
                asked.Add(string.Join(' ', args));
                return Task.FromResult(answers.Dequeue()());
            },
        };
        var servers = new DatabaseServers(TestEngines.Home(cli: docker), new SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance)
        {
            ReadyPoll = TimeSpan.FromMilliseconds(1),
        };

        await servers.ReadyAsync("postgres");

        Assert.Equal(3, asked.Count);
        Assert.Equal("exec postgres pg_isready -h 127.0.0.1 -U postgres -q", asked[0]);

        // One that never takes connections is waited for a bounded while only.
        answers = new Queue<Func<ProcessResult>>(Enumerable.Repeat(() => new ProcessResult(2, "", "no response"), 5));
        asked.Clear();
        var impatient = new DatabaseServers(TestEngines.Home(cli: docker), new SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance)
        {
            ReadyWait = TimeSpan.Zero,
        };
        await impatient.ReadyAsync("postgres");
        Assert.Single(asked);
    }

    [Fact]
    public async Task A_server_that_cant_be_set_up_says_why_and_a_verifier_that_isnt_base64_is_none()
    {
        var servers = new DatabaseServers(TestEngines.Home(cli: new DockerCli(_options) { Runner = _host.RunAsync }), new SettingsService(_db, _protector), _options,
            NullLogger<DatabaseServers>.Instance, images: new Lazy<Images.ImageService>(() => throw new InvalidOperationException("Docker isn't answering.")),
            creator: new Lazy<Sources.AppCreator>(() => throw new InvalidOperationException("No creates here.")), audit: _audit);

        var creation = servers.Create();
        var result = await creation.Completion;

        Assert.Equal((false, "The Postgres server couldn't be set up: Docker isn't answering.", "Failed"), (result.Ok, result.Message, creation.Phase));
        Assert.Contains(_audit.Entries, e => e.Action == "settings.databases.server.created" && e.Outcome == Audit.AuditOutcome.Failed);
        Assert.Null(Scram.Parse("SCRAM-SHA-256$4096:not base64!$also:not base64!"));
    }

    // ---- Previews ----

    private async Task<int> PreviewAsync(int number) =>
        await AddAppAsync(new AppDefinition { Name = $"Shop · PR #{number}", Slug = $"shop-pr-{number}", ParentAppId = _shopId, Owner = "acme", Repo = "shop" });

    private Task<IReadOnlyList<ProvidedVariable>> DeployPreviewAsync(int previewId, Log? log = null, IReadOnlyDictionary<string, string>? production = null,
        DatabaseService? service = null) =>
        (service ?? _service).ForPreviewAsync(AppAsync(previewId).Result, AppAsync(_shopId).Result, production ?? new Dictionary<string, string>(),
            new HashSet<string>(), log ?? new Log());

    [Fact]
    public async Task A_previews_own_redis_is_started_and_kept_beside_its_postgres_and_one_whose_copy_didnt_finish_is_made_again_alone()
    {
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        var preview = await PreviewAsync(30);
        var log = new Log();

        var first = await DeployPreviewAsync(preview, log);

        Assert.Equal(["DATABASE_URL", "REDIS_URL"], first.Select(p => p.Key).Order());
        Assert.Contains("==> Starting the preview's own Redis, shop-pr-30-redis, for REDIS_URL", log.Lines);
        Assert.Contains(_audit.Entries, e => e.Action == "preview.database.created" && e.Summary == "Started the preview Shop · PR #30's own Redis, shop-pr-30-redis, for REDIS_URL.");
        // Its next deploy finds both.
        Assert.Equal(first.OrderBy(p => p.Key), (await DeployPreviewAsync(preview)).OrderBy(p => p.Key));

        // Gitberth stopped while its Postgres was copied: that one is made again, the Redis stays as it is.
        var rows = (await RowsAsync()).Where(r => r.AppId == preview).ToList();
        var postgres = rows.Single(r => r.Kind == DatabaseKind.Postgres);
        await using (var db = _db.CreateDbContext())
        {
            db.Settings.Add(new Setting { Key = DatabaseService.CopyingKey(postgres.Id), Value = "x" });
            await db.SaveChangesAsync();
        }
        var again = await DeployPreviewAsync(preview);
        Assert.Equal(first.Single(p => p.Key == "REDIS_URL"), again.Single(p => p.Key == "REDIS_URL"));
        Assert.NotEqual(first.Single(p => p.Key == "DATABASE_URL").Value, again.Single(p => p.Key == "DATABASE_URL").Value);

        // Once more, and this time it can't be dropped: the deploy stops rather than run on half a copy.
        postgres = (await RowsAsync()).Single(r => r.AppId == preview && r.Kind == DatabaseKind.Postgres);
        await using (var db = _db.CreateDbContext())
        {
            db.Settings.Add(new Setting { Key = DatabaseService.CopyingKey(postgres.Id), Value = "x" });
            await db.SaveChangesAsync();
        }
        _host.DropFails = true;
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => DeployPreviewAsync(preview));
        Assert.Equal($"The preview's database {postgres.Name}, whose copy of production's data didn't finish, couldn't be dropped to be made again.", stopped.Message);
    }

    [Fact]
    public async Task A_forks_preview_whose_copy_cant_be_dropped_isnt_deployed()
    {
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        await CopyOfProductionAsync();
        await ForkSecretsAsync(true);
        var fork = await ForkPreviewAsync(31);
        Assert.Single(await DeployPreviewAsync(fork));

        // The app takes forks' secrets away: the copy must go, and it can't.
        await ForkSecretsAsync(false);
        _host.DropFails = true;
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => DeployPreviewAsync(fork));
        Assert.Equal("The preview's database shop_pr_31 may hold production's data, and it couldn't be dropped to be made again empty, so the preview isn't deployed.",
            stopped.Message);
    }

    [Fact]
    public async Task A_preview_gets_no_database_from_a_url_while_docker_cant_list_its_servers()
    {
        var service = With(args => args is ["ps", ..] ? new ProcessResult(1, "", "Cannot connect to the Docker daemon") : null);
        var preview = await PreviewAsync(32);

        var provided = await DeployPreviewAsync(preview, production: new Dictionary<string, string> { ["DATABASE_URL"] = "postgres://kanban:pw@postgres/kanban" },
            service: service);

        Assert.Empty(provided);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_previews_database_that_cant_be_made_stops_its_deploy_and_says_why()
    {
        // Its parent's database is on a server that stopped.
        _host.Containers.Add(PostgresHost.Server("stopped", running: false));
        await RowOfAsync(new ManagedDatabase
        {
            AppId = _shopId, Kind = DatabaseKind.Postgres, Server = "stopped", Name = "shop", Role = "shop", Variable = "DATABASE_URL", Created = true,
            ProtectedPassword = _protector.Protect("pw"),
        });
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(async () => await DeployPreviewAsync(await PreviewAsync(33)));
        Assert.Equal("The preview's own database couldn't be made: Gitberth can't use stopped (It isn't running).", stopped.Message);

        // On a server Gitberth can use, someone makes its name first.
        await SqlAsync("DELETE FROM ManagedDatabases");
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        _host.MadeMeanwhile = "shop_pr_34";
        var taken = await Assert.ThrowsAsync<InvalidOperationException>(async () => await DeployPreviewAsync(await PreviewAsync(34)));
        Assert.Equal("The preview's own database couldn't be made: postgres refused the database shop_pr_34: role \"shop_pr_34\" already exists.", taken.Message);

        // Its own Redis can't start: a container someone else made has its name.
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        _host.MadeMeanwhile = null;
        _host.Containers.Add(RedisContainer("gb-shop-pr-35_redis", []));
        var redis = await Assert.ThrowsAsync<InvalidOperationException>(async () => await DeployPreviewAsync(await PreviewAsync(35)));
        Assert.Equal("The preview's own Redis couldn't be started: There's a container called gb-shop-pr-35_redis already.", redis.Message);
    }

    [Fact]
    public async Task A_copy_that_fails_and_cant_be_taken_back_stays_marked_and_one_past_some_errors_says_what_was_left_out()
    {
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        await CopyOfProductionAsync();

        // pg_restore went on past two statements: the rest is copied, and the log says what was left out.
        _host.CopyAnswer = new ProcessResult(1, "", "pg_restore: error: could not execute query: ERROR:  extension \"pg_stat_statements\" is not available\n"
            + "pg_restore: warning: errors ignored on restore: 2");
        var log = new Log();
        Assert.Single(await DeployPreviewAsync(await PreviewAsync(36), log));
        Assert.Contains("warning: pg_restore: error: could not execute query: ERROR:  extension \"pg_stat_statements\" is not available", log.Lines);
        Assert.Contains("Copied production's data into shop_pr_36, with the errors above left out.", log.Lines);
        Assert.Contains(_audit.Entries, e => e.Action == "preview.database.created" && e.Changes!.Any(c => c.To == "copied from production, some objects left out"));

        // A copy that fails, then a drop that fails: the database stays kept and marked, for the next deploy to try again.
        _host.CopyAnswer = null;
        _host.CopyFails = true;
        _host.DropFails = true;
        var preview = await PreviewAsync(37);
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => DeployPreviewAsync(preview));
        Assert.StartsWith("Production's data couldn't be copied into the preview's database:", failed.Message);
        var kept = Assert.Single(await RowsAsync(), r => r.AppId == preview);
        Assert.Contains(DatabaseService.CopyingKey(kept.Id), await MarksAsync());
    }
}
