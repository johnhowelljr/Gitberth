using System.Net;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.NewApp;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Railpack;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Git server as GitClient reaches it, in place of the git CLI: its branches (ls-remote), each branch's files as a clone
/// checks them out, and its tip's commit; or what it says when it refuses.
/// </summary>
internal sealed class GitServerStandIn
{
    public const string Sha = "4f1c2a9e7b3d5c6a8e0f1b2c3d4e5f6a7b8c9d0e";

    /// <summary>Each branch's files, by path.</summary>
    public Dictionary<string, Dictionary<string, string>> Branches { get; } = new(StringComparer.Ordinal);

    public string DefaultBranch { get; set; } = "main";

    /// <summary>What git says when ls-remote fails; null when it answers.</summary>
    public string? LsRemoteFails { get; set; }

    /// <summary>What git says when a clone fails; null when it works.</summary>
    public string? CloneFails { get; set; }

    public List<string> Commands { get; } = [];

    public void Branch(string name, params (string Path, string Text)[] files) => Branches[name] = files.ToDictionary(f => f.Path, f => f.Text, StringComparer.Ordinal);

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
    {
        lock (Commands) Commands.Add(string.Join(' ', args));
        return Task.FromResult(args[0] switch
        {
            "ls-remote" => LsRemoteFails is { } why ? new ProcessResult(128, "", why) : new ProcessResult(0, LsRemote(), ""),
            "clone" => Clone(args[6], args[^1]),
            "log" => new ProcessResult(0, $"{Sha}\u001fAda\u001f2026-12-01T10:00:00+00:00\u001fAdd the shop\u001fAdd the shop\n", ""),
            _ => new ProcessResult(0, "", ""),
        });
    }

    private string LsRemote() => Branches.Count == 0 ? ""
        : $"ref: refs/heads/{DefaultBranch}\tHEAD\n{Sha}\tHEAD\n" + string.Concat(Branches.Keys.Select(b => $"{Sha}\trefs/heads/{b}\n"));

    private ProcessResult Clone(string branch, string dir)
    {
        if (CloneFails is { } why) return new ProcessResult(128, "", why);
        foreach (var (path, text) in Branches[branch])
        {
            var file = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return new ProcessResult(0, "", "");
    }
}

/// <summary>Railpack's planner as a test answers it: every request kept, and a plan or a refusal per request.</summary>
internal sealed class RailpackStandIn : IRailpackPlanner
{
    public List<RailpackPlanRequest> Requests { get; } = [];

    /// <summary>The answer; Railpack can't plan it, by default.</summary>
    public Func<RailpackPlanRequest, RailpackPlanResult> Answer { get; set; } = _ => Refused("Railpack couldn't find anything it knows how to build.");

    public Task<RailpackPlanResult> PlanAsync(RailpackPlanRequest request, Action<string>? onLine, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(Answer(request));
    }

    public Task<string?> VersionAsync(CancellationToken ct) => Task.FromResult<string?>(RailpackRelease.Version);

    /// <summary>A plan Railpack wrote for a shell project, as its fixtures have it.</summary>
    public static RailpackPlanResult Planned()
    {
        var json = RailpackFixtures.Plan("plan-shell.json");
        return new RailpackPlanResult(true, null, null, RailpackInfoParser.Parse(RailpackFixtures.Info("info-shell.json"), json), RailpackPlanFile.Write(json),
            ["Railpack 0.43.0", "↳ Detected Shell"]);
    }

    public static RailpackPlanResult Refused(string why) => new(false, RailpackFailure.NothingFound, why, null, null, []);
}

/// <summary>
/// New app › Git repository as someone uses it: a repository typed or linked, checked and analyzed (one app or several,
/// with Compose or as one container, Gitberth's card or Railpack's), its settings filled in, and Create and deploy; with what
/// it says when the URL, the repository, the clone, the plan or the database won't do.
/// </summary>
public class GitSourceComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private const string WebNet10 = """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""";

    private sealed class Rig : IAsyncDisposable
    {
        public Rig()
        {
            Page.Services.AddSingleton(new GitClient(Page.Rig.Options, Page.Rig.Settings) { Runner = Git.RunAsync });
            Page.Services.AddSingleton<IRailpackPlanner>(Railpack);
        }

        public PageRig Page { get; } = new();
        public GitServerStandIn Git { get; } = new();
        public RailpackStandIn Railpack { get; } = new();
        public List<NewAppStep> Stages { get; } = [];

        public IRenderedComponent<GitSource> Show(string? url = null) =>
            Page.Show<GitSource>(p => p.Add(x => x.PrefillUrl, url).Add(x => x.OnStage, (NewAppStep s) => Stages.Add(s)));

        public ValueTask DisposeAsync() => Page.DisposeAsync();
    }

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    // The page says it, as a reader reads it; when it doesn't, the message has all it says.
    private static void Says<T>(IRenderedComponent<T> cut, string expected) where T : IComponent
    {
        var text = Text(cut);
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Expected \"{expected}\" in: {text}");
    }

    // A card of the form, by the words its heading starts with.
    private static IElement Card<T>(IRenderedComponent<T> cut, string heading) where T : IComponent =>
        cut.FindAll("section.gb-card").FirstOrDefault(s => s.QuerySelector(".gb-h3") is { } h && PageRig.Text(h).StartsWith(heading, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"No card starts \"{heading}\" in: {Text(cut)}");

    private static void Analyzed<T>(IRenderedComponent<T> cut) where T : IComponent =>
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#git-name")), Wait);

    private static string? Error<T>(IRenderedComponent<T> cut) where T : IComponent =>
        cut.FindAll(".gb-banner, [class*=gb-banner]").Select(PageRig.Text).FirstOrDefault(t => t.StartsWith("Gitberth couldn't use it", StringComparison.Ordinal));

    [Fact]
    public async Task A_repository_typed_in_is_checked_analyzed_and_created_with_its_settings()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("src/Shop.Web/Shop.Web.csproj", WebNet10),
            ("src/Shop.Web/appsettings.json", """{ "ConnectionStrings": { "Default": "Data Source=app.db" }, "Stripe": { "ApiKey": "" } }"""));
        rig.Git.Branch("dev", ("src/Shop.Web/Shop.Web.csproj", WebNet10), ("src/Shop.Web/appsettings.json", """{ "Stripe": { "ApiKey": "" } }"""));
        await rig.Page.Rig.Settings.SetSecretAsync(SettingKeys.GitHubToken, "ghp_test0000");
        rig.Page.Http.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/repos/acme/shop/actions/variables", StringComparison.Ordinal)
            ? FakeHttp.Json("""{"total_count":1,"variables":[{"name":"Stripe__ApiKey","value":"sk_live_kept_on_github"}]}""")
            : FakeHttp.Json("{}", HttpStatusCode.NotFound);
        var cut = rig.Show();

        // Typed, then Enter: checked and analyzed.
        await cut.Find("[aria-label='Repository URL']").TypeAsync("https://github.com/acme/shop");
        await cut.Find("[aria-label='Repository URL']").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Analyzed(cut);
        Assert.Equal(["dev", "main  (default)"], cut.FindAll("#git-branch option").Select(o => o.TextContent));
        Assert.StartsWith("How it will run:", PageRig.Text(Card(cut, "How it will run")));
        Assert.Contains("At 4f1c2a9 · Add the shop", PageRig.Text(Card(cut, "How it will run")));
        Says(cut, "Set in the repo's GitHub variables");
        Assert.Equal([NewAppStep.Source, NewAppStep.Configure], rig.Stages);

        // Another branch: Create analyzes it first, rather than create what wasn't shown.
        await cut.Find("#git-branch").ChangeToAsync("dev");
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Analyzed(cut);
        Assert.Contains(rig.Git.Commands, c => c.StartsWith("clone --depth 1 --single-branch --no-tags --branch dev", StringComparison.Ordinal));
        Assert.EndsWith("/", rig.Page.Nav.Uri);

        // Its settings: a health path, the restart policy, deploy on push off, and a second port on the web port's number.
        await cut.Find("#git-health").ChangeToAsync("/healthz");
        await NewAppWizardComponentTests.Seg(cut, "Restart policy", "Always").PressAsync();
        await cut.Find("button[role=switch][aria-label='Deploy on push']").PressAsync();
        Assert.Equal("false", cut.Find("button[role=switch][aria-label='Deploy on push']").GetAttribute("aria-checked"));
        await PageRig.Button(cut, "Add port").PressAsync();
        await cut.Find("[aria-label='Container port, row 2']").ChangeToAsync("8080");
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet Some ports need changing: see the Ports table.");
        Assert.NotEmpty(cut.FindAll(".gb-ptbl .gb-input--error"));
        // Fixed: the ports are checked again as they change, and their marks go.
        await cut.Find("[aria-label='Container port, row 2']").ChangeToAsync("9090");
        Assert.Empty(cut.FindAll(".gb-ptbl .gb-input--error"));
        await cut.FindAll("[aria-label^='Remove']").Last().PressAsync();

        // The database refuses it: said, nothing made.
        await PageSteps.LoseAsync(rig.Page, "Apps");
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet");
        Assert.Contains("no such table", Text(cut), StringComparison.OrdinalIgnoreCase);
        await PageSteps.FindAsync(rig.Page, "Apps");

        // Created: its page opens.
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("/apps/", rig.Page.Nav.Uri), Wait);
        var app = await rig.Page.Rig.RowAsync(a => a.Owner == "acme" && a.Repo == "shop");
        Assert.NotNull(app);
        Assert.Equal(("dev", "/healthz", "always", false), (app.Branch, app.HealthCheckPath, app.RestartPolicy, app.AutoDeploy));

        // A subfolder outside the repo, one that isn't there, and a clone that fails: each said, nothing analyzed.
        await cut.Find("#git-sub").ChangeToAsync("../elsewhere");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Assert.Equal("Gitberth couldn't use it The subfolder '../elsewhere' isn't inside the repo.", Error(cut));
        Assert.Empty(cut.FindAll("#git-name"));
        await cut.Find("#git-sub").ChangeToAsync("src/nope");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Assert.Equal("Gitberth couldn't use it The subfolder 'src/nope' doesn't exist on dev.", Error(cut));
        rig.Git.CloneFails = "fatal: the remote end hung up unexpectedly";
        await cut.Find("#git-sub").ChangeToAsync("");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Assert.StartsWith("Gitberth couldn't use it", Error(cut));
        Assert.Empty(cut.FindAll("#git-name"));
    }

    [Fact]
    public async Task On_a_server_the_limits_it_cant_run_are_said_and_cleared_and_never_made_with_the_app()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("src/Shop.Web/Shop.Web.csproj", WebNet10));
        await rig.Page.Rig.AddServerAsync();
        var cut = rig.Show("https://github.com/acme/shop");
        Analyzed(cut);

        // A restart policy, a CPU priority and a process limit set for this host, then the server picked: the restart policy
        // is the server's, and the limits it can't run are said where they were set, not hidden.
        await NewAppWizardComponentTests.Seg(cut, "Restart policy", "On failure").PressAsync();
        await cut.Find("select[aria-label='CPU priority']").ChangeToAsync("low");
        await cut.Find("[aria-label='Process limit']").TypeAsync("200");
        await cut.Find(".gb-runson-choice[data-server='pve-1']").PressAsync();
        cut.WaitForAssertion(() => Says(cut, "Rack can't run a CPU priority and a process limit yet: clear them, or keep it on this host."), Wait);

        // Created as it is: refused, and nothing is made.
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet A server can't run CPU shares or pinned CPUs and a process limit yet: take them out, or keep it on this host.");
        Assert.Null(await rig.Page.Rig.RowAsync(a => a.Repo == "shop"));

        // Cleared: made with what a server runs.
        await PageRig.Button(cut, "Clear them").PressAsync();
        Assert.DoesNotContain("can't run a CPU priority", Text(cut));
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("/apps/", rig.Page.Nav.Uri), Wait);
        var app = (await rig.Page.Rig.RowAsync(a => a.Repo == "shop"))!;
        Assert.Equal(("pve-1", "unless-stopped"), (app.EngineId, app.RestartPolicy));
        var extras = Gitberth.Apps.GitExtras.Parse(app.RuntimeExtras);
        Assert.Equal(((long?)null, (long?)null, (long?)null, (int?)null), (extras?.CpuShares, extras?.PidsLimit, extras?.ShmSize, extras?.RestartRetries));
    }

    [Fact]
    public async Task A_repository_with_several_apps_offers_each_and_a_link_to_a_folder_opens_on_its_branch_and_folder()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("README.md", "shop"));
        // A Next.js site and an admin SPA, each in its folder.
        rig.Git.Branch("dev",
            ("web/package.json", """{ "scripts": { "build": "next build", "start": "next start" }, "dependencies": { "next": "16.0.0", "react": "19.0.0" } }"""),
            ("web/package-lock.json", "{}"),
            ("api/package.json", """{ "scripts": { "build": "tsc -b && vite build" }, "dependencies": { "react-router-dom": "^7.0.0" }, "devDependencies": { "vite": "^7.0.0" } }"""),
            ("api/index.html", "<div id=root></div>"));
        // The host's own ports can't be read, nor Docker asked which names and host ports are taken: it goes on without them.
        // (AppService as Program.cs makes it, with the host's ports; its LAN address as saved in Settings.)
        rig.Page.Services.AddSingleton(new Gitberth.Network.HostScanner(TestEngines.Home(cli: new Gitberth.Docker.DockerCli(rig.Page.Rig.Options) { Runner = (_, _, _) => throw new InvalidOperationException("No helper can run.") }),
            rig.Page.Rig.Options, NullLogger<Gitberth.Network.HostScanner>.Instance) { InContainer = true });
        rig.Page.Services.AddSingleton<AppService>();
        await rig.Page.Rig.Settings.SetAsync(SettingKeys.PublicHost, "10.1.1.80");
        rig.Page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker didn't answer.");

        var cut = rig.Show("https://github.com/acme/shop/tree/dev/web");
        Analyzed(cut);
        Assert.Equal("dev", cut.Find("#git-branch").GetAttribute("value"));
        Assert.Equal("web", cut.Find("#git-sub").GetAttribute("value"));
        Assert.Equal("shop-web", cut.Find("#git-name").GetAttribute("value"));
        var apps = cut.FindAll("[role=radiogroup] .gb-choice");
        Says(cut, "This repo has 2 apps Gitberth can run. The most likely one is picked.");
        Assert.Equal("true", apps.Single(a => PageRig.Text(a).Contains("web", StringComparison.Ordinal)).GetAttribute("aria-checked"));

        // The other app: analyzed, named after its folder.
        await cut.FindAll("[role=radiogroup] .gb-choice").Single(a => a.GetAttribute("aria-checked") == "false").PressAsync();
        Analyzed(cut);
        cut.WaitForAssertion(() => Assert.Equal("shop-api", cut.Find("#git-name").GetAttribute("value")), Wait);
        Assert.Equal("api", cut.Find("#git-sub").GetAttribute("value"));
        // A name typed while Docker can't say what's taken: the plain name shows.
        await cut.Find("#git-name").TypeAsync("Shop API");
        Says(cut, "Network name shop-api · container gb-shop-api");
        rig.Page.Rig.Engine.BeforeRequest = null;
    }

    [Fact]
    public async Task A_folder_with_two_projects_asks_which_one_runs()
    {
        await using var rig = new Rig();
        // The repo's own Dockerfile at its root; two web projects under src, which the root's app doesn't offer.
        rig.Git.Branch("main", ("Dockerfile", "FROM nginx:1.27\nEXPOSE 80\n"), ("src/Api/Api.csproj", WebNet10), ("src/Admin/Admin.csproj", WebNet10));
        var cut = rig.Show("https://github.com/acme/shop");
        Analyzed(cut);
        Says(cut, "Gitberth builds with the repo's own Dockerfile.");
        Assert.Empty(cut.FindAll("#git-proj"));

        await cut.Find("#git-sub").ChangeToAsync("src");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Analyzed(cut);
        Assert.Equal(["Admin/Admin.csproj", "Api/Api.csproj"], cut.FindAll("#git-proj option").Select(o => o.TextContent));
        Assert.Equal("Admin/Admin.csproj", cut.Find("#git-proj").GetAttribute("value"));
        await cut.Find("#git-proj").ChangeToAsync("Api/Api.csproj");
        Analyzed(cut);
        Assert.Equal("Api/Api.csproj", cut.Find("#git-proj").GetAttribute("value"));
        Says(cut, "ENTRYPOINT [\"dotnet\", \"Api.dll\"]");
    }

    private const string TwoServices = """
        services:
          web:
            build: .
            ports:
              - "8080:80"
            environment:
              API_KEY: ${API_KEY:?}
          db:
            image: postgres:18
        """;

    [Fact]
    public async Task A_repository_with_compose_files_is_deployed_with_one_of_them_or_as_one_container()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("compose.yaml", TwoServices), ("compose.yml", "services: [\n"),
            ("docker-compose.yml", "services:\n  web:\n    build: .\n    deploy:\n      replicas: 2\n"),
            ("Dockerfile", "FROM nginx:1.27\nCOPY . /usr/share/nginx/html\nEXPOSE 80\n"), ("index.html", "<h1>shop</h1>"));
        var cut = rig.Show("https://github.com/acme/shop");
        Analyzed(cut);

        var compose = Card(cut, "This repo has a compose.yaml");
        Assert.StartsWith("This repo has a compose.yaml with 2 services", PageRig.Text(compose));
        Assert.Equal("true", compose.QuerySelectorAll("[role=radio]")[0].GetAttribute("aria-checked"));
        Assert.Equal(["compose.yaml", "compose.yml", "docker-compose.yml"], cut.FindAll("#git-compose-file option").Select(o => o.TextContent));
        Says(cut, "Creates the Compose project gb-shop, then builds and starts its services.");

        // db as the web service, then web again.
        await NewAppWizardComponentTests.Seg(cut, "Web service", "db").PressAsync();
        Says(cut, "container gb-shop_db");
        await NewAppWizardComponentTests.Seg(cut, "Web service", "web").PressAsync();

        // Another file that asks for two containers of a service: worth knowing, and Create says so.
        await cut.Find("#git-compose-file").ChangeToAsync("docker-compose.yml");
        Says(cut, "Worth knowing The service web asks for 2 containers (deploy.replicas or scale). Gitberth runs one container a service: set it to 1.");
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet");
        Assert.Contains("asks for 2 containers", PageRig.Text(cut.FindAll(".gb-banner, [class*=gb-banner]").Last()));

        // As one container: the repo's Dockerfile; with Compose again after.
        await cut.Find("#git-compose-file").ChangeToAsync("compose.yaml");
        await Card(cut, "This repo has a").QuerySelectorAll("[role=radio]")[1].PressAsync();
        Says(cut, "Gitberth builds with the repo's own Dockerfile.");
        Says(cut, "Creates gb-shop, then builds and deploys it.");
        await Card(cut, "This repo has a").QuerySelectorAll("[role=radio]")[0].PressAsync();
        Says(cut, "Creates the Compose project gb-shop");

        // A file that can't be read: no ports to offer, but its card stays, the file picker in it, and says why; so does Create.
        await cut.Find("#git-compose-file").ChangeToAsync("compose.yml");
        Assert.Empty(cut.FindAll("[aria-label^='Container port']"));
        Assert.Equal("This repo has a compose.yml", cut.Find("#gb-compose-title").TextContent);
        Assert.Equal("compose.yml", cut.Find("#git-compose-file").GetAttribute("value"));
        Says(cut, "Worth knowing The YAML can't be read at line ");
        Assert.Empty(cut.FindAll("[role=radiogroup][aria-label='Web service']"));
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet");
        Assert.Contains("The YAML can't be read at line ", PageRig.Text(cut.FindAll(".gb-banner, [class*=gb-banner]").Last()));
        // As one container from there, and back: the card is still there to pick another file with.
        await Card(cut, "This repo has a").QuerySelectorAll("[role=radio]")[1].PressAsync();
        Says(cut, "Gitberth builds with the repo's own Dockerfile.");
        await Card(cut, "This repo has a").QuerySelectorAll("[role=radio]")[0].PressAsync();
        await cut.Find("#git-compose-file").ChangeToAsync("compose.yaml");
        Assert.StartsWith("This repo has a compose.yaml with 2 services", PageRig.Text(Card(cut, "This repo has a")));
        Assert.NotEmpty(cut.FindAll("[aria-label^='Container port']"));

        // Analyze again starts over.
        await cut.Find("#git-compose-file").ChangeToAsync("compose.yml");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Analyzed(cut);
        Assert.Equal("compose.yaml", cut.Find("#git-compose-file").GetAttribute("value"));
    }

    [Fact]
    public async Task A_first_compose_file_that_cant_be_read_still_offers_the_others()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("compose.yaml", "services: [\n"), ("docker-compose.yml", TwoServices),
            ("Dockerfile", "FROM nginx:1.27\nCOPY . /usr/share/nginx/html\nEXPOSE 80\n"), ("index.html", "<h1>shop</h1>"));
        var cut = rig.Show("https://github.com/acme/shop");
        Analyzed(cut);

        // Built as one container, as before; with Compose a click away, and the file that reads picked from there.
        Says(cut, "Gitberth builds with the repo's own Dockerfile.");
        Assert.Equal("This repo has a compose.yaml", cut.Find("#gb-compose-title").TextContent);
        await Card(cut, "This repo has a").QuerySelectorAll("[role=radio]")[0].PressAsync();
        Says(cut, "Worth knowing The YAML can't be read at line ");
        await cut.Find("#git-compose-file").ChangeToAsync("docker-compose.yml");
        Assert.StartsWith("This repo has a docker-compose.yml with 2 services", PageRig.Text(Card(cut, "This repo has a")));
        Says(cut, "Creates the Compose project gb-shop, then builds and starts its services.");
    }

    [Fact]
    public async Task Railpack_plans_what_gitberth_doesnt_know_and_its_switch_card_and_refusal_follow_the_owner()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("README.md", "Nothing to build here."));
        rig.Git.Branch("node", ("package.json", """{ "name": "shop", "scripts": { "start": "node server.js" }, "dependencies": { "express": "^5.0.0" } }"""),
            ("package-lock.json", "{}"), ("server.js", "require('express')().listen(3000);"));

        // Nothing either can build: the starter Dockerfile to write, and what Railpack said.
        var cut = rig.Show("https://github.com/acme/shop");
        Analyzed(cut);
        Says(cut, "How it will run: Unknown project type");
        Says(cut, "Worth knowing Railpack couldn't work out how to build it either");
        Assert.Equal("true", cut.Find("button[role=switch][aria-label='Customize the Dockerfile']").GetAttribute("aria-checked"));
        await cut.Find("textarea.gb-paste").ChangeToAsync("FROM alpine:3.22\nCMD [\"true\"]\n");
        Assert.Contains("FROM alpine:3.22", cut.Find("textarea.gb-paste").GetAttribute("value") ?? cut.Find("textarea.gb-paste").TextContent);

        // A Node app: Gitberth's own card, with Build with Railpack offered.
        await cut.Find("#git-branch").ChangeToAsync("node");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Analyzed(cut);
        var railpack = cut.Find($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']");
        Assert.Equal("false", railpack.GetAttribute("aria-checked"));

        // On: nothing planned yet, so it's analyzed again with Railpack; its plan shows.
        rig.Railpack.Answer = _ => RailpackStandIn.Planned();
        await railpack.PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("railpack prepare", Text(cut)), Wait);
        Says(cut, "Railpack 0.43.0");
        // Off and on: the plan is kept, no new one asked for.
        var asked = rig.Railpack.Requests.Count;
        await cut.Find($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']").PressAsync();
        Assert.DoesNotContain("railpack prepare", Text(cut));
        await cut.Find($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']").PressAsync();
        Says(cut, "railpack prepare");
        Assert.Equal(asked, rig.Railpack.Requests.Count);
        // A Dockerfile of its own turns Railpack off.
        await cut.Find("button[role=switch][aria-label='Customize the Dockerfile']").PressAsync();
        Assert.Equal("false", cut.Find($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']").GetAttribute("aria-checked"));
        await cut.Find("button[role=switch][aria-label='Customize the Dockerfile']").PressAsync();

        // Railpack on, and it can't plan it: said, and Create is refused with its words.
        rig.Railpack.Answer = _ => RailpackStandIn.Refused("Railpack's node provider failed: no lockfile it can read.");
        await PageRig.Button(cut, "Analyze again").PressAsync();
        Analyzed(cut);
        await cut.Find($"button[role=switch][aria-label='{RailpackText.SwitchTitle}']").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Railpack couldn't plan the build Railpack's node provider failed: no lockfile it can read.", Text(cut)), Wait);
        await PageRig.Button(cut, "Create and deploy").PressAsync();
        Says(cut, "Not created yet Railpack's node provider failed: no lockfile it can read.");
    }

    [Fact]
    public async Task The_git_hosts_repositories_are_browsed_and_one_picked_and_a_bad_url_or_an_empty_repository_is_said()
    {
        await using var rig = new Rig();
        rig.Git.Branch("main", ("index.html", "<h1>wiki</h1>"));
        var store = rig.Page.Services.GetRequiredService<GitHostStore>();
        await store.SaveAsync(new GitHostRecord { Id = "forge0b4b4", Kind = GitHostKind.Gitea, Address = "https://forge-b4.example.net", Flavor = "Forgejo", Login = "acme" }, "tok-b4");
        await store.SaveAsync(new GitHostRecord { Id = "gitea0b4b4", Kind = GitHostKind.Gitea, Address = "https://gitea-b4.example.net", Flavor = "Gitea", Login = "acme" }, "tok-b4-2");
        await store.SaveAsync(new GitHostRecord { Id = "bbbbbbb4b4", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");
        rig.Page.Http.Answer = request => request.RequestUri!.Host switch
        {
            "forge-b4.example.net" when request.RequestUri.AbsolutePath.Contains("/repos/search", StringComparison.Ordinal) || request.RequestUri.AbsolutePath.EndsWith("/user/repos", StringComparison.Ordinal)
                => FakeHttp.Json("""[{"full_name":"acme/wiki","html_url":"https://forge-b4.example.net/acme/wiki","clone_url":"https://forge-b4.example.net/acme/wiki.git","private":true,"description":"Our wiki","updated_at":"2026-12-01T10:00:00Z"}]"""),
            "gitea-b4.example.net" => FakeHttp.Json("""{"message":"token is expired"}""", HttpStatusCode.Unauthorized),
            "api.bitbucket.org" => FakeHttp.Json("""{"values":[],"next":null}"""),
            _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
        };
        var cut = rig.Show();

        // Browse: each host's repositories, or why not, or none; closed and opened again.
        await PageRig.Button(cut, "Browse").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("On Forgejo at forge-b4.example.net", Text(cut)), Wait);
        var browsed = PageRig.Text(cut.Find("[aria-label='Your repositories']"));
        Assert.Contains("acme/wiki Private · Our wiki", browsed);
        Assert.Contains("The token sees no repositories there.", browsed);
        await PageRig.Button(cut, "Browse").PressAsync();
        Assert.Empty(cut.FindAll("[aria-label='Your repositories']"));
        await PageRig.Button(cut, "Browse").PressAsync();
        await cut.FindAll("[aria-label='Your repositories'] .gb-choice").Single(c => PageRig.Text(c).StartsWith("acme/wiki", StringComparison.Ordinal)).PressAsync();
        Analyzed(cut);
        Assert.Equal("https://forge-b4.example.net/acme/wiki", cut.Find("[aria-label='Repository URL']").GetAttribute("value"));
        Assert.Empty(cut.FindAll("[aria-label='Your repositories']"));

        // Not a repository's URL; a repository with no branches.
        await cut.Find("[aria-label='Repository URL']").TypeAsync("this is not a repository");
        await PageRig.Button(cut, "Check").PressAsync();
        Assert.StartsWith("Gitberth couldn't use it", Error(cut));
        rig.Git.Branches.Clear();
        await cut.Find("[aria-label='Repository URL']").TypeAsync("https://github.com/acme/empty");
        await PageRig.Button(cut, "Check").PressAsync();
        Assert.Equal("Gitberth couldn't use it This repository has no branches yet. Push a commit first.", Error(cut));
        Assert.Empty(cut.FindAll("#git-branch"));
    }
}
