using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Sections of an app's Settings tab that are saved on their own, as someone uses them: a Git Compose app's file and web
/// service, deploy hooks (made, refused, dismissed, deleted, ten at most, a container's first), the release command of a
/// Compose app (each field undone, its service picked), and Previews (what each database choice gives, forks and their
/// secrets); with what each says when the database refuses or can't be read, or the app went meanwhile.
/// </summary>
public class AppSectionsComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    // A segmented control's choice, by the group's label (which may have an apostrophe) and the choice's text.
    private static AngleSharp.Dom.IElement Seg<T>(IRenderedComponent<T> cut, string group, string option) where T : IComponent =>
        cut.FindAll($"[role=radiogroup][aria-label=\"{group}\"] [role=radio]").First(b => PageRig.Text(b).StartsWith(option, StringComparison.Ordinal));

    [Fact]
    public async Task A_git_compose_apps_file_web_service_and_network_are_typed_undone_and_saved_and_each_refusal_or_failure_is_said()
    {
        await using var page = new PageRig();
        // Before its first deploy: no services known yet, so the web service is typed.
        var view = await ComposeShop.AddAsync(page, git: true, deployed: false);
        var saved = 0;
        var cut = page.Show<ComposeSourceSection>(p => p.Add(x => x.View, view).Add(x => x.Saved, () => saved++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#set-compose-file")), Wait);
        var shared = () => cut.Find("button[role=switch][aria-label=\"Put every service on Gitberth's network\"]");

        await cut.Find("input[aria-label='Web service']").TypeAsync("api");
        await shared().PressAsync();
        Assert.Contains("api becomes the web service: the app's domains and LAN port go to it.", Text(cut));
        Assert.Contains("Every service joins ", Text(cut));
        await PageRig.Button(cut, "Undo").PressAsync();
        Assert.Equal("web", cut.Find("input[aria-label='Web service']").GetAttribute("value"));
        Assert.Equal("false", shared().GetAttribute("aria-checked"));

        // A file outside the app's folder: refused, said, and shown under the field, with Save off.
        await cut.Find("#set-compose-file").TypeAsync("../compose.yaml");
        await PageRig.Button(cut, "Save and deploy").PressAsync();
        Assert.Equal((Severity.Warning, "The Compose file is a path inside the app's folder, like compose.yaml."), page.Said[^1]);
        Assert.Equal("The Compose file is a path inside the app's folder, like compose.yaml.", cut.Find("#set-compose-file ~ .gb-field-error").TextContent);
        Assert.True(PageRig.Button(cut, "Save and deploy").HasAttribute("disabled"));
        Assert.Equal("shop", (await page.Rig.RowAsync(a => a.Slug == "shop"))!.Name);
        Assert.Equal("compose.yaml", (await page.Rig.RowAsync(a => a.Slug == "shop"))!.ComposeFile);

        // Typed again: the refusal goes and Save is on (the save checks it again). The same file written with a slash:
        // nothing to deploy, the section reads the app again.
        await cut.Find("#set-compose-file").TypeAsync("/compose.yaml");
        Assert.Empty(cut.FindAll(".gb-field-error"));
        Assert.False(PageRig.Button(cut, "Save and deploy").HasAttribute("disabled"));
        await PageRig.Button(cut, "Save and deploy").PressAsync();
        Assert.Equal(1, saved);

        // A web service left out: refused; typing one clears it too. That one, refused by the database: said.
        await cut.Find("input[aria-label='Web service']").TypeAsync("");
        await PageRig.Button(cut, "Save and deploy").PressAsync();
        Assert.Equal((Severity.Warning, "Pick the web service."), page.Said[^1]);
        Assert.True(PageRig.Button(cut, "Save and deploy").HasAttribute("disabled"));
        await PageSteps.RefuseWritesAsync(page, "Apps");
        await cut.Find("input[aria-label='Web service']").TypeAsync("api");
        Assert.Empty(cut.FindAll(".gb-field-error"));
        await PageRig.Button(cut, "Save and deploy").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("web", (await page.Rig.RowAsync(a => a.Slug == "shop"))!.WebService);
    }

    [Fact]
    public async Task Deploy_hooks_are_made_dismissed_refused_by_name_ten_at_most_and_what_the_database_refuses_is_said()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<DeployHooksSection>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.Contains("No deploy hooks", Text(cut)), Wait);

        // Made: it says how to try it, until dismissed.
        await cut.Find("#hook-name").TypeAsync("Contentful");
        await PageRig.Button(cut, "Create hook").PressAsync();
        Assert.Contains("Deploy hook Contentful is ready", Text(cut));
        Assert.Contains("curl -X POST", Text(cut));
        await cut.Find("button[aria-label='Dismiss']").PressAsync();
        Assert.DoesNotContain("is ready", Text(cut));

        // The same name again: refused under the field.
        await cut.Find("#hook-name").TypeAsync("contentful");
        await PageRig.Button(cut, "Create hook").PressAsync();
        Assert.Contains("It has a deploy hook called contentful already.", Text(cut));

        // The database refuses a new one, and refuses deleting one: each said, and the hook stays.
        await PageSteps.RefuseWritesAsync(page, "DeployHooks");
        await cut.Find("#hook-name").TypeAsync("Nightly");
        await PageRig.Button(cut, "Create hook").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.AnswerAsync(page, cut.Find("button[aria-label='Delete the deploy hook Contentful']"), "Delete the deploy hook Contentful?", "Delete");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Single(cut.FindAll(".gb-hook"));
        await PageSteps.AllowWritesAsync(page, "DeployHooks");

        // Ten: no more can be made.
        var hooks = page.Services.GetRequiredService<DeployHooks>();
        for (var i = 2; i <= DeployHooks.MaxPerApp; i++) Assert.Null((await hooks.CreateAsync("gb-orb", $"Hook {i}")).Problem);
        var full = page.Show<DeployHooksSection>(p => p.Add(x => x.View, view));
        full.WaitForAssertion(() => Assert.Contains("It has 10 deploy hooks, the most an app can have.", Text(full)), Wait);
        Assert.Empty(full.FindAll("#hook-name"));

        // They can't be listed: said, and none shown.
        await PageSteps.LoseAsync(page, "DeployHooks");
        var lost = page.Show<DeployHooksSection>(p => p.Add(x => x.View, view));
        lost.WaitForAssertion(() => Assert.Contains("No deploy hooks", Text(lost)), Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.FindAsync(page, "DeployHooks");
    }

    [Fact]
    public async Task A_container_gitberth_kept_nothing_about_gets_a_row_with_its_first_deploy_hook()
    {
        await using var page = new PageRig();
        // postgres:18 is known to be Docker Hub's: a hook can update it.
        await page.Rig.AddAsync(new ImageCheck { Reference = "docker.io/library/postgres:18", RemoteDigest = ImageKit.Digest('2'), CheckedAt = DateTime.UtcNow });
        var view = await ViewAsync(page, "postgres");
        Assert.Null(view.Summary.AppId);
        Assert.Equal(ImageOrigin.Registry, view.Summary.Origin);
        var saved = 0;
        var cut = page.Show<DeployHooksSection>(p => p.Add(x => x.View, view).Add(x => x.Saved, () => saved++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#hook-name")), Wait);

        await cut.Find("#hook-name").TypeAsync("CI");
        await PageRig.Button(cut, "Create hook").PressAsync();
        Assert.Equal((Severity.Success, "Deploy hook CI is ready."), page.Said[^1]);
        Assert.Equal(1, saved);
        Assert.NotNull(await page.Rig.RowAsync(a => a.ContainerName == "postgres"));
    }

    [Fact]
    public async Task A_compose_apps_release_command_undoes_each_field_runs_in_the_service_picked_and_a_refused_save_is_said()
    {
        await using var page = new PageRig();
        var view = await ComposeShop.AddAsync(page);
        var cut = page.Show<ReleaseCommandSection>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#set-release-service option")), Wait);
        Assert.Equal(["web (the web service)", "cache", "jobs", "worker"], cut.FindAll("#set-release-service option").Select(o => o.TextContent));

        // Each field changed, then put back by its own Undo.
        await cut.Find("#set-release").TypeAsync("php artisan migrate --force");
        await cut.Find("button[aria-label='Undo Command']").PressAsync();
        Assert.Equal("", cut.Find("#set-release").GetAttribute("value"));
        await cut.Find("#set-release-minutes").TypeAsync("25");
        Assert.Equal("25", cut.Find("#set-release-minutes").GetAttribute("value"));
        await cut.Find("button[aria-label='Undo Time limit']").PressAsync();
        Assert.Equal("10", cut.Find("#set-release-minutes").GetAttribute("value"));
        await cut.Find("#set-release-service").ChangeToAsync("worker");
        await cut.Find("button[aria-label='Undo Service']").PressAsync();
        Assert.Equal("web", cut.Find("#set-release-service").GetAttribute("value"));

        // In the worker: refused by the database (said), then saved.
        await cut.Find("#set-release").TypeAsync("php artisan migrate --force");
        await cut.Find("#set-release-service").ChangeToAsync("worker");
        await PageSteps.RefuseWritesAsync(page, "Apps");
        await PageRig.Button(cut, "Save release command").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.AllowWritesAsync(page, "Apps");
        await PageRig.Button(cut, "Save release command").PressAsync();
        Assert.Equal((Severity.Success, "Saved: it runs before each new version takes over."), page.Said[^1]);
        Assert.Equal("worker", (await page.Rig.RowAsync(a => a.Slug == "shop"))!.ReleaseService);

        // Docker's view of its services can't be read: the web service and the one chosen are offered still.
        var savedView = await ViewAsync(page, view.Summary.Key);
        await PageSteps.LoseAsync(page, "Deployments");
        var again = page.Show<ReleaseCommandSection>(p => p.Add(x => x.View, savedView));
        again.WaitForAssertion(() => Assert.Equal(["web (the web service)", "worker"], again.FindAll("#set-release-service option").Select(o => o.TextContent)), Wait);
        await PageSteps.FindAsync(page, "Deployments");
    }

    [Fact]
    public async Task The_release_command_of_an_app_forgotten_meanwhile_is_refused_under_the_field()
    {
        await using var page = new PageRig();
        var ghost = await page.Rig.AddAsync(new AppDefinition { Name = "ghost", Slug = "ghost", Container = "ghost", Source = AppSource.Registry, CurrentImage = "acme/ghost:1", ImageRef = "acme/ghost:1" });
        var view = await ViewAsync(page, "ghost");
        var cut = page.Show<ReleaseCommandSection>(p => p.Add(x => x.View, view));
        await cut.Find("#set-release").TypeAsync("bin/migrate");
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == ghost).ExecuteDeleteAsync();

        await PageRig.Button(cut, "Save release command").PressAsync();
        Assert.Contains("There's no container called ghost.", Text(cut));
        Assert.DoesNotContain(page.Said, s => s.Severity == Severity.Success);
    }

    [Fact]
    public async Task Previews_say_what_each_database_choice_gives_and_what_forks_get_and_a_save_refused_or_for_an_app_gone_is_said()
    {
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        // orb has a Postgres database of its own (DATABASE_URL), and a variable that names another database.
        await page.Rig.AddAsync(new ManagedDatabase { AppId = orb, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Variable = "DATABASE_URL", Created = true });
        await page.Rig.AddAsync(new EnvVar { AppId = orb, Key = "ANALYTICS_DATABASE_URL", ProtectedValue = page.Rig.Protector.Protect("postgres://stats:pw@10.1.1.80:5433/stats") });
        var app = (await page.Rig.RowAsync(a => a.Id == orb))!;
        var saved = 0;
        var cut = page.Show<PreviewSettingsSection>(p => p.Add(x => x.App, app).Add(x => x.Saved, () => saved++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=radiogroup][aria-label='Previews']")), Wait);
        await Seg(cut,"Previews", "Pull requests").PressAsync();

        // An empty one of its own: which variables get one, and which would still give them production's.
        Assert.Contains("Each preview gets its own database for DATABASE_URL (on postgres)", Text(cut));
        Assert.Contains("ANALYTICS_DATABASE_URL would give previews production's database", Text(cut));
        // None of its own, then a copy of production's.
        await Seg(cut,"Each preview's database", "None of its own").PressAsync();
        Assert.Contains("Previews get no database of their own.", Text(cut));
        Assert.DoesNotContain("Each preview gets its own database", Text(cut));
        await Seg(cut,"Each preview's database", "A copy of production's").PressAsync();
        Assert.Contains("with production's data copied in when it's made", Text(cut));

        // Forks, and then their secrets: each warned about.
        await cut.Find("button[role=switch][aria-label='Also pull requests from forks']").PressAsync();
        Assert.Contains("A preview of a pull request from a fork gets an empty one", Text(cut));
        await cut.Find("button[role=switch][aria-label=\"Forks' previews get secrets\"]").PressAsync();
        Assert.Contains("Your secrets, readable by a fork's code", Text(cut));
        Assert.Contains("and its copy of production's database", Text(cut));

        // Days changed, then put back by its Undo.
        await cut.Find("#set-preview-days").TypeAsync("30");
        await cut.Find("button[aria-label^='Undo Remove after']").PressAsync();
        Assert.Equal("7", cut.Find("#set-preview-days").GetAttribute("value"));

        // Refused by the database: said. Then the app goes meanwhile: said too.
        await PageSteps.RefuseWritesAsync(page, "Apps");
        await PageRig.Button(cut, "Save previews").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.AllowWritesAsync(page, "Apps");
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == orb).ExecuteDeleteAsync();
        await PageRig.Button(cut, "Save previews").PressAsync();
        Assert.Equal((Severity.Warning, "That app doesn't exist any more."), page.Said[^1]);
        Assert.Equal(0, saved);

        // The apps can't be read: the section shows, without what its databases would be.
        await PageSteps.LoseAsync(page, "Apps");
        var lost = page.Show<PreviewSettingsSection>(p => p.Add(x => x.App, app));
        lost.WaitForAssertion(() => Assert.NotEmpty(lost.FindAll("[role=radiogroup][aria-label='Previews']")), Wait);
        await PageSteps.FindAsync(page, "Apps");
    }

    [Fact]
    public async Task The_extra_permissions_switch_shows_while_the_app_has_some_and_only_an_owner_or_admin_can_press_it()
    {
        const string Switch = "button[role=switch][aria-label='Previews and environments get extra permissions']";
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        var app = (await page.Rig.RowAsync(a => a.Id == orb))!;
        // Nothing beyond Docker's own: no switch.
        var plain = page.Show<PreviewSettingsSection>(p => p.Add(x => x.App, app));
        plain.WaitForAssertion(() => Assert.NotEmpty(plain.FindAll("[role=radiogroup][aria-label='Previews']")), Wait);
        Assert.Empty(plain.FindAll(Switch));

        // A capability beyond Docker's own: the switch says so, off, and a Developer sees it greyed out, saying why.
        app.RuntimeExtras = GitExtras.Write(new GitExtras { CapAdd = ["NET_ADMIN", "NET_BIND_SERVICE"] });
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.RuntimeExtras, app.RuntimeExtras));
        var developer = page.Show<PreviewSettingsSection>(p => p.Add(x => x.App, app).AddCascadingValue(new Gitberth.Security.Who(6, "dev", UserRole.Developer)));
        developer.WaitForAssertion(() => Assert.NotEmpty(developer.FindAll(Switch)), Wait);
        var greyed = developer.Find(Switch);
        Assert.True(greyed.HasAttribute("disabled"));
        Assert.Equal("false", greyed.GetAttribute("aria-checked"));
        Assert.Equal("Developers can't give an app access to the host, or change one that has it. An Owner or Admin can do it, or give you the Admin role.",
            greyed.GetAttribute("data-tip-text"));
        Assert.Contains($"{app.Name} has added capabilities (NET_ADMIN). Off: its previews and environments run without them.", Text(developer));

        // An Admin turns it on: warned, then saved.
        var admin = page.Show<PreviewSettingsSection>(p => p.Add(x => x.App, app).AddCascadingValue(new Gitberth.Security.Who(2, "ada", UserRole.Admin)));
        admin.WaitForAssertion(() => Assert.NotEmpty(admin.FindAll(Switch)), Wait);
        await admin.Find(Switch).PressAsync();
        Assert.Contains("The code on any branch, run with these permissions", Text(admin));
        await PageRig.Button(admin, "Save previews").PressAsync();
        Assert.True((await page.Rig.RowAsync(a => a.Id == orb))!.PreviewHostAccess);
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
    }
}
