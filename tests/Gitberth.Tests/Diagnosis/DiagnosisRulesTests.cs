using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Detection;
using Gitberth.Diagnosis;
using Gitberth.Network;

namespace Gitberth.Tests.Diagnosis;

/// <summary>What the rules say about a log: each failure Gitberth knows, on the lines the tools and frameworks really write.</summary>
public sealed partial class DiagnosisRulesTests
{
    // ---- What a deploy's log looks like ----

    /// <summary>A deploy that built its image and whose new container then wrote this.</summary>
    private static LogText Started(params string[] output) => LogText.OfDeploy(
    [
        "12:00:01 ==> Cloning https://github.com/acme/shop (main)",
        "12:00:05 ==> Building gitberth/shop:3f9c2a1",
        "12:00:06 #7 [build 3/5] RUN npm ci",
        "12:00:40 ==> Starting the new container",
        "12:00:40 docker run -d --name gb-shop \\",
        "12:00:40   -e PORT=8080 \\",
        "12:00:40   gitberth/shop:3f9c2a1",
        "12:00:41 ==> Checking that it stays up for 15 seconds…",
        "12:00:44 ==> Last output from the new container:",
        .. output.Select(l => "12:00:44   " + l),
        "12:00:45 ==> Starting the previous container again",
    ]);

    /// <summary>A deploy whose build wrote this, and stopped: as BuildKit writes it, with a step before it that went well.</summary>
    private static LogText Building(params string[] output) => LogText.OfDeploy(
    [
        "12:00:01 ==> Cloning https://github.com/acme/shop (main)",
        "12:00:05 ==> Building gitberth/shop:3f9c2a1",
        "12:00:05 #0 building with \"default\" instance using docker driver",
        "12:00:05 #1 [internal] load build definition from Dockerfile",
        "12:00:06 #7 [build 3/6] RUN npm ci",
        "12:00:16 #7 9.870 npm error code ERESOLVE",
        "12:00:16 #7 DONE 10.1s",
        "12:00:16 #8 [build 4/6] RUN npm run build",
        .. output.Select(l => "12:00:18 #8 1.234 " + l),
        "12:00:18 #8 ERROR: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1",
        "12:00:18 ------",
        "12:00:18  > [build 4/6] RUN npm run build:",
        .. output.Select(l => "12:00:18 1.234 " + l),
        "12:00:18 ------",
        "12:00:18 Dockerfile:9",
        "12:00:18 --------------------",
        "12:00:18    9 | >>> RUN npm run build || echo \"it failed\"",
        "12:00:18 --------------------",
        "12:00:18 ERROR: failed to build: failed to solve: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1",
    ]);

    /// <summary>A build that BuildKit itself stopped, with its last words.</summary>
    private static DiagnosisFacts Unbuilt(string last) => Facts(LogText.OfDeploy(
    [
        "12:00:05 ==> Building gitberth/shop:3f9c2a1",
        "12:00:05 #1 [internal] load build definition from Dockerfile",
        "12:00:05 Dockerfile:5",
        "12:00:05 --------------------",
        "12:00:05    5 | >>> COPY dist /app",
        "12:00:05 --------------------",
        "12:00:05 ERROR: failed to build: failed to solve: " + last,
    ]), BuildFailed);

    private const string Exited = "The new container exited (code 1).";
    private const string BuildFailed = "The image build failed; the log above shows why. The running container wasn't touched.";

    private static DiagnosisFacts Facts(LogText log, string? error = Exited, params EnvSetting[] env) => new()
    {
        Name = "shop", Key = "gb-shop", Log = log, Error = error, Failed = true, WebPort = 8080, VolumePrefix = "gb-shop-",
        Settings = new ContainerSettings { Env = env },
    };

    private static DiagnosisFacts Built(params string[] output) => Facts(Building(output), BuildFailed);

    private static Finding One(DiagnosisFacts facts) => Assert.Single(DiagnosisRules.Find(facts));

    private static FixStep Step(Finding finding) => Assert.Single(finding.Fix!.Steps);

    // ---- Folders ----

    [Fact]
    public void An_app_whose_settings_keep_files_where_it_has_no_volume_gets_one()
    {
        // .NET, in an image that runs as its own user: the crash that started all this.
        var facts = Facts(Started(
                "Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.",
                " ---> System.IO.IOException: Permission denied",
                "   --- End of inner exception stack trace ---",
                "   at System.IO.FileSystem.CreateDirectory(String fullPath, UnixFileMode unixCreateMode)"),
            "The new container exited (code 139).",
            new("Files__Folder", "/data/files"), new("Email__FolderPath", "/data/emails"), new("Database__ConnectionString", "Data Source=/data/shop.db", Secret: true));

        var finding = One(facts);

        Assert.Equal("folder:/data", finding.Id);
        Assert.Equal(FindingLevel.Problem, finding.Level);
        Assert.Equal("It can't write to /data", finding.Title);
        Assert.Equal("Its settings keep files there (Files__Folder, Email__FolderPath and Database__ConnectionString), but shop has no volume at /data, "
            + "and its program isn't allowed to write there inside the container.", finding.What);
        Assert.Contains("Add a volume at /data", finding.How);
        Assert.Equal("Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.", finding.Line);
        Assert.Equal(new FixStep.Volume("data", "/data"), Step(finding));
        Assert.Equal("Gitberth adds the volume data at /data, then builds and deploys shop again.", finding.Fix!.Does);
        Assert.Equal(new FindingLink("Volumes", "apps/gb-shop/settings#sec-volumes"), finding.Link);
    }

    [Theory]
    [InlineData("Error: EACCES: permission denied, mkdir '/data/uploads'", "/data/uploads", "uploads")]
    [InlineData("PermissionError: [Errno 13] Permission denied: '/var/lib/shop/media'", "/var/lib/shop/media", "media")]
    [InlineData("panic: open /data/shop.db: permission denied", "/data", "data")]
    [InlineData("mkdir: can't create directory '/config/cache': Permission denied", "/config/cache", "cache")]
    [InlineData("java.nio.file.AccessDeniedException: /storage/index", "/storage/index", "index")]
    [InlineData("Permission denied @ dir_s_mkdir - /uploads", "/uploads", "uploads")]
    public void Each_languages_refusal_names_the_folder_that_needs_a_volume(string line, string folder, string volume)
    {
        var finding = One(Facts(Started(line)));

        Assert.Equal($"It can't write to {folder}", finding.Title);
        Assert.Equal(new FixStep.Volume(volume, folder), Step(finding));
    }

    [Fact]
    public void A_new_volumes_name_is_one_the_app_doesnt_have()
    {
        var facts = Facts(Started("Error: EACCES: permission denied, open '/srv/shop/data/x.json'")) with
        {
            Settings = new ContainerSettings { Mounts = [new(MountKind.Volume, "gb-shop-data", "/other")] },
        };

        Assert.Equal(new FixStep.Volume("data-2", "/srv/shop/data"), Step(One(facts)));
    }

    [Fact]
    public void A_file_next_to_the_code_moves_to_a_volume_with_the_setting_that_names_it()
    {
        var facts = Facts(Started("Error: EACCES: permission denied, open '/app/shop.db'"), env: [new("DATABASE_FILE", "./shop.db")]);

        var finding = One(facts);

        Assert.Equal("It can't write next to its own code", finding.Title);
        Assert.Equal<FixStep>([new FixStep.Volume("data", "/data"), new FixStep.Variable("DATABASE_FILE", "/data/shop.db")], finding.Fix!.Steps);
    }

    [Fact]
    public void Next_to_the_code_without_a_setting_only_a_person_can_move_it()
    {
        var finding = One(Facts(Started("Error: EACCES: permission denied, open '/app/server.log'")));

        Assert.Equal("It can't write next to its own code", finding.Title);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void A_folder_of_the_systems_needs_another_user()
    {
        var finding = One(Facts(Started("nginx: [emerg] mkdir() \"/var/cache/nginx/client_temp\" failed", "mkdir: cannot create directory '/var/cache/nginx': Permission denied")));

        Assert.Equal("It can't write to /var/cache/nginx", finding.Title);
        Assert.Contains("User: 0", finding.How);
        Assert.Null(finding.Fix);
    }

    [Theory]
    [InlineData(false, "Error: EROFS: read-only file system, open '/data/a.json'", "readonly:/data")]
    [InlineData(true, "Error: EACCES: permission denied, open '/data/a.json'", "readonly:/data")]
    [InlineData(false, "Error: EACCES: permission denied, open '/data/a.json'", "volume:/data")]
    public void A_volume_thats_there_is_made_writable_or_given_to_its_user(bool readOnly, string line, string id)
    {
        var facts = Facts(Ran("-v gb-shop-data:/data" + (readOnly ? ":ro" : ""), line)) with
        {
            Settings = new ContainerSettings { Mounts = [new(MountKind.Volume, "gb-shop-data", "/data", readOnly)] },
        };

        var finding = One(facts);

        Assert.Equal(id, finding.Id);
        Assert.Equal(id.StartsWith('r') ? new FixStep.Writable("/data") : new FixStep.OwnVolume("/data"), Step(finding));
        // An app's volume on another server isn't this one's to give.
        if (!id.StartsWith('r')) Assert.Null(One(facts with { OnServer = true }).Fix);
    }

    [Fact]
    public void A_folder_of_the_servers_is_given_to_the_user_on_the_server()
    {
        var facts = Facts(Ran("-v /srv/shop:/data", "Error: EACCES: permission denied, open '/data/a.json'")) with
        {
            Settings = new ContainerSettings { Mounts = [new(MountKind.Bind, "/srv/shop", "/data")] },
        };

        var finding = One(facts);

        Assert.Equal("It can't write to the server's folder /srv/shop", finding.Title);
        Assert.Contains("sudo chown -R", finding.How);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void A_volume_added_since_only_needs_a_deploy()
    {
        var facts = Facts(Started("Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.")) with
        {
            Settings = new ContainerSettings { Mounts = [new(MountKind.Volume, "gb-shop-data", "/data")] },
        };

        var finding = One(facts);

        Assert.Equal("It couldn't write to /data", finding.Title);
        Assert.Equal("Deploy again", finding.Fix!.Label);
        Assert.Empty(finding.Fix.Steps);
    }

    [Fact]
    public void Sqlite_says_it_cant_open_its_file_and_the_settings_say_where_it_is()
    {
        var line = "Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 14: 'unable to open database file'.";

        var finding = One(Facts(Started(line), env: [new("ConnectionStrings__Default", "Data Source=/data/shop.db;Cache=Shared")]));
        Assert.Equal("folder:/data", finding.Id);
        Assert.Equal(new FixStep.Volume("data", "/data"), Step(finding));

        // Nothing says where: only a person knows.
        var unknown = One(Facts(Started(line)));
        Assert.Equal("folder:sqlite", unknown.Id);
        Assert.Null(unknown.Fix);
    }

    /// <summary>A deploy whose container was started with these arguments, and then wrote this.</summary>
    private static LogText Ran(string arguments, params string[] output) => LogText.OfDeploy(
    [
        "12:00:40 ==> Starting the new container",
        $"12:00:40 docker run -d --name gb-shop {arguments} gitberth/shop:3f9c2a1",
        "12:00:44 ==> Last output from the new container:",
        .. output.Select(l => "12:00:44   " + l),
    ]);

    // ---- Settings ----

    [Fact]
    public void Dotnets_checked_options_are_asked_for_by_their_section_and_name()
    {
        var finding = One(Facts(Started(
            "Unhandled exception. System.AggregateException: One or more errors occurred. (DataAnnotation validation failed for 'DatabaseOptions' members: 'ConnectionString' with the error: "
            + "'The ConnectionString field is required.'.) (DataAnnotation validation failed for 'StripeOptions' members: 'SecretKey' with the error: 'The SecretKey field is required.'.)")));

        Assert.Equal("settings", finding.Id);
        Assert.Equal("It needs 2 settings it doesn't have", finding.Title);
        Assert.Contains("Database__ConnectionString and Stripe__SecretKey", finding.What);
        Assert.Contains("the names are the ones .NET apps usually use", finding.What);
        Assert.Equal("Save and deploy", finding.Fix!.Label);
        Assert.Equal(["Database__ConnectionString", "Stripe__SecretKey"], finding.Fix.Asks.Select(a => a.Key));
        // Typed as a password is.
        Assert.All(finding.Fix.Asks, a => Assert.True(a.Hidden));
    }

    [Theory]
    [InlineData("System.InvalidOperationException: Email:Host is missing. It is needed for Email:Sender smtp.", "Email__Host")]
    [InlineData("KeyError: 'MAILGUN_DOMAIN'", "MAILGUN_DOMAIN")]
    [InlineData("Error: STRIPE_API_KEY is not set", "STRIPE_API_KEY")]
    [InlineData("Error: Missing required environment variable: OPENAI_API_KEY", "OPENAI_API_KEY")]
    [InlineData("thread 'main' panicked at src/main.rs:12: Environment variable not found: SMTP_HOST", "SMTP_HOST")]
    [InlineData("decouple.UndefinedValueError: AWS_BUCKET not found. Declare it as envvar or define a default value.", "AWS_BUCKET")]
    [InlineData("java.lang.IllegalArgumentException: Could not resolve placeholder 'MAIL_FROM' in value \"${MAIL_FROM}\"", "MAIL_FROM")]
    [InlineData("  RESEND_API_KEY: [ 'Required' ]", "RESEND_API_KEY")]
    [InlineData("Error: process.env.CMS_TOKEN is not defined", "CMS_TOKEN")]
    public void A_setting_only_its_owner_knows_is_asked_for(string line, string key)
    {
        var finding = One(Facts(Started(line)));

        Assert.Equal($"It needs {key}", finding.Title);
        Assert.Equal(key, Assert.Single(finding.Fix!.Asks).Key);
    }

    [Theory]
    [InlineData("Error: Missing required environment variables: STRIPE_API_KEY, MAIL_FROM and CMS_TOKEN")]
    [InlineData("Error: Missing required environment variables:", "  - STRIPE_API_KEY", "  - MAIL_FROM (who emails come from)", "  - CMS_TOKEN", "Set them and start again.")]
    [InlineData("❌ Invalid environment variables: {", "  STRIPE_API_KEY: [ 'Required' ],", "  MAIL_FROM: [ 'Required' ],", "  CMS_TOKEN: [ 'Required' ]", "}")]
    public void Every_setting_a_list_names_is_asked_for(params string[] output)
    {
        var finding = One(Facts(Started(output)));

        Assert.Equal("It needs 3 settings it doesn't have", finding.Title);
        Assert.Equal(["STRIPE_API_KEY", "MAIL_FROM", "CMS_TOKEN"], finding.Fix!.Asks.Select(a => a.Key));
    }

    [Theory]
    [InlineData("[auth][error] MissingSecret: Please define a `secret`. Read more at https://errors.authjs.dev#missingsecret", "AUTH_SECRET", SecretShape.Hex)]
    [InlineData("ArgumentError: Missing `secret_key_base` for 'production' environment, set this string with `bin/rails credentials:edit`", "SECRET_KEY_BASE", SecretShape.LongHex)]
    [InlineData("KeyError: 'DJANGO_SECRET_KEY'", "DJANGO_SECRET_KEY", SecretShape.Hex)]
    [InlineData("Error: JWT_SECRET must be set", "JWT_SECRET", SecretShape.Hex)]
    public void A_secret_thats_only_its_own_is_made_up(string line, string key, SecretShape shape)
    {
        var finding = One(Facts(Started(line)));

        Assert.Equal("secrets", finding.Id);
        Assert.Equal($"It has no {key}", finding.Title);
        Assert.Equal(new FixStep.Secret(key, shape), Step(finding));
        Assert.Empty(finding.Fix!.Asks);
    }

    [Fact]
    public void Laravels_key_has_a_shape_of_its_own() =>
        Assert.Equal(new FixStep.Secret("APP_KEY", SecretShape.Laravel),
            Step(One(Facts(Started("production.ERROR: No application encryption key has been specified.")) with { Kind = ProjectKind.Php })));

    [Fact]
    public void Its_own_address_is_its_main_domain()
    {
        var facts = Facts(Started("Error: APP_URL is not set"));

        Assert.Equal(new FixStep.Variable("APP_URL", "https://shop.example.net"), Step(One(facts with { Domain = "shop.example.net" })));
        // Without a domain, nobody but its owner knows it.
        Assert.Equal("APP_URL", Assert.Single(One(facts).Fix!.Asks).Key);
    }

    [Theory]
    [InlineData("error: Environment variable not found: DATABASE_URL.", "DATABASE_URL", DatabaseKind.Postgres)]
    [InlineData("Error: MONGODB_URI is not defined", "MONGODB_URI", DatabaseKind.MongoDb)]
    [InlineData("Error: REDIS_URL is required", "REDIS_URL", DatabaseKind.Redis)]
    [InlineData("KeyError: 'MYSQL_URL'", "MYSQL_URL", DatabaseKind.MySql)]
    public void An_app_without_its_database_gets_one(string line, string variable, DatabaseKind kind)
    {
        var finding = One(Facts(Started(line)));

        Assert.Equal("It has no database", finding.Title);
        Assert.Equal(new FixStep.Database(kind, variable), Step(finding));
    }

    [Fact]
    public void What_only_the_running_app_had_is_passed_to_the_build()
    {
        var facts = Built("Error: Environment variable not found: DATABASE_URL.") with
        {
            Settings = new ContainerSettings { Env = [new("DATABASE_URL", "postgres://shop@postgres:5432/shop", Secret: true)] },
        };

        var finding = One(facts);

        Assert.Equal("The build doesn't get DATABASE_URL", finding.Title);
        Assert.Equal(new FixStep.ToBuild("DATABASE_URL"), Step(finding));
        Assert.DoesNotContain("postgres://", finding.ToString());
    }

    [Fact]
    public void A_setting_made_since_only_needs_a_deploy()
    {
        var finding = One(Facts(Started("Error: STRIPE_API_KEY is not set"), env: [new("STRIPE_API_KEY", "sk_live_1", Secret: true)]));

        Assert.Equal("It was missing STRIPE_API_KEY", finding.Title);
        Assert.Empty(finding.Fix!.Steps);
    }

    // ---- Values left as the example has them ----

    [Fact]
    public void An_example_address_is_said_and_becomes_its_domain()
    {
        var facts = new DiagnosisFacts { Name = "shop", Key = "gb-shop", Settings = new ContainerSettings { Env = [new("FrontEnd__PublicUrl", "https://your-address")] } };

        var alone = One(facts);
        Assert.Equal(FindingLevel.Advice, alone.Level);
        Assert.Equal("FrontEnd__PublicUrl isn't its real address", alone.Title);
        Assert.Null(alone.Fix);

        Assert.Equal(new FixStep.Variable("FrontEnd__PublicUrl", "https://shop.example.net"), Step(One(facts with { Domain = "shop.example.net" })));
    }

    [Fact]
    public void Its_real_domain_may_look_like_an_examples()
    {
        var facts = new DiagnosisFacts { Name = "shop", Key = "gb-shop", Settings = new ContainerSettings { Env = [new("APP_URL", "https://www.yourtrips.test")] } };

        Assert.Equal("address:APP_URL", One(facts with { Domain = "shop.test" }).Id);
        Assert.Empty(DiagnosisRules.Find(facts with { Domain = "yourtrips.test" }));
    }

    [Theory]
    [InlineData("JWT_SECRET", "changeme", true)]
    [InlineData("SMTP_PASSWORD", "your-password", false)]
    [InlineData("STRIPE_KEY", "<your key>", false)]
    [InlineData("API_TOKEN", "xxx", false)]
    [InlineData("SESSION_SECRET", "change_this_to_a_long_random_string", true)]
    [InlineData("STRIPE_KEY", "REPLACE_WITH_YOUR_KEY", false)]
    public void An_examples_value_is_replaced_or_asked_for_and_never_shown(string key, string value, bool made)
    {
        var finding = One(new DiagnosisFacts { Name = "shop", Key = "gb-shop", Settings = new ContainerSettings { Env = [new(key, value)] } });

        Assert.Equal($"{key} still has its example value", finding.Title);
        Assert.IsType(made ? typeof(FixStep.Secret) : typeof(FixStep.Ask), Step(finding));
        Assert.DoesNotContain(value, finding.What);
    }

    [Theory]
    // "Todo" alone is a placeholder, and a name an app may well have has more to it.
    [InlineData("APP_NAME", "Todo list")]
    [InlineData("CURRENCY", "XXL")]
    [InlineData("DOCS_URL", "https://example.net.evil.test")]
    [InlineData("APP_URL", "https://shop.example-store.net")]
    [InlineData("API_URL", "http://localhost:3000")]
    [InlineData("GREETING", "your order is ready!")]
    public void A_real_value_is_left_alone(string key, string value) =>
        Assert.Empty(DiagnosisRules.Find(new DiagnosisFacts { Name = "shop", Key = "gb-shop", Settings = new ContainerSettings { Env = [new(key, value)] } }));

    [Fact]
    public void The_images_own_and_a_previews_variables_arent_judged() =>
        Assert.Empty(DiagnosisRules.Find(new DiagnosisFacts
        {
            Name = "shop", Key = "gb-shop",
            Settings = new ContainerSettings { Env = [new("JWT_SECRET", "changeme", FromImage: true), new("JWT_SECRET", "changeme", Scope: EnvScope.Preview)] },
        }));

    // ---- Databases ----

    [Theory]
    [InlineData("Error: connect ECONNREFUSED 127.0.0.1:5432", "postgres://shop:pw@localhost:5432/shop", "DATABASE_URL", DatabaseKind.Postgres)]
    [InlineData("redis.exceptions.ConnectionError: Error 111 connecting to localhost:6379. Connection refused.", "redis://localhost:6379/0", "REDIS_URL", DatabaseKind.Redis)]
    [InlineData("dial tcp 127.0.0.1:3306: connect: connection refused", "mysql://root@127.0.0.1/shop", "DATABASE_URL", DatabaseKind.MySql)]
    public void A_database_on_localhost_is_replaced_by_one_of_its_own(string line, string url, string variable, DatabaseKind kind)
    {
        var finding = One(Facts(Started(line), env: [new(variable, url, Secret: true)]));

        Assert.Equal($"There's no {DatabaseService.KindText(kind)} where it looks for one", finding.Title);
        Assert.Contains($"({variable} says so)", finding.What);
        Assert.Equal(new FixStep.Database(kind, variable), Step(finding));
    }

    [Fact]
    public void A_connection_string_isnt_a_url_so_a_person_sets_it()
    {
        var finding = One(Facts(Started("Npgsql.NpgsqlException (0x80004005): Failed to connect to 127.0.0.1:5432"), env: [new("ConnectionStrings__Shop", "Host=localhost;Database=shop;Username=shop;Password=pw", Secret: true)]));

        Assert.Contains("(ConnectionStrings__Shop says so)", finding.What);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void Its_database_is_there_under_another_name()
    {
        var facts = Facts(Started("Error: connect ECONNREFUSED ::1:5432")) with { Databases = [(DatabaseKind.Postgres, "DATABASE_URL")] };

        var finding = One(facts);

        Assert.Equal("It looks for its database in its own container", finding.Title);
        Assert.Contains("DATABASE_URL", finding.How);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void A_host_from_a_compose_file_is_replaced_by_a_database_of_its_own()
    {
        var finding = One(Facts(Started("Error: getaddrinfo ENOTFOUND db"), env: [new("DATABASE_URL", "postgres://shop:pw@db:5432/shop", Secret: true)]));

        Assert.Equal("It can't find db", finding.Title);
        Assert.Contains("compose.yaml", finding.What);
        Assert.Equal(new FixStep.Database(DatabaseKind.Postgres, "DATABASE_URL"), Step(finding));

        // A name on the internet is someone's own server: its address is what's wrong.
        Assert.Null(One(Facts(Started("Error: getaddrinfo ENOTFOUND db.example.net"), env: [new("DATABASE_URL", "postgres://shop:pw@db.example.net/shop")])).Fix);
    }

    [Fact]
    public void A_wrong_password_is_its_owners_to_correct()
    {
        var finding = One(Facts(Started("FATAL:  password authentication failed for user \"shop\"")));

        Assert.Equal("database-password", finding.Id);
        Assert.Null(finding.Fix);
    }

    [Theory]
    [InlineData("django.db.utils.ProgrammingError: relation \"shop_order\" does not exist", "python manage.py migrate --noinput")]
    [InlineData("PrismaClientKnownRequestError: The table `public.Order` does not exist in the current database.", "npx prisma migrate deploy")]
    [InlineData("ActiveRecord::StatementInvalid (PG::UndefinedTable: ERROR:  relation \"orders\" does not exist", "bin/rails db:migrate")]
    [InlineData("Illuminate\\Database\\QueryException: SQLSTATE[42S02]: Base table or view not found: 1146 Table 'shop.orders' doesn't exist", "php artisan migrate --force")]
    public void Missing_tables_are_made_by_the_frameworks_command(string line, string command)
    {
        var facts = Facts(Started(line));

        Assert.Equal(new FixStep.Release(command), Step(One(facts)));
        // It has a release command of its own: Gitberth doesn't put another in its place.
        Assert.Null(One(facts with { ReleaseCommand = "make tables" }).Fix);
    }

    // ---- Ports and the health URL ----

    [Fact]
    public void A_taken_host_port_is_changed()
    {
        var facts = Facts(Started(), "docker run failed: docker: Error response from daemon: failed to set up container networking: Bind for 0.0.0.0:8080 failed: port is already allocated.") with
        {
            Settings = new ContainerSettings { Ports = [new PortRule(80, "tcp", PortAccess.Lan, 8080)] },
        };

        var finding = One(facts);

        Assert.Equal("Port 8080 on this server is taken", finding.Title);
        Assert.Equal(new FixStep.OtherHostPort(8080), Step(finding));
    }

    [Theory]
    [InlineData("  ➜  Local:   http://0.0.0.0:3000/")]
    [InlineData("Server listening on port 3000")]
    [InlineData("INFO:     Uvicorn running on http://0.0.0.0:3000 (Press CTRL+C to quit)")]
    public void Its_web_port_moves_to_the_one_it_listens_on(string line)
    {
        var finding = One(Facts(Started(line), "gb-shop didn't open port 8080 within 60 seconds."));

        Assert.Equal("It listens on port 3000, not 8080", finding.Title);
        Assert.Equal(new FixStep.WebPort(3000), Step(finding));
    }

    [Fact]
    public void An_app_that_only_listens_inside_is_opened_by_its_frameworks_variable()
    {
        var finding = One(Facts(Started("info: Microsoft.Hosting.Lifetime[14]", "      Now listening on: http://localhost:5000"), "gb-shop didn't open port 8080 within 60 seconds."));

        Assert.Equal("It only answers inside its own container", finding.Title);
        Assert.Equal(new FixStep.Variable("ASPNETCORE_URLS", "http://+:8080"), Step(finding));

        Assert.Null(One(Facts(Started("listening on 127.0.0.1:8080"), "gb-shop didn't open port 8080 within 60 seconds.")).Fix);
    }

    [Fact]
    public void An_app_that_opens_nothing_is_said()
    {
        var finding = One(Facts(Started("Worker ready, waiting for jobs"), "gb-shop didn't open port 8080 within 60 seconds."));

        Assert.Equal("It never opened port 8080", finding.Title);
        Assert.Contains("a worker", finding.How);
    }

    [Fact]
    public void A_health_url_nobody_answers_is_taken_away()
    {
        var facts = Facts(Started("ready"), "Health check failed for http://172.18.0.5:8080/healthz: HTTP 404") with { HealthPath = "/healthz" };

        var finding = One(facts);

        Assert.Equal("It has no page at /healthz", finding.Title);
        Assert.Equal(new FixStep.HealthPath(null), Step(finding));

        Assert.Equal("Its health URL /healthz needs a sign-in", One(facts with { Error = "Health check failed for http://172.18.0.5:8080/healthz: HTTP 401" }).Title);
    }

    [Fact]
    public void An_error_page_shows_the_apps_own_error()
    {
        var finding = One(Facts(Started("ready", "TypeError: Cannot read properties of undefined (reading 'id')"), "Health check failed for http://172.18.0.5:8080/: HTTP 500"));

        Assert.Equal("It answered with an error (500)", finding.Title);
        Assert.StartsWith("TypeError", finding.Line);
    }

    // ---- Starting ----

    [Fact]
    public void An_app_past_its_memory_limit_gets_twice_as_much()
    {
        var facts = Facts(Started("starting"), "The new container ran out of memory. Raise its memory limit.") with
        {
            Settings = new ContainerSettings { Resources = new ResourceSetting { MemoryBytes = 512L * 1024 * 1024 } },
        };

        var finding = One(facts);

        Assert.Equal("It ran out of memory", finding.Title);
        Assert.Equal(new FixStep.Memory(1024L * 1024 * 1024), Step(finding));
        Assert.Contains("It may use 512 MB", finding.What);
        Assert.Contains("raises its memory limit to 1.0 GB", finding.Fix!.Does);

        // At least what most frameworks need; and with no limit there's nothing to raise.
        Assert.Equal(new FixStep.Memory(512L * 1024 * 1024), Step(One(facts with { Settings = new ContainerSettings { Resources = new ResourceSetting { MemoryBytes = 64L * 1024 * 1024 } } })));
        Assert.Null(One(facts with { Settings = new ContainerSettings() }).Fix);
    }

    [Fact]
    public void A_build_that_fills_nodes_heap_gets_more()
    {
        var finding = One(Built("FATAL ERROR: Reached heap limit Allocation failed - JavaScript heap out of memory"));

        Assert.Equal("Its build ran out of memory", finding.Title);
        Assert.Equal(new FixStep.Variable("NODE_OPTIONS", "--max-old-space-size=4096", BuildTime: true), Step(finding));
    }

    [Fact]
    public void A_build_the_server_had_no_memory_for_is_said()
    {
        // The kernel stopped it, so its own output says nothing.
        var finding = One(Facts(LogText.OfDeploy(["==> Building x", "#8 [4/6] RUN npm run build", "#8 1.2 Creating an optimized production build ...",
            "#8 ERROR: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 137"]), BuildFailed));

        Assert.Equal("Its build ran out of memory", finding.Title);
        Assert.Contains("more memory than the server had free", finding.What);
        Assert.EndsWith("exit code: 137", finding.Line);
        Assert.Null(finding.Fix);
    }

    [Theory]
    [InlineData("exec /app/start.sh: exec format error", "processor")]
    [InlineData("/bin/sh: 1: ./start.sh: Permission denied", "not-executable")]
    [InlineData("/bin/sh: 1: gunicorn: not found", "no-command")]
    [InlineData("exec /app/entrypoint.sh: no such file or directory", "no-command")]
    [InlineData("Error: Cannot find module '/app/dist/server.js'", "no-module")]
    [InlineData("ModuleNotFoundError: No module named 'flask'", "no-module")]
    [InlineData("npm error Missing script: \"start\"", "no-script")]
    [InlineData("npm ERR! missing script: start", "no-script")]
    [InlineData("ERR_PNPM_NO_SCRIPT_OR_SERVER  Missing script start or file server.js", "no-script")]
    [InlineData("Usage Error: Couldn't find a script named \"start\".", "no-script")]
    [InlineData("error: Script not found \"start\"", "no-script")]
    public void What_keeps_a_program_from_starting_is_said(string line, string id)
    {
        var finding = One(Facts(Started(line)));

        Assert.Equal(id, finding.Id);
        Assert.Equal(line, finding.Line);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void A_program_that_did_its_work_and_left_isnt_an_app()
    {
        var finding = One(Facts(Started("Imported 12 orders."), "The new container exited (code 0)."));

        Assert.Equal("It finished and stopped", finding.Title);
        Assert.Equal("Imported 12 orders.", finding.Line);
    }

    // ---- Building ----

    [Theory]
    [InlineData("npm error `npm ci` can only install packages when your package.json and package-lock.json or npm-shrinkwrap.json are in sync.", "lockfile", "npm install")]
    [InlineData(" ERR_PNPM_OUTDATED_LOCKFILE  Cannot install with \"frozen-lockfile\" because pnpm-lock.yaml is not up to date with package.json", "lockfile", "pnpm install --no-frozen-lockfile")]
    [InlineData("error Your lockfile needs to be updated, but yarn was run with `--frozen-lockfile`.", "lockfile", "yarn install")]
    [InlineData("error: lockfile had changes, but lockfile is frozen", "lockfile", "bun install")]
    [InlineData("npm error code ERESOLVE", "peers", "npm install --legacy-peer-deps")]
    public void Packages_that_dont_install_get_another_install_command(string line, string id, string command)
    {
        var finding = One(Built(line));

        Assert.Equal(id, finding.Id);
        Assert.Equal(new FixStep.Install(command), Step(finding));
    }

    [Fact]
    public void Another_node_version_is_set()
    {
        var finding = One(Built("You are using Node.js 18.20.4. For Next.js, Node.js version \">=20.9.0\" is required."));

        Assert.StartsWith("It needs Node.js ", finding.Title);
        Assert.IsType<FixStep.Node>(Step(finding));

        Assert.Equal("node-version", One(Built("Your Node version is incompatible with \"/app\".", "", "Expected version: >=22", "Got: v18.20.4")).Id);
        Assert.Equal("node-version", One(Built("The Angular CLI requires a minimum Node.js version of v22.12.")).Id);
        // The same words about pnpm's own version aren't about Node's.
        Assert.Equal("log", One(Built("ERR_PNPM_UNSUPPORTED_ENGINE  Unsupported environment (bad pnpm and/or Node.js version)", "Your pnpm version is incompatible with \"/app\".", "Expected version: 9.x", "Got: 8.15.4")).Id);
    }

    [Theory]
    [InlineData("npm error code ETIMEDOUT", "download", true)]
    [InlineData("An error occurred in `next/font`.", "download", true)]
    [InlineData("Module not found: Can't resolve './Button'", "import", false)]
    [InlineData("/src/Shop/Orders.cs(12,8): error CS1002: ; expected [/src/Shop/Shop.csproj]", "compile", false)]
    [InlineData("./main.go:14:2: undefined: price", "compile", false)]
    [InlineData("SyntaxError: Unexpected token '}'", "compile", false)]
    [InlineData("Type error: Property 'total' does not exist on type 'Order'.", "compile", false)]
    [InlineData("npm error Missing script: \"build\"", "no-script", false)]
    public void What_stops_a_build_is_said(string line, string id, bool again)
    {
        var finding = One(Built("> shop@1.0.0 build", line));

        Assert.Equal((id, line), (finding.Id, finding.Line));
        Assert.Equal(again, finding.Fix is { Steps.Count: 0, Label: "Deploy again" });
    }

    [Theory]
    [InlineData("write /var/lib/docker/tmp/x: no space left on device", "disk", "The server's disk is full")]
    [InlineData("node:22: toomanyrequests: You have reached your unauthenticated pull rate limit.", "pull-limit", "Docker Hub's limit on downloads is reached")]
    [InlineData("node:99-alpine: failed to resolve source metadata for docker.io/library/node:99-alpine: docker.io/library/node:99-alpine: not found", "base-image", "There's no image node:99-alpine")]
    [InlineData("registry.test:5000/base:2: failed to resolve source metadata for registry.test:5000/base:2: registry.test:5000/base:2: not found", "base-image", "There's no image registry.test:5000/base:2")]
    [InlineData("failed to compute cache key: failed to calculate checksum of ref x::y: \"/dist\": not found", "copy", "The Dockerfile copies /dist, which isn't there")]
    [InlineData("dockerfile parse error on line 5: unknown instruction: RUNN (did you mean RUN?)", "dockerfile", "The Dockerfile has a mistake on line 5")]
    public void What_docker_itself_stops_a_build_for_is_said(string last, string id, string title)
    {
        var finding = One(Unbuilt(last));

        Assert.Equal((id, title), (finding.Id, finding.Title));
        Assert.Contains(last.Split(": ")[^1].TrimEnd('.'), finding.Line);
    }

    [Theory]
    // npm settled it by itself; a watcher's limit isn't the disk's; a shell's own mistake isn't a download's.
    [InlineData("npm warn ERESOLVE overriding peer dependency")]
    [InlineData("Error: ENOSPC: System limit for number of file watchers reached, watch '/app/src'")]
    [InlineData("/bin/sh: -c: line 1: unexpected EOF while looking for matching `\"'")]
    public void What_only_looks_like_a_known_failure_isnt_taken_for_it(string line) =>
        Assert.Equal("log", One(Built(line)).Id);

    [Fact]
    public void A_framework_that_only_says_it_failed_to_compile_has_its_reason_after_it()
    {
        var finding = One(Built("   Creating an optimized production build ...", "Failed to compile.", "", "./src/app/page.tsx:12:5", "Type error: Property 'total' does not exist on type 'Order'.", "", "  10 |   return (",
            "Next.js build worker exited with code: 1 and signal: null"));

        Assert.Equal("The compiler stopped at ./src/app/page.tsx:12:5.", finding.What);
        Assert.Equal("Type error: Property 'total' does not exist on type 'Order'.", finding.Line);
    }

    [Theory]
    [InlineData("Branch 'main' doesn't exist in acme/shop.", "branch", "Source")]
    [InlineData("GitHub rejected the token. Check that it hasn't expired and update it in Settings.", "repo-access", "GitHub")]
    public void A_repo_it_cant_get_is_said_in_gits_own_words(string error, string id, string link)
    {
        var finding = One(Facts(LogText.OfDeploy(["12:00:01 ==> Cloning https://github.com/acme/shop (main)"]), error));

        Assert.Equal((id, error, link), (finding.Id, finding.What, finding.Link!.Label));
        Assert.Equal("Deploy again", finding.Fix!.Label);
    }

    // ---- What nobody knows ----

    [Fact]
    public void An_unknown_failure_shows_the_line_that_looks_most_like_the_reason()
    {
        var finding = One(Facts(Started("starting up", "Unhandled exception. System.InvalidOperationException: No service for type 'IClock' has been registered.", "   at Program.Main()")));

        Assert.Equal("log", finding.Id);
        Assert.StartsWith("Unhandled exception.", finding.Line);
        Assert.Equal("Deploy again", finding.Fix!.Label);
    }

    [Fact]
    public void What_the_step_that_failed_wrote_is_the_reason_and_not_buildkits_words()
    {
        var finding = One(Built("npm warn deprecated glob@7: it failed to age well", "Error: something odd happened", "    at tryOrError (/app/x.js:1:2)"));

        Assert.Equal(("log", "Error: something odd happened"), (finding.Id, finding.Line));
        // Nothing but BuildKit's words: they're better than none.
        Assert.StartsWith("ERROR: failed to build: failed to solve: ", One(Unbuilt("rpc error: code = Unknown")).Line);
    }

    [Fact]
    public void Dockers_refusal_to_start_it_is_the_reason_itself()
    {
        var log = LogText.OfDeploy(["==> Starting the new container", "docker run -d --name gb-shop x", "==> Last output from the new container:", "  Error response from daemon: No such container: gb-shop"]);

        var finding = One(Facts(log, "docker run failed: docker: Error response from daemon: unknown log opt 'max-file' for journald log driver\n\nRun 'docker run --help' for more information"));

        Assert.Equal(("refused", "unknown log opt 'max-file' for journald log driver"), (finding.Id, finding.Line));
        Assert.Equal("Change the setting it names (Settings), and deploy it again.", finding.How);
        // As it is, it would be refused again.
        Assert.Null(finding.Fix);

        // Gitberth's own reasons, which may pass.
        var stopped = One(Facts(log, "The server's new container never got its volumes."));
        Assert.Equal(("stopped", "The server's new container never got its volumes.", "Deploy again"), (stopped.Id, stopped.Line, stopped.Fix!.Label));
    }

    [Fact]
    public void An_app_that_runs_and_says_nothing_wrong_has_no_findings() =>
        Assert.Empty(DiagnosisRules.Find(new DiagnosisFacts { Name = "shop", Key = "gb-shop" }));

    // ---- Data that goes with the container ----

    [Fact]
    public void Files_kept_in_the_container_are_said_and_moved_to_a_volume()
    {
        var facts = new DiagnosisFacts
        {
            Name = "shop", Key = "gb-shop",
            Settings = new ContainerSettings { Env = [new("UPLOADS_DIR", "/data/uploads")] },
            Written = ["/data", "/data/shop.db", "/data/uploads", "/data/uploads/a.png", "/tmp/x"],
        };

        var finding = One(facts);

        Assert.Equal(("data:/data", FindingLevel.Advice, "Its data is lost with every deploy"), (finding.Id, finding.Level, finding.Title));
        Assert.Equal(new FixStep.Volume("data", "/data"), Step(finding));
        Assert.Contains("copied into it as the new version takes over", finding.Fix!.Does);

        // A container Gitberth doesn't deploy: making it again loses them, so a person saves them first.
        var other = One(facts with { Deploys = false, Builds = false });
        Assert.Equal("Its data is lost when its container is made again", other.Title);
        Assert.Contains("save its files first", other.How);
        Assert.Null(other.Fix);
    }

    [Fact]
    public void Files_on_a_volume_or_that_nobody_keeps_arent_said()
    {
        var facts = new DiagnosisFacts { Name = "shop", Key = "gb-shop", Written = ["/data/shop.db", "/app/.next/cache/x", "/root/.npm/_logs/a.log"] };

        Assert.Empty(DiagnosisRules.Find(facts with { Settings = new ContainerSettings { Mounts = [new(MountKind.Volume, "gb-shop-data", "/data")] } }));
        Assert.Equal("Its data is lost with every deploy", One(facts).Title);
    }

    [Fact]
    public void A_database_next_to_the_code_is_said()
    {
        var finding = One(new DiagnosisFacts { Name = "shop", Key = "gb-shop", Written = ["/app/shop.db"] });

        Assert.Equal("Its database is lost with every deploy", finding.Title);
        Assert.Null(finding.Fix);
    }

    // ---- Whose settings they are ----

    [Fact]
    public void Where_settings_arent_its_own_only_a_deploy_is_offered()
    {
        var facts = Facts(Started("Error: EACCES: permission denied, mkdir '/data/uploads'")) with { CanChange = false };

        Assert.Null(One(facts).Fix);
        Assert.Equal("Deploy again", One(Facts(Started("something odd")) with { CanChange = false }).Fix!.Label);
    }

    [Fact]
    public void Problems_come_before_advice()
    {
        var found = DiagnosisRules.Find(Facts(Started("Error: EACCES: permission denied, mkdir '/data/uploads'"), env: [new("APP_URL", "https://your-address")]));

        Assert.Equal([FindingLevel.Problem, FindingLevel.Advice], found.Select(f => f.Level));
    }

    [Fact]
    public void Its_words_fit_how_the_app_is_run()
    {
        var facts = Facts(Started("Error: EACCES: permission denied, mkdir '/uploads'"));

        Assert.EndsWith("then builds and deploys shop again.", One(facts).Fix!.Does);
        Assert.EndsWith("then deploys shop again.", One(facts with { Builds = false }).Fix!.Does);
        Assert.EndsWith("then starts shop again with it.", One(facts with { Builds = false, Deploys = false }).Fix!.Does);
    }
}
