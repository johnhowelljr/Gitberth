using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Components.Shared;
using Gitberth.Network;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// An app's Settings tab as someone uses it: each field changed and undone (its name, image, command, restart policy, a
/// Git app's branch, folder and build filters), its switches and choices, a custom health check's numbers, the index and
/// the phone's jump menu, the notices a Compose container gets, and what it says when its settings can't be read. The
/// sections that save on their own (each tested on its own) are stand-ins here.
/// </summary>
public sealed class AppSettingsTabComponentTests
{
    [Fact]
    public async Task An_image_apps_fields_are_changed_and_undone_and_its_choices_follow()
    {
        await using var page = new PageRig();
        StubSections(page);
        // Its data on an anonymous volume as well, as an image's VOLUME leaves it.
        var anonymous = new string('a', 64);
        ((JsonArray)page.Rig.Engine.Inspect("postgres")["Mounts"]!).Add(new JsonObject
        {
            ["Type"] = "volume", ["Name"] = anonymous, ["Source"] = $"/var/lib/docker/volumes/{anonymous}/_data", ["Destination"] = "/var/lib/postgresql/18/docker", ["RW"] = true,
        });
        var (cut, changed) = await ShownAsync(page, "postgres");

        // General: its name, changed and undone; its switches.
        var name = cut.Find("#set-name").GetAttribute("value");
        await cut.Find("#set-name").TypeAsync("Main database");
        Assert.Contains("gb-input--changed", cut.Find("#set-name").ClassList);
        await Undo(cut, "Name");
        Assert.Equal(name, cut.Find("#set-name").GetAttribute("value"));
        await Switch(cut, "Pinned").PressAsync();
        await Switch(cut, "Gather stats").PressAsync();

        // Its image, changed and undone; its updates: automatic is never offered for a database.
        var image = cut.Find("#set-image").GetAttribute("value");
        await cut.Find("#set-image").TypeAsync("postgres:19");
        await Undo(cut, "Image");
        Assert.Equal(image, cut.Find("#set-image").GetAttribute("value"));
        var updates = cut.FindAll("[aria-label=Updates] .gb-choice");
        Assert.True(updates.Single(c => PageRig.Text(c).StartsWith("Automatically", StringComparison.Ordinal)).HasAttribute("disabled"));
        await updates.Single(c => PageRig.Text(c).StartsWith("Tell me", StringComparison.Ordinal)).PressAsync();
        Assert.Equal("true", cut.FindAll("[aria-label=Updates] .gb-choice").Single(c => PageRig.Text(c).StartsWith("Tell me", StringComparison.Ordinal)).GetAttribute("aria-checked"));

        // The command's four fields, each changed and undone.
        foreach (var (field, label, value) in new[] { ("#set-entry", "Entrypoint", "/entry.sh"), ("#set-cmd", "Command", "postgres -c fsync=off"), ("#set-wd", "Working directory", "/srv"), ("#set-user", "User", "999") })
        {
            await cut.Find(field).TypeAsync(value);
            await Undo(cut, label);
        }
        Assert.Empty(cut.FindAll("#sec-command .gb-changed-mark"));

        // Its anonymous volume shows as one.
        Assert.Contains("anonymous", PageRig.Text(cut.Find("#sec-volumes")));

        // Restart: on failure (with its tries), then always, then undone.
        await Choose(cut, "#sec-restart", "On failure");
        Assert.NotEmpty(cut.FindAll("#set-retries"));
        await Choose(cut, "#sec-restart", "Always");
        Assert.Empty(cut.FindAll("#set-retries"));
        await Undo(cut, "When it stops");
        Assert.Equal("true", cut.FindAll("#sec-restart .gb-seg-btn").Single(b => PageRig.Text(b) == "Unless stopped").GetAttribute("aria-checked"));

        // A health check of its own, with its numbers; one that isn't a number is left empty.
        await Choose(cut, "#sec-health", "None");
        await Choose(cut, "#sec-health", "Command");
        await cut.Find("#set-hc").TypeAsync("pg_isready -U postgres");
        foreach (var (label, value) in new[] { ("Every", "10"), ("Timeout", "5"), ("Retries", "x"), ("Grace period", "30") })
            await cut.Find($"#sec-health input[aria-label='{label}']").TypeAsync(value);
        Assert.Equal("10", cut.Find("#sec-health input[aria-label='Every']").GetAttribute("value"));
        Assert.Null(cut.Find("#sec-health input[aria-label='Retries']").GetAttribute("value"));
        Assert.True(changed() > 10);
    }

    [Fact]
    public async Task A_git_apps_source_fields_are_changed_and_undone_and_its_subfolder_is_offered_to_watch()
    {
        await using var page = new PageRig();
        StubSections(page);
        var (cut, _) = await ShownAsync(page, "gb-orb");

        await cut.Find("#set-health-url").TypeAsync("/health");
        await Undo(cut, "Health URL");
        await cut.Find("#set-branch").TypeAsync("next");
        await Undo(cut, "Branch");
        Assert.Equal("main", cut.Find("#set-branch").GetAttribute("value"));
        await Switch(cut, "Deploy on push").PressAsync();
        Assert.Equal("false", Switch(cut, "Deploy on push").GetAttribute("aria-checked"));
        await Switch(cut, "Deploy on push").PressAsync();

        // A subfolder: offered as a watch path, taken; then both filters changed and undone.
        await cut.Find("#set-sub").TypeAsync("website");
        await PageRig.Button(cut, "Watch website/").PressAsync();
        Assert.Equal("website/", cut.Find("#set-watch").GetAttribute("value"));
        Assert.Empty(cut.FindAll("button").Where(b => PageRig.Text(b) == "Watch website/"));
        await Undo(cut, "Watch paths");
        await Undo(cut, "Subfolder");
        await cut.Find("#set-ignored").TypeAsync("*.md");
        await Undo(cut, "Ignored paths");
        Assert.Empty(cut.FindAll("#sec-source .gb-changed-mark"));
    }

    [Fact]
    public async Task Wait_for_checks_is_chosen_named_and_undone_and_its_previews_and_minutes_show_while_on()
    {
        await using var page = new PageRig();
        StubSections(page);
        var (cut, changed) = await ShownAsync(page, "gb-orb");

        // Off at first: no names, no previews switch, no minutes.
        Assert.Equal("true", cut.Find("#set-checks [data-checks=off]").GetAttribute("aria-checked"));
        Assert.Empty(cut.FindAll("#set-check-names"));
        Assert.Empty(cut.FindAll("button[role=switch][aria-label='Previews wait too']"));
        Assert.Empty(cut.FindAll("#set-checks-minutes"));

        // These checks: its names, one per line; then previews too, and a number of minutes it refuses, then takes.
        await cut.Find("#set-checks [data-checks=named]").PressAsync();
        Assert.Equal("true", cut.Find("#set-checks [data-checks=named]").GetAttribute("aria-checked"));
        Assert.Contains("Wait for checks: name the checks to wait for", cut.Find("#sec-source").TextContent);
        await cut.Find("#set-check-names").TypeAsync("build\nCI / test (push)\n");
        Assert.DoesNotContain("name the checks to wait for", cut.Find("#sec-source").TextContent);
        Assert.Contains("CI / build (push)", cut.Find("#set-check-names-help").TextContent);
        await Switch(cut, "Previews wait too").PressAsync();
        await cut.Find("#set-checks-minutes").TypeAsync("0");
        Assert.Contains("Wait for checks: it gives up after 1 to 720 minutes.", cut.Find("#sec-source").TextContent);
        await cut.Find("#set-checks-minutes").TypeAsync("30");
        Assert.DoesNotContain("it gives up after", cut.Find("#sec-source").TextContent);
        Assert.Equal(new Deploy.ChecksGate { Mode = Deploy.ChecksMode.Named, Names = "build\nCI / test (push)", Previews = true, Minutes = 30 },
            cut.Instance.Git!.ToOptions().Checks);
        Assert.NotEmpty(cut.FindAll("#sec-source .gb-changed-mark"));
        Assert.True(changed() > 0);

        // All checks: no names asked for.
        await cut.Find("#set-checks [data-checks=all]").PressAsync();
        Assert.Empty(cut.FindAll("#set-check-names"));
        Assert.Equal(Deploy.ChecksMode.All, cut.Instance.Git!.ToOptions().Checks!.Mode);

        // Undone as a whole: off again, with nothing changed.
        await Undo(cut, "Wait for checks before going live");
        Assert.Equal("true", cut.Find("#set-checks [data-checks=off]").GetAttribute("aria-checked"));
        Assert.Empty(cut.FindAll("#set-checks-minutes"));
        Assert.Empty(cut.FindAll("#sec-source .gb-changed-mark"));
        Assert.False(cut.Instance.Git!.Dirty);
    }

    [Fact]
    public async Task Rolling_releases_are_chosen_their_stages_checked_and_undone_and_an_app_that_cant_says_why()
    {
        await using var page = new PageRig();
        StubSections(page);
        var (cut, changed) = await ShownAsync(page, "gb-orb");

        // Off at first: no stages, no rollback switch.
        Assert.Equal("true", cut.Find("#set-rolling [data-rolling=off]").GetAttribute("aria-checked"));
        Assert.Empty(cut.FindAll("#set-rollout-stages"));

        // Automatic: the default stage, rolled back by itself; stages it refuses, then takes.
        await cut.Find("#set-rolling [data-rolling=auto]").PressAsync();
        Assert.Equal("10:5", cut.Find("#set-rollout-stages").GetAttribute("value"));
        Assert.Equal("true", Switch(cut, "Roll back by itself").GetAttribute("aria-checked"));
        await cut.Find("#set-rollout-stages").TypeAsync("50:5, 10:5");
        Assert.Contains("each stage gives the new version more visitors than the one before", cut.Find("#sec-source").TextContent);
        await cut.Find("#set-rollout-stages").TypeAsync("10:5, 50:10");
        Assert.DoesNotContain("more visitors than the one before", cut.Find("#sec-source").TextContent);
        Assert.Equal(new Deploy.RollingRelease { Stages = [new(10, 5), new(50, 10)] }, cut.Instance.Git!.ToOptions().Rolling);
        Assert.True(changed() > 0);
        // orb has a web port, no volume and goes through the edge, but no domain: it says it goes live at once for now.
        Assert.Contains("Its deploys go live for everyone at once for now: it has no domain", cut.Find("#set-rolling-cant").TextContent);

        // By hand keeps the stages; Off keeps nothing.
        await cut.Find("#set-rolling [data-rolling=manual]").PressAsync();
        Assert.True(cut.Instance.Git!.ToOptions().Rolling!.Manual);
        await cut.Find("#set-rolling [data-rolling=off]").PressAsync();
        Assert.Equal(Deploy.RollingRelease.Off, cut.Instance.Git!.ToOptions().Rolling);
        Assert.Empty(cut.FindAll("#set-rollout-stages"));

        // Undone as a whole: off again, with nothing changed.
        await cut.Find("#set-rolling [data-rolling=auto]").PressAsync();
        await Undo(cut, "Rolling releases");
        Assert.Equal("true", cut.Find("#set-rolling [data-rolling=off]").GetAttribute("aria-checked"));
        Assert.False(cut.Instance.Git!.Dirty);
    }

    [Fact]
    public async Task A_git_apps_build_and_start_card_is_changed_and_undone_on_its_own_and_opens_its_more_fields()
    {
        await using var page = new PageRig();
        StubSections(page);
        var (cut, changed) = await ShownAsync(page, "gb-orb");

        Assert.Contains("Build and start", PageRig.Text(Index(cut, "sec-build")));
        Assert.Empty(cut.FindAll("#set-process"));
        await cut.Find("#set-start").TypeAsync("node server.js");
        Assert.NotEmpty(cut.FindAll("#sec-build .gb-changed-mark"));
        // The card's own change: the Source section isn't marked for it.
        Assert.Empty(cut.FindAll("#sec-source .gb-changed-mark"));
        Assert.True(changed() > 0);

        await PageRig.Button(cut, "More").PressAsync();
        await cut.Find("#set-process").TypeAsync("worker");
        Assert.Equal(new BuildSettings { StartCommand = "node server.js", Process = "worker" }, cut.Instance.Git!.ToOptions().Build);
        await cut.Find("#set-node").TypeAsync("newest");
        Assert.Contains("The Node version is a major version, like 22.", cut.Find("#sec-build").TextContent);
        // While a field says what's wrong, it offers no Undo: a good value brings it back.
        await cut.Find("#set-node").TypeAsync("22");
        Assert.DoesNotContain("The Node version is a major version", cut.Find("#sec-build").TextContent);

        await Undo(cut, "Start command");
        await Undo(cut, "Process");
        await Undo(cut, "Node version");
        Assert.Empty(cut.FindAll("#sec-build .gb-changed-mark"));
        Assert.False(cut.Instance.Git!.Dirty);
    }

    [Fact]
    public async Task The_index_and_the_jump_menu_go_to_a_section_the_environment_tab_or_the_network_tab()
    {
        await using var page = new PageRig();
        StubSections(page);
        // The page's section watcher, which is gone by the time the tab is closed.
        var watcher = page.JSInterop.SetupModule(i => i.Identifier == "gitberth.watchSections");
        watcher.SetupVoid("dispose").SetException(new JSException("The page is gone."));
        page.JSInterop.SetupVoid("gitberth.scrollToId", i => (string?)i.Arguments[0] == "sec-health").SetException(new JSException("No such element."));
        page.Nav.NavigateTo("apps/postgres/settings#sec-restart");
        var (cut, _) = await ShownAsync(page, "postgres");
        // A link to a section lands on it.
        cut.WaitForAssertion(() => Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.scrollToId" && (string?)i.Arguments[0] == "sec-restart"), Wait);

        // The index: a section; then one whose element can't be scrolled to, which is still the one marked.
        await Index(cut, "sec-volumes").ClickAsync(new MouseEventArgs());
        Assert.Contains("on", Index(cut, "sec-volumes").ClassList);
        await Index(cut, "sec-health").ClickAsync(new MouseEventArgs());
        Assert.Contains("on", Index(cut, "sec-health").ClassList);

        // The jump menu: a section, then the Network tab.
        await cut.Find("#gb-tocjump-select").ChangeToAsync("sec-restart");
        Assert.Contains("on", Index(cut, "sec-restart").ClassList);
        await cut.Find("#gb-tocjump-select").ChangeToAsync("network");
        Assert.EndsWith("/apps/postgres/network", page.Nav.Uri);
        // Environment lives on its own tab.
        await Index(cut, "sec-env").ClickAsync(new MouseEventArgs());
        Assert.EndsWith("/apps/postgres/environment", page.Nav.Uri);
    }

    [Fact]
    public async Task Compose_containers_say_where_their_settings_live_and_settings_that_cant_be_read_say_so()
    {
        await using var page = new PageRig();
        StubSections(page);
        // Gitberth's own container: it can't recreate itself, and says why; the section watcher can't start (the tab works
        // without it).
        Watcher(page, new JSException("watchSections isn't there."));
        var (self, _) = await ShownAsync(page, "gitberth");
        Assert.StartsWith("Gitberth's own container.", PageRig.Text(self.Find(".gb-ro-note")));
        Assert.Empty(self.FindAll("#sec-remove"));
        // Its settings as Compose's (Gitberth found as itself by a short ID, under a project of another name).
        Watcher(page, new JSDisconnectedException("The circuit is gone."));
        var (own, _) = await ShownAsync(page, "gitberth",
            adjust: s => s with { Access = s.Access with { Compose = new ComposeService("berth", "app", ["/opt/berth/compose.yml"], "/opt/berth") } });
        Assert.StartsWith("Gitberth runs in this container, which Compose made (project berth)", PageRig.Text(own.Find(".gb-ro-note")));

        // Another container Compose made.
        page.Rig.Engine.AddLike("sample-index", "web-c", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "web", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/opt/web/compose.yml", ["com.docker.compose.project.working_dir"] = "/opt/web",
        });
        var (compose, _) = await ShownAsync(page, "web-c");
        Assert.StartsWith("Compose made this container (project web).", PageRig.Text(compose.Find(".gb-ro-note")));

        // A local image's words, and a hand-made app's.
        var view = await page.Rig.Catalog.GetAsync("sample-index", "10.1.1.80") ?? throw new InvalidOperationException("No sample-index.");
        foreach (var (source, origin, words) in new[]
                 {
                     (AppSource.Local, ImageOrigin.Pinned, "From a local image · pinned to one image by digest"),
                     (AppSource.Manual, ImageOrigin.Built, "Made by hand"),
                 })
        {
            var (cut, _) = await ShownAsync(page, "sample-index", view with { Summary = view.Summary with { Source = source, Origin = origin } });
            Assert.StartsWith(words, PageRig.Text(cut.Find("#sec-source .gb-ro-note strong").ParentElement!));
        }

        // Its settings couldn't be read.
        var lost = page.Show<AppSettingsTab>(p => p.Add(x => x.View, view).Add(x => x.LoadError, "Gitberth couldn't read its settings."));
        Assert.Contains("Its settings couldn't be read", PageRig.Text(lost.Find(".gb-banner")));
        Assert.Contains("Gitberth couldn't read its settings.", PageRig.Text(lost.Find(".gb-banner")));
        Assert.Empty(lost.FindAll(".gb-toc"));
    }

    // ---- helpers ----

    private static IElement Switch(IRenderedComponent<AppSettingsTab> cut, string title) =>
        cut.Find($"button[role=switch][aria-label='{title}']");

    private static IElement Index(IRenderedComponent<AppSettingsTab> cut, string id) =>
        cut.Find($".gb-toc a[href$='#{id}']");

    private static Task Undo(IRenderedComponent<AppSettingsTab> cut, string label) =>
        cut.Find($".gb-was button[aria-label='Undo {label}']").ClickAsync(new MouseEventArgs());

    private static Task Choose(IRenderedComponent<AppSettingsTab> cut, string section, string option) =>
        cut.FindAll($"{section} .gb-seg-btn").Single(b => PageRig.Text(b) == option).PressAsync();

    // gitberth.watchSections fails with this from now on (the newest handler wins).
    private static void Watcher(PageRig page, Exception failure) => page.JSInterop.AddInvocationHandler(new Failing("gitberth.watchSections", failure));

    // A call for a JS object that fails (bUnit's own handlers for one only answer).
    private sealed class Failing : JSRuntimeInvocationHandlerBase<IJSObjectReference>
    {
        public Failing(string identifier, Exception failure) : base(i => i.Identifier == identifier, false) => SetExceptionBase(failure);
    }

    // The sections that save on their own, and the fields with tests of their own: stand-ins.
    private static void StubSections(PageRig page)
    {
        page.ComponentFactories.AddStub<DeployHooksSection>();
        page.ComponentFactories.AddStub<ReleaseCommandSection>();
        page.ComponentFactories.AddStub<ConfigFilesSection>();
        page.ComponentFactories.AddStub<DatabasesSection>();
        page.ComponentFactories.AddStub<PreviewSettingsSection>();
        page.ComponentFactories.AddStub<ComposeSourceSection>();
        page.ComponentFactories.AddStub<AppHealthSettings>();
        page.ComponentFactories.AddStub<ResourceFields>();
        page.ComponentFactories.AddStub<SettingsLabels>();
        page.ComponentFactories.AddStub<SettingsLogging>();
        page.ComponentFactories.AddStub<SettingsAdvanced>();
    }

    // The tab as the App page shows it: its view, its settings and the drafts made from them; with how many changes it told.
    private static async Task<(IRenderedComponent<AppSettingsTab> Cut, Func<int> Changed)> ShownAsync(PageRig page, string key, AppView? view = null,
        Func<SettingsView, SettingsView>? adjust = null)
    {
        view ??= await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");
        var settings = await page.Services.GetRequiredService<AppSettingsService>().LoadAsync(key) ?? throw new InvalidOperationException($"No settings for {key}.");
        if (adjust is not null) settings = adjust(settings);
        var changes = 0;
        var cut = page.Show<AppSettingsTab>(p => p
            .Add(x => x.View, view)
            .Add(x => x.Settings, settings)
            .Add(x => x.Draft, ContainerSettingsDraft.From(settings.Container, settings.Options.SecretKeys))
            .Add(x => x.Options, AppOptionsDraft.From(settings.Options))
            .Add(x => x.Git, settings.Git is { } g ? GitOptionsDraft.From(g) : null)
            .Add(x => x.Changed, () => changes++));
        return (cut, () => changes);
    }
}
