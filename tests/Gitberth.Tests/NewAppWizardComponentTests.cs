using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.NewApp;
using Gitberth.Docker;
using Microsoft.AspNetCore.Components;

namespace Gitberth.Tests;

/// <summary>
/// New app (apps/new) as someone uses it: a local image picked from the host's, an image named in the address, and
/// Configure's every field followed into "What will run"; with what the page says when Docker can't list its images.
/// </summary>
public class NewAppWizardComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    // The local list's rows.
    private static IReadOnlyList<IElement> Rows<T>(IRenderedComponent<T> cut) where T : IComponent => cut.FindAll(".gb-reslist .gb-resrow");

    // A choice of a segmented control, by the group's label and the choice's text.
    internal static IElement Seg<T>(IRenderedComponent<T> cut, string group, string option) where T : IComponent =>
        cut.FindAll($"[role=radiogroup][aria-label='{group}'] [role=radio]").First(b => PageRig.Text(b).StartsWith(option, StringComparison.Ordinal));

    // A source card, by its title.
    internal static IElement Card<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.FindAll(".gb-srccard").First(c => c.QuerySelector(".gb-srccard-t")!.TextContent == title);

    private static string Section<T>(IRenderedComponent<T> cut, string id) where T : IComponent => PageRig.Text(cut.Find($"#{id}"));

    private static string Preview<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find(".gb-preview"));

    // Configure works the plan out again 450 ms after the last edit: edits made one after another don't wait for it (each
    // restarts the wait, as typing does), so these don't await what the edit sets off. A plan that ends meanwhile renders
    // the page again, so the control is found and used with no render in between, on the page as it is now.
    internal static Task Tap<T>(IRenderedComponent<T> cut, Func<IElement> control) where T : IComponent => cut.InvokeAsync(() =>
    {
        var found = control();
        if (found.HasAttribute("disabled")) throw new InvalidOperationException($"\"{found.TextContent.Trim()}\" is disabled: nobody can click it.");
        found.Click();
    });

    internal static Task Set<T>(IRenderedComponent<T> cut, Func<IElement> field, object value) where T : IComponent => cut.InvokeAsync(() => field().Change(value));

    [Fact]
    public async Task The_local_images_are_listed_by_use_a_page_at_a_time_and_the_one_picked_is_configured()
    {
        await using var app = new NewAppRig();
        // Thirteen images nothing runs, redis that a container runs (two tags), and one of Gitberth's own builds.
        var ids = "abcdef3456789";
        for (var i = 0; i < ids.Length; i++) app.Image(ids[i], [$"tool-{i:00}:1"], daysAgo: i + 1);
        app.Image('1', ["redis:7-alpine", "redis:7"], exposed: ["6379/tcp"], daysAgo: 800);
        app.Docker.Uses("cache", ImageKit.Id('1'), "redis:7-alpine");
        app.Image('2', ["gitberth/orb:1d2948c"], daysAgo: 30);

        var cut = app.Open("apps/new?source=local");

        cut.WaitForAssertion(() => Assert.Contains("15 images · 1.9 GB", NewAppRig.Text(cut)), Wait);
        Assert.Equal("true", Card(cut, "Local image").GetAttribute("aria-checked"));
        Assert.Contains("Run an image that's already on this host, with no pull: 15 images, 1.9 GB.", PageRig.Text(Card(cut, "Local image")));
        // Not in use first: the thirteen nothing runs, twelve at a time.
        Assert.Equal(12, Rows(cut).Count);
        await PageRig.Button(cut, "Show 1 more").PressAsync();
        Assert.Equal(13, Rows(cut).Count);
        Assert.All(Rows(cut), r => Assert.Contains("Not used", PageRig.Text(r), StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(".gb-card-foot button"));

        await Seg(cut, "Show", "Built by Gitberth").PressAsync();
        Assert.StartsWith("gitberth/orb:1d2948c 123.5 MB · built or pulled 4 weeks ago", PageRig.Text(Assert.Single(Rows(cut))));

        await Seg(cut, "Show", "All").PressAsync();
        Assert.Equal(15, Rows(cut).Count);
        var redis = Rows(cut).Single(r => PageRig.Text(r).StartsWith("redis:7-alpine", StringComparison.Ordinal));
        Assert.Equal("redis:7-alpine 123.5 MB · built or pulled 2 years ago · also redis:7 Used by 1 container Use", PageRig.Text(redis));

        await PageRig.Button(redis, "Use").PressAsync();

        cut.WaitForAssertion(() => Assert.Contains("Source · Local image", PageRig.Text(cut.Find(".gb-stepper"))), Wait);
        Assert.Equal("redis", cut.Find("#cfg-name").GetAttribute("value"));
        Assert.Contains("redis:7-alpine local image Already on this host", Section(cut, "cfg-basics"));
        Assert.Contains("New app from redis:7-alpine", NewAppRig.Text(cut));

        await PageRig.Button(cut, "Back to the source").PressAsync();

        Assert.Equal("Source", PageRig.Text(cut.Find(".gb-stp--on .gb-stp-t")));
        Assert.Empty(cut.FindAll("#cfg-name"));
        Assert.Equal("true", Card(cut, "Local image").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task With_every_image_in_use_none_built_or_docker_not_listing_them_the_local_list_says_so()
    {
        await using (var app = new NewAppRig())
        {
            app.Image('1', ["redis:7-alpine"]);
            app.Docker.Uses("cache", ImageKit.Id('1'));
            var cut = app.Open("apps/new?source=local");

            cut.WaitForAssertion(() => Assert.Contains("Every image is in use Show all of them to run another container from one.", NewAppRig.Text(cut)), Wait);
            await Seg(cut, "Show", "Built by Gitberth").PressAsync();
            Assert.Contains("No images here Pull one from a registry instead.", NewAppRig.Text(cut));
            Assert.Empty(Rows(cut));
        }

        await using (var app = new NewAppRig())
        {
            app.Engine.ListFails = new DockerApiException(500, "Docker's image store is busy.");
            var cut = app.Open("apps/new?source=local");

            cut.WaitForAssertion(() => Assert.Contains("Docker didn't list its images Docker's image store is busy.", NewAppRig.Text(cut)), Wait);
            // The source card says nothing of a count it doesn't know.
            Assert.Equal("Run an image that's already on this host, with no pull.", PageRig.Text(Card(cut, "Local image").QuerySelector(".gb-srccard-d")!));
        }
    }

    // nginx on the host: it exposes 80, declares a cache folder and sets two variables of its own.
    private static void Nginx(NewAppRig app) => app.Image('6', ["nginx:1.27"], exposed: ["80/tcp"], volumes: ["/var/cache/nginx"],
        env: ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "NGINX_VERSION=1.27.0"]);

    // Configure, opened on an image named in the address, its first plan read (Review and create is no longer busy).
    internal static Task<IRenderedComponent<NewAppPage>> ConfigureAsync(NewAppRig app, string address = "apps/new?use=nginx:1.27")
    {
        var cut = app.Open(address);
        cut.WaitForAssertion(() => Assert.False(PageRig.Button(cut, "Review and create").HasAttribute("disabled")), Wait);
        return Task.FromResult(cut);
    }

    // The create's card, and the line under its title.
    private static string Progress<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find(".gb-sec[aria-live=polite]"));

    private static string Phase<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find(".gb-sec[aria-live=polite] .gb-sec-head p"));

    private static string Lead<T>(IRenderedComponent<T> cut) where T : IComponent => PageRig.Text(cut.Find(".gb-lead"));

    [Fact]
    public async Task The_review_says_what_will_happen_and_each_phase_of_the_create_shows_until_it_fails_or_opens_the_new_app()
    {
        await using var app = new NewAppRig();
        // redis:7-alpine isn't on the host and its registry can't be read: it's pulled first, onto a disk getting low.
        app.Disk = new Gitberth.Images.DiskSpace(12L << 30, 100L << 30);
        app.Steps.Inner.Taken.Add("redis");
        var cut = await ConfigureAsync(app, "apps/new?use=redis:7-alpine");
        Assert.Contains("1 note on how Gitberth read it redis:7-alpine: redis:7-alpine isn't on this host yet: once it's pulled, its ports and volumes are filled in.",
            Section(cut, "cfg-basics"));
        Assert.Contains("redis is taken on gitberth: it's called redis-2. Its container is gb-redis-2.", Section(cut, "cfg-basics"));
        Assert.Contains("Pulled when it's created", Section(cut, "cfg-basics"));

        // The review, then back to the settings and to the review again.
        await PageRig.Button(cut, "Review and create").PressAsync();
        var review = NewAppRig.Text(cut);
        Assert.Equal("One last look. Nothing is created until you press Create.", Lead(cut));
        Assert.Contains("Review Pulls redis:7-alpine, then creates gb-redis-2 and starts it.", review);
        Assert.Contains("Name redis Container gb-redis-2 redis is taken on gitberth: it's called redis-2 Network name redis-2 on gitberth", review);
        Assert.Contains("Image redis:7-alpine Pulled first Disk 12.9 GB free of 107.4 GB Getting low", review);
        Assert.Single(cut.FindAll(".gb-impact-row.gb-tone-info"));
        Assert.Contains("The docker run it amounts to", review);
        Assert.Equal("Create", PageRig.Text(cut.Find(".gb-stp--on .gb-stp-t")));
        await PageRig.Button(cut, "Change settings").PressAsync();
        Assert.NotEmpty(cut.FindAll("#cfg-name"));
        await PageRig.Button(cut, "Review and create").PressAsync();

        // The moment between Create and the create's first step: the card is up, getting ready.
        var jobField = typeof(NewAppPage).GetField("job", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await cut.InvokeAsync(() => jobField.SetValue(cut.Instance, new Gitberth.Sources.CreateJob("redis-2")));
        cut.Render();
        Assert.Equal("Creating gb-redis-2 Getting ready…", PageRig.Text(cut.Find(".gb-sec[aria-live=polite] .gb-sec-head")));
        await cut.InvokeAsync(() => jobField.SetValue(cut.Instance, null));
        cut.Render();

        // Created for real: the pull, the row and the engine each held, so every phase shows.
        app.Docker.PullGate = new TaskCompletionSource();
        app.Docker.Pulls["docker.io/library/redis:7-alpine"] = ([
            """{"status":"Pulling fs layer","progressDetail":{},"id":"a1"}""",
            """{"status":"Downloading","progressDetail":{"current":1048576,"total":4194304},"id":"a1"}""",
            """{"status":"Pull complete","progressDetail":{},"id":"a1"}""",
            """{"status":"Status: Downloaded newer image for redis:7-alpine"}"""], () => app.Image('7', ["redis:7-alpine"], exposed: ["6379/tcp"]));
        app.Steps.RowGate = new TaskCompletionSource();
        var engineDone = new TaskCompletionSource<Gitberth.Network.PortChangeResult>();
        Gitberth.Network.PortChangeJob? engine = null;
        app.Steps.Engine = plan => engine = new Gitberth.Network.PortChangeJob(plan) { Completion = engineDone.Task };
        app.Steps.Inner.LeftBehind = true;

        var create = PageRig.Button(cut, "Create and start").PressAsync();

        cut.WaitForAssertion(() => Assert.Equal("Pulling the image…", Phase(cut)), Wait);
        Assert.StartsWith("Creating gb-redis-2", Progress(cut));
        Assert.Contains("Pulling redis:7-alpine ·", Progress(cut));
        Assert.Equal("Creating it now. It carries on if you leave this page.", Lead(cut));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Create and start");
        app.Docker.PullGate.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("Creating the container…", Phase(cut)), Wait);
        app.Steps.RowGate.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("Starting it…", Phase(cut)), Wait);
        // "Starting it…" shows as the engine starts, a moment before the create listens for the engine's steps: the step is
        // reported (the same step, so it stays one) until the create hears it.
        var check = new Gitberth.Network.PortChangeStep(1, 2, "Checking that 10.1.1.80:6379 answers", Gitberth.Network.StepState.Running);
        cut.WaitForAssertion(() =>
        {
            engine!.Report(check);
            Assert.Equal("Checking it answers…", Phase(cut));
        }, Wait);
        Assert.Contains("Checking that 10.1.1.80:6379 answers", Progress(cut));

        // Its first start fails and Docker keeps the container: it's said, with its last output and the way to it.
        engineDone.SetResult(new Gitberth.Network.PortChangeResult(Gitberth.Network.PortChangeOutcome.RolledBack, "it exited at once (code 1).")
        {
            LastOutput = "redis: bad config line 3",
        });
        await create.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.StartsWith("gb-redis-2 wasn't created It exited at once (code 1).", Progress(cut)), Wait);
        Assert.Contains("Gitberth kept it as gb-redis-2: open it to see why, or remove it there.", Progress(cut));
        Assert.Equal("It wasn't created as asked. Gitberth kept what it made: open it to see why, or change the settings and try again.", Lead(cut));
        Assert.Equal("apps/gb-redis-2", cut.FindAll(".gb-create-again a").Single(a => a.TextContent.Trim() == "Open gb-redis-2").GetAttribute("href"));
        await PageRig.Button(cut, "Its last output").PressAsync();
        Assert.Equal("redis: bad config line 3", cut.Find("pre.gb-output").TextContent);
        Assert.Equal("true", PageRig.Button(cut, "Hide its last output").GetAttribute("aria-expanded"));
        await PageRig.Button(cut, "Hide its last output").PressAsync();
        Assert.Empty(cut.FindAll("pre.gb-output"));

        // Edit the settings: back to Configure, then to the review without the card.
        await PageRig.Button(cut, "Edit the settings").PressAsync();
        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Empty(cut.FindAll(".gb-sec[aria-live=polite]"));

        // The engine refuses it: nothing is left, and Try again plans it again under the same name and tries.
        (app.Steps.Engine, app.Steps.Inner.LeftBehind, app.Steps.Inner.EngineBlocks) = (null, false, "port 6379 is taken on the host");
        await PageRig.Button(cut, "Create and start").PressAsync();
        cut.WaitForAssertion(() => Assert.StartsWith("gb-redis-2 wasn't created Port 6379 is taken on the host", Progress(cut)), Wait);
        Assert.Contains("Nothing was left behind: no gb-redis-2 container and no app record, and its host ports are free again.", Progress(cut));
        Assert.Equal("It wasn't created, and nothing was left behind. Try again as it is, or change its settings first.", Lead(cut));
        await PageRig.Button(cut, "Try again").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(3, app.Steps.Inner.Requests.Count(r => r.Name == "gb-redis-2")), Wait);
        Assert.StartsWith("gb-redis-2 wasn't created Port 6379 is taken on the host", Progress(cut));

        // Meanwhile the name went: Try again doesn't create under a name the owner didn't see; the review shows the new one.
        app.Steps.Inner.Taken.Add("redis-2");
        await PageRig.Button(cut, "Try again").PressAsync();
        Assert.Empty(cut.FindAll(".gb-sec[aria-live=polite]"));
        Assert.Contains("Container gb-redis-3 redis is taken on gitberth: it's called redis-3", NewAppRig.Text(cut));

        // Created at last: the new app's page opens.
        app.Steps.Inner.EngineBlocks = null;
        await PageRig.Button(cut, "Create and start").PressAsync();
        cut.WaitForAssertion(() => Assert.EndsWith("/apps/gb-redis-3", app.Page.Nav.Uri), Wait);
    }

    [Fact]
    public async Task An_image_that_cant_be_read_and_settings_that_cant_be_checked_are_each_said()
    {
        // The image can't be read at all: nothing to configure, and it's said.
        await using (var app = new NewAppRig())
        {
            app.Engine.InspectFails = _ => new DockerApiException(500, "Docker's image store is locked.");
            var cut = app.Open("apps/new?use=redis:7-alpine");
            cut.WaitForAssertion(() => Assert.Contains("Gitberth couldn't read it: Docker's image store is locked.", app.Page.Snacks), Wait);
            Assert.Empty(cut.FindAll("#cfg-name"));
            Assert.Equal("Source", PageRig.Text(cut.Find(".gb-stp--on .gb-stp-t")));
        }

        // The draft reads it, then the page's own look fails: it goes on as an image that's pulled when it's created.
        await using (var app = new NewAppRig())
        {
            var looks = 0;
            app.Engine.InspectFails = _ => Interlocked.Increment(ref looks) > 1 ? new DockerApiException(500, "Docker's image store is locked.") : null;
            var cut = await ConfigureAsync(app, "apps/new?use=redis:7-alpine");
            Assert.Contains("Pulled when it's created", Section(cut, "cfg-basics"));
        }

        // Docker's disk can't be read: the settings can't be checked, and Review stays on Configure.
        await using (var app = new NewAppRig())
        {
            Nginx(app);
            app.DiskFails = new IOException("The disk didn't answer.");
            var cut = app.Open("apps/new?use=nginx:1.27");
            cut.WaitForAssertion(() => Assert.Contains("Couldn't check the settings: The disk didn't answer.", app.Page.Snacks), Wait);
            await PageRig.Button(cut, "Review and create").PressAsync();
            Assert.NotEmpty(cut.FindAll("#cfg-name"));
            Assert.Equal(2, app.Page.Snacks.Count(s => s == "Couldn't check the settings: The disk didn't answer."));
        }
    }

    [Fact]
    public async Task Configures_ports_and_network_modes_follow_every_choice_into_what_will_run()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        var cut = await ConfigureAsync(app);
        Assert.Contains("nginx:1.27 from Docker Hub Already on this host", Section(cut, "cfg-basics"));
        Assert.Equal("Source · Registry", PageRig.Text(cut.Find(".gb-stp--done .gb-stp-t")));

        // A name typed twice quickly: the first plan is let go of, the second names it.
        var first = cut.Find("#cfg-name").TypeAsync("w");
        await cut.Find("#cfg-name").TypeAsync("web");
        await first;
        cut.WaitForAssertion(() => Assert.Equal("web", PageRig.Text(cut.Find("#cfg-basics .gb-input--ro"))), Wait);
        Assert.StartsWith("web", PageRig.Text(cut.Find(".gb-preview .gb-h3")));

        // A port without its container port, then two: Review says what to fix, and nothing moves on.
        await PageRig.Button(cut, "Add port").PressAsync();
        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Equal("Each port needs a container port between 1 and 65535.", app.Page.Snacks[^1]);
        await PageRig.Button(cut, "Add port").PressAsync();
        await PageRig.Button(cut, "Review and create").PressAsync();
        Assert.Equal("Some ports need changing: see Ports.", app.Page.Snacks[^1]);
        Assert.NotEmpty(cut.FindAll("#cfg-name"));
        await cut.Find("[aria-label='Container port, row 2']").ChangeToAsync("8080");
        await cut.Find("[aria-label='Container port, row 3']").ChangeToAsync("8081");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#cfg-ports .gb-input--error")), Wait);

        // Another network of the host's, ticked.
        var other = cut.FindAll("#cfg-networks [role=checkbox]").Single(b => PageRig.Text(b).StartsWith("gitberth_default", StringComparison.Ordinal));
        await other.PressAsync();
        Assert.Equal("true", cut.FindAll("#cfg-networks [role=checkbox]").Single(b => PageRig.Text(b).StartsWith("gitberth_default", StringComparison.Ordinal)).GetAttribute("aria-checked"));

        // The host's network: its ports can't be published, and the networks it named are left out.
        await Seg(cut, "Network mode", "The host's").PressAsync();
        var ports = Section(cut, "cfg-ports");
        Assert.Contains("On the host's network it has no ports of its own It listens on the host's own ports, at ", ports);
        Assert.Contains("so these can't be published. Take them out to create it.", ports);
        var network = Section(cut, "cfg-networks");
        Assert.Contains("It shares the host's own network: no Docker network, no ports of its own, no name for other containers.", network);
        Assert.Contains("not by name. It can't have an own LAN address. The networks it named (gitberth_default) are left out unless you choose its networks again.", network);
        Assert.Contains("Network The host's own", Preview(cut));
        Assert.Contains(", on any port it opens", Preview(cut));

        await PageRig.Button(cut, "Take the ports out").PressAsync();
        Assert.Contains("Whatever port its program opens answers at ", Section(cut, "cfg-ports"));
        Assert.Empty(cut.FindAll("#cfg-ports [aria-label^='Container port']"));

        await Seg(cut, "Network mode", "None").PressAsync();
        Assert.Contains("Nothing reaches it over a network.", Section(cut, "cfg-ports"));
        Assert.Contains("No network at all: nothing reaches it, and it reaches nothing.", Section(cut, "cfg-networks"));
        Assert.Contains("It joins no network and has no address. The networks it named (gitberth_default)", Section(cut, "cfg-networks"));
        Assert.Contains("Addresses none: it has no network", Preview(cut));

        // Back on its networks, with no ports: it serves nothing, and its own LAN address is offered.
        await Seg(cut, "Network mode", "Its networks").PressAsync();
        Assert.Contains("No ports. That's normal for a worker", Section(cut, "cfg-ports"));
        Assert.Contains("Addresses none: it serves nothing", Preview(cut));
        await cut.Find("#cfg-lan").ChangeToAsync("10.1.1.240");
        Assert.Equal("10.1.1.240", cut.Find("#cfg-lan").GetAttribute("value"));
        cut.WaitForAssertion(() => Assert.Contains("10.1.1.240", Preview(cut)), Wait);
    }

    [Fact]
    public async Task Configures_storage_variables_command_restart_health_limits_labels_and_logging_are_all_editable()
    {
        await using var app = new NewAppRig();
        Nginx(app);
        var cut = await ConfigureAsync(app);
        Assert.Contains("Declared by the image: /var/cache/nginx", Section(cut, "cfg-storage"));

        // Storage: a volume and a host folder added, the folder made a tmpfs then taken out, the volume pointed elsewhere.
        await Tap(cut, () => PageRig.Button(cut, "Add volume"));
        await Tap(cut, () => PageRig.Button(cut, "Host folder"));
        IReadOnlyList<IElement> Mounts() => cut.FindAll("#cfg-storage .gb-cfg-row--mount");
        Assert.Equal(3, Mounts().Count);
        Assert.Equal("gb-nginx-data", Mounts()[1].QuerySelector("[aria-label='Volume or host folder']")!.GetAttribute("value"));
        await Set(cut, () => Mounts()[2].QuerySelector("[aria-label='Kind']")!, "Tmpfs");
        Assert.True(Mounts()[2].QuerySelector("[aria-label='Volume or host folder']")!.HasAttribute("disabled"));
        await Set(cut, () => Mounts()[2].QuerySelector("[aria-label='Path inside']")!, "/run");
        cut.WaitForAssertion(() => Assert.Contains("tmpfs → /run", Preview(cut)), Wait);
        await Tap(cut, () => Mounts()[2].QuerySelector("button[aria-label='Remove']")!);
        Assert.Equal(2, Mounts().Count);
        await Set(cut, () => Mounts()[1].QuerySelector("[aria-label='Volume or host folder']")!, "gb-nginx-cache2");
        await Set(cut, () => Mounts()[1].QuerySelector("[aria-label='Path inside']")!, "/cache");
        await Set(cut, () => Mounts()[1].QuerySelector("input[type=checkbox]")!, true);
        cut.WaitForAssertion(() => Assert.Contains("gb-nginx-cache2 → /cache", Preview(cut)), Wait);
        Assert.Contains("-v gb-nginx-cache2:/cache:ro", Preview(cut));

        // Variables: two added, one named and made secret, the other taken out; the image's own shown on demand.
        await Tap(cut, () => PageRig.Button(cut, "Add variable"));
        await Tap(cut, () => PageRig.Button(cut, "Add variable"));
        IReadOnlyList<IElement> Vars() => cut.FindAll("#cfg-env .gb-cfg-row--env");
        await Set(cut, () => Vars()[0].QuerySelector("[aria-label='Name']")!, "MODE");
        await Set(cut, () => Vars()[0].QuerySelector("[aria-label='Value of MODE']")!, "fast");
        await Set(cut, () => Vars()[0].QuerySelector("input[type=checkbox]")!, true);
        Assert.Equal("password", Vars()[0].QuerySelector("[aria-label='Value of MODE']")!.GetAttribute("type"));
        await Tap(cut, () => Vars()[1].QuerySelector("[aria-label='Remove ']")!);
        Assert.Single(Vars());
        Assert.Contains("Its own variables. Secret ones are masked wherever they're shown.", Section(cut, "cfg-env"));
        await Tap(cut, () => PageRig.Button(cut, "From the image (2)"));
        Assert.Equal(3, Vars().Count);
        Assert.Contains("The image sets these. Change one and it becomes the container's own.", Section(cut, "cfg-env"));
        Assert.Equal("NGINX_VERSION", Vars()[2].QuerySelector("[aria-label='Name']")!.GetAttribute("value"));

        // Command, entrypoint, working directory and user: empty takes the image's own.
        await Set(cut, () => cut.Find("#cfg-cmd"), "nginx -g 'daemon off;'");
        await Set(cut, () => cut.Find("#cfg-entry"), "/docker-entrypoint.sh");
        await Set(cut, () => cut.Find("#cfg-wd"), "/srv");
        await Set(cut, () => cut.Find("#cfg-user"), "101");
        await Tap(cut, () => Seg(cut, "Restart policy", "Always"));
        var run = Preview(cut);
        Assert.Contains("--entrypoint /docker-entrypoint.sh", run);
        Assert.Contains("--workdir /srv", run);
        Assert.Contains("--user 101", run);
        Assert.Contains("--restart always", run);
        Assert.Contains("nginx:1.27 nginx -g 'daemon off;'", run);

        // Its health check: a command, every 15 s; then none.
        Assert.Contains("The image has none: it counts as up once it runs.", Section(cut, "cfg-health"));
        await Tap(cut, () => Seg(cut, "Health check", "Command"));
        Assert.Contains("A command it runs every so often: Gitberth waits for healthy after a change.", Section(cut, "cfg-health"));
        await Set(cut, () => cut.Find("#cfg-hc"), "curl -fs http://localhost/");
        await Set(cut, () => cut.Find("#cfg-hi"), "15");
        Assert.Contains("--health-cmd 'curl -fs http://localhost/'", Preview(cut));
        Assert.Contains("--health-interval 15s", Preview(cut));
        await Tap(cut, () => Seg(cut, "Health check", "None"));
        Assert.Contains("No check: it counts as up once it runs.", Section(cut, "cfg-health"));
        Assert.Contains("--no-healthcheck", Preview(cut));

        // Limits: a high CPU priority.
        await Set(cut, () => cut.Find("select[aria-label='CPU priority']"), "high");
        Assert.Contains("--cpu-shares 2048", Preview(cut));

        // A label added, named, then taken out; the log driver chosen.
        await Tap(cut, () => PageRig.Button(cut.Find("#cfg-labels"), "Add label"));
        await cut.InvokeAsync(() => cut.Find("#cfg-labels [aria-label='Label']").Input("tier"));
        await cut.InvokeAsync(() => cut.Find("#cfg-labels [aria-label='Value of tier']").Input("web"));
        Assert.Contains("--label tier=web", Preview(cut));
        await Tap(cut, () => cut.Find("#cfg-labels [aria-label='Remove tier']"));
        Assert.Contains("No labels", PageRig.Text(cut.Find("#cfg-labels")));
        await Set(cut, () => cut.Find("select[aria-label='Log driver']"), "local");
        Assert.Contains("--log-driver local", Preview(cut));
    }
}
