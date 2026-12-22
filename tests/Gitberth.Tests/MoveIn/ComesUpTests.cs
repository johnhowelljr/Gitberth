using Gitberth.Data;
using Gitberth.Git;
using Gitberth.MoveIn;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Whether a moved app comes right up, as the review says it (ComesUp, HostDrivers): the database drivers in an app's
/// package.json that only reach their own host (each of them, none, an app in a folder of a monorepo), the database such an
/// app or Neon Auth ties to Neon (kept there by default, once, with a plain line; Copy saying the app stops), the values the
/// host didn't give and a .env pasted for them (matched by name, export, quotes and comments read, the rest named, never a
/// value), and the line at the top of a project's review, both ways.
/// </summary>
public sealed class ComesUpTests
{
    internal const string NeonUrl = "postgres://neondb_owner:pw-not-real@ep-quiet-lab-123456.us-east-2.aws.neon.tech/neondb?sslmode=require";

    /// <summary>
    /// The owner's inkwell (2026-12-17), a Next.js app on Vercel with Vercel's Neon integration: its Postgres (Copy, as the
    /// host suggests it; nothing picked yet), two values Vercel didn't give, and one it did.
    /// </summary>
    internal static MoveProject InkwellAtNeon() => new()
    {
        Host = HostKind.Vercel, Id = "prj_9", Name = "inkwell",
        Services =
        [
            new MoveService
            {
                Key = "svc-inkwell", Name = "inkwell", Code = new MoveCode("https://github.com/lanternworks/inkwell", "main"),
                Variables =
                [
                    new MoveVariable { Key = "POSTGRES_URL", Value = NeonUrl, Secret = true, PointsAt = "postgres" },
                    new MoveVariable { Key = "PGHOST", Value = "ep-quiet-lab-123456.us-east-2.aws.neon.tech", PointsAt = "postgres" },
                    new MoveVariable { Key = "SITE_NAME", Value = "Inkwell" },
                    new MoveVariable { Key = "SESSION_SECRET", Unreadable = true, Secret = true, Note = "Vercel never shows this value again (it's Sensitive): type it here, or leave it out." },
                    new MoveVariable { Key = "STRIPE_KEY", Unreadable = true, Secret = true, Note = "Vercel never shows this value again (it's Sensitive): type it here, or leave it out." },
                ],
            },
        ],
        Datastores =
        [
            new MoveDatastore
            {
                Key = "postgres", Kind = DatastoreKind.Postgres, Name = "neondb", Url = NeonUrl, Suggested = DataChoice.Copy,
                UsedBy = [new("svc-inkwell", "POSTGRES_URL"), new("svc-inkwell", "PGHOST", DatastorePart.Host)],
            },
        ],
    };

    internal static readonly HostDriver NeonDriver = new("@neondatabase/serverless", "Neon's own driver");

    private static Dictionary<string, AppCode> Drives(HostDriver? driver = null) => new() { ["svc-inkwell"] = new([driver ?? NeonDriver]) };

    // ---- The drivers in package.json ----

    [Theory]
    [InlineData("""{"dependencies":{"next":"15.1.0","@neondatabase/serverless":"^1.0.0"}}""", "Neon's own driver (@neondatabase/serverless)")]
    [InlineData("""{"dependencies":{"@vercel/postgres":"^0.10.0"}}""", "Vercel Postgres's driver (@vercel/postgres)")]
    [InlineData("""{"dependencies":{"@prisma/client":"6.1.0","@prisma/adapter-neon":"6.1.0","@neondatabase/serverless":"1.0.0"}}""", "Prisma's Neon adapter (@prisma/adapter-neon)")]
    [InlineData("""{"dependencies":{"drizzle-orm":"0.40.0","@neondatabase/serverless":"1.0.0"}}""", "Drizzle's Neon driver (drizzle-orm with @neondatabase/serverless)")]
    [InlineData("""{"devDependencies":{"@neondatabase/serverless":"1.0.0"}}""", "Neon's own driver (@neondatabase/serverless)")]
    public void Each_driver_that_only_reaches_its_own_host_is_found_in_package_json_the_most_telling_first(string json, string said)
    {
        var package = HostDrivers.Parse(json)!;
        Assert.Equal(said, new AppCode(HostDrivers.In(package.Dependencies)).Driver!.Said);
        Assert.All(HostDrivers.In(package.Dependencies), d => Assert.Equal("Neon", d.Host));
    }

    [Theory]
    [InlineData("""{"dependencies":{"pg":"8.13.0","drizzle-orm":"0.40.0","@prisma/client":"6.1.0","postgres":"3.4.0"}}""")]
    [InlineData("""{"name":"plain"}""")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void An_app_that_speaks_postgres_itself_or_a_package_json_that_cant_be_read_names_none(string json) =>
        Assert.Empty(HostDrivers.Parse(json) is { } package ? HostDrivers.In(package.Dependencies) : []);

    [Fact]
    public void An_app_in_a_folder_is_read_there_with_the_repos_own_packages_it_uses()
    {
        var root = Directory.CreateTempSubdirectory("gb-drivers-").FullName;
        try
        {
            void Write(string path, string text)
            {
                var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            // A monorepo: apps/web uses @acme/db (packages/db), which uses Drizzle over Neon's driver; apps/admin uses pg; a
            // package installed under node_modules isn't the repo's own.
            Write("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"],"devDependencies":{"turbo":"2.3.0"}}""");
            Write("apps/web/package.json", """{"name":"web","dependencies":{"next":"15.1.0","@acme/db":"workspace:*"}}""");
            Write("packages/db/package.json", """{"name":"@acme/db","dependencies":{"drizzle-orm":"0.40.0","@acme/neon":"workspace:*"}}""");
            Write("packages/neon/package.json", """{"name":"@acme/neon","dependencies":{"@neondatabase/serverless":"1.0.0"}}""");
            Write("apps/admin/package.json", """{"name":"admin","dependencies":{"pg":"8.13.0","left-pad":"1.3.0"}}""");
            Write("node_modules/left-pad/package.json", """{"name":"left-pad","dependencies":{"@neondatabase/serverless":"1.0.0"}}""");
            Write("apps/docs/README.md", "No package.json here.");

            Assert.Equal(["Drizzle's Neon driver", "Neon's own driver"], HostDrivers.InClone(root, "apps/web").Select(d => d.Name));
            Assert.Equal(HostDrivers.InClone(root, "apps/web"), HostDrivers.InClone(root, "/apps/web/"));
            Assert.Empty(HostDrivers.InClone(root, "apps/admin"));
            // The root's own (the app is the repo), and a folder with none, read the root's: neither names a driver.
            Assert.Empty(HostDrivers.InClone(root, null));
            Assert.Empty(HostDrivers.InClone(root, "apps/docs"));
            // A folder that isn't there, in a repo without a package.json at its root: nothing to read.
            File.Delete(Path.Combine(root, "package.json"));
            Assert.Empty(HostDrivers.InClone(root, "nowhere"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- The database a driver or Neon Auth ties to Neon ----

    [Fact]
    public void A_postgres_an_apps_neon_driver_reaches_is_suggested_to_copy_through_gitberths_stand_in_never_picked()
    {
        // The review used to keep inkwell's database at Neon by itself once it read the code, then hinted to leave it there:
        // now Gitberth stands in for Neon's endpoint in front of a copy, so the hint is to copy it, and nothing is picked
        // until the owner picks.
        var p = InkwellAtNeon();
        var store = p.Datastores[0];

        // Nothing read yet: nothing ties it, and the host's suggestion (Copy) is the hint; nothing is picked, nothing said under it.
        Assert.Null(ComesUp.TieOf(p, store, new Dictionary<string, AppCode>()));
        Assert.Equal(new ComesUp.Hint(DataChoice.Copy, "Vercel gave an address Gitberth can copy its data from."), ComesUp.HintOf(p, store, new Dictionary<string, AppCode>()));
        Assert.Null(store.Pick);
        Assert.Null(ComesUp.TieLine(p, store, Drives()));

        // inkwell talks to it with Neon's own driver, which Gitberth stands in for: the hint is to copy it, saying why in plain words.
        Assert.Equal(new ComesUp.Hint(DataChoice.Copy, "inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): copied here, Gitberth stands in for Neon's " +
                                                       "endpoint, so it works unchanged."), ComesUp.HintOf(p, store, Drives()));
        Assert.Null(store.Pick);
        // Every driver the review names is one it stands in for; another host's, or one it doesn't serve, isn't.
        var named = HostDrivers.In(["@vercel/postgres", "@prisma/adapter-neon", "drizzle-orm", "@neondatabase/serverless"]);
        Assert.Equal(["@vercel/postgres", "@prisma/adapter-neon", "drizzle-orm with @neondatabase/serverless", "@neondatabase/serverless"], named.Select(d => d.Package));
        Assert.All(named, d => Assert.True(ComesUp.StandsIn(d)));
        Assert.False(ComesUp.StandsIn(Unserved));
        Assert.False(ComesUp.StandsIn(new HostDriver("@neondatabase/serverless", "Neon's own driver", Host: "Elsewhere")));

        // Copied (or made empty): it works unchanged, said under it; kept: it comes right up, and a copy would work too.
        store.Pick = DataChoice.Copy;
        Assert.Equal(("Copied here, Gitberth stands in for Neon's endpoint, so inkwell works unchanged with Neon's own driver (@neondatabase/serverless).", false),
            ComesUp.TieLine(p, store, Drives()));
        store.Pick = DataChoice.Empty;
        Assert.Equal(("Made here, Gitberth stands in for Neon's endpoint, so inkwell works unchanged with Neon's own driver (@neondatabase/serverless).", false),
            ComesUp.TieLine(p, store, Drives()));
        store.Pick = DataChoice.Keep;
        Assert.Equal(("inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): the database stays at Neon, so inkwell comes right up. Copied here, it would " +
                      "work unchanged too: Gitberth stands in for Neon's endpoint.", false), ComesUp.TieLine(p, store, Drives()));

        // Built with its repo's own Dockerfile, which Gitberth leaves as it is: that build never gets the stand-in's CA, and
        // the hint and the line under a copy say so.
        var own = new Dictionary<string, AppCode> { ["svc-inkwell"] = new([NeonDriver], OwnDockerfile: true) };
        const string line = "inkwell builds with its repo's own Dockerfile, which Gitberth uses as it is: a query it makes while building (a page rendered then) " +
                            "can't reach the database here. Once it runs, it can.";
        Assert.Equal(line, ComesUp.OwnDockerfileLine("inkwell"));
        Assert.Equal(new ComesUp.Hint(DataChoice.Copy, "inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): copied here, Gitberth stands in for Neon's " +
                                                       "endpoint, so it works unchanged. " + line), ComesUp.HintOf(p, store, own));
        store.Pick = DataChoice.Copy;
        Assert.Equal(("Copied here, Gitberth stands in for Neon's endpoint, so inkwell works unchanged with Neon's own driver (@neondatabase/serverless). " + line, false),
            ComesUp.TieLine(p, store, own));
        // A Dockerfile of its own without a driver says nothing.
        Assert.Null(ComesUp.TieLine(p, store, new Dictionary<string, AppCode> { ["svc-inkwell"] = new([], OwnDockerfile: true) }));
    }

    [Fact]
    public void A_driver_gitberth_has_no_stand_in_for_is_suggested_to_stay_at_neon_and_copy_says_the_app_stops()
    {
        var p = InkwellAtNeon();
        var store = p.Datastores[0];
        var code = Drives(Unserved);
        Assert.Equal(new ComesUp.Hint(DataChoice.Keep, "inkwell talks to Neon with another driver (@neondatabase/not-served), which only reaches Neon: left there, inkwell " +
                                                       "comes right up. To bring the data over, switch it to the pg driver first."), ComesUp.HintOf(p, store, code));
        store.Pick = DataChoice.Keep;
        Assert.Equal(("inkwell talks to Neon with another driver (@neondatabase/not-served), which only reaches Neon: the database stays at Neon, so inkwell comes right up. " +
                      "To bring the data over, switch it to the pg driver first.", false), ComesUp.TieLine(p, store, code));
        store.Pick = DataChoice.Copy;
        Assert.Equal(("Copied here, it stops inkwell working: another driver (@neondatabase/not-served) only reaches Neon. Switch inkwell to the pg driver first, " +
                      "or keep the database at Neon.", true), ComesUp.TieLine(p, store, code));
        store.Pick = DataChoice.Empty;
        Assert.StartsWith("Made here, it stops inkwell working", ComesUp.TieLine(p, store, code)!.Value.Text, StringComparison.Ordinal);
    }

    // A driver that only reaches Neon, which Gitberth's stand-in doesn't serve: none HostDrivers names is one.
    private static readonly HostDriver Unserved = new("@neondatabase/not-served", "another driver");

    [Fact]
    public void Neon_auth_suggests_leaving_its_neon_database_without_reading_the_code_and_only_a_database_at_neon_is_tied()
    {
        // NEON_AUTH_BASE_URL, NEXT_PUBLIC_NEON_AUTH_URL or VITE_NEON_AUTH_URL: its users live in the database.
        foreach (var key in new[] { "NEON_AUTH_BASE_URL", "NEXT_PUBLIC_NEON_AUTH_URL", "VITE_NEON_AUTH_URL" })
        {
            var p = InkwellAtNeon();
            p.Services[0].Variables.Add(new MoveVariable { Key = key, Value = "https://ep-quiet-lab-123456.neonauth.us-east-2.aws.neon.tech/neondb/auth" });
            var store = p.Datastores[0];
            Assert.Equal(new ComesUp.Hint(DataChoice.Keep, "inkwell signs people in with Neon Auth, which keeps its users in this database: left at Neon, everyone can still sign in."),
                ComesUp.HintOf(p, store, new Dictionary<string, AppCode>()));
            Assert.Null(store.Pick);
            store.Pick = DataChoice.Keep;
            Assert.Equal(("inkwell signs people in with Neon Auth, which keeps its users in this database: it stays at Neon, so inkwell comes right up and everyone can still sign in.", false),
                ComesUp.TieLine(p, store, new Dictionary<string, AppCode>()));
            store.Pick = DataChoice.Copy;
            Assert.Equal(("Copied here, it stops inkwell's sign-ins working: Neon Auth keeps its users in the database at Neon. Keep it at Neon.", true),
                ComesUp.TieLine(p, store, new Dictionary<string, AppCode>()));
            // With Neon's own driver too, which Gitberth stands in for: Neon Auth's users are what keep it at Neon, all the same.
            Assert.Equal(("Copied here, it stops inkwell's sign-ins working: Neon Auth keeps its users in the database at Neon. Keep it at Neon.", true),
                ComesUp.TieLine(p, store, Drives()));
            Assert.Equal(new ComesUp.Hint(DataChoice.Keep, "inkwell signs people in with Neon Auth, which keeps its users in this database: left at Neon, everyone can still sign in."),
                ComesUp.HintOf(p, store, Drives()));
            store.Pick = DataChoice.Keep;
            Assert.Equal(("inkwell signs people in with Neon Auth, which keeps its users in this database: it stays at Neon, so inkwell comes right up and everyone can still sign in.", false),
                ComesUp.TieLine(p, store, Drives()));
            // With a driver Gitberth has no stand-in for: one line says both.
            Assert.EndsWith("switch it to the pg driver first. Neon Auth keeps its users there too.", ComesUp.TieLine(p, store, Drives(Unserved))!.Value.Text, StringComparison.Ordinal);
            Assert.EndsWith("switch it to the pg driver first. Neon Auth keeps its users there too.", ComesUp.HintOf(p, store, Drives(Unserved)).Why, StringComparison.Ordinal);
        }

        // Another app signs people in, inkwell talks to it with the driver: the sign-ins are admin's, and so is what's said of them.
        var both = InkwellAtNeon();
        both.Services.Add(new MoveService
        {
            Key = "svc-admin", Name = "admin", Code = new MoveCode("https://github.com/lanternworks/admin", "main"),
            Variables = [new MoveVariable { Key = "NEON_AUTH_BASE_URL", Value = "https://ep-quiet-lab-123456.neonauth.us-east-2.aws.neon.tech/neondb/auth" },
                         new MoveVariable { Key = "DATABASE_URL", Value = NeonUrl, Secret = true, PointsAt = "postgres" }],
        });
        var shared = both.Datastores[0];
        Assert.Equal("inkwell", ComesUp.TieOf(both, shared, Drives())!.App.Name);
        Assert.Equal("admin", ComesUp.TieOf(both, shared, Drives())!.SignsIn);
        Assert.StartsWith("admin signs people in with Neon Auth", ComesUp.HintOf(both, shared, Drives()).Why, StringComparison.Ordinal);
        shared.Pick = DataChoice.Copy;
        Assert.StartsWith("Copied here, it stops admin's sign-ins working", ComesUp.TieLine(both, shared, Drives())!.Value.Text, StringComparison.Ordinal);
        shared.Server = "postgres";
        Assert.Contains(new UpPoint(true, "neondb would be made here, and admin's sign-ins stop working: Neon Auth keeps its users at Neon. Keep it at Neon."),
            ComesUp.Points(both, Drives(), []));

        // A Postgres somewhere else (Heroku's), beside the app's Neon one: only Neon's is tied.
        var two = InkwellAtNeon();
        two.Datastores.Add(new MoveDatastore
        {
            Key = "heroku", Kind = DatastoreKind.Postgres, Name = "reports", Url = "postgres://u:pw-not-real@ec2-1-2-3-4.compute-1.amazonaws.com:5432/reports",
            UsedBy = [new("svc-inkwell", "REPORTS_URL")],
        });
        Assert.NotNull(ComesUp.TieOf(two, two.Datastores[0], Drives()));
        Assert.Null(ComesUp.TieOf(two, two.Datastores[1], Drives()));
        // The project's one Postgres, when nothing says where it is: tied all the same. A Redis never is.
        var hidden = InkwellAtNeon();
        hidden.Datastores[0].Url = null;
        hidden.Services[0].Variables.RemoveAll(v => v.Key is "POSTGRES_URL" or "PGHOST");
        Assert.NotNull(ComesUp.TieOf(hidden, hidden.Datastores[0], Drives()));
        var redis = new MoveDatastore { Key = "kv", Kind = DatastoreKind.Redis, Name = "cache", UsedBy = [new("svc-inkwell", "REDIS_URL")] };
        hidden.Datastores.Add(redis);
        Assert.Null(ComesUp.TieOf(hidden, redis, Drives()));
    }

    [Fact]
    public void Why_a_value_is_still_missing_is_said_once_without_the_lines_own_words()
    {
        // A reason of its own, without the "type it here" the line says.
        Assert.Equal("Vercel didn't give this value to the token.",
            ComesUp.WhyMissing("Vercel didn't give this value to the token: type it here, or leave it out."));
        // Vercel's plain Sensitive note is what the line already says; none, none.
        Assert.Null(ComesUp.WhyMissing("Vercel never shows this value again (it's Sensitive): type it here, or leave it out."));
        Assert.Null(ComesUp.WhyMissing(null));
        Assert.Null(ComesUp.WhyMissing("  "));
        // Another host's own reason stays whole.
        Assert.Equal("Fly didn't let this token run a command in a machine: make an org token (How to get one, step 2) to bring secrets over.",
            ComesUp.WhyMissing("Fly didn't let this token run a command in a machine: make an org token (How to get one, step 2) to bring secrets over."));
    }

    // ---- The values the host didn't give, and a .env pasted for them ----

    [Fact]
    public void The_values_the_host_didnt_give_are_the_ticked_boxes_no_database_made_here_fills()
    {
        var p = InkwellAtNeon();
        var s = p.Services[0];
        Assert.Equal(["SESSION_SECRET", "STRIPE_KEY"], s.Variables.Where(v => ComesUp.Missing(p, s, v)).Select(v => v.Key));
        Assert.Equal("2 values Vercel didn't give: SESSION_SECRET and STRIPE_KEY. Type each, or paste a .env.", ComesUp.NotGivenLine(p.Host, ["SESSION_SECRET", "STRIPE_KEY"]));
        Assert.Equal("1 value the repo's files leave out: SECRET_KEY_BASE. Type it, or paste a .env.", ComesUp.NotGivenLine(HostKind.Repo, ["SECRET_KEY_BASE"]));

        // Typed, unticked, or (a Fly.io secret) given by the database made here: not missing.
        s.Variables[3].Value = "typed-session-not-real";
        s.Variables[4].Include = false;
        Assert.Empty(s.Variables.Where(v => ComesUp.Missing(p, s, v)));
        Assert.Equal("Every value Vercel didn't give is filled in.", ComesUp.AllGiven(p.Host));
        var bound = new MoveVariable { Key = "DATABASE_URL", Unreadable = true, PointsAt = "postgres" };
        p.Datastores[0].Pick = DataChoice.Copy;
        Assert.False(ComesUp.Fillable(p, s, bound));
        p.Datastores[0].Pick = DataChoice.Keep;
        Assert.True(ComesUp.Missing(p, s, bound));
    }

    [Fact]
    public void A_pasted_env_fills_every_box_it_names_and_says_by_name_only_what_it_did()
    {
        var p = InkwellAtNeon();
        var boxes = p.Services[0].Variables.Where(v => ComesUp.Fillable(p, p.Services[0], v)).ToList();
        boxes.Add(new MoveVariable { Key = "MAIL_TOKEN", Unreadable = true });
        const string env = """
            # pulled from Vercel
            export SESSION_SECRET="typed-session-not-real"
            STRIPE_KEY='stripe-key-not-real'
            STRIPE_KEY=stripe-key-again-not-real # the last one wins
            MAIL_TOKEN=
            DEBUG=1
            not a pair
            """;

        var done = ComesUp.Paste(boxes, env);
        Assert.Equal(["SESSION_SECRET", "STRIPE_KEY"], done.Filled);
        Assert.Equal(["DEBUG"], done.Unknown);
        Assert.Equal(["MAIL_TOKEN"], done.Blank);
        Assert.Equal(["typed-session-not-real", "stripe-key-again-not-real", null], boxes.Select(v => v.Value));
        var said = ComesUp.PastedLine(done);
        Assert.Equal("Filled in SESSION_SECRET and STRIPE_KEY. MAIL_TOKEN is empty in it. Not used, as no value here is missing by that name: DEBUG.", said);
        Assert.DoesNotContain("not-real", said, StringComparison.Ordinal);
        Assert.Equal("Nothing in it fills a value here. Not used, as no value here is missing by those names: A and B.", ComesUp.PastedLine(ComesUp.Paste(boxes, "A=1\nB=2")));
    }

    // ---- Will it come right up? ----

    [Fact]
    public void Everything_it_needs_comes_over_or_what_would_stop_it_is_listed_plainly()
    {
        var p = InkwellAtNeon();
        var s = p.Services[0];
        var unreadable = new List<RepoAccess> { new("https://github.com/lanternworks/inkwell", "lanternworks/inkwell", GitHost.GitHub, "It needs a GitHub token.", RepoRefusal.SignInNeeded) };
        s.Volumes.Add(new MoveVolume("/data"));

        // Its repo can't be read yet, two values are missing, a volume starts empty; what happens to the database isn't
        // picked yet.
        Assert.Equal(
        [
            new UpPoint(true, "Gitberth can't read lanternworks/inkwell yet: give it access above."),
            new UpPoint(true, "SESSION_SECRET and STRIPE_KEY have no value yet: Vercel didn't give them. Type them below, or paste a .env."),
            new UpPoint(true, "inkwell's /data starts empty: copy its files in once it's made."),
            new UpPoint(true, "Pick what happens to neondb."),
        ], ComesUp.Points(p, new Dictionary<string, AppCode>(), unreadable));

        // Given access, the values typed, no volume, and its database tied to Neon and left there: nothing stops it, and the
        // database staying is only said.
        s.Volumes.Clear();
        s.Variables[3].Value = "typed-session-not-real";
        s.Variables[4].Value = "stripe-key-not-real";
        p.Datastores[0].Pick = DataChoice.Keep;
        Assert.Equal([new UpPoint(false, "neondb stays at Neon: inkwell reaches it over the internet, as now.")], ComesUp.Points(p, Drives(), []));

        // Copied after all: where it goes isn't picked yet; Gitberth stands in for inkwell's driver, so nothing else stops it.
        p.Datastores[0].Pick = DataChoice.Copy;
        Assert.Equal([new UpPoint(true, "Pick where neondb goes.")], ComesUp.Points(p, Drives(), []));
        // A driver Gitberth has no stand-in for would stop inkwell reaching its data.
        Assert.Equal(
        [
            new UpPoint(true, "Pick where neondb goes."),
            new UpPoint(true, "neondb would be made here, where inkwell can't reach it: another driver (@neondatabase/not-served) only reaches Neon. Keep it at Neon."),
        ], ComesUp.Points(p, Drives(Unserved), []));
        // Without the driver, copied to a server picked: everything comes over.
        p.Datastores[0].Server = "postgres";
        Assert.Empty(ComesUp.Points(p, new Dictionary<string, AppCode>(), []));
    }

    [Fact]
    public void What_comes_up_without_its_data_and_the_databases_kept_where_they_are_are_said()
    {
        var p = MoveInServiceTests.Shop();
        p.Services[0].Variables.RemoveAll(v => v.Unreadable);
        // An app with no repository given, a database made empty, a MySQL kept, a new Redis.
        p.Services.Add(new MoveService { Key = "edge", Name = "edge", Code = new MoveCode(null) });
        p.Datastores[0].Pick = DataChoice.Empty;
        p.Datastores.Add(new MoveDatastore { Key = "mysql", Kind = DatastoreKind.MySql, Name = "legacy", Suggested = DataChoice.Keep, Pick = DataChoice.Keep, UsedBy = [new("svc-web", "MYSQL_URL")] });
        p.Datastores.Add(new MoveDatastore { Key = "kv", Kind = DatastoreKind.Redis, Name = "cache", Pick = DataChoice.Copy, UsedBy = [new("svc-jobs", "REDIS_URL")] });

        Assert.Equal(
        [
            new UpPoint(true, "edge has no repository yet: give it one below."),
            new UpPoint(true, "shop-db starts empty: shop and jobs come up without its data."),
            new UpPoint(false, "legacy (MySQL) stays where it is: shop reaches it over the internet, as now."),
            new UpPoint(false, "cache starts as a new, empty Redis."),
        ], ComesUp.Points(p, new Dictionary<string, AppCode>(), []));

        // Missing values of an app among several are named with it; a shared one, as shared.
        p.Services[1].Variables.Add(new MoveVariable { Key = "QUEUE_TOKEN", Unreadable = true });
        p.Shared.Add(new MoveVariable { Key = "SENTRY_DSN", Unreadable = true });
        var said = ComesUp.Points(p, new Dictionary<string, AppCode>(), []).Select(x => x.Text).ToList();
        Assert.Contains("QUEUE_TOKEN of jobs has no value yet: Vercel didn't give it. Type it below, or paste a .env.", said);
        Assert.Contains("SENTRY_DSN (shared) has no value yet: Vercel didn't give it. Type it below, or paste a .env.", said);
    }
}
