using System.Reflection;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Agents.Tools;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Uptime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// The read tools, on CT 101's containers, for what the other tests leave out: an uploaded app's and a Compose app's page, a
/// page whose settings or parts can't be read, an app's domains, its logs (a Compose service's, filtered as they come), its
/// stats, previews, uptime, every domain and database on the host, an image's variants, and how a duration or a time is
/// read for since.
/// </summary>
public sealed class AgentReadToolTests
{
    [Fact]
    public async Task Get_app_shows_an_uploaded_apps_source_its_domains_and_whatever_parts_can_be_read()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new AppDefinition
        {
            Name = "site", Slug = "site", Source = AppSource.Upload, UploadName = "site.zip", UploadSha = "abc123", UploadSize = 2048,
            DockerfileMode = DockerfileMode.Railpack, CurrentImage = "gitberth/site:abc123", CurrentCommit = "abc123",
        });
        var site = await page.OkAsync("get_app", new { app = "site" });
        Assert.Equal(("site.zip", "railpack"), (site["upload"]!.Str("name"), site["upload"]!.Str("build")));

        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com", Main = true, Protected = true, RedirectTwin = true });
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "shop.example.com" });
        // Its deploy hooks can't be read now: the rest of the page still shows.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeployHooks RENAME TO DeployHooksGone");
        var orb = await page.OkAsync("get_app", new { app = "orb" });
        var domains = orb["domains"]!.AsArray();
        Assert.Equal(("orb.example.com", true, true, "www.orb.example.com"),
            (domains[0]!.Str("hostname"), domains[0]!["main"]!.GetValue<bool>(), domains[0]!["protected"]!.GetValue<bool>(), domains[0]!.Str("redirect_from")));
        Assert.Null(domains[1]!["main"]);
        Assert.Null(orb["deploy_hooks"]);
        Assert.Equal("orb", orb.Str("name"));
    }

    [Fact]
    public async Task Get_app_still_answers_when_its_settings_cant_be_read()
    {
        await using var page = new PageRig();
        // Docker fails listing its networks (which an image app's settings read, to know what can change): the page shows
        // without its settings.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/networks", StringComparison.Ordinal) ? throw new InvalidOperationException("The engine is restarting.") : Task.CompletedTask;
        var postgres = await page.OkAsync("get_app", new { app = "postgres" });
        Assert.Equal("postgres", postgres.Str("name"));
        Assert.Null(postgres["env"]);
    }

    [Fact]
    public async Task Logs_are_read_from_a_compose_service_filtered_as_they_come_and_since_reads_a_duration_or_a_time()
    {
        await using var page = new PageRig();
        var asked = new List<string>();
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) =>
            {
                if (args is not ["logs", ..]) return page.Rig.Engine.RunAsync(args, options, ct);
                lock (asked) asked.Add(string.Join(' ', args));
                foreach (var line in new[] { "2026-12-04T10:00:00Z GET / 200", "2026-12-04T10:00:01Z GET /health 200", "2026-12-04T10:00:02Z POST /api 500" })
                    options?.OnLine?.Invoke(line);
                return Task.FromResult(new ProcessResult(0, "", ""));
            },
        });
        await ComposeShop.AddAsync(page);

        var logs = await page.OkAsync("get_app_logs", new { app = "shop", service = "worker", grep = "/5\\d\\d$/", since = "2d", tail = 50 });
        Assert.Equal(["2026-12-04T10:00:02Z POST /api 500"], logs["lines"]!.AsArray().Select(l => l!.GetValue<string>()));
        Assert.Equal("logs --timestamps --tail 50 --since 48h shop-worker-1", asked[^1].Replace(ComposeNames.Member("shop", "worker"), "shop-worker-1"));
        var (missing, why) = await page.RefusedAsync("get_app_logs", new { app = "shop", service = "db" });
        Assert.Equal(404, missing);
        Assert.StartsWith("shop has no service called db: it has web, ", why);
        Assert.Equal((400, "orb isn't a Compose app: leave service out."), await page.RefusedAsync("get_app_logs", new { app = "orb", service = "web" }));

        Assert.Equal(("10m", "24h", "2026-11-15T10:00:00Z"),
            (AppReadTools.Since(" 10M "), AppReadTools.Since("1 d"), AppReadTools.Since("2026-11-15T11:00:00+01:00")));
        Assert.Equal("since is a duration like 10m, 2h or 1d, or a UTC time like 2026-11-15T10:00:00Z.", Assert.Throws<ToolError>(() => AppReadTools.Since("soon")).Message);
    }

    [Fact]
    public async Task Stats_give_the_app_now_and_its_last_hour_in_five_minute_averages()
    {
        await using var page = new PageRig();
        var now = DateTime.UtcNow;
        IReadOnlyList<StatsPoint> points = [.. Enumerable.Range(0, 4).Select(i => new StatsPoint(now.AddMinutes(-3 * i), 40 + i, 2048, 4096, (64 + i) << 20))];
        var orb = new ContainerHealth("gb-orb", "gitberth/orb:1d2948c", "running", "Up 3 hours", "orb", "bridge", true, 64UL << 20, 256UL << 20, points, points, [], []);
        typeof(ContainerStatsCollector).GetProperty(nameof(ContainerStatsCollector.Current))!.SetValue(page.Rig.Stats,
            new HealthSnapshot(now, null, new DockerHostInfo("ct101", 4, 8UL << 30, "28.5.1"), [orb]));

        var stats = await page.OkAsync("get_app_stats", new { app = "orb" });
        Assert.Equal(("gb-orb", 64.0, 256.0, 2.0, 4.0), (stats.Str("container"), stats["memory_mb"]!.GetValue<double>(), stats["memory_limit_mb"]!.GetValue<double>(),
            stats["network_in_kbps"]!.GetValue<double>(), stats["network_out_kbps"]!.GetValue<double>()));
        Assert.NotEmpty(stats["last_hour"]!.AsArray());
        Assert.Equal(("ct101", 4), (stats["host"]!.Str("name"), stats["host"]!["cpus"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Previews_list_each_with_its_commit_and_where_it_is()
    {
        await using var page = new PageRig();
        var id = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "orb · PR #12", Slug = "orb-pr-12", Owner = "acme", Repo = "orb", Branch = "feature", ParentAppId = page.Rig.OrbId, AutoDeploy = false,
            CurrentCommit = "9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d", CurrentImage = "gitberth/orb-pr-12:9e8d7c6",
        });
        await page.Rig.AddAsync(new PreviewInfo
        {
            AppId = id, ParentAppId = page.Rig.OrbId, Kind = PreviewKind.PullRequest, PullRequest = 12, Branch = "feature", Title = "Add the shop", FromFork = true,
        });
        var previews = await page.OkAsync("list_previews", new { app = "orb" });
        var one = Assert.Single(previews["previews"]!.AsArray())!;
        Assert.Equal(("feature", 12, true), (one.Str("branch"), one["pull_request"]!.GetValue<int>(), one["from_fork"]!.GetValue<bool>()));
        Assert.Equal(409, (await page.RefusedAsync("list_previews", new { app = "postgres" })).Status);
    }

    [Fact]
    public void Uptime_and_first_lines_are_said_in_few_words()
    {
        Assert.Equal(["up", "down", "paused", null, "not checked"],
            new[] { UptimeStatus.Up, UptimeStatus.Down, UptimeStatus.Paused, UptimeStatus.Unknown, (UptimeStatus)99 }
                .Select(s => AppReadTools.UptimeText(new AppUptime(1, s, null, null, null, null))));
        Assert.Equal("Fix the cart", AppReadTools.FirstLine("  Fix the cart  \nand the rest"));
        Assert.Equal(new string('x', 200) + "…", AppReadTools.FirstLine(new string('x', 250)));
    }

    [Fact]
    public async Task The_host_lists_every_domain_and_database_and_says_which_apps_are_down_from_outside()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com", Main = true, Protected = true, RedirectTwin = true });
        var previewId = await page.Rig.AddAsync(new AppDefinition { Name = "orb · main", Slug = "orb-main", Owner = "acme", Repo = "orb", ParentAppId = page.Rig.OrbId });
        await page.Rig.AddAsync(new CustomDomain { AppId = previewId, Hostname = "orb-main.example.com" });
        var domains = await page.OkAsync("list_domains");
        var rows = domains["domains"]!.AsArray();
        Assert.Equal(("orb.example.com", "orb", "gb-orb", true, "www.orb.example.com"),
            (rows[1]!.Str("hostname"), rows[1]!.Str("app"), rows[1]!.Str("app_key"), rows[1]!["protected"]!.GetValue<bool>(), rows[1]!.Str("redirect_from")));
        Assert.True(rows[0]!["preview"]!.GetValue<bool>());

        await page.Rig.AddAsync(new ManagedDatabase { AppId = page.Rig.OrbId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Variable = "DATABASE_URL" });
        var databases = await page.OkAsync("list_databases");
        var db = Assert.Single(databases["databases"]!.AsArray())!;
        Assert.Equal(("orb", "Postgres", "DATABASE_URL"), (db.Str("app"), db.Str("kind"), db.Str("variable")));

        // Kanban fails its checks from outside: get_health says since when.
        var uptime = page.Services.GetRequiredService<UptimeMonitor>();
        await uptime.TargetsAsync(CancellationToken.None);
        var kanban = new UptimeMonitor.Target(page.Rig.KanbanId, "Kanban", "gb-kanban", "http://10.1.1.80:3001");
        for (var i = 0; i < UptimeMonitor.FailuresToDown; i++)
            await uptime.RecordAsync(kanban, new UptimeResult(page.Rig.KanbanId, DateTime.UtcNow.AddSeconds(i - 2), false, 502, 30, "Bad gateway", "http://10.1.1.80:3001"),
                CancellationToken.None);
        var health = await page.OkAsync("get_health");
        Assert.Contains(health["problems"]!.AsArray(), p => p!.GetValue<string>().StartsWith("Kanban is down from outside since ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Image_tags_keep_a_variant_asked_for_when_the_list_cant_be_read_and_list_channels_apart()
    {
        await using var page = new PageRig();
        // Docker Hub doesn't know it: the variant asked for stays, as the picker keeps it.
        var alpine = await page.OkAsync("list_image_tags", new { image = "acme/nothing-here", variant = "alpine" });
        Assert.Equal(("alpine", "not_found"), (alpine.Str("variant"), alpine.Str("problem")));

        var hub = new DockerHubStandIn("library", "nginx");
        foreach (var tag in new[] { "1.27.3", "1.27", "1", "latest", "mainline", "bookworm" }) hub.Tag(tag, tag == "bookworm" ? "b" : "a");
        page.Http.Answer = request => hub.Answer(request) ?? FakeHttp.Json("{}", System.Net.HttpStatusCode.NotFound);
        var tags = await page.OkAsync("list_image_tags", new { image = "nginx:1.27" });
        Assert.True(tags["other"]!.AsArray().Any(r => r!.Str("tag") == "bookworm"), tags.ToJsonString());

        string? Badge(HubBadge badge) => (string?)typeof(SystemReadTools).GetMethod("BadgeName", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [badge]);
        string? Problem(LookupProblem problem) => (string?)typeof(SystemReadTools).GetMethod("ProblemName", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [problem]);
        Assert.Equal(["official", "verified_publisher", "sponsored_oss", null], new[] { HubBadge.Official, HubBadge.VerifiedPublisher, HubBadge.SponsoredOss, HubBadge.None }.Select(Badge));
        Assert.Equal([null, "not_found", "needs_sign_in", "unreachable", "rate_limited", "failed"],
            Enum.GetValues<LookupProblem>().Take(5).Append((LookupProblem)99).Select(Problem));
    }
}
