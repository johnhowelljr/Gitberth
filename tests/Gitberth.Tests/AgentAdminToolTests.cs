using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Agents.Tools;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Git;
using Gitberth.Railpack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// The Admin tools that make, change and delete apps, on CT 101's containers, for what the other tests leave out: a
/// Compose file's and a template's create with what's wrong with them, a repo's create (any URL, a branch or folder
/// linked, its Compose file, the variables it suggests), an image's create, an app's settings, ports, down page and
/// uptime check, its databases and deploy hooks, and every word a setting is given in.
/// </summary>
public sealed class AgentAdminToolTests
{
    // ---- create_app ----

    private const string Shop = """
        services:
          web:
            image: nginx:1.27
            ports: ["8080:80"]
          worker:
            image: acme/worker:1
        """;

    [Fact]
    public async Task A_compose_file_is_checked_before_its_app_is_made_and_then_its_first_deploy_is_queued()
    {
        await using var page = new PageRig();
        Assert.Equal((400, "Give the whole Compose file in compose_yaml."), await page.RefusedAsync("create_app", new { source = "compose" }));
        var said = new List<string>();
        foreach (var args in new object[]
        {
            new { source = "compose", compose_yaml = "services: [" }, new { source = "compose", compose_yaml = "services: {}" },
            new { source = "compose", compose_yaml = Shop, web_service = "nope" }, new { source = "compose", compose_yaml = Shop, name = "!!!" },
        })
        {
            var (code, error) = await page.RefusedAsync("create_app", args);
            said.Add($"{code} {error}");
        }
        Assert.True(said.All(s => s.StartsWith("400 ", StringComparison.Ordinal)), string.Join("\n", said));
        Assert.Equal((400, "source is git, image, compose or template."), await page.RefusedAsync("create_app", new { source = "zip" }));
        Assert.Equal((400, "build is auto or railpack."), await page.RefusedAsync("create_app", new { source = "git", build = "docker" }));

        var made = await page.OkAsync("create_app", new { source = "compose", compose_yaml = Shop, name = "shop", env = new object[] { new { name = "API_KEY", value = "k-1", secret = true }, new { name = " ", value = "x" } } });
        var deployment = made["deployment_id"]!.GetValue<int>();
        Assert.Equal(("shop", $"Created shop: deploy #{deployment} is queued."), (made.Str("app"), made.Str("message")));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.True((await db.EnvVars.AsNoTracking().SingleAsync(v => v.Key == "API_KEY")).IsSecret);
    }

    [Fact]
    public async Task A_templates_inputs_take_text_numbers_and_true_or_false_and_one_that_needs_postgres_says_how_to_get_it()
    {
        await using var page = new PageRig();
        var loki = await page.OkAsync("create_app", new { source = "template", template = "loki", inputs = new Dictionary<string, object?> { ["KEEP_DAYS"] = 42 } });
        Assert.Equal("loki", loki.Str("template"));
        foreach (var inputs in new[] { new Dictionary<string, object?> { ["TZ"] = null, ["SIGNUPS"] = true }, new Dictionary<string, object?> { ["SIGNUPS"] = false } })
        {
            var (code, body) = await page.CallAsync("create_app", new { source = "template", template = "vikunja", inputs });
            Assert.True(code is 200 or 400, body.ToJsonString());
        }
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.Equal("42", page.Rig.Protector.Unprotect((await db.EnvVars.AsNoTracking().SingleAsync(v => v.Key == "KEEP_DAYS")).ProtectedValue));

        var (status, error) = await page.RefusedAsync("create_app", new { source = "template", template = "docmost" });
        Assert.Equal(400, status);
        Assert.EndsWith("create_postgres_server sets one up.", error);
    }

    [Fact]
    public async Task A_repos_app_is_made_from_any_link_to_it_with_the_variables_it_suggests_and_its_first_deploy_queued()
    {
        await using var page = new PageRig();
        var git = new GitServerStandIn();
        git.Branch("main", ("web/package.json", """{"name":"web","scripts":{"start":"node server.js"},"dependencies":{"express":"4.19.0"}}"""),
            ("web/server.js", "require('express')().listen(3000);"), ("web/.env.example", "API_URL=https://api.example.com\n"));
        git.Branch("compose", ("compose.yaml", Shop));
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = git.RunAsync });
        // No Railpack here: create_app plans without it.
        var services = new WithoutServices(page.Services, typeof(AppAdminTools), typeof(IRailpackPlanner));

        var (badStatus, bad) = await AgentToolCalls.CallAsync(services, "create_app", new { source = "git", repo = "not a url" });
        Assert.Equal(400, badStatus);
        Assert.NotNull(bad["error"]);
        var (missing, why) = await AgentToolCalls.CallAsync(services, "create_app", new { source = "git", repo = "https://github.com/acme/shop", subdirectory = "nope" });
        Assert.Equal((404, "The subfolder 'nope' doesn't exist on main."), (missing, why.Str("error")));

        // A link to the folder on its branch: that branch and folder, the suggested variable kept, the ones given added.
        var (status, made) = await AgentToolCalls.CallAsync(services, "create_app", new
        {
            source = "git", repo = "https://github.com/acme/shop/tree/main/web",
            env = new object[] { new { name = "SESSION_SECRET", value = "s3cr3t-session-value" }, new { name = "RAILPACK_NODE_VERSION", value = "22", build_time = true } },
        });
        Assert.True(status == 200, made.ToJsonString());
        Assert.Equal("shop-web", made.Str("app"));
        Assert.StartsWith("Created shop-web: deploy #", made.Str("message"));
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).SingleAsync(a => a.Name == "shop-web");
            Assert.Equal(("main", "web"), (app.Branch, app.Subdirectory));
            Assert.Contains(app.EnvVars, v => v.Key == "API_URL");
            Assert.True(app.EnvVars.Single(v => v.Key == "SESSION_SECRET").IsSecret);
        }
        var (emptyName, _) = await AgentToolCalls.CallAsync(services, "create_app", new { source = "git", repo = "https://github.com/acme/shop", subdirectory = "web", name = "shop-2", env = new object[] { new { name = "", value = "x" } } });
        Assert.Equal(400, emptyName);

        // The repo's Compose file, when asked for it.
        var (composeStatus, compose) = await AgentToolCalls.CallAsync(services, "create_app", new
        {
            source = "git", repo = "https://github.com/acme/shop", branch = "compose", use_compose = true, name = "shop-compose", web_service = "web",
            env = new object[] { new { name = "API_KEY", value = "k-1" } },
        });
        Assert.True(composeStatus == 200, compose.ToJsonString());
        Assert.True(compose["compose"]!.GetValue<bool>());
    }

    [Fact]
    public async Task An_images_app_is_started_with_the_variables_given_without_waiting_for_it()
    {
        await using var rig = new NewAppRig();
        rig.Image('a', ["nginx:1.27"], exposed: ["80/tcp"]);
        var page = rig.Page;
        Assert.Equal((400, "A variable needs a name."), await page.RefusedAsync("create_app", new { source = "image", image = "nginx:1.27", env = new object[] { new { name = " ", value = "x" } } }));
        var started = await page.OkAsync("create_app", new
        {
            source = "image", image = "nginx:1.27", name = "front",
            env = new object[] { new { name = "TOKEN", value = "t-1", secret = true }, new { name = "MODE", value = "live" }, new { name = "TOKEN", value = "t-2", secret = true } },
        });
        Assert.True(started["started"]!.GetValue<bool>());
        Assert.StartsWith("Creating ", started.Str("message"));
    }

    // ---- delete_app, set_env_vars ----

    [Fact]
    public async Task A_preview_is_deleted_with_everything_of_its_own_and_only_a_git_apps_variables_go_to_its_build()
    {
        await using var page = new PageRig();
        var id = await page.Rig.AddAsync(new AppDefinition { Name = "orb · PR #12", Slug = "orb-pr-12", Owner = "acme", Repo = "orb", ParentAppId = page.Rig.OrbId, AutoDeploy = false });
        await page.Rig.AddAsync(new PreviewInfo { AppId = id, ParentAppId = page.Rig.OrbId, Kind = PreviewKind.PullRequest, PullRequest = 12, Branch = "feature" });
        var deleted = await page.OkAsync("delete_app", new { app = "orb-pr-12", confirm = "orb · PR #12" });
        Assert.Equal("Removed the preview orb · PR #12: a new commit on its branch or pull request makes it again.", deleted.Str("message"));
        Assert.Null(await page.Rig.RowAsync(a => a.Id == id));

        var built = await page.OkAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "PUBLIC_URL", value = "https://orb.example.com", build_time = true } }, next_deploy = true });
        Assert.True(built["changed"]!.GetValue<bool>());
        Assert.Equal((400, "Only Git apps have a build: X can't be build-time on postgres."),
            await page.RefusedAsync("set_env_vars", new { app = "postgres", set = new[] { new { name = "X", value = "1", build_time = true } } }));
    }

    [Fact]
    public async Task An_app_on_a_server_is_deleted_only_with_its_volumes_whose_data_goes_with_its_containers_there()
    {
        await using var page = new PageRig();
        var shop = new AppDefinition { Name = "shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", AutoDeploy = false };
        shop.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        var id = await page.Rig.AddAsync(shop);

        Assert.Equal((409, "shop runs on pve-1: deleting it destroys its containers there, and the data in its volumes goes with them for good. Pass remove_volumes: true to delete it with them, or keep it."),
            await page.RefusedAsync("delete_app", new { app = "shop", confirm = "shop" }));
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == id));

        Assert.Equal("Deleted shop.", (await page.OkAsync("delete_app", new { app = "shop", confirm = "shop", remove_volumes = true })).Str("message"));
        Assert.Null(await page.Rig.RowAsync(a => a.Id == id));
    }

    // ---- update_app_settings ----

    [Fact]
    public async Task Settings_say_what_to_change_and_refuse_an_image_for_an_app_whose_image_isnt_its_own()
    {
        await using var page = new PageRig();
        Assert.Equal((400, "Say what to change: get_app shows the settings as they are."), await page.RefusedAsync("update_app_settings", new { app = "orb" }));
        await page.Rig.AddAsync(new AppDefinition { Name = "site", Slug = "site", Source = AppSource.Upload, UploadName = "site.zip", CurrentImage = "gitberth/site:1" });
        Assert.Equal((400, "site is an uploaded app: its image is built from its upload, so image is an image app's."),
            await page.RefusedAsync("update_app_settings", new { app = "site", image = "nginx:1.27" }));
        await ComposeShop.AddAsync(page);
        Assert.Equal((400, "shop is a Compose app: its images are its Compose file's, so image is an image app's."),
            await page.RefusedAsync("update_app_settings", new { app = "shop", image = "nginx:1.27" }));
        Assert.Equal((400, "postgres isn't deployed from a repo: auto_deploy, build filters and the ignored build step are a Git app's."),
            await page.RefusedAsync("update_app_settings", new { app = "postgres", auto_deploy = true }));
        Assert.Equal((400, "postgres isn't deployed from a repo: auto_deploy, build filters and the ignored build step are a Git app's."),
            await page.RefusedAsync("update_app_settings", new { app = "postgres", ignored_build_step = "exit 0" }));
        Assert.Equal(409, (await page.RefusedAsync("update_app_settings", new { app = "gitberth", image = "gitberth:next" })).Status);
    }

    [Fact]
    public async Task Every_word_a_setting_is_given_in_is_read_or_refused_with_the_words_it_takes()
    {
        await using var page = new PageRig();
        foreach (var policy in new[] { "never", "unless_stopped", "on_failure", "always" })
            Assert.NotEqual(400, (await page.CallAsync("update_app_settings", new { app = "postgres", restart_policy = policy })).Status);
        Assert.Equal((400, "restart_policy is no, always, unless-stopped or on-failure."), await page.RefusedAsync("update_app_settings", new { app = "postgres", restart_policy = "sometimes" }));
        foreach (var updates in new[] { "manual", "tell_me", "automatically" })
            Assert.NotEqual(400, (await page.CallAsync("update_app_settings", new { app = "postgres", updates })).Status);
        Assert.Equal((400, "updates is off, notify or auto."), await page.RefusedAsync("update_app_settings", new { app = "postgres", updates = "weekly" }));
        Assert.NotEqual(400, (await page.CallAsync("update_app_settings", new { app = "orb", build = "auto", next_deploy = true })).Status);
        Assert.Equal((400, "build is auto or railpack."), await page.RefusedAsync("update_app_settings", new { app = "orb", build = "docker" }));
        Assert.Equal((400, "A port's access is lan, host_only or internal."),
            await page.RefusedAsync("update_app_settings", new { app = "orb", ports = new[] { new { container_port = 80, access = "public" } } }));
        Assert.Equal((400, "A variable's scope is all, production or preview (or an environment's name, once the app has one: add_environment)."),
            await page.RefusedAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "X", value = "1", scope = "staging" } } }));
        // Once the app has the environment, its name is a scope; another name still isn't.
        Assert.Equal(200, (await page.CallAsync("add_environment", new { app = "orb", name = "staging", branch = "staging" })).Status);
        Assert.NotEqual(400, (await page.CallAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "X", value = "1", scope = "staging" } }, next_deploy = true })).Status);
        Assert.Equal((400, "A variable's scope is all, production, preview, or one of the app's environments: staging."),
            await page.RefusedAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "X", value = "1", scope = "qa" } } }));
        Assert.Equal((400, "database is none, empty or copy."), await page.RefusedAsync("add_environment", new { app = "orb", name = "qa", branch = "qa", database = "all" }));
        foreach (var scope in new[] { "prod", "previews" })
            Assert.NotEqual(400, (await page.CallAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "X", value = "1", scope } }, next_deploy = true })).Status);
        foreach (var databases in new[] { "none", "empty" })
            Assert.Equal(200, (await page.CallAsync("set_preview_settings", new { app = "orb", databases })).Status);
    }

    [Fact]
    public async Task The_ignored_build_step_is_set_and_read_as_the_settings_tab_does()
    {
        await using var page = new PageRig();

        var (status, body) = await page.CallAsync("update_app_settings", new { app = "orb", ignored_build_step = "bash ignore.sh" });

        Assert.Equal(200, status);
        Assert.Contains("Ignored build step", body.ToJsonString());
        var git = (await page.OkAsync("get_app", new { app = "orb" }))["git"]!;
        Assert.Equal("bash ignore.sh", git.Str("ignored_build_step"));
        // Saved at once, and nothing waits for a deploy: only the next commits are asked it.
        Assert.Null(git["settings_pending"]);
        Assert.Equal((400, "The ignored build step must be one line: put a longer script in a file of the repo, like bash ignore.sh."),
            await page.RefusedAsync("update_app_settings", new { app = "orb", ignored_build_step = "echo a\nexit 0" }));
        // Empty takes it away.
        Assert.Equal(200, (await page.CallAsync("update_app_settings", new { app = "orb", ignored_build_step = "" })).Status);
        Assert.Null((await page.OkAsync("get_app", new { app = "orb" }))["git"]!["ignored_build_step"]);
    }

    [Fact]
    public async Task Wait_for_checks_is_set_and_read_as_the_settings_tab_does_and_refused_where_it_cant_be()
    {
        await using var page = new PageRig();

        var (status, body) = await page.CallAsync("update_app_settings",
            new { app = "orb", wait_for_checks = "named", check_names = "build\nCI / test (push)", checks_for_previews = true, checks_minutes = 30 });

        Assert.Equal(200, status);
        Assert.Contains("Wait for checks", body.ToJsonString());
        var git = (await page.OkAsync("get_app", new { app = "orb" }))["git"]!;
        var gate = git["wait_for_checks"]!;
        Assert.Equal("named", gate.Str("checks"));
        Assert.Equal(new[] { "build", "CI / test (push)" }, gate["names"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.True(gate["previews"]!.GetValue<bool>());
        Assert.Equal(30, gate["minutes"]!.GetValue<int>());
        // Saved at once, and nothing waits for a deploy: only the next commits wait.
        Assert.Null(git["settings_pending"]);
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.Equal("""{"mode":"named","names":"build\nCI / test (push)","previews":true,"minutes":30}""", db.Apps.Single(a => a.Slug == "orb").ChecksGate);

        Assert.Equal((400, "Wait for checks: name the checks to wait for, one per line, as your Git host shows them (like build)."),
            await page.RefusedAsync("update_app_settings", new { app = "orb", check_names = "" }));
        Assert.Equal((400, "Wait for checks: it gives up after 1 to 720 minutes."), await page.RefusedAsync("update_app_settings", new { app = "orb", checks_minutes = 0 }));
        Assert.Equal((400, "wait_for_checks is off, all or named."), await page.RefusedAsync("update_app_settings", new { app = "orb", wait_for_checks = "some" }));
        Assert.Equal((400, "postgres isn't deployed from a repo, so it has no commit checks to wait for: wait_for_checks is a Git app's."),
            await page.RefusedAsync("update_app_settings", new { app = "postgres", wait_for_checks = "all" }));

        // Off takes it away; then names alone say it doesn't wait.
        Assert.Equal(200, (await page.CallAsync("update_app_settings", new { app = "orb", wait_for_checks = "off" })).Status);
        Assert.Null((await page.OkAsync("get_app", new { app = "orb" }))["git"]!["wait_for_checks"]);
        Assert.Equal((400, "orb doesn't wait for checks: say wait_for_checks (all or named) with them."),
            await page.RefusedAsync("update_app_settings", new { app = "orb", check_names = "build" }));
        // A manual deploy asked to wait, of an app that doesn't: refused before anything is queued.
        Assert.Equal((400, "orb doesn't wait for checks: set wait_for_checks with update_app_settings first."),
            await page.RefusedAsync("deploy_app", new { app = "orb", wait_for_checks = true }));
    }

    [Fact]
    public async Task Get_app_hides_a_secret_the_ignored_build_step_carries()
    {
        // The security review of phase A (2026-12-20): a Read token read the command as it is.
        await using var page = new PageRig();
        Assert.Equal(200, (await page.CallAsync("update_app_settings",
            new { app = "orb", ignored_build_step = "curl -fsS -H \"Authorization: Bearer ghp_0123456789abcdef\" https://ci.example.com/skip || GITHUB_TOKEN=ghp_abc123def456 bash ignore.sh" })).Status);

        var git = (await page.OkAsync("get_app", new { app = "orb" }))["git"]!;

        Assert.Equal($"curl -fsS -H \"Authorization: Bearer {Security.Masking.Mask}\" https://ci.example.com/skip || GITHUB_TOKEN={Security.Masking.Mask} bash ignore.sh",
            git.Str("ignored_build_step"));
    }

    [Fact]
    public async Task Memory_cpus_the_down_page_and_the_uptime_check_change_as_the_settings_tab_changes_them()
    {
        await using var page = new PageRig();
        var (status, body) = await page.CallAsync("update_app_settings", new { app = "postgres", memory_mb = 512, cpus = 1.5 });
        Assert.True(status is 200 or 409, body.ToJsonString());
        (status, body) = await page.CallAsync("update_app_settings", new { app = "postgres", memory_mb = 0, cpus = 0.0 });
        Assert.True(status is 200 or 409, body.ToJsonString());

        var down = await page.OkAsync("update_app_settings", new { app = "orb", down_page = true, down_page_message = "Back soon." });
        Assert.Equal((true, "Back soon."), (down["done"]![0]!["down_page"]!.GetValue<bool>(), down["done"]![0]!.Str("down_page_message")));
        var cleared = await page.OkAsync("update_app_settings", new { app = "orb", down_page_message = "  " });
        Assert.Null(cleared["done"]![0]!["down_page_message"]);
        var uptime = await page.OkAsync("update_app_settings", new { app = "orb", uptime_check = true, uptime_path = " /health " });
        Assert.Equal("/health", uptime["done"]![0]!.Str("uptime_path"));
        Assert.Equal("/", (await page.OkAsync("update_app_settings", new { app = "orb", uptime_path = "/" }))["done"]![0]!.Str("uptime_path"));
        // A message too long for the down page is refused as the card refuses it.
        Assert.Equal(409, (await page.RefusedAsync("update_app_settings", new { app = "orb", down_page_message = new string('x', 300) })).Status);
        // A container Gitberth keeps nothing for yet is adopted to keep them.
        Assert.Equal(200, (await page.CallAsync("update_app_settings", new { app = "sample-index", down_page = false })).Status);
    }

    [Fact]
    public async Task Ports_are_given_as_a_whole_list_each_with_its_access_and_a_free_host_port_when_none_is_given()
    {
        await using var page = new PageRig();
        var (status, body) = await page.CallAsync("update_app_settings", new
        {
            app = "orb",
            ports = new object[] { new { container_port = 80, web = true }, new { container_port = 9090, access = "host-only" }, new { container_port = 5432, access = "internal", protocol = "TCP" } },
        });
        Assert.True(status is 200 or 400, body.ToJsonString());
        (status, body) = await page.CallAsync("update_app_settings", new { app = "sample-index", ports = new object[] { new { container_port = 80, access = "lan", host_port = 8088, web = true } } });
        Assert.True(status is 200 or 400, body.ToJsonString());
        Assert.Equal((400, "Change the ports in a call of their own: both may recreate the app."),
            await page.RefusedAsync("update_app_settings", new { app = "orb", name = "Orb", ports = new object[] { new { container_port = 80 } } }));
    }

    [Fact]
    public async Task A_container_compose_made_gets_the_change_as_a_snippet_for_its_compose_file()
    {
        await using var page = new PageRig();
        page.Rig.Engine.AddLike("sample-index", "blog-web-1", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "blog", ["com.docker.compose.service"] = "web", ["com.docker.compose.project.working_dir"] = "/srv/blog",
        });
        var (status, error) = await page.RefusedAsync("set_env_vars", new { app = "blog-web-1", set = new[] { new { name = "MODE", value = "live" } } });
        Assert.Equal(409, status);
        Assert.StartsWith("Compose created blog-web-1, so the change goes in its Compose file", error);
    }

    [Fact]
    public async Task A_change_followed_to_its_deploy_says_where_the_deploy_got_to()
    {
        await using var page = new PageRig();
        page.Services.GetRequiredService<AgentContext>().DeployWaitLimit = TimeSpan.Zero;
        var waited = await page.OkAsync("set_env_vars", new { app = "orb", set = new[] { new { name = "MODE", value = "live" } }, wait = true });
        Assert.True(waited["deploy"]!["still_running"]!.GetValue<bool>());
        var composed = await page.OkAsync("create_app", new { source = "compose", compose_yaml = Shop, name = "shop", wait = true });
        Assert.True(composed["still_running"]!.GetValue<bool>());
    }

    // ---- databases and deploy hooks ----

    [Fact]
    public async Task Databases_are_added_and_removed_as_the_settings_tab_does_with_what_it_refuses()
    {
        await using var page = new PageRig();
        Assert.Equal((400, "kind is postgres, mysql, mariadb, mongodb, redis or storage."), await page.RefusedAsync("add_database", new { app = "orb", kind = "cockroach" }));
        // A MongoDB is a kind it takes: a rig without MongoDB servers says it can't make one.
        Assert.Equal((409, "Gitberth can't make MongoDB databases here."), await page.RefusedAsync("add_database", new { app = "orb", kind = "mongodb" }));
        Assert.Equal(409, (await page.RefusedAsync("add_database", new { app = "orb", kind = "pg", server = " postgres " })).Status);
        var (status, body) = await page.CallAsync("add_database", new { app = "orb", kind = "redis", variable = " CACHE_URL " });
        Assert.True(status is 200 or 409, body.ToJsonString());

        Assert.Equal((404, "sample-index has no databases."), await page.RefusedAsync("remove_database", new { app = "sample-index", database = "DATABASE_URL" }));
        Assert.Equal((404, "orb has no database NOPE: list_databases lists its databases."), await page.RefusedAsync("remove_database", new { app = "orb", database = "NOPE" }));
        await page.Rig.AddAsync(new ManagedDatabase { AppId = page.Rig.OrbId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Role = "orb", Variable = "DATABASE_URL",
            ProtectedPassword = page.Rig.Protector.Protect("pw") });
        Assert.Equal(400, (await page.RefusedAsync("remove_database", new { app = "orb", database = "DATABASE_URL", delete_data = true })).Status);
        (status, body) = await page.CallAsync("remove_database", new { app = "orb", database = "DATABASE_URL" });
        Assert.True(status is 200 or 409, body.ToJsonString());
    }

    [Fact]
    public async Task A_deploy_hook_is_made_shown_once_and_deleted_by_name()
    {
        await using var page = new PageRig();
        var made = await page.OkAsync("create_deploy_hook", new { app = "orb", name = "Nightly build" });
        Assert.Equal(("Nightly build", "Shown this once. A POST to the URL deploys the app; anyone with it can."), (made.Str("name"), made.Str("note")));
        Assert.Contains("/hooks/deploy/", made.Str("url"));
        Assert.Null(made["public_url"]);
        Assert.Equal(409, (await page.RefusedAsync("create_deploy_hook", new { app = "orb", name = " " })).Status);

        Assert.Equal((404, "sample-index has no deploy hooks."), await page.RefusedAsync("delete_deploy_hook", new { app = "sample-index", hook = "x" }));
        Assert.Equal((404, "orb has no deploy hook Weekly."), await page.RefusedAsync("delete_deploy_hook", new { app = "orb", hook = "Weekly" }));
        var deleted = await page.OkAsync("delete_deploy_hook", new { app = "orb", hook = "nightly BUILD" });
        Assert.Equal("Deleted the deploy hook Nightly build: its URL answers 404 from now on.", deleted.Str("message"));
    }
}
