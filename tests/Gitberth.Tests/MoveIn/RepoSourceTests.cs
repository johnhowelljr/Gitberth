using Bunit;
using Gitberth.Components.MoveIn;
using Gitberth.Data;
using Gitberth.Git;
using Gitberth.MoveIn;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// A repository (Move in with no host and no token): its URL read as New app reads it, its branches, the branch cloned and
/// its host files read into one project: a Render Blueprint's every service, a fly.toml's process groups with its release
/// command, a Procfile's processes with app.json's
/// variables and add-ons, a netlify.toml's site, a vercel.json's app; each app's code that repo and branch, in the folder
/// its file names; variables a file leaves to the host's dashboard typed on the review, ones a host would generate made
/// here; and a repo with none of the files sent to New app with a clear message.
/// </summary>
public sealed class RepoSourceTests
{
    private const string Url = "https://github.com/acme/shop";

    private const string Blueprint = """
        # The shop: its API, the API's nightly job, its site, a mailer from another repo, a database and shared settings.
        services:
          - type: web
            name: shop-api
            runtime: node
            rootDir: api
            buildCommand: npm ci
            startCommand: node server.js
            healthCheckPath: /health
            envVars:
              - key: DATABASE_URL
                fromDatabase:
                  name: shop-db
                  property: connectionString
              - key: SESSION_SECRET
                generateValue: true
              - key: STRIPE_KEY
                sync: false
              - fromGroup: shop-settings
          - type: cron
            name: shop-nightly
            runtime: node
            rootDir: api
            schedule: "0 3 * * *"
            buildCommand: npm ci
            startCommand: node jobs/nightly.js
          - type: web
            name: shop-site
            runtime: static
            rootDir: web
            buildCommand: npm run build
            staticPublishPath: dist
          - type: worker
            name: shop-mailer
            runtime: node
            repo: https://github.com/acme/mailer
            branch: stable
            startCommand: node mailer.js
        databases:
          - name: shop-db
            postgresMajorVersion: "16"
        envVarGroups:
          - name: shop-settings
            envVars:
              - key: CURRENCY
                value: EUR
        """;

    private const string Procfile = "web: node server.js\nworker: node worker.js\nrelease: node migrate.js\n";

    private const string AppJson = """
        {
          "name": "Shop",
          "repository": "https://github.com/someone-else/shop-template",
          "env": {
            "SECRET_KEY_BASE": { "description": "Signs the cookies", "generator": "secret" },
            "MAILER_API_KEY": { "description": "The mail provider's key", "required": true },
            "LOG_LEVEL": { "value": "info" }
          },
          "addons": ["heroku-postgresql:essential-0"],
          "formation": { "web": { "quantity": 1, "size": "basic" }, "worker": { "quantity": 1, "size": "basic" } }
        }
        """;

    private const string NetlifyToml = """
        [build]
          base = "site"
          command = "npm run build"
          publish = "dist"

        [build.environment]
          NODE_VERSION = "20"

        [context.production.environment]
          PUBLIC_API = "https://api.example.com"

        [[redirects]]
          from = "/shop/*"
          to = "/store/:splat"
          status = 301
        """;

    private static MoveProject Read(params (string Name, string Text)[] files) =>
        RepoSource.Project(Url, "main", "shop", files.ToDictionary(f => f.Name, f => f.Text, StringComparer.Ordinal));

    private static MoveService Service(MoveProject project, string key) => project.Services.Single(s => s.Key == key);

    [Fact]
    public void A_blueprint_repo_brings_every_service_built_from_this_repo_and_branch_in_its_folder()
    {
        var project = Read(("render.yaml", Blueprint));

        Assert.Equal((HostKind.Repo, "main", "shop"), (project.Host, project.Id, project.Name));
        Assert.Equal("Read from the repo's render.yaml on main. Each app is built from this repo and branch, in the folder its file names.", project.Notes[0].Text);
        Assert.Equal(["shop-api", "shop-nightly", "shop-site", "shop-mailer"], project.Services.Select(s => s.Key));
        Assert.Equal(new MoveCode(Url, "main", "api"), Service(project, "shop-api").Code);
        Assert.Equal(new MoveCode(Url, "main", "api"), Service(project, "shop-nightly").Code);
        Assert.Equal((ServiceRole.Static, new MoveCode(Url, "main", "web"), "dist"),
            (Service(project, "shop-site").Role, Service(project, "shop-site").Code, Service(project, "shop-site").Build.OutputDirectory));
        // A service whose file names another repo (and its branch) is built from that one.
        Assert.Equal(new MoveCode("https://github.com/acme/mailer", "stable"), Service(project, "shop-mailer").Code);
        Assert.Equal(new MoveSchedule("shop-nightly", "0 3 * * *", "node jobs/nightly.js"), Service(project, "shop-nightly").Schedules.Single());

        // One the dashboard keeps (sync: false) is typed on the review; one Render generates is made here, and says so.
        var api = Service(project, "shop-api");
        var stripe = api.Variables.Single(v => v.Key == "STRIPE_KEY");
        Assert.True(stripe is { Unreadable: true, Value: null });
        var session = api.Variables.Single(v => v.Key == "SESSION_SECRET");
        Assert.Matches("^[0-9a-f]{64}$", session.Value);
        Assert.True(session.Secret);
        Assert.Equal("A new random secret, as render.yaml has Render generate one.", session.Note);
        // Its database, new and empty, under the variable that named it; the env group a shared variable of the API's.
        var db = Assert.Single(project.Datastores);
        Assert.Equal((DatastoreKind.Postgres, "shop-db", DataChoice.Empty), (db.Kind, db.Name, db.Suggested));
        Assert.Contains(new DatastoreUse("shop-api", "DATABASE_URL"), db.UsedBy);
        var currency = Assert.Single(project.Shared);
        Assert.Equal(("CURRENCY", "EUR"), (currency.Key, currency.Value));
        Assert.Equal(["shop-api"], currency.UsedBy);
    }

    [Fact]
    public void A_procfile_and_app_json_repo_brings_its_processes_with_app_jsons_variables_and_database()
    {
        var project = Read(("Procfile", Procfile), ("app.json", AppJson));

        Assert.Equal("Read from the repo's Procfile and app.json on main. Each app is built from this repo and branch, in the folder its file names.", project.Notes[0].Text);
        var (web, worker) = (Service(project, "web"), Service(project, "worker"));
        Assert.Equal(("shop", ServiceRole.Web, "web", "node migrate.js"), (web.Name, web.Role, web.Build.Process, web.ReleaseCommand));
        Assert.Equal(("shop-worker", ServiceRole.Worker, "worker", null), (worker.Name, worker.Role, worker.Build.Process, worker.ReleaseCommand));
        // The repo read is the code, whatever app.json's repository says (a template's, often).
        Assert.All(project.Services, s => Assert.Equal(new MoveCode(Url, "main"), s.Code));

        foreach (var service in project.Services)
        {
            var mailer = service.Variables.Single(v => v.Key == "MAILER_API_KEY");
            Assert.True(mailer is { Unreadable: true, Value: null, Include: true });
            var secret = service.Variables.Single(v => v.Key == "SECRET_KEY_BASE");
            Assert.Matches("^[0-9a-f]{64}$", secret.Value);
            Assert.Equal("A new random secret, as app.json has Heroku make one.", secret.Note);
            Assert.Equal("info", service.Variables.Single(v => v.Key == "LOG_LEVEL").Value);
        }
        // The same generated secret on each app, as Heroku's one app had one.
        Assert.Equal(web.Variables.Single(v => v.Key == "SECRET_KEY_BASE").Value, worker.Variables.Single(v => v.Key == "SECRET_KEY_BASE").Value);
        var db = Assert.Single(project.Datastores);
        Assert.Equal((DatastoreKind.Postgres, DataChoice.Empty), (db.Kind, db.Suggested));
        Assert.Equal([new DatastoreUse("web", "DATABASE_URL"), new DatastoreUse("worker", "DATABASE_URL")], db.UsedBy);
    }

    // fly launch's file for an app with a web and a worker process group, and a release command.
    private const string FlyToml = """
        app = 'shop-fly'
        primary_region = 'ams'

        [deploy]
          release_command = 'node migrate.js'

        [env]
          LOG_LEVEL = 'info'

        [processes]
          web = 'node server.js'
          worker = 'node worker.js'

        [http_service]
          internal_port = 3000
          processes = ['web']

          [[http_service.checks]]
            path = '/healthz'
        """;

    [Fact]
    public void A_fly_toml_repo_brings_an_app_per_process_group_with_its_release_command()
    {
        // With a Procfile at the root too: fly.toml's apps are there first, so the Procfile's are the same ones.
        var project = Read(("fly.toml", FlyToml), ("Procfile", "web: node server.js\n"));

        Assert.Equal("Read from the repo's fly.toml and Procfile on main. Each app is built from this repo and branch, in the folder its file names.", project.Notes[0].Text);
        Assert.Equal(["web", "worker"], project.Services.Select(s => s.Key));
        var (web, worker) = (Service(project, "web"), Service(project, "worker"));
        // Named for the Fly app fly.toml names; each runs its process group's command, from this repo and branch.
        Assert.Equal(("shop-fly", ServiceRole.Web, 3000, "/healthz", "ams"), (web.Name, web.Role, web.Port, web.HealthPath, web.Region));
        Assert.Equal(("shop-fly-worker", ServiceRole.Worker, (int?)null), (worker.Name, worker.Role, worker.Port));
        Assert.Equal(("node server.js", "web"), (web.Build.StartCommand, web.Build.Process));
        Assert.Equal(("node worker.js", "worker"), (worker.Build.StartCommand, worker.Build.Process));
        Assert.All(project.Services, s => Assert.Equal(new MoveCode(Url, "main"), s.Code));
        // The release command is the main app's; [env] comes to both.
        Assert.Equal(("node migrate.js", null), (web.ReleaseCommand, worker.ReleaseCommand));
        Assert.All(project.Services, s => Assert.Contains(s.Variables, v => v is { Key: "LOG_LEVEL", Value: "info", Note: "From fly.toml." }));
        // Other apps reached the web one by its Fly names, which become its name here.
        Assert.Equal(["shop-fly.flycast", "shop-fly.internal", "web.process.shop-fly.internal"], web.PrivateHosts);
        Assert.Contains(project.Notes, n => n.Text == "Fly's secrets aren't in fly.toml (fly secrets list names them): add each one to its app here.");
        Assert.Contains(project.Notes, n => n.Text.EndsWith("describes an app in the repo's root too: the one fly.toml describes there comes over.", StringComparison.Ordinal));
    }

    [Fact]
    public void Host_files_that_are_links_or_lead_out_of_the_clone_are_never_read()
    {
        using var outside = new TempRepo().With("netlify.toml", NetlifyToml).With("render.yaml", "services: []\n").With("_redirects", "/*  /secret  200\n");
        using var repo = new TempRepo().With("site/package.json", "{}").With("real-procfile", Procfile);
        // render.yaml and netlify.toml at its root are links to files outside the clone, public/ (where _redirects is read) a
        // link to a folder outside it, and its Procfile a link to a file of its own: a link all the same.
        File.CreateSymbolicLink(Path.Combine(repo.Root, "render.yaml"), Path.Combine(outside.Root, "render.yaml"));
        File.CreateSymbolicLink(Path.Combine(repo.Root, "netlify.toml"), Path.Combine(outside.Root, "netlify.toml"));
        Directory.CreateSymbolicLink(Path.Combine(repo.Root, "public"), outside.Root);
        File.CreateSymbolicLink(Path.Combine(repo.Root, "Procfile"), "real-procfile");

        Assert.Empty(RepoSource.Files(repo.Root));
        Assert.Null(Gitberth.Detection.NetlifyConfig.BaseFolder(repo.Root));
        Assert.Equal(((string?)null, (string?)null), Gitberth.Detection.HostRouting.RedirectsAndHeaders(repo.Root, ""));
        Assert.Null(Gitberth.Detection.HostRouting.For(repo.Root, "").Json);
        // The same files, really in the clone, are read.
        using var plain = new TempRepo().With("netlify.toml", NetlifyToml).With("site/package.json", "{}").With("site/public/_redirects", "/*  /index.html  200\n");
        Assert.Equal(["netlify.toml", "_redirects"], RepoSource.Files(plain.Root).Keys);
    }

    [Fact]
    public void Domains_a_repos_file_names_come_in_unticked_saying_a_name_without_dns_gets_a_record()
    {
        var project = Read(("render.yaml", """
            services:
              - type: web
                name: shop
                runtime: node
                buildCommand: npm ci
                startCommand: node server.js
                domains:
                  - admin.example.com
                  - example.com
            """));

        var shop = Assert.Single(project.Services);
        Assert.Contains(shop.Domains, d => d.Hostname == "admin.example.com");
        // Any name the file lists: the owner ticks the ones that are theirs.
        Assert.All(shop.Domains, d => Assert.False(d.Include, d.Hostname));
        Assert.Contains(shop.Notes, n => n.Text.Contains("start unticked", StringComparison.Ordinal)
            && n.Text.Contains("A name with no DNS record yet gets one pointing here when it's added", StringComparison.Ordinal));
    }

    [Fact]
    public void Files_reads_a_fly_toml_at_the_repos_root()
    {
        using var repo = new TempRepo().With("fly.toml", FlyToml).With("server.js", "");
        Assert.Equal(["fly.toml"], RepoSource.Files(repo.Root).Keys);
    }

    [Fact]
    public void A_netlify_repo_is_its_site_in_the_base_folder_with_the_rules_that_cant_come_over_said()
    {
        using var repo = new TempRepo().With("netlify.toml", NetlifyToml).With("site/package.json", "{}")
            .With("site/public/_redirects", "/*      /index.html      200\n/fr/*   /fr/index.html   200   Country=fr\n");
        var files = RepoSource.Files(repo.Root);
        Assert.Equal(["netlify.toml", "_redirects"], files.Keys);
        var project = RepoSource.Project(Url, "main", "shop", files);

        var site = Assert.Single(project.Services);
        Assert.Equal(("shop", ServiceRole.Static, new MoveCode(Url, "main", "site")), (site.Name, site.Role, site.Code));
        Assert.Equal(("npm run build", "dist", "20"), (site.Build.BuildCommand, site.Build.OutputDirectory, site.Build.NodeVersion));
        Assert.Contains(site.Variables, v => v is { Key: "PUBLIC_API", Scope: EnvScope.Production, Value: "https://api.example.com" });
        Assert.Contains(site.Notes, n => n.Kind == NoteKind.Cant && n.Text == "The rewrite of /fr/* (_redirects line 2) doesn't come over: Gitberth doesn't choose by the visitor's country.");
        Assert.Contains(site.Notes, n => n.Text.StartsWith("The site's redirects and headers are in its repo", StringComparison.Ordinal));
    }

    [Fact]
    public void Files_for_apps_in_other_folders_come_together_and_one_in_a_folder_already_taken_is_said_and_left_out()
    {
        var project = Read(("Procfile", "web: node server.js\n"), ("netlify.toml", "[build]\n  base = \"frontend\"\n  command = \"npm run build\"\n"),
            ("vercel.json", """{ "buildCommand": "npm run build" }"""));

        // The Procfile's web app at the root, netlify.toml's site in frontend/ (named for its folder: the root's has the
        // repo's name), and vercel.json's app, at the root too, is the Procfile's.
        Assert.Equal([("shop", ""), ("shop-frontend", "frontend")], project.Services.Select(s => (s.Name, s.Code.Folder ?? "")));
        Assert.Equal(2, project.Services.Select(s => s.Key).Distinct().Count());
        Assert.Contains(project.Notes, n => n.Text == "vercel.json describes an app in the repo's root too: the one the Procfile describes there comes over.");
        Assert.Equal("Read from the repo's Procfile, netlify.toml and vercel.json on main. Each app is built from this repo and branch, in the folder its file names.",
            project.Notes[0].Text);
    }

    [Fact]
    public void A_repo_with_none_of_the_files_is_sent_to_new_app()
    {
        var refused = Assert.Throws<HostRefusedException>(() => Read());
        Assert.True(refused.TokenProblem);
        Assert.Equal("There are no host files at the repo's root on main (render.yaml, fly.toml, Procfile, app.json, netlify.toml or vercel.json), so nothing says how another host ran it. " +
            "Use New app › Git repository: Gitberth finds how to build and run it there.", refused.Message);

        // Files with no app in them: said so, the same way.
        var empty = Assert.Throws<HostRefusedException>(() => Read(("render.yaml", "databases:\n  - name: only-db\n")));
        Assert.Equal("Gitberth read the repo's render.yaml on main, but found no app in it that it can make. Use New app › Git repository to make one from the repo.", empty.Message);
    }

    // ---- through Git, as the page reads it ----

    private static (GitServerStandIn Git, RepoSource Source) Source(PageRig page)
    {
        var git = new GitServerStandIn();
        git.Branch("main", ("render.yaml", Blueprint), ("api/package.json", "{}"));
        git.Branch("release");
        return (git, new RepoSource(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = git.RunAsync }, page.Rig.Options));
    }

    [Fact]
    public async Task Its_branches_come_default_first_and_the_branch_picked_is_cloned_and_read()
    {
        await using var page = new PageRig();
        var (git, source) = Source(page);
        var access = new HostAccess(HostKind.Repo, Url + "/tree/release");

        // A link to a branch starts at that branch.
        Assert.Equal([new HostTeam("release", "release"), new HostTeam("main", "main (default)")], await source.TeamsAsync(access));
        Assert.Equal([new RemoteProject("main", "shop", Url, "Branch main")], await source.ProjectsAsync(access with { Team = "main" }));
        var project = await source.ReadAsync(access with { Team = "main" }, "main");
        Assert.Equal(4, project.Services.Count);
        Assert.Contains(git.Commands, c => c.StartsWith("clone", StringComparison.Ordinal) && c.Contains(" main ", StringComparison.Ordinal));
        // The clone is gone once it's read.
        Assert.Empty(Directory.Exists(page.Rig.Options.WorkDir) ? Directory.GetDirectories(page.Rig.Options.WorkDir, "movein-*") : []);

        // A URL that isn't one, or a repo Git can't reach: the owner's to correct, where they typed it.
        var wrong = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(new HostAccess(HostKind.Repo, " ")));
        Assert.True(wrong.TokenProblem);
        git.LsRemoteFails = "fatal: repository 'https://github.com/acme/shop/' not found";
        Assert.True((await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(access))).TokenProblem);
    }

    [Fact]
    public async Task The_owner_reads_a_repository_by_its_url_and_branch_and_one_with_nothing_is_said_under_its_url()
    {
        await using var page = new PageRig();
        var (_, source) = Source(page);
        var mover = new MoveInService([source], new MoveInServiceTests.FakeSteps(), NullLogger<MoveInService>.Instance, page.Audit);
        page.Services.AddSingleton(mover);
        var cut = page.Show<MoveInPage>();

        await page.PressAsync(() => cut.Find("button[data-tip='movein.host.repo']"));
        // No token: the repository's URL, shown as it's typed, then its branch.
        Assert.Empty(cut.FindAll("#mv-token"));
        Assert.Equal("Repository", cut.Find(".gb-stp[aria-current=step] .gb-stp-t").TextContent.Trim());
        Assert.True(PageRig.Button(cut, "Continue").HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#mv-repo"), Url);
        await page.PressAsync(() => PageRig.Button(cut, "Continue"));
        Assert.Equal("main", cut.Find("#mv-branch").GetAttribute("value"));
        await page.PressAsync(() => PageRig.Button(cut, "Read it"));

        // Straight to the review: its apps, from this repo and branch, each in its folder.
        Assert.Equal((Url, "main", "api"), (cut.Find("#mv-0-0-repo").GetAttribute("value"), cut.Find("#mv-0-0-branch").GetAttribute("value"), cut.Find("#mv-0-0-folder").GetAttribute("value")));
        Assert.Contains("Read from the repo's render.yaml on main.", cut.Markup);
        Assert.NotEmpty(cut.FindAll("input[aria-label=\"STRIPE_KEY's value\"]"));

        // Back to the repository and another branch, with nothing to read: said under the URL, which stays.
        await page.PressAsync(() => PageRig.Button(cut, "Back to the repository"));
        await page.ChangeToAsync(() => cut.Find("#mv-branch"), "release");
        await page.PressAsync(() => PageRig.Button(cut, "Read it"));
        Assert.StartsWith("There are no host files at the repo's root on release", cut.Find(".gb-field-error").TextContent.Trim());
        Assert.Equal(Url, cut.Find("#mv-repo").GetAttribute("value"));
        Assert.Equal("Repository", cut.Find(".gb-stp[aria-current=step] .gb-stp-t").TextContent.Trim());
    }
}
