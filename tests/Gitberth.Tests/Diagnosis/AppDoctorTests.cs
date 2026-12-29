using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Diagnosis;
using Gitberth.Docker;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.Diagnosis;

/// <summary>
/// What's wrong with an app, from its last deploy's log, its container's output or its settings; and what each fix changes
/// before the one deploy it starts. The deploys here only wait in the queue: nothing is built.
/// </summary>
public sealed class AppDoctorTests
{
    private static readonly string[] CantWrite =
    [
        "12:00:05 ==> Building gitberth/orb:3f9c2a1",
        "12:00:40 ==> Starting the new container",
        "12:00:40 docker run -d --name gb-orb \\",
        "12:00:40   -e Files__Folder=/data/files \\",
        "12:00:40   gitberth/orb:3f9c2a1",
        "12:00:43 ==> Last output from the new container:",
        "12:00:43   Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.",
        "12:00:43    ---> System.IO.IOException: Permission denied",
    ];

    // The app's own output as it stopped, after a build that worked.
    private static string[] Started(params string[] output) =>
        ["12:00:05 ==> Building gitberth/orb:3f9c2a1", "12:00:40 ==> Starting the new container", "12:00:43 ==> Last output from the new container:", .. output.Select(o => "12:00:43   " + o)];

    private static string[] Building(params string[] output) => ["12:00:05 ==> Building gitberth/orb:3f9c2a1", "12:00:05 #8 [4/6] RUN npm run build", .. output.Select(o => "12:00:06 #8 2.100 " + o),
        "12:00:06 #8 ERROR: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1"];

    private const string Exited = "The new container exited (code 1).";

    // Gitberth's, with the free host ports as it knows them: the rig's own apps service has no map of them.
    private static AppDoctor Doctor(PageRig page) =>
        ActivatorUtilities.CreateInstance<AppDoctor>(page.Services, ActivatorUtilities.CreateInstance<Gitberth.Services.AppService>(page.Services));

    private static async Task<int> DeployAsync(PageRig page, int appId, string? error, string[] log, DeployStatus status = DeployStatus.Failed, string? image = null)
    {
        var dep = new Deployment
        {
            AppId = appId, Status = status, Trigger = DeployTrigger.Manual, Error = error, ImageTag = image,
            QueuedAt = DateTime.UtcNow.AddMinutes(-3), StartedAt = DateTime.UtcNow.AddMinutes(-3), FinishedAt = DateTime.UtcNow.AddMinutes(-2),
        };
        await page.Rig.AddAsync(dep);
        Directory.CreateDirectory(page.Rig.Options.LogsDir);
        await File.WriteAllLinesAsync(DeployPaths.LogFile(page.Rig.Options, dep.Id), log);
        return dep.Id;
    }

    private static Task SetAsync(PageRig page, string key, string value, bool secret = false) =>
        page.Rig.AddAsync(new EnvVar { AppId = page.Rig.OrbId, Key = key, ProtectedValue = page.Rig.Protector.Protect(value), IsSecret = secret });

    private static async Task<AppDefinition> OrbAsync(PageRig page)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Apps.AsNoTracking().Include(a => a.EnvVars).Include(a => a.Volumes).Include(a => a.Ports).AsSplitQuery().SingleAsync(a => a.Id == page.Rig.OrbId);
    }

    // Its deploys but the ones the test made.
    private static async Task<List<Deployment>> NewDeploysAsync(PageRig page, params int[] but)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Deployments.AsNoTracking().Where(d => d.AppId == page.Rig.OrbId && !but.Contains(d.Id)).ToListAsync();
    }

    private static async Task ChangeAsync(PageRig page, Action<AppDefinition> change)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        change(await db.Apps.Include(a => a.Ports).SingleAsync(a => a.Id == page.Rig.OrbId));
        await db.SaveChangesAsync();
    }

    private static string? Value(PageRig page, AppDefinition app, string key) =>
        app.EnvVars.SingleOrDefault(v => v.Key == key) is { } v ? page.Rig.Protector.Unprotect(v.ProtectedValue) : null;

    // docker's own answers for a few commands, the rig's for the rest.
    private static void Docker(PageRig page, Func<string, string?> answers) =>
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => answers(string.Join(' ', args)) is { } said ? Task.FromResult(new ProcessResult(0, said, "")) : page.Rig.Engine.RunAsync(args, options, ct),
        });

    // One failed deploy, fixed whole: every finding with a fix, and what the app has after it. One deploy, whatever was changed.
    private static async Task<AppDefinition> FixedAsync(PageRig page, string error, string[] log, string id, Dictionary<string, string>? answers = null)
    {
        var failed = await DeployAsync(page, page.Rig.OrbId, error, log);
        var found = await Doctor(page).OfDeployAsync(failed);
        Assert.Contains(found!.Findings, f => f.Id == id && f.Fix is not null);

        var done = await Doctor(page).FixAsync(found.Key, failed, [id], answers);

        Assert.True(done.Ok, done.Message);
        var next = Assert.Single(await NewDeploysAsync(page, failed), d => d.Status == DeployStatus.Queued);
        Assert.Equal((next.Id, page.Rig.OrbId), (done.DeploymentId, done.AppId));
        return await OrbAsync(page);
    }

    // ---- What's wrong ----

    [Fact]
    public async Task A_folder_it_cant_write_to_gets_a_volume_and_one_deploy()
    {
        await using var page = new PageRig();
        await SetAsync(page, "Files__Folder", "/data/files");
        var failed = await DeployAsync(page, page.Rig.OrbId, Exited, CantWrite);

        var found = await Doctor(page).OfDeployAsync(failed);

        Assert.Equal(("gb-orb", failed, $"Read from deploy #{failed}'s log", null), (found!.Key, found.DeploymentId, found.Source, found.Note));
        var finding = Assert.Single(found.Findings);
        Assert.Equal(("folder:/data", "It can't write to /data"), (finding.Id, finding.Title));
        Assert.Equal("Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.", finding.Line);
        // The app's own page says the same, while that deploy is its last.
        Assert.Equal(["folder:/data"], (await Doctor(page).OfAppAsync("gb-orb"))!.Findings.Select(f => f.Id));

        var done = await Doctor(page).FixAsync(found.Key, failed, [finding.Id]);

        Assert.True(done.Ok, done.Message);
        Assert.Equal("Fixed: it can't write to /data. orb is being deployed again.", done.Message);
        var app = await OrbAsync(page);
        Assert.Equal([("data", "/data", false)], app.Volumes.Select(v => (v.Source, v.Target, v.ReadOnly)));
        Assert.Equal(done.DeploymentId, Assert.Single(await NewDeploysAsync(page, failed)).Id);
        Assert.Equal("/data/files", Value(page, app, "Files__Folder"));

        // Once another deploy came, the old one's page only tells: and while that one runs, the app's page waits for it.
        var then = await Doctor(page).OfDeployAsync(failed);
        Assert.Null(Assert.Single(then!.Findings).Fix);
        Assert.Equal(("It had no volume there. It has one now.", "There's nothing left to do about it: the deploys after this one have it."), (then.Findings[0].What, then.Findings[0].How));
        Assert.Equal($"Deploy #{done.DeploymentId} came after this one, so this is how it was then.", then.Note);
        Assert.False((await Doctor(page).OfAppAsync("gb-orb"))!.Any);
        Assert.Equal(then.Note, (await Doctor(page).FixAsync(found.Key, failed, [finding.Id])).Message);
        Assert.Single(await NewDeploysAsync(page, failed));
    }

    [Theory]
    [InlineData(DeployStatus.Succeeded)]
    [InlineData(DeployStatus.Building)]
    [InlineData(DeployStatus.Cancelled)]
    [InlineData(DeployStatus.RollingOut)]
    public async Task Only_a_deploy_that_failed_has_something_wrong(DeployStatus status)
    {
        await using var page = new PageRig();
        var deploy = await DeployAsync(page, page.Rig.OrbId, null, CantWrite, status);

        Assert.Null(await Doctor(page).OfDeployAsync(deploy));
        Assert.False((await Doctor(page).OfAppAsync("gb-orb"))!.Any);
        Assert.False((await Doctor(page).FixAsync("gb-orb", deploy, ["folder:/data"])).Ok);
    }

    [Fact]
    public async Task What_isnt_there_has_nothing_to_say()
    {
        await using var page = new PageRig();

        Assert.Null(await Doctor(page).OfDeployAsync(9999));
        Assert.Null(await Doctor(page).OfAppAsync("nothing-here"));
        // Gitberth's own container is its Compose file's.
        Assert.Null(await Doctor(page).OfAppAsync("gitberth"));
        Assert.Equal("There's nothing to fix for gb-orb.", (await Doctor(page).FixAsync("gb-orb", 9999, ["log"])).Message);
    }

    [Fact]
    public async Task A_deploy_whose_log_is_gone_still_has_its_error()
    {
        await using var page = new PageRig();
        var failed = await DeployAsync(page, page.Rig.OrbId, "The new container ran out of memory. Raise its memory limit.", []);
        File.Delete(DeployPaths.LogFile(page.Rig.Options, failed));

        Assert.Equal("The new container ran out of memory. Raise its memory limit.", Assert.Single((await Doctor(page).OfDeployAsync(failed))!.Findings).Line);
    }

    [Fact]
    public async Task A_previews_and_a_compose_apps_are_told_and_changed_elsewhere()
    {
        await using var page = new PageRig();
        var preview = await page.Rig.AddAsync(new AppDefinition { Name = "orb-pr-1", Slug = "orb-pr-1", Owner = "acme", Repo = "orb", ParentAppId = page.Rig.OrbId });
        var compose = await page.Rig.AddAsync(new AppDefinition { Name = "stack", Slug = "stack", Owner = "acme", Repo = "stack", ComposeFile = "compose.yaml", Source = AppSource.Compose });

        foreach (var (app, note) in new[] { (preview, "It's a preview: its settings are its app's, so they're changed there."), (compose, "Its services are set in its Compose file, so they're changed there.") })
        {
            var failed = await DeployAsync(page, app, Exited, CantWrite);
            var found = await Doctor(page).OfDeployAsync(failed);
            Assert.Equal(note, found!.Note);
            Assert.Null(Assert.Single(found.Findings).Fix);
            Assert.Equal((false, note), (await Doctor(page).FixAsync(found.Key, failed, ["folder:/data"])) is var no ? (no.Ok, no.Message) : default);
        }
    }

    // ---- Each fix ----

    [Fact]
    public async Task Everything_at_once_is_one_deploy()
    {
        await using var page = new PageRig();
        await ChangeAsync(page, a => a.MemoryLimitMb = 128);
        var failed = await DeployAsync(page, page.Rig.OrbId, "The new container ran out of memory. Raise its memory limit.",
            Started("Access to the path '/data/files' is denied.", "JWT_SECRET is not set", "STRIPE_API_KEY is required", "SMTP_HOST is required"));
        var found = await Doctor(page).OfDeployAsync(failed);
        Assert.Equal(["folder:/data/files", "secrets", "settings", "memory"], found!.Findings.Select(f => f.Id));

        // What only a person knows is asked for first, and nothing is changed until it's there.
        var ids = found.Findings.Select(f => f.Id).ToList();
        Assert.Equal("Type a value for STRIPE_API_KEY first.", (await Doctor(page).FixAsync(found.Key, failed, ids)).Message);
        Assert.Equal("Type a value for SMTP_HOST first.", (await Doctor(page).FixAsync(found.Key, failed, ids, new Dictionary<string, string> { ["STRIPE_API_KEY"] = "sk_1", ["SMTP_HOST"] = "  " })).Message);
        Assert.Empty((await OrbAsync(page)).Volumes);

        var done = await Doctor(page).FixAsync(found.Key, failed, ids, new Dictionary<string, string> { ["STRIPE_API_KEY"] = " sk_1 ", ["SMTP_HOST"] = "mail.example.net", ["OTHER"] = "never asked for" });

        Assert.True(done.Ok, done.Message);
        Assert.DoesNotContain("sk_1", done.Message);
        var app = await OrbAsync(page);
        Assert.Equal(["/data/files"], app.Volumes.Select(v => v.Target));
        Assert.Equal(512, app.MemoryLimitMb);
        Assert.Equal(["JWT_SECRET", "SMTP_HOST", "STRIPE_API_KEY"], app.EnvVars.Select(v => v.Key).Order());
        Assert.Equal(["JWT_SECRET", "STRIPE_API_KEY"], app.EnvVars.Where(v => v.IsSecret).Select(v => v.Key).Order());
        Assert.Equal(("sk_1", "mail.example.net"), (Value(page, app, "STRIPE_API_KEY"), Value(page, app, "SMTP_HOST")));
        Assert.Matches("^[0-9a-f]{64}$", Value(page, app, "JWT_SECRET"));
        Assert.Single(await NewDeploysAsync(page, failed));
    }

    [Fact]
    public async Task Its_own_address_is_its_main_domain()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "www.orb.example.net" });
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.net", Main = true });

        var app = await FixedAsync(page, Exited, Started("Missing required environment variable: APP_URL"), "address:APP_URL");

        Assert.Equal("https://orb.example.net", Value(page, app, "APP_URL"));
    }

    [Fact]
    public async Task A_value_thats_there_is_changed_where_it_is_and_a_previews_is_left()
    {
        await using var page = new PageRig();
        await SetAsync(page, "AUTH_SECRET", "changeme", secret: true);
        await page.Rig.AddAsync(new EnvVar { AppId = page.Rig.OrbId, Key = "AUTH_SECRET", ProtectedValue = page.Rig.Protector.Protect("for previews"), IsSecret = true, Scope = EnvScope.Preview });

        var app = await FixedAsync(page, Exited, Started("Error: it broke"), "example:AUTH_SECRET");

        Assert.Equal(2, app.EnvVars.Count);
        Assert.Equal("for previews", page.Rig.Protector.Unprotect(app.EnvVars.Single(v => v.Scope == EnvScope.Preview).ProtectedValue));
        Assert.Matches("^[0-9a-f]{64}$", page.Rig.Protector.Unprotect(app.EnvVars.Single(v => v.Scope == EnvScope.All).ProtectedValue));
    }

    [Fact]
    public async Task A_variable_the_build_lacks_is_passed_to_it()
    {
        await using var page = new PageRig();
        await SetAsync(page, "CMS_TOKEN", "t-1", secret: true);

        var app = await FixedAsync(page, "The build failed.", Building("Error: CMS_TOKEN is not set"), "build-variables");

        var variable = Assert.Single(app.EnvVars);
        Assert.Equal(("t-1", true, true), (Value(page, app, "CMS_TOKEN"), variable.IsSecret, variable.BuildTime));
    }

    [Fact]
    public async Task What_the_build_must_not_have_is_kept_from_it()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new EnvVar { AppId = page.Rig.OrbId, Key = "NODE_ENV", ProtectedValue = page.Rig.Protector.Protect("production"), BuildTime = true });

        var app = await FixedAsync(page, "The build failed.", Building("sh: 1: tsc: not found"), "no-command");

        // The running app keeps it.
        var variable = Assert.Single(app.EnvVars);
        Assert.Equal(("production", false), (Value(page, app, "NODE_ENV"), variable.BuildTime));
    }

    [Theory]
    [InlineData("Error: JWT_SECRET is not set", "secrets", "JWT_SECRET", true)]
    [InlineData("Error: SMTP_HOST is not set", "settings", "SMTP_HOST", false)]
    public async Task What_a_build_asked_for_is_there_at_its_next_one(string line, string id, string key, bool secret)
    {
        await using var page = new PageRig();

        var app = await FixedAsync(page, "The build failed.", Building(line), id, new Dictionary<string, string> { ["SMTP_HOST"] = "mail.example.net" });

        var variable = Assert.Single(app.EnvVars);
        Assert.Equal((key, secret, true), (variable.Key, variable.IsSecret, variable.BuildTime));
    }

    [Fact]
    public async Task A_read_only_container_is_opened_when_nothing_else_helps()
    {
        await using var page = new PageRig();
        await ChangeAsync(page, a => a.RuntimeExtras = GitExtras.Write(new GitExtras { ReadOnlyRootfs = true, Init = true }));

        var app = await FixedAsync(page, Exited, Started("Error: EROFS: read-only file system, open '/app/cache.json'"), "readonly:/");

        // The rest of its settings stay.
        Assert.Equal((null, true), GitExtras.Parse(app.RuntimeExtras) is var x ? (x!.ReadOnlyRootfs, x.Init) : default);
        Assert.Empty(app.Volumes);
    }

    [Fact]
    public async Task Whoever_builds_it_gets_a_fix_that_reaches_the_build()
    {
        const string NoGit = "npm error syscall spawn git";

        // Railpack, by a variable of its own.
        await using (var page = new PageRig())
        {
            await ChangeAsync(page, a => a.DetectedKind = "Railpack");
            var app = await FixedAsync(page, "The build failed.", Building(NoGit), "no-git");
            var variable = Assert.Single(app.EnvVars);
            Assert.Equal(("RAILPACK_BUILD_APT_PACKAGES", "git ca-certificates", true, false), (variable.Key, Value(page, app, variable.Key), variable.BuildTime, variable.IsSecret));
        }
        // A Dockerfile of its own: the repo's, one kept in Gitberth, and one the log names whatever was found the last time.
        foreach (var (change, log) in new (Action<AppDefinition> Change, string[] Log)[]
        {
            (a => a.DetectedKind = "Dockerfile", Building(NoGit)),
            (a => a.DockerfileMode = DockerfileMode.Custom, Building(NoGit)),
            (a => a.DetectedKind = "NextJs", ["12:00:04 ==> Using the repo's Dockerfile", .. Building(NoGit)]),
        })
        {
            await using var page = new PageRig();
            await ChangeAsync(page, change);
            var finding = Assert.Single((await Doctor(page).OfDeployAsync(await DeployAsync(page, page.Rig.OrbId, "The build failed.", log)))!.Findings);
            Assert.Null(finding.Fix);
            Assert.Contains("RUN apk add", finding.How);
        }
    }

    [Fact]
    public async Task An_uploaded_app_is_told_to_upload_its_folder_again()
    {
        await using var page = new PageRig();
        await ChangeAsync(page, a => a.Source = AppSource.Upload);

        var found = await Doctor(page).OfDeployAsync(await DeployAsync(page, page.Rig.OrbId, "The build failed.", Building("src/index.ts(1,7): error TS2322: Type 'string' is not assignable to type 'number'.")));

        Assert.Equal("Correct it and upload the folder again.", Assert.Single(found!.Findings).How);
    }

    [Fact]
    public async Task The_build_settings_follow_the_log()
    {
        await using (var page = new PageRig())
        {
            var app = await FixedAsync(page, "The build failed.", Building("ERR_PNPM_OUTDATED_LOCKFILE  Cannot install with \"frozen-lockfile\""), "lockfile");
            Assert.Equal("pnpm install --no-frozen-lockfile", BuildSettings.FromJson(app.BuildSettings)!.InstallCommand);
        }
        await using (var page = new PageRig())
        {
            var app = await FixedAsync(page, "The build failed.", Building("You are using Node.js 18.20.4. For Next.js, Node.js version \">=20.9.0\" is required."), "node-version");
            Assert.Matches("^2[0-9]$", BuildSettings.FromJson(app.BuildSettings)!.NodeVersion);
        }
    }

    [Fact]
    public async Task A_health_url_that_isnt_there_is_taken_away()
    {
        await using var page = new PageRig();
        await ChangeAsync(page, a => a.HealthCheckPath = "/healthz");

        var app = await FixedAsync(page, "Health check failed for http://172.21.0.5:80/healthz: HTTP 404", Started("Listening"), "health-url");

        Assert.Null(app.HealthCheckPath);
    }

    [Fact]
    public async Task Its_web_port_is_the_one_it_listens_on()
    {
        await using var page = new PageRig();

        var app = await FixedAsync(page, "The new container didn't open port 80 in 60 s.", Started("Server listening on http://0.0.0.0:4000"), "web-port");

        // On the same host port: whoever has its address still finds it.
        Assert.Equal((4000, 3000, true), Assert.Single(app.Ports) is var p ? (p.ContainerPort, p.HostPort, p.IsWeb) : default);
    }

    [Fact]
    public async Task A_taken_host_port_is_changed_for_a_free_one()
    {
        await using var page = new PageRig();

        var app = await FixedAsync(page, "Docker couldn't start the new container: Bind for 0.0.0.0:3000 failed: port is already allocated.", Started(), "port-taken");

        var port = Assert.Single(app.Ports);
        Assert.Equal(80, port.ContainerPort);
        // 3001 is Kanban's, and others are CT 101's.
        Assert.True(port.HostPort > 3001, $"It got {port.HostPort}.");
        Assert.DoesNotContain(page.Rig.Engine.Commands, c => c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_tables_command_runs_before_each_version()
    {
        await using var page = new PageRig();

        var app = await FixedAsync(page, Exited, Started("PrismaClientKnownRequestError: The table `public.User` does not exist in the current database."), "migrate");

        Assert.Equal("npx prisma migrate deploy", app.ReleaseCommand);
    }

    [Fact]
    public async Task A_database_is_made_first_and_taken_by_the_same_deploy()
    {
        await using var page = new PageRig();
        // A Redis that answers as soon as it's started.
        page.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<DatabaseService>(sp, TestEngines.Home(api: page.Rig.Api, cli: new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("redis-cli") ? Task.FromResult(new ProcessResult(0, "PONG\n", "")) : page.Rig.Engine.RunAsync(args, options, ct),
        })));

        var app = await FixedAsync(page, Exited, Started("REDIS_URL is not set"), "database:REDIS_URL");

        var redis = Assert.Single(await page.Rig.Databases.RowsAsync(app.Id));
        Assert.Equal((DatabaseKind.Redis, "REDIS_URL"), (redis.Kind, redis.Variable));
        // One that can't be made changes nothing and deploys nothing.
        var again = await DeployAsync(page, page.Rig.KanbanId, Exited, Started("REDIS_URL is not set"));
        page.Rig.Engine.Failing["run"] = "docker: no space left on device";
        var done = await Doctor(page).FixAsync("gb-kanban", again, ["database:REDIS_URL"]);
        Assert.False(done.Ok);
        Assert.Contains("no space left on device", done.Message);
        Assert.Null(done.DeploymentId);
    }

    [Fact]
    public async Task A_volume_of_another_users_is_given_to_the_one_it_runs_as_now()
    {
        await using var page = new PageRig();
        using var docker = new BackupHost();
        docker.Engine.AddImage("sha256:orb", "gitberth/orb:3f9c2a1")["Config"]!["User"] = "1654:1654";
        var given = new List<string>();
        docker.Engine.Exec = (_, command, _, _) =>
        {
            given.Add(string.Join(' ', command.Skip(4)));
            return Task.FromResult<ExecResult?>(new ExecResult(0, ""));
        };
        page.Services.AddSingleton(TestEngines.Home(api: page.Rig.Api, cli: page.Rig.Cli, backup: docker.Engine));
        await page.Rig.AddAsync(new VolumeMount { AppId = page.Rig.OrbId, Source = "data", Target = "/data" });
        await page.Rig.AddAsync(new VolumeMount { AppId = page.Rig.OrbId, Source = "mail", Target = "/mail" });
        // The image that failed is the newest build's: the one that runs is older, and may be another user's.
        await DeployAsync(page, page.Rig.OrbId, null, [], DeployStatus.Cancelled, image: "gitberth/orb:3f9c2a1");

        await FixedAsync(page, Exited, Started("Access to the path '/data/shop.db' is denied."), "volume:/data");

        // Only that one, with what's in it.
        Assert.Equal(["1654:1654 /v/0"], given);
        Assert.Equal(["gb-orb-data:/v/0"], docker.Engine.Made.SelectMany(m => (m["HostConfig"]!["Binds"] as JsonArray)!).Select(b => (string)b!));
    }

    // ---- Who may ----

    [Fact]
    public async Task A_viewer_reads_whats_wrong_and_a_developer_fixes_it()
    {
        await using var page = new PageRig();
        var failed = await DeployAsync(page, page.Rig.OrbId, Exited, CantWrite);
        var broken = await DeployAsync(page, page.Rig.KanbanId, "The build failed.", Building("npm error network read ECONNRESET"));
        using (Rights.Begin(new Who(8, "vic", UserRole.Viewer)))
        {
            Assert.True((await Doctor(page).OfDeployAsync(failed))!.Any);
            await Assert.ThrowsAsync<RightsException>(() => Doctor(page).FixAsync("gb-orb", failed, ["folder:/data"]));
            // Not even as it is.
            await Assert.ThrowsAsync<RightsException>(() => Doctor(page).FixAsync("gb-kanban", broken, ["download"]));
            await Assert.ThrowsAsync<RightsException>(() => Doctor(page).IgnoreAsync("gb-orb", "address:APP_URL"));
        }
        Assert.Empty((await OrbAsync(page)).Volumes);
        Assert.Empty(await NewDeploysAsync(page, failed));

        using (Rights.Begin(new Who(7, "dana", UserRole.Developer)))
        {
            Assert.Equal("That isn't wrong any more, or Gitberth can't fix it: look again.", (await Doctor(page).FixAsync("gb-orb", failed, ["nonsense"])).Message);
            Assert.True((await Doctor(page).FixAsync("gb-orb", failed, ["folder:/data"])).Ok);
            Assert.True((await Doctor(page).FixAsync("gb-kanban", broken, ["download"])) is { Ok: true, DeploymentId: not null });
        }
    }

    // ---- An app that runs ----

    [Fact]
    public async Task A_running_app_gets_advice_from_its_settings_and_files_which_can_be_put_away()
    {
        await using var page = new PageRig();
        Docker(page, line => line == "diff gb-orb" ? "C /app\nA /app/data\nA /app/data/shop.db\nA /tmp/x\n" : null);
        await SetAsync(page, "APP_URL", "https://your-address");
        await DeployAsync(page, page.Rig.OrbId, null, [], DeployStatus.Succeeded);

        var found = await Doctor(page).OfAppAsync("gb-orb");

        Assert.False(found!.Broken);
        Assert.Equal((null, "Read from its settings and its files", null), (found.DeploymentId, found.Source, found.Note));
        Assert.Equal(["address:APP_URL", "data:/app/data"], found.Findings.Select(f => f.Id));

        await Doctor(page).IgnoreAsync("gb-orb", "address:APP_URL");
        Assert.Equal(["data:/app/data"], (await Doctor(page).OfAppAsync("gb-orb"))!.Findings.Select(f => f.Id));

        var done = await Doctor(page).FixAsync("gb-orb", null, ["data:/app/data"]);
        Assert.True(done.Ok, done.Message);
        Assert.Equal([("data", "/app/data")], (await OrbAsync(page)).Volumes.Select(v => (v.Source, v.Target)));
    }

    [Fact]
    public async Task Advice_put_away_stays_so_when_the_setting_cant_be_read()
    {
        await using var page = new PageRig();
        await SetAsync(page, "APP_URL", "https://your-address");
        await page.Rig.Settings.SetAsync(Gitberth.Services.SettingKeys.IgnoredAdvice, "not json");
        Assert.True((await Doctor(page).OfAppAsync("gb-orb"))!.Any);

        await Doctor(page).IgnoreAsync("gb-orb", "address:APP_URL");
        Assert.False((await Doctor(page).OfAppAsync("gb-orb"))!.Any);
    }

    // ---- A container that doesn't stay up ----

    [Fact]
    public async Task A_container_that_crashed_is_read_from_its_own_output()
    {
        await using var page = new PageRig();
        Docker(page, line => line == "logs --tail 200 sample-index" ? "starting\nError: STRIPE_API_KEY is required\n" : null);
        page.Rig.Engine.SetExited("sample-index", 1, DateTime.UtcNow.AddMinutes(-1), policy: "no");

        var found = await Doctor(page).OfAppAsync("sample-index");

        Assert.Equal((null, "Read from its container's output", true), (found!.DeploymentId, found.Source, found.Broken));
        var finding = Assert.Single(found.Findings);
        Assert.Equal(("settings", "Error: STRIPE_API_KEY is required", "Save and start again"), (finding.Id, finding.Line, finding.Fix!.Label));
        Assert.EndsWith("then starts sample-index again with it.", finding.Fix.Does);

        // What Docker says when the container can't be made again is what the person reads (the rig's refuses every change).
        var done = await Doctor(page).FixAsync("sample-index", null, ["settings"], new Dictionary<string, string> { ["STRIPE_API_KEY"] = "sk_1" });
        Assert.False(done.Ok);
        Assert.Contains("refused: the tests never change a container", done.Message);
    }

    [Theory]
    [InlineData(127, false, "OCI runtime create failed: exec: \"serve\": executable file not found in $PATH", "no-command")]
    [InlineData(128, false, "driver failed programming external connectivity: Bind for 0.0.0.0:8085 failed: port is already allocated", "port-taken")]
    [InlineData(137, true, "", "memory")]
    public async Task Why_docker_couldnt_start_it_or_stopped_it_is_read_too(int code, bool oom, string error, string id)
    {
        await using var page = new PageRig();
        page.Rig.Engine.SetExited("sample-index", code, DateTime.UtcNow.AddMinutes(-1), oom, error, policy: "no");
        if (id == "port-taken") page.Rig.Engine.Inspect("sample-index")["HostConfig"]!["PortBindings"] = new JsonObject { ["80/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = "", ["HostPort"] = "8085" }) };

        Assert.Equal([id], (await Doctor(page).OfAppAsync("sample-index"))!.Findings.Select(f => f.Id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(143)]
    public async Task One_that_was_stopped_has_nothing_wrong(int code)
    {
        await using var page = new PageRig();
        page.Rig.Engine.SetExited("sample-index", code, DateTime.UtcNow.AddMinutes(-1), policy: "no");

        Assert.False((await Doctor(page).OfAppAsync("sample-index"))!.Any);
    }

    // ---- Secrets it makes up ----

    [Fact]
    public void A_secret_is_random_and_written_as_what_reads_it_expects()
    {
        Assert.Matches("^[0-9a-f]{64}$", AppDoctor.NewSecret(SecretShape.Hex));
        Assert.Matches("^[0-9a-f]{128}$", AppDoctor.NewSecret(SecretShape.LongHex));
        var laravel = AppDoctor.NewSecret(SecretShape.Laravel);
        Assert.StartsWith("base64:", laravel);
        Assert.Equal(32, Convert.FromBase64String(laravel["base64:".Length..]).Length);
        Assert.NotEqual(AppDoctor.NewSecret(SecretShape.Hex), AppDoctor.NewSecret(SecretShape.Hex));
    }
}
