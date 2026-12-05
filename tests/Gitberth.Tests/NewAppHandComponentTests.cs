using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.NewApp;
using Gitberth.Docker;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Gitberth.Tests;

/// <summary>
/// New app › By hand as someone uses it: a docker run or a Compose file pasted and read as it's pasted (what Gitberth read,
/// what it won't carry over, what blocks it), a blank form with just an image, and a whole Compose file made one app; each
/// on into Configure and the review, networks the paste names made or taken out on the way.
/// </summary>
public class NewAppHandComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static IElement Paste<T>(IRenderedComponent<T> cut) where T : IComponent => cut.Find("textarea.gb-paste");

    // What Gitberth read from the paste (the read list).
    private static string Read<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find("dl.gb-read"));

    private static string Section<T>(IRenderedComponent<T> cut, string id) where T : IComponent => PageRig.Text(cut.Find($"#{id}"));

    private static void Nginx(NewAppRig app) => app.Image('6', ["nginx:1.27"], exposed: ["80/tcp"]);

    [Fact]
    public async Task A_pasted_docker_run_is_read_as_its_pasted_and_goes_on_as_pasted_with_the_networks_it_names_made_or_taken_out()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        var cut = app.Open("apps/new?from=paste");
        Assert.Equal("true", NewAppWizardComponentTests.Card(cut, "By hand").GetAttribute("aria-checked"));
        Assert.Contains("Paste it above: Gitberth reads it as you paste", NewAppRig.Text(cut));

        // What blocks it, what isn't carried over: listed, and Continue waits.
        await Paste(cut).TypeAsync("docker run -d --rm --restart sometimes nginx:1.27");
        Assert.Equal("1 thing to fix before it can be created --restart sometimes: --restart sometimes: the restart policy is no, always, unless-stopped or on-failure[:times]. "
            + "Not carried over (1) --rm: Gitberth keeps its apps: --rm would delete it the first time it stops. "
            + "1 note on how Gitberth read it No --restart: Gitberth uses unless-stopped, so it comes back after a restart of the host.", PageRig.Text(cut.Find(".gb-issues")));
        Assert.Contains("Fix what's above in the paste to go on.", NewAppRig.Text(cut));
        Assert.True(PageRig.Button(cut, "Continue").HasAttribute("disabled"));

        await Paste(cut).TypeAsync("docker run -d --name web --restart on-failure:3 -i --domainname example.lan --dns-search lan --memory-reservation 64m "
            + "--cpuset-cpus 0-1 --label tier=web --network media --network backend -p 8080:80 -v cache:/cache:ro --tmpfs /run "
            + "-e A=1 -e B=2 -e C=3 -e D=4 -e E=5 -e F=6 -e G=7 nginx:1.27 nginx -g 'daemon off;'");
        Assert.Equal("Name web Image nginx:1.27 On this host Command nginx -g daemon off; Ports 8080:80 (LAN) Storage cache → /cache (read-only), tmpfs /run "
            + "Environment A, B, C, D, E, F and 1 more Restart On failure, 3 times Networks media, backend as well as Gitberth's shared one", Read(cut));

        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("Source · docker run", PageRig.Text(cut.Find(".gb-stp--done .gb-stp-t"))), Wait);
        Assert.Equal("Everything else As the source gave it: these have no field here. Each can change after it's created. "
            + "Domain name example.lan DNS search lan Memory reservation 64 MiB CPUs it runs on 0-1 Input stdin kept open", Section(cut, "cfg-more"));
        Assert.Contains("As the paste publishes them. New ones are on the LAN; change any of them.", Section(cut, "cfg-ports"));
        IReadOnlyList<IElement> Missing() => cut.FindAll("#cfg-networks .gb-netpick-row--missing");
        Assert.Equal(["media", "backend"], Missing().Select(r => r.QuerySelector(".gb-mono")!.TextContent));
        Assert.Contains("The paste joins it, but this host has no network called media. Create it as a plain bridge network, or take it out.", PageRig.Text(Missing()[0]));

        // backend taken out; media made: Docker refuses first, then makes it but its list can't be read, then lists it.
        await PageRig.Button(Missing()[1], "Remove").PressAsync();
        Assert.Single(Missing());
        await PageRig.Button(Missing()[0], "Create it").PressAsync();
        Assert.StartsWith("Couldn't create the network media: ", app.Page.Snacks[^1]);
        app.NetworksCanBeMade();
        await PageSteps.LoseAsync(app.Page, "Apps");
        await PageRig.Button(Missing()[0], "Create it").PressAsync();
        Assert.Equal("Created the network media.", app.Page.Snacks[^1]);
        Assert.Single(Missing());
        await PageSteps.FindAsync(app.Page, "Apps");
        await PageRig.Button(Missing()[0], "Create it").PressAsync();
        cut.WaitForAssertion(() => Assert.Empty(Missing()), Wait);
        Assert.Equal("true", cut.FindAll("#cfg-networks [role=checkbox]").Single(b => PageRig.Text(b).StartsWith("media", StringComparison.Ordinal)).GetAttribute("aria-checked"));

        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Contains("Network name web on gitberth and on media", NewAppRig.Text(cut));
    }

    [Fact]
    public async Task A_paste_on_the_hosts_network_or_another_containers_is_read_configured_and_reviewed_as_such()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        var cut = app.Open("apps/new?from=paste");

        await Paste(cut).TypeAsync("docker run --name tunnel --network host nginx:1.27");
        Assert.Contains("Ports None of its own: it listens on the host's ports.", Read(cut));
        Assert.Contains("Network The host's own: no Docker network, reached at the host's address", Read(cut));
        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#cfg-name")), Wait);
        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Matches("Network The host's own: reached at .+, not by name", NewAppRig.Text(cut));

        // Back to the paste by the crumb: the same source, a new paste.
        await cut.Find(".gb-crumbs a[href='apps/new']").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#cfg-name"));
        await Paste(cut).TypeAsync("docker run --name sidecar --network container:db nginx:1.27");
        Assert.Contains("Network db's (it shares that container's): no Docker network", Read(cut));
        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#cfg-name")), Wait);
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Network mode", "db's").GetAttribute("aria-checked"));
        Assert.Contains("It shares db's network: that container's addresses and ports are its own.", Section(cut, "cfg-networks"));
        Assert.Contains("It's reached wherever db is.", Section(cut, "cfg-networks"));
        Assert.Contains("Addresses its other container's", PageRig.Text(cut.Find(".gb-preview")));
        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Contains("Network db's (it shares that container's): no name on a network", NewAppRig.Text(cut));
    }

    [Fact]
    public async Task A_review_with_a_network_this_host_lacks_and_too_little_disk_to_pull_says_both_and_creates_nothing()
    {
        await using var app = new NewAppRig();
        app.Disk = new Gitberth.Images.DiskSpace(1L << 30, 100L << 30);
        var cut = app.Open("apps/new?from=paste");
        await Paste(cut).TypeAsync("docker run --name cache --network media redis:7-alpine");
        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.False(PageRig.Button(cut, "Review and create").HasAttribute("disabled")), Wait);

        await PageRig.Button(cut, "Review and create").PressAsync();
        var review = cut.FindAll("section.gb-card.gb-sec").First(s => PageRig.Text(s).StartsWith("Review", StringComparison.Ordinal));
        Assert.Contains("Image redis:7-alpine Pulled first Disk 1.1 GB free of 107.4 GB Too little to pull", PageRig.Text(review));
        Assert.Contains("One setting needs changing There's no network called media on this host: create it or take it out under Network, in Configure.", PageRig.Text(review));
        Assert.Contains("Not enough disk to pull it Only 1.1 GB free on Docker's disk. Free some space first.", PageRig.Text(review));
        Assert.True(PageRig.Button(cut, "Create and start").HasAttribute("disabled"));

        await PageRig.Button(review, "Change settings").PressAsync();
        Assert.Equal("media", cut.Find("#cfg-networks .gb-netpick-row--missing .gb-mono").TextContent);
    }

    [Fact]
    public async Task Each_restart_policy_and_a_paste_without_ports_read_in_words()
    {
        await using var app = new NewAppRig();
        var cut = app.Open("apps/new?from=paste");
        foreach (var (flag, words) in new[] { ("--restart no ", "Never"), ("--restart always ", "Always"), ("--restart on-failure ", "On failure"), ("", "Unless stopped") })
        {
            await Paste(cut).TypeAsync($"docker run {flag}redis:7-alpine");
            Assert.Contains($"Restart {words}", Read(cut));
        }
        Assert.Contains("Image redis:7-alpine Ports None. It doesn't serve anything.", Read(cut));
        Assert.Empty(cut.FindAll("dl.gb-read .gb-tag--good"));
    }

    private const string TwoServices = """
        name: shop
        services:
          web:
            image: nginx:1.27
            ports:
              - "8080:80"
            environment:
              DB_PASSWORD: ${DB_PASSWORD:?}
              TITLE: ${TITLE:-Shop}
          worker:
            image: redis:7-alpine
            command: ["redis-server", "--appendonly", "yes"]
        """;

    [Fact]
    public async Task A_pasted_compose_file_is_one_app_or_one_service_of_it_and_a_paste_that_cant_be_read_says_why()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        var cut = app.Open("apps/new?from=paste");
        await NewAppWizardComponentTests.Seg(cut, "How", "Compose").PressAsync();
        Assert.Equal("A Compose file", Paste(cut).GetAttribute("aria-label"));

        await Paste(cut).TypeAsync(TwoServices);
        Assert.Equal("true", cut.FindAll("[role=radiogroup][aria-label='What to make of it'] [role=radio]")[0].GetAttribute("aria-checked"));
        Assert.Contains("One app with all 2 services web, worker, deployed together with docker compose", NewAppRig.Text(cut));
        Assert.NotEmpty(cut.FindAll("#gb-whole-name"));

        // One service as an app of its own: the worker picked.
        await cut.FindAll("[role=radiogroup][aria-label='What to make of it'] [role=radio]")[1].PressAsync();
        Assert.Empty(cut.FindAll("#gb-whole-name"));
        Assert.Contains("Name web Image nginx:1.27 On this host", Read(cut));
        await NewAppWizardComponentTests.Seg(cut, "Service", "worker").PressAsync();
        Assert.Contains("Name worker Image redis:7-alpine Command redis-server --appendonly yes", Read(cut));
        // All of them after all, then the worker again.
        await cut.FindAll("[role=radiogroup][aria-label='What to make of it'] [role=radio]")[0].PressAsync();
        Assert.NotEmpty(cut.FindAll("#gb-whole-name"));
        await cut.FindAll("[role=radiogroup][aria-label='What to make of it'] [role=radio]")[1].PressAsync();
        Assert.Contains("Name worker Image redis:7-alpine", Read(cut));
        await PageRig.Button(cut, "Continue").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("Source · Compose", PageRig.Text(cut.Find(".gb-stp--done .gb-stp-t"))), Wait);

        // Back: YAML that can't be read says where; an empty paste asks for one.
        await PageRig.Button(cut, "Back to the source").PressAsync();
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "How", "Compose").GetAttribute("aria-checked"));
        await Paste(cut).TypeAsync("services:\n  web: [\n");
        Assert.Contains("1 thing to fix before it can be created The YAML can't be read at line", PageRig.Text(cut.Find(".gb-issues")));
        await Paste(cut).TypeAsync("   ");
        Assert.Empty(cut.FindAll(".gb-issues"));
        Assert.Contains("Paste it above: Gitberth reads it as you paste", NewAppRig.Text(cut));
    }

    [Fact]
    public async Task A_blank_form_takes_an_image_says_whether_its_here_and_goes_on_with_enter()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        app.Engine.InspectFails = name => name == "redis:7" ? new DockerApiException(500, "Docker's image store is locked.") : null;
        var cut = app.Open("apps/new?from=paste");
        await NewAppWizardComponentTests.Seg(cut, "How", "Blank form").PressAsync();
        IElement Image() => cut.Find("#gb-hand-image");
        string Status() => PageRig.Text(cut.Find(".gb-handsrc [role=status]"));

        await Image().TypeAsync("nginx:1.27");
        Assert.Equal("On this host: 123.5 MB · exposes 80/tcp", Status());
        await Image().TypeAsync("Not An Image!");
        Assert.Equal("That isn't an image reference.", Status());
        Assert.True(PageRig.Button(cut, "Continue").HasAttribute("disabled"));
        // Enter on something that isn't an image goes nowhere.
        await Image().KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.NotEmpty(cut.FindAll("#gb-hand-image"));
        // Docker can't say whether it has it: it's taken as one to pull.
        await Image().TypeAsync("redis:7");
        Assert.Equal("Not on this host: it's pulled when the app is created.", Status());

        await Image().TypeAsync("nginx:1.27");
        await Image().KeyDownAsync(new KeyboardEventArgs { Key = "Tab" });
        Assert.NotEmpty(cut.FindAll("#gb-hand-image"));
        await Image().KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Assert.Equal("Source · By hand", PageRig.Text(cut.Find(".gb-stp--done .gb-stp-t"))), Wait);
        Assert.Equal("nginx", cut.Find("#cfg-name").GetAttribute("value"));
        Assert.Equal("nginx:1.27 Already on this host", PageRig.Text(cut.Find("#cfg-basics .gb-netpick-row")));
    }

    [Fact]
    public async Task A_whole_compose_file_takes_its_name_web_service_port_and_values_before_its_made_one_app()
    {
        await using var app = new NewAppRig();
        var cut = app.Open("apps/new?from=paste");
        await NewAppWizardComponentTests.Seg(cut, "How", "Compose").PressAsync();
        await Paste(cut).TypeAsync(TwoServices);
        cut.WaitForAssertion(() => Assert.Equal("shop", cut.Find("#gb-whole-name").GetAttribute("value")), Wait);
        Assert.Equal("80", cut.Find("#gb-whole-port").GetAttribute("value"));
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Web service", "web").GetAttribute("aria-checked"));
        Assert.Contains("Creates the Compose project gb-shop with 2 services, then pulls, builds and starts them.", NewAppRig.Text(cut));

        // The worker made the web service: its port is its own (none); the web's typed back.
        await NewAppWizardComponentTests.Seg(cut, "Web service", "worker").PressAsync();
        Assert.Null(cut.Find("#gb-whole-port").GetAttribute("value"));
        Assert.Contains("Its containers are gb-shop_worker and the like.", NewAppRig.Text(cut));
        await NewAppWizardComponentTests.Seg(cut, "Web service", "web").PressAsync();
        await cut.Find("#gb-whole-port").TypeAsync("8088");
        Assert.Equal("8088", cut.Find("#gb-whole-port").GetAttribute("value"));

        // A value the file needs, left empty: Create says so and waits for it.
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Assert.Contains("Not created yet The file needs DB_PASSWORD: give it a value.", NewAppRig.Text(cut));
        Assert.True(PageRig.Button(cut, "Create and deploy").HasAttribute("disabled"));
        await cut.Find("input[aria-label='DB_PASSWORD']").TypeAsync("hunter2-hunter2");
        Assert.Equal("password", cut.Find("input[aria-label='DB_PASSWORD']").GetAttribute("type"));
        Assert.DoesNotContain("The file needs DB_PASSWORD", NewAppRig.Text(cut));

        // The name can't be checked against Docker: it goes on with the name as typed.
        app.Page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker didn't answer.");
        await cut.Find("#gb-whole-name").TypeAsync("Shop Front");
        app.Page.Rig.Engine.BeforeRequest = null;
        Assert.Contains("Creates the Compose project gb-shop-front with 2 services", NewAppRig.Text(cut));

        // The database refuses the new app: it's said, and nothing opens.
        await PageSteps.LoseAsync(app.Page, "Apps");
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Not created yet", NewAppRig.Text(cut)), Wait);
        Assert.Contains("no such table", NewAppRig.Text(cut), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("/apps/new?from=paste", app.Page.Nav.Uri);
        await PageSteps.FindAsync(app.Page, "Apps");
    }
}
