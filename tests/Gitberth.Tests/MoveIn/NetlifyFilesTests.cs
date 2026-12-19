using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Netlify's files in a repo, read as "A repository" reads them: netlify.toml's [build] (base folder, command, publish
/// folder, environment, the ignore command as build filters), its contexts (production's wins; deploy previews' and branch
/// deploys' variables are Preview's, development's and a branch's notes), plugins, functions, scheduled and edge functions
/// (notes), and the routing of netlify.toml, _redirects and _headers (what can't be applied, notes). And the rules
/// NetlifySource shares: contexts as scopes, Node.js versions, publish folders, frameworks.
/// </summary>
public sealed class NetlifyFilesTests
{
    private const string NetlifyToml = """
        # The shop's site, in a folder of the monorepo.
        [build]
          base = "site/"
          command = "npm run build"
          publish = "dist"
          functions = "netlify/functions"
          ignore = "git diff --quiet $CACHED_COMMIT_REF $COMMIT_REF -- . ../shared/"

        [build.environment]
          NODE_VERSION = "20.11.1"
          API_URL = "https://api.example.com"
          NEXT_TELEMETRY_DISABLED = 1

        [context.production]
          command = "npm run build:prod"
          [context.production.environment]
            API_URL = "https://api.example.com/v2"

        [context.deploy-preview]
          command = "npm run build:preview"
          [context.deploy-preview.environment]
            API_URL = "https://staging-api.example.com"

        [context.branch-deploy.environment]
          API_URL = "https://branch-api.example.com"

        [context.dev.environment]
          DEBUG = "true"

        [context."feature-x"]
          command = "npm run build:x"

        [dev]
          command = "npm run dev"
          port = 8888

        [[plugins]]
          package = "@netlify/plugin-nextjs"

        [[plugins]]
          package = "netlify-plugin-cypress"
          [plugins.inputs]
            record = true

        [functions]
          node_bundler = "esbuild"

        [functions."nightly-report"]
          schedule = "@daily"

        [[edge_functions]]
          path = "/admin/*"
          function = "auth"

        [[redirects]]
          from = "/de/*"
          to = "/de/index.html"
          status = 200
          conditions = {Country = ["DE"]}
        """;

    [Fact]
    public void Netlify_toml_makes_the_app_from_its_base_folder_production_context_and_environment()
    {
        var files = NetlifyFiles.Read("shop", NetlifyToml, redirects: "/*  /index.html  200");

        var app = Assert.Single(files.Services);
        Assert.Equal(("shop", "shop", ServiceRole.Web), (app.Key, app.Name, app.Role));
        Assert.Equal(new MoveCode(null, Folder: "site"), app.Code);
        Assert.True(app.Code.NeedsRepo);
        // production's command wins over [build]'s; the publish folder is the base folder's.
        Assert.Equal(("npm run build:prod", "dist", "20"), (app.Build.BuildCommand, app.Build.OutputDirectory, app.Build.NodeVersion));
        Assert.Null(app.Build.Routing);
        // The ignore command's paths, from the base folder, as Watch paths.
        Assert.Equal(("/site\n/shared", null, true), (app.WatchPaths, app.IgnoredPaths, app.AutoDeploy));

        var vars = app.Variables.Select(v => (v.Key, v.Value, v.Scope)).ToList();
        Assert.Equal([
            ("NODE_VERSION", "20.11.1", EnvScope.All),
            ("API_URL", "https://api.example.com/v2", EnvScope.Production),
            ("API_URL", "https://staging-api.example.com", EnvScope.Preview),
            ("NEXT_TELEMETRY_DISABLED", "1", EnvScope.All),
        ], vars);
        Assert.All(app.Variables, v => Assert.True(v.BuildTime));
        Assert.All(app.Variables, v => Assert.Equal("From netlify.toml.", v.Note));
        Assert.Empty(files.Datastores);
        Assert.Empty(files.Shared);
        Assert.Empty(files.Notes);

        Assert.Equal([
            (NoteKind.Info, "API_URL's value for branch deploys isn't brought over: previews here take its deploy preview value."),
            (NoteKind.Info, "DEBUG is only for local development (netlify dev): it isn't brought over."),
            (NoteKind.Info, "Netlify ran Next.js through its plugin @netlify/plugin-nextjs: Gitberth runs Next.js itself, so it isn't needed here."),
            (NoteKind.Cant, "The build plugin netlify-plugin-cypress doesn't run here: Gitberth's build runs the build command alone. If the site needs what it did, add it to the build command."),
            (NoteKind.Cant, "The site's Netlify Functions (in netlify/functions) don't run here yet: the site comes over, but what calls /.netlify/functions/ gets nothing."),
            (NoteKind.Cant, "The scheduled function nightly-report (@daily) doesn't run here: Netlify Functions don't run here yet. To keep its job, make a scheduled command of an app that does the same."),
            (NoteKind.Cant, "The edge function auth doesn't run here: Netlify Edge Functions only run on Netlify."),
            (NoteKind.Info, "netlify.toml builds deploy previews their own way (command): previews here are built like production."),
            (NoteKind.Info, "netlify.toml has build settings for the branch feature-x only (command): they aren't used here."),
            (NoteKind.Cant, "The rewrite of /de/* (netlify.toml's [[redirects]] #1) doesn't come over: Gitberth doesn't choose by the visitor's country."),
            (NoteKind.Info, NetlifyFiles.RoutingNote),
        ], app.Notes.Select(n => (n.Kind, n.Text)));
    }

    [Fact]
    public void A_repo_without_netlifys_files_is_one_site_at_its_root()
    {
        var files = NetlifyFiles.Read("blog", null);

        var app = Assert.Single(files.Services);
        Assert.Equal((ServiceRole.Static, null, true), (app.Role, app.Code.Folder, app.Build.IsEmpty));
        Assert.Empty(app.Variables);
        Assert.Empty(app.Notes);
        Assert.True(app.AutoDeploy);
    }

    [Theory]
    [InlineData("exit 0", false, null, "netlify.toml's ignore command was \"exit 0\", so new commits never deployed by themselves: the app's automatic deploys are off here too.")]
    [InlineData("exit 1", true, null, null)]
    [InlineData("git diff --quiet HEAD^ HEAD .", true, "/web", null)]
    [InlineData("git diff --exit-code $CACHED_COMMIT_REF $COMMIT_REF -- :!docs .", true, "/web", null)]
    [InlineData("node scripts/should-build.js", true, null,
        "netlify.toml's ignore command (node scripts/should-build.js) doesn't come over: Gitberth's build filters are file patterns. Set Watch paths and Ignored paths in the app's Settings if new commits should skip some deploys.")]
    public void The_ignore_command_is_build_filters_when_it_can_be(string ignore, bool autoDeploy, string? watch, string? note)
    {
        var app = Assert.Single(NetlifyFiles.Read("web", $"[build]\nbase = \"web\"\nignore = \"{ignore.Replace("\"", "\\\"")}\"").Services);

        Assert.Equal((autoDeploy, watch), (app.AutoDeploy, app.WatchPaths));
        if (ignore.Contains(":!docs", StringComparison.Ordinal)) Assert.Equal("/web/docs", app.IgnoredPaths);
        Assert.Equal(note, app.Notes.SingleOrDefault()?.Text);
    }

    [Fact]
    public void Contexts_become_scopes_production_and_previews_apart_unless_theyre_the_same()
    {
        List<(EnvScope, string?)> Fold(params NetlifyFiles.ContextValue[] values) => NetlifyFiles.Fold("KEY", values, []);

        Assert.Equal([(EnvScope.All, "a")], Fold(new NetlifyFiles.ContextValue("all", "a")));
        Assert.Equal([(EnvScope.Production, "p"), (EnvScope.Preview, "d")], Fold(new("production", "p"), new("deploy-preview", "d")));
        Assert.Equal([(EnvScope.Production, "p"), (EnvScope.Preview, "a")], Fold(new("all", "a"), new("production", "p")));
        Assert.Equal([(EnvScope.All, "same")], Fold(new("production", "same"), new("deploy-preview", "same")));
        Assert.Equal([(EnvScope.Production, "p"), (EnvScope.Preview, "b")], Fold(new("production", "p"), new("branch-deploy", "b")));
        // Values Netlify won't show: one box for all's, a box each for production's and previews'.
        Assert.Equal([(EnvScope.All, null)], Fold(new NetlifyFiles.ContextValue("all", null)));
        Assert.Equal([(EnvScope.Production, null), (EnvScope.Preview, null)], Fold(new("production", null), new("deploy-preview", null)));

        var notes = new List<MoveNote>();
        Assert.Empty(NetlifyFiles.Fold("ONLY_DEV", [new("dev", "x"), new("dev-server", "y")], notes));
        Assert.Empty(NetlifyFiles.Fold("ONE_BRANCH", [new("branch", "x", "feature-x")], notes));
        Assert.Equal([
            "ONLY_DEV is only for local development (netlify dev): it isn't brought over.",
            "ONE_BRANCH has a value for the branch feature-x only: it isn't brought over.",
        ], notes.Select(n => n.Text));
    }

    [Theory]
    [InlineData("20", "20")]
    [InlineData("20.11.1", "20")]
    [InlineData("v18.2.0", "18")]
    [InlineData("22.x", "22")]
    [InlineData(" 16 ", "16")]
    [InlineData("lts/*", null)]
    [InlineData("node", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("2024", null)]
    [InlineData("20a", null)]
    public void Node_versions_come_over_as_their_major(string? version, string? major) => Assert.Equal(major, NetlifyFiles.NodeMajor(version));

    [Theory]
    [InlineData("site/dist", "site", "dist")]
    [InlineData("dist", "site", "dist")]
    [InlineData("./public/", null, "public")]
    [InlineData("site", "site", null)]
    [InlineData(".", null, null)]
    [InlineData(null, "site", null)]
    public void The_publish_folder_is_the_apps(string? publish, string? folder, string? output) => Assert.Equal(output, NetlifyFiles.Output(publish, folder));

    [Fact]
    public void Netlifys_frameworks_are_vercels_names_and_a_server_one_is_a_web_app()
    {
        Assert.Equal(("nextjs", "nuxtjs", "sveltekit-1", "docusaurus-2"), (NetlifyFiles.Framework("next"), NetlifyFiles.Framework("nuxt"), NetlifyFiles.Framework("sveltekit"), NetlifyFiles.Framework("docusaurus")));
        Assert.Null(NetlifyFiles.Framework("unknown"));
        Assert.Null(NetlifyFiles.Framework(null));
        Assert.Equal(ServiceRole.Web, NetlifyFiles.RoleOf("nextjs", null));
        Assert.Equal(ServiceRole.Static, NetlifyFiles.RoleOf("gatsby", null));
        Assert.Equal(ServiceRole.Static, NetlifyFiles.RoleOf(null, "hugo --minify"));
        Assert.Equal(ServiceRole.Web, NetlifyFiles.RoleOf(null, "npm ci && next build"));
        Assert.Equal(ServiceRole.Web, NetlifyFiles.RoleOf(null, null, ["@netlify/plugin-nextjs"]));
    }
}
