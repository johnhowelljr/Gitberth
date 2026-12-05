using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.SharedVariables;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's Environment tab as someone uses it: a secret shown and hidden, variables marked secret (a Git app's RAILPACK_
/// one only ever unmarked), a row and every change undone, a .env pasted; how each shared variable reaches the app (its own
/// value, its database's or production's scoped one wins), applied, and one let go after it was deleted; and what the tab
/// says when its settings, databases, shared variables or deploys can't be read.
/// </summary>
public class AppEnvironmentComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    // orb's settings as loaded, with three variables of its own besides: a secret token, a RAILPACK_ one marked secret
    // before that rule, and its port.
    private static async Task<(SettingsView Settings, ContainerSettingsDraft Draft)> SettingsAsync(PageRig page)
    {
        var loaded = (await page.Services.GetRequiredService<AppSettingsService>().LoadAsync("gb-orb"))!;
        var container = loaded.Container with
        {
            Env = [.. loaded.Container.Env, new EnvSetting("API_TOKEN", "tok-123", Secret: true), new EnvSetting("RAILPACK_NODE_VERSION", "20", Secret: true), new EnvSetting("PORT", "3000")],
        };
        return (loaded with { Container = container }, ContainerSettingsDraft.From(container, loaded.Options.SecretKeys));
    }

    private static AngleSharp.Dom.IElement SharedRow<T>(IRenderedComponent<T> cut, string key) where T : IComponent =>
        cut.FindAll($"[data-shared='{key}']").Single();

    [Fact]
    public async Task Variables_are_shown_marked_undone_and_pasted_and_each_shared_one_says_how_it_reaches_the_app()
    {
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        var protect = page.Rig.Protector.Protect;
        // orb's own LOG_LEVEL and VERCEL_GIT_COMMIT_REF, and its own database for DATABASE_URL.
        await page.Rig.AddAsync(new EnvVar { AppId = orb, Key = "LOG_LEVEL", ProtectedValue = protect("debug") });
        await page.Rig.AddAsync(new EnvVar { AppId = orb, Key = "VERCEL_GIT_COMMIT_REF", ProtectedValue = protect("release") });
        await page.Rig.AddAsync(new ManagedDatabase { AppId = orb, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Variable = "DATABASE_URL", Created = true });
        // Shared: a secret orb picked; every app's LOG_LEVEL and DATABASE_URL; API_URL for every deploy and another for production.
        var smtp = new SharedVariable { Key = "SMTP_PASSWORD", ProtectedValue = protect("hunter2"), IsSecret = true };
        smtp.Apps.Add(new SharedVariableApp { AppId = orb });
        await page.Rig.AddAsync(smtp);
        await page.Rig.AddAsync(new SharedVariable { Key = "LOG_LEVEL", ProtectedValue = protect("info"), EveryApp = true });
        await page.Rig.AddAsync(new SharedVariable { Key = "DATABASE_URL", ProtectedValue = protect("postgres://shared:pw@10.1.1.80/shared"), EveryApp = true });
        await page.Rig.AddAsync(new SharedVariable { Key = "API_URL", ProtectedValue = protect("https://api.example.com"), EveryApp = true });
        await page.Rig.AddAsync(new SharedVariable { Key = "API_URL", ProtectedValue = protect("https://api.internal"), EveryApp = true, Scope = EnvScope.Production });
        var view = await ViewAsync(page, "gb-orb");
        var (settings, draft) = await SettingsAsync(page);
        var changed = 0;
        var cut = page.Show<AppEnvironmentTab>(p => p.Add(x => x.View, view).Add(x => x.Settings, settings).Add(x => x.Draft, draft).Add(x => x.Changed, () => changed++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-shared='SMTP_PASSWORD']")), Wait);

        // How each shared one reaches it.
        Assert.Contains("Its own wins", PageRig.Text(SharedRow(cut, "LOG_LEVEL")));
        Assert.Contains("Its database's wins", PageRig.Text(SharedRow(cut, "DATABASE_URL")));
        Assert.Contains(cut.FindAll("[data-shared='API_URL']"), r => PageRig.Text(r).Contains("For previews", StringComparison.Ordinal));
        // The picked secret, shown and hidden again.
        Assert.DoesNotContain("hunter2", PageRig.Text(SharedRow(cut, "SMTP_PASSWORD")));
        await cut.Find("button[aria-label='Show SMTP_PASSWORD']").PressAsync();
        Assert.Contains("hunter2", PageRig.Text(SharedRow(cut, "SMTP_PASSWORD")));
        await cut.Find("button[aria-label='Hide SMTP_PASSWORD']").PressAsync();
        Assert.DoesNotContain("hunter2", PageRig.Text(SharedRow(cut, "SMTP_PASSWORD")));
        // The app's own VERCEL_GIT_COMMIT_REF is left to it.
        Assert.Contains("Left to the app's own values: VERCEL_GIT_COMMIT_REF.", Text(cut));

        // Its secret token, shown.
        Assert.Equal("password", cut.Find("input[aria-label='Value of API_TOKEN']").GetAttribute("type"));
        await cut.Find("button[aria-label='Show API_TOKEN']").PressAsync();
        Assert.Equal("text", cut.Find("input[aria-label='Value of API_TOKEN']").GetAttribute("type"));
        // PORT marked secret; the RAILPACK_ one unmarked, and then it can't be marked again.
        await cut.Find("button[aria-label='Secret: PORT']").PressAsync();
        Assert.Equal("true", cut.Find("button[aria-label='Secret: PORT']").GetAttribute("aria-pressed"));
        await cut.Find("button[aria-label='Secret: RAILPACK_NODE_VERSION']").PressAsync();
        Assert.Equal("false", cut.Find("button[aria-label='Secret: RAILPACK_NODE_VERSION']").GetAttribute("aria-pressed"));
        Assert.True(cut.Find("button[aria-label='Secret: RAILPACK_NODE_VERSION']").HasAttribute("disabled"));
        // A value changed, then that row undone; then every change undone.
        await cut.Find("input[aria-label='Value of API_TOKEN']").TypeAsync("tok-456");
        await cut.Find("button[aria-label='Undo API_TOKEN']").PressAsync();
        Assert.Equal("tok-123", cut.Find("input[aria-label='Value of API_TOKEN']").GetAttribute("value"));
        await PageRig.Button(cut, "Undo every change here").PressAsync();
        Assert.Equal("false", cut.Find("button[aria-label='Secret: PORT']").GetAttribute("aria-pressed"));
        Assert.Equal("true", cut.Find("button[aria-label='Secret: RAILPACK_NODE_VERSION']").GetAttribute("aria-pressed"));
        Assert.Empty(cut.FindAll("button[aria-label='Undo API_TOKEN']"));

        // A .env pasted: its RAILPACK_ variable comes in build-time and not secret.
        var paste = PageRig.Button(cut, "Paste .env").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("textarea[aria-label='.env contents']")), Wait);
        await page.Layer.Find("textarea[aria-label='.env contents']").TypeAsync("# the build's\nRAILPACK_PYTHON_VERSION=3.12\nTZ=Europe/London\n");
        await PageSteps.DialogButton(page, "Add 2").PressAsync();
        await paste.WaitAsync(Wait);
        Assert.Equal((Severity.Info, "Read 2 variables. Nothing changes until you apply."), page.Said[^1]);
        var pasted = draft.Env.Single(r => r.Key == "RAILPACK_PYTHON_VERSION");
        Assert.True(pasted.BuildTime);
        Assert.False(pasted.Secret);
        Assert.True(changed > 0);

        // Its shared variables aren't live yet: applied, with a deploy without a build.
        await PageRig.Button(cut.Find("#shared-not-live"), "Apply now").PressAsync();
        Assert.Contains("gives orb the new values", page.Said[^1].Text);

        // SMTP_PASSWORD is deleted in Settings meanwhile: letting it go says so.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.SharedVariables.Where(v => v.Key == "SMTP_PASSWORD").ExecuteDeleteAsync();
        await cut.Find("button[aria-label='Stop using SMTP_PASSWORD']").PressAsync();
        Assert.Equal((Severity.Error, "That shared variable isn't there any more."), page.Said[^1]);
    }

    [Fact]
    public async Task The_tab_says_its_settings_couldnt_be_read_and_goes_on_without_what_else_it_cant_read()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var lost = page.Show<AppEnvironmentTab>(p => p.Add(x => x.View, view).Add(x => x.LoadError, "no such table: Settings"));
        Assert.Contains("Its settings couldn't be read no such table: Settings", Text(lost));

        // A template's app whose databases, shared variables, deploys and row can't be read: the tab shows its own variables.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.TemplateId, "notes"));
        view = await ViewAsync(page, "gb-orb");
        var (settings, draft) = await SettingsAsync(page);
        foreach (var table in new[] { "ManagedDatabases", "SharedVariables", "Deployments", "Apps" }) await PageSteps.LoseAsync(page, table);
        var cut = page.Show<AppEnvironmentTab>(p => p.Add(x => x.View, view).Add(x => x.Settings, settings).Add(x => x.Draft, draft));
        cut.WaitForAssertion(() => Assert.Contains("No shared variable reaches orb yet.", Text(cut)), Wait);
        Assert.NotEmpty(cut.FindAll("input[aria-label='Value of API_TOKEN']"));
        Assert.DoesNotContain("Set by Gitberth from its databases", Text(cut));
        Assert.DoesNotContain("like on Vercel", Text(cut));
        foreach (var table in new[] { "ManagedDatabases", "SharedVariables", "Deployments", "Apps" }) await PageSteps.FindAsync(page, table);
    }

    [Fact]
    public async Task Shared_variables_say_why_an_app_cant_take_them()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<SharedVariablesCard>(p => p.Add(x => x.View, view)
            .Add(x => x.State, SharedForApp.Empty with { CantTake = "Compose made its container (project media), and would undo a change Gitberth made: put them in its Compose file instead." }));
        Assert.Contains("Compose made its container (project media)", Text(cut));
        Assert.Empty(cut.FindAll("#shared-not-live"));
    }
}
