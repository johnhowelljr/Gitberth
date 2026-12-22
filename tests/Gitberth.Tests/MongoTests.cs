using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.MoveIn;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// MongoDB's pieces that need no server: the URLs (SRV too) and what Import data takes, the scripts and commands and what
/// they run as, the config the tools read their password from, the archive's prelude, the admin a server's settings give,
/// the variables an app gets, the backup's plan, and Move in's choices and rewrites.
/// </summary>
public sealed class MongoPartsTests
{
    [Fact]
    public void A_mongodb_url_is_written_escaped_with_its_user_kept_in_its_own_database_and_read_back()
    {
        var url = DatabaseUrls.Mongo("shop", "p@ss/w:rd", "mongodb", 27017, "shop");
        Assert.Equal("mongodb://shop:p%40ss%2Fw%3Ard@mongodb:27017/shop?authSource=shop", url);
        var parts = DatabaseUrls.ParseMongo(url)!;
        Assert.Equal(("mongodb", "shop", "p@ss/w:rd", "mongodb", 27017, "shop", "?authSource=shop"),
            (parts.Scheme, parts.User, parts.Password, parts.Host, parts.Hosts[0].Port, parts.Database, parts.Rest));
        Assert.False(parts.Srv);
    }

    [Fact]
    public void Srv_and_several_hosts_are_read_and_anything_else_isnt_a_mongodb_url()
    {
        var srv = DatabaseUrls.ParseMongo("mongodb+srv://u:p@cluster0.ab1cd.example.net/shop?retryWrites=true&w=majority")!;
        Assert.True(srv.Srv);
        Assert.Equal(("cluster0.ab1cd.example.net", (int?)null, "shop"), (srv.Host, srv.Hosts[0].Port, srv.Database));

        var set = DatabaseUrls.ParseMongo("mongodb://u:p@a.example.com:27017,b.example.com:27018,[::1]:27019/?replicaSet=rs0")!;
        Assert.Equal([("a.example.com", (int?)27017), ("b.example.com", 27018), ("::1", 27019)], set.Hosts);
        Assert.Null(set.Database);

        Assert.Null(DatabaseUrls.ParseMongo("postgres://u:p@h/d"));
        Assert.Null(DatabaseUrls.ParseMongo("mongodb://u:p@h:99999/d"));
        Assert.Null(DatabaseUrls.ParseMongo("mongodb://u:p@/d"));
        Assert.Null(DatabaseUrls.ParseMongo("mongodb://u:p@a,,b/d"));
    }

    [Fact]
    public void Import_data_takes_a_mongodb_or_srv_connection_string_and_says_what_it_needs()
    {
        var (source, refusal) = DatabaseUrls.ReadMongoSource(" mongodb+srv://shop_owner:s3cr%40t@cluster0.example.net/shop?retryWrites=true ");
        Assert.Null(refusal);
        Assert.Equal(("cluster0.example.net", "shop", true, "shop_owner", "s3cr@t"), (source!.Host, source.Database, source.Srv, source.User, source.Password));
        // The tool gets the whole string as given (its options, SRV and all); what's said of it never holds the password.
        Assert.Equal("mongodb+srv://shop_owner:s3cr%40t@cluster0.example.net/shop?retryWrites=true", source.Uri);
        Assert.Equal("cluster0.example.net/shop", source.ToString());

        // No database: the one its user has there is copied (said once the source answers).
        Assert.Equal("", DatabaseUrls.ReadMongoSource("mongodb://u:p@h:27017").Source!.Database);

        Assert.Equal(DatabaseUrls.NotMongo, DatabaseUrls.ReadMongoSource("mysql://u:p@h/d").Refusal);
        Assert.StartsWith("Paste the connection string", DatabaseUrls.ReadMongoSource("  ").Refusal);
        Assert.StartsWith("It names no user", DatabaseUrls.ReadMongoSource("mongodb://h:27017/shop").Refusal);
        Assert.StartsWith("A mongodb+srv:// connection string names no port", DatabaseUrls.ReadMongoSource("mongodb+srv://u:p@c.example.net:27017/shop").Refusal);
        Assert.StartsWith("A mongodb+srv:// connection string names one host", DatabaseUrls.ReadMongoSource("mongodb+srv://u:p@a.example.net,b.example.net/shop").Refusal);
        Assert.StartsWith("admin isn't a database to copy", DatabaseUrls.ReadMongoSource("mongodb://u:p@h/admin").Refusal);
        Assert.StartsWith("That connection string can't be read", DatabaseUrls.ReadMongoSource("mongodb://u:p@").Refusal);
    }

    [Fact]
    public void Every_password_reaches_the_tools_through_the_environment_never_a_command_line()
    {
        // mongosh's scripts read every value from process.env; the tools read theirs from a config on file descriptor 3.
        foreach (var script in new[] { MongoScripts.Create, MongoScripts.EnsureUser, MongoScripts.Drop, MongoScripts.Remake, MongoScripts.Names, MongoScripts.Sizes,
                     MongoScripts.Collections, MongoScripts.SourceProbe, MongoScripts.Probe(), MongoScripts.Probe(outside: true) })
        {
            var command = MongoScripts.Shell(script);
            Assert.Equal(["mongosh", "--quiet", "--nodb", "--norc", "--eval"], command.Take(5));
            Assert.Contains("process.env", MongoScripts.Script(command));
        }
        foreach (var command in new[] { MongoScripts.Dump(true), MongoScripts.DumpAsAdmin(true), MongoScripts.Restore(true), MongoScripts.RestoreAsAdmin(false),
                     MongoScripts.SourceDump(), MongoScripts.WholeDump(), MongoScripts.WholeRestore() })
        {
            Assert.Equal(["sh", "-c"], command.Take(2));
            Assert.Contains("--config /dev/fd/3 3<<GBEOF\n$GB_CONFIG\nGBEOF\n", command[2]);
            Assert.DoesNotContain("--password", command[2]);
            Assert.DoesNotContain("--uri", command[2]);
        }
        // The config's text is YAML's single-quoted: a quote doubled, a line break never in it.
        Assert.Equal("password: 'Abc123'\n", MongoScripts.PasswordConfig("Abc123"));
        Assert.Equal("uri: 'mongodb://u:it''s@h/d'\n", MongoScripts.UriConfig("mongodb://u:it's@h/d\n"));
        var env = MongoAdmin.DumpEnv("shop", "shop", "Pw1");
        Assert.Equal(("shop", "shop", "Pw1", "password: 'Pw1'\n"), (env["DB_NAME"], env["DB_USER"], env["DB_PASSWORD"], env["GB_CONFIG"]));
    }

    [Fact]
    public void An_apps_dump_and_restore_run_as_its_own_user_in_its_own_database_and_the_restore_takes_only_one_database()
    {
        var dump = MongoScripts.Dump(gzip: true)[2];
        Assert.StartsWith("exec mongodump --host 127.0.0.1 --port 27017 --username \"$DB_USER\" --authenticationDatabase \"$DB_NAME\" --db \"$DB_NAME\" --archive --gzip", dump);
        var restore = MongoScripts.Restore(gzip: false, drop: true)[2];
        Assert.StartsWith("exec mongorestore --host 127.0.0.1 --port 27017 --username \"$DB_USER\" --authenticationDatabase \"$DB_NAME\" --archive --drop", restore);
        Assert.Contains("--nsInclude \"$FROM_NS\" --nsFrom \"$FROM_NS\" --nsTo \"$DB_NAME.*\"", restore);
        Assert.DoesNotContain("GB_ADMIN", restore);
        // The admin's only for a database no app has.
        Assert.Contains("--username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\"", MongoScripts.RestoreAsAdmin(true)[2]);
        Assert.Contains("--username \"$GB_ADMIN_USER\"", MongoScripts.DumpAsAdmin(true)[2]);
        // A name's own wildcards are read as letters.
        Assert.Equal("shop.*", MongoScripts.Namespaces("shop"));
        Assert.Equal("we\\*rd\\\\db.*", MongoScripts.Namespaces("we*rd\\db"));
        var restoreEnv = MongoAdmin.RestoreEnv("shop_pr_1", "shop_pr_1", "Pw2", "shop");
        Assert.Equal(("shop_pr_1", "shop_pr_1", "shop.*"), (restoreEnv["DB_NAME"], restoreEnv["DB_USER"], restoreEnv["FROM_NS"]));
        // A whole server's dump (one that couldn't be saved apart) is the admin's, every option one mongodump takes.
        Assert.StartsWith("exec mongodump --host 127.0.0.1 --port 27017 --username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\" --archive --gzip --config",
            MongoScripts.WholeDump()[2]);
        // The source's dump reads one database.
        Assert.Contains("mongodump --archive --db \"$SOURCE_DB\"", MongoScripts.SourceDump()[2]);
    }

    [Fact]
    public void An_apps_user_gets_readwrite_on_its_own_database_alone()
    {
        Assert.Contains("createUser({ user: process.env.GB_USER, pwd: process.env.GB_PASSWORD, roles: [{ role: 'readWrite', db: process.env.GB_DB }] })", MongoScripts.Create);
        Assert.Contains("roles = [{ role: 'readWrite', db: process.env.GB_DB }]", MongoScripts.EnsureUser);
        Assert.Contains("c.getDB(process.env.GB_DB).createUser", MongoScripts.Create);
        Assert.DoesNotContain("root", MongoScripts.Create);
        // The admin probe asks whether it may make users, and asks at the container's own name while the server is first set up.
        Assert.Contains("userAdminAnyDatabase", MongoScripts.Probe());
        Assert.Contains("os.hostname()", MongoScripts.Probe(outside: true));
    }

    [Fact]
    public void What_the_scripts_and_tools_answer_is_read_back()
    {
        Assert.Equal(("8.0.40", true), MongoScripts.ParseProbe("noise\nGB {\"version\":\"8.0.40\",\"admin\":true}\n"));
        Assert.Null(MongoScripts.ParseProbe("GBERR Authentication failed.\n"));
        Assert.Equal("Authentication failed", MongoScripts.Error("GBERR Authentication failed.\n", ""));
        Assert.Equal("connect ECONNREFUSED", MongoScripts.Error("", "MongoServerSelectionError: connect ECONNREFUSED\n"));
        var names = MongoScripts.ParseNames("GB {\"databases\":[\"admin\",\"shop\"],\"users\":[{\"user\":\"root\",\"db\":\"admin\"},{\"user\":\"blog\",\"db\":\"blog\"}]}")!.Value;
        Assert.Equal(["admin", "shop"], names.Databases.Order());
        Assert.Equal([("root", "admin"), ("blog", "blog")], names.Users);
        Assert.Equal((4096L, true), MongoScripts.ParseSizes("GB [{\"name\":\"shop\",\"bytes\":4096,\"user\":true}]")["shop"]);
        Assert.Equal(3, MongoScripts.ParseNumber("GB 3"));
        var probe = MongoScripts.ParseSourceProbe("GB {\"version\":\"7.0.2\",\"databases\":[\"shop\"],\"collections\":2}")!.Value;
        Assert.Equal(("7.0.2", "shop", 2L), (probe.Version, probe.Databases.Single(), probe.Collections));
        Assert.Equal("8.0.4", MongoScripts.VersionText("8.0.4-ent"));

        const string stderr = "2026-12-21T03:28:42.734+0000\trestoring `shop.notes` from `archive on stdin`\n"
                              + "2026-12-21T03:28:42.792+0000\t1 document(s) restored successfully. 3 document(s) failed to restore.\n"
                              + "2026-12-21T03:28:42.800+0000\tFailed: shop.notes: error restoring from archive on stdin: E11000 duplicate key error.\n";
        Assert.Equal(3, MongoScripts.FailedDocuments(stderr));
        Assert.Equal("shop.notes: error restoring from archive on stdin: E11000 duplicate key error", MongoScripts.Errors(stderr).First());
        Assert.Equal(["3 documents couldn't be written (shop.notes: error restoring from archive on stdin: E11000 duplicate key error)"], MongoAdmin.Warnings(stderr));
        Assert.Empty(MongoAdmin.Warnings("0 document(s) failed to restore."));
    }

    [Fact]
    public void A_source_gets_time_limits_to_connect_unless_it_says_its_own()
    {
        Assert.Equal("mongodb://u:p@h/?serverSelectionTimeoutMS=15000&connectTimeoutMS=15000", MongoAdmin.WithTimeouts("mongodb://u:p@h"));
        Assert.Equal("mongodb://u:p@h/shop?serverSelectionTimeoutMS=15000&connectTimeoutMS=15000", MongoAdmin.WithTimeouts("mongodb://u:p@h/shop"));
        Assert.Equal("mongodb+srv://u:p@c.example.net/shop?w=majority&serverSelectionTimeoutMS=15000&connectTimeoutMS=15000",
            MongoAdmin.WithTimeouts("mongodb+srv://u:p@c.example.net/shop?w=majority"));
        Assert.Equal("mongodb://h/d?serverSelectionTimeoutMS=1&connectTimeoutMS=2", MongoAdmin.WithTimeouts("mongodb://h/d?serverSelectionTimeoutMS=1&connectTimeoutMS=2"));
        var source = DatabaseUrls.ReadMongoSource("mongodb://u:s3cr%40tpw@h/shop").Source!;
        Assert.Equal("bad auth for ●●●●●● at ●●●●●●", MongoAdmin.Scrub("bad auth for s3cr@tpw at mongodb://u:s3cr%40tpw@h/shop", source).Replace(Masking.Mask, "●●●●●●"));
    }

    // A mongodump archive's bytes: its magic number, a header, a document per collection naming its database, then the end of its prelude.
    internal static byte[] Archive(params (string Db, string Collection)[] collections)
    {
        var bytes = new MemoryStream();
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(four, MongoArchive.Magic);
        bytes.Write(four);
        bytes.Write(Bson(("version", "0.1"), ("tool_version", "100.20.1")));
        foreach (var (db, collection) in collections) bytes.Write(Bson(("db", db), ("collection", collection), ("metadata", "{\"indexes\":[]}")));
        BinaryPrimitives.WriteInt32LittleEndian(four, -1);
        bytes.Write(four);
        bytes.Write("the collections' documents follow"u8);
        return bytes.ToArray();
    }

    private static byte[] Bson(params (string Key, string Value)[] fields)
    {
        var body = new MemoryStream();
        foreach (var (key, value) in fields)
        {
            body.WriteByte(0x02);
            body.Write(Encoding.UTF8.GetBytes(key));
            body.WriteByte(0);
            var text = Encoding.UTF8.GetBytes(value);
            var len = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, text.Length + 1);
            body.Write(len);
            body.Write(text);
            body.WriteByte(0);
        }
        // An int64 (size) the reader steps over.
        body.WriteByte(0x12);
        body.Write("size"u8);
        body.WriteByte(0);
        body.Write(new byte[8]);
        body.WriteByte(0);
        var doc = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(doc, doc.Length);
        body.ToArray().CopyTo(doc, 4);
        return doc;
    }

    internal static byte[] Gzip(byte[] data)
    {
        var to = new MemoryStream();
        using (var gz = new GZipStream(to, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(data);
        return to.ToArray();
    }

    [Fact]
    public void An_archive_says_which_databases_it_holds_before_anything_of_it_is_restored()
    {
        var archive = Archive(("shop", "notes"), ("shop", "orders"), ("admin", "system.version"));
        Assert.Equal(MongoArchiveFormat.Archive, MongoArchive.Sniff(archive));
        Assert.Equal(["shop", "admin"], MongoArchive.Databases(new MemoryStream(archive), gzip: false));
        var packed = Gzip(archive);
        Assert.Equal(MongoArchiveFormat.GzipArchive, MongoArchive.Sniff(packed));
        Assert.Equal(["shop", "admin"], MongoArchive.Databases(new MemoryStream(packed), gzip: true));
        // Not an archive, or one cut short before its prelude's end.
        Assert.Equal(MongoArchiveFormat.None, MongoArchive.Sniff("-- MySQL dump"u8));
        Assert.Null(MongoArchive.Databases(new MemoryStream("-- MySQL dump 10.13"u8.ToArray()), gzip: false));
        Assert.Null(MongoArchive.Databases(new MemoryStream(archive[..30]), gzip: false));
        Assert.Null(MongoArchive.NameProblem("shop.archive"));
        Assert.Null(MongoArchive.NameProblem("shop.agz"));
        Assert.Null(MongoArchive.NameProblem("shop.archive.gz"));
        Assert.StartsWith("Upload a mongodump archive", MongoArchive.NameProblem("shop.sql"));
    }

    [Fact]
    public void A_servers_admin_comes_from_its_settings_and_one_without_says_why()
    {
        static List<KeyValuePair<string, string>> Env(params string[] pairs) => pairs.Select(p => p.Split('=', 2)).Select(p => new KeyValuePair<string, string>(p[0], p[1])).ToList();
        Assert.Equal(("root", "pw"), MongoServers.AdminOf(Env("MONGO_INITDB_ROOT_USERNAME=root", "MONGO_INITDB_ROOT_PASSWORD=pw"), out _));
        Assert.Equal(("admin", "pw"), MongoServers.AdminOf(Env("MONGODB_INITDB_ROOT_USERNAME=admin", "MONGODB_INITDB_ROOT_PASSWORD=pw"), out _));
        Assert.Equal(("root", "bp"), MongoServers.AdminOf(Env("MONGODB_ROOT_PASSWORD=bp"), out _));
        Assert.Null(MongoServers.AdminOf(Env("PATH=/bin"), out var none));
        Assert.StartsWith("it has no admin user: authentication is off", none);
        Assert.Null(MongoServers.AdminOf(Env("MONGO_INITDB_ROOT_USERNAME=root"), out var half));
        Assert.StartsWith("its settings give only half its admin", half);
        Assert.Null(MongoServers.AdminOf(Env("MONGO_INITDB_ROOT_USERNAME=root", "MONGO_INITDB_ROOT_PASSWORD_FILE=/run/secrets/pw"), out var file));
        Assert.StartsWith("its admin's password is in a file of its own", file);
        Assert.True(MongoServers.IsMongoImage("mongo:8.0@sha256:1"));
        Assert.True(MongoServers.IsMongoImage("mongodb/mongodb-community-server:8.0-ubi8"));
        Assert.False(MongoServers.IsMongoImage("mongo-express:1"));
    }

    [Fact]
    public void A_server_gitberth_sets_up_is_pinned_signs_everyone_in_and_publishes_nothing()
    {
        Assert.StartsWith("mongo:8.0@sha256:", MongoServers.Image);
        Assert.Equal("mongo:8.0", MongoServers.ImageText);
        var draft = new NewAppDraft
        {
            Source = AppSource.Registry, Name = "mongo",
            Settings = new ContainerSettings
            {
                Image = MongoServers.Image,
                Ports = [new PortRule(27017, "tcp", PortAccess.Lan, 27017)],
                Env = [new EnvSetting("MONGO_INITDB_ROOT_PASSWORD", "from-image", FromImage: true)],
            },
        };
        var server = MongoServers.ServerDraft(draft, "GeneratedPassword123");
        Assert.Equal("MongoDB", server.Name);
        Assert.True(server.ContainerIsSlug);
        Assert.All(server.Settings.Ports, p => Assert.Equal((PortAccess.Internal, (int?)null), (p.Access, p.HostPort)));
        Assert.Equal([("MONGO_INITDB_ROOT_USERNAME", "root", false), ("MONGO_INITDB_ROOT_PASSWORD", "GeneratedPassword123", true)],
            server.Settings.Env.Select(e => (e.Key, e.Value, e.Secret)));
        Assert.Equal((UpdatePolicy.Notify, true), (server.Options.Updates, server.Options.Pinned));
    }

    [Fact]
    public void An_apps_first_mongodb_database_gives_its_url_under_mongodbs_names_too()
    {
        var url = "mongodb://shop:pw12@mongodb:27017/shop?authSource=shop";
        Assert.Equal(["MONGODB_URI", "MONGO_URL", "DATABASE_URL"], DatabaseService.MongoParts(url, "its MongoDB", new HashSet<string>()).Select(v => v.Key));
        var parts = DatabaseService.MongoParts(url, "its MongoDB", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DATABASE_URL" });
        Assert.Equal(["MONGODB_URI", "MONGO_URL"], parts.Select(v => v.Key));
        Assert.All(parts, p => Assert.Equal((url, true), (p.Value, p.Secrets.Contains("pw12"))));

        var mongo = new ManagedDatabase { Id = 1, Kind = DatabaseKind.MongoDb, Variable = "DATABASE_URL", Name = "shop", Server = "mongodb" };
        var second = new ManagedDatabase { Id = 2, Kind = DatabaseKind.MongoDb, Variable = "LOGS_URL", Name = "shop_2", Server = "mongodb" };
        var postgres = new ManagedDatabase { Id = 3, Kind = DatabaseKind.Postgres, Variable = "MONGO_URL", Name = "shop", Server = "postgres" };
        Assert.Equal(["DATABASE_URL", "MONGODB_URI"], DatabaseService.VariablesOf(mongo, [mongo, second, postgres], onServer: false));
        Assert.Equal(["LOGS_URL"], DatabaseService.VariablesOf(second, [mongo, second, postgres], onServer: false));
    }

    [Fact]
    public void A_backup_dumps_a_mongodb_server_as_its_admin_with_the_password_in_its_environment_alone()
    {
        var inspect = JsonNode.Parse("""
            {"Name":"/mongodb","Config":{"Image":"mongo:8.0","Env":["MONGO_INITDB_ROOT_USERNAME=root","MONGO_INITDB_ROOT_PASSWORD=Adm1nPass"]},
             "State":{"Running":true,"Status":"running"},"Mounts":[{"Type":"volume","Name":"gb-mongodb-data","Destination":"/data/db"}]}
            """)!.AsObject();
        var plan = BackupInventory.DatabasePlanOf(inspect, null, [("mongodb", "shop_pr_1")])!;
        Assert.Equal(("mongo", "root", "Adm1nPass", true), (plan.Engine, plan.User, plan.Password, plan.CanDump));
        Assert.Equal(["gb-mongodb-data"], plan.DataVolumes);
        Assert.Equal(["shop_pr_1"], plan.Excluded);
        var env = BackupInventory.DumpEnv(plan)!;
        Assert.Equal(("root", "Adm1nPass", "admin", "password: 'Adm1nPass'\n"), (env["GB_ADMIN_USER"], env["GB_ADMIN_PASSWORD"], env["GB_ADMIN_DB"], env["GB_CONFIG"]));
        Assert.DoesNotContain(BackupInventory.DumpCommand(plan), a => a.Contains("Adm1nPass", StringComparison.Ordinal));
        Assert.Equal(MongoScripts.WholeRestore(), Gitberth.Backup.RestoreService.LoadCommand(plan));

        // One without an admin has its files saved instead.
        var open = JsonNode.Parse("""{"Name":"/mongo","Config":{"Image":"mongo:8.0","Env":[]},"State":{"Running":true},"Mounts":[]}""")!.AsObject();
        Assert.False(BackupInventory.DatabasePlanOf(open, null, [])!.CanDump);
        Assert.True(BackupFormat.NewestManifest >= BackupFormat.MongoApart);
    }

    [Fact]
    public void Move_in_copies_a_mongodb_and_rewrites_its_variables_without_what_a_server_here_refuses()
    {
        var old = "mongodb+srv://u:p@cluster0.example.net/shop?retryWrites=true&w=majority&appName=Cluster0&tls=true&authSource=admin&replicaSet=atlas-x&ssl=true&srvMaxHosts=3";
        var fresh = "mongodb://shop:pw@mongodb:27017/shop?authSource=shop";
        Assert.Equal(fresh + "&retryWrites=true&w=majority&appName=Cluster0", MovedUrls.Mongo(fresh, old));
        Assert.Equal(fresh, MovedUrls.Mongo(fresh, "not a url"));
        Assert.Equal("mongodb", MoveInService.PartOf(fresh, DatastorePart.Host, DatastoreKind.Mongo));
        Assert.Equal("27017", MoveInService.PartOf("mongodb://u:p@h/d", DatastorePart.Port, DatastoreKind.Mongo));
        Assert.Equal(("shop", "pw", "shop"), (MoveInService.PartOf(fresh, DatastorePart.User, DatastoreKind.Mongo), MoveInService.PartOf(fresh, DatastorePart.Password, DatastoreKind.Mongo),
            MoveInService.PartOf(fresh, DatastorePart.Database, DatastoreKind.Mongo)));
        Assert.Equal(DatabaseKind.MongoDb, MoveInService.DatabaseKindOf(DatastoreKind.Mongo));
        Assert.True(DatabaseUrls.IsMongoDroppedOption("tlsCAFile") && DatabaseUrls.IsMongoDroppedOption("authMechanism") && !DatabaseUrls.IsMongoDroppedOption("maxPoolSize"));
    }

    [Fact]
    public void A_project_whose_variables_name_a_mongodb_has_it_copied_here()
    {
        var notes = new List<MoveNote>();
        var stores = Gitberth.MoveIn.Hosts.MoveVariables.Kept([("web", "MONGODB_URI", "mongodb+srv://u:p@cluster0.example.net/shop?retryWrites=true"), ("web", "OTHER", "x")], notes);
        var store = Assert.Single(stores);
        Assert.Equal((DatastoreKind.Mongo, "mongo", "shop", DataChoice.Copy), (store.Kind, store.Key, store.Name, store.Suggested));
        Assert.Equal("mongodb+srv://u:p@cluster0.example.net/shop?retryWrites=true", store.Url);
        Assert.Empty(notes);
        store.Pick = DataChoice.Copy;
        Assert.True(MoveInService.NeedsServer(store));
        Assert.Equal(DataChoice.Copy, MoveInService.ChoiceOf(store));
        // The review's Where: a MongoDB server here, never the one it's on.
        var here = new MoveServer("mongodb", 0, 1, ["mongodb", "172.18.0.4"], DatabaseKind.MongoDb, "8.0.40");
        Assert.Equal("mongodb · MongoDB 8.0.40, 1 database", here.Label);
        Assert.False(here.Holds(store));
        Assert.True(here.Holds(new MoveDatastore { Key = "m", Kind = DatastoreKind.Mongo, Name = "m", Url = "mongodb://u:p@mongodb:27017/m" }));
    }
}

/// <summary>
/// An app's MongoDB databases against a stand-in for the server's container (mongosh answers the scripts it's given): what's
/// made and with what rights, what the app gets, and what goes when it's removed.
/// </summary>
public sealed class MongoServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-mongo-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Factory _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly MongoHost _host = new();
    private readonly DatabaseService _service;
    private readonly int _shopId;

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public MongoServiceTests()
    {
        Directory.CreateDirectory(_dir);
        var options = new GitberthOptions { DataDir = _dir };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            db.Apps.Add(shop);
            db.SaveChanges();
            _shopId = shop.Id;
        }
        var docker = new DockerCli(options) { Runner = _host.RunAsync };
        var settings = new SettingsService(_db, _protector);
        var home = TestEngines.Home(cli: docker);
        var postgres = new DatabaseServers(home, settings, options, NullLogger<DatabaseServers>.Instance);
        var mongo = new MongoServers(home, settings, options, NullLogger<MongoServers>.Instance);
        _service = new DatabaseService(_db, home, _protector, postgres, options, NullLogger<DatabaseService>.Instance, mongoServers: mongo);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<List<ManagedDatabase>> RowsAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.ManagedDatabases.AsNoTracking().OrderBy(d => d.Id).ToListAsync();
    }

    [Fact]
    public async Task An_app_gets_a_database_and_a_user_with_readwrite_on_it_alone_and_its_url_under_mongodbs_names()
    {
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));

        Assert.True(done.Ok, done.Message);
        Assert.StartsWith("Added the database shop on mongodb.", done.Message);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((DatabaseKind.MongoDb, "mongodb", "shop", "shop", "DATABASE_URL", true), (row.Kind, row.Server, row.Name, row.Role, row.Variable, row.Created));
        var password = _protector.Unprotect(row.ProtectedPassword);
        Assert.Equal(32, password.Length);
        // Made as the admin (its sign-in in the environment), the user's one role on its own database.
        var create = Assert.Single(_host.Execs, e => MongoScripts.Script(e.Command) .Contains("createUser", StringComparison.Ordinal));
        Assert.Equal(MongoScripts.Shell(MongoScripts.Create), create.Command);
        Assert.Equal(("root", "Adm1nPass", "shop", "shop", password), (create.Environment!["GB_ADMIN_USER"], create.Environment["GB_ADMIN_PASSWORD"], create.Environment["GB_DB"],
            create.Environment["GB_USER"], create.Environment["GB_PASSWORD"]));
        Assert.Equal([("shop", "shop", "readWrite")], _host.Users.Select(u => (u.User, u.Db, u.Role)).Where(u => u.User != "root"));
        Assert.DoesNotContain(_host.Execs.SelectMany(e => e.Command), a => a.Contains(password, StringComparison.Ordinal) || a.Contains("Adm1nPass", StringComparison.Ordinal));

        var values = await _service.ValuesAsync(_shopId);
        Assert.Equal(["DATABASE_URL", "MONGODB_URI", "MONGO_URL"], values.Select(v => v.Key));
        Assert.All(values, v => Assert.Equal($"mongodb://shop:{password}@mongodb:27017/shop?authSource=shop", v.Value));
        Assert.Contains(password, values[0].Secrets);
        Assert.Equal($"mongodb://shop:{password}@mongodb:27017/shop?authSource=shop", await _service.ConnectionStringAsync(_shopId, row.Id));
    }

    [Fact]
    public async Task A_name_the_server_has_already_isnt_taken_and_move_in_gets_the_old_name_when_its_free()
    {
        _host.Users.Add(("someone", "shop", "readWrite"));
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        Assert.True(done.Ok, done.Message);
        Assert.Equal("shop_2", (await RowsAsync())[0].Name);

        var moved = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "LEGACY_URL", Name: "shop_prod"));
        Assert.True(moved.Ok, moved.Message);
        Assert.Equal("shop_prod", (await RowsAsync())[1].Name);
    }

    [Fact]
    public async Task Without_a_server_it_says_where_to_make_one()
    {
        _host.Containers.Clear();
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        Assert.False(done.Ok);
        Assert.Equal(DatabaseService.NoMongoServer, done.Message);
    }

    [Fact]
    public async Task A_server_without_authentication_isnt_used()
    {
        _host.Containers[0] = _host.Containers[0] with { Env = [] };
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        Assert.False(done.Ok);
        Assert.Equal(DatabaseService.NoMongoServer, done.Message);
        var named = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL", "mongodb"));
        Assert.StartsWith("Gitberth can't use mongodb: Gitberth can't sign in to it: it has no admin user: authentication is off", named.Message);
    }

    [Fact]
    public async Task Removed_with_its_data_its_database_and_user_are_dropped_else_both_stay()
    {
        var made = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        var kept = await _service.RemoveAsync(_shopId, made.DatabaseId!.Value, deleteData: false);
        Assert.True(kept.Ok, kept.Message);
        Assert.Contains(_host.Users, u => u.User == "shop");

        var again = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        var gone = await _service.RemoveAsync(_shopId, again.DatabaseId!.Value, deleteData: true);
        Assert.True(gone.Ok, gone.Message);
        var drop = Assert.Single(_host.Execs, e => MongoScripts.Script(e.Command).Contains("d.dropDatabase();", StringComparison.Ordinal));
        Assert.Equal(("shop_2", "shop_2"), (drop.Environment!["GB_DB"], drop.Environment["GB_USER"]));
        Assert.DoesNotContain(_host.Users, u => u.User == "shop_2");
    }

    [Fact]
    public async Task Import_data_refuses_what_it_cant_take_before_anything_changes()
    {
        var made = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        var id = made.DatabaseId!.Value;
        var before = _host.Execs.Count;
        var mysql = await _service.ImportAsync(_shopId, id, "mysql://u:p@h/d", replace: false);
        Assert.False(mysql.Ok);
        Assert.Equal(DatabaseUrls.NotMongo, mysql.Message);
        var itself = await _service.ImportAsync(_shopId, id, "mongodb://u:p@127.0.0.1:27017/other", replace: false);
        Assert.False(itself.Ok);
        Assert.StartsWith("127.0.0.1 would be mongodb itself", itself.Message);
        Assert.Equal(before, _host.Execs.Count);
        // A file that isn't a mongodump archive's name is refused before it's kept.
        var file = await Assert.ThrowsAsync<UploadRefusedException>(() => _service.ReceiveDumpAsync(_shopId, id, "shop.sql", new MemoryStream([1]), CancellationToken.None));
        Assert.StartsWith("Upload a mongodump archive", file.Message);
    }

    [Fact]
    public async Task Its_size_and_the_server_it_reaches_are_listed()
    {
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MongoDb, "DATABASE_URL"));
        var view = Assert.Single(await _service.ListAsync(_shopId));
        Assert.Equal(("mongodb", 8192L, null), (view.Host, view.SizeBytes, view.Problem));
        Assert.Equal("MongoDB", view.KindText);
    }
}

/// <summary>A stand-in for this host's MongoDB container: docker ps and inspect, and mongosh's answers to Gitberth's scripts.</summary>
internal sealed class MongoHost
{
    public sealed record Exec(string Container, IReadOnlyList<string> Command, IReadOnlyDictionary<string, string>? Environment);

    public sealed record Server(string Name, string Image, string Version, string[] Env);

    public List<Server> Containers { get; } = [new("mongodb", "mongo:8.0", "8.0.40", ["MONGO_INITDB_ROOT_USERNAME=root", "MONGO_INITDB_ROOT_PASSWORD=Adm1nPass"])];
    public HashSet<string> Databases { get; } = ["admin", "config", "local"];
    public List<(string User, string Db, string Role)> Users { get; } = [("root", "admin", "root")];
    public List<Exec> Execs { get; } = [];

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
    {
        lock (this) return Task.FromResult(Answer(a, options));
    }

    private static ProcessResult Ok(string output = "") => new(0, output, "");

    private ProcessResult Answer(IReadOnlyList<string> a, ProcessOptions? options)
    {
        switch (a[0])
        {
            case "ps":
                return Ok(string.Join('\n', Containers.Select(c => JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Names"] = c.Name, ["State"] = "running", ["Status"] = "Up 1 hour", ["Image"] = c.Image, ["Ports"] = "27017/tcp", ["Labels"] = "", ["Command"] = "docker-entrypoint.sh mongod", ["ID"] = "id-" + c.Name,
                }))));
            case "container" when a[1] == "inspect" && a.Contains("--format"):
                return Containers.Any(c => c.Name == a[^1]) ? Ok("id") : new ProcessResult(1, "", "Error: No such container: " + a[^1]);
            case "container" when a[1] == "inspect":
                var found = Containers.Where(c => a.Skip(2).Contains(c.Name)).Select(Inspect).ToList();
                return found.Count == 0 ? new ProcessResult(1, "", "Error: No such container") : Ok("[" + string.Join(",", found) + "]");
            case "exec":
                return ExecIn(a, options);
            default:
                return Ok();
        }
    }

    private static string Inspect(Server c) => new JsonObject
    {
        ["Id"] = "id-" + c.Name,
        ["Name"] = "/" + c.Name,
        ["Image"] = "sha256:1",
        ["Config"] = new JsonObject
        {
            ["Image"] = c.Image,
            ["Env"] = new JsonArray(c.Env.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
            ["Labels"] = new JsonObject(),
            ["ExposedPorts"] = new JsonObject { ["27017/tcp"] = new JsonObject() },
        },
        ["State"] = new JsonObject { ["Status"] = "running", ["Running"] = true, ["ExitCode"] = 0 },
        ["HostConfig"] = new JsonObject { ["NetworkMode"] = "gitberth", ["RestartPolicy"] = new JsonObject { ["Name"] = "unless-stopped" } },
        ["NetworkSettings"] = new JsonObject
        {
            ["Networks"] = new JsonObject { ["gitberth"] = new JsonObject { ["Aliases"] = new JsonArray(c.Name, "0123456789ab"), ["IPAddress"] = "172.18.0.9" } },
        },
    }.ToJsonString();

    private ProcessResult ExecIn(IReadOnlyList<string> a, ProcessOptions? options)
    {
        var i = 1;
        while (a[i].StartsWith('-')) i += a[i] == "-e" ? 2 : 1;
        var container = a[i];
        var command = a.Skip(i + 1).ToList();
        var env = options?.Environment ?? new Dictionary<string, string>();
        Execs.Add(new Exec(container, command, options?.Environment));
        var server = Containers.First(c => c.Name == container);
        var script = MongoScripts.Script(command);
        string? Env(string key) => env.TryGetValue(key, out var v) ? v : null;
        if (script.Contains("gbAdmin()", StringComparison.Ordinal) && !script.Contains("os.hostname()", StringComparison.Ordinal)
            && (Env("GB_ADMIN_USER") != "root" || Env("GB_ADMIN_PASSWORD") != "Adm1nPass"))
            return new ProcessResult(2, "GBERR Authentication failed.\n", "");
        if (script.Contains("connectionStatus", StringComparison.Ordinal))
            return Ok($"GB {{\"version\":\"{server.Version}\",\"admin\":true}}\n");
        if (script.Contains("listDatabases: 1, nameOnly: true }).databases", StringComparison.Ordinal) && script.Contains("system.users", StringComparison.Ordinal))
            return Ok("GB " + JsonSerializer.Serialize(new { databases = Databases, users = Users.Select(u => new { user = u.User, db = u.Db }) }) + "\n");
        if (script.Contains(".createUser({ user: process.env.GB_USER", StringComparison.Ordinal) && !script.Contains("getUser(", StringComparison.Ordinal))
        {
            if (Users.Any(u => u.User == Env("GB_USER") && u.Db == Env("GB_DB"))) return new ProcessResult(2, "GBERR User \"x\" already exists\n", "");
            Users.Add((Env("GB_USER")!, Env("GB_DB")!, "readWrite"));
            return Ok("GB true\n");
        }
        if (script.Contains("d.dropDatabase();", StringComparison.Ordinal))
        {
            Databases.Remove(Env("GB_DB")!);
            if (Env("GB_USER") is { } user) Users.RemoveAll(u => u.User == user && u.Db == Env("GB_DB"));
            return Ok("GB true\n");
        }
        if (script.Contains("dbStats", StringComparison.Ordinal))
        {
            var names = JsonSerializer.Deserialize<string[]>(Env("GB_DBS")!)!;
            return Ok("GB " + JsonSerializer.Serialize(names.Select(n => new { name = n, bytes = 8192, user = Users.Any(u => u.Db == n) })) + "\n");
        }
        return new ProcessResult(2, "GBERR the stand-in doesn't know this script\n", "");
    }
}
