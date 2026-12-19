using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.MoveIn;
using Gitberth.SharedVariables;
using Gitberth.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// The mover (MoveInService and its MoveJob) on stand-ins for the rest of Gitberth: a project's steps run in the plan's
/// order, a Cron service becomes a scheduled command of the app with its code, a database's address reaches every
/// variable that used it (its parts too), private names become apps' names here, a failed data copy leaves the app made
/// and says what to do, DNS is never touched, and the token, the connection strings and the values are gone once the
/// job ends.
/// </summary>
public sealed class MoveInServiceTests
{
    private const string Token = "test-token-not-real";
    private const string OldUrl = "postgres://shop_user:old-pass-not-real@db.oldhost.example:5432/shop";

    // shop (web) and jobs (worker) from one repo, a nightly Cron service on shop's code, a Postgres both use, a shared
    // variable, domains with a www redirect, a release command.
    internal static MoveProject Shop() => ShopOn(HostKind.Vercel);

    // The shop as another host would have it.
    internal static MoveProject ShopOn(HostKind host) => new()
    {
        Host = host, Id = "prj_1", Name = "shop",
        Services =
        [
            new MoveService
            {
                Key = "svc-web", Name = "shop", Role = ServiceRole.Web, Code = new MoveCode("https://github.com/acme/shop", "main", "web"),
                Build = new Apps.BuildSettings { BuildCommand = "npm run build" }, ReleaseCommand = "npm run migrate", HealthPath = "/health",
                Variables =
                [
                    new MoveVariable { Key = "API_KEY", Value = "prod-value-not-real", Scope = EnvScope.Production, Secret = true },
                    new MoveVariable { Key = "API_KEY", Value = "preview-value-not-real", Scope = EnvScope.Preview, Secret = true },
                    new MoveVariable { Key = "NEXT_PUBLIC_SITE", Value = "https://shop.example.com", BuildTime = true },
                    new MoveVariable { Key = "DATABASE_URL", Value = OldUrl, Secret = true, PointsAt = "pg" },
                    new MoveVariable { Key = "SESSION_SECRET", Unreadable = true, Secret = true, Value = "typed-value-not-real" },
                    new MoveVariable { Key = "MAIL_TOKEN", Unreadable = true, Secret = true },
                ],
                Domains =
                [
                    new MoveDomain { Hostname = "shop.example.com", Main = true },
                    new MoveDomain { Hostname = "www.shop.example.com", RedirectTo = "shop.example.com" },
                ],
            },
            new MoveService
            {
                Key = "svc-jobs", Name = "jobs", Role = ServiceRole.Worker, Code = new MoveCode("https://github.com/acme/shop.git", "main", "worker"),
                Variables =
                [
                    new MoveVariable { Key = "PGHOST", Value = "db.oldhost.example" },
                    new MoveVariable { Key = "PGPASSWORD", Value = "old-pass-not-real", Secret = true },
                ],
            },
            new MoveService
            {
                Key = "svc-nightly", Name = "nightly", Role = ServiceRole.Cron, Code = new MoveCode("https://github.com/acme/shop/", "main", "/web/"),
                Schedules = [new MoveSchedule("nightly", "0 3 * * *", "npm run cleanup")],
            },
        ],
        Datastores =
        [
            new MoveDatastore
            {
                Key = "pg", Kind = DatastoreKind.Postgres, Name = "shop-db", Url = OldUrl, Pick = DataChoice.Copy, Server = "postgres",
                UsedBy = [new("svc-web", "DATABASE_URL"), new("svc-jobs", "PGHOST", DatastorePart.Host), new("svc-jobs", "PGPASSWORD", DatastorePart.Password)],
            },
        ],
        Shared = [new MoveVariable { Key = "TZ", Value = "Europe/Paris" }],
    };

    /// <summary>A project as its host gives it to the review: nothing picked for any of its databases, nor where one goes.</summary>
    internal static MoveProject AsHostGivesIt(MoveProject p)
    {
        foreach (var d in p.Datastores) (d.Pick, d.Server) = (null, null);
        return p;
    }

    // A common first move: a Vercel project, inkwell, whose one app is in a private GitHub repo, on a Gitberth
    // with no GitHub token.
    internal static MoveProject Inkwell() => new()
    {
        Host = HostKind.Vercel, Id = "prj_9", Name = "inkwell",
        Services = [new MoveService { Key = "svc-inkwell", Name = "inkwell", Code = new MoveCode("https://github.com/lanternworks/inkwell", "main") }],
    };

    /// <summary>What GitClient says of inkwell's repo without a GitHub token (GitClient.Explain).</summary>
    internal const string NeedsToken = "lanternworks/inkwell needs a GitHub token. Add one in Settings (Contents: Read-only on this repo).";

    /// <summary>A token made up for the tests that reads every repo it's tried on.</summary>
    internal const string GoodToken = "tok-9f8e7d6c5b4a";

    /// <summary>
    /// git's refusal of a repo as GitClient throws it: what it says, the repo, how its host said no (a sign-in wanted, by
    /// default) and whether Gitberth signed in.
    /// </summary>
    internal static GitException Refusal(string url, string? message = null, RepoRefusal? refusal = RepoRefusal.SignInNeeded, bool hadToken = false)
    {
        RepoUrls.TryParse(url, GitLabRepoRef.DefaultInstance, out var repo, out _);
        return new GitException(message ?? $"{repo?.FullName} needs a GitHub token. Add one in Settings (Contents: Read-only on this repo).")
        {
            Repo = repo, Refusal = refusal, HadToken = hadToken,
        };
    }

    private static (MoveInService Mover, FakeSteps Steps, Audit.AuditLog Audit) Mover(FakeSteps? steps = null)
    {
        var audit = new Audit.AuditLog();
        steps ??= new FakeSteps();
        return (new MoveInService([], steps, NullLogger<MoveInService>.Instance, audit), steps, audit);
    }

    [Fact]
    public async Task A_project_moves_in_in_the_plans_order_and_the_token_and_connection_strings_are_dropped_as_it_ends()
    {
        var (mover, steps, audit) = Mover();
        var project = Shop();
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        Assert.Same(job, mover.JobFor(job.Id));
        Assert.Same(job, mover.Newest);
        await job.Completion;

        Assert.Equal(
        [
            "shared TZ", "create shop", "pick TZ gb-shop", "create jobs", "pick TZ gb-jobs", "schedule gb-shop nightly 0 3 * * * npm run cleanup",
            "release gb-shop npm run migrate", "database gb-shop Postgres DATABASE_URL on postgres", "address 1 1", "set 2 PGHOST,PGPASSWORD", "import 1 1",
            "domain 1 shop.example.com", "redirect 1 shop.example.com", "deploy 1", "deploy 2",
        ], steps.Calls);
        Assert.All(job.Steps, s => Assert.Equal(MoveStepState.Done, s.State));

        // The web app: no first deploy yet, its build settings, its scoped and build-time variables, where it came from;
        // DATABASE_URL comes from its new database, and the value nobody typed stays out.
        var shop = steps.Requests[0];
        Assert.False(shop.Deploy);
        Assert.True(shop.Web);
        Assert.Equal(("https://github.com/acme/shop", "main", "web", "/health"), (shop.Url, shop.Branch, shop.Subdirectory, shop.HealthPath));
        Assert.Equal("npm run build", shop.Build!.BuildCommand);
        Assert.Equal(new MovedFrom(HostKind.Vercel, "shop", null, shop.MovedFrom!.At), shop.MovedFrom);
        Assert.Contains(shop.Variables, v => v is { Key: "API_KEY", Scope: EnvScope.Production, Secret: true });
        Assert.Contains(shop.Variables, v => v is { Key: "API_KEY", Scope: EnvScope.Preview, Value: "preview-value-not-real" });
        Assert.Contains(shop.Variables, v => v is { Key: "NEXT_PUBLIC_SITE", BuildTime: true });
        Assert.Contains(shop.Variables, v => v is { Key: "SESSION_SECRET", Value: "typed-value-not-real" });
        Assert.DoesNotContain(shop.Variables, v => v.Key is "DATABASE_URL" or "MAIL_TOKEN");
        Assert.Equal(new MovedFrom(HostKind.Vercel, "shop", "jobs", shop.MovedFrom.At), steps.Requests[1].MovedFrom);
        // The worker: no web port; its database parts filled from the new address, the password secret.
        Assert.False(steps.Requests[1].Web);
        Assert.DoesNotContain(steps.Requests[1].Variables, v => v.Key is "PGHOST" or "PGPASSWORD");
        Assert.Equal(new (string, string, bool?)[] { ("PGHOST", "postgres", false), ("PGPASSWORD", "new-pass-not-real", true) }, steps.Set[2].Select(v => (v.Key, v.Value, v.Secret)));
        Assert.Equal(OldUrl, steps.ImportedFrom);

        // What's left for the owner: the value nobody typed, the time zone.
        Assert.Contains(job.Todo, t => t.Contains("MAIL_TOKEN of shop wasn't brought over", StringComparison.Ordinal));
        Assert.Equal([new MovedApp("shop", "shop", "gb-shop"), new MovedApp("shop", "jobs", "gb-jobs")], job.Apps);

        // Gone as it ended: the token, the connection strings, every value; never in a step, a log or the audit log.
        Assert.Null(job.Access);
        Assert.All(job.Projects.SelectMany(p => p.Datastores), d => Assert.Null(d.Url));
        Assert.All(job.Projects.SelectMany(p => p.Services.SelectMany(s => s.Variables).Concat(p.Shared)), v => Assert.Null(v.Value));
        Assert.Equal(OldUrl, project.Datastores[0].Url);
        var said = string.Join("\n", job.Steps.Select(s => $"{s.Text} {s.Detail}").Concat(job.Todo)) + string.Join("\n", audit.Entries.Select(e => e.Summary));
        foreach (var secret in new[] { Token, "old-pass-not-real", "prod-value-not-real", "typed-value-not-real", "new-pass-not-real" })
            Assert.DoesNotContain(secret, said, StringComparison.Ordinal);
        var entry = Assert.Single(audit.Entries, e => e.Action == "app.moved-in");
        Assert.Equal("Moved in shop from Vercel: 2 apps, 1 database, 1 domain.", entry.Summary);
    }

    [Fact]
    public async Task The_last_change_the_page_hears_of_finds_the_move_done()
    {
        // The page draws the job again on each change it hears of: the last one must find the move done, or its end (the
        // banner, what's left, the apps' links) never shows. The rig found a page waiting with every step done.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (mover, _, _) = Mover(new FakeSteps { Hold = hold });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        var seen = new List<bool>();
        job.Changed += () =>
        {
            lock (seen) seen.Add(job.Done);
        };
        Assert.False(job.Done);
        hold.SetResult();
        await job.Completion;

        Assert.True(job.Done);
        lock (seen) Assert.True(seen[^1]);
        Assert.Null(job.Access);
    }

    [Fact]
    public async Task A_failed_data_copy_leaves_the_app_made_says_why_and_holds_its_deploy_back()
    {
        var (mover, steps, _) = Mover(new FakeSteps { Import = new ImportResult(false, "pg_dump stopped: the source refused the connection.", []) });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        await job.Completion;

        var copy = Assert.Single(job.Steps, s => s.Text == "Copy the data of shop-db");
        Assert.Equal((MoveStepState.Failed, "pg_dump stopped: the source refused the connection."), (copy.State, copy.Detail));
        Assert.Equal(MoveStepState.Done, job.Steps.Single(s => s.Text.StartsWith("Make shop", StringComparison.Ordinal)).State);
        var deploy = job.Steps.Single(s => s.Text == "First deploy of shop");
        Assert.Equal(MoveStepState.Skipped, deploy.State);
        Assert.Contains("Replace", deploy.Detail);
        Assert.Contains(job.Todo, t => t.Contains("use Import data with Replace", StringComparison.Ordinal));
        Assert.DoesNotContain("deploy 1", steps.Calls);
        // The rest went on: the domains were added all the same.
        Assert.Contains("domain 1 shop.example.com", steps.Calls);
    }

    [Fact]
    public async Task An_app_that_isnt_made_fails_its_step_and_skips_what_depends_on_it_while_the_rest_goes_on()
    {
        var (mover, steps, audit) = Mover(new FakeSteps { Refuse = "shop" });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        await job.Completion;

        Assert.Equal((MoveStepState.Failed, "The repository has no branch main."), (job.Steps[1].State, job.Steps[1].Detail));
        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "Release command of shop").State);
        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "Add shop.example.com to shop").State);
        // jobs, which used the database too, gets it as its own.
        Assert.Contains("database gb-jobs Postgres DATABASE_URL on postgres", steps.Calls);
        Assert.Contains("deploy 1", steps.Calls);
        Assert.Contains(job.Todo, t => t.StartsWith("shop: shop wasn't made (The repository has no branch main)", StringComparison.Ordinal));
        // Some of it came over: it moved in, with steps left.
        Assert.StartsWith("Moved in shop from Vercel: 1 app, 1 database", Assert.Single(audit.Entries, e => e.Action == "app.moved-in").Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_that_made_no_app_wasnt_moved_in_and_says_why_with_nothing_left_to_finish()
    {
        // The owner's move (2026-12-16): its one app wasn't made (git couldn't read its repo), and the end said "Moved in,
        // with some steps left", the audit log "Moved in inkwell from Vercel: 0 apps…", and Left for you the reason.
        var (mover, _, audit) = Mover(new FakeSteps { Fails = ("inkwell", new GitException(NeedsToken)) });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;

        Assert.Equal((MoveStepState.Failed, NeedsToken), (job.Steps[0].State, job.Steps[0].Detail));
        // Nothing of it is here to finish: why it didn't come over isn't a step left for the owner.
        Assert.Empty(job.Todo);
        var entry = Assert.Single(audit.Entries, e => e.Action == "app.moved-in");
        Assert.Equal($"Didn't move in inkwell from Vercel: {NeedsToken}", entry.Summary);
        Assert.Equal(Audit.AuditOutcome.Failed, entry.Outcome);
    }

    [Fact]
    public async Task A_database_that_isnt_made_holds_back_the_deploys_of_the_apps_that_use_it()
    {
        var (mover, steps, _) = Mover(new FakeSteps { DatabaseRefused = "There's no Postgres server for it yet. Create one in Settings › Databases, or choose one there." });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        await job.Completion;

        var made = job.Steps.Single(s => s.Text == "Database shop-db (Postgres)");
        Assert.Equal((MoveStepState.Failed, "There's no Postgres server for it yet. Create one in Settings › Databases, or choose one there."), (made.State, made.Detail));
        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "Copy the data of shop-db").State);
        Assert.All(job.Steps.Where(s => s.Text.StartsWith("First deploy", StringComparison.Ordinal)), s =>
            Assert.Equal((MoveStepState.Skipped, "Not deployed: shop-db wasn't made. Give shop its database on its Settings › Databases, then deploy."), (s.State, s.Detail)));
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("deploy", StringComparison.Ordinal) || c.StartsWith("import", StringComparison.Ordinal));
        Assert.Contains(job.Todo, t => t.Contains("give shop a Postgres database in its Settings › Databases", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cron_service_with_no_app_of_its_code_is_a_step_for_the_owner_and_kept_databases_change_nothing()
    {
        var project = Shop();
        project.Services[2].Code = new MoveCode("https://github.com/acme/other", "main");
        project.Datastores[0].Pick = DataChoice.Keep;
        var (mover, steps, _) = Mover();
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;

        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "Schedule nightly").State);
        Assert.Contains(job.Todo, t => t.Contains("add it as a scheduled command of the app that should run it", StringComparison.Ordinal));
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("schedule", StringComparison.Ordinal) || c.StartsWith("database", StringComparison.Ordinal));
        // Kept where it is: the apps keep their variables as they were.
        Assert.Contains(steps.Requests[0].Variables, v => v is { Key: "DATABASE_URL", Value: OldUrl });
        Assert.Contains(steps.Requests[1].Variables, v => v is { Key: "PGHOST", Value: "db.oldhost.example" });
    }

    [Fact]
    public async Task A_variable_that_named_another_service_by_its_private_name_reaches_its_app_here()
    {
        var project = new MoveProject
        {
            Host = HostKind.Railway, Id = "p", Name = "store",
            Services =
            [
                new MoveService
                {
                    Key = "web", Name = "web", Code = new MoveCode("https://github.com/acme/store"),
                    Variables = [new MoveVariable { Key = "API_URL", Value = "http://api.railway.internal:8080/v1", PointsAt = "api" }, new MoveVariable { Key = "OTHER", Value = "api.railway.internal.example" }],
                },
                new MoveService { Key = "api", Name = "api", Role = ServiceRole.Private, Code = new MoveCode("https://github.com/acme/store", null, "api"), PrivateHosts = ["api.railway.internal"] },
            ],
        };
        var (mover, steps, _) = Mover();
        var job = mover.Start(new HostAccess(HostKind.Railway, Token), [project]);
        await job.Completion;

        Assert.Equal([("API_URL", "http://api:8080/v1")], steps.Set[1].Select(v => (v.Key, v.Value)));
        Assert.Equal(MoveStepState.Done, job.Steps.Single(s => s.Text == "Private names").State);
        Assert.Equal("http://api:8080/v1", MoveInService.RenameHost("http://API.railway.internal:8080/v1", "api.railway.internal", "api"));
        Assert.Equal("x.api.railway.internal y", MoveInService.RenameHost("x.api.railway.internal y", "api.railway.internal", "api"));
        Assert.Equal("api.railway.internal.example", MoveInService.RenameHost("api.railway.internal.example", "api.railway.internal", "api"));
        Assert.Equal("api, api.", MoveInService.RenameHost("api.railway.internal, api.railway.internal.", "api.railway.internal", "api"));
    }

    [Fact]
    public async Task Domains_wait_for_their_settings_and_dns_is_never_switched()
    {
        var (mover, steps, _) = Mover(new FakeSteps { DomainsBlocked = "Domains are turned off: turn them on in Settings › Domains." });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        await job.Completion;

        Assert.All(job.Steps.Where(s => s.Text.Contains("shop.example.com", StringComparison.Ordinal)), s => Assert.Equal(MoveStepState.Skipped, s.State));
        Assert.Contains(job.Todo, t => t.Contains("Then add shop.example.com in shop's Domains card, on its Network tab", StringComparison.Ordinal));
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("domain", StringComparison.Ordinal) || c.StartsWith("redirect", StringComparison.Ordinal));

        // With domains on, each is only added: what the old host's DNS says stays as it is until Point it here.
        var (on, onSteps, _) = Mover();
        var done = on.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        await done.Completion;
        Assert.Equal("Added. Its DNS stays where it is until you press Point it here.", done.Steps.Single(s => s.Text == "Add shop.example.com to shop").Detail);
        Assert.DoesNotContain(onSteps.Calls, c => c.Contains("dns", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_service_that_ran_an_image_is_made_from_it_gets_its_database_and_data_and_starts_last()
    {
        var project = new MoveProject
        {
            Host = HostKind.Railway, Id = "p", Name = "store",
            Services =
            [
                new MoveService
                {
                    Key = "api", Name = "api", Code = new MoveCode(null, Image: "ghcr.io/acme/api:2"), Port = 8080, HealthPath = "/up", MemoryMb = 512, Cpus = 1,
                    Volumes = [new MoveVolume("/data")],
                    Variables =
                    [
                        new MoveVariable { Key = "MODE", Value = "every-deploy", Scope = EnvScope.All },
                        new MoveVariable { Key = "MODE", Value = "production", Scope = EnvScope.Production },
                        new MoveVariable { Key = "PREVIEW_ONLY", Value = "x", Scope = EnvScope.Preview },
                        new MoveVariable { Key = "API_TOKEN", Value = "token-value-not-real", Secret = true },
                        new MoveVariable { Key = "DATABASE_URL", Value = OldUrl, Secret = true, PointsAt = "pg" },
                    ],
                    Domains = [new MoveDomain { Hostname = "api.example.com" }],
                },
                new MoveService { Key = "private", Name = "private", Role = ServiceRole.Private, Code = new MoveCode(null, Image: "ghcr.io/acme/private:1") },
            ],
            Datastores = [new MoveDatastore { Key = "pg", Kind = DatastoreKind.Postgres, Name = "store-db", Url = OldUrl, UsedBy = [new("api", "DATABASE_URL")], Pick = DataChoice.Copy, Server = "postgres" }],
        };
        var signIn = MoveImages.SignInNeeded(Images.ImageReference.Parse("ghcr.io/acme/private:1")!);
        var (mover, steps, audit) = Mover(new FakeSteps { RefuseImage = ("private", signIn) });
        var job = mover.Start(new HostAccess(HostKind.Railway, Token), [project]);
        await job.Completion;

        // Made from its image, its database and data before it starts, its first start last; never a deploy.
        Assert.Equal(["image api ghcr.io/acme/api:2", "image private ghcr.io/acme/private:1", "database gb-api Postgres DATABASE_URL on postgres", "address 1 1", "import 1 1",
            "domain 1 api.example.com", "start 1"], steps.Calls);
        var (service, from) = steps.Images[0];
        Assert.Equal((8080, "/up", 512, 1.0, false, false), (service.Port, service.HealthPath, service.MemoryMb, service.Cpus, service.Private, service.Worker));
        Assert.Equal([new GitAppVolume("data", "/data")], service.Volumes);
        // No previews for an image's app: production's value over every deploy's, and none of the previews' own; the
        // database's variable comes from the new database.
        Assert.Equal([("MODE", "production", false), ("API_TOKEN", "token-value-not-real", true)], service.Env.Select(e => (e.Key, e.Value, e.Secret)));
        Assert.Equal(new MovedFrom(HostKind.Railway, "store", "api", from.At), from);
        Assert.True(steps.Images[1].Service.Private);
        Assert.Contains("from the image ghcr.io/acme/api:2", job.Steps.Single(s => s.Text == "Make api (a web app)").Detail);
        // Started, then asked until it answers: where it came up.
        var started = job.Steps.Single(s => s.Text == "First start of api");
        Assert.Equal((MoveStepState.Done, "api came up on http://192.168.50.10:3001."), (started.State, started.Detail));
        Assert.Equal([(1, (string?)null)], steps.Asked);

        // A registry that wants a sign-in Gitberth doesn't have: the step says where to add it; nothing asks for the host's.
        var refused = job.Steps.Single(s => s.Text == "Make private (a private web app)");
        Assert.Equal((MoveStepState.Failed, signIn), (refused.State, refused.Detail));
        Assert.Contains(job.Todo, t => t == $"store: private wasn't made: {signIn}");
        Assert.Contains("add the registry in Settings › Registries, then New app › Registry image", signIn, StringComparison.Ordinal);
        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "First start of private").State);
        Assert.Contains(job.Todo, t => t.Contains("api's /data starts empty", StringComparison.Ordinal));
        Assert.Equal("Moved in store from Railway: 1 app, 1 database, 1 domain; 1 step didn't go through.", Assert.Single(audit.Entries, e => e.Action == "app.moved-in").Summary);
        var said = string.Join("\n", job.Steps.Select(s => $"{s.Text} {s.Detail}").Concat(job.Todo));
        Assert.DoesNotContain("token-value-not-real", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_database_gitberth_cant_reach_gets_a_line_to_copy_its_data_later_from_an_uploaded_dump()
    {
        // Copy was asked, but no address reaches it from here.
        var copy = Shop();
        copy.Datastores[0] = new MoveDatastore
        {
            Key = "pg", Kind = DatastoreKind.Postgres, Name = "shop-db", Pick = DataChoice.Copy, Unreachable = "Its plan is private: it has no outside address.",
            UsedBy = copy.Datastores[0].UsedBy,
        };
        var (mover, steps, _) = Mover();
        var job = mover.Start(new HostAccess(HostKind.Heroku, Token), [copy]);
        await job.Completion;
        Assert.Equal(MoveStepState.Skipped, job.Steps.Single(s => s.Text == "Copy the data of shop-db").State);
        Assert.Contains("shop: shop-db starts empty (Its plan is private: it has no outside address). Copy its data later with Import data › Upload a dump on shop's Databases.", job.Todo);
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("import", StringComparison.Ordinal));
        // It isn't held back: an empty database is ready to deploy against.
        Assert.Contains("deploy 1", steps.Calls);

        // Made empty, as the review offers for one that can't be reached: the same line.
        var empty = Shop();
        empty.Datastores[0] = new MoveDatastore
        {
            Key = "pg", Kind = DatastoreKind.Postgres, Name = "shop-db", Pick = DataChoice.Empty, Unreachable = "Its plan is private: it has no outside address.",
            UsedBy = empty.Datastores[0].UsedBy,
        };
        (mover, _, _) = Mover();
        job = mover.Start(new HostAccess(HostKind.Heroku, Token), [empty]);
        await job.Completion;
        Assert.Contains(job.Todo, t => t.EndsWith("Copy its data later with Import data › Upload a dump on shop's Databases.", StringComparison.Ordinal));

        // Kept where it is: how to bring it over later.
        var kept = Shop();
        kept.Datastores[0] = new MoveDatastore
        {
            Key = "pg", Kind = DatastoreKind.Postgres, Name = "shop-db", Pick = DataChoice.Keep, Unreachable = "Its plan is private: it has no outside address.",
            UsedBy = kept.Datastores[0].UsedBy,
        };
        (mover, _, _) = Mover();
        job = mover.Start(new HostAccess(HostKind.Heroku, Token), [kept]);
        await job.Completion;
        Assert.Contains(job.Todo, t => t.StartsWith("shop: shop-db stays on Vercel, out of Gitberth's reach", StringComparison.Ordinal)
            && t.EndsWith("copy its data later with Import data › Upload a dump on shop's Databases.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_project_whose_apps_all_failed_for_their_own_reasons_says_each_by_its_name()
    {
        var project = Inkwell();
        project.Services.Add(new MoveService { Key = "svc-api", Name = "api", Code = new MoveCode(null) });
        var (mover, _, audit) = Mover(new FakeSteps { Fails = ("inkwell", new GitException(NeedsToken)) });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [project]);
        await job.Completion;

        Assert.True(job.NothingMoved);
        Assert.Equal($"inkwell: {NeedsToken} api: Vercel didn't say where its code is, and no repo was given on the review.", job.WhyNotMovedIn("inkwell"));
        Assert.StartsWith("Didn't move in inkwell from Vercel: inkwell: lanternworks/inkwell needs", audit.Entries.Single(e => e.Action == "app.moved-in").Summary, StringComparison.Ordinal);
        Assert.Empty(job.Todo);
    }

    [Fact]
    public void The_repos_a_move_reads_are_each_ticked_apps_once_however_its_written()
    {
        var project = Shop();
        project.Services.AddRange(
        [
            new MoveService { Key = "img", Name = "search", Code = new MoveCode(null, Image: "getmeili/meilisearch:v1.12") },
            new MoveService { Key = "off", Name = "old", Code = new MoveCode("https://github.com/acme/old"), Include = false },
            new MoveService { Key = "fly", Name = "edge", Code = new MoveCode(null) },
            new MoveService { Key = "docs", Name = "docs", Code = new MoveCode(" https://gitlab.com/acme/docs ") },
        ]);

        // shop's and jobs' repo, written three ways (the nightly job runs in shop's image); docs' on GitLab. An image's app, an
        // app left out and one whose repo isn't given yet have none to read.
        Assert.Equal(
        [
            ("https://github.com/acme/shop", "https://github.com/acme/shop", "shop, jobs"),
            ("https://gitlab.com/acme/docs", "https://gitlab.com/acme/docs", "docs"),
        ], MoveInService.Repos([project]).Select(r => (r.Key, r.Url, string.Join(", ", r.Apps))));
    }

    [Fact]
    public async Task Each_repo_is_read_once_as_making_its_app_reads_it_and_one_it_cant_says_why_and_how_its_host_said_no()
    {
        var steps = new FakeSteps
        {
            Reads = (url, _) => url switch
            {
                _ when url.Contains("/inkwell", StringComparison.Ordinal) => Refusal(url, NeedsToken),
                _ when url.Contains("/down", StringComparison.Ordinal) => Refusal(url, "Can't reach github.com. Check the host's internet connection and DNS.", refusal: null),
                _ => null,
            },
        };
        var (mover, _, _) = Mover(steps);

        var read = await mover.CheckReposAsync(["https://github.com/lanternworks/inkwell", "https://github.com/lanternworks/inkwell.git", "https://github.com/acme/docs",
            "https://github.com/acme/down", "not a repo"]);

        // The same repo twice is read once.
        Assert.Equal(["https://github.com/lanternworks/inkwell", "https://github.com/acme/docs", "https://github.com/acme/down", "not a repo"], steps.ReadCalls);
        Assert.Equal(new RepoAccess("https://github.com/lanternworks/inkwell", "lanternworks/inkwell", GitHost.GitHub, NeedsToken, RepoRefusal.SignInNeeded), read[0]);
        Assert.Equal(new RepoAccess("https://github.com/acme/docs", "acme/docs", GitHost.GitHub), read[1]);
        Assert.True(read[1].Ok);
        // A host out of reach: no token changes that.
        Assert.Equal((false, (RepoRefusal?)null, "acme/down"), (read[2].Ok, read[2].Refusal, read[2].Name));
        Assert.Equal(("not a repo", (GitHost?)null, false), (read[3].Name, read[3].Host, read[3].Ok));
    }

    [Fact]
    public async Task A_web_app_that_comes_up_gets_a_sites_address_until_its_own_domain_points_here()
    {
        // The owner: an app gets a sites address "until they have a real domain". inkwell answers on the LAN, gets one,
        // and its step says both, the public one its link; its own domain still points at the old host.
        var steps = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net" };
        var (mover, _, _) = Quick(steps);
        var inkwell = Inkwell();
        inkwell.Services[0].Domains.Add(new MoveDomain { Hostname = "thedailyfilings.example", Main = true });
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [inkwell], "http://192.168.50.10:8080/");
        await job.Completion;

        var deploy = job.Steps.Single(s => s.Text == "First deploy of inkwell");
        Assert.Equal((MoveStepState.Done, "inkwell came up on http://192.168.50.10:3001, and is public at https://3fa9.example.net until you point thedailyfilings.example here."),
            (deploy.State, deploy.Detail));
        Assert.Equal(new MoveLink("https://3fa9.example.net", "https://3fa9.example.net", External: true), deploy.Link);
        Assert.Equal([1], steps.SitesAsked);
    }

    [Fact]
    public async Task With_no_sites_domain_an_app_comes_up_on_the_lan_and_a_worker_never_gets_a_sites_address()
    {
        var steps = new FakeSteps();
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()], "http://192.168.50.10:8080/");
        await job.Completion;
        Assert.Equal("inkwell came up on http://192.168.50.10:3001.", job.Steps.Single(s => s.Text == "First deploy of inkwell").Detail);

        // A worker answers no web requests: it's never given one, even with Sites set up.
        var worker = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net", Answers = (_, _) => new AppAnswer(true, null) };
        var (mover2, _, _) = Quick(worker);
        var jobs = Inkwell();
        jobs.Services[0].Role = ServiceRole.Worker;
        await mover2.Start(new HostAccess(HostKind.Vercel, Token), [jobs], "http://192.168.50.10:8080/").Completion;
        Assert.Empty(worker.SitesAsked);
    }

    [Fact]
    public async Task A_sites_address_that_cant_be_given_is_left_for_the_owner_and_the_app_still_came_up()
    {
        var steps = new FakeSteps { SitesAddress = _ => throw new InvalidOperationException("Sites have no domain yet: choose one in Settings › Sites first.") };
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()], "http://192.168.50.10:8080/");
        await job.Completion;
        Assert.Equal((MoveStepState.Done, "inkwell came up on http://192.168.50.10:3001."), (job.Steps.Single(s => s.Text == "First deploy of inkwell").State,
            job.Steps.Single(s => s.Text == "First deploy of inkwell").Detail));
        Assert.Contains(job.Todo, t => t.Contains("couldn't give it a sites address", StringComparison.Ordinal) && t.Contains("Site name card", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_web_app_that_didnt_come_up_still_gets_its_sites_address_so_fixing_it_makes_it_public()
    {
        // inkwell's first build failed on the owner's Gitberth (a font fetch); deployed again, it came up with no sites
        // address, as the move gave one only to an app that answered. Now it's given whatever the first deploy did.
        const string Failed = "The image build failed; the log above shows why. The running container wasn't touched.";
        static MoveProject WithDomain()
        {
            var p = Inkwell();
            p.Services[0].Domains.Add(new MoveDomain { Hostname = "thedailyfilings.example", Main = true });
            return p;
        }
        const string Public = " It's public at https://3fa9.example.net once it answers, until you point thedailyfilings.example here.";

        var steps = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net" };
        steps.Deploys[41] = new([new(DeployStatus.Building), new(DeployStatus.Failed, Failed)]);
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [WithDomain()]);
        await job.Completion;
        Assert.Equal((MoveStepState.Failed, "inkwell didn't come up: deploy #41 failed (The image build failed). Its log says why."),
            (job.Steps[^1].State, job.Steps[^1].Detail));
        Assert.Equal([1], steps.SitesAsked);
        Assert.Equal(["inkwell: inkwell didn't come up (deploy #41 failed (The image build failed)): deploy #41's log, on its page, says why. Fix it there, then deploy again." + Public],
            job.Todo);

        // Started, but never answered.
        steps = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net", Answers = (id, _) => new AppAnswer(false, FakeSteps.Lan(id), "Server error 500") };
        (mover, _, _) = Quick(steps);
        mover.AnswerWait = TimeSpan.FromSeconds(1);
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [WithDomain()]);
        await job.Completion;
        Assert.Equal([1], steps.SitesAsked);
        Assert.Equal(["inkwell: inkwell runs, but doesn't answer on http://192.168.50.10:3001 (Server error 500): its Logs tab says why." + Public], job.Todo);

        // Still building when the move stopped waiting.
        steps = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net" };
        steps.Deploys[41] = new([new(DeployStatus.Building)]);
        (mover, _, _) = Quick(steps);
        mover.DeployWait = TimeSpan.FromSeconds(1);
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [WithDomain()]);
        await job.Completion;
        Assert.Equal([1], steps.SitesAsked);
        Assert.Equal(["inkwell: inkwell's first deploy (#41) was still going when the move ended: check that it came up, on its page." + Public], job.Todo);

        // A worker whose deploy failed still gets none; one that can't be given is said after why it didn't come up.
        steps = new FakeSteps { SitesAddress = _ => "https://3fa9.example.net" };
        steps.Deploys[41] = new([new(DeployStatus.Failed, Failed)]);
        (mover, _, _) = Quick(steps);
        var jobs = Inkwell();
        jobs.Services[0].Role = ServiceRole.Worker;
        await mover.Start(new HostAccess(HostKind.Vercel, Token), [jobs]).Completion;
        Assert.Empty(steps.SitesAsked);

        steps = new FakeSteps { SitesAddress = _ => throw new InvalidOperationException("Sites have no domain yet: choose one in Settings › Sites first.") };
        steps.Deploys[41] = new([new(DeployStatus.Failed, Failed)]);
        (mover, _, _) = Quick(steps);
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;
        Assert.Equal(
        [
            "inkwell: inkwell didn't come up (deploy #41 failed (The image build failed)): deploy #41's log, on its page, says why. Fix it there, then deploy again.",
            "inkwell: Gitberth couldn't give inkwell a sites address (Sites have no domain yet: choose one in Settings › Sites first): give it one with its page's Site name card.",
        ], job.Todo);
    }

    [Fact]
    public async Task A_token_that_would_cut_off_an_app_already_here_isnt_saved_in_the_saved_ones_place()
    {
        // The saved token reads the apps' repos ("acme/shop" and "acme/blog") but not the one moving in; the new
        // one reads only the one moving in. Gitberth keeps one GitHub token, so saving the new one would cut the apps off.
        const string Narrow = "tok-inkwell-only";
        var steps = new FakeSteps();
        steps.Deployed[GitHost.GitHub] = ["https://github.com/acme/shop", "https://github.com/acme/blog", "https://github.com/acme/gone"];
        steps.Reads = (url, token) => (url, token) switch
        {
            (_, GoodToken) => null,
            (var u, Narrow) when u.Contains("/inkwell", StringComparison.Ordinal) => null,
            (var u, null) when u.Contains("/shop", StringComparison.Ordinal) || u.Contains("/blog", StringComparison.Ordinal) => null,
            _ => Refusal(url, "GitHub can't find it, or your token can't see it.", RepoRefusal.NotFound, hadToken: true),
        };
        var (mover, _, _) = Mover(steps);
        var repos = await mover.CheckReposAsync(["https://github.com/lanternworks/inkwell"]);
        Assert.False(repos[0].Ok);

        // acme/gone is cut off already (the saved token can't read it either): only shop and blog are named.
        Assert.Equal(new TokenTried(false, "This token can't read acme/shop and acme/blog, which apps here deploy from: Gitberth keeps one GitHub token, " +
            "so saving this one would cut them off. Either add them to this token under Repository access (step 2), or give the token saved now access to " +
            "lanternworks/inkwell on GitHub and press Check again. Nothing was saved."),
            await mover.SaveTokenAsync(GitHost.GitHub, Narrow, repos));
        Assert.Empty(steps.Saved);

        // A token that reads them all takes the saved one's place.
        Assert.Equal(new TokenTried(true, "Token saved for octocat"), await mover.SaveTokenAsync(GitHost.GitHub, GoodToken, repos));
        Assert.Equal([(GitHost.GitHub, GoodToken)], steps.Saved);
        // On a Gitberth with no apps from GitHub yet, the move's own repos are all a token must read.
        var fresh = new FakeSteps { Reads = (url, token) => token == Narrow && url.Contains("/inkwell", StringComparison.Ordinal) ? null : Refusal(url) };
        var (first, _, _) = Mover(fresh);
        Assert.True((await first.SaveTokenAsync(GitHost.GitHub, Narrow, await first.CheckReposAsync(["https://github.com/lanternworks/inkwell"]))).Saved);
    }

    [Fact]
    public async Task A_token_typed_is_saved_only_once_it_reads_every_repo_and_one_that_doesnt_says_which()
    {
        const string InkwellOnly = "tok-inkwell-only";
        var steps = new FakeSteps();
        steps.Reads = (url, token) => (token ?? steps.Saved.LastOrDefault().Token) switch
        {
            GoodToken => null,
            InkwellOnly when url.Contains("/inkwell", StringComparison.Ordinal) => null,
            "tok-revoked" => Refusal(url, "GitHub rejected the token. Check that it hasn't expired and update it in Settings.", RepoRefusal.SignInRefused, hadToken: true),
            null => Refusal(url),
            _ => Refusal(url, "GitHub can't find it, or your token can't see it.", RepoRefusal.NotFound, hadToken: true),
        };
        var (mover, _, _) = Mover(steps);
        var repos = await mover.CheckReposAsync(["https://github.com/lanternworks/inkwell", "https://github.com/lanternworks/notes"]);
        Assert.All(repos, r => Assert.Equal(RepoRefusal.SignInNeeded, r.Refusal));

        // Reads neither: why, and nothing saved.
        Assert.Equal(new TokenTried(false, "This token can't read lanternworks/inkwell and lanternworks/notes: pick them under Repository access (step 2), with Contents set to Read-only (step 3). Nothing was saved."),
            await mover.SaveTokenAsync(GitHost.GitHub, "tok-other", repos));
        Assert.Equal(new TokenTried(false, "GitHub turned this token away: it's wrong, expired or revoked. Nothing was saved."),
            await mover.SaveTokenAsync(GitHost.GitHub, "tok-revoked", repos));
        // Reads one of them: which is still missing.
        Assert.Equal(new TokenTried(false, "This token reads lanternworks/inkwell, but lanternworks/notes is still missing from it: add it under Repository access (step 2). Nothing was saved."),
            await mover.SaveTokenAsync(GitHost.GitHub, $" {InkwellOnly} ", repos));
        Assert.Empty(steps.Saved);
        Assert.Equal(new TokenTried(false, "Paste the GitHub token first."), await mover.SaveTokenAsync(GitHost.GitHub, "  ", repos));

        // Reads both: tried on each, then saved, as typed without its spaces.
        steps.ReadCalls.Clear();
        Assert.Equal(new TokenTried(true, "Token saved for octocat"), await mover.SaveTokenAsync(GitHost.GitHub, $"{GoodToken}\n", repos));
        Assert.Equal(["https://github.com/lanternworks/inkwell with a token", "https://github.com/lanternworks/notes with a token"], steps.ReadCalls);
        Assert.Equal([(GitHost.GitHub, GoodToken)], steps.Saved);
        // And with it saved, both can be read.
        Assert.All(await mover.CheckReposAsync(repos.Select(r => r.Url)), r => Assert.True(r.Ok));

        // A save that's refused (GitHub, asked who the token is) says so.
        steps.SaveRefused = "GitHub says this token is invalid or expired.";
        Assert.Equal(new TokenTried(false, "GitHub says this token is invalid or expired."), await mover.SaveTokenAsync(GitHost.GitHub, GoodToken, repos));
        await Assert.ThrowsAsync<ArgumentException>(() => mover.SaveTokenAsync(GitHost.Bitbucket, GoodToken, repos));
    }

    [Fact]
    public async Task A_gitlab_token_that_cant_read_a_project_says_its_user_must_be_a_member()
    {
        var steps = new FakeSteps { Reads = (url, token) => Refusal(url, "GitLab can't find acme/api, or your token can't see it.", token is null ? RepoRefusal.SignInNeeded : RepoRefusal.NotFound, token is not null) };
        var (mover, _, _) = Mover(steps);
        var repos = await mover.CheckReposAsync(["https://gitlab.com/acme/api"]);
        Assert.Equal(("acme/api", (GitHost?)GitHost.GitLab), (repos[0].Name, repos[0].Host));

        Assert.Equal(new TokenTried(false, "This token can't read acme/api: its user must be a member of it. Nothing was saved."),
            await mover.SaveTokenAsync(GitHost.GitLab, "tok-other", repos));
        Assert.Empty(steps.Saved);
    }

    [Fact]
    public async Task The_move_reads_every_repo_again_as_it_starts_and_doesnt_start_when_one_cant_be_read()
    {
        var gone = false;
        var steps = new FakeSteps { Reads = (url, _) => gone && url.Contains("/inkwell", StringComparison.Ordinal) ? Refusal(url, NeedsToken) : null };
        var (mover, _, _) = Mover(steps);

        // The token went between the review and Move in: nothing starts, and what was read says why.
        gone = true;
        var refused = await mover.StartAsync(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        Assert.Null(refused.Job);
        Assert.Null(mover.Newest);
        Assert.Equal((false, RepoRefusal.SignInNeeded), (Assert.Single(refused.Repos).Ok, refused.Repos[0].Refusal));
        Assert.DoesNotContain(steps.Calls, c => c.StartsWith("create", StringComparison.Ordinal));

        gone = false;
        var started = await mover.StartAsync(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        Assert.Same(started.Job, mover.Newest);
        await started.Job!.Completion;
        Assert.Contains("create inkwell", steps.Calls);
    }

    [Fact]
    public void A_connection_strings_parts_are_read_for_postgres_and_redis()
    {
        const string pg = "postgres://shop:p%40ss@postgres:5432/shop";
        Assert.Equal(["postgres", "5432", "shop", "p@ss", "shop"],
            new[] { DatastorePart.Host, DatastorePart.Port, DatastorePart.User, DatastorePart.Password, DatastorePart.Database }.Select(p => MoveInService.PartOf(pg, p, DatastoreKind.Postgres)));
        const string redis = "redis://:r%2Fpass@shop-redis:6379";
        Assert.Equal(["shop-redis", "6379", "default", "r/pass", "0"],
            new[] { DatastorePart.Host, DatastorePart.Port, DatastorePart.User, DatastorePart.Password, DatastorePart.Database }.Select(p => MoveInService.PartOf(redis, p, DatastoreKind.Redis)));
        Assert.Equal(pg, MoveInService.PartOf(pg, DatastorePart.Url, DatastoreKind.Postgres));
    }

    // ---- Every variable reaches the build, as on the host ----

    // inkwell as each host has it: a database URL (secret), a plain value, one its host marked for the build, NODE_ENV, and a
    // name no shell can read; a shared variable.
    private static MoveProject Variables(HostKind host) => new()
    {
        Host = host, Id = "p", Name = "inkwell",
        Services =
        [
            new MoveService
            {
                Key = "web", Name = "inkwell", Code = new MoveCode("https://github.com/acme/inkwell", "main"),
                Variables =
                [
                    new MoveVariable { Key = "POSTGRES_URL", Value = "postgres://app:pw-not-real@db.example/app", Secret = true },
                    new MoveVariable { Key = "SITE_NAME", Value = "Inkwell" },
                    new MoveVariable { Key = "NEXT_PUBLIC_SITE", Value = "https://inkwell.example.com", BuildTime = true },
                    new MoveVariable { Key = "NODE_ENV", Value = "production" },
                    new MoveVariable { Key = "my.dotted-name", Value = "x" },
                ],
            },
        ],
        Shared = [new MoveVariable { Key = "TZ", Value = "Europe/Paris" }],
    };

    [Theory]
    [InlineData(HostKind.Vercel, true)]
    [InlineData(HostKind.Heroku, true)]
    [InlineData(HostKind.Render, true)]
    [InlineData(HostKind.Railway, true)]
    [InlineData(HostKind.Fly, false)]
    [InlineData(HostKind.Netlify, false)]
    public async Task Every_variable_of_a_host_that_builds_with_them_all_reaches_the_build_and_flys_and_netlifys_keep_what_their_host_said(HostKind host, bool every)
    {
        // The owner's inkwell (2026-12-17): a Next.js app reads its database at `next build`, as Vercel's builds let it, but
        // only NEXT_PUBLIC_ values reached the build here. Fly.io's secrets reach only its machines; Netlify marks each one.
        var (mover, steps, _) = Mover();
        await mover.Start(new HostAccess(host, Token), [Variables(host)]).Completion;

        var made = steps.Requests.Single().Variables;
        Assert.Equal(every ? ["NEXT_PUBLIC_SITE", "POSTGRES_URL", "SITE_NAME"] : ["NEXT_PUBLIC_SITE"], made.Where(v => v.BuildTime).Select(v => v.Key).Order(StringComparer.Ordinal));
        // Still secret where it was: a secret reaches the build as a build secret (below), never as a plain value.
        Assert.True(made.Single(v => v.Key == "POSTGRES_URL").Secret);
        // NODE_ENV would leave out the devDependencies the build installs, and a name no shell reads can't reach it.
        Assert.DoesNotContain(made, v => v is { Key: "NODE_ENV" or "my.dotted-name", BuildTime: true });
        Assert.Equal(every, Assert.Single(steps.SharedEdits).BuildTime);
    }

    [Fact]
    public async Task A_database_address_the_move_sets_reaches_the_build_as_its_hosts_variables_do()
    {
        // jobs' PGHOST and PGPASSWORD get the new database's parts once it's made: for the build too, as on Vercel.
        var (mover, steps, _) = Mover();
        await mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]).Completion;
        Assert.Equal([("PGHOST", true), ("PGPASSWORD", true)], steps.Set[2].Select(v => (v.Key, v.BuildTime)));

        // Fly.io's reach only the running app.
        (mover, steps, _) = Mover();
        await mover.Start(new HostAccess(HostKind.Fly, Token), [ShopOn(HostKind.Fly)]).Completion;
        Assert.All(steps.Set[2], v => Assert.False(v.BuildTime));
    }

    [Fact]
    public async Task A_moved_secret_reaches_gitberths_build_as_a_buildkit_secret_never_as_an_argument_or_in_the_dockerfile()
    {
        // How a build-time value reaches the build of a Next.js app Gitberth builds (its own Dockerfile, with the build-args
        // line): a plain one as an ARG and a --build-arg whose value is in the CLI's environment; a secret one mounted as a
        // BuildKit secret into the build's RUN steps, which leaves no trace in the image or its history.
        var b = new Detection.NodeBuild(new Detection.PackageManager("npm", HasLockfile: true), "", ["RUN npm ci"], "npm run build", UsesCorepack: false);
        var source = Detection.DockerfileTemplates.NextStandalone(22, b, hasPublicDir: false);
        Docker.EnvValue[] env = [new("SITE_NAME", "Inkwell", false), new("POSTGRES_URL", "postgres://app:pw-not-real@db.example/app", true)];

        var dockerfile = Detection.DockerfileMarkers.Expand(source, ["SITE_NAME"], [], ["POSTGRES_URL"]);
        Assert.Contains("ARG SITE_NAME\n", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("ARG POSTGRES_URL", dockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --mount=type=secret,id=POSTGRES_URL,env=POSTGRES_URL npm run build", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("pw-not-real", dockerfile, StringComparison.Ordinal);

        var values = await DeployPipeline.BuildValuesAsync(source, filledIn: true, env, new HashSet<string>(), new HashSet<string>(), () => Task.FromResult(new byte[32]));
        Assert.Contains("id=POSTGRES_URL,env=GITBERTH_SECRET_0", values.Args);
        Assert.DoesNotContain(values.Args, a => a.Contains("pw-not-real", StringComparison.Ordinal) || a.Contains("Inkwell", StringComparison.Ordinal));
        Assert.Equal("postgres://app:pw-not-real@db.example/app", values.Environment["GITBERTH_SECRET_0"]);
    }

    // ---- The first deploy, followed until the app answers ----

    // The mover asking again at once, so a test doesn't wait for it.
    private static (MoveInService Mover, FakeSteps Steps, Audit.AuditLog Audit) Quick(FakeSteps steps)
    {
        var made = Mover(steps);
        made.Mover.PollEvery = TimeSpan.FromMilliseconds(1);
        return made;
    }

    [Fact]
    public async Task The_first_deploy_is_followed_until_the_app_answers_and_its_step_says_where_it_came_up()
    {
        // The step said "Deploy #41 is queued." and the move was over: nothing said whether inkwell ever came up.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new FakeSteps { Hold = hold };
        steps.Deploys[41] = new([new(DeployStatus.Queued), new(DeployStatus.Building), new(DeployStatus.Starting), new(DeployStatus.Succeeded)]);
        // It doesn't answer at first: Next.js is still starting.
        steps.Answers = (id, before) => before < 2 ? new AppAnswer(false, FakeSteps.Lan(id), "Not reachable") : new AppAnswer(true, FakeSteps.Lan(id));
        var (mover, _, audit) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()], "http://192.168.50.10:8080/");
        var deploy = job.Steps.Single(s => s.Text == "First deploy of inkwell");
        var seen = new List<(string? Detail, MoveLink? Link)>();
        job.Changed += () =>
        {
            lock (seen)
                if (seen.Count == 0 || seen[^1].Detail != deploy.Detail) seen.Add((deploy.Detail, deploy.Link));
        };
        hold.SetResult();
        await job.Completion;

        // Where it came up, the address a link of its own.
        Assert.Equal((MoveStepState.Done, "inkwell came up on http://192.168.50.10:3001."), (deploy.State, deploy.Detail));
        Assert.Equal(new MoveLink("http://192.168.50.10:3001", "http://192.168.50.10:3001", External: true), deploy.Link);
        // On the way: the deploy as it went, its number linking its log; then the wait for an answer.
        var log = new MoveLink("Deploy #41", "apps/1/deployments/41");
        Assert.Equal(
        [
            ("Deploy #41 is queued: it builds once the builds before it are done.", log), ("Deploy #41 is building inkwell.", log),
            ("Deploy #41 is starting inkwell and checking that it stays up.", log), ("Deploy #41 is done: waiting for inkwell to answer.", log),
            ("inkwell came up on http://192.168.50.10:3001.", deploy.Link),
        ], seen.Where(x => x.Detail is not null).Select(x => (x.Detail!, x.Link)));
        // Asked until it answered, with where the page was opened (its LAN address is said as the pages say it).
        Assert.Equal([(1, "http://192.168.50.10:8080/"), (1, "http://192.168.50.10:8080/"), (1, "http://192.168.50.10:8080/")], steps.Asked);
        Assert.Empty(job.Todo);
        Assert.Equal("Moved in inkwell from Vercel: 1 app, 0 databases, 0 domains.", Assert.Single(audit.Entries).Summary);
    }

    [Fact]
    public async Task The_token_and_every_value_are_dropped_before_the_move_waits_for_the_deploys()
    {
        var steps = new FakeSteps();
        steps.Deploys[41] = new([new(DeployStatus.Building)]);
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Shop()]);
        var deploy = job.Steps.Single(s => s.Text == "First deploy of shop");
        await Until(() => deploy.Detail == "Deploy #41 is building shop.");

        // Building, and the move waits for it: it holds nothing secret any more.
        Assert.False(job.Done);
        Assert.Null(job.Access);
        Assert.All(job.Projects.SelectMany(p => p.Datastores), d => Assert.Null(d.Url));
        Assert.All(job.Projects.SelectMany(p => p.Services.SelectMany(s => s.Variables).Concat(p.Shared)), v => Assert.Null(v.Value));
        lock (steps.Deploys) steps.Deploys[41] = new([new(DeployStatus.Succeeded)]);
        await job.Completion;
        Assert.Equal("shop came up on http://192.168.50.10:3001.", deploy.Detail);
    }

    [Fact]
    public async Task A_first_deploy_that_failed_says_why_in_its_own_words_and_links_its_log()
    {
        var steps = new FakeSteps();
        steps.Deploys[41] = new([new(DeployStatus.Building), new(DeployStatus.Failed, "The image build failed; the log above shows why. The running container wasn't touched.")]);
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;

        var deploy = job.Steps.Single(s => s.Text == "First deploy of inkwell");
        Assert.Equal((MoveStepState.Failed, "inkwell didn't come up: deploy #41 failed (The image build failed). Its log says why."), (deploy.State, deploy.Detail));
        Assert.Equal(new MoveLink("Its log", "apps/1/deployments/41"), deploy.Link);
        Assert.Equal(["inkwell: inkwell didn't come up (deploy #41 failed (The image build failed)): deploy #41's log, on its page, says why. Fix it there, then deploy again."], job.Todo);
        // It never ran, so it's never asked.
        Assert.Empty(steps.Asked);

        // Cancelled, or gone: said as it is.
        steps = new FakeSteps();
        steps.Deploys[41] = new([new(DeployStatus.Cancelled)]);
        (mover, _, _) = Quick(steps);
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;
        Assert.Equal("inkwell didn't come up: deploy #41 was cancelled. Its log says why.", job.Steps[^1].Detail);
    }

    [Fact]
    public async Task An_app_that_never_answers_or_a_deploy_still_going_when_the_wait_ends_says_so_and_what_to_do()
    {
        // It started, but answers only errors.
        var steps = new FakeSteps { Answers = (id, _) => new AppAnswer(false, FakeSteps.Lan(id), "Server error 500") };
        var (mover, _, _) = Quick(steps);
        mover.AnswerWait = TimeSpan.FromSeconds(1);
        mover.PollEvery = TimeSpan.FromMilliseconds(50);
        var job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;
        var deploy = job.Steps.Single(s => s.Text == "First deploy of inkwell");
        Assert.Equal((MoveStepState.Failed, "inkwell started, but http://192.168.50.10:3001 didn't answer within 1 second (Server error 500). Its logs say why."), (deploy.State, deploy.Detail));
        Assert.Equal(new MoveLink("Its logs", "apps/gb-inkwell/logs"), deploy.Link);
        Assert.Equal(["inkwell: inkwell runs, but doesn't answer on http://192.168.50.10:3001 (Server error 500): its Logs tab says why."], job.Todo);
        Assert.True(steps.Asked.Count > 1);

        // Still building when the move stops waiting: said, with its log, and left to check.
        steps = new FakeSteps();
        steps.Deploys[41] = new([new(DeployStatus.Building)]);
        (mover, _, _) = Quick(steps);
        mover.DeployWait = TimeSpan.FromSeconds(1);
        job = mover.Start(new HostAccess(HostKind.Vercel, Token), [Inkwell()]);
        await job.Completion;
        deploy = job.Steps.Single(s => s.Text == "First deploy of inkwell");
        Assert.Equal((MoveStepState.Failed, "Deploy #41 was still going after 1 second, so the move stopped waiting for it: its log says how it's getting on."), (deploy.State, deploy.Detail));
        Assert.Equal(new MoveLink("its log", "apps/1/deployments/41"), deploy.Link);
        Assert.Equal(["inkwell: inkwell's first deploy (#41) was still going when the move ended: check that it came up, on its page."], job.Todo);
    }

    [Fact]
    public async Task A_worker_is_running_and_a_private_web_app_is_reached_by_its_name()
    {
        var project = new MoveProject
        {
            Host = HostKind.Railway, Id = "p", Name = "store",
            Services =
            [
                new MoveService { Key = "jobs", Name = "jobs", Role = ServiceRole.Worker, Code = new MoveCode("https://github.com/acme/store", null, "jobs") },
                new MoveService { Key = "api", Name = "api", Role = ServiceRole.Private, Code = new MoveCode("https://github.com/acme/store", null, "api") },
            ],
        };
        var steps = new FakeSteps { Answers = (id, _) => id == 1 ? new AppAnswer(true, null) : new AppAnswer(true, "http://api:8080", Inside: true) };
        var (mover, _, _) = Quick(steps);
        var job = mover.Start(new HostAccess(HostKind.Railway, Token), [project]);
        await job.Completion;

        var (worker, inside) = (job.Steps.Single(s => s.Text == "First deploy of jobs"), job.Steps.Single(s => s.Text == "First deploy of api"));
        Assert.Equal((MoveStepState.Done, "jobs is running: a worker has no address to open.", (MoveLink?)null), (worker.State, worker.Detail, worker.Link));
        Assert.Equal((MoveStepState.Done, "api came up: Gitberth's other apps reach it at http://api:8080.", (MoveLink?)null), (inside.State, inside.Detail, inside.Link));
    }

    [Fact]
    public void An_app_is_said_at_its_lan_address_and_asked_where_gitberth_reaches_it()
    {
        var app = new AppDefinition
        {
            Id = 1, Name = "inkwell", Slug = "inkwell", HealthCheckPath = "health",
            Ports = [new PortMapping { ContainerPort = 3000, HostPort = 3001, IsWeb = true }],
        };
        var lan = new Network.Address(Network.AddressKind.Lan, "http://192.168.50.10:3001", "http://192.168.50.10:3001", "http://192.168.50.10:3001", 3000, "tcp", true, null, 3001);
        var addresses = new Network.AppAddresses(1, [lan], 3000, true);

        // Gitberth in a container asks it by its name on its network, at its health path; it's said at its LAN address.
        Assert.Equal(("http://192.168.50.10:3001", "http://gb-inkwell:3000/health", false, true), MoveInService.AnswerAt(app, addresses, runningInContainer: true));
        // Run directly, it asks where the owner opens it; with no health path, at its root.
        app.HealthCheckPath = null;
        Assert.Equal(("http://192.168.50.10:3001", "http://192.168.50.10:3001/", false, true), MoveInService.AnswerAt(app, addresses, runningInContainer: false));
        // A private web app has no LAN address: it's said by its name, which only the other apps reach.
        var none = new Network.AppAddresses(1, [], 3000, true);
        Assert.Equal(("http://inkwell:3000", "http://gb-inkwell:3000/", true, true), MoveInService.AnswerAt(app, none, runningInContainer: true));
        app.Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true, Access = Network.PortAccess.Internal }];
        Assert.Equal(("http://inkwell:3000", (string?)null, true, true), MoveInService.AnswerAt(app, none, runningInContainer: false));
        // A port that never speaks HTTP (a moved Redis image's) is only connected to: no path to ask.
        app.HealthCheckPath = "/health";
        app.Ports = [new PortMapping { ContainerPort = 6379, IsWeb = true, Access = Network.PortAccess.Internal }];
        Assert.Equal(("http://inkwell:6379", "http://gb-inkwell:6379", true, false), MoveInService.AnswerAt(app, none, runningInContainer: true));
    }

    // ---- Each app's code, read for the review ----

    [Fact]
    public async Task An_apps_code_is_read_at_its_branch_and_folder_once_however_its_written_and_one_that_cant_be_read_says_why()
    {
        HostDriver neon = new("@neondatabase/serverless", "Neon's own driver");
        var steps = new FakeSteps { Drivers = (_, _, folder) => folder == "web" ? [neon] : null };
        var (mover, _, _) = Mover(steps);

        var shop = await mover.ReadCodeAsync(Shop().Services[0]);
        Assert.Equal((neon, (string?)null), (shop.Driver, shop.Why));
        // The worker's folder can't be read: nothing found, and why.
        var jobs = await mover.ReadCodeAsync(Shop().Services[1]);
        Assert.Equal((0, "git couldn't clone the repo: the network went away."), (jobs.Drivers.Count, jobs.Why));
        Assert.Equal(["https://github.com/acme/shop main web", "https://github.com/acme/shop.git main worker"], steps.CodeReads);
        // An image's app has no code to read.
        Assert.Same(AppCode.None, await mover.ReadCodeAsync(new MoveService { Key = "img", Name = "search", Code = new MoveCode(null, Image: "getmeili/meilisearch:v1.12") }));
        Assert.Equal(2, steps.CodeReads.Count);
        // The same code however it's written: read once by the page.
        Assert.Equal(MoveInService.CodeKey(Shop().Services[0]), MoveInService.CodeKey(new MoveService { Key = "x", Name = "x", Code = new MoveCode("https://github.com/Acme/shop.git/", " main ", "/web/") }));
        Assert.NotEqual(MoveInService.CodeKey(Shop().Services[0]), MoveInService.CodeKey(Shop().Services[1]));
    }

    // Waits for what the move does in the background, for 5 seconds at most.
    private static async Task Until(Func<bool> done)
    {
        for (var tries = 0; !done(); tries++)
        {
            Assert.True(tries < 500, "It didn't happen within 5 seconds.");
            await Task.Delay(10);
        }
    }

    /// <summary>The rest of Gitberth, as the mover sees it: every call written down in order, each able to fail.</summary>
    internal sealed class FakeSteps : IMoveSteps
    {
        private int _apps;

        public List<string> Calls { get; } = [];
        public List<GitAppRequest> Requests { get; } = [];
        /// <summary>The variables set on each app (by its ID) after it was made.</summary>
        public Dictionary<int, List<GitAppVariable>> Set { get; } = [];
        public string? ImportedFrom { get; private set; }
        /// <summary>The app by this name isn't made.</summary>
        public string? Refuse { get; init; }
        public ImportResult Import { get; init; } = new(true, "Imported 3 tables from db.oldhost.example.", []);
        public string? DomainsBlocked { get; init; }
        /// <summary>Making an app waits for it, when there's one: the test gets in before the move goes on.</summary>
        public TaskCompletionSource? Hold { get; init; }
        public string ScheduleZone => "UTC";

        private void Say(string call)
        {
            lock (Calls) Calls.Add(call);
        }

        /// <summary>The app by this name isn't made: making it throws this, as GitAppFactory would (git's own refusal, say).</summary>
        public (string Name, Exception Error)? Fails { get; init; }

        /// <summary>
        /// Reading a repo (its URL, and the token tried in place of the saved one, or null): null when Gitberth can read it,
        /// else what reading it throws. Every repo can be read, unless a test says otherwise.
        /// </summary>
        public Func<string, string?, Exception?> Reads { get; set; } = (_, _) => null;

        /// <summary>Each repo read: its URL, and whether a token typed was tried on it.</summary>
        public List<string> ReadCalls { get; } = [];

        /// <summary>The tokens saved as Settings saves them, by host, in order.</summary>
        public List<(GitHost Host, string Token)> Saved { get; } = [];

        /// <summary>Saving is refused with this said (GitHub turning the token away when asked who it is).</summary>
        public string? SaveRefused { get; set; }

        public Task<RepoRef> ReadRepoAsync(string url, string? token, CancellationToken ct)
        {
            lock (ReadCalls) ReadCalls.Add(token is null ? url : $"{url} with a token");
            if (Reads(url, token) is { } refused) throw refused;
            return RepoUrls.TryParse(url, GitLabRepoRef.DefaultInstance, out var repo, out var error) && repo is not null
                ? Task.FromResult(repo) : throw new GitAppException(error ?? "That isn't a repository's URL.");
        }

        public Task<TokenTried> SaveTokenAsync(GitHost host, string token, CancellationToken ct)
        {
            if (SaveRefused is { } why) return Task.FromResult(new TokenTried(false, why));
            Saved.Add((host, token));
            return Task.FromResult(new TokenTried(true, "Token saved for octocat"));
        }

        /// <summary>The repos the apps here already deploy from, by host: none unless a test says so.</summary>
        public Dictionary<GitHost, List<string>> Deployed { get; } = [];

        public Task<IReadOnlyList<string>> DeployedReposAsync(GitHost host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Deployed.TryGetValue(host, out var urls) ? urls : []);

        public async Task<GitAppMade> CreateAppAsync(GitAppRequest request, CancellationToken ct)
        {
            if (Hold is not null) await Hold.Task;
            Say($"create {request.Name}");
            Requests.Add(request);
            if (Fails is { } fails && request.Name == fails.Name) throw fails.Error;
            if (request.Name == Refuse) throw new GitAppException($"The repository has no branch {request.Branch}.", GitAppRefusal.NotFound);
            var id = ++_apps;
            return new GitAppMade(id, request.Name!, $"gb-{request.Name}", request.Name!, null, false, false,
                new Detection.DetectionResult { Title = "Next.js" }, []);
        }

        /// <summary>The image apps asked for, with where they came from.</summary>
        public List<(ServiceImage Service, MovedFrom From)> Images { get; } = [];
        /// <summary>The image app by this name isn't made, with this said.</summary>
        public (string Name, string Why)? RefuseImage { get; init; }

        public Task<ImageAppMade> CreateImageAppAsync(ServiceImage service, MovedFrom from, CancellationToken ct)
        {
            Say($"image {service.Name} {service.Image}");
            Images.Add((service, from));
            if (RefuseImage is { } refused && refused.Name == service.Name) throw new GitAppException(refused.Why);
            var id = ++_apps;
            return Task.FromResult(new ImageAppMade(id, service.Name, $"gb-{service.Name}", service.Name, $"Created gb-{service.Name} from {service.Image}, not started yet."));
        }

        public Task<string?> StartAsync(int appId, CancellationToken ct)
        {
            Say($"start {appId}");
            return Task.FromResult<string?>(null);
        }

        /// <summary>The shared variables saved, as they were.</summary>
        public List<SharedEdit> SharedEdits { get; } = [];

        public Task<int> SaveSharedAsync(SharedEdit edit, CancellationToken ct)
        {
            Say($"shared {edit.Key}");
            SharedEdits.Add(edit);
            return Task.FromResult(7);
        }

        public Task PickSharedAsync(string appKey, int variableId, CancellationToken ct)
        {
            Say($"pick TZ {appKey}");
            return Task.CompletedTask;
        }

        public Task<ReleaseSaved> SaveReleaseAsync(string appKey, string command, CancellationToken ct)
        {
            Say($"release {appKey} {command}");
            return Task.FromResult(new ReleaseSaved(true, "Saved."));
        }

        public Task<JobOutcome> AddScheduleAsync(string appKey, JobInput input, CancellationToken ct)
        {
            Say($"schedule {appKey} {input.Name} {input.Schedule} {input.Command}");
            Assert.Equal(CommandPlace.NewContainer, input.Place);
            return Task.FromResult(new JobOutcome(true, "Added.", 1));
        }

        /// <summary>Each database asked for, as it was.</summary>
        public List<DatabaseRequest> Databases { get; } = [];

        public Task<DatabaseDone> AddDatabaseAsync(string appKey, DatabaseRequest request, CancellationToken ct)
        {
            Say($"database {appKey} {request.Kind} {request.Variable}{(request.Server is { } server ? $" on {server}" : "")}");
            lock (Databases) Databases.Add(request);
            return Task.FromResult(DatabaseRefused is { } refused ? new DatabaseDone(false, refused)
                : new DatabaseDone(true, $"Added the database shop on {request.Server ?? "postgres"}. Its first deploy gets it.", 1, Databases.Count));
        }

        /// <summary>The database isn't made, with this said.</summary>
        public string? DatabaseRefused { get; init; }

        /// <summary>The new database's connection string, as Gitberth gives it (with the options it was made with): the last one asked for's.</summary>
        public Task<string?> ConnectionStringAsync(int appId, int databaseId, CancellationToken ct)
        {
            Say($"address {appId} {databaseId}");
            var options = Databases.ElementAtOrDefault(databaseId - 1)?.Options;
            var host = Databases.ElementAtOrDefault(databaseId - 1)?.Server ?? "postgres";
            return Task.FromResult<string?>(Databases.ElementAtOrDefault(databaseId - 1)?.Kind == DatabaseKind.Redis
                ? "redis://:new-pass-not-real@shop-redis:6379"
                : $"postgres://shop:new-pass-not-real@{host}:5432/shop{(options is { Length: > 0 } ? "?" + options : "")}");
        }

        /// <summary>The Postgres servers Gitberth can use, as Where lists them: none unless a test says so.</summary>
        public List<MoveServer> Servers { get; } = [];

        public Task<IReadOnlyList<MoveServer>> ServersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MoveServer>>([.. Servers]);

        /// <summary>A new Postgres server isn't set up, with this said.</summary>
        public string? NewServerRefused { get; init; }

        public Task<ServerMade> NewServerAsync(CancellationToken ct)
        {
            Say("new server");
            return Task.FromResult(NewServerRefused is { } why ? new ServerMade(null, why) : new ServerMade("postgres-2"));
        }

        /// <summary>A source's version (180001), by its connection string, as a server here would ask it: none unless a test says so.</summary>
        public Func<string, int?> SourceVersions { get; set; } = _ => null;

        /// <summary>Each connection string asked its version.</summary>
        public List<string> VersionAsks { get; } = [];

        public Task<int?> SourceVersionAsync(string url, CancellationToken ct)
        {
            lock (VersionAsks) VersionAsks.Add(url);
            return Task.FromResult(SourceVersions(url));
        }

        /// <summary>The repos' own variables on their hosts, by owner/repo: none unless a test says so.</summary>
        public Dictionary<string, List<string>> RepoNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<string>> RepoVariablesAsync(RepoRef repo, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(RepoNames.TryGetValue(repo.FullName, out var names) ? names : []);

        /// <summary>What a driver's stand-in answers: none, unless a test says so.</summary>
        public Func<StandInAsk, IReadOnlyList<GitAppVariable>> StandIn { get; set; } = _ => [];

        /// <summary>Each app the stand-in was asked about.</summary>
        public List<StandInAsk> StandInAsks { get; } = [];

        public Task<IReadOnlyList<GitAppVariable>> StandInAsync(StandInAsk ask, CancellationToken ct)
        {
            lock (StandInAsks) StandInAsks.Add(ask);
            return Task.FromResult(StandIn(ask));
        }

        public Task<ImportResult> ImportAsync(int appId, int databaseId, string sourceUrl, CancellationToken ct)
        {
            Say($"import {appId} {databaseId}");
            ImportedFrom = sourceUrl;
            return Task.FromResult(Import);
        }

        public Task SetVariablesAsync(int appId, IReadOnlyList<GitAppVariable> variables, CancellationToken ct)
        {
            Say($"set {appId} {string.Join(',', variables.Select(v => v.Key))}");
            Set[appId] = [.. variables];
            return Task.CompletedTask;
        }

        public Task<string?> DomainsBlockedAsync(CancellationToken ct) => Task.FromResult(DomainsBlocked);

        public Task<string?> AddDomainAsync(int appId, string hostname, CancellationToken ct)
        {
            Say($"domain {appId} {hostname}");
            return Task.FromResult<string?>(null);
        }

        public Task<string?> RedirectAsync(int appId, string hostname, CancellationToken ct)
        {
            Say($"redirect {appId} {hostname}");
            return Task.FromResult<string?>(null);
        }

        public Task<string?> SetMainDomainAsync(int appId, string hostname, CancellationToken ct)
        {
            Say($"main {appId} {hostname}");
            return Task.FromResult<string?>(null);
        }

        public Task<int> DeployAsync(int appId, CancellationToken ct)
        {
            Say($"deploy {appId}");
            return Task.FromResult(40 + appId);
        }

        /// <summary>
        /// Each deploy's states as the move asks for them, in turn, the last one staying (by the deploy's number: 40 + the
        /// app's ID); a deploy that isn't here has succeeded.
        /// </summary>
        public Dictionary<int, Queue<DeployNow>> Deploys { get; } = [];

        /// <summary>How many times each deploy was asked about.</summary>
        public Dictionary<int, int> DeployAsks { get; } = [];

        public Task<DeployNow?> DeploymentAsync(int deploymentId, CancellationToken ct)
        {
            lock (Deploys)
            {
                DeployAsks[deploymentId] = DeployAsks.GetValueOrDefault(deploymentId) + 1;
                if (!Deploys.TryGetValue(deploymentId, out var states)) return Task.FromResult<DeployNow?>(new DeployNow(DeployStatus.Succeeded));
                return Task.FromResult<DeployNow?>(states.Count > 1 ? states.Dequeue() : states.Peek());
            }
        }

        /// <summary>The LAN address an app answers at here: 192.168.50.10, at port 3000 and its ID.</summary>
        public static string Lan(int appId) => $"http://192.168.50.10:{3000 + appId}";

        /// <summary>How an app answers when it's asked (its ID, and how many times it was asked before): at its LAN address, unless a test says otherwise.</summary>
        public Func<int, int, AppAnswer> Answers { get; set; } = (id, _) => new AppAnswer(true, Lan(id));

        /// <summary>Each app asked whether it answers, by its ID, in order; and the address the page was opened at, each time.</summary>
        public List<(int App, string? BaseUri)> Asked { get; } = [];

        /// <summary>The sites address a moved web app gets once it answers: none (Sites has no domain), unless a test says so.</summary>
        public Func<int, string?> SitesAddress { get; set; } = _ => null;

        /// <summary>The apps given a sites address, by ID, in order.</summary>
        public List<int> SitesAsked { get; } = [];

        public Task<string?> SitesAddressAsync(int appId, string appName, CancellationToken ct)
        {
            lock (SitesAsked) SitesAsked.Add(appId);
            return Task.FromResult(SitesAddress(appId));
        }

        public Task<AppAnswer> AnswerAsync(int appId, string? baseUri, CancellationToken ct)
        {
            int before;
            lock (Asked)
            {
                before = Asked.Count(a => a.App == appId);
                Asked.Add((appId, baseUri));
            }
            return Task.FromResult(Answers(appId, before));
        }

        /// <summary>The drivers each app's code uses, by its repo, branch and folder as asked; none, unless a test says otherwise. Null: reading it fails.</summary>
        public Func<string, string?, string?, IReadOnlyList<HostDriver>?> Drivers { get; set; } = (_, _, _) => [];

        /// <summary>Whether each app's code has a Dockerfile of its own, by its repo, branch and folder as asked; none has, unless a test says otherwise.</summary>
        public Func<string, string?, string?, bool> OwnDockerfile { get; set; } = (_, _, _) => false;

        /// <summary>Each app's code read: its repo, branch and folder.</summary>
        public List<string> CodeReads { get; } = [];

        public Task<AppCode> CodeAsync(string url, string? branch, string? folder, CancellationToken ct)
        {
            lock (CodeReads) CodeReads.Add($"{url} {branch ?? "-"} {folder ?? "-"}");
            return Drivers(url, branch, folder) is { } drivers
                ? Task.FromResult(new AppCode(drivers, OwnDockerfile: OwnDockerfile(url, branch, folder)))
                : throw new GitException("git couldn't clone the repo: the network went away.");
        }
    }
}
