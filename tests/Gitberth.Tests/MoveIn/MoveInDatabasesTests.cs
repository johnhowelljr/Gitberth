using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Git;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;
using Gitberth.Security;
using Gitberth.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Each database of a move (the owner's words, 2026-12-17: "the user should select whether they want databases copied, if they
/// do then they need to be prompted as to where to copy them to, and then properly setup the connection strings so it just
/// works when it comes up"): nothing is picked until the owner picks, the move waits for it; a new Postgres server is set up
/// once, before the databases that go on it; every variable that held the old database's address or a part of it gets the new
/// one's in every scope it had, a URL's query fixed for a server here; Gitberth's own variable of the database is the one
/// value of its name; the variables come over beside what the app has, the values moved in winning; a database left where it
/// is changes nothing; and the driver stand-in's hook, a no-op until it's wired.
/// </summary>
public sealed class MoveInDatabasesTests
{
    private const string Token = "test-token-not-real";
    private const string NeonPooled = "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech/neondb?sslmode=require&channel_binding=require";
    private const string NeonDirect = "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456.us-east-2.aws.neon.tech/neondb?sslmode=require&channel_binding=require";
    private const string NeonBranch = "postgresql://preview_owner:branch-not-real@ep-branch-999999.us-east-2.aws.neon.tech/neondb?sslmode=require";
    private const string Fresh = "postgres://shop:new-pass-not-real@postgres:5432/shop";

    private static MoveVariable V(string key, string? value, EnvScope scope = EnvScope.All) => new() { Key = key, Value = value, Scope = scope, Secret = true };

    /// <summary>
    /// inkwell as Vercel's Neon integration leaves it: every URL and part of its Neon database, production's and previews' (the
    /// same value for POSTGRES_URL; a Neon branch of the previews' own for DATABASE_URL), and a value of its own. Copied, to
    /// the server postgres.
    /// </summary>
    internal static MoveProject InkwellWithEverything()
    {
        string[] urls = ["DATABASE_URL_UNPOOLED", "POSTGRES_PRISMA_URL", "POSTGRES_URL_NON_POOLING", "POSTGRES_URL_NO_SSL"];
        var variables = new List<MoveVariable>
        {
            V("DATABASE_URL", NeonPooled, EnvScope.Production),
            V("DATABASE_URL", NeonBranch, EnvScope.Preview),
            V("POSTGRES_URL", NeonPooled, EnvScope.Production),
            V("POSTGRES_URL", NeonPooled, EnvScope.Preview),
            V("DATABASE_URL_UNPOOLED", NeonDirect),
            V("POSTGRES_PRISMA_URL", "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech/neondb?connect_timeout=15&sslmode=require&pgbouncer=true&options=endpoint%3Dep-quiet-lab-123456"),
            V("POSTGRES_URL_NON_POOLING", NeonDirect),
            V("POSTGRES_URL_NO_SSL", "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech/neondb"),
            V("PGHOST", "ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech"), V("PGHOST_UNPOOLED", "ep-quiet-lab-123456.us-east-2.aws.neon.tech"),
            V("PGUSER", "neondb_owner"), V("PGPASSWORD", "npg-not-real"), V("PGDATABASE", "neondb"), V("PGPORT", "5432"),
            V("POSTGRES_HOST", "ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech"), V("POSTGRES_USER", "neondb_owner"), V("POSTGRES_PASSWORD", "npg-not-real"),
            V("POSTGRES_DATABASE", "neondb"),
            new MoveVariable { Key = "SITE_NAME", Value = "Inkwell" },
        };
        var uses = variables.Where(v => MoveVariables.PostgresPart(v.Key) is not null).Select(v => new DatastoreUse("svc-inkwell", v.Key, MoveVariables.PostgresPart(v.Key)!.Value))
            .Distinct().ToList();
        Assert.Equal(16, uses.Count);
        Assert.All(urls, u => Assert.Contains(uses, x => x.Variable == u));
        return new MoveProject
        {
            Host = HostKind.Vercel, Id = "prj_9", Name = "inkwell",
            Services = [new MoveService { Key = "svc-inkwell", Name = "inkwell", Code = new MoveCode("https://github.com/acme/inkwell", "main"), Variables = variables }],
            Datastores = [new MoveDatastore { Key = "postgres", Kind = DatastoreKind.Postgres, Name = "neondb", Url = NeonDirect, Pick = DataChoice.Copy, Server = "postgres", UsedBy = uses }],
        };
    }

    private static (MoveInService Mover, MoveInServiceTests.FakeSteps Steps) Mover(MoveInServiceTests.FakeSteps? steps = null)
    {
        steps ??= new MoveInServiceTests.FakeSteps();
        return (new MoveInService([], steps, NullLogger<MoveInService>.Instance, new Audit.AuditLog()), steps);
    }

    // ---- Picked by the owner, never by the move ----

    [Fact]
    public void A_move_doesnt_start_until_every_database_its_apps_use_has_a_choice_picked_and_a_place()
    {
        var (mover, steps) = Mover();
        var project = MoveInServiceTests.Shop();
        var shop = project.Datastores[0];
        shop.Pick = null;
        shop.Server = null;
        // A MySQL picked to stay where it is needs no place; one no ticked app uses has nothing to pick either.
        project.Datastores.Add(new MoveDatastore { Key = "mysql", Kind = DatastoreKind.MySql, Name = "legacy", Suggested = DataChoice.Keep, Pick = DataChoice.Keep, UsedBy = [new("svc-web", "MYSQL_URL")] });
        project.Datastores.Add(new MoveDatastore { Key = "kv", Kind = DatastoreKind.Redis, Name = "cache", UsedBy = [new("svc-gone", "REDIS_URL")] });
        Assert.Equal(DataChoice.Keep, MoveInService.ChoiceOf(project.Datastores[1]));

        // None picked: nothing starts, and the line says what's left.
        Assert.Equal(["Pick what happens to shop-db."], MoveInService.StillToPick([project]));
        var refused = Assert.Throws<ArgumentException>(() => mover.Start(new HostAccess(HostKind.Vercel, Token), [project]));
        Assert.Equal("Pick what happens to shop-db.", refused.Message);
        Assert.Null(mover.Newest);
        Assert.Empty(steps.Calls);

        // Copy it here: where it goes is still to pick.
        shop.Pick = DataChoice.Copy;
        Assert.Equal(["Pick where shop-db goes."], MoveInService.StillToPick([project]));
        shop.Server = MoveDatastore.NewServer;
        Assert.Empty(MoveInService.StillToPick([project]));
        // Leave it where it is, or a Redis started empty: nowhere to pick (a Redis is the app's own). Its app unticked: nothing at all.
        shop.Pick = DataChoice.Keep;
        shop.Server = null;
        Assert.Empty(MoveInService.StillToPick([project]));
        project.Datastores[2].UsedBy[0] = new DatastoreUse("svc-jobs", "REDIS_URL");
        Assert.Equal(["Pick what happens to cache."], MoveInService.StillToPick([project]));
        project.Datastores[2].Pick = DataChoice.Empty;
        Assert.Empty(MoveInService.StillToPick([project]));
        shop.Pick = null;
        project.Services[0].Include = false;
        project.Services[1].Include = false;
        Assert.Empty(MoveInService.Unpicked([project]));
    }

    [Fact]
    public async Task A_new_postgres_server_is_set_up_once_before_the_databases_that_go_on_it()
    {
        static MoveProject Two()
        {
            var project = MoveInServiceTests.Shop();
            project.Datastores[0].Server = MoveDatastore.NewServer;
            project.Datastores.Add(new MoveDatastore
            {
                Key = "reports", Kind = DatastoreKind.Postgres, Name = "reports", Url = "postgres://r:reports-not-real@db.oldhost.example/reports", Pick = DataChoice.Empty,
                Server = MoveDatastore.NewServer, UsedBy = [new("svc-jobs", "REPORTS_URL")],
            });
            return project;
        }
        var (mover, steps) = Mover();
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Two()]);
        await job.Completion;

        // One server for the move, set up when the first database needed it; both go on it.
        Assert.Equal(1, steps.Calls.Count(c => c == "new server"));
        Assert.True(steps.Calls.IndexOf("new server") < steps.Calls.IndexOf("database gb-shop Postgres DATABASE_URL on postgres-2"));
        Assert.Contains("database gb-jobs Postgres REPORTS_URL on postgres-2", steps.Calls);
        var setUp = job.Steps.Single(s => s.Text == "Set up a new Postgres server");
        Assert.Equal((MoveStepState.Done, "postgres-2 is set up, and takes connections."), (setUp.State, setUp.Detail));
        Assert.True(job.Steps.ToList().IndexOf(setUp) < job.Steps.ToList().FindIndex(s => s.Text == "Database shop-db (Postgres)"));
        Assert.All(job.Steps, s => Assert.Equal(MoveStepState.Done, s.State));

        // One that couldn't be set up: said, its databases not made, their apps' first deploys held back, and what to do.
        (mover, steps) = Mover(new MoveInServiceTests.FakeSteps { NewServerRefused = "Docker couldn't pull postgres:18: no space left on device." });
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Two()]);
        await job.Completion;
        Assert.Equal((MoveStepState.Failed, "Gitberth couldn't set up a Postgres server: Docker couldn't pull postgres:18: no space left on device."),
            (job.Steps.Single(s => s.Text == "Set up a new Postgres server").State, job.Steps.Single(s => s.Text == "Set up a new Postgres server").Detail));
        var made = job.Steps.Single(s => s.Text == "Database shop-db (Postgres)");
        Assert.Equal((MoveStepState.Failed, "The new Postgres server it goes on wasn't set up: Docker couldn't pull postgres:18: no space left on device."), (made.State, made.Detail));
        Assert.Equal(1, steps.Calls.Count(c => c == "new server"));
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("database", StringComparison.Ordinal) || c.StartsWith("import", StringComparison.Ordinal) || c.StartsWith("deploy", StringComparison.Ordinal));
        Assert.Contains(job.Todo, t => t.Contains("Create one in Settings › Databases, then give each app its database", StringComparison.Ordinal));

        // A server picked: no new one.
        (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Vercel, Token), [MoveInServiceTests.Shop()]).Completion;
        Assert.DoesNotContain("new server", steps.Calls);
    }

    // ---- Every connection string just works ----

    [Fact]
    public async Task Every_variable_that_held_the_old_databases_address_gets_the_new_ones_in_every_scope_it_had_with_its_query_fixed()
    {
        var (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Vercel, Token), [InkwellWithEverything()]).Completion;

        // Gitberth's own variable of it: production's DATABASE_URL, with what its old value asked of the connection that a
        // server here takes (sslmode=require and channel_binding go: no TLS here), on the server picked.
        var asked = Assert.Single(steps.Databases);
        Assert.Equal((DatabaseKind.Postgres, "DATABASE_URL", "postgres", "sslmode=disable"), (asked.Kind, asked.Variable, asked.Server, asked.Options));
        var url = Fresh + "?sslmode=disable";

        // Every other URL and part, each in every scope it had: no pooler here, so pooled and direct are the same database.
        // Each "name scope value", then whether it's secret and reaches the build (every Vercel variable does).
        var set = steps.Set[1].Select(v => $"{v.Key} {v.Scope} {v.Value}{(v.Secret == true ? " secret" : "")}{(v.BuildTime ? " build" : "")}").ToList();
        Assert.Equal(
        [
            $"POSTGRES_URL Production {url} secret build",
            $"POSTGRES_URL Preview {url} secret build",
            $"DATABASE_URL_UNPOOLED All {url} secret build",
            // Prisma's pgbouncer and connect_timeout stay; Neon's endpoint in options goes.
            $"POSTGRES_PRISMA_URL All {Fresh}?connect_timeout=15&pgbouncer=true&sslmode=disable secret build",
            $"POSTGRES_URL_NON_POOLING All {url} secret build",
            $"POSTGRES_URL_NO_SSL All {url} secret build",
            "PGHOST All postgres build",
            "PGHOST_UNPOOLED All postgres build",
            "PGUSER All shop build",
            "PGPASSWORD All new-pass-not-real secret build",
            "PGDATABASE All shop build",
            "PGPORT All 5432 build",
            "POSTGRES_HOST All postgres build",
            "POSTGRES_USER All shop build",
            "POSTGRES_PASSWORD All new-pass-not-real secret build",
            "POSTGRES_DATABASE All shop build",
        ], set);

        // One value of each name: DATABASE_URL isn't set on the app (Gitberth sets it from the database at every deploy), and
        // none of the old values came over. The previews' own Neon branch isn't the database's: it comes over as it was.
        var made = Assert.Single(steps.Requests).Variables;
        Assert.DoesNotContain(steps.Set[1], v => v.Key == "DATABASE_URL");
        Assert.Equal([("DATABASE_URL", EnvScope.Preview, NeonBranch), ("SITE_NAME", EnvScope.All, "Inkwell")], made.Select(v => (v.Key, v.Scope, v.Value)));
        Assert.DoesNotContain(made.Concat(steps.Set[1]), v => v.Value.Contains("neon.tech", StringComparison.Ordinal) && v.Scope != EnvScope.Preview);
        Assert.Equal(NeonDirect, steps.ImportedFrom);
    }

    [Fact]
    public async Task Another_app_of_the_project_gets_its_own_copy_with_its_own_query_and_a_redis_its_redis_url()
    {
        var project = MoveInServiceTests.Shop();
        project.Services[1].Variables.Add(new MoveVariable { Key = "DATABASE_URL", Value = "postgres://shop_user:old-pass-not-real@db.oldhost.example:5432/shop?sslmode=verify-full&application_name=jobs&hostaddr=203.0.113.9", PointsAt = "pg" });
        project.Services[1].Variables.Add(new MoveVariable { Key = "REDIS_URL", Value = "rediss://default:old-redis-not-real@cache.oldhost.example:6380?family=6", PointsAt = "kv" });
        project.Datastores.Add(new MoveDatastore { Key = "kv", Kind = DatastoreKind.Redis, Name = "cache", Pick = DataChoice.Empty, UsedBy = [new("svc-jobs", "REDIS_URL")] });
        var (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Heroku, Token), [project]).Completion;

        // jobs' own DATABASE_URL: the new address, its application_name kept, its TLS and old address left behind.
        Assert.Equal("postgres://shop:new-pass-not-real@postgres:5432/shop?application_name=jobs&sslmode=disable", steps.Set[2].Single(v => v.Key == "DATABASE_URL").Value);
        // The Redis: Gitberth's own REDIS_URL, made with no options (redis://, nothing of the old query).
        var redis = steps.Databases.Single(d => d.Kind == DatabaseKind.Redis);
        Assert.Equal(("REDIS_URL", (string?)null, (string?)null), (redis.Variable, redis.Server, redis.Options));
        Assert.Contains("database gb-jobs Redis REDIS_URL", steps.Calls);
    }

    [Theory]
    [InlineData(NeonPooled, "sslmode=disable")]
    [InlineData("postgresql://u:p@ep-x-pooler.eu-central-1.aws.neon.tech/db?sslmode=verify-full&sslrootcert=system&options=endpoint%3Dep-x%20-c%20search_path%3Dshop", "options=-c%20search_path%3Dshop&sslmode=disable")]
    [InlineData("postgres://postgres.ref:p@aws-0-us-east-1.pooler.supabase.com:6543/postgres?pgbouncer=true&connection_limit=1&supa=base-pooler.x", "pgbouncer=true&connection_limit=1&sslmode=disable")]
    [InlineData("postgres://u:p@db.example/shop?schema=shop&connect_timeout=10&application_name=web&ssl=true&sslaccept=strict", "schema=shop&connect_timeout=10&application_name=web&sslmode=disable")]
    [InlineData("postgres://u:p@db.example/shop?user=other&password=leaked-not-real&host=10.0.0.9&hostaddr=10.0.0.9&port=6543&dbname=x&target_session_attrs=read-write", "sslmode=disable")]
    [InlineData("postgres://u:p@db.example/shop?gssencmode=require&krbsrvname=pg&require_auth=password&service=prod&passfile=/x#frag", "sslmode=disable")]
    [InlineData("not a url", "sslmode=disable")]
    [InlineData(null, "sslmode=disable")]
    public void A_moved_urls_query_keeps_what_a_postgres_here_takes_and_drops_tls_addresses_and_hosts_own_parameters(string? old, string query)
    {
        Assert.Equal(query, MovedUrls.PostgresQuery(old));
        Assert.Equal($"{Fresh}?{query}", MovedUrls.Postgres(Fresh + "?sslmode=disable&schema=other", old));
        Assert.DoesNotContain("leaked", MovedUrls.PostgresQuery(old), StringComparison.Ordinal);
        Assert.Equal("redis://:pw@shop-redis:6379", MovedUrls.Redis("redis://:pw@shop-redis:6379?family=6"));
        // A part is the new address's, never the query's.
        Assert.Equal("postgres", MoveInService.MovedValue(Fresh + "?sslmode=disable", old, DatastorePart.Host, DatastoreKind.Postgres));
        Assert.Equal("shop", MoveInService.MovedValue(Fresh + "?sslmode=disable", old, DatastorePart.Database, DatastoreKind.Postgres));
    }

    [Fact]
    public async Task Libpqs_own_tls_settings_are_turned_off_on_an_app_whose_every_postgres_moves_here()
    {
        // Heroku's way for node-postgres: PGSSLMODE=no-verify. Copied here, it would still ask for TLS.
        var project = MoveInServiceTests.Shop();
        project.Services[1].Variables.AddRange([new MoveVariable { Key = "PGSSLMODE", Value = "no-verify" }, new MoveVariable { Key = "PGCHANNELBINDING", Value = "require" }]);
        var (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Heroku, Token), [project]).Completion;
        Assert.Equal([("PGSSLMODE", "disable"), ("PGCHANNELBINDING", "disable")], steps.Set[2].Where(v => v.Key.StartsWith("PGS", StringComparison.Ordinal) || v.Key == "PGCHANNELBINDING").Select(v => (v.Key, v.Value)));

        // One that keeps another Postgres where it is may need TLS for it: they stay as they were.
        project = MoveInServiceTests.Shop();
        project.Services[1].Variables.Add(new MoveVariable { Key = "PGSSLMODE", Value = "require" });
        project.Datastores.Add(new MoveDatastore { Key = "old", Kind = DatastoreKind.Postgres, Name = "reports", Pick = DataChoice.Keep, UsedBy = [new("svc-jobs", "REPORTS_URL")] });
        (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Heroku, Token), [project]).Completion;
        Assert.DoesNotContain(steps.Set[2], v => v.Key == "PGSSLMODE");
        Assert.Contains(steps.Requests[1].Variables, v => v is { Key: "PGSSLMODE", Value: "require" });
    }

    [Fact]
    public async Task A_shared_variable_that_held_a_moved_databases_address_isnt_shared_each_app_gets_the_new_one()
    {
        // Railway: a shared DATABASE_URL referencing Postgres, which both services take.
        var project = MoveInServiceTests.Shop();
        project.Shared.Add(new MoveVariable { Key = "SHARED_DB", Value = "postgres://shop_user:old-pass-not-real@db.oldhost.example:5432/shop?connect_timeout=5", PointsAt = "pg", UsedBy = ["svc-web", "svc-jobs"] });
        var (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Railway, Token), [project]).Completion;

        Assert.Equal(["TZ"], steps.SharedEdits.Select(e => e.Key));
        const string moved = "postgres://shop:new-pass-not-real@postgres:5432/shop?connect_timeout=5&sslmode=disable";
        Assert.Equal(moved, steps.Set[1].Single(v => v.Key == "SHARED_DB").Value);
        Assert.Equal(moved, steps.Set[2].Single(v => v.Key == "SHARED_DB").Value);
    }

    [Fact]
    public async Task Left_where_it_is_every_variable_comes_over_as_it_was_in_its_scopes()
    {
        var project = InkwellWithEverything();
        project.Datastores[0].Pick = DataChoice.Keep;
        var (mover, steps) = Mover();
        await mover.Start(new HostAccess(HostKind.Vercel, Token), [project]).Completion;

        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("database", StringComparison.Ordinal) || c.StartsWith("set", StringComparison.Ordinal));
        var made = steps.Requests.Single().Variables;
        Assert.Equal(project.Services[0].Variables.Select(v => (v.Key, v.Scope, v.Value)), made.Select(v => (v.Key, v.Scope, (string?)v.Value)));
    }

    // ---- The variables, set with the ones the app has ----

    [Fact]
    public void Values_moved_in_win_over_the_apps_own_of_the_same_name_and_scope_and_nothing_else_it_had_goes()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var app = new AppDefinition
        {
            Name = "inkwell", Slug = "inkwell",
            EnvVars =
            [
                new EnvVar { Key = "SECRET_KEY_BASE", ProtectedValue = protector.Protect("suggested-not-real") },
                new EnvVar { Key = "POSTGRES_URL", Scope = EnvScope.All, ProtectedValue = protector.Protect("postgres://suggested@localhost/dev") },
                new EnvVar { Key = "POSTGRES_URL", Scope = EnvScope.Production, ProtectedValue = protector.Protect("postgres://old@neon/db") },
            ],
        };
        MoveInService.SetOwn(app, [new GitAppVariable("POSTGRES_URL", Fresh, Scope: EnvScope.Production), new GitAppVariable("PGHOST", "postgres")], protector);

        Assert.Equal(
        [
            ("SECRET_KEY_BASE", EnvScope.All, "suggested-not-real"), ("POSTGRES_URL", EnvScope.All, "postgres://suggested@localhost/dev"),
            ("POSTGRES_URL", EnvScope.Production, Fresh), ("PGHOST", EnvScope.All, "postgres"),
        ], app.EnvVars.Select(v => (v.Key, v.Scope, protector.Unprotect(v.ProtectedValue))));
        // A production deploy takes the value moved in: its own scope's wins over the one for every deploy.
        Assert.Equal(Fresh, protector.Unprotect(EnvScopes.ForDeploy(app.EnvVars, preview: false).Single(v => v.Key == "POSTGRES_URL").ProtectedValue));
        Assert.True(app.EnvVars.Single(v => v.Key == "POSTGRES_URL" && v.Scope == EnvScope.Production).IsSecret);
    }

    [Fact]
    public void The_review_counts_each_apps_variables_and_says_once_which_value_of_a_name_wins()
    {
        var project = MoveInServiceTests.Shop();
        project.Services[0].Variables.RemoveAll(v => v.Unreadable && v.Value is null);
        project.Shared.Add(new MoveVariable { Key = "API_KEY", Value = "shared-not-real" });
        var repos = new List<RepoAccess> { new("https://github.com/acme/shop", "acme/shop", GitHost.GitHub) { Variables = ["DATABASE_URL", "NEXT_PUBLIC_SITE", "ONLY_THERE"] } };

        // shop: API_KEY, NEXT_PUBLIC_SITE, SESSION_SECRET, DATABASE_URL (Gitberth's own, from shop-db), and the shared TZ.
        Assert.Equal("shop gets 5 variables, 1 of them shared, in the scopes they had, beside Gitberth's own (PORT and the rest).", ComesUp.CountLine(project, project.Services[0]));
        Assert.Equal("jobs gets 4 variables, 2 of them shared, in the scopes they had, beside Gitberth's own (PORT and the rest).", ComesUp.CountLine(project, project.Services[1]));
        Assert.Equal("API_KEY of shop is a shared variable too, and shop's own value wins; DATABASE_URL and NEXT_PUBLIC_SITE of shop are in the repo's GitHub variables too, " +
                     "and the values moved in win. Each app gets one value of each name, by Gitberth's rule: a database made here first, then the app's own values, then shared " +
                     "variables, then the repo's variables.", ComesUp.Overridden(project, repos));
        Assert.Contains(new UpPoint(false, ComesUp.Overridden(project, repos)!), ComesUp.Points(project, new Dictionary<string, AppCode>(), [], repos));
        // Nothing set twice: nothing said.
        project.Shared.RemoveAll(v => v.Key == "API_KEY");
        Assert.Null(ComesUp.Overridden(project, [new("https://github.com/acme/shop", "acme/shop", GitHost.GitHub) { Variables = ["ONLY_THERE"] }]));
    }

    [Fact]
    public void Under_a_database_made_here_the_review_says_what_its_variables_get_and_warns_when_the_server_picked_is_older()
    {
        var project = InkwellWithEverything();
        var neon = project.Datastores[0];
        Assert.StartsWith("Gitberth sets DATABASE_URL of inkwell from the new database at every deploy; POSTGRES_URL, DATABASE_URL_UNPOOLED, POSTGRES_PRISMA_URL,",
            ComesUp.VariablesLine(project, neon), StringComparison.Ordinal);
        Assert.EndsWith("of inkwell get its address too, in every scope they had. Each URL keeps its own options, without the old host's TLS: Gitberth's network has none.",
            ComesUp.VariablesLine(project, neon), StringComparison.Ordinal);
        // On each variable's row: what it gets (the previews' own Neon branch nothing: it isn't the database's).
        var inkwell = project.Services[0];
        string? Gets(string key, EnvScope scope = EnvScope.All) => ComesUp.FromNewDatabase(project, inkwell, inkwell.Variables.Single(v => v.Key == key && v.Scope == scope));
        Assert.Equal(("Gitberth sets it from the new database at every deploy.", (string?)null, "Gets the new database's address.", "Gets the new database's host.",
                "Gets the new database's port.", "Gets the new database's database name.", (string?)null),
            (Gets("DATABASE_URL", EnvScope.Production), Gets("DATABASE_URL", EnvScope.Preview), Gets("POSTGRES_URL", EnvScope.Preview), Gets("PGHOST_UNPOOLED"),
                Gets("PGPORT"), Gets("POSTGRES_DATABASE"), Gets("SITE_NAME")));
        Assert.Equal("Not shared: each app that used it gets the new database's address as its own.",
            ComesUp.FromNewDatabase(project, null, new MoveVariable { Key = "SHARED_DB", Value = "x", PointsAt = "postgres" }));
        neon.Pick = DataChoice.Keep;
        Assert.Null(ComesUp.VariablesLine(project, neon));
        Assert.Null(Gets("PGHOST"));

        // neondb is Postgres 17: a server of 15 may not read it; 17, 18 or a new one (18) do.
        IReadOnlyList<MoveServer> servers = [new("postgres", 150004, 3), new("pg17", 170002, 0), new("pg18", 180001, 1)];
        Assert.Equal(["postgres · Postgres 15.4, 3 databases", "pg17 · Postgres 17.2, 0 databases", "pg18 · Postgres 18.1, 1 database"], servers.Select(s => s.Label));
        // A server that holds it now (its address names the server, by any of its names): no place to move it to.
        Assert.All(servers, s => Assert.False(s.Holds(neon)));
        Assert.True(new MoveServer("old", 170004, 0, ["EP-QUIET-LAB-123456.us-east-2.aws.neon.tech"]).Holds(neon));
        Assert.True(new MoveServer("ep-quiet-lab-123456.us-east-2.aws.neon.tech", 170004, 0).Holds(neon));
        Assert.False(new MoveServer("old", 170004, 0, ["old"]).Holds(new MoveDatastore { Key = "x", Name = "x", Url = null }));
        neon.Pick = DataChoice.Copy;
        neon.Version = "17";
        Assert.Equal("neondb is Postgres 17; postgres is 15: the copy may fail. Pick another, or a new server.", ComesUp.VersionWarning(neon, servers));
        foreach (var fine in new[] { "pg17", "pg18", MoveDatastore.NewServer })
        {
            neon.Server = fine;
            Assert.Null(ComesUp.VersionWarning(neon, servers));
        }
        neon.Version = "19.1";
        Assert.Equal("neondb is Postgres 19; a new server is 18: the copy may fail.", ComesUp.VersionWarning(neon, servers));
        // Started empty, or a version nobody said: nothing to warn of.
        neon.Server = "postgres";
        neon.Pick = DataChoice.Empty;
        Assert.Null(ComesUp.VersionWarning(neon, servers));
        neon.Pick = DataChoice.Copy;
        neon.Version = null;
        Assert.Null(ComesUp.VersionWarning(neon, servers));
        Assert.Equal((1700, 906, 1600, (int?)null), (ComesUp.Major("17"), ComesUp.Major("9.6.24"), ComesUp.Major("16.4"), ComesUp.Major("latest")));
    }

    // ---- The driver stand-in: asked once the database is made here, a no-op until it's wired ----

    [Fact]
    public async Task An_app_with_a_neon_driver_gets_what_the_drivers_stand_in_answers_and_nothing_without_one()
    {
        var neon = new HostDriver("@neondatabase/serverless", "Neon's own driver");
        var project = InkwellWithEverything();
        project.Services[0].Driver = neon;
        var (mover, steps) = Mover();
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;

        // Asked after the copy, with the new connection string and the variables that hold it; it answered nothing.
        var ask = Assert.Single(steps.StandInAsks);
        Assert.Equal((1, "gb-inkwell", neon, Fresh + "?sslmode=disable"), (ask.AppId, ask.AppKey, ask.Driver, ask.ConnectionString));
        Assert.Contains("PGHOST", ask.Variables);
        Assert.DoesNotContain("not-real", ask.ToString(), StringComparison.Ordinal);
        // With each scope's old value of each, its part and whether its build gets it: which of the stand-in's names each gets.
        // (Previews' DATABASE_URL is a Neon branch of their own, not this database: the move leaves it, and so does the ask.)
        Assert.Equal([(EnvScope.Production, NeonPooled)], ask.Olds.Where(v => v.Key == "DATABASE_URL").Select(v => (v.Scope, v.Old)));
        Assert.Equal([(EnvScope.Production, NeonPooled), (EnvScope.Preview, NeonPooled)], ask.Olds.Where(v => v.Key == "POSTGRES_URL").Select(v => (v.Scope, v.Old)));
        Assert.Equal((DatastorePart.Host, "ep-quiet-lab-123456.us-east-2.aws.neon.tech", EnvScope.All),
            ask.Olds.Where(v => v.Key == "PGHOST_UNPOOLED").Select(v => (v.Part, v.Old, v.Scope)).Single());
        Assert.Equal(ask.Variables.Order(StringComparer.Ordinal), ask.Olds.Select(v => v.Key).Distinct().Order(StringComparer.Ordinal));
        Assert.All(ask.Olds, v => Assert.DoesNotContain("not-real", v.ToString(), StringComparison.Ordinal));
        Assert.Single(steps.Set);
        Assert.Empty(await new NoHostDriverStandIn().VariablesAsync(ask));

        // A stand-in that answers: what it sets goes on the app, and the step says so.
        (mover, steps) = Mover(new MoveInServiceTests.FakeSteps { StandIn = a => [new GitAppVariable("NEON_ENDPOINT", "http://neon-standin:4444")] });
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;
        Assert.Equal([("NEON_ENDPOINT", "http://neon-standin:4444")], steps.Set[1].Where(v => v.Key == "NEON_ENDPOINT").Select(v => (v.Key, v.Value)));
        Assert.EndsWith("inkwell reaches it with Neon's own driver through Gitberth's stand-in for Neon (NEON_ENDPOINT set).", job.Steps.Single(s => s.Text == "Database neondb (Postgres)").Detail);

        // Built with its repo's own Dockerfile: the step says that build doesn't get what the stand-in needs.
        project.Services[0].OwnDockerfile = true;
        (mover, steps) = Mover(new MoveInServiceTests.FakeSteps { StandIn = a => [new GitAppVariable("NEON_ENDPOINT", "http://neon-standin:4444")] });
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;
        Assert.EndsWith("(NEON_ENDPOINT set). " + ComesUp.OwnDockerfileLine("inkwell"), job.Steps.Single(s => s.Text == "Database neondb (Postgres)").Detail);
    }

    [Fact]
    public async Task A_stand_in_that_cant_be_set_up_is_left_for_the_owner_with_why_and_the_database_is_still_made()
    {
        var project = InkwellWithEverything();
        project.Services[0].Driver = new HostDriver("@neondatabase/serverless", "Neon's own driver");
        var (mover, steps) = Mover(new MoveInServiceTests.FakeSteps { StandIn = _ => throw new NeonStandInException("There's no Postgres server called postgres.") });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;

        // The database and its copy are done; what the stand-in couldn't do is the owner's to see, in plain words.
        Assert.Equal(MoveStepState.Done, job.Steps.Single(s => s.Text == "Database neondb (Postgres)").State);
        Assert.Single(steps.StandInAsks);
        Assert.Contains("inkwell: Gitberth's stand-in for Neon couldn't be set up for inkwell (There's no Postgres server called postgres), so it can't reach neondb here " +
                        "with Neon's own driver. Switch it to the pg driver, or point its variables back at Neon on its Environment tab.", job.Todo);
        Assert.DoesNotContain(job.Steps, s => s.Detail?.Contains("through Gitberth's stand-in", StringComparison.Ordinal) == true);
    }
}
