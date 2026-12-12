using Gitberth.Compose;
using Gitberth.Services;
using Gitberth.Templates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What a person or an agent is told when Gitberth refuses something is said in plain words, never with .NET's
/// " (Parameter 'x')" after it: an inline Compose app's name, file, variables and host port (New app shows the words, a
/// template's install returns them, an agent gets them as its 400), an app's new name, a container's title, a restart
/// schedule, and a template that isn't there.
/// </summary>
public sealed class PlainWordsTests
{
    private const string OneService = """
        services:
          web:
            image: nginx:1.27
        """;

    [Fact]
    public async Task An_inline_compose_apps_refusals_are_said_in_plain_words_to_the_page_and_to_an_agent()
    {
        using var rig = new AppsRig();
        var compose = new ComposeApps(rig.Db, rig.Apps, rig.Actions, rig.Protector, rig.Home, rig.Health, rig.Stats, rig.Options, NullLogger<ComposeApps>.Instance);
        async Task<string> RefusedAsync(InlineComposeApp request) =>
            (await Assert.ThrowsAsync<ArgumentException>(() => compose.CreateInlineAsync(request, deploy: false))).Message;

        Assert.Equal("Give the app a name.", await RefusedAsync(new InlineComposeApp(" ", OneService, "web", 80, [])));
        Assert.Equal("There's no service nope in the file (it has web).", await RefusedAsync(new InlineComposeApp("Site", OneService, "nope", 80, [])));
        Assert.Equal("'1BAD' isn't a valid variable name (letters, digits and _; it can't start with a digit).",
            await RefusedAsync(new InlineComposeApp("Site", OneService, "web", 80, [new ComposeValue("1BAD", "x")])));
        Assert.Equal("Pick a host port between 1 and 65535.", await RefusedAsync(new InlineComposeApp("Site", OneService, "web", 80, []) { HostPort = 70000 }));

        // An agent's create_app hands the variable's name on as it was given: it hears the same words.
        await using var page = new PageRig();
        Assert.Equal((400, "'1BAD' isn't a valid variable name (letters, digits and _; it can't start with a digit)."),
            await page.RefusedAsync("create_app", new { source = "compose", compose_yaml = OneService, name = "site", env = new object[] { new { name = "1BAD", value = "x" } } }));
    }

    [Fact]
    public async Task A_name_a_title_or_a_restart_schedule_that_cant_be_is_refused_in_plain_words()
    {
        using var rig = new AppsRig();

        Assert.Equal("Give the app a name.", (await Assert.ThrowsAsync<ArgumentException>(() => rig.Apps.RenameAsync(rig.OrbId, " "))).Message);
        var orb = await rig.Catalog.OptionsAsync("gb-orb");
        Assert.Equal("Give the app a name.", (await Assert.ThrowsAsync<ArgumentException>(() => rig.Catalog.SaveOptionsAsync("gb-orb", orb with { Name = " " }))).Message);
        Assert.Equal($"Keep it to {Gitberth.Health.ContainerTitles.MaxLength} characters.",
            (await Assert.ThrowsAsync<ArgumentException>(() => rig.Titles.SetAsync("sample-index", new string('x', Gitberth.Health.ContainerTitles.MaxLength + 1)))).Message);
        Assert.Equal($"The shortest schedule is every {RestartInterval.MinimumMinutes} minutes.",
            (await Assert.ThrowsAsync<ArgumentException>(() => rig.Restarts.SetAsync("sample-index", new RestartInterval(1, RestartUnit.Minutes)))).Message);
    }

    [Fact]
    public async Task A_template_that_isnt_there_is_said_in_plain_words()
    {
        await using var page = new PageRig();
        var installer = page.Services.GetRequiredService<TemplateInstaller>();
        var request = new TemplateRequest("no-such-template", null, new Dictionary<string, string>());

        Assert.Equal("There's no template no-such-template.", (await Assert.ThrowsAsync<ArgumentException>(() => installer.PlanAsync(request, "host"))).Message);
        // An install returns them as its result, which New app and an agent show.
        var installed = await installer.InstallAsync(request, "host");
        Assert.Equal((false, "There's no template no-such-template."), (installed.Ok, installed.Message));
    }
}
