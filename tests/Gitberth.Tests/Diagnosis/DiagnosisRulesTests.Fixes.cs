using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Detection;
using Gitberth.Diagnosis;

namespace Gitberth.Tests.Diagnosis;

// How the same failure is put right for different apps: who builds the image, what the repo decides itself, how the app is run.
public sealed partial class DiagnosisRulesTests
{
    private const string OutOfSync = "npm error `npm ci` can only install packages when your package.json and package-lock.json or npm-shrinkwrap.json are in sync.";

    /// <summary>A deploy whose install failed, after what Gitberth said of the project.</summary>
    private static DiagnosisFacts Installing(string step, string[] said, params string[] output) => Facts(LogText.OfDeploy(
    [
        "12:00:01 ==> Detected Node.js",
        .. said.Select(l => "12:00:01 " + l),
        "12:00:05 ==> Building gitberth/shop:3f9c2a1",
        $"12:00:06 #7 [build 3/6] {step}",
        .. output.Select(l => "12:00:16 #7 9.870 " + l),
        "12:00:18 #7 ERROR: process \"/bin/sh -c x\" did not complete successfully: exit code: 1",
        "12:00:18 ERROR: failed to build: failed to solve: process \"/bin/sh -c x\" did not complete successfully: exit code: 1",
    ]), BuildFailed);

    private static DiagnosisFacts With(DiagnosisFacts facts, params EnvSetting[] env) => facts with { Settings = facts.Settings with { Env = env } };

    // ---- Who builds it ----

    [Theory]
    [InlineData(OutOfSync, "Or have the Dockerfile install with npm install.")]
    [InlineData("npm error code ERESOLVE", "Or have the Dockerfile install with --legacy-peer-deps, which lets them differ.")]
    [InlineData("npm error syscall spawn git", "RUN apk add --no-cache git on Alpine, or RUN apt-get update && apt-get install -y git ca-certificates on Debian and Ubuntu.")]
    [InlineData("You are using Node.js 18.20.4. For Next.js, Node.js version \">=22\" is required.", "Change the version in the Dockerfile's FROM line (node:24-slim), and push.")]
    public void A_dockerfile_of_its_own_is_its_authors_to_change(string line, string how)
    {
        var finding = One(Installing("RUN npm ci", [], line) with { Log = LogText.OfDeploy(["==> Using the repo's Dockerfile", "==> Building x", "#7 [build 3/6] RUN npm ci", "#7 1.0 " + line, "#7 ERROR: process \"x\" did not complete successfully: exit code: 1"]) });

        Assert.Contains(how, finding.How);
        Assert.Null(finding.Fix);
        Assert.Null(finding.Link);
    }

    [Theory]
    [InlineData(RepoWords.VercelInstalls)]
    [InlineData(RepoWords.VercelInstallsAndBuilds)]
    [InlineData(RepoWords.RootInstalls)]
    [InlineData(RepoWords.OthersInstall + "packages/ui, packages/db")]
    public void Where_the_repo_says_how_it_installs_the_setting_would_change_nothing(string said)
    {
        Assert.IsType<FixStep.Install>(Step(One(Installing("RUN npm ci", [], OutOfSync))));
        Assert.Null(One(Installing("RUN npm ci", [said], OutOfSync)).Fix);
        // Nor would the command it has already.
        Assert.Null(One(Installing("RUN npm ci", [], OutOfSync) with { BuildSettings = new BuildSettings { InstallCommand = "npm install" } }).Fix);
    }

    [Fact]
    public void The_repos_own_word_on_its_node_version_wins_over_the_setting()
    {
        const string Old = "You are using Node.js 18.20.4. For Next.js, Node.js version \">=20.9.0\" is required.";

        Assert.Equal(new FixStep.Node("24"), Step(One(Installing("RUN npm run build", ["Node 24 (Gitberth's default)"], Old))));
        var file = One(Installing("RUN npm run build", [RepoWords.Node(18, ".nvmrc: v18.20.4")], Old));
        Assert.Equal(("Write 24 in the repo's .nvmrc, and push.", null), (file.How, file.Fix));
        var engines = One(Installing("RUN npm run build", [RepoWords.Node(18, "engines.node: 18.x")], Old));
        Assert.Equal(("Change node to 24.x in package.json's engines, and push.", null), (engines.How, engines.Fix));
    }

    [Fact]
    public void Railpack_is_told_by_its_own_variables()
    {
        static DiagnosisFacts Railpack(string line) => Installing("RUN npm ci", [], line) with { Log = LogText.OfDeploy(["==> Building with Railpack, as the app's settings say", "==> Building x", "#7 [3/6] npm ci", "#7 1.0 " + line, "#7 ERROR: exit code: 1"]) };

        Assert.Equal(new FixStep.Variable("RAILPACK_NODE_VERSION", "24", BuildTime: true), Step(One(Railpack("Node.js version \">=22\" is required"))));

        const string Git = "npm error syscall spawn git";
        var git = One(Railpack(Git));
        Assert.StartsWith("Set RAILPACK_BUILD_APT_PACKAGES to git ca-certificates on the Environment tab.", git.How);
        Assert.Equal("Environment", git.Link!.Label);
        Assert.Equal(new FixStep.Variable("RAILPACK_BUILD_APT_PACKAGES", "git ca-certificates", BuildTime: true), Step(git));
        // What it asked for before stays; once all of it is there, that isn't what's missing.
        Assert.Equal(new FixStep.Variable("RAILPACK_BUILD_APT_PACKAGES", "ffmpeg git ca-certificates", BuildTime: true), Step(One(With(Railpack(Git), new EnvSetting("RAILPACK_BUILD_APT_PACKAGES", "ffmpeg git", BuildTime: true)))));
        Assert.Null(One(With(Railpack(Git), new EnvSetting("RAILPACK_BUILD_APT_PACKAGES", "ca-certificates git", BuildTime: true))).Fix);

        Assert.Equal(new FixStep.Variable("RAILPACK_BUILD_APT_PACKAGES", "build-essential libpq-dev", BuildTime: true), Step(One(Railpack("Error: pg_config executable not found."))));
    }

    [Fact]
    public void What_an_install_needs_goes_in_the_image_before_it()
    {
        var finding = One(Installing("RUN --mount=type=cache,target=/root/.npm npm ci", [], "npm error path /app/node_modules/better-sqlite3", "npm error gyp ERR! find Python Python is not set from command line or npm configuration"));

        Assert.Equal("better-sqlite3 has to be compiled, and the image has nothing to do it with", finding.Title);
        Assert.Equal(new FixStep.Install("apt-get update && apt-get install -y --no-install-recommends python3 make g++ && npm ci"), Step(finding));
        // More than one command in that step: only a person knows where it goes.
        Assert.Null(One(Installing("RUN cd web && npm ci", [], "npm error syscall spawn git")).Fix);
    }

    [Fact]
    public void An_image_gitberth_picked_itself_isnt_a_line_of_a_dockerfile()
    {
        var finding = One(Unbuilt("node:99-slim: failed to resolve source metadata for docker.io/library/node:99-slim: docker.io/library/node:99-slim: not found"));

        Assert.DoesNotContain("Dockerfile", finding.What + finding.How);
        Assert.Contains("the version the project asks for", finding.What);
    }

    [Fact]
    public void What_the_build_made_is_looked_for_in_the_output_folder()
    {
        var facts = Facts(LogText.OfDeploy(["==> Detected Vite", "==> Building x", "#9 [stage-1 2/3] COPY --from=build /app/dist /srv", "#9 ERROR: failed to calculate checksum of ref a::b: \"/app/dist\": not found",
            "ERROR: failed to build: failed to solve: failed to compute cache key: failed to calculate checksum of ref a::b: \"/app/dist\": not found"]), BuildFailed);

        var finding = One(facts);

        Assert.Equal("The build didn't make /app/dist", finding.Title);
        Assert.Contains("Set the output folder", finding.How);
        Assert.Equal("Build and start", finding.Link!.Label);
    }

    [Fact]
    public void Node_env_for_the_build_leaves_out_what_it_builds_with()
    {
        var facts = Installing("RUN npm run build", [], "> tsc", "sh: 1: tsc: not found");

        Assert.Null(One(facts).Fix);
        var production = One(With(facts, new EnvSetting("NODE_ENV", "production", BuildTime: true)));
        Assert.Contains("the install leaves out devDependencies", production.What);
        Assert.Equal(new FixStep.ToBuild("NODE_ENV", On: false), Step(production));
        // Only the running app has it: that's not it.
        Assert.Null(One(With(facts, new EnvSetting("NODE_ENV", "production"))).Fix);
    }

    [Fact]
    public void Warnings_that_ci_makes_mistakes_of_are_let_through()
    {
        var facts = Installing("RUN npm run build", [], "Treating warnings as errors because process.env.CI = true.", "Most CI servers set it automatically.", "Failed to compile.", "[eslint]", "src/App.js");

        var finding = One(facts);

        Assert.Equal("Its warnings stop the build", finding.Title);
        Assert.Equal(new FixStep.Variable("CI", "false", BuildTime: true), Step(finding));
    }

    [Fact]
    public void Phps_extensions_are_asked_for_in_composer_json_where_gitberth_builds_it()
    {
        const string Line = "- Root composer.json requires PHP extension ext-gd * but it is missing from your system. Install or enable PHP's gd extension.";

        Assert.Equal("Ask for it in composer.json: \"ext-gd\": \"*\" under require.", One(Built(Line)).How);
        Assert.StartsWith("Put RUN docker-php-ext-install gd before the install", One(Built(Line) with { Builder = ImageBuilder.Dockerfile }).How);
    }

    // ---- What the build gets ----

    [Fact]
    public void A_dockerfile_of_its_own_gets_only_what_it_asks_for()
    {
        var facts = Built("Error: SITE_NAME is not set") with { Builder = ImageBuilder.Dockerfile, Settings = new ContainerSettings { Env = [new("SITE_NAME", "Shop", BuildTime: true)] } };

        var finding = One(facts);

        Assert.Equal(("build-args", "Its Dockerfile doesn't take SITE_NAME"), (finding.Id, finding.Title));
        Assert.StartsWith("Put ARG SITE_NAME in the Dockerfile", finding.How);
        Assert.Null(finding.Fix);

        // Not passed yet: that comes first, and the ARG is said with it.
        var unpassed = One(facts with { Settings = new ContainerSettings { Env = [new("SITE_NAME", "Shop")] } });
        Assert.Equal(new FixStep.ToBuild("SITE_NAME"), Step(unpassed));
        Assert.EndsWith("ARG SITE_NAME, before the line that builds.", unpassed.How);
    }

    [Theory]
    [InlineData("Error: STRIPE_KEY is not set", true)]
    [InlineData("Error: JWT_SECRET is not set", true)]
    [InlineData("Error: STRIPE_KEY is not set", false)]
    [InlineData("Error: JWT_SECRET is not set", false)]
    public void What_a_build_asks_for_is_saved_for_the_build_too(string line, bool building)
    {
        var step = Step(One(building ? Built(line) : Facts(Started(line))));

        Assert.Equal(building, step switch { FixStep.Ask a => a.BuildTime, FixStep.Secret s => s.BuildTime, _ => throw new InvalidOperationException(step.ToString()) });
    }

    [Fact]
    public void Who_sets_it_by_hand_is_told_the_build_needs_it_too()
    {
        var asked = One(Built("Error: SITE_NAME is not set"));
        Assert.Equal(("Its build stops until this is set: SITE_NAME.", "Only you know its value. Type it here, or on the Environment tab with Pass to the build on."), (asked.What, asked.How));
        Assert.Equal("Gitberth saves it on the Environment tab for the app and its build, then builds and deploys shop again.", asked.Fix!.Does);
        // The running app's own needs nothing more.
        var app = One(Facts(Started("Error: SITE_NAME is not set")));
        Assert.Equal(("It stops until this is set: SITE_NAME.", "Only you know its value. Type it here, or on the Environment tab."), (app.What, app.How));

        Assert.Equal("Set it to a long random value on the Environment tab with Pass to the build on.", One(Built("Error: JWT_SECRET is not set")).How);
        Assert.Equal("Set APP_URL to https://shop.example.net on the Environment tab with Pass to the build on.", One(Built("Error: APP_URL is not set") with { Domain = "shop.example.net" }).How);
        Assert.EndsWith(" The build needs it too: turn on Pass to the build for DATABASE_URL.", One(Built("Error: DATABASE_URL is not set")).How);

        // A Dockerfile of its own takes only what it asks for.
        foreach (var key in new[] { "SITE_NAME", "JWT_SECRET", "DATABASE_URL" })
            Assert.EndsWith($" The Dockerfile has to ask for it too: ARG {key}, before the line that builds.", One(Built($"Error: {key} is not set") with { Builder = ImageBuilder.Dockerfile }).How);
    }

    [Fact]
    public void A_name_that_goes_into_the_page_is_the_builds_whenever_its_asked_for() =>
        Assert.True(Assert.IsType<FixStep.Ask>(Step(One(Facts(Started("Error: NEXT_PUBLIC_MAPS_KEY is not set"))))).BuildTime);

    [Fact]
    public void A_database_the_build_needs_is_passed_to_it()
    {
        var finding = One(Built("error: Environment variable not found: DATABASE_URL."));

        Assert.Equal<FixStep>([new FixStep.Database(DatabaseKind.Postgres, "DATABASE_URL"), new FixStep.ToBuild("DATABASE_URL")], finding.Fix!.Steps);
        Assert.Contains("for the app and its build", finding.Fix.Does);
    }

    [Theory]
    [InlineData("Database is uninitialized and password option is not specified", "    You need to specify one of the following as an environment variable:", "    - MYSQL_ROOT_PASSWORD", "MYSQL_ROOT_PASSWORD")]
    [InlineData("Database is uninitialized and password option is not specified", "    You need to specify one of MARIADB_ROOT_PASSWORD, MARIADB_ROOT_PASSWORD_HASH", "", "MARIADB_ROOT_PASSWORD")]
    public void A_databases_own_password_is_made_up(string line, string next, string last, string key)
    {
        var finding = One(Facts(Started("2026-12-28 21:47:07+00:00 [ERROR] [Entrypoint]: " + line, next, last)) with { Builds = false });

        Assert.Equal(new FixStep.Secret(key), Step(finding));
        Assert.Contains("the password the database gets the first time it starts", finding.What);
    }

    // ---- A read-only container ----

    [Fact]
    public void A_read_only_container_gets_a_volume_or_is_opened()
    {
        static DiagnosisFacts Sealed(string path) => Facts(Started($"Error: EROFS: read-only file system, open '{path}'")) with { Settings = new ContainerSettings { ReadOnlyRootfs = true } };

        var data = One(Sealed("/data/app.json"));
        Assert.Contains("the rest of its container is read-only (Read-only root is on)", data.What);
        Assert.Equal(new FixStep.Volume("data", "/data"), Step(data));

        // Next to its code no volume can go.
        var app = One(Sealed("/app/cache.json"));
        Assert.Equal(("readonly:/", "Its container is read-only"), (app.Id, app.Title));
        Assert.Equal(new FixStep.WritableRoot(), Step(app));
        Assert.Equal("Advanced", app.Link!.Label);
    }

    // ---- What only a shell says ----

    [Theory]
    [InlineData("bash: line 1: /data/out.txt: Permission denied", 1, "folder:/data")]
    [InlineData("sh: 1: /app/run: Permission denied", 126, "not-executable")]
    [InlineData("sh: 1: ./run: Permission denied", 2, "not-executable")]
    public void A_shell_that_may_not_write_a_file_isnt_one_that_may_not_run_it(string line, int code, string id) =>
        Assert.Equal(id, One(Facts(Started(line), $"The new container exited (code {code}).")).Id);

    // ---- Other services ----

    [Fact]
    public void A_database_that_doesnt_encrypt_isnt_asked_to()
    {
        const string Line = "Error: The server does not support SSL connections";

        var asks = One(Facts(Started(Line), env: [new("DATABASE_URL", "postgres://shop:pw@gb-db:5432/shop?sslmode=require&x=1", Secret: true)]));
        Assert.Equal("Take sslmode=require out of DATABASE_URL (Environment).", asks.How);
        Assert.Equal(new FixStep.Variable("DATABASE_URL", "postgres://shop:pw@gb-db:5432/shop?sslmode=disable&x=1"), Step(asks));
        Assert.DoesNotContain("pw@", asks.What + asks.How + asks.Fix!.Does);

        Assert.Null(One(Facts(Started(Line))).Fix);
    }

    [Theory]
    [InlineData("FATAL:  database \"shop\" does not exist")]
    [InlineData("ERROR 1049 (42000): Unknown database 'shop'")]
    public void A_database_the_server_doesnt_have_is_named(string line)
    {
        var finding = One(Facts(Started(line), env: [new("SHOP_DB", "postgres://a:b@gb-db/shop", Secret: true)]));

        Assert.Equal("Its database server has no database called shop", finding.Title);
        Assert.Contains("in SHOP_DB (Environment)", finding.How);
    }

    [Theory]
    [InlineData("shop.example.net", "https://shop.example.net")]
    [InlineData("shop.example.net/api", "https://shop.example.net/api")]
    [InlineData("the shop", null)]
    public void Half_an_address_is_made_whole(string value, string? whole)
    {
        var facts = Facts(Started("TypeError: Invalid URL", "  code: 'ERR_INVALID_URL',", $"  input: '{value}'"), env: [new("NAME", "x"), new("API_BASE", value)]);

        var finding = One(facts);

        Assert.Equal("API_BASE isn't a whole address", finding.Title);
        Assert.Equal(whole is null ? null : new FixStep.Variable("API_BASE", whole), finding.Fix?.Steps[0]);
        // What it's set to may be a secret, and anyone who sees the app reads this.
        Assert.DoesNotContain(value, finding.What + finding.How + finding.Fix?.Does);
        // The log doesn't say which: a setting that should hold one, and doesn't.
        Assert.Equal("address:SITE_URL", One(Facts(Started("TypeError: Invalid URL"), env: [new("NAME", "x"), new("SITE_URL", value)])).Id);
        Assert.Equal("address", One(Facts(Started("TypeError: Invalid URL", "  input: 'undefined'"), env: [new("SITE_URL", value)])).Id);
    }

    [Fact]
    public void What_doesnt_answer_is_named_with_the_setting_its_in()
    {
        var finding = One(Facts(Started("Error: connect ECONNREFUSED 127.0.0.1:9200"), env: [new("SEARCH_URL", "http://localhost:9200")]));

        Assert.Equal("Nothing answers at 127.0.0.1:9200", finding.Title);
        Assert.Contains("(SEARCH_URL says so)", finding.What);
        Assert.Contains("localhost is the container itself", finding.What);
        Assert.StartsWith("Put the right address in SEARCH_URL (Environment).", finding.How);
    }

    [Fact]
    public void Nginx_has_the_name_in_a_file_of_its_own()
    {
        var finding = One(Facts(Started("nginx: [emerg] host not found in upstream \"api:3000\" in /etc/nginx/conf.d/default.conf:4")));

        Assert.Equal("It can't find api", finding.Title);
        Assert.StartsWith("Put the right address in /etc/nginx/conf.d/default.conf:4. ", finding.How);
        Assert.Null(finding.Link);
    }

    // ---- Ports ----

    [Fact]
    public void A_port_only_root_may_use_moves_up_when_the_app_is_told_its_port()
    {
        const string Line = "Error: listen EACCES: permission denied 0.0.0.0:80";

        Assert.Equal(new FixStep.WebPort(8080), Step(One(Facts(Ran("-e PORT=80", Line)) with { WebPort = 80 })));
        // It has the port in its code: only its author can change it.
        Assert.Null(One(Facts(Ran("-e PORT=3000", Line)) with { WebPort = 3000 }).Fix);
    }

    [Fact]
    public void On_the_servers_own_network_its_the_server_that_has_the_port()
    {
        var facts = Facts(Started("Error: listen EADDRINUSE: address already in use :::3000"));

        Assert.Equal("Port 3000 is taken inside its container", One(facts).Title);
        Assert.Equal("Port 3000 is taken on the server", One(facts with { Settings = new ContainerSettings { NetworkMode = "host" } }).Title);
    }

    [Theory]
    [InlineData("django.core.exceptions.DisallowedHost: Invalid HTTP_HOST header: '172.18.0.5:8080'. You may need to add '172.18.0.5' to ALLOWED_HOSTS.", "Add 172.18.0.5 to ALLOWED_HOSTS in Django's settings")]
    [InlineData("[ActionDispatch::HostAuthorization::DefaultResponseApp] Blocked hosts: 172.18.0.5:8080", "Add 172.18.0.5 to config.hosts in Rails' settings")]
    public void A_framework_that_answers_only_to_its_own_names_is_told_one_more(string line, string how)
    {
        var finding = One(Facts(Started(line), "Health check failed for http://172.18.0.5:8080/: HTTP 400"));

        Assert.Equal("It doesn't answer to 172.18.0.5:8080", finding.Title);
        Assert.StartsWith(how, finding.How);
    }

    // ---- The release command ----

    [Fact]
    public void A_release_command_that_failed_is_said_to_be_it()
    {
        static DiagnosisFacts Released(params string[] output) => Facts(LogText.OfDeploy(["12:00:05 ==> Building x", "12:00:39 ==> Running the release command: npm run migrate", .. output.Select(l => "12:00:39 " + l)]),
            "The release command failed (exit code 1), so shop keeps running its current version. Its output is in the log above.");

        var unknown = One(Released("> migrate", "Error: something odd"));
        Assert.Equal(("release", "Error: something odd", "Release command"), (unknown.Id, unknown.Line, unknown.Link!.Label));
        Assert.Equal("Deploy again", unknown.Fix!.Label);

        var missing = One(Released("sh: 1: prisma: not found"));
        Assert.Equal("Its release command runs prisma, and the image doesn't have it.", missing.What);
        Assert.Contains("correct the release command (Settings › Release command)", missing.How);
    }

    // ---- Then and now ----

    [Fact]
    public void What_a_later_deploy_has_needs_nothing_more()
    {
        var volume = Facts(Started("Error: EACCES: permission denied, mkdir '/data/x'")) with { Settings = new ContainerSettings { Mounts = [new(MountKind.Volume, "gb-shop-data", "/data")] } };
        Assert.Equal(("It had no volume there. It has one now, and it hasn't been deployed with it yet.", "Deploy it again."), (One(volume).What, One(volume).How));
        Assert.Equal(("It had no volume there. It has one now.", "There's nothing left to do about it: the deploys after this one have it."), (One(volume with { Past = true }).What, One(volume with { Past = true }).How));

        var setting = Facts(Started("Error: STRIPE_KEY is not set"), env: [new("STRIPE_KEY", "sk_1")]) with { Past = true };
        Assert.Equal("STRIPE_KEY wasn't set. It is now.", One(setting).What);
    }

    // ---- How the app is run ----

    [Fact]
    public void A_container_gitberth_doesnt_deploy_is_started_again()
    {
        var finding = One(Facts(Started("Error: EACCES: permission denied, mkdir '/data/x'")) with { Builds = false, Deploys = false });

        Assert.Equal("Gitberth adds a volume at /data/x, then starts shop again with it.", finding.Fix!.Does);
        Assert.Equal("Add a volume at /data/x (Settings › Volumes) and start it again. A volume also keeps the files when its container is made again.", finding.How);
    }

    [Theory]
    [InlineData("src/index.ts(1,7): error TS2322: Type 'string' is not assignable to type 'number'.", "Correct it and upload the folder again.")]
    [InlineData("Module not found: Can't resolve './Header'", "Check that the file is in the folder, and that its name has the same capital letters in the import. Then upload the folder again.")]
    [InlineData("Module not found: Can't resolve 'zod'", "Add zod to package.json (npm install zod), update the lock file, and upload the folder again.")]
    [InlineData("Could not locate Gemfile", "If the app is in a subfolder of what you uploaded, set it (Settings › Source).")]
    [InlineData("/bin/sh: ./build.sh: Permission denied", "Have the build run it with sh: sh ./build.sh.")]
    public void An_uploaded_app_has_no_repo_to_push_to(string line, string how) => Assert.Equal(how, One(Built(line) with { Uploaded = true }).How);

    // ---- The line that says it ----

    [Theory]
    [InlineData("TypeError: a is undefined", "/app/a.js:2", "failed.to.load();", "^", "TypeError: a is undefined", "Node.js v22.24.0")]
    [InlineData("django.core.exceptions.ImproperlyConfigured: no engine", "Traceback (most recent call last):", "  File \"/app/a.py\", line 1, in <module>", "    raise error", "django.core.exceptions.ImproperlyConfigured: no engine")]
    [InlineData("Error: shop@1.0.0 can't start", "npm error code 1", "npm error path /app", "npm error command failed", "Error: shop@1.0.0 can't start")]
    public void The_error_itself_is_quoted_and_not_whats_around_it(string line, params string[] output)
    {
        var finding = One(Facts(Started(output)));

        Assert.Equal(("log", line), (finding.Id, finding.Line));
    }
}
