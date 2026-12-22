using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Components.NewApp;
using Gitberth.Components.Pages;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Public;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Uptime;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// What the components' code, the public pages' words, the admin password, the data model and Program's entry left: each
/// container action's verb, a stop of Gitberth itself refused and an action that fails as a whole; the restart policies'
/// and an empty list's words; a mount put back as loaded, a health check put back to the image's, a check of no shell; the
/// created lead, a port for one address, a network mode of its own; a route's own note and any other; the status page's
/// banners, pills and bars; the down page's held and unknown reasons and its link to the status page; a password whose
/// stored hash is broken, one generated when none was given; an Activity entry's id, the design-time database, and
/// `gitberth --version`.
/// </summary>
public sealed class SmallBitsLeftoversTests
{
    private static AppSummary Summary(string key, ContainerRole role, AppSource source = AppSource.Existing) =>
        new(key, null, key, key, source, role, ImageOrigin.Registry, "nginx:1.27", null, AppState.Running, "Running", null, [], null, null, null, false, false, null);

    [Fact]
    public async Task Each_action_has_its_verb_and_one_that_cant_or_doesnt_go_through_says_why()
    {
        Assert.Equal(["Start", "Stop", "Restart", "Remove"], new[] { ContainerAction.Start, ContainerAction.Stop, ContainerAction.Restart, ContainerAction.Remove }.Select(AppCommands.Verb));

        await using var page = new PageRig();
        _ = page.Snackbar;
        var actions = page.Services.GetRequiredService<AppActions>();
        var containers = page.Services.GetRequiredService<ContainerService>();
        var dialogs = page.Services.GetRequiredService<IDialogService>();

        // Gitberth won't stop itself.
        Assert.False(await AppCommands.RunAsync(Summary("gitberth", ContainerRole.Self), ContainerAction.Stop, actions, containers, dialogs, page.Snackbar));
        Assert.Equal((Severity.Warning, "Gitberth can't stop or remove its own container. Use docker compose on the host for that."), page.Said[^1]);

        // The database can't be read as it's started: said, not thrown.
        await PageSteps.LoseAsync(page, "Apps");
        Assert.False(await AppCommands.RunAsync(Summary("gb-orb", ContainerRole.App, AppSource.Git), ContainerAction.Start, actions, containers, dialogs, page.Snackbar));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("Apps", page.Said[^1].Text, StringComparison.Ordinal);
        await PageSteps.FindAsync(page, "Apps");
    }

    [Fact]
    public void Lists_and_forms_say_what_they_hold()
    {
        Assert.Equal(["Always", "On failure", "–", "–"], new[] { "always", "on-failure", null, "" }.Select(AppFacts.RestartWords));
        Assert.Equal("", AppFacts.Names([]));

        // A mount put back as it was loaded; one added here has nothing to go back to.
        var loaded = new MountSetting(MountKind.Volume, "data", "/var/lib/data");
        var mount = new MountRowDraft { Kind = MountKind.Bind, Source = "/srv/x", Target = "/x", ReadOnly = true, Removed = true, Original = loaded };
        mount.Undo();
        Assert.Equal((loaded, false), (mount.ToSetting(), mount.Removed));
        var added = new MountRowDraft { Kind = MountKind.Tmpfs, Target = "/tmp/x" };
        added.Undo();
        Assert.Equal("/tmp/x", added.Target);

        // A custom check put back to the image's own.
        var draft = ContainerSettingsDraft.From(new ContainerSettings
        {
            Image = "nginx:1.27", NetworkMode = "bridge", Health = new HealthSetting(HealthMode.Custom, ["CMD-SHELL", "curl -f localhost"]),
        });
        draft.HealthMode = HealthMode.Image;
        Assert.Equal(new HealthSetting(), draft.ToSettings().Health);
        Assert.Equal(["", "/bin/check --fast"], new IReadOnlyList<string>[] { ["NONE"], ["/bin/check", "--fast"] }.Select(ContainerSettingsDraft.HealthText));

        Assert.Equal("Created.", NewAppText.CreateLead(started: true, ok: true, kept: false));
        Assert.Equal("10.1.1.5:8080:80 (10.1.1.5 only)", NewAppText.PortText(new PortRule(80, "tcp", PortAccess.Custom, 8080, "10.1.1.5")));
        Assert.Equal("my-net", NewAppText.NetworkModeText("my-net"));

        // A route's note says something only when it isn't the holder's line again; any other note is said as it is.
        Assert.Equal([("Held for a change", "neutral")], NetworkPageView.Notes(new HostPortUse(4000, "tcp", null, HostPortUser.Route, "a.example.com", null, null, HostPortState.Route,
            "Held for a change")).Select(n => (n.Text, n.Tone)));
        Assert.Equal([("Something else", "neutral")], NetworkPageView.Notes(new HostPortUse(5000, "tcp", null, HostPortUser.App, "web", null, 80, HostPortState.Published,
            "Something else", "gb-web")).Select(n => (n.Text, n.Tone)));
    }

    [Fact]
    public void The_status_page_and_the_down_page_say_how_it_stands()
    {
        Assert.Equal(["Partial outage", "Major outage"], new[] { StatusOverall.Partial, StatusOverall.Major }.Select(StatusPage.Banner));
        var today = new DateOnly(2026, 12, 5);
        var days = new List<StatusDay> { new(today.AddDays(-2), 99.7), new(today.AddDays(-1), 96.0), new(today, 50.0) };
        var html = StatusPage.Html(new StatusPageModel("Acme status", null, StatusOverall.Partial,
        [
            new StatusApp("web", UptimeStatus.Down, days, 81.9, null),
            new StatusApp("docs", UptimeStatus.Paused, days, null, null),
            new StatusApp("blog", UptimeStatus.NotChecked, [], null, null),
        ], [], false, new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc)));
        foreach (var said in new[] { ">Down<", ">Paused<", ">Not checked<", "class=\"up\"", "class=\"part\"", "class=\"down\"" })
            Assert.Contains(said, html, StringComparison.Ordinal);

        Assert.Equal("It's held back for the moment.", DownPage.ReasonLine(DownReason.Held));
        Assert.Equal("It isn't available right now.", DownPage.ReasonLine(null));
        Assert.Contains("<a href=\"https://status.example.com/\" rel=\"noopener\">See the status page</a>",
            DownPage.Html(new DownView("shop.example.com", DownReason.Held, null, "https://status.example.com/", Minimal: false)), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"updating\"", DownPage.Json(new DownView("shop.example.com", DownReason.Updating, null, null, Minimal: false)), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"held\"", DownPage.Json(new DownView("shop.example.com", DownReason.Held, null, null, Minimal: false)), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"unavailable\"", DownPage.Json(new DownView("shop.example.com", null, null, null, Minimal: false)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_broken_stored_hash_never_signs_in_and_a_password_is_made_when_none_was_given()
    {
        Assert.False(AdminPassword.Verify("anything", "pbkdf2-sha256$210000$not base64!$also not"));

        using var db = new ImageKit.Db();
        var settings = new SettingsService(db, ImageKit.Protector());
        var log = new LogLines<AdminAuthService>();
        var data = Directory.CreateTempSubdirectory("gb-admin-").FullName;
        try
        {
            var auth = new AdminAuthService(settings, new GitberthOptions { DataDir = data }, new LoginThrottle(), log);

            await auth.EnsureAdminPasswordAsync();

            // The password is never in the log (a Read API token reads Gitberth's own log): it's in a file of the data
            // folder only its owner reads, and the log says where.
            // The first Owner's, called admin.
            string hash;
            using (var context = db.CreateDbContext()) hash = context.Users.Single().PasswordHash;
            Assert.StartsWith("pbkdf2-sha256$", hash, StringComparison.Ordinal);
            var file = Path.Combine(data, AdminAuthService.InitialPasswordFile);
            var password = (await File.ReadAllTextAsync(file)).Trim();
            Assert.True(AdminPassword.Verify(password, hash!));
            Assert.DoesNotContain(log.All, l => l.Contains(password, StringComparison.Ordinal));
            Assert.Contains(log.All, l => l == $"Warning: No GITBERTH_ADMIN_PASSWORD was set. Gitberth made one and wrote it to {file} "
                + $"(`docker exec gitberth cat {file}`): sign in as 'admin' with it, and change it on your account page.");
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

            // Changing the password removes the file: it no longer says the password.
            Assert.Null((await auth.ChangePasswordAsync(password, "a-new-long-password")).Error);
            Assert.False(File.Exists(file));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task An_activity_entrys_id_the_design_time_database_and_the_version_flag()
    {
        Assert.Equal(7, new ActivityEntry { Id = 7 }.Id);
        using (var context = new DesignTimeDbFactory().CreateDbContext([]))
            Assert.NotNull(context.Model.FindEntityType(typeof(AppDefinition)));

        // gitberth --version prints the version and ends, before anything else starts.
        var output = new StringWriter();
        var was = Console.Out;
        Console.SetOut(output);
        try
        {
            var main = typeof(Program).Assembly.EntryPoint!;
            if (main.Invoke(null, [new[] { "--version" }]) is Task running) await running;
        }
        finally
        {
            Console.SetOut(was);
        }
        Assert.Contains(AppVersion.Number, output.ToString(), StringComparison.Ordinal);

        // gitberth --self-update <plan> is the updater and nothing else: a plan whose path can't be one fails it before it
        // could end the process (only an updater that ran ends it, with its exit code).
        Assert.Throws<ArgumentException>(() => Path.GetFullPath("plan\0.json"));
        var failed = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            if (typeof(Program).Assembly.EntryPoint!.Invoke(null, [new[] { Gitberth.Images.UpdateGitberthRunner.Flag, "plan\0.json" }]) is Task running) await running;
        });
        Assert.IsType<ArgumentException>(failed is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : failed);
    }
}
