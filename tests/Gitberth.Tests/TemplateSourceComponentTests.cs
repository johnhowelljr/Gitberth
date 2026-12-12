using System.Text;
using Bunit;
using Gitberth.Components.NewApp;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Images;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Gitberth.Templates;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// New app › Templates, a template's page as someone uses it: its name, domain and inputs (each kind) planned as they're
/// typed, Install refused with what stops it, and a template that needs Postgres setting up a server and following it to
/// the end; with what it says when the domains, the plan, the install or the server can't be had.
/// </summary>
public class TemplateSourceComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private const string Notes = """
        id: notes
        name: Notes
        tagline: A place for notes.
        description: Notes keeps your notes in one place, with tags and search, and an API for everything else you use.
        category: Documents
        website: https://notes.example
        source: https://github.com/example/notes
        license: MIT
        icon: notes.svg
        icon_source: monogram
        memory: 128
        web:
          service: web
          port: 8080
          health: /health
        inputs:
          - name: ADMIN_EMAIL
            label: Admin's email
            required: true
            kind: email
          - name: SITE_URL
            label: Public address
            kind: url
          - name: WORKERS
            label: Workers
            default: "2"
            kind: number
          - name: GREETING
            label: Greeting
            kind: text
          - name: SIGNUPS
            label: Anyone can sign up
            default: "false"
            kind: bool
        secrets:
          - name: SECRET_KEY
            length: 32
        notes:
          - The first account is the admin.
        compose: |
          services:
            web:
              image: example/notes:1.2.3
              environment:
                ADMIN_EMAIL: ${ADMIN_EMAIL}
                SITE_URL: ${SITE_URL}
                WORKERS: ${WORKERS}
                GREETING: ${GREETING}
                SIGNUPS: ${SIGNUPS}
                SECRET_KEY: ${SECRET_KEY}
                PUBLIC_URL: ${APP_URL}
              volumes:
                - data:/data
          volumes:
            data:
        """;

    private const string Board = """
        id: board
        name: Board
        tagline: Kanban boards for a team.
        description: Board keeps a team's work on kanban boards, with cards, due dates and comments, its data in Postgres.
        category: Productivity
        website: https://board.example
        source: https://github.com/example/board
        license: MIT
        icon: board.svg
        icon_source: monogram
        memory: 128
        web:
          service: web
          port: 3000
          health: /health
        databases:
          - kind: postgres
            variable: DATABASE_URL
        compose: |
          services:
            web:
              image: example/board:2.0.0
              environment:
                DB_HOST: ${DATABASE_URL_HOST}
                DB_PASSWORD: ${DATABASE_URL_PASSWORD}
                PUBLIC_URL: ${APP_URL}
        """;

    // A wiki that keeps its sessions in a Redis of its own.
    private const string Wiki = """
        id: wiki
        name: Wiki
        tagline: A wiki for a team.
        description: Wiki keeps a team's pages in one place, with history and search, and links between everything it holds.
        category: Documents
        website: https://wiki.example
        source: https://github.com/example/wiki
        license: MIT
        icon: wiki.svg
        icon_source: monogram
        memory: 128
        web:
          service: web
          port: 3000
          health: /health
        databases:
          - kind: redis
            variable: REDIS_URL
        compose: |
          services:
            web:
              image: example/wiki:3.1.0
              environment:
                REDIS_URL: ${REDIS_URL}
                PUBLIC_URL: ${APP_URL}
        """;

    private const string Icon ="""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="15" fill="#5b7cfa"/></svg>""";

    private static TemplateCatalog Catalog()
    {
        var catalog = new TemplateCatalog([("notes.yaml", Encoding.UTF8.GetBytes(Notes)), ("notes.svg", Encoding.UTF8.GetBytes(Icon)),
            ("board.yaml", Encoding.UTF8.GetBytes(Board)), ("board.svg", Encoding.UTF8.GetBytes(Icon)),
            ("wiki.yaml", Encoding.UTF8.GetBytes(Wiki)), ("wiki.svg", Encoding.UTF8.GetBytes(Icon))]);
        Assert.Empty(catalog.LoadProblems);
        return catalog;
    }

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    private static void Says<T>(IRenderedComponent<T> cut, string expected) where T : IComponent
    {
        var text = Text(cut);
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Expected \"{expected}\" in: {text}");
    }

    private static IRenderedComponent<TemplateSource> Open(PageRig page, string id)
    {
        var cut = page.Show<TemplateSource>(p => p.Add(x => x.TemplateId, id));
        cut.WaitForAssertion(() => Assert.DoesNotContain("Compose app called …", Text(cut)), Wait);
        return cut;
    }

    [Fact]
    public async Task Runs_on_offers_a_server_for_a_template_with_one_service_and_says_why_not_for_one_with_more()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        var cut = Open(page, "uptime-kuma");
        var server = cut.Find(".gb-runson-choice[data-server='pve-1']");
        Assert.False(server.HasAttribute("disabled"));
        server.Click();
        cut.WaitForAssertion(() => Says(cut, "Installs it on Rack as an app called uptime-kuma, its container at its own address on your LAN, then pulls it here, ships it there and starts it."), Wait);
        Says(cut, "Its own address on your LAN, port 3001");
        Says(cut, "Its container there is gb-uptime-kuma.");
        Assert.Equal("true", cut.Find(".gb-runson-choice[data-server='pve-1']").GetAttribute("aria-checked"));

        var ghost = Open(page, "ghost");
        Assert.True(ghost.Find(".gb-runson-choice[data-server='pve-1']").HasAttribute("disabled"));
        Says(ghost, TemplateOnServer.OnThisHostOnly(TemplateCatalog.Bundled.Find("ghost")!)!);
    }

    [Fact]
    public async Task A_templates_name_and_inputs_are_planned_as_theyre_typed_and_install_says_what_stops_it()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(Catalog());
        var cut = Open(page, "notes");
        Says(cut, "Installs it as a Compose app called notes, then pulls and starts it.");
        Assert.Equal(["email", "url", "number", "text"],
            new[] { "ADMIN_EMAIL", "SITE_URL", "WORKERS", "GREETING" }.Select(n => cut.Find($"#gb-tpl-in-{n}").GetAttribute("type")));
        Assert.Equal("2", cut.Find("#gb-tpl-in-WORKERS").GetAttribute("value"));

        // A name typed twice quickly: planned once, for the last.
        var first = cut.Find("#gb-tpl-appname").TypeAsync("My");
        await cut.Find("#gb-tpl-appname").TypeAsync("Team Notes");
        await first;
        cut.WaitForAssertion(() => Says(cut, "Installs it as a Compose app called team-notes"), Wait);
        Says(cut, "Its containers are gb-team-notes_web and the like.");
        await cut.Find("#gb-tpl-in-GREETING").TypeAsync("Hello there");
        await cut.Find("button[role=switch][aria-label='Anyone can sign up']").PressAsync();
        Assert.Equal("true", cut.Find("button[role=switch][aria-label='Anyone can sign up']").GetAttribute("aria-checked"));

        // Install without the admin's email: said under its field, not in the list of what stops it.
        await PageRig.Button(cut, "Install Notes").PressAsync();
        Says(cut, "Admin's email");
        Assert.NotEmpty(cut.FindAll(".gb-field--error, .gb-input--error, [class*=error]"));
        Assert.DoesNotContain(cut.FindAll(".gb-banner, [class*=gb-banner]"), b => PageRig.Text(b).StartsWith("Not installed yet Admin's email", StringComparison.Ordinal));

        // The database refuses what the plan reads: said, nothing made.
        await cut.Find("#gb-tpl-in-ADMIN_EMAIL").TypeAsync("me@example.com");
        await PageSteps.LoseAsync(page, "Apps");
        await PageRig.Button(cut, "Install Notes").PressAsync();
        Says(cut, "Not installed yet It wasn't installed:");
        await PageSteps.FindAsync(page, "Apps");
        // Typed again: the plan works, and what stopped it goes.
        await cut.Find("#gb-tpl-in-GREETING").TypeAsync("Hello");
        cut.WaitForAssertion(() => Assert.DoesNotContain("Not installed yet", Text(cut)), Wait);
    }

    [Fact]
    public async Task An_install_refused_when_its_made_says_why_and_opens_nothing()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(Catalog());
        // Docker can't start its Redis: it's taken away again, and said.
        page.Rig.Engine.Failing["run"] = "docker: Error response from daemon: no space left on device.";
        var cut = Open(page, "wiki");
        Says(cut, "A Redis of its own REDIS_URL");
        await PageRig.Button(cut, "Install Wiki").PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Not installed yet Its Redis database couldn't be made:"), Wait);
        Says(cut, "Nothing was kept.");
        Assert.EndsWith("/", page.Nav.Uri);
    }

    [Fact]
    public async Task Without_its_domains_settings_or_a_way_to_set_up_a_server_the_page_still_says_what_it_can()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(Catalog());
        // The domains' setting can't be read: no Domain field. And no server can be set up from here.
        var broken = new SettingsService(new LostDb(), page.Rig.Protector);
        page.Services.AddSingleton(new DomainService(page.Rig.Db, broken, new CloudflareApi(page.Http), new TunnelLocator(page.Rig.Home), page.Rig.Home, NullLogger<DomainService>.Instance));
        page.Services.AddSingleton(new DatabaseServers(page.Rig.Home, page.Rig.Settings, page.Rig.Options, NullLogger<DatabaseServers>.Instance));
        var cut = Open(page, "board");

        Assert.Empty(cut.FindAll("#gb-tpl-domain"));
        Says(cut, "It needs a Postgres server There's none Gitberth can use yet.");
        Assert.True(PageRig.Button(cut, "Install Board").HasAttribute("disabled"));
        await PageRig.Button(cut, "Set up a Postgres server").PressAsync();
        Assert.Contains("Gitberth can't set up a server from here.", page.Snacks);
    }

    // A database Gitberth can't open at all.
    private sealed class LostDb : Microsoft.EntityFrameworkCore.IDbContextFactory<Gitberth.Data.GitberthDb>
    {
        public Gitberth.Data.GitberthDb CreateDbContext() => throw new InvalidOperationException("The settings can't be read.");
    }

    [Fact]
    public async Task A_template_that_needs_postgres_sets_up_a_server_and_follows_it_until_its_ready()
    {
        await using var app = new NewAppRig();
        app.Page.Services.AddSingleton(Catalog());
        // Setting up a server: postgres:18 pulled, its row and its first start each held, so every phase shows.
        app.Docker.PullGate = new TaskCompletionSource();
        app.Docker.Pulls["docker.io/library/postgres:18"] = (["""{"status":"Status: Downloaded newer image for postgres:18"}"""],
            () => app.Docker.Add(DockerFixtures.Json("image-postgres.json").AsObject()));
        app.Steps.RowGate = new TaskCompletionSource();
        var engineDone = new TaskCompletionSource<Gitberth.Network.PortChangeResult>();
        Gitberth.Network.PortChangeJob? engine = null;
        app.Steps.Engine = plan => engine = new Gitberth.Network.PortChangeJob(plan) { Completion = engineDone.Task };
        var servers = new DatabaseServers(app.Page.Rig.Home, app.Page.Rig.Settings, app.Page.Rig.Options, NullLogger<DatabaseServers>.Instance,
            new Lazy<ImageService>(() => app.Images), new Lazy<AppCreator>(() => app.Creator), app.Page.Audit);
        app.Page.Services.AddSingleton(servers);
        var cut = Open(app.Page, "board");
        Says(cut, "It needs a Postgres server");

        await PageRig.Button(cut, "Set up a Postgres server").PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Pulling postgres:18…"), Wait);
        Assert.True(PageRig.Button(cut, "Set up a Postgres server").HasAttribute("disabled"));
        app.Docker.PullGate.SetResult();
        cut.WaitForAssertion(() => Says(cut, "Creating the server…"), Wait);
        app.Steps.RowGate.SetResult();
        cut.WaitForAssertion(() => Assert.NotNull(engine), Wait);
        // The engine is there a moment before the create listens for its steps: the step is reported (the same step, so it
        // stays one) until the create hears it.
        var check = new Gitberth.Network.PortChangeStep(1, 2, "Checking that it stays up for 15 s", Gitberth.Network.StepState.Running);
        cut.WaitForAssertion(() =>
        {
            engine!.Report(check);
            Says(cut, "Checking that it stays up…");
        }, Wait);
        // The moment its job is over and its creation not yet (too short for the page's 1-second look to see, as a rule).
        servers.Creation!.Enter("Done");
        cut.WaitForAssertion(() => Says(cut, "Setting up the server…"), Wait);

        // Made: said, and it's where new databases go.
        engineDone.SetResult(new Gitberth.Network.PortChangeResult(Gitberth.Network.PortChangeOutcome.Done, "It answers."));
        cut.WaitForAssertion(() => Assert.Contains("The Postgres server postgres is ready: new databases go on it.", app.Page.Snacks), Wait);
        Assert.Equal("postgres", await app.Page.Rig.Settings.GetAsync(SettingKeys.DatabasesDefaultServer));

        // The page goes: its typing and its look go with it.
        await cut.Find("#gb-tpl-appname").InputAsync(new ChangeEventArgs { Value = "Team board" });
        await app.Page.DisposeComponentsAsync();
    }

    [Fact]
    public async Task A_page_left_while_its_server_is_set_up_stops_following_it_and_the_server_is_made_all_the_same()
    {
        await using var app = new NewAppRig();
        app.Page.Services.AddSingleton(Catalog());
        app.Docker.PullGate = new TaskCompletionSource();
        app.Docker.Pulls["docker.io/library/postgres:18"] = (["""{"status":"Status: Downloaded newer image for postgres:18"}"""],
            () => app.Docker.Add(DockerFixtures.Json("image-postgres.json").AsObject()));
        var servers = new DatabaseServers(app.Page.Rig.Home, app.Page.Rig.Settings, app.Page.Rig.Options, NullLogger<DatabaseServers>.Instance,
            new Lazy<ImageService>(() => app.Images), new Lazy<AppCreator>(() => app.Creator), app.Page.Audit);
        app.Page.Services.AddSingleton(servers);
        var cut = Open(app.Page, "board");
        await PageRig.Button(cut, "Set up a Postgres server").PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Pulling postgres:18…"), Wait);

        // Left while it pulls: the page stops looking; the server is made without it, and nothing is said on a page that's gone.
        await app.Page.DisposeComponentsAsync();
        app.Docker.PullGate.SetResult();
        await servers.Creation!.Completion.WaitAsync(Wait);
        Assert.DoesNotContain(app.Page.Snacks, s => s.Contains("is ready", StringComparison.Ordinal));
    }
}
