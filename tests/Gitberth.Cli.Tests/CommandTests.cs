using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Gitberth.Cli.Tests;

/// <summary>Each command against the stand-in of Gitberth's API: what it asks, what it prints, and the exit code it ends with.</summary>
public sealed class CommandTests
{
    // ---- Signing in ----

    [Fact]
    public async Task Login_asks_for_the_address_and_token_checks_them_and_saves_them()
    {
        using var rig = new CliRig(signedIn: false);
        rig.Api.WhoAmI("Admin", "laptop");
        rig.Terminal.Typed.Enqueue("192.168.1.10:8080");
        rig.Terminal.Typed.Enqueue(" " + CliRig.Token + " ");

        var exit = await rig.RunAsync("login");

        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Gitberth's address (like http://192.168.1.10:8080): ", rig.Error);
        Assert.Contains("Signed in to Gitberth 1.19.0 at http://192.168.1.10:8080 as the token laptop (Admin access).", rig.Error);
        var check = Assert.Single(rig.Api.Requests);
        Assert.Equal(("GET", "/api/v1/whoami", CliRig.Token), (check.Method, check.Path, check.Token));
        var saved = JsonNode.Parse(File.ReadAllText(rig.ConfigPath))!;
        Assert.Equal(("http://192.168.1.10:8080", CliRig.Token), (saved["url"]!.GetValue<string>(), saved["token"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Login_refuses_what_isnt_a_token_and_says_why_gitberth_refused_one()
    {
        using var rig = new CliRig(signedIn: false);
        rig.Terminal.Typed.Enqueue("not-a-token");
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("login", "--url", "http://gitberth.test:8080"));
        Assert.Contains("That isn't a Gitberth API token: one starts with gbt_ and has 43 characters after it.", rig.Error);
        Assert.Empty(rig.Api.Requests);

        rig.Api.On("GET /api/v1/whoami", 401, """{"error":"That token was revoked: make a new one in Settings › AI agents and API."}""");
        rig.Terminal.Typed.Enqueue(CliRig.Token);
        Assert.Equal(ExitCodes.SignIn, await rig.RunAsync("login", "--url", "http://gitberth.test:8080", "--token-stdin"));
        Assert.Contains("That token was revoked", rig.Error);
        Assert.False(File.Exists(rig.ConfigPath));

        rig.Api.Unreachable = true;
        rig.Terminal.Typed.Enqueue(CliRig.Token);
        Assert.Equal(ExitCodes.Unreachable, await rig.RunAsync("login", "--url", "http://gitberth.test:8080", "--token-stdin"));
        Assert.Contains("Gitberth can't be reached at http://gitberth.test:8080: Connection refused (gitberth.test:8080).", rig.Error);
    }

    [Fact]
    public async Task Whoami_logout_and_the_variables_that_win_over_the_saved_sign_in()
    {
        using var rig = new CliRig();
        rig.Api.WhoAmI("Read", "reader");

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("whoami"));
        Assert.Contains("The token reader (Read access) on Gitberth 1.19.0 at http://gitberth.test:8080", rig.Out);

        rig.Env[CliConfig.UrlVariable] = "http://other.test:9090";
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("whoami", "--json"));
        Assert.Equal("http://other.test:9090", rig.Api.Requests[^1].Root);
        rig.Env.Remove(CliConfig.UrlVariable);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("logout"));
        Assert.False(File.Exists(rig.ConfigPath));
        Assert.Equal(ExitCodes.SignIn, await rig.RunAsync("ls"));
        Assert.Contains("Not signed in: run gitberth login (or set GITBERTH_URL and GITBERTH_TOKEN).", rig.Error);
    }

    [Fact]
    public async Task An_older_gitberth_without_the_command_lines_endpoints_is_said_plainly()
    {
        using var rig = new CliRig();
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("whoami"));
        Assert.Contains("doesn't know the command line yet: update it to the version this gitberth", rig.Error);
    }

    [Fact]
    public async Task Version_says_its_own_and_gitberths_and_works_signed_out()
    {
        using var rig = new CliRig();
        rig.Api.WhoAmI();
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("--version"));
        Assert.Equal($"gitberth {CliInfo.Version}\nGitberth 1.19.0 at http://gitberth.test:8080\n", rig.Out.Replace("\r\n", "\n"));

        using var signedOut = new CliRig(signedIn: false);
        Assert.Equal(ExitCodes.Ok, await signedOut.RunAsync("version"));
        Assert.Equal($"gitberth {CliInfo.Version}\n", signedOut.Out.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Help_lists_the_commands_and_a_wrong_command_is_a_usage_error()
    {
        using var rig = new CliRig();
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("help"));
        Assert.Contains("env pull [file] --app NAME", rig.Out);
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("deploy", "--help"));
        Assert.Contains("--replace ADDRESS", rig.Out);
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("deplyo"));
        Assert.Contains("gitberth has no command deplyo.", rig.Error);
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("env", "push"));
        Assert.Empty(rig.Api.Requests);
    }

    // ---- Apps ----

    private const string Apps = """
        {"apps":[
          {"key":"gb-shop","name":"shop","source":"Git","state":"Running","address":"http://192.168.1.10:3000","commit":"abc1234","last_deploy":{"id":12,"status":"Succeeded","at":"2026-12-21T09:00:00Z"}},
          {"key":"postgres","name":"postgres","source":"Registry","state":"Stopped"}
        ]}
        """;

    [Fact]
    public async Task Ls_shows_each_apps_state_address_commit_and_last_deploy()
    {
        using var rig = new CliRig();
        rig.Api.Tool("list_apps", Apps);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("ls", "sh"));

        Assert.Equal("""{"filter":"sh"}""", rig.Api.Requests[0].Body);
        var lines = rig.Out.Replace("\r\n", "\n").TrimEnd().Split('\n');
        Assert.Equal("NAME      STATE    ADDRESS                   COMMIT   LAST DEPLOY", lines[0]);
        Assert.Equal("shop      Running  http://192.168.1.10:3000  abc1234  #12 Succeeded 3 hours ago", lines[1]);
        Assert.Equal("postgres  Stopped  -                         -        -", lines[2]);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("ls", "--json"));
        Assert.Contains("\"key\": \"gb-shop\"", rig.Out);
    }

    [Fact]
    public async Task Logs_prints_the_last_lines_and_follow_prints_each_new_one_once()
    {
        using var rig = new CliRig();
        var answers = new Queue<string>(
        [
            """{"lines":["2026-12-21T10:00:00.1Z started","2026-12-21T10:00:05.2Z GET / 200"]}""",
            // Since 10:00:05: that second's line comes again, with a new one.
            """{"lines":["2026-12-21T10:00:05.2Z GET / 200","2026-12-21T10:00:05.9Z GET /a 200"]}""",
            """{"lines":["2026-12-21T10:00:05.9Z GET /a 200","2026-12-21T10:00:07.0Z GET /b 404"]}""",
        ]);
        rig.Api.Tool("get_app_logs", _ => answers.Dequeue());

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("logs", "shop", "-f", "-n", "50", "--grep", "GET"));

        Assert.Equal("2026-12-21T10:00:00.1Z started\n2026-12-21T10:00:05.2Z GET / 200\n2026-12-21T10:00:05.9Z GET /a 200\n2026-12-21T10:00:07.0Z GET /b 404\n",
            rig.Out.Replace("\r\n", "\n"));
        var asked = rig.Api.Requests.Select(r => r.Json!).ToList();
        Assert.Equal(("shop", 50, "GET"), (asked[0]["app"]!.GetValue<string>(), asked[0]["tail"]!.GetValue<int>(), asked[0]["grep"]!.GetValue<string>()));
        Assert.Null(asked[0]["since"]);
        Assert.Equal(("2026-12-21T10:00:05Z", 5000), (asked[1]["since"]!.GetValue<string>(), asked[1]["tail"]!.GetValue<int>()));
        Assert.Equal("2026-12-21T10:00:05Z", asked[2]["since"]!.GetValue<string>());

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("logs", "shop", "--tail", "9000"));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("logs"));
    }

    [Fact]
    public async Task Refusals_end_with_the_exit_code_their_status_means()
    {
        using var rig = new CliRig();
        rig.Api.Tool("get_app_logs", """{"error":"There's no app called nope. list_apps lists them."}""", 404);
        rig.Api.Tool("list_apps", """{"error":"The token reader has Read access, and list_apps needs Read."}""", 403);
        rig.Api.Tool("get_app", """{"error":"Gitberth couldn't answer that."}""", 500);

        Assert.Equal(ExitCodes.NotFound, await rig.RunAsync("logs", "nope"));
        Assert.Contains("There's no app called nope.", rig.Error);
        Assert.Equal(ExitCodes.Access, await rig.RunAsync("ls"));
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("open", "shop"));
    }

    [Fact]
    public async Task Open_opens_the_main_domain_else_the_lan_address_or_the_page()
    {
        using var rig = new CliRig();
        rig.Api.Tool("get_app", s => s.Json!["app"]!.GetValue<string>() == "shop"
            ? """{"name":"shop","address":"http://192.168.1.10:3000","domains":[{"hostname":"www.example.com"},{"hostname":"shop.example.com","main":true}],"page":"http://gitberth.test:8080/apps/gb-shop"}"""
            : """{"name":"worker","address":"192.168.1.10:6379","page":"http://gitberth.test:8080/apps/gb-worker"}""");

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("open", "shop"));
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("open", "shop", "--page"));
        Assert.Equal(["https://shop.example.com", "http://gitberth.test:8080/apps/gb-shop"], rig.Opened);
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("open", "worker"));
        Assert.Contains("worker has no web address to open", rig.Error);

        rig.BrowserWorks = false;
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("open", "shop", "--print"));
        Assert.Equal(2, rig.Opened.Count);
        Assert.EndsWith("https://shop.example.com\n", rig.Out.Replace("\r\n", "\n"));
    }

    private const string Previews = """
        {"app":"shop","previews":[
          {"key":"gb-shop-pr-7","id":31,"branch":"feature/cart","pull_request":7,"deployment_id":40,"can_promote":true},
          {"key":"gb-shop-br-docs","id":32,"branch":"docs","deployment_id":41,"can_promote":false}
        ]}
        """;

    private const string Succeeded = """{"deployment_id":42,"status":"Succeeded","finished":true}""";

    [Theory]
    [InlineData("#7")]
    [InlineData("7")]
    [InlineData("feature/cart")]
    [InlineData("gb-shop-pr-7")]
    [InlineData("40")]
    public async Task Promote_finds_the_preview_by_its_pull_request_branch_key_or_deploy_and_waits(string which)
    {
        using var rig = new CliRig();
        rig.Api.Tool("list_previews", Previews).Tool("promote_preview", Succeeded);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("promote", "shop", which));

        var promoted = rig.Api.To("POST /api/v1/tools/promote_preview").Single().Json!;
        Assert.Equal(("gb-shop-pr-7", true), (promoted["preview"]!.GetValue<string>(), promoted["wait"]!.GetValue<bool>()));
        Assert.Contains("Deploy #42 succeeded. shop runs #7 (feature/cart)'s commit in production now.", rig.Error);
    }

    [Fact]
    public async Task Promote_says_which_previews_there_are_and_a_failed_deploy_fails()
    {
        using var rig = new CliRig();
        rig.Api.Tool("list_previews", Previews)
            .Tool("promote_preview", """{"deployment_id":43,"status":"Failed","finished":true,"error":"The build failed.","log_tail":["step 1","npm ERR! missing script: build"]}""");

        Assert.Equal(ExitCodes.NotFound, await rig.RunAsync("promote", "shop", "nope"));
        Assert.Contains("shop has no preview nope. Its previews: #7 (feature/cart), docs.", rig.Error);
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("promote", "shop", "docs"));
        Assert.Contains("can't be promoted now", rig.Error);
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("promote", "shop", "#7"));
        Assert.Contains("Deploy #43 failed: The build failed.", rig.Error);
        Assert.Contains("  npm ERR! missing script: build", rig.Error);
    }

    [Fact]
    public async Task Rollback_goes_to_the_newest_deploy_it_can_and_asks_first()
    {
        using var rig = new CliRig();
        rig.Api.Tool("get_app", """{"name":"shop","source":"Git"}""")
            .Tool("list_deployments", """{"deployments":[{"id":44,"status":"Succeeded"},{"id":43,"status":"Failed"},{"id":41,"status":"Succeeded","commit":"9f8e7d6","can_roll_back":true}]}""")
            .Tool("rollback_app", Succeeded);

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rollback", "shop"));
        Assert.Contains("gitberth rollback asks first: pass --yes to roll shop back to deploy #41 (9f8e7d6) without asking.", rig.Error);
        Assert.Empty(rig.Api.To("POST /api/v1/tools/rollback_app"));

        rig.Terminal.Interactive = true;
        rig.Terminal.Typed.Enqueue("n");
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("rollback", "shop"));
        Assert.Empty(rig.Api.To("POST /api/v1/tools/rollback_app"));

        rig.Terminal.Typed.Enqueue("y");
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("rollback", "shop"));
        var rolled = rig.Api.To("POST /api/v1/tools/rollback_app").Single().Json!;
        Assert.Equal(("shop", "shop", 41, true), (rolled["app"]!.GetValue<string>(), rolled["confirm"]!.GetValue<string>(), rolled["deployment_id"]!.GetValue<int>(), rolled["wait"]!.GetValue<bool>()));

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("rollback", "shop", "#40", "--yes", "--no-wait"));
        var second = rig.Api.To("POST /api/v1/tools/rollback_app").Last().Json!;
        Assert.Equal((40, false), (second["deployment_id"]!.GetValue<int>(), second["wait"]!.GetValue<bool>()));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rollback", "shop", "latest", "--yes"));
    }

    [Fact]
    public async Task Rollback_of_an_image_app_goes_to_its_image_before_and_takes_no_deploy()
    {
        using var rig = new CliRig();
        rig.Api.Tool("get_app", """{"name":"cache","source":"Registry"}""")
            .Tool("rollback_app", """{"app":"cache","changed":true,"outcome":"Updated","message":"cache runs redis:7.2 again."}""");

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rollback", "cache", "12", "--yes"));
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("rollback", "cache", "--yes"));

        var rolled = rig.Api.To("POST /api/v1/tools/rollback_app").Single().Json!;
        Assert.Null(rolled["deployment_id"]);
        Assert.Contains("cache runs redis:7.2 again.", rig.Error);
    }

    // ---- Deploy ----

    private static string Folder(CliRig rig, string name, params (string Path, string Text)[] files)
    {
        var folder = Path.Combine(rig.Work, name);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return folder;
    }

    private static List<string> Entries(byte[] archive)
    {
        var names = new List<string>();
        using var tar = new TarReader(new GZipStream(new MemoryStream(archive), CompressionMode.Decompress));
        while (tar.GetNextEntry() is { } entry)
            if (entry.EntryType is TarEntryType.RegularFile) names.Add(entry.Name);
        return names.Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task Deploy_puts_a_folder_up_as_a_new_site_and_prints_its_address()
    {
        using var rig = new CliRig();
        Folder(rig, "blog", ("index.html", "<h1>hi</h1>"), ("node_modules/x.js", "x"), (".git/HEAD", "ref"));
        rig.Api.On("POST /api/v1/sites", 200,
            """{"site":{"name":"blog","address":"https://blog.example.net","version":{"id":1}},"created":true,"unchanged":false,"message":"blog is up at https://blog.example.net."}""");

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("deploy", "blog"));

        Assert.Equal("https://blog.example.net\n", rig.Out.Replace("\r\n", "\n"));
        var put = rig.Api.To("POST /api/v1/sites").Single();
        Assert.Equal(("blog.tar.gz", "wait=true", CliRig.Token), (put.FileName, put.Query, put.Token));
        Assert.Equal(["index.html"], Entries(put.File!));
        Assert.Contains("Uploading 1 file (11 B) from", rig.Error);
        Assert.Contains("Left out, as New app's upload leaves them: .git, node_modules.", rig.Error);
        Assert.Contains("Its next version: gitberth deploy --replace blog.example.net", rig.Error);
        // Nothing of the upload is left behind.
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(rig.Dir, "tmp")));
    }

    [Fact]
    public async Task Deploy_replaces_a_site_by_its_address_or_name_and_says_when_sites_have_no_domain()
    {
        using var rig = new CliRig();
        Folder(rig, "site", ("index.html", "v2"));
        rig.Api.On("POST /api/v1/sites", s => s.Query.StartsWith("replace=", StringComparison.Ordinal)
            ? (200, """{"site":{"name":"3fa9","address":"https://3fa9.example.net"},"created":false,"unchanged":false}""")
            : (409, """{"error":"Sites have no domain yet: a person chooses one in Gitberth's Settings › Sites first."}"""));
        rig.Api.On("POST /api/v1/sites/docs", 200, """{"site":{"name":"docs","address":"https://docs.example.org"},"created":true}""");

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("deploy", "site", "--replace", "3fa9.example.net", "--no-wait"));
        Assert.Equal("replace=3fa9.example.net", rig.Api.Requests[^1].Query);
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("deploy", "site", "--name", "docs", "--domain", "example.org"));
        Assert.Equal("domain=example.org&wait=true", rig.Api.Requests[^1].Query);
        Assert.EndsWith("https://docs.example.org\n", rig.Out.Replace("\r\n", "\n"));

        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("deploy", "site"));
        Assert.Contains("Sites have no domain yet: a person chooses one in Gitberth's Settings › Sites first. Or send the folder to an app: gitberth deploy --app <name>.", rig.Error);

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("deploy", "site", "--app", "x", "--name", "y"));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("deploy", "missing"));
    }

    [Fact]
    public async Task Deploy_to_an_app_waits_for_its_deploy_and_prints_its_address_or_fails_with_its_log()
    {
        using var rig = new CliRig();
        Folder(rig, "web", ("package.json", "{}"), ("server.js", "x"));
        var outcomes = new Queue<string>(
        [
            """{"app":"web","key":"gb-web","created":false,"upload":{"name":"web.tar.gz"},"deploy":{"deployment_id":7,"status":"Succeeded","finished":true}}""",
            """{"app":"web","key":"gb-web","created":false,"deploy":{"deployment_id":8,"status":"Failed","finished":true,"error":"The build failed.","log_tail":["npm ERR! oops"]}}""",
        ]);
        rig.Api.On("POST /api/v1/apps/web/upload", _ => (200, outcomes.Dequeue()));
        rig.Api.Tool("get_app", """{"name":"web","address":"http://192.168.1.10:3005","page":"http://gitberth.test:8080/apps/gb-web"}""");

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("deploy", "web", "--app", "web"));
        Assert.Equal("http://192.168.1.10:3005\n", rig.Out.Replace("\r\n", "\n"));
        Assert.Equal(["package.json", "server.js"], Entries(rig.Api.To("POST /api/v1/apps/web/upload").First().File!));
        Assert.Contains("Deploy #7 succeeded.", rig.Error);

        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("deploy", "web", "--app", "web"));
        Assert.Contains("Deploy #8 failed: The build failed.", rig.Error);
        Assert.Contains("  npm ERR! oops", rig.Error);
    }

    // ---- env pull ----

    private const string Env = """
        {"app":"shop","key":"gb-shop","environment":"production","secrets":false,"variables":[
          {"name":"API_URL","value":"https://api.example.com","from":"app"},
          {"name":"STRIPE_KEY","value":null,"secret":true,"from":"app"},
          {"name":"PRIVATE_KEY","value":null,"secret":true,"from":"shared"}
        ]}
        """;

    [Fact]
    public async Task Env_pull_writes_the_plain_values_and_leaves_secrets_to_an_admin_token()
    {
        using var rig = new CliRig();
        rig.Api.WhoAmI("Operate", "ci").On("GET /api/v1/apps/shop/env", 200, Env);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("env", "pull", "--app", "shop"));

        Assert.Equal("environment=production", rig.Api.To("GET /api/v1/apps/shop/env").Single().Query);
        var text = File.ReadAllText(Path.Combine(rig.Work, ".env.local"));
        Assert.Contains("API_URL='https://api.example.com'\n", text);
        Assert.Contains("# STRIPE_KEY is secret: an Admin token pulls its value.\n", text);
        Assert.StartsWith("# shop's variables for production, from Gitberth at http://gitberth.test:8080, pulled by gitberth env pull on 2026-12-21 12:00 UTC.\n", text);
        Assert.Contains("Pulled 1 variable of shop (production) into .env.local.", rig.Error);
        Assert.Contains("Left out 2 secret variables (STRIPE_KEY, PRIVATE_KEY): the token ci has Operate access, and only an Admin token reads secret values.", rig.Error);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(rig.Work, ".env.local")));

        // It's there now: a script has to say it may be replaced.
        Assert.Equal(ExitCodes.Failed, await rig.RunAsync("env", "pull", "--app", "shop"));
        Assert.Contains(".env.local is there already: pass --yes to replace it.", rig.Error);
    }

    [Fact]
    public async Task Env_pull_with_an_admin_token_asks_for_the_secret_values_of_the_environment_asked()
    {
        using var rig = new CliRig();
        rig.Api.WhoAmI("Admin", "owner").On("GET /api/v1/apps/shop/env", s => (200, s.Query.Contains("secrets=true", StringComparison.Ordinal)
            ? """{"app":"shop","environment":"preview","secrets":true,"variables":[{"name":"STRIPE_KEY","value":"sk_test_1","secret":true},{"name":"PEM","value":"a\nb","secret":true}]}"""
            : Env));

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("env", "pull", "dev.env", "--app", "shop", "-e", "preview"));

        Assert.Equal("environment=preview&secrets=true", rig.Api.To("GET /api/v1/apps/shop/env").Single().Query);
        var text = File.ReadAllText(Path.Combine(rig.Work, "dev.env"));
        Assert.Contains("PEM=\"a\\nb\"\nSTRIPE_KEY='sk_test_1'\n", text);

        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("env", "pull", "dev.env", "--app", "shop", "--no-secrets", "--yes"));
        Assert.Equal("environment=production", rig.Api.To("GET /api/v1/apps/shop/env").Last().Query);
        Assert.Contains("as --no-secrets asked.", rig.Error);

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("env", "pull", "--app", "shop", "-e", "development"));
        Assert.Contains("Gitberth has no development environment", rig.Error);
        // One of the app's environments, by its name: asked for as it is.
        Assert.Equal(ExitCodes.Ok, await rig.RunAsync("env", "pull", "staging.env", "--app", "shop", "-e", "staging", "--no-secrets", "--yes"));
        Assert.Equal("environment=staging", rig.Api.To("GET /api/v1/apps/shop/env").Last().Query);
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("env", "pull", "--app", "shop", "-e", "Not One"));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("env", "pull"));
    }
}
