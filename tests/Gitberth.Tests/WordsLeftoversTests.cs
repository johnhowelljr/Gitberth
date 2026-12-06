using System.Reflection;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Backup;
using Gitberth.Components.Shared;
using Gitberth.Components.Shared.Network;
using Gitberth.Data;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Http;

namespace Gitberth.Tests;

/// <summary>
/// The words the pages, the audit log and the Activity tab use for the cases nothing else showed yet: each actor kind's
/// icon and name, each upload problem's title, a registry's tag list that won't come, a change's KEEPS values and list
/// fields item by item, a port held by SSH or a host program, the health chart's longer ranges, a drain's transport, a
/// variable whose only change is its marks. Pure, but for the Activity tab's own reads.
/// </summary>
public sealed class WordsLeftoversTests
{
    [Fact]
    public void Every_actor_kind_has_its_icon_and_name_and_a_kind_gitberth_doesnt_know_reads_as_gitberth()
    {
        foreach (var kind in Enum.GetValues<AuditActorKind>())
        {
            Assert.False(string.IsNullOrEmpty(AuditLook.ActorIcon(kind)));
            Assert.False(string.IsNullOrEmpty(AuditLook.KindWords(kind)));
        }
        Assert.Equal(["Person", "API token", "Deploy hook", "GitHub", "GitLab", "Git host", "Docker", "Cloudflare", "Gitberth"],
            new[] { AuditActorKind.User, AuditActorKind.ApiToken, AuditActorKind.DeployHook, AuditActorKind.GitHub, AuditActorKind.GitLab, AuditActorKind.GitHost,
                AuditActorKind.Docker, AuditActorKind.Cloudflare, AuditActorKind.Gitberth }.Select(AuditLook.KindWords));
        // A kind a newer Gitberth wrote: the robot's icon, as for Gitberth's own.
        Assert.Equal(AuditLook.ActorIcon(AuditActorKind.Gitberth), AuditLook.ActorIcon((AuditActorKind)99));

        Assert.Equal("MCP · 10.1.1.5", AuditLook.ActorSub(new AuditActor(AuditActorKind.ApiToken, "ci", AuditVia.Mcp, "10.1.1.5")));
        Assert.Equal("API", AuditLook.ActorSub(new AuditActor(AuditActorKind.ApiToken, "ci", AuditVia.Api)));
        Assert.Equal("", AuditLook.ActorSub(AuditActor.Gitberth));
        Assert.Equal("in the last 30 days", AuditLook.RangeWords(AuditRange.Month));

        Assert.Equal("the deploy hook cms", AuditActors.Describe(new AuditActor(AuditActorKind.DeployHook, "cms", AuditVia.Hook)));
        Assert.Equal(["docker."], AuditAreas.Of(AuditArea.Outside).Include);
        Assert.Empty(AuditAreas.Of(AuditArea.Outside).Exclude);
    }

    [Fact]
    public void The_audit_filters_read_and_write_a_month_and_every_area_by_its_key()
    {
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now.AddDays(-30), new AuditFilter { Range = AuditRange.Month }.ToQuery(now).From);
        Assert.Equal("month", AuditFilter.RangeKey(AuditRange.Month));
        Assert.Equal("week", AuditFilter.RangeKey(AuditRange.Week));
        Assert.Equal(AuditRange.Month, AuditFilter.ParseRange("30d"));
        Assert.Equal([AuditArea.Apps, AuditArea.Domains, AuditArea.Settings], new[] { "apps", " Domains ", "SETTINGS" }.Select(a => AuditFilter.ParseArea(a)!.Value));
    }

    [Fact]
    public void A_browser_that_picked_up_its_new_sign_in_is_recorded_with_where_it_came_from()
    {
        var audit = new AuditLog();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.1.1.5");

        AuditEndpoints.Renewed(audit, "admin", context);

        var entry = Assert.Single(audit.QueryAsync(new AuditQuery()).GetAwaiter().GetResult().Entries);
        Assert.Equal(("auth.renewed", "admin was signed in again after changing the password from 10.1.1.5.", "admin"), (entry.Action, entry.Summary, entry.Target));
    }

    [Fact]
    public void A_retry_and_a_trigger_gitberth_doesnt_know_have_their_words()
    {
        var retry = new Deployment { Id = 7, Trigger = DeployTrigger.Retry, CommitSha = "abcdef1234" };
        Assert.Equal("Queued another try of web (abcdef1), whose last build failed.", AuditText.Queued("web", retry));
        Assert.Equal("retry", AuditText.Trigger(DeployTrigger.Retry));
        Assert.Equal("99", AuditText.Trigger((DeployTrigger)99));
    }

    [Fact]
    public void The_longer_chart_ranges_say_how_their_points_are_made()
    {
        Assert.Equal("Last 7 days · every hour", ChartRanges.Sub(ChartRange.Week));
        Assert.Equal("Last 30 days · every hour", ChartRanges.Sub(ChartRange.Month));
        Assert.Equal("Last 90 days · every 3 hours", ChartRanges.Sub(ChartRange.Quarter));
        Assert.Equal(", averaged over 3 hours", ChartRanges.Averaged(ChartRange.Quarter));
    }

    [Fact]
    public void A_container_that_ran_out_of_memory_or_exited_by_itself_and_stayed_down_is_marked_so()
    {
        var t0 = new DateTime(2026, 11, 2, 17, 0, 0, DateTimeKind.Utc);
        ContainerEvent E(double s, string action, int? exit = null) => new(t0.AddSeconds(s), "a", "gb-web", action, exit, null, null, null);

        var (oom, _) = EventMarks.For([E(10, "oom"), E(10.01, "die", 137)], t0, t0.AddHours(1), running: false);
        Assert.Equal(("Out of memory", "Ran out of memory and stopped", MarkTone.Danger), (oom[0].Label, oom[0].Detail, oom[0].Tone));

        var (exited, _) = EventMarks.For([E(10, "die", 0)], t0, t0.AddHours(1), running: false);
        Assert.Equal(("Exited", "Its process ended (exit code 0)", MarkTone.Neutral), (exited[0].Label, exited[0].Detail, exited[0].Tone));
    }

    [Fact]
    public void A_drain_says_its_transport_its_target_and_the_apps_it_covers()
    {
        Assert.Equal("gitberth", DrainFormats.StreamName(LogStreamKind.Marker));
        Assert.Equal("TCP", DrainText.TransportName(SyslogTransport.Tcp));
        Assert.Equal("logs.lan:514 over TCP", DrainText.Target(new LogDrain { Kind = DrainKind.Syslog, Host = "logs.lan", Transport = SyslogTransport.Tcp }));
        // A URL that isn't one shows nothing rather than a part of it.
        Assert.Equal("", DrainText.Target(new LogDrain { Kind = DrainKind.Http, Url = "not a url" }));
        Assert.Equal("No app", DrainText.Covered(new LogDrain { AllApps = false }));
        Assert.Equal("web, api and jobs", DrainText.Covered(new LogDrain { AllApps = false, Apps = [new("web", ["a"]), new("api", ["b"]), new("jobs", ["c"])] }));
    }

    [Fact]
    public void The_pages_words_for_the_rarer_states()
    {
        Assert.Equal(("Needs a decision", "serious"), (AppStatus.Of(AppState.NeedsDecision).Word, AppStatus.Of(AppState.NeedsDecision).Tone));
        Assert.Equal("for 5 h", AppStatus.Long(TimeSpan.FromHours(5)));
        Assert.Equal("All", EnvScopes.Label((EnvScope)99));

        var failed = new AutoBackupRun(new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Utc), false, false, 0, 0, null, null);
        Assert.Equal("The last backup, 28 Nov 2026 03:00, failed: it didn't say why.", AutoBackupView.Last(failed, TimeZoneInfo.Utc));

        Assert.Equal("The file wasn't uploaded: Gitberth answered 302.", BackupText.UploadFailed(302, null));
        Assert.Equal(["Wrong passphrase", "Made by a newer Gitberth", "Not now", "It can't be restored"],
            new[] { UploadProblem.WrongPassphrase, UploadProblem.TooNew, UploadProblem.NotEmpty, (UploadProblem)99 }.Select(BackupText.CheckTitle));
        Assert.Equal("Worth knowing", BackupText.WarningTitle((RestoreWarningKind)99));

        var now = DateTime.UtcNow;
        Assert.Equal("Docker Hub asked Gitberth to wait before searching again. Type the image's full name meanwhile.",
            ImagePickerText.SearchProblem(LookupProblem.RateLimited, null, null, now));
        Assert.Equal(
        [
            "The registry has no such image. Type the tag instead.",
            "The registry wants a sign-in to list its tags: add one in Settings › Registries. Type the tag instead.",
            "The registry can't be reached from this host, so its tags can't be listed. Type the tag instead.",
            "The registry asked Gitberth to wait before listing tags again. Type the tag instead.",
            "The registry didn't list the image's tags. Type the tag instead.",
        ], new[] { LookupProblem.NotFound, LookupProblem.NeedsSignIn, LookupProblem.Unreachable, LookupProblem.RateLimited, LookupProblem.Failed }
            .Select(p => ImagePickerText.TagsProblem(p, null, null, now)));

        Assert.Contains("astro", LogoCatalog.Slugs);
        // A name with no word that starts with a letter or digit keeps its own first two.
        Assert.Equal("", LogoCatalog.Monogram("--"));
        Assert.Equal("Changing web", ChangeText.Running(ChangeForm.Live, "web"));
    }

    [Fact]
    public void A_keeps_chip_shows_the_entrypoint_folder_user_and_labels_it_keeps()
    {
        var own = new ContainerSettings
        {
            Image = "acme/web:2", Entrypoint = ["/entry.sh", "--token", "s3cr3t-token-1"], WorkingDir = "/srv/app", User = "1000:1000",
            Labels = new Dictionary<string, string> { ["team"] = "media" },
        };
        var bare = new ContainerSettings { Image = "acme/web:2", Labels = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" } };
        Assert.Equal(("Entrypoint", "/entry.sh --token ••••••", true), ChangeText.KeepWithValue("Entrypoint", "web", own, []) is var e ? (e.Label, e.Value?[..18] + "••••••", e.Mono) : default);
        Assert.Equal(("Entrypoint", "the image's", false), ChangeText.KeepWithValue("Entrypoint", "web", bare, []));
        Assert.Equal(("Working directory", "/srv/app", true), ChangeText.KeepWithValue("Working directory", "web", own, []));
        Assert.Equal(("Working directory", "the image's", false), ChangeText.KeepWithValue("Working directory", "web", bare, []));
        Assert.Equal(("User", "1000:1000", true), ChangeText.KeepWithValue("User", "web", own, []));
        Assert.Equal(("User", "the image's", false), ChangeText.KeepWithValue("User", "web", bare, []));
        Assert.Equal(("Labels", "1 label", false), ChangeText.KeepWithValue("Labels", "web", own, []));
        Assert.Equal(("Labels", "2 labels", false), ChangeText.KeepWithValue("Labels", "web", bare, []));
    }

    [Fact]
    public void Every_list_setting_is_compared_item_by_item()
    {
        var before = new ContainerSettings
        {
            Image = "acme/web:2", Sysctls = new Dictionary<string, string> { ["net.core.somaxconn"] = "1024" }, ExtraHosts = ["db:10.0.0.5"],
            Dns = ["1.1.1.1"], DnsSearch = ["lan"], DnsOptions = ["ndots:2"], SecurityOpt = ["no-new-privileges:true"], CapAdd = ["NET_ADMIN"], CapDrop = ["MKNOD"],
            Devices = [new DeviceSetting("/dev/fuse", "/dev/fuse")], Ulimits = [new UlimitSetting("nofile", 1024, 4096)],
        };
        var after = new ContainerSettings { Image = "acme/web:2" };
        var expected = new Dictionary<SettingField, string[]>
        {
            [SettingField.Sysctls] = ["net.core.somaxconn=1024"],
            [SettingField.ExtraHosts] = ["db:10.0.0.5"],
            [SettingField.Dns] = ["1.1.1.1", "search lan", "option ndots:2"],
            [SettingField.SecurityOpt] = ["no-new-privileges:true"],
            [SettingField.Capabilities] = ["+NET_ADMIN", "-MKNOD"],
            [SettingField.Devices] = ["/dev/fuse → /dev/fuse"],
            [SettingField.Ulimits] = ["nofile 1024:4096"],
        };
        foreach (var (field, gone) in expected)
        {
            var change = ChangeText.ListChange(field, before, after, []);
            Assert.NotNull(change);
            Assert.Equal(gone, change.Value.Gone);
            Assert.Empty(change.Value.New);
        }
    }

    [Fact]
    public void A_custom_address_row_and_the_databases_ports_have_their_words()
    {
        Assert.Equal("MySQL", PortServices.Name(3306, "tcp"));
        Assert.Equal("MongoDB", PortServices.Name(27017, "tcp"));

        var draft = ContainerPortsDraft.From(DockerFixtures.Inspect("sample-index"), [], []);
        draft.Rows.Clear();
        draft.Rows.Add(new ContainerPortRow { ContainerPort = 80, Protocol = "tcp", Access = PortAccess.Custom, HostPort = 8080, HostIp = " 10.1.1.80 " });
        draft.Rows.Add(new ContainerPortRow { ContainerPort = 81, Protocol = "tcp", Access = PortAccess.Custom, HostPort = 8080, HostIp = "10.1.1.80" });
        Assert.Contains(draft.Problems(), p => p.Field == PortField.HostPort);
    }

    [Fact]
    public void A_host_port_held_by_ssh_dockers_api_a_host_program_or_a_route_says_who()
    {
        HostPortCheck Held(int port, HostPortUser kind, string who) =>
            new(port, "tcp", new HostPortUse(port, "tcp", "", kind, who, null, null, HostPortState.Listening), (32768, 60999));
        Assert.Equal("22 is SSH on the host; 23 is free.", HostPortText.WhyNotOwn(22, 23, p => Held(p, HostPortUser.Reserved, HostPortMap.Ssh)));
        Assert.Equal("2375 is Docker's API on the host; 2376 is free.", HostPortText.WhyNotOwn(2375, 2376, p => Held(p, HostPortUser.Reserved, "Docker")));
        Assert.Equal("9000 is used by a program on the host; 9001 is free.", HostPortText.WhyNotOwn(9000, 9001, p => Held(p, HostPortUser.HostProgram, "minio")));
        Assert.Equal("8080 is kept for the domain app.example.com; 8081 is free.", HostPortText.WhyNotOwn(8080, 8081, p => Held(p, HostPortUser.Route, "app.example.com")));
    }

    [Fact]
    public void The_reach_diagram_shows_an_unrouted_domain_and_a_custom_address()
    {
        var kanban = new ReachInput
        {
            Name = "kanban", Title = "kanban", Image = "gitberth/kanban:425df8a", LanHost = "10.1.1.80",
            Ports = [new PortRule(3000, "tcp", PortAccess.Internal), new PortRule(9229, "tcp", PortAccess.Custom, 9229, "10.1.1.80")], WebPort = 3000,
            Domains = ["app.harborlab.com"], Tunnel = new ReachTunnel("cloudflare-tunnel", HostNetwork: true, OnShared: false),
        };

        var m = ReachModel.Build(kanban);

        var internet = m.ThroughHost.Single(l => l.Source.Title == "Internet");
        Assert.Equal(("Not routed: no host port", true), (internet.Label, internet.Ghost));
        Assert.Equal("TCP · LAN · 10.1.1.80 only", m.HostPort!.Sub);
    }

    [Fact]
    public void A_ports_change_says_host_only_and_custom_ports_and_a_variables_marks()
    {
        Assert.Equal("80/tcp on the host only at 8080, 81/tcp on 10.1.1.80 at a random port", SettingsAudit.Ports(
        [
            new PortMapping { ContainerPort = 80, Protocol = "tcp", Access = PortAccess.HostOnly, HostPort = 8080 },
            new PortMapping { ContainerPort = 81, Protocol = "tcp", Access = PortAccess.Custom, HostIp = "10.1.1.80" },
        ]));

        var app = new AppSummary("gb-web", 1, "web", "gb-web", AppSource.Upload, ContainerRole.App, ImageOrigin.Built, "gitberth/web:1", null,
            AppState.Running, "Running", null, [], null, null, null, false, false, null);
        var entries = SettingsAudit.Variables(app, 1, "web",
            [new EnvSetting("API_KEY", "a", Secret: false), new EnvSetting("TOKEN", "b", Secret: true, BuildTime: true)],
            [new EnvSetting("API_KEY", "a", Secret: true, BuildTime: true), new EnvSetting("TOKEN", "b", Secret: false)],
            new HashSet<string>(), scoped: false).ToList();
        Assert.Equal(
        [
            "Changed the secret variable API_KEY of web: now secret and passed to the build.",
            "Changed the secret variable TOKEN of web: no longer secret and no longer passed to the build.",
        ], entries.Select(e => e.Summary));
    }

    [Fact]
    public void A_git_apps_fields_gitberth_never_compares_still_have_a_value()
    {
        // Changed leaves the image and the network mode out; the value of each is still its own.
        var key = typeof(GitAppSettings).GetMethod("Key", BindingFlags.NonPublic | BindingFlags.Static)!;
        var s = new ContainerSettings { Image = "acme/web:2", NetworkMode = "host" };
        Assert.Equal("acme/web:2", key.Invoke(null, [s, SettingField.Image]));
        Assert.Equal("host", key.Invoke(null, [s, SettingField.NetworkMode]));
        Assert.Equal("", key.Invoke(null, [s, (SettingField)999]));
    }
}
