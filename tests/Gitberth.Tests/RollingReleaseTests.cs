using System.Collections.Concurrent;
using Gitberth.Analytics;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Rolling releases: the setting's rules and words, a release's stages with the clock played, the rule that rolls one back
/// by itself, which apps can't roll out, the edge's split (each version's upstream, the visitor's bucket by the edge's
/// cookie or a hash, each version's log line), each version's answers counted apart, Advance and Roll back, Stop and
/// Restart during one, and a restart of Gitberth in the middle of one.
/// </summary>
public sealed class RollingReleaseTests : IDisposable
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gb-rollout-" + Guid.NewGuid().ToString("N")[..8]);

    public RollingReleaseTests() => Directory.CreateDirectory(_dir);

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

    private sealed class Running : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static RolloutCounts Counts(long newRequests, long newErrors, long oldRequests, long oldErrors) => new(newRequests, newErrors, oldRequests, oldErrors);

    // ---- the setting ----

    [Fact]
    public void The_setting_is_kept_as_json_and_off_keeps_nothing()
    {
        var release = new RollingRelease { Stages = [new(10, 5), new(50, 10)], Manual = true, AutoRollback = false };
        var json = RollingRelease.ToJson(release);
        Assert.NotNull(json);
        Assert.Equal(release, RollingRelease.FromJson(json));
        Assert.Null(RollingRelease.ToJson(RollingRelease.Off));
        Assert.Null(RollingRelease.ToJson(null));
        Assert.Null(RollingRelease.FromJson(null));
        Assert.Null(RollingRelease.FromJson("{not json"));
        // Without stages, it's the default one: 10% for 5 minutes, rolled back by itself.
        var bare = RollingRelease.FromJson("""{"on":true}""")!;
        Assert.Equal([new RolloutStage(10, 5)], bare.Stages);
        Assert.True(bare.AutoRollback);
        Assert.False(bare.Manual);
    }

    [Fact]
    public void Two_releases_with_the_same_stages_are_equal_and_on_and_off_differ()
    {
        Assert.Equal(new RollingRelease { Stages = [new(10, 5)] }, new RollingRelease { Stages = new List<RolloutStage> { new(10, 5) } });
        Assert.NotEqual(new RollingRelease { Stages = [new(10, 5)] }, new RollingRelease { Stages = [new(10, 6)] });
        Assert.NotEqual(RollingRelease.Standard, RollingRelease.Off);
        Assert.Equal(new RollingRelease { Stages = [new(10, 5)] }.GetHashCode(), new RollingRelease { Stages = [new(10, 5)] }.GetHashCode());
    }

    [Theory]
    [InlineData("", "give at least one stage")]
    [InlineData("10:5, 20:5, 30:5, 40:5, 50:5", "up to 4 stages")]
    [InlineData("0:5", "1 to 99 percent")]
    [InlineData("100:5", "1 to 99 percent")]
    [InlineData("10:0", "lasts 1 to 1440 minutes")]
    [InlineData("10:1441", "lasts 1 to 1440 minutes")]
    [InlineData("50:5, 50:5", "more visitors than the one before")]
    [InlineData("50:5, 10:5", "more visitors than the one before")]
    public void Stages_that_cant_be_saved_say_why(string stages, string why)
    {
        var parsed = RollingRelease.ParseStages(stages);
        var problem = parsed.Problem ?? RollingRelease.Problem(new RollingRelease { Stages = parsed.Stages! });
        Assert.NotNull(problem);
        Assert.Contains(why, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Stages_are_read_as_people_write_them()
    {
        Assert.Equal([new RolloutStage(10, 5), new RolloutStage(50, 10)], RollingRelease.ParseStages("10:5, 50:10").Stages);
        Assert.Equal([new RolloutStage(10, 5), new RolloutStage(50, 10)], RollingRelease.ParseStages("10% 5m\n50%:10").Stages);
        Assert.Equal("10:5, 50:10", RollingRelease.StagesText([new(10, 5), new(50, 10)]));
        Assert.Contains("isn't a stage", RollingRelease.ParseStages("ten:five").Problem, StringComparison.Ordinal);
        Assert.Null(RollingRelease.Problem(RollingRelease.Off));
        Assert.Null(RollingRelease.Problem(new RollingRelease { Stages = [new(1, 1), new(99, 1440)] }));
    }

    [Fact]
    public void The_setting_in_words()
    {
        Assert.Equal("Off", RollingRelease.Off.Words());
        Assert.Equal("10% for 5 minutes, then everyone; rolled back by itself when errors go up", RollingRelease.Standard.Words());
        Assert.Equal("10% then 50%, each until advanced, then everyone",
            new RollingRelease { Stages = [new(10, 5), new(50, 90)], Manual = true, AutoRollback = false }.Words());
        Assert.Equal("1 hour 30 minutes", Rollouts.MinutesWords(90));
        Assert.Equal("2 hours", Rollouts.MinutesWords(120));
    }

    // ---- a release's stages, the clock played ----

    [Fact]
    public void Each_stage_lasts_its_minutes_then_the_next_then_everyone()
    {
        var s = RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 10)] }, "gb-shop_next", T0);
        Assert.Equal(10, s.Percent);
        Assert.Equal(T0.AddMinutes(5), s.StageEnds(Minute));
        Assert.Equal(RolloutStep.Stay, s.Next(T0.AddMinutes(4.9), null, RolloutCounts.None, Minute));
        Assert.Equal(RolloutStep.Next, s.Next(T0.AddMinutes(5), null, RolloutCounts.None, Minute));
        s = s.Advanced(T0.AddMinutes(5));
        Assert.Equal((1, 50), (s.Stage, s.Percent));
        Assert.Equal(RolloutStep.Stay, s.Next(T0.AddMinutes(14.9), null, RolloutCounts.None, Minute));
        Assert.Equal(RolloutStep.Everyone, s.Next(T0.AddMinutes(15), null, RolloutCounts.None, Minute));
        s = s.Advanced(T0.AddMinutes(15));
        Assert.Equal(100, s.Percent);
        Assert.Null(s.StageEnds(Minute));
        // Once everyone is to go to the new version (Gitberth stopped right then), the swap goes on.
        Assert.Equal(RolloutStep.Everyone, s.Next(T0.AddMinutes(15), null, RolloutCounts.None, Minute));
    }

    [Fact]
    public void A_rigs_short_minute_makes_each_stage_short()
    {
        var s = RolloutState.Start(new RollingRelease { Stages = [new(50, 6)] }, "gb-shop_next", T0);
        var tenSeconds = TimeSpan.FromSeconds(10);
        Assert.Equal(T0.AddSeconds(60), s.StageEnds(tenSeconds));
        Assert.Equal(RolloutStep.Everyone, s.Next(T0.AddSeconds(60), null, RolloutCounts.None, tenSeconds));
        Assert.Contains("(1 minute on this Gitberth)", s.StageWords(tenSeconds), StringComparison.Ordinal);
        Assert.Equal("Stage 1 of 1: 50% of visitors go to the new version, for 6 minutes.", s.StageWords(Minute));
    }

    [Fact]
    public void By_hand_each_stage_waits_for_advance_however_long_it_lasts()
    {
        var s = RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 5)], Manual = true }, "gb-shop_next", T0);
        Assert.Null(s.StageEnds(Minute));
        Assert.Equal(RolloutStep.Stay, s.Next(T0.AddDays(3), null, RolloutCounts.None, Minute));
        Assert.Equal(RolloutStep.Next, s.Next(T0.AddMinutes(1), RolloutAsk.Advance, RolloutCounts.None, Minute));
        s = s.Advanced(T0.AddMinutes(1));
        Assert.Equal(RolloutStep.Everyone, s.Next(T0.AddMinutes(2), RolloutAsk.Advance, RolloutCounts.None, Minute));
        Assert.Equal("Stage 2 of 2: 50% of visitors go to the new version, until it's advanced.", s.StageWords(Minute));
    }

    [Fact]
    public void Roll_back_asked_or_by_the_rule_goes_back_and_the_rule_only_when_it_rolls_back_by_itself()
    {
        var s = RolloutState.Start(RollingRelease.Standard, "gb-shop_next", T0);
        Assert.Equal(RolloutStep.RollBack, s.Next(T0.AddSeconds(5), RolloutAsk.RollBack, RolloutCounts.None, Minute));
        var bad = Counts(40, 40, 360, 0);
        Assert.Equal(RolloutStep.RollBack, s.Next(T0.AddSeconds(5), null, bad, Minute));
        // Roll back wins over Advance's time being up.
        Assert.Equal(RolloutStep.RollBack, s.Next(T0.AddMinutes(10), null, bad, Minute));
        var trusting = RolloutState.Start(RollingRelease.Standard with { AutoRollback = false }, "gb-shop_next", T0);
        Assert.Equal(RolloutStep.Stay, trusting.Next(T0.AddSeconds(5), null, bad, Minute));
        Assert.Equal(RolloutStep.RollBack, trusting.Next(T0.AddSeconds(5), RolloutAsk.RollBack, bad, Minute));
    }

    [Fact]
    public void A_release_on_its_deploys_row_reads_back_where_it_was()
    {
        var s = RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 10)], AutoRollback = false }, "gb-shop_next", T0).Advanced(T0.AddMinutes(5));
        var back = RolloutState.FromJson(RolloutState.ToJson(s))!;
        Assert.Equal((1, T0.AddMinutes(5), T0, "gb-shop_next", false), (back.Stage, back.StageAt, back.StartedAt, back.Candidate, back.AutoRollback));
        Assert.Equal(s.Stages, back.Stages);
        Assert.True(back.Running);
        var ended = back with { Ended = RolloutEnd.RolledBack, EndedAt = T0.AddMinutes(6), Why = "Rolled back by hand", Counts = Counts(3, 0, 30, 1) };
        var json = RolloutState.ToJson(ended);
        Assert.Contains("\"ended\":\"rolledBack\"", json, StringComparison.Ordinal);
        Assert.Contains("\"newRequests\":3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("newShare", json, StringComparison.Ordinal);
        var again = RolloutState.FromJson(json)!;
        Assert.False(again.Running);
        Assert.Equal(Counts(3, 0, 30, 1), again.Counts);
        Assert.Null(RolloutState.FromJson("{nope"));
    }

    // ---- the rule ----

    [Theory]
    [InlineData(19, 19, 0, 0, false)]     // too few requests to the new version
    [InlineData(100, 4, 0, 0, false)]     // too few errors
    [InlineData(200, 9, 0, 0, false)]     // 4.5%: under 5%
    [InlineData(100, 10, 100, 4, false)]  // 10% against 4%: under 3 times
    [InlineData(100, 10, 0, 0, true)]     // 10%, and the running version had no requests (none of them errors)
    [InlineData(100, 30, 100, 10, true)]  // exactly 3 times (30% against 10%)
    [InlineData(20, 5, 1000, 0, true)]    // the least that rolls back
    public void The_rule_rolls_back_only_with_enough_requests_and_errors_well_above_the_running_versions(long nr, long ne, long or, long oe, bool rolls) =>
        Assert.Equal(rolls, RolloutRule.Breached(Counts(nr, ne, or, oe)));

    [Fact]
    public void Both_versions_counts_in_words()
    {
        var c = Counts(120, 3, 1080, 2);
        Assert.Equal(0.1, c.NewPart, 3);
        Assert.Equal("new version: 120 requests, 3 server errors (2.5%); running version: 1,080 requests, 2 server errors (0.2%)", c.Words());
        Assert.Equal("under 0.1%", Rollouts.Percent(1.0 / 1080));
        Assert.True(Rollouts.RolledBack("Rolled back by itself: the new version's share of server errors went well above the running version's"));
        Assert.False(Rollouts.RolledBack("docker run failed"));
    }

    [Fact]
    public void A_rolled_back_release_is_told_as_one_and_its_commit_status_says_so()
    {
        const string why = "Rolled back by itself: the new version's share of server errors went well above the running version's (new version: 40 requests, 38 server errors (95%); running version: 300 requests, 1 server error (0.3%)).";
        var report = new DeployReport(7, 57, DeployTrigger.Webhook, "2222222222222222222222222222222222222222", DeployStatus.RolledBack, why);
        Assert.Equal(Notifications.NotifyEvent.DeployFailed, Notifications.DeployNotifier.EventFor(report));
        var notice = Notifications.DeployNotifier.Build(report, Notifications.NotifyEvent.DeployFailed, "shop", "gb-shop", false, null, null, T0);
        Assert.Equal("shop: its rolling release was rolled back", notice.Title);
        Assert.Contains("so everyone is on the previous version again", notice.Text, StringComparison.Ordinal);
        Assert.Contains("38 server errors (95%)", notice.Text, StringComparison.Ordinal);
        // A new version that failed its checks is told as before.
        var failed = Notifications.DeployNotifier.Build(report with { Error = "gb-shop stopped before it opened port 3000." }, Notifications.NotifyEvent.DeployFailed, "shop", "gb-shop", false, null, null, T0);
        Assert.Equal("shop: the new version didn't pass its checks", failed.Title);
        Assert.Equal("The rolling release was rolled back; the previous version still runs",
            GitHubReports.Status(DeployStatus.RolledBack, why, "Gitberth: shop", null, null, preview: false).Description);
        Assert.Equal("The new version didn't pass its checks; the previous one still runs",
            GitHubReports.Status(DeployStatus.RolledBack, "gb-shop stopped.", "Gitberth: shop", null, null, preview: false).Description);
    }

    // ---- which apps can't ----

    [Fact]
    public void Which_apps_cant_roll_out_and_why()
    {
        AppDefinition App()
        {
            var app = new AppDefinition { Name = "shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            app.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3000, IsWeb = true });
            return app;
        }
        Assert.Null(RolloutRules.WhyNot(App(), hasDomain: true));
        Assert.Contains("no domain", RolloutRules.WhyNot(App(), hasDomain: false), StringComparison.Ordinal);
        var volume = App();
        volume.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        Assert.Contains("has a volume", RolloutRules.WhyNot(volume, true), StringComparison.Ordinal);
        var compose = App();
        compose.ComposeFile = "compose.yaml";
        Assert.Contains("Compose", RolloutRules.WhyNot(compose, true), StringComparison.Ordinal);
        var preview = App();
        preview.ParentAppId = 3;
        Assert.Contains("production's", RolloutRules.WhyNot(preview, true), StringComparison.Ordinal);
        var server = App();
        server.EngineId = "pve";
        Assert.Contains("on a server", RolloutRules.WhyNot(server, true), StringComparison.Ordinal);
        var noWeb = App();
        noWeb.Ports.Clear();
        Assert.Contains("no web port", RolloutRules.WhyNot(noWeb, true), StringComparison.Ordinal);
        var inside = App();
        inside.Ports[0].Access = PortAccess.Internal;
        Assert.Contains("Internal", RolloutRules.WhyNot(inside, true), StringComparison.Ordinal);
        var straight = App();
        straight.ThroughEdge = false;
        Assert.Contains("edge", RolloutRules.WhyNot(straight, true), StringComparison.Ordinal);
        var image = App();
        image.Source = Apps.AppSource.Registry;
        Assert.Contains("only the deploys", RolloutRules.WhyNot(image, true), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_deploys_that_bring_a_new_version_roll_out()
    {
        foreach (var t in new[] { DeployTrigger.Manual, DeployTrigger.Poll, DeployTrigger.Webhook, DeployTrigger.Retry, DeployTrigger.Promote, DeployTrigger.Hook, DeployTrigger.Upload, DeployTrigger.BaseImage })
            Assert.True(DeployPipeline.Rolls(t), t.ToString());
        foreach (var t in new[] { DeployTrigger.Rollback, DeployTrigger.Start, DeployTrigger.Restart, DeployTrigger.ConfigChange, DeployTrigger.Recover, DeployTrigger.Created })
            Assert.False(DeployPipeline.Rolls(t), t.ToString());
    }

    // ---- the edge's split ----

    [Fact]
    public void A_visitor_on_the_new_version_stays_there_as_its_share_grows()
    {
        // A bucket below a stage's share goes to the new version: every bucket of a smaller share is in a bigger one's, so
        // only visitors of the running version move as the release advances, never back.
        var shares = new[] { 1, 10, 25, 50, 99 };
        for (var n = 1; n < shares.Length; n++)
            Assert.Superset(Rollouts.Buckets(shares[n - 1]).ToHashSet(), Rollouts.Buckets(shares[n]).ToHashSet());
        Assert.Equal(Enumerable.Range(0, 10), Rollouts.Buckets(10));
        Assert.Empty(Rollouts.Buckets(0));
        Assert.Equal(100, Rollouts.Buckets(150).Count());
        // At the edge: the same bucket is the new version's at 10% and at 50%, and bucket 10 joins it at 50% only.
        string MapOf(int percent) => NginxRouting.RolloutHttp(new Dictionary<int, (string, string, int, int)> { [7] = ("gbup-old", "gbup-new", percent, 57) });
        Assert.Contains("    9 \"http://gbup-new\";", MapOf(10));
        Assert.DoesNotContain("    10 \"http://gbup-new\";", MapOf(10));
        Assert.Contains("    9 \"http://gbup-new\";", MapOf(50));
        Assert.Contains("    10 \"http://gbup-new\";", MapOf(50));
    }

    [Fact]
    public void The_edge_splits_the_visitors_by_bucket_and_logs_each_version()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", null, 7, Logged: true,
            Rollout: new EdgeRollout("http://gb-shop_next:3000", 25, 57))]);
        var old = NginxRouting.UpstreamOf("http://gb-shop:3000")!.Value;
        var next = NginxRouting.UpstreamOf("http://gb-shop_next:3000")!.Value;
        Assert.Equal("gb-shop_next:3000 resolve", next.Server);
        Assert.Contains($"upstream {next.Name} {{\n    zone {next.Name} 64k;\n    server gb-shop_next:3000 resolve;\n    keepalive 16;\n}}\n", conf);
        Assert.Contains($"upstream {old.Name} {{", conf);
        // The visitor's bucket: the edge's cookie (0 to 99) when it came with one, else a hash of address and browser.
        Assert.Contains("map $cookie_gb_rollout $gb_rrc {\n    \"~^(?<gb_rrv>[0-9]{1,2})$\" $gb_rrv;\n    default \"\";\n}", conf);
        Assert.Contains("split_clients \"${gb_lip}${http_user_agent}\" $gb_rrh {\n    1% 0;\n    1% 1;\n", conf);
        Assert.Contains("    1% 98;\n    * 99;\n}", conf);
        Assert.Contains("map $gb_rrc $gb_rrb {\n    \"\" $gb_rrh;\n    default $gb_rrc;\n}", conf);
        Assert.Contains("map $gb_rrc $gb_rrset {\n    \"\" \"gb_rollout=$gb_rrh; Path=/; Max-Age=86400; SameSite=Lax; HttpOnly\";\n    default \"\";\n}", conf);
        // Buckets 0 to 24 go to the new version (25%), the rest to the running one; each version's log label names the deploy.
        Assert.Contains($"map $gb_rrb $gb_rup7 {{\n    0 \"http://{next.Name}\";\n", conf);
        Assert.Contains($"    24 \"http://{next.Name}\";\n    default \"http://{old.Name}\";\n}}", conf);
        Assert.DoesNotContain($"    25 \"http://{next.Name}\";", conf);
        Assert.Contains("map $gb_rrb $gb_rv7 {\n    0 \"n:57\";\n", conf);
        Assert.Contains("    24 \"n:57\";\n    default \"o:57\";\n}", conf);
        Assert.Contains("map $gb_app $gb_rv {\n    \"7\" $gb_rv7;\n    default \"\";\n}", conf);
        // The app's server picks its upstream by bucket and gives a visitor without a bucket the cookie.
        Assert.Contains("set $gb_up $gb_rup7;\n    add_header Set-Cookie $gb_rrset always;\n", conf);
        Assert.DoesNotContain($"set $gb_up \"http://{old.Name}\";", conf);
        Assert.Contains(NginxRouting.RollingAppLogFormat, conf);
        Assert.Contains("\"rv\":\"$gb_rv\"", NginxRouting.RollingAppLogFormat);
        Assert.DoesNotContain(NginxRouting.AppLogFormat, conf);
    }

    [Fact]
    public void An_app_whose_analytics_are_off_still_logs_each_versions_status_during_its_release()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", null, 7, Logged: false,
            Rollout: new EdgeRollout("http://gb-shop_next:3000", 10, 57))]);
        Assert.Contains("server_name shop.example.com;\n    access_log /dev/stdout gb_roll;\n    set $gb_app \"7\";", conf);
        Assert.Contains(NginxRouting.RollLogFormat, conf);
        Assert.Equal("log_format gb_roll escape=json '{\"t\":$msec,\"app\":\"$gb_app\",\"rv\":\"$gb_rv\",\"s\":$status}';\n", NginxRouting.RollLogFormat);
        // No visitor data in it, and no app line format at all.
        Assert.DoesNotContain("log_format gb_app ", conf);
    }

    [Fact]
    public void Without_a_release_the_edge_is_as_before_and_a_release_it_cant_reach_isnt_split()
    {
        var plain = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", null, 7, Logged: true)]);
        Assert.DoesNotContain("split_clients", plain);
        Assert.DoesNotContain("gb_rollout", plain);
        Assert.Contains(NginxRouting.AppLogFormat, plain);
        // A new version at no address the edge can have an upstream for: the running one keeps every visitor.
        var odd = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", null, 7, Logged: true,
            Rollout: new EdgeRollout("ftp://nowhere", 25, 57))]);
        Assert.DoesNotContain("split_clients", odd);
        Assert.Contains("set $gb_up \"http://", odd);
        // Nor a share out of range.
        Assert.DoesNotContain("split_clients", NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", null, 7, Logged: true,
            Rollout: new EdgeRollout("http://gb-shop_next:3000", 100, 57))]));
    }

    // ---- each version's answers counted apart ----

    [Fact]
    public void A_line_says_which_version_answered()
    {
        var line = EdgeLogLine.Parse("""{"t":1766318400.5,"app":"7","rv":"n:57","host":"shop.example.com","m":"GET","p":"/","s":503,"b":10,"rt":0.01,"ut":"0.01","ref":"","ua":"x","cc":"US","ip":"198.51.100.0","ct":"text/html","pu":"","sp":""}""")!;
        Assert.Equal("n:57", line.Rollout);
        Assert.False(line.RolloutOnly);
        Assert.Equal((57, true), EdgeLogLine.RolloutOf(line.Rollout));
        Assert.Equal((57, false), EdgeLogLine.RolloutOf("o:57"));
        Assert.Null(EdgeLogLine.RolloutOf("x:57"));
        Assert.Null(EdgeLogLine.RolloutOf("n:"));
        Assert.Null(EdgeLogLine.RolloutOf("n:-3"));
        // An app without a release says nothing; one whose analytics are off logs only what the release counts.
        Assert.Null(EdgeLogLine.Parse("""{"t":1766318400.5,"app":"7","rv":"","host":"h","s":200}""")!.Rollout);
        var roll = EdgeLogLine.Parse("""{"t":1766318400.5,"app":"7","rv":"o:57","s":200}""")!;
        Assert.True(roll.RolloutOnly);
        Assert.Equal("o:57", roll.Rollout);
    }

    [Fact]
    public async Task Each_versions_requests_and_server_errors_are_counted_and_kept_with_the_cursor()
    {
        var store = new AnalyticsStore(Path.Combine(_dir, "analytics.db"));
        var counter = new AnalyticsCounter(store);
        EdgeLogLine Line(string rv, int status, string? view = null) =>
            new(T0, 7, null, "shop.example.com", "GET", "/", status, 10, 5, 4, "", "x", "US", "198.51.100.0", "text/html", "", view, rv);
        await counter.AddAsync(Line("n:57", 200), "a:7", T0.AddSeconds(1));
        await counter.AddAsync(Line("n:57", 502), "a:7", T0.AddSeconds(2));
        await counter.AddAsync(Line("o:57", 200), "a:7", T0.AddSeconds(3));
        // A line counted for the release alone (an app whose analytics are off), and a posted view, which isn't the app's answer.
        await counter.PassAsync(T0.AddSeconds(4), Line("o:57", 500) with { RolloutOnly = true }, CancellationToken.None);
        await counter.AddAsync(Line("n:57", 204, view: """{"o":"/x"}"""), "a:7", T0.AddSeconds(5));
        await counter.FlushAsync(T0.AddMinutes(1));
        Assert.Equal(Counts(2, 1, 2, 1), await store.RolloutAsync(57));
        Assert.Equal(T0.AddSeconds(5), await store.CursorAsync());
        Assert.Equal(RolloutCounts.None, await store.RolloutAsync(58));
        // More of the same deploy add up.
        await counter.AddAsync(Line("n:57", 500), "a:7", T0.AddSeconds(6));
        await counter.FlushAsync(T0.AddMinutes(1));
        Assert.Equal(Counts(3, 2, 2, 1), await store.RolloutAsync(57));
    }

    [Fact]
    public async Task A_line_of_an_app_whose_analytics_are_off_counts_for_its_release_alone()
    {
        var store = new AnalyticsStore(Path.Combine(_dir, "analytics.db"));
        var counter = new AnalyticsCounter(store);
        using var rig = new AppsRig();
        var follower = new EdgeLogFollower(rig.Home, null!, rig.Domains, store, counter, rig.Db, NullLogger<EdgeLogFollower>.Instance);
        await using (var db = rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Analytics, false));
        var at = DateTime.UtcNow;
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, at, $$"""{"t":1766318400.5,"app":"{{rig.OrbId}}","rv":"n:57","s":500}"""), at.AddMinutes(-1), CancellationToken.None);
        await follower.AcceptAsync(new RawLine(LogStreamKind.Stdout, at.AddSeconds(1),
            $$"""{"t":1766318400.5,"app":"{{rig.OrbId}}","rv":"o:57","host":"orb.example.com","m":"GET","p":"/","s":200,"b":1,"rt":0.01,"ut":"0.01","ref":"","ua":"x","cc":"US","ip":"198.51.100.0","ct":"text/html","pu":"","sp":""}"""),
            at.AddMinutes(-1), CancellationToken.None);
        await counter.FlushAsync(at);
        Assert.Equal(Counts(1, 1, 1, 0), await store.RolloutAsync(57));
        // Nothing of it in the app's analytics.
        Assert.Empty(await store.TrafficAsync($"a:{rig.OrbId}", AnalyticsStore.Minute, 0));
    }

    // ---- Advance, Roll back, Stop and Restart, and a restart of Gitberth ----

    private static async Task<int> RollingDeployAsync(AppsRig rig, RolloutState state, DeployStatus status = DeployStatus.RollingOut)
    {
        await using var db = rig.Db.CreateDbContext();
        var dep = new Deployment { AppId = rig.OrbId, Trigger = DeployTrigger.Poll, Status = status, CommitSha = "2222222222222222222222222222222222222222",
            ImageTag = "gitberth/orb:2222222", QueuedAt = DateTime.UtcNow.AddMinutes(-3), StartedAt = DateTime.UtcNow.AddMinutes(-3), Rollout = RolloutState.ToJson(state) };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return dep.Id;
    }

    [Fact]
    public async Task Advance_and_roll_back_are_asked_of_the_release_under_way_and_said_when_there_is_none()
    {
        using var rig = new AppsRig();
        Assert.Contains("has no rolling release under way", await rig.Actions.AskRolloutAsync(rig.OrbId, RolloutAsk.Advance), StringComparison.Ordinal);
        var id = await RollingDeployAsync(rig, RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 5)] }, "gb-orb_next", DateTime.UtcNow));
        Assert.Null(await rig.Actions.AskRolloutAsync(rig.OrbId, RolloutAsk.Advance));
        await using (var db = rig.Db.CreateDbContext())
            Assert.Equal(RolloutAsk.Advance, (await db.Deployments.SingleAsync(d => d.Id == id)).RolloutAsk);
        var view = await rig.Actions.RolloutAsync(rig.OrbId);
        Assert.NotNull(view);
        Assert.Equal((id, RolloutAsk.Advance, 10), (view.DeploymentId, view.Asked, view.State.Percent));
        Assert.Null(await rig.Actions.AskRolloutAsync(rig.OrbId, RolloutAsk.RollBack));
        await using (var db = rig.Db.CreateDbContext())
            Assert.Equal(RolloutAsk.RollBack, (await db.Deployments.SingleAsync(d => d.Id == id)).RolloutAsk);
        // Restart waits for it: one of the two versions alone isn't restarted.
        Assert.Contains("A rolling release is under way", await rig.Actions.RestartAsync(rig.OrbId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_restart_a_release_under_way_is_queued_again_to_go_on_where_it_was()
    {
        using var rig = new AppsRig();
        var seen = new ConcurrentBag<DeployRequest>();
        var queue = new DeployQueue(rig.Pipeline, new LiveLogHub(), rig.Db, new Running(), NullLogger<DeployQueue>.Instance)
        {
            Runner = (request, _) =>
            {
                seen.Add(request);
                return Task.CompletedTask;
            },
        };
        var actions = new AppActions(rig.Db, queue, rig.Home, rig.AppLocks, rig.Options, rig.RepoVariables, rig.Domains, rig.Restarts, rig.Apps, NullLogger<AppActions>.Instance);
        var state = RolloutState.Start(RollingRelease.Standard, "gb-orb_next", DateTime.UtcNow.AddMinutes(-2));
        var id = await RollingDeployAsync(rig, state);
        // One that ended already isn't.
        await RollingDeployAsync(rig, state with { Ended = RolloutEnd.Done }, DeployStatus.Succeeded);

        // Until it's taken up, the edge keeps splitting: a queued release is still under way.
        await using (var db = rig.Db.CreateDbContext())
            Assert.Equal([rig.OrbId], (await DomainService.RollingAsync(db, CancellationToken.None)).Keys);
        Assert.Equal([id], await actions.ResumeRolloutsAsync(DateTime.UtcNow));
        await Eventually.UntilAsync(() => !seen.IsEmpty, "the queue to run the resumed deploy");
        var request = Assert.Single(seen);
        Assert.Equal((rig.OrbId, id, false, "gitberth/orb:2222222", true), (request.AppId, request.DeploymentId, request.Build, request.Image, request.Resume));
        await using (var db = rig.Db.CreateDbContext())
        {
            Assert.Equal(DeployStatus.Queued, (await db.Deployments.SingleAsync(d => d.Id == id)).Status);
            var rolling = await DomainService.RollingAsync(db, CancellationToken.None);
            Assert.Equal((id, "gb-orb_next"), (rolling[rig.OrbId].Deployment, rolling[rig.OrbId].State.Candidate));
        }
        // Once only: it's not rolling out (queued) when start-up looks again.
        Assert.Empty(await actions.ResumeRolloutsAsync(DateTime.UtcNow));
    }

    [Fact]
    public async Task The_deploys_tools_say_where_its_release_is()
    {
        var s = RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 5)] }, "gb-orb_next", T0);
        var dep = new Deployment { Id = 9, AppId = 1, Status = DeployStatus.RollingOut, Rollout = RolloutState.ToJson(s) };
        var result = System.Text.Json.JsonSerializer.Serialize(Agents.AgentContext.DeployResult(dep));
        Assert.Contains("\"finished\":false", result, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"rolling_out\"", result, StringComparison.Ordinal);
        Assert.Contains("\"new_version_percent\":10", result, StringComparison.Ordinal);
        var ended = new Deployment { Id = 9, AppId = 1, Status = DeployStatus.RolledBack, Rollout = RolloutState.ToJson(s with { Ended = RolloutEnd.RolledBack, Counts = Counts(25, 25, 200, 0) }) };
        var back = System.Text.Json.JsonSerializer.Serialize(Agents.AgentContext.DeployResult(ended));
        Assert.Contains("\"state\":\"rolled_back\"", back, StringComparison.Ordinal);
        Assert.Contains("\"new_errors\":25", back, StringComparison.Ordinal);
        await Task.CompletedTask;
    }
}
