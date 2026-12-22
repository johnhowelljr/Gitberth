using AngleSharp.Dom;
using Bunit;
using Gitberth.Analytics;
using Gitberth.Components.Apps;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests;

/// <summary>
/// The Analytics tab (an app's and a site's), the Overview's last hour, the alert after a deploy with its banner and Roll
/// back, and Vercel's analytics calls answered at the edge, with the posted views counted.
/// </summary>
public sealed class AnalyticsTabTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gb-analytics-tab-" + Guid.NewGuid().ToString("N")[..8]);

    public AnalyticsTabTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private AnalyticsStore Store() => new(Path.Combine(_dir, AnalyticsStore.FileName));

    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private static string LogLine(double t, string path = "/", string method = "GET", int status = 200, string ct = "text/html", string? view = null,
        string ua = Chrome, string ip = "203.0.113.9", double rt = 0.042, string host = "shop.example.com")
    {
        var fields = new Dictionary<string, object>
        {
            ["t"] = t, ["app"] = "5", ["host"] = host, ["m"] = method, ["p"] = path, ["s"] = status, ["b"] = 512, ["rt"] = rt, ["ut"] = "0.040",
            ["ref"] = "", ["ua"] = ua, ["cc"] = "DE", ["ip"] = ip, ["ct"] = ct, ["pu"] = "", ["sp"] = "",
        };
        if (view is not null) fields["vb"] = view;
        return System.Text.Json.JsonSerializer.Serialize(fields);
    }

    private static double Unix(DateTime t) => (t - DateTime.UnixEpoch).TotalSeconds;

    // ---- Vercel's analytics calls ----

    [Fact]
    public void A_posted_view_names_its_page_and_anything_else_isnt_one()
    {
        var t = Unix(new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc));
        (string, string)? Posted(string raw) => Traffic.PostedView(EdgeLogLine.Parse(raw)!);
        const string Body = """{"o":"https://shop.example.com/pricing?plan=pro#top","r":"https://news.example.org/story","ts":1}""";

        Assert.Equal(("/pricing", "https://news.example.org/story"), Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "", Body)));
        Assert.Equal(("/docs", ""), Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "", """{"o":"/docs?x=1"}""")));
        Assert.Equal(("/", ""), Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "", """{"o":"https://shop.example.com"}""")));
        // Not a POST the edge took, another address, a bot's, or a body that names no page.
        Assert.Null(Posted(LogLine(t, Traffic.InsightsView, "GET", 204, "", Body)));
        Assert.Null(Posted(LogLine(t, Traffic.InsightsView, "POST", 413, "", Body)));
        Assert.Null(Posted(LogLine(t, "/api/view", "POST", 204, "", Body)));
        Assert.Null(Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "", Body, ua: "curl/8.11.0")));
        Assert.Null(Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "")));
        foreach (var bad in new[] { "not json", "[1]", """{"o":5}""", """{"o":"javascript:alert(1)"}""", """{"o":"//evil.example.com/x"}""", """{"r":"https://x.example.com/"}""" })
            Assert.Null(Posted(LogLine(t, Traffic.InsightsView, "POST", 204, "", bad)));
    }

    [Fact]
    public async Task A_posted_view_counts_as_a_page_view_of_its_page_and_not_as_a_request_and_pages_have_their_95th_percentile()
    {
        var store = Store();
        var counter = new AnalyticsCounter(store);
        var noon = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var t = Unix(noon);
        // The page itself, then two navigations the app's script posted, one with its referrer the page before (its own host).
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t, "/"))!, "a:5", noon);
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t + 5, Traffic.InsightsView, "POST", 204, "", """{"o":"https://shop.example.com/pricing","r":"https://shop.example.com/"}"""))!, "a:5", noon.AddSeconds(5));
        await counter.AddAsync(EdgeLogLine.Parse(LogLine(t + 9, Traffic.InsightsView, "POST", 204, "", """{"o":"https://shop.example.com/pricing","r":"https://shop.example.com/docs"}"""))!, "a:5", noon.AddSeconds(9));
        // A page that's fast but for its slowest 10%, and one that's always a bit slow, timed.
        for (var i = 0; i < 20; i++)
        {
            await counter.AddAsync(EdgeLogLine.Parse(LogLine(t + 20 + i, "/slow", rt: i < 18 ? 0.02 : 3.2, ip: $"198.51.100.{i}"))!, "a:5", noon.AddSeconds(20 + i));
            await counter.AddAsync(EdgeLogLine.Parse(LogLine(t + 20 + i, "/steady", rt: 0.6, ip: $"198.51.100.{i}"))!, "a:5", noon.AddSeconds(20 + i));
        }
        await counter.FlushAsync(noon);

        var day = (await store.TrafficAsync("a:5", AnalyticsStore.Day, 0)).Single().Counts;
        // 41 requests the app answered, 43 page views: the 2 posted are views, never requests.
        Assert.Equal((41L, 43L, 41L), (day.Requests, day.Views, day.S2));
        var report = await new AnalyticsQueries(store).ForAppAsync(5, AnalyticsRange.Day, 10, noon.AddMinutes(5));
        Assert.Equal(2, report.Pages.Single(p => p.Key == "/pricing").PageViews);
        Assert.Empty(report.Referrers);
        // The slowest by their 95th percentile: its slowest 10% lead, though its average is lower than the steady page's.
        Assert.Equal(["/slow", "/steady", "/"], report.SlowestPages.Select(p => p.Path));
        var (slow, steady) = (report.SlowestPages[0], report.SlowestPages[1]);
        Assert.True(slow.P95Ms > 2500 && steady.P95Ms < 1000, $"{slow.P95Ms} {steady.P95Ms}");
        Assert.True(slow.AverageMs < steady.AverageMs, $"{slow.AverageMs} {steady.AverageMs}");
        Assert.DoesNotContain(report.SlowestPages, p => p.Path == "/pricing");
    }

    [Fact]
    public async Task An_analytics_db_from_before_pages_had_their_histogram_gets_its_columns()
    {
        var path = Path.Combine(_dir, AnalyticsStore.FileName);
        await using (var db = new SqliteConnection($"Data Source={path}"))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE tops (scope TEXT NOT NULL, day INTEGER NOT NULL, kind TEXT NOT NULL, key TEXT NOT NULL,
                views INTEGER NOT NULL DEFAULT 0, visitors INTEGER NOT NULL DEFAULT 0, requests INTEGER NOT NULL DEFAULT 0,
                time_ms INTEGER NOT NULL DEFAULT 0, errors INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (scope, day, kind, key)) WITHOUT ROWID;
                INSERT INTO tops (scope, day, kind, key, views, requests, time_ms) VALUES ('a:5', 20442, 'page', '/old', 3, 3, 90);
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        var store = Store();
        var tops = await store.TopsAsync("a:5", "page", 0);
        Assert.Equal(3, tops["/old"].Views);
        Assert.All(tops["/old"].Histogram, n => Assert.Equal(0, n));
    }

    [Fact]
    public void The_edge_answers_vercels_analytics_addresses_for_every_app_and_site_before_their_rules()
    {
        var rules = VercelRouting.Parse("""{"rewrites":[{"source":"/(.*)","destination":"/index.html"}]}""");
        var conf = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", rules, 5, Logged: true),
            new EdgeSite("quiet.example.com", null, "http://gb-quiet:3000", null, 6, Logged: false)]);
        var shop = conf[conf.IndexOf("server_name shop.example.com;", StringComparison.Ordinal)..];
        var quiet = conf[conf.IndexOf("server_name quiet.example.com;", StringComparison.Ordinal)..conf.IndexOf("server_name shop.example.com;", StringComparison.Ordinal)];
        // First of the server's rewrites: no rule of vercel.json (here a catch-all) takes them.
        Assert.True(shop.IndexOf(NginxRouting.InsightsMarker, StringComparison.Ordinal) < shop.IndexOf(".gitberth-try", StringComparison.Ordinal));
        Assert.Contains("if ($request_uri ~ \"^/_vercel/insights/script\\.js(?:\\\\?|$)\") { rewrite ^ /.gitberth-va-script last; }", shop);
        Assert.Contains("if ($request_uri ~ \"^/_vercel/(?:speed-)?insights/\") { rewrite ^ /.gitberth-va-drop last; }", shop);
        Assert.Contains("return 200 '" + NginxRouting.InsightsScript + "';", shop);
        // A counted app logs a posted view with its body, which goes on to the edge's own 204 so nginx reads it.
        Assert.Contains("location = /.gitberth-va-view {\n        internal;\n        access_log /dev/stdout gb_app_view;", shop);
        Assert.Contains("proxy_pass http://127.0.0.1:" + NginxRouting.InsightsLoopPort + ";", shop);
        Assert.Contains(NginxRouting.AppViewLogFormat, conf);
        // Only the page the view names, never the rest of its body (the security review of 2026-12-21).
        Assert.Contains("\"vb\":\"$gb_lvb\"", NginxRouting.AppViewLogFormat);
        Assert.Contains(NginxRouting.InsightsLoop, conf);
        // One that isn't counted answers them and logs nothing.
        Assert.Contains("location = /.gitberth-va-view {\n        internal;\n        access_log off;\n        return 204;", quiet);
        var none = NginxRouting.EdgeConfig([new EdgeSite("quiet.example.com", null, "http://gb-quiet:3000", null, 6, Logged: false)]);
        Assert.DoesNotContain("gb_app_view", none);
        Assert.DoesNotContain(NginxRouting.InsightsLoop, none);
        // The sites of files too.
        var sites = NginxRouting.EdgeConfig([], filesDomains: ["example.net"], sitesLogged: true);
        Assert.Contains("access_log /dev/stdout gb_site_view;", sites);
        Assert.Contains(NginxRouting.SiteViewLogFormat, sites);
        Assert.Contains("/.gitberth-va-script", NginxRouting.SitesServer("example.net"));
        // The scripts go in nginx's return: no $, no single quote, and short enough for one of its words.
        foreach (var script in new[] { NginxRouting.InsightsScript, NginxRouting.SpeedInsightsScript })
        {
            Assert.DoesNotContain("$", script);
            Assert.DoesNotContain("'", script);
            Assert.DoesNotContain("\\", script);
            Assert.True(script.Length < 3000, script.Length.ToString());
        }
        // The script takes the package's calls and posts each page after the first to the view address.
        Assert.Contains("w.vaq", NginxRouting.InsightsScript);
        Assert.Contains("\"/_vercel/insights\"", NginxRouting.InsightsScript);
        Assert.Contains("beforeSend", NginxRouting.InsightsScript);
        Assert.Contains("disableAutoTrack", NginxRouting.InsightsScript);
    }

    // ---- The alert after a deploy ----

    [Theory]
    [InlineData(100, 30, 600, 3, true)]      // 30% after, 0.5% before
    [InlineData(60, 10, 0, 0, true)]         // no requests before: 0%
    [InlineData(40, 20, 600, 3, false)]      // too few requests to mean something
    [InlineData(200, 4, 600, 0, false)]      // too few errors
    [InlineData(200, 8, 600, 0, false)]      // 4%: under 5%
    [InlineData(100, 10, 1000, 100, false)]  // 10% after, 10% before: the deploy didn't change it
    [InlineData(100, 25, 1000, 100, false)]  // 25% against 10%: not 3 times
    [InlineData(100, 30, 1000, 100, true)]   // 30% against 10%: 3 times
    public void The_alerts_rule(long afterRequests, long afterErrors, long beforeRequests, long beforeErrors, bool fires) =>
        Assert.Equal(fires, DeployErrorAlerts.Jumped(afterRequests, afterErrors, beforeRequests, beforeErrors));

    [Fact]
    public async Task A_deploy_whose_errors_jumped_is_told_once_and_a_quiet_one_never()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        var notify = page.Services.GetRequiredService<NotificationSettings>();
        await notify.SaveDestinationAsync(new Destination { Kind = DestinationKind.Webhook, Url = "https://hooks.example.com/gitberth" });
        var notifier = page.Services.GetRequiredService<Notifier>();
        var now = DateTime.UtcNow;
        var finished = now.AddMinutes(-15);
        var jumped = new Deployment { AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, CommitSha = "bbbbbbb2222", Trigger = DeployTrigger.Webhook, StartedAt = finished.AddMinutes(-3), FinishedAt = finished };
        var quiet = new Deployment { AppId = page.Rig.KanbanId, Status = DeployStatus.Succeeded, CommitSha = "ccccccc3333", Trigger = DeployTrigger.Webhook, StartedAt = finished.AddMinutes(-3), FinishedAt = finished };
        var tooNew = new Deployment { AppId = page.Rig.KanbanId, Status = DeployStatus.Succeeded, CommitSha = "ddddddd4444", Trigger = DeployTrigger.Webhook, StartedAt = now.AddMinutes(-5), FinishedAt = now.AddMinutes(-4) };
        await page.Rig.AddAsync(jumped);
        await page.Rig.AddAsync(quiet);
        await page.Rig.AddAsync(tooNew);
        var (from, to, beforeFrom) = DeployErrorAlerts.Minutes(finished);
        Assert.Equal(600, to - from);
        var batch = new AnalyticsBatch();
        for (var m = beforeFrom; m < to; m += 60)
        {
            var after = m >= from;
            // orb: 10 requests a minute, none failing before, 3 of 10 after. Kanban: 2 a minute, too few to say anything.
            batch.Traffic[($"a:{page.Rig.OrbId}", AnalyticsStore.Minute, m)] = new TrafficCounts { Requests = 10, S5 = after ? 3 : 0 };
            batch.Traffic[($"a:{page.Rig.KanbanId}", AnalyticsStore.Minute, m)] = new TrafficCounts { Requests = 2, S5 = after ? 2 : 0 };
        }
        await store.FlushAsync(batch);

        var alerts = new DeployErrorAlerts(store, page.Rig.Db, notifier);
        var found = await alerts.CheckAsync(now);
        Assert.Equal([jumped.Id, quiet.Id], found.Select(c => c.DeploymentId).Order());
        var fired = found.Single(c => c.Fired);
        Assert.Equal((jumped.Id, 100L, 30L, 0L), (fired.DeploymentId, fired.AfterRequests, fired.AfterErrors, fired.BeforeErrors));
        Assert.True(notifier.Queued.TryRead(out var notice));
        Assert.Equal(NotifyEvent.ErrorsAfterDeploy, notice!.Event);
        Assert.Equal("orb's errors jumped after its deploy", notice.Title);
        Assert.Equal($"In the 10 minutes after deploy #{jumped.Id}, 30% of its domains' answers were server errors (5xx: 30 of 100), against 0% in the hour before.", notice.Text);
        Assert.Equal((jumped.Id, page.Rig.OrbId, "deploy.errors-jumped"), (notice.DeploymentId!.Value, notice.AppId!.Value, NotificationFormats.EventName(notice.Event)));
        Assert.False(notifier.Queued.TryRead(out _));
        Assert.Equal(jumped.Id, (await store.AlertAsync(page.Rig.OrbId))!.DeploymentId);
        Assert.Null(await store.AlertAsync(page.Rig.KanbanId));

        // Once per deploy: judged again, nothing new, nothing told. The one too new to judge waits.
        Assert.Empty(await alerts.CheckAsync(now.AddMinutes(1)));
        Assert.False(notifier.Queued.TryRead(out _));
        Assert.Equal([tooNew.Id], (await alerts.CheckAsync(now.AddMinutes(10))).Select(c => c.DeploymentId));

        // The rig's shorter minute (TestTimings deployAlertMinute): the window is the one whole minute after the deploy.
        Assert.Equal(600, alerts.WindowSeconds);
        alerts.MinuteLength = TimeSpan.FromSeconds(6);
        Assert.Equal(60, alerts.WindowSeconds);
        alerts.MinuteLength = TimeSpan.FromSeconds(9);
        Assert.Equal(120, alerts.WindowSeconds);

        // Turned off in Settings › Notifications: still judged and shown on the page, not told.
        await notify.SetEventAsync(NotifyEvent.ErrorsAfterDeploy, false);
        Assert.False(notifier.Wanted(notice));
        Assert.Contains(NotifyEvent.ErrorsAfterDeploy, NotificationSettings.DefaultEvents);
    }

    [Fact]
    public async Task The_banner_after_a_deploy_rolls_back_to_the_one_before_and_is_put_away()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        var before = new Deployment
        {
            AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, CommitSha = "aaaaaaa1111", ImageTag = "gitberth/orb:aaaaaaa", Trigger = DeployTrigger.Webhook,
            QueuedAt = DateTime.UtcNow.AddHours(-3), StartedAt = DateTime.UtcNow.AddHours(-3), FinishedAt = DateTime.UtcNow.AddHours(-3).AddMinutes(3),
        };
        await page.Rig.AddAsync(before);
        var bad = new Deployment
        {
            AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, CommitSha = "1d2948cc693a", ImageTag = "gitberth/orb:1d2948c", Trigger = DeployTrigger.Webhook,
            QueuedAt = DateTime.UtcNow.AddMinutes(-25), StartedAt = DateTime.UtcNow.AddMinutes(-25), FinishedAt = DateTime.UtcNow.AddMinutes(-22),
        };
        await page.Rig.AddAsync(bad);
        page.Rig.Engine.Tags.AddRange(["gitberth/orb:aaaaaaa", "gitberth/orb:1d2948c"]);
        Assert.True(await store.RecordCheckAsync(new DeployCheck(bad.Id, page.Rig.OrbId, DateTime.UtcNow.AddMinutes(-10), true, 200, 50, 1200, 6)));

        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-errors-alert")), Wait);
        var banner = cut.Find(".gb-errors-alert");
        Assert.Equal($"Errors jumped after deploy #{bad.Id}", banner.QuerySelector(".gb-banner-title")!.TextContent.Trim());
        Assert.Contains("25% of its domains' answers were server errors (5xx: 50 of 200), against 0.5% in the hour before.", PageRig.Text(banner));
        Assert.Contains($"Roll back goes to deploy #{before.Id} (aaaaaaa).", PageRig.Text(banner));
        Assert.Equal("app.banner.errors-after-deploy", banner.QuerySelector("[data-tip]")?.GetAttribute("data-tip") ?? banner.QuerySelector(".gb-banner-title [data-tip]")?.GetAttribute("data-tip"));

        // Roll back: asked first, then the earlier deploy runs again and its page opens.
        await PageSteps.AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-errors-alert"), "Roll back"), $"Roll back to #{before.Id}?", "Roll back");
        cut.WaitForAssertion(() => Assert.Contains($"/apps/{page.Rig.OrbId}/deployments/", page.Nav.Uri), Wait);
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
        {
            var rollback = await db.Deployments.OrderByDescending(d => d.Id).FirstAsync();
            Assert.Equal((DeployTrigger.Rollback, page.Rig.OrbId), (rollback.Trigger, rollback.AppId));
            Assert.EndsWith($"/apps/{page.Rig.OrbId}/deployments/{rollback.Id}", page.Nav.Uri);
        }

        // Put away: it's gone, and stays gone.
        var again = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb"));
        again.WaitForAssertion(() => Assert.NotEmpty(again.FindAll(".gb-errors-alert")), Wait);
        await again.Find(".gb-errors-alert button[aria-label='Dismiss']").ClickAsync(new());
        again.WaitForAssertion(() => Assert.Empty(again.FindAll(".gb-errors-alert")), Wait);
        Assert.Null(await store.AlertAsync(page.Rig.OrbId));
    }

    // ---- The Analytics tab ----

    // An hour's and a day's counts for a scope, and the day's lists, as the edge would have counted them.
    private static async Task CountAsync(AnalyticsStore store, string scope, DateTime hour, long requests, long views, long visitors, long errors, Dictionary<string, string[]> lists)
    {
        var batch = new AnalyticsBatch();
        var t = (long)Unix(hour);
        t -= t % 3600;
        var histogram = new long[Traffic.BucketCount];
        histogram[Traffic.BucketOf(40)] = requests;
        foreach (var grain in new[] { AnalyticsStore.Hour, AnalyticsStore.Day })
            batch.Traffic[(scope, grain, grain == AnalyticsStore.Hour ? t : t - t % 86400)] = new TrafficCounts
            {
                Requests = requests, Views = views, Visitors = visitors, S2 = requests - errors, S5 = errors, TimeMs = requests * 40, Histogram = (long[])histogram.Clone(),
            };
        var day = AnalyticsStore.DayOf(hour);
        foreach (var (kind, keys) in lists)
            for (var i = 0; i < keys.Length; i++)
                batch.Tops[(scope, day, kind, keys[i])] = new TopCounts { Views = 100 - i, Visitors = 50 - i, Requests = kind == "page" ? 100 - i : 0, TimeMs = kind == "page" ? (100 - i) * 40 : 0, Errors = kind == "error" ? 9 - i : 0 };
        await store.FlushAsync(batch);
    }

    [Fact]
    public async Task The_tab_shows_its_tiles_charts_and_lists_and_the_period_goes_in_the_address()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        var now = DateTime.UtcNow;
        await CountAsync(store, "a:5", now, 1200, 300, 120, 24, new()
        {
            ["page"] = ["/", "/pricing", "/docs", "/blog", "/about", "/contact", "/jobs", "/press", "/legal", "/status"],
            ["referrer"] = ["news.example.org"],
            ["country"] = ["DE", "JP", "XX"],
            ["browser"] = ["Chrome"],
            ["os"] = ["Windows"],
            ["device"] = ["Desktop"],
            ["error"] = ["/api/save"],
        });
        // The 24 hours before: half the visitors, the same error rate.
        await CountAsync(store, "a:5", now.AddHours(-30), 600, 150, 60, 12, []);
        string? picked = null;
        var cut = page.Show<AnalyticsView>(p => p.Add(x => x.Scope, "a:5").Add(x => x.Subject, "shop").Add(x => x.Range, "24h").Add(x => x.RangeChanged, (string r) => picked = r));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-an-tile")), Wait);

        var tiles = cut.FindAll(".gb-an-tile").Select(PageRig.Text).ToList();
        Assert.Equal("Visitors 120 +100% vs the 24 hours before", tiles[0]);
        Assert.Equal("Page views 300 +100% vs the 24 hours before", tiles[1]);
        Assert.Equal("Requests 1,200 +100% vs the 24 hours before", tiles[2]);
        Assert.Equal("Error rate 2% 0 points vs the 24 hours before", tiles[3]);
        Assert.StartsWith("Median response", tiles[4]);
        Assert.Equal(["analytics.tile.visitors", "analytics.tile.page-views", "analytics.tile.requests", "analytics.tile.error-rate", "analytics.tile.median", "analytics.tile.p95"],
            cut.FindAll(".gb-an-tile").Select(t => t.GetAttribute("data-tip")));
        // The charts: visitors and page views, and requests by status with 4xx and 5xx named.
        Assert.Equal(["Visitors and page views", "Requests by status"], cut.FindAll(".gb-chart-title").Select(e => e.TextContent.Trim()));
        Assert.Contains("2xx and 3xx", PageRig.Text(cut.FindAll(".gb-chart")[1]));
        Assert.Contains("5xx", PageRig.Text(cut.FindAll(".gb-chart")[1]));

        // The lists: the first 8 and the rest as Other; countries by name; the paths that answered 5xx.
        var pages = List(cut, "Top pages");
        Assert.Equal(9, pages.Count);
        Assert.Equal("/ 100", pages[0]);
        Assert.Equal("Other 183", pages[^1]);
        Assert.Equal(["Germany 50", "Japan 49", "Unknown 48"], List(cut, "Countries"));
        Assert.Equal(["news.example.org 100"], List(cut, "Referrers"));
        Assert.Equal(["/api/save 9"], List(cut, "Most 5xx answers"));
        Assert.Equal(8, List(cut, "Slowest pages").Count);

        // The period: picked, it goes to the page (which puts it in its address).
        await NewAppWizardComponentTests.Seg(cut, "Period", "7 days").PressAsync();
        Assert.Equal("7d", picked);
        Assert.Equal(AnalyticsRange.Week, AnalyticsView.RangeOf("7d"));
        Assert.Equal(AnalyticsRange.Day, AnalyticsView.RangeOf("1h"));
        Assert.Equal(AnalyticsRange.Day, AnalyticsView.RangeOf("nonsense"));
    }

    [Fact]
    public async Task On_an_apps_page_the_period_picked_goes_in_the_pages_address()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        await CountAsync(store, $"a:{page.Rig.OrbId}", DateTime.UtcNow, 30, 9, 3, 0, new() { ["page"] = ["/"] });
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "analytics"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-an-tile")), Wait);
        await NewAppWizardComponentTests.Seg(cut, "Period", "30 days").PressAsync();
        cut.WaitForAssertion(() => Assert.EndsWith("/apps/gb-orb/analytics?range=30d", page.Nav.Uri), Wait);
    }

    private static List<string> List(IRenderedComponent<AnalyticsView> cut, string title) =>
        cut.Find($".gb-an-list[aria-label='{title}']").QuerySelectorAll(".gb-an-row").Select(PageRig.Text).ToList();

    [Fact]
    public async Task The_tab_says_why_nothing_is_counted()
    {
        await using var page = new PageRig();
        // An app page's tab: no domain, then counting off for it, then for every app.
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "analytics"));
        cut.WaitForAssertion(() => Assert.Contains("It has no domain", PageRig.Text(cut.Find("#gb-analytics"))), Wait);
        Assert.Contains("Only visits on its domains are counted", PageRig.Text(cut.Find("#gb-analytics")));
        Assert.Contains(cut.FindAll("a.gb-tabbar-item"), a => a.TextContent.Contains("Analytics", StringComparison.Ordinal) && a.GetAttribute("aria-current") == "page");
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Analytics, false));
        var off = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "analytics"));
        off.WaitForAssertion(() => Assert.Contains("Counting is off for this app", PageRig.Text(off.Find("#gb-analytics"))), Wait);
        await page.Rig.Settings.SetAsync(SettingKeys.Analytics, "off");
        var everywhere = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "analytics"));
        everywhere.WaitForAssertion(() => Assert.Contains("Counting visits is off", PageRig.Text(everywhere.Find("#gb-analytics"))), Wait);

        // Counting, and nothing yet.
        var empty = page.Show<AnalyticsView>(p => p.Add(x => x.Scope, "a:99").Add(x => x.Subject, "harbor"));
        empty.WaitForAssertion(() => Assert.Contains("Nothing counted yet", PageRig.Text(empty.Find("#gb-analytics"))), Wait);
        Assert.Contains("No requests reached harbor's domains in the last 24 hours.", PageRig.Text(empty.Find("#gb-analytics")));

        // Counts from before stay readable when counting stops; a note says so.
        await CountAsync(page.Services.GetRequiredService<AnalyticsStore>(), "a:98", DateTime.UtcNow, 10, 4, 2, 0, []);
        var stopped = page.Show<AnalyticsView>(p => p.Add(x => x.Scope, "a:98").Add(x => x.Subject, "lantern").Add(x => x.NotCounting, "Count visits is off.")
            .Add(x => x.NotCountingTitle, "Counting is off for this app"));
        stopped.WaitForAssertion(() => Assert.NotEmpty(stopped.FindAll(".gb-an-tile")), Wait);
        Assert.Contains("Count visits is off. What's below was counted before.", PageRig.Text(stopped.Find(".gb-banner")));
    }

    [Fact]
    public async Task A_container_Gitberth_has_no_record_of_has_the_tab_too_and_it_says_it_has_no_domain()
    {
        await using var page = new PageRig();
        // CT 101's postgres: no row of Gitberth's yet (nothing it was asked to change), so no domain of its own either.
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "postgres").Add(x => x.Tab, "analytics"));
        cut.WaitForAssertion(() => Assert.Contains("It has no domain", PageRig.Text(cut.Find("#gb-analytics"))), Wait);
        Assert.Contains("Only visits on its domains are counted", PageRig.Text(cut.Find("#gb-analytics")));
        Assert.Contains(cut.FindAll("a.gb-tabbar-item"), a => a.TextContent.Contains("Analytics", StringComparison.Ordinal) && a.GetAttribute("aria-current") == "page");

        // The tunnel is Gitberth's own: it carries every domain and has none, so it has no tab, and a link to it opens Overview.
        var tunnel = page.Show<AppPageView>(p => p.Add(x => x.Key, "cloudflare-tunnel").Add(x => x.Tab, "analytics"));
        tunnel.WaitForAssertion(() => Assert.NotEmpty(tunnel.FindAll("a.gb-tabbar-item")), Wait);
        Assert.DoesNotContain(tunnel.FindAll("a.gb-tabbar-item"), a => a.TextContent.Contains("Analytics", StringComparison.Ordinal));
        Assert.Contains(tunnel.FindAll("a.gb-tabbar-item"), a => a.TextContent.Contains("Overview", StringComparison.Ordinal) && a.GetAttribute("aria-current") == "page");
        Assert.Empty(tunnel.FindAll("#gb-analytics"));
    }

    [Fact]
    public async Task A_sites_page_has_its_own_analytics_tab_and_an_apps_site_name_shows_the_apps()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        int siteId;
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var files = new SiteDefinition { Name = "docs" };
            var named = new SiteDefinition { Name = "board", AppId = page.Rig.KanbanId };
            db.Sites.AddRange(files, named);
            await db.SaveChangesAsync();
            siteId = files.Id;
        }
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        await CountAsync(store, $"s:{siteId}", DateTime.UtcNow, 40, 12, 5, 0, new() { ["page"] = ["/guide"] });
        await CountAsync(store, $"a:{page.Rig.KanbanId}", DateTime.UtcNow, 70, 20, 9, 0, new() { ["page"] = ["/boards"] });

        var cut = page.Show<Gitberth.Components.Pages.SitePage>(p => p.Add(x => x.Name, "docs").Add(x => x.Tab, "analytics"));
        cut.WaitForAssertion(() => Assert.Contains("/guide", PageRig.Text(cut.Find("#gb-analytics"))), Wait);
        Assert.Equal(["Overview", "Analytics"], cut.FindAll("a.gb-tabbar-item .gb-tab-text").Select(e => e.TextContent.Trim()));
        Assert.Equal("page", cut.FindAll("a.gb-tabbar-item")[1].GetAttribute("aria-current"));
        // Its files and its name are on the Overview, not here.
        Assert.Empty(cut.FindAll("#site-name"));
        Assert.Empty(cut.FindAll("#gb-site-zone"));
        Assert.DoesNotContain(page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.bind");

        var app = page.Show<Gitberth.Components.Pages.SitePage>(p => p.Add(x => x.Name, "board").Add(x => x.Tab, "analytics"));
        app.WaitForAssertion(() => Assert.Contains("/boards", PageRig.Text(app.Find("#gb-analytics"))), Wait);
        Assert.StartsWith("Requests 70 ", PageRig.Text(app.FindAll(".gb-an-tile")[2]));

        // Counting off for every app and site: said above what was counted.
        await page.Rig.Settings.SetAsync(SettingKeys.Analytics, "off");
        var off = page.Show<Gitberth.Components.Pages.SitePage>(p => p.Add(x => x.Name, "docs").Add(x => x.Tab, "analytics"));
        off.WaitForAssertion(() => Assert.Contains("Counting visits is off", PageRig.Text(off.Find("#gb-analytics"))), Wait);
    }

    [Fact]
    public async Task The_overview_shows_the_last_hour_on_its_domains()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<AnalyticsStore>();
        var batch = new AnalyticsBatch();
        var now = (long)Unix(DateTime.UtcNow);
        for (var m = 0; m < 10; m++)
            batch.Traffic[("a:7", AnalyticsStore.Minute, now - now % 60 - m * 60)] = new TrafficCounts { Requests = 12, Views = 3, S2 = 11, S5 = 1 };
        await store.FlushAsync(batch);
        var cut = page.Show<TrafficCard>(p => p.Add(x => x.AppId, 7).Add(x => x.Href, "apps/gb-inkwell").Add(x => x.Name, "inkwell").Add(x => x.HasDomain, true));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-traffic-hour")), Wait);
        Assert.Equal("120 requests 8.3% server errors (5xx) 0% 4xx 30 page views", PageRig.Text(cut.Find("#gb-traffic-hour")));
        Assert.Equal("apps/gb-inkwell/analytics", cut.Find("a.gb-card-link").GetAttribute("href"));
        Assert.Contains("Requests a minute", PageRig.Text(cut.Find(".gb-chart-title")));

        // No domain and nothing in the hour: no card.
        var none = page.Show<TrafficCard>(p => p.Add(x => x.AppId, 8).Add(x => x.Href, "apps/gb-quiet").Add(x => x.Name, "quiet"));
        Assert.Empty(none.FindAll(".gb-card, section"));
    }

    [Fact]
    public async Task The_notification_kind_is_switched_off_and_on_in_settings()
    {
        await using var page = new PageRig();
        var notify = page.Services.GetRequiredService<NotificationSettings>();
        Assert.True(notify.IsOn(NotifyEvent.ErrorsAfterDeploy));
        var cut = page.Show<NotificationsSection>();
        IElement Switch() => cut.Find("button[role=switch][aria-label='Errors jump after a deploy']");
        Assert.Equal("true", Switch().GetAttribute("aria-checked"));
        await Switch().ClickAsync(new());
        cut.WaitForAssertion(() => Assert.False(notify.IsOn(NotifyEvent.ErrorsAfterDeploy)), Wait);
        Assert.Contains("\"ErrorsAfterDeploy\"", NotificationSettings.WriteEvents([]));
        cut.WaitForAssertion(() => Assert.Equal("false", Switch().GetAttribute("aria-checked")), Wait);
        await Switch().ClickAsync(new());
        cut.WaitForAssertion(() => Assert.True(notify.IsOn(NotifyEvent.ErrorsAfterDeploy)), Wait);
        Assert.Equal("errors jump after a deploy", NotificationSettings.When(NotifyEvent.ErrorsAfterDeploy));
    }

    // ---- The words ----

    [Fact]
    public void The_tabs_words_for_numbers_changes_and_countries()
    {
        Assert.Equal(("1,204", "3.1M", "12M"), (AnalyticsView.Count(1204), AnalyticsView.Count(3_100_000), AnalyticsView.Count(12_000_000)));
        Assert.Equal("250k", AnalyticsView.Count(250_000));
        Assert.Equal(("+12%", "-3%", "0%"), (AnalyticsView.Change(112, 100), AnalyticsView.Change(97, 100), AnalyticsView.Change(100, 100)));
        Assert.Null(AnalyticsView.Change(5, 0));
        Assert.Null(AnalyticsView.Change(5, null));
        Assert.Equal(("+1.2 points", "-1 point", "0 points"), (AnalyticsView.Points(0.032, 0.02), AnalyticsView.Points(0.01, 0.02), AnalyticsView.Points(0.02, 0.02)));
        Assert.Equal(("0%", "0.4%", "12.5%"), (AnalyticsView.Share(0), AnalyticsView.Share(0.004), AnalyticsView.Share(0.125)));
        Assert.Equal(("84 ms", "4.2 ms", "1.2 s", "–"), (AnalyticsView.Ms(84), AnalyticsView.Ms(4.2), AnalyticsView.Ms(1200), AnalyticsView.Ms(null)));
        Assert.Equal(("Germany", "Unknown", "Tor", "Other"), (AnalyticsView.CountryName("DE"), AnalyticsView.CountryName("XX"), AnalyticsView.CountryName("T1"), AnalyticsView.CountryName("Other")));
        Assert.Equal(("12%", "0.4%", "0%"), (DeployErrorAlerts.Share(0.12), DeployErrorAlerts.Share(0.004), DeployErrorAlerts.Share(0)));
    }
}
