using System.Reflection;
using System.Text;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.NewApp;
using Gitberth.Railpack;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace Gitberth.Tests;

/// <summary>
/// New app › Upload a folder as someone uses it: the page's script reports the upload (starting, its progress, refused, done),
/// Gitberth looks at what came (one app or several, with Compose or as one container, Gitberth's card or Railpack's), its
/// settings are filled in, and Deploy makes it; with what it says when the upload goes missing, can't be told, or can't be made.
/// </summary>
public class UploadSourceComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private sealed class Rig : IAsyncDisposable
    {
        public Rig() => Page.Services.AddSingleton<IRailpackPlanner>(Railpack);

        public PageRig Page { get; } = new();
        public RailpackStandIn Railpack { get; } = new();
        public List<NewAppStep> Stages { get; } = [];
        public UploadStore Store => Page.Services.GetRequiredService<UploadStore>();

        public IRenderedComponent<UploadSource> Show() => Page.Show<UploadSource>(p => p.Add(x => x.OnStage, (NewAppStep s) => Stages.Add(s)));

        /// <summary>A folder sent file by file, as the browser sends one, and staged.</summary>
        public async Task<StagedUpload> StageAsync(string folder, params (string Path, string Text)[] files)
        {
            await using var upload = Store.BeginFolder();
            foreach (var (path, text) in files) await upload.AddAsync($"{folder}/{path}", new MemoryStream(Encoding.UTF8.GetBytes(text)), CancellationToken.None);
            return await upload.FinishAsync(CancellationToken.None);
        }

        /// <summary>The page's script: the upload's end, as POST /uploads answered it.</summary>
        public static Task UploadedAsync(IRenderedComponent<UploadSource> cut, StagedUpload staged) =>
            cut.Instance.Uploaded(true, false, 201, $$"""{"id":"{{staged.Id}}"}""");

        public ValueTask DisposeAsync() => Page.DisposeAsync();
    }

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    private static void Says<T>(IRenderedComponent<T> cut, string expected) where T : IComponent
    {
        var text = Text(cut);
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Expected \"{expected}\" in: {text}");
    }

    private static void Looked<T>(IRenderedComponent<T> cut) where T : IComponent => cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#upl-name")), Wait);

    private static IElement Switch<T>(IRenderedComponent<T> cut, string title) where T : IComponent => cut.Find($"button[role=switch][aria-label='{title}']");

    private const string NodeApp = """{ "name": "shop", "scripts": { "start": "node server.js" }, "dependencies": { "express": "^5.0.0" } }""";

    [Fact]
    public async Task An_upload_reported_by_the_page_script_is_looked_at_and_its_settings_and_problems_follow_the_owner()
    {
        await using var rig = new Rig();
        // The page's script is gone (a closed tab): binding the drop zone, a picker and Cancel each go on quietly.
        rig.Page.JSInterop.SetupVoid("gitberthUploads.bind", _ => true).SetException(new JSDisconnectedException("The page went."));
        var cut = rig.Show();
        cut.WaitForAssertion(() => Assert.Contains(rig.Page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.bind"), Wait);

        // The pickers and Cancel ask the page's script.
        await PageRig.Button(cut, "Choose a folder").PressAsync();
        await PageRig.Button(cut, "Choose a file").PressAsync();
        Assert.Equal(["gb-upload-folder", "gb-upload-file"], rig.Page.JSInterop.Invocations.Where(i => i.Identifier == "gitberthUploads.pick").Select(i => (string)i.Arguments[0]!));
        await cut.Instance.Starting("shop", 2_097_152);
        await cut.Instance.Uploading(524_288, 2_097_152);
        Assert.Matches(@"Uploading shop… 512(\.0)? KiB of 2(\.0)? MiB", Text(cut));
        Assert.Equal("width:25%", cut.Find(".gb-dropzone .gb-progress i").GetAttribute("style"));
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Contains(rig.Page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.cancel");

        // Refused by Gitberth, then an answer that names no upload: each said.
        await cut.Instance.Refused("The upload is larger than 2.0 GB, the most Gitberth takes, so it isn't kept.");
        Says(cut, "Gitberth didn't take it The upload is larger than 2.0 GB, the most Gitberth takes, so it isn't kept.");
        await cut.Instance.Uploaded(true, false, 201, "not json");
        Says(cut, "Gitberth didn't take it Gitberth didn't keep the upload. Upload it again.");
        Assert.Empty(cut.FindAll("#upl-name"));

        // A Node app: looked at, its settings filled in.
        var staged = await rig.StageAsync("shop", ("package.json", NodeApp), ("package-lock.json", "{}"), ("server.js", "require('express')().listen(3000);"));
        await Rig.UploadedAsync(cut, staged);
        Looked(cut);
        Says(cut, "How it will run:");
        Assert.Equal("shop", cut.Find("#upl-name").GetAttribute("value"));
        Assert.Equal([NewAppStep.Configure], rig.Stages);
        await cut.Find("#upl-name").TypeAsync("Shop Front");
        Says(cut, "Network name shop-front · container gb-shop-front");
        await cut.Find("#upl-health").ChangeToAsync("/healthz");
        await NewAppWizardComponentTests.Seg(cut, "Restart policy", "Always").PressAsync();

        // A second port on the web port's number: Deploy says to change it, and the marks follow the fix.
        await PageRig.Button(cut, "Add port").PressAsync();
        await cut.Find("[aria-label='Container port, row 2']").ChangeToAsync(cut.Find("[aria-label='Container port, row 1']").GetAttribute("value")!);
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet Some ports need changing: see the Ports table.");
        await cut.Find("[aria-label='Container port, row 2']").ChangeToAsync("9090");
        Assert.Empty(cut.FindAll(".gb-ptbl .gb-input--error"));
        await cut.FindAll("[aria-label^='Remove']").Last().PressAsync();

        // The database refuses the new app: said.
        await PageSteps.LoseAsync(rig.Page, "Apps");
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet");
        Assert.Contains("no such table", Text(cut), StringComparison.OrdinalIgnoreCase);
        await PageSteps.FindAsync(rig.Page, "Apps");

        // The upload was let go of meanwhile: Deploy says to send it again.
        rig.Store.Discard(staged.Id);
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet The upload waited too long and was let go of. Upload it again.");

        // Upload another: the drop zone is back, and the page's script now gone for the picker and Cancel too.
        rig.Page.JSInterop.SetupVoid("gitberthUploads.pick", _ => true).SetException(new JSDisconnectedException("The page went."));
        rig.Page.JSInterop.SetupVoid("gitberthUploads.cancel", _ => true).SetException(new JSDisconnectedException("The page went."));
        await PageRig.Button(cut, "Upload another").PressAsync();
        Assert.NotEmpty(cut.FindAll("#gb-upload-zone"));
        Assert.Equal([NewAppStep.Configure, NewAppStep.Source], rig.Stages);
        await PageRig.Button(cut, "Choose a folder").PressAsync();
        await cut.Instance.Starting("shop", 1000);
        await PageRig.Button(cut, "Cancel").PressAsync();
        await cut.Instance.Uploaded(false, true, 0, "");
        Assert.Empty(cut.FindAll(".gb-dropzone--busy"));
    }

    private const string TwoServices = """
        services:
          web:
            build: .
            ports:
              - "8080:80"
            environment:
              API_KEY: ${API_KEY:?}
              TITLE: ${TITLE:-Shop}
              DEBUG: ${DEBUG}
          db:
            image: postgres:18
        """;

    [Fact]
    public async Task An_upload_with_several_apps_or_compose_files_offers_each_and_one_that_goes_missing_is_said()
    {
        await using var rig = new Rig();
        // The host's own ports can't be read, nor Docker asked while it's looked at: names and host ports are left to the
        // deploy. (AppService as Program.cs makes it, with the host's ports; its LAN address as saved in Settings.)
        rig.Page.Services.AddSingleton(new Gitberth.Network.HostScanner(TestEngines.Home(cli: new Gitberth.Docker.DockerCli(rig.Page.Rig.Options) { Runner = (_, _, _) => throw new InvalidOperationException("No helper can run.") }),
            rig.Page.Rig.Options, NullLogger<Gitberth.Network.HostScanner>.Instance) { InContainer = true });
        rig.Page.Services.AddSingleton<AppService>();
        await rig.Page.Rig.Settings.SetAsync(SettingKeys.PublicHost, "10.1.1.80");
        rig.Page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker didn't answer.");
        var cut = rig.Show();

        // Two apps: the likeliest picked, the other a click away.
        var two = await rig.StageAsync("shop",
            ("web/package.json", """{ "scripts": { "build": "next build", "start": "next start" }, "dependencies": { "next": "16.0.0", "react": "19.0.0" } }"""),
            ("web/package-lock.json", "{}"),
            ("admin/package.json", """{ "scripts": { "build": "tsc -b && vite build" }, "dependencies": { "react-router-dom": "^7.0.0" }, "devDependencies": { "vite": "^7.0.0" } }"""),
            ("admin/index.html", "<div id=root></div>"));
        await Rig.UploadedAsync(cut, two);
        Looked(cut);
        rig.Page.Rig.Engine.BeforeRequest = null;
        Says(cut, "This upload has 2 apps Gitberth can run, or all its files can be served as they are. The most likely one is picked.");
        Assert.Equal("Folder of files everything in it, served as files", PageRig.Text(cut.FindAll("[role=radiogroup] .gb-choice").Last()));
        Assert.Null(cut.Find("[aria-label='Host port, row 1'], .gb-ptbl input[type=number][aria-label*='Host port']")?.GetAttribute("value"));
        var picked = cut.Find("#upl-name").GetAttribute("value");
        await cut.FindAll("[role=radiogroup] .gb-choice")[1].PressAsync();
        Looked(cut);
        cut.WaitForAssertion(() => Assert.NotEqual(picked, cut.Find("#upl-name").GetAttribute("value")), Wait);
        Says(cut, ", its folder ");
        // Gone from Gitberth meanwhile: looking again says why.
        rig.Store.Discard(two.Id);
        await cut.FindAll("[role=radiogroup] .gb-choice")[0].PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Gitberth didn't take it"), Wait);
        Assert.Empty(cut.FindAll("#upl-name"));

        // Compose files: deployed with the first, its variables its own; others picked; as one container.
        var compose = await rig.StageAsync("shop", ("compose.yaml", TwoServices), ("compose.yml", "services: [\n"),
            ("docker-compose.yml", "services:\n  web:\n    build: .\n    deploy:\n      replicas: 2\n"),
            ("Dockerfile", "FROM nginx:1.27\nCOPY . /usr/share/nginx/html\nEXPOSE 80\n"), ("index.html", "<h1>shop</h1>"));
        await PageRig.Button(cut, "Upload another").PressAsync();
        await Rig.UploadedAsync(cut, compose);
        Looked(cut);
        Says(cut, "It has a compose.yaml with 2 services");
        Says(cut, "compose.yaml needs it");
        Says(cut, "compose.yaml uses Shop when it's empty");
        Says(cut, "Used by compose.yaml");
        Assert.Equal(["compose.yaml", "compose.yml", "docker-compose.yml"], cut.FindAll("#upl-compose-file option").Select(o => o.TextContent));
        await NewAppWizardComponentTests.Seg(cut, "Web service", "db").PressAsync();
        Says(cut, "container gb-shop_db");
        await NewAppWizardComponentTests.Seg(cut, "Web service", "web").PressAsync();
        await cut.Find("#upl-compose-file").ChangeToAsync("docker-compose.yml");
        Says(cut, "Worth knowing The service web asks for 2 containers (deploy.replicas or scale).");
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet");
        await cut.Find("#upl-compose-file").ChangeToAsync("compose.yaml");
        await cut.FindAll("[aria-label='How to deploy it'] [role=radio]")[1].PressAsync();
        Says(cut, "Gitberth builds with its own Dockerfile.");
        Says(cut, "Creates gb-shop, then builds and starts it.");
        await cut.FindAll("[aria-label='How to deploy it'] [role=radio]")[0].PressAsync();
        Says(cut, "Creates the Compose project gb-shop, then builds and starts its services.");

        // A file that can't be read: no ports to offer, but its card stays, the file picker in it, and says why; so does Deploy.
        await cut.Find("#upl-compose-file").ChangeToAsync("compose.yml");
        Assert.Empty(cut.FindAll("[aria-label^='Container port']"));
        Assert.Equal("It has a compose.yml", cut.Find("#gb-upl-compose-title").TextContent);
        Assert.Equal("compose.yml", cut.Find("#upl-compose-file").GetAttribute("value"));
        Says(cut, "Worth knowing The YAML can't be read at line ");
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet");
        Assert.Contains("The YAML can't be read at line ", PageRig.Text(cut.FindAll(".gb-banner, [class*=gb-banner]").Last()));
        // As one container from there, and back: another file is still a pick away.
        await cut.FindAll("[aria-label='How to deploy it'] [role=radio]")[1].PressAsync();
        Says(cut, "Gitberth builds with its own Dockerfile.");
        await cut.FindAll("[aria-label='How to deploy it'] [role=radio]")[0].PressAsync();
        await cut.Find("#upl-compose-file").ChangeToAsync("compose.yaml");
        Says(cut, "It has a compose.yaml with 2 services");
        Assert.NotEmpty(cut.FindAll("[aria-label^='Container port']"));
    }

    [Fact]
    public async Task Railpack_and_what_gitberth_cant_tell_follow_the_owner_for_an_upload()
    {
        await using var rig = new Rig();
        var cut = rig.Show();

        // Nothing either can build: said, with the starter Dockerfile to write; without one there's nothing to deploy.
        await Rig.UploadedAsync(cut, await rig.StageAsync("notes", ("README.md", "Nothing to build here."), ("render.yaml", "services: []\n")));
        Looked(cut);
        Says(cut, "Gitberth can't tell what this is Gitberth can't tell what this is, so it can't build it.");
        Says(cut, "Railpack couldn't work out how to build it either");
        Assert.Equal("true", Switch(cut, "Customize the Dockerfile").GetAttribute("aria-checked"));
        await cut.Find("textarea[aria-label='Dockerfile']").ChangeToAsync("FROM alpine:3.22\nCMD [\"true\"]\n");
        await Switch(cut, "Customize the Dockerfile").PressAsync();
        Assert.Empty(cut.FindAll("#upload-settings"));
        await Switch(cut, "Customize the Dockerfile").PressAsync();
        Assert.Contains("FROM alpine:3.22", cut.Find("textarea[aria-label='Dockerfile']").GetAttribute("value"));

        // A Dockerfile of its own: built with it.
        await Rig.UploadedAsync(cut, await rig.StageAsync("site", ("Dockerfile", "FROM nginx:1.27\nEXPOSE 80\n"), ("index.html", "<h1>site</h1>")));
        Looked(cut);
        Says(cut, "Gitberth builds with its own Dockerfile.");

        // A .NET web app: the variables its settings name are offered, secrets marked.
        await Rig.UploadedAsync(cut, await rig.StageAsync("shop",
            ("Shop.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""),
            ("appsettings.json", """{ "ConnectionStrings": { "Default": "" }, "Stripe": { "ApiKey": "" } }""")));
        Looked(cut);
        Says(cut, "connection string in appsettings.json; leave empty to keep its value empty in appsettings.json");
        Assert.Contains(cut.FindAll("input"), i => i.GetAttribute("value") == "ConnectionStrings__Default");

        // A Node app: Railpack on plans it (asked once), off and on use that plan, and a Dockerfile of its own turns it off.
        rig.Railpack.Answer = _ => RailpackStandIn.Planned();
        await Rig.UploadedAsync(cut, await rig.StageAsync("shop", ("package.json", NodeApp), ("package-lock.json", "{}"), ("server.js", "x")));
        Looked(cut);
        await Switch(cut, RailpackText.SwitchTitle).PressAsync();
        cut.WaitForAssertion(() => Says(cut, "railpack prepare"), Wait);
        Says(cut, RailpackText.PlanTitle);
        var asked = rig.Railpack.Requests.Count;
        await Switch(cut, RailpackText.SwitchTitle).PressAsync();
        Assert.DoesNotContain("railpack prepare", Text(cut));
        await Switch(cut, RailpackText.SwitchTitle).PressAsync();
        Says(cut, "railpack prepare");
        Assert.Equal(asked, rig.Railpack.Requests.Count);
        await Switch(cut, "Customize the Dockerfile").PressAsync();
        Assert.Equal("false", Switch(cut, RailpackText.SwitchTitle).GetAttribute("aria-checked"));
        await Switch(cut, "Customize the Dockerfile").PressAsync();

        // Railpack can't plan it: said, and Deploy refused with its words.
        rig.Railpack.Answer = _ => RailpackStandIn.Refused("Railpack's node provider failed: no lockfile it can read.");
        await Rig.UploadedAsync(cut, await rig.StageAsync("shop", ("package.json", NodeApp), ("server.js", "x")));
        Looked(cut);
        await Switch(cut, RailpackText.SwitchTitle).PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Railpack couldn't plan the build Railpack's node provider failed: no lockfile it can read."), Wait);
        await PageRig.Button(cut, "Deploy").PressAsync();
        Says(cut, "Not created yet Railpack's node provider failed: no lockfile it can read.");
    }

    [Fact]
    public async Task A_folder_with_nothing_to_build_is_served_as_files_and_one_with_an_app_in_it_can_be_too()
    {
        await using var rig = new Rig();
        var cut = rig.Show();

        // Loose files: nothing to customize or choose, and Railpack isn't asked.
        await Rig.UploadedAsync(cut, await rig.StageAsync("stuff", ("report.pdf", "%PDF"), ("photos/beach.jpg", "jpg")));
        Looked(cut);
        Says(cut, "How it will run: Folder of files");
        Says(cut, "No index.html and nothing to build, so its files are served as they are, by nginx");
        Assert.Empty(cut.FindAll("[role=radiogroup] .gb-choice"));
        Assert.Empty(cut.FindAll($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']"));
        Assert.Equal("false", Switch(cut, "Customize the Dockerfile").GetAttribute("aria-checked"));
        Assert.Empty(rig.Railpack.Requests);

        // With an app in one of its folders, that's picked, and the whole folder is a click away.
        await PageRig.Button(cut, "Upload another").PressAsync();
        await Rig.UploadedAsync(cut, await rig.StageAsync("stuff", ("report.pdf", "%PDF"), ("shop/package.json", NodeApp), ("shop/server.js", "x")));
        Looked(cut);
        Says(cut, "This upload has 1 app Gitberth can run, or all its files can be served as they are. The most likely one is picked.");
        Assert.Equal("stuff-shop", cut.Find("#upl-name").GetAttribute("value"));
        await cut.FindAll("[role=radiogroup] .gb-choice")[1].PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("stuff", cut.Find("#upl-name").GetAttribute("value")), Wait);
        Says(cut, "How it will run: Folder of files");
        await PageRig.Button(cut, "Deploy").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("/apps/", rig.Page.Nav.Uri), Wait);
        var app = (await rig.Page.Rig.RowAsync(a => a.FromUpload))!;
        Assert.Equal((Gitberth.Data.DockerfileMode.Auto, "Static", "Folder of files", 80, null), (app.DockerfileMode, app.DetectedKind, app.DetectedSummary, app.DetectedPort, app.Subdirectory));
    }

    [Fact]
    public async Task A_deploy_click_sent_before_deploy_was_hidden_creates_nothing_gitberth_cant_build()
    {
        await using var rig = new Rig();
        var cut = rig.Show();
        var notes = await rig.StageAsync("notes", ("README.md", "Nothing to build here."), ("render.yaml", "services: []\n"));
        await Rig.UploadedAsync(cut, notes);
        Looked(cut);

        // Customize off: nothing can build it, so Settings and its Deploy go.
        await Switch(cut, "Customize the Dockerfile").PressAsync();
        Assert.Empty(cut.FindAll("#upload-settings"));

        // A Deploy click the browser sent before that redraw reached it (a slow link) still arrives: refused, nothing made.
        var deploy = typeof(UploadSource).GetMethod("CreateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)deploy.Invoke(cut.Instance, null)!);
        Assert.Null(await rig.Page.Rig.RowAsync(a => a.FromUpload));
        Assert.NotNull(rig.Store.Find(notes.Id));
        Assert.EndsWith("/", rig.Page.Nav.Uri);
        Says(cut, "Gitberth can't tell what this is");

        // With a Dockerfile of its own, the same Deploy makes it.
        await Switch(cut, "Customize the Dockerfile").PressAsync();
        await PageRig.Button(cut, "Deploy").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("/apps/", rig.Page.Nav.Uri), Wait);
        Assert.Equal(Gitberth.Data.DockerfileMode.Custom, (await rig.Page.Rig.RowAsync(a => a.FromUpload))?.DockerfileMode);
    }
}
