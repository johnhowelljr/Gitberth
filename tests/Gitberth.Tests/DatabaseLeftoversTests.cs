using System.Reflection;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What a database's variable replaces, said in words, and asked when the repo's variables or the app's own environment
/// can't be read: it then replaces nothing that's known, and the Databases section still answers.
/// </summary>
public sealed class DatabaseLeftoversTests
{
    [Fact]
    public void What_a_variable_replaces_is_said_in_words()
    {
        Assert.Equal("It replaces the DATABASE_URL set on the Environment tab and the repo's GitLab variable.",
            new VariableReplaces(true, true, "GitLab").Text("DATABASE_URL"));
        Assert.Equal("It replaces the DATABASE_URL set on the Environment tab.", new VariableReplaces(true, false).Text("DATABASE_URL"));
        Assert.Equal("", VariableReplaces.Nothing.Text("DATABASE_URL"));
        Assert.False(VariableReplaces.Nothing.Any);
    }

    [Fact]
    public async Task A_variable_whose_repo_or_container_cant_be_read_replaces_nothing_known()
    {
        using var rig = new AppsRig();
        var registryApp = await rig.AddAsync(new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, Container = "gb-cache" });
        // The repo's variables come from GitHub, which can't be reached here; the app's settings can't be loaded either.
        var databases = new DatabaseService(rig.Db, rig.Home, rig.Protector,
            new DatabaseServers(rig.Home, rig.Settings, rig.Options, NullLogger<DatabaseServers>.Instance), rig.Options, NullLogger<DatabaseService>.Instance,
            settings: new Lazy<AppSettingsService>(() => throw new InvalidOperationException("The settings can't be read now.")),
            repoVariables: new RepoVariables(new GitHubApi(rig.Http), rig.Settings));

        Assert.False((await databases.ReplacesAsync(rig.OrbId, "DATABASE_URL")).Any);
        Assert.False((await databases.ReplacesAsync(registryApp, "DATABASE_URL")).Any);
    }

    // ---- Any other app: its databases through its settings (the change engine), as Program.cs wires the service ----

    // CT 101's containers (PageRig), and a DatabaseService as DI builds it: the change engine, the shared network, the
    // locks and the catalog. Its docker CLI answers a Redis's ping, and throws for the commands a test names.
    private static DatabaseService Wired(PageRig page, Func<IReadOnlyList<string>, bool>? throws = null, TimeSpan? changeWait = null)
    {
        var cli = new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) =>
                throws?.Invoke(args) == true ? throw new InvalidOperationException("Docker isn't answering.")
                : args is ["exec", ..] && args.Contains("redis-cli") ? Task.FromResult(new ProcessResult(0, "PONG\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        };
        var service = ActivatorUtilities.CreateInstance<DatabaseService>(page.Services, TestEngines.Home(api: page.Rig.Api, cli: cli));
        return changeWait is { } wait ? WithWait(service, wait) : service;
    }

    // ChangeWait is init-only: set on the instance DI made, as an initializer would.
    private static DatabaseService WithWait(DatabaseService service, TimeSpan wait)
    {
        typeof(DatabaseService).GetField("<ChangeWait>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, wait);
        return service;
    }

    private static async Task<int> RowAsync(PageRig page, int appId, string variable)
    {
        var row = new ManagedDatabase
        {
            AppId = appId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "db_" + variable.ToLowerInvariant(), Role = null, Variable = variable,
            Created = false, ProtectedPassword = page.Rig.Protector.Protect("pw"),
        };
        await page.Rig.AddAsync(row);
        return row.Id;
    }

    // A change of the container the engine is making (or made) now, as PortChanger keeps it.
    private static TaskCompletionSource<PortChangeResult> ChangeUnderWay(PageRig page, string container)
    {
        var changer = page.Services.GetRequiredService<PortChanger>();
        var done = new TaskCompletionSource<PortChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new PortChangeJob(new PortChangePlan { Container = container, Verdict = RecreateVerdict.Yes }) { Completion = done.Task };
        var jobs = (System.Collections.Concurrent.ConcurrentDictionary<string, PortChangeJob>)typeof(PortChanger)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(changer)!;
        jobs[container] = job;
        return done;
    }

    private static async Task SettledAsync(DatabaseDone done)
    {
        if (done.Job is { } job) await job.Completion.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Any_other_app_gets_its_redis_through_the_change_engine_joined_to_the_shared_network_and_goes_without_it_the_same_way()
    {
        await using var page = new PageRig();
        page.Rig.Engine.Joins = true;
        var databases = Wired(page);

        // sample-index has no row yet: it's adopted, its Redis started, and it's recreated with the variable on gitberth.
        var done = await databases.AddAsync("sample-index", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        await SettledAsync(done);

        Assert.True(done.Ok, done.Message);
        Assert.StartsWith("Added a Redis, sample-index-redis.", done.Message);
        Assert.EndsWith(" It joined gitberth, where it reaches the database by name.", done.Message);
        Assert.Contains("engine POST /v1.56/networks/gitberth/connect", page.Rig.Engine.Writes);
        var appId = done.AppId!.Value;
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == appId && a.Container == "sample-index"));

        // Taken off with its data: its container never got the variable (the tests' Docker refuses the recreate), so nothing changes.
        var row = Assert.Single(await databases.RowsAsync(appId));
        var removed = await databases.RemoveAsync(appId, row.Id, deleteData: true);
        Assert.Equal((true, "Deleted its Redis (sample-index-redis) and its data. sample-index didn't have REDIS_URL."), (removed.Ok, removed.Message));
    }

    [Fact]
    public async Task A_container_that_cant_be_read_isnt_joined_and_its_add_says_so()
    {
        await using var page = new PageRig();
        var databases = Wired(page, args => args is ["container", "inspect", "sample-bun-hono"]);

        var done = await databases.AddAsync("sample-bun-hono", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL"));
        await SettledAsync(done);

        Assert.True(done.Ok, done.Message);
        Assert.EndsWith(" It isn't on gitberth, where it would reach the database by name.", done.Message);
    }

    [Fact]
    public async Task What_the_change_engine_wont_change_is_said_before_anything_is_made()
    {
        await using var page = new PageRig();
        var databases = Wired(page);
        var compose = new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "shop", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/srv/shop/compose.yaml", ["com.docker.compose.project.working_dir"] = "/srv/shop",
        };
        page.Rig.Engine.AddLike("sample-index", "shop-web-1", compose);
        page.Rig.Engine.AddLike("sample-index", "k8s-web", new Dictionary<string, string> { ["io.kubernetes.pod.name"] = "web" });
        await page.Rig.AddAsync(new ContainerChangeEntry
        {
            ContainerName = "sample-bun-elysia", OldName = "sample-bun-elysia", TempName = "sample-bun-elysia-new", Outcome = ChangeOutcome.Running, StartedAt = DateTime.UtcNow,
        });
        var redis = new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL");

        Assert.Equal("Compose made shop-web-1 (project shop): Compose would undo a change Gitberth made to it, so it can't get a database from here.",
            (await databases.AddAsync("shop-web-1", redis)).Message);
        Assert.Equal("Gitberth won't recreate k8s-web now: Managed by Kubernetes: change its ports there.", (await databases.AddAsync("k8s-web", redis)).Message);
        Assert.StartsWith("Gitberth's own container", (await databases.AddAsync("gitberth", redis)).Message);
        // Containers that can't be an app: none there, or one of the two of a change that isn't settled.
        Assert.Equal("There's no app called nothing-here.", (await databases.AddAsync("nothing-here", redis)).Message);
        Assert.Equal("There's no app called sample-bun-elysia.", (await databases.AddAsync("sample-bun-elysia", redis)).Message);
        Assert.Empty(page.Rig.Engine.Commands.Where(c => c.StartsWith("run ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_change_under_way_is_waited_for_and_what_the_engine_refuses_leaves_the_variable_in_the_container()
    {
        await using var page = new PageRig();
        var databases = Wired(page, changeWait: TimeSpan.FromSeconds(30));
        var index = (await page.Rig.Catalog.AdoptAsync("sample-index")).Id;

        // A change that ends while it's waited for, then a lock on the container that's let go a moment later.
        var change = ChangeUnderWay(page, "sample-index");
        var held = await page.Rig.ContainerLocks.AcquireAsync("sample-index");
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            change.SetResult(new PortChangeResult(PortChangeOutcome.Done, "Done."));
            await Task.Delay(600);
            held.Dispose();
        });
        var removed = await databases.RemoveAsync(index, await RowAsync(page, index, "NONE_1"), deleteData: false);
        Assert.Equal("Removed the Postgres database db_none_1: its data stays on postgres. sample-index didn't have NONE_1.", removed.Message);
        Assert.False(page.Rig.ContainerLocks.IsHeld("sample-index"));

        // A change whose end breaks while it's waited for (a page following it threw): it's over all the same.
        var broken = ChangeUnderWay(page, "sample-index");
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            broken.SetException(new InvalidOperationException("A page following it broke."));
        });
        Assert.True((await databases.RemoveAsync(index, await RowAsync(page, index, "NONE_2"), deleteData: false)).Ok);
        Assert.True(broken.Task.IsFaulted);

        // One that doesn't end in time: the change is planned all the same, and the engine's job says it waits its turn.
        ChangeUnderWay(page, "sample-index");
        var busy = await WithWait(databases, TimeSpan.FromMilliseconds(300)).RemoveAsync(index, await RowAsync(page, index, "NGINX_VERSION"), deleteData: false);
        Assert.Equal("Removed the Postgres database db_nginx_version: its data stays on postgres. sample-index is recreated without NGINX_VERSION.", busy.Message);
        Assert.Equal(PortChangeOutcome.NothingChanged, (await busy.Job!.Completion).Outcome);

        // A container the engine never recreates (Kubernetes runs it): the variable stays, and the removal says why.
        page.Rig.Engine.AddLike("sample-index", "k8s-web", new Dictionary<string, string> { ["io.kubernetes.pod.name"] = "web" });
        var k8s = (await page.Rig.Catalog.AdoptAsync("k8s-web")).Id;
        var blocked = await databases.RemoveAsync(k8s, await RowAsync(page, k8s, "PKG_RELEASE"), deleteData: false);
        Assert.EndsWith("but PKG_RELEASE is still in k8s-web's container: Managed by Kubernetes: change its ports there.", blocked.Message);
    }

    [Fact]
    public async Task A_variable_the_image_sets_too_goes_back_to_the_images_and_composes_or_bad_names_keep_it()
    {
        await using var page = new PageRig();
        var databases = Wired(page);
        // nginx's image sets NGINX_VERSION itself: without the database's, the container has the image's again.
        var image = ContainerPorts.Str(page.Rig.Engine.Inspect("sample-index"), "Image");
        page.Rig.Engine.Images[image] = new JsonObject
        {
            ["Id"] = image, ["RepoTags"] = new JsonArray("nginx:stable-alpine"), ["Config"] = new JsonObject { ["Env"] = new JsonArray("NGINX_VERSION=1.30.6") },
        };
        var index = (await page.Rig.Catalog.AdoptAsync("sample-index")).Id;
        var own = await databases.RemoveAsync(index, await RowAsync(page, index, "NGINX_VERSION"), deleteData: false);
        Assert.Equal("Removed the Postgres database db_nginx_version: its data stays on postgres. sample-index didn't have NGINX_VERSION.", own.Message);

        // A container Compose made: the change would be its file's.
        page.Rig.Engine.AddLike("sample-index", "shop-web-1", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "shop", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/srv/shop/compose.yaml", ["com.docker.compose.project.working_dir"] = "/srv/shop",
        });
        var web = (await page.Rig.Catalog.AdoptAsync("shop-web-1")).Id;
        var compose = await databases.RemoveAsync(web, await RowAsync(page, web, "PKG_RELEASE"), deleteData: false);
        Assert.EndsWith("but PKG_RELEASE is still in shop-web-1's container: Compose manages its container, so the change would be its file's.", compose.Message);

        // A container started with a variable whose name isn't one: the settings can't be applied as they are.
        page.Rig.Engine.AddLike("sample-index", "odd-env", null);
        ((JsonArray)page.Rig.Engine.Inspect("odd-env")["Config"]!["Env"]!).Add("1ST_SETTING=1");
        var odd = (await page.Rig.Catalog.AdoptAsync("odd-env")).Id;
        var refused = await databases.RemoveAsync(odd, await RowAsync(page, odd, "PKG_RELEASE"), deleteData: false);
        Assert.EndsWith("but PKG_RELEASE is still in odd-env's container: \"1ST_SETTING\" isn't a variable name: use letters, digits and _, not starting with a digit.",
            refused.Message);
    }
}
