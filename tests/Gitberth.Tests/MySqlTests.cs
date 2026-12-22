using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.MoveIn;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// MySQL and MariaDB's pieces that need no server: the SQL and its quoting, the commands and what they're given, the names,
/// the URLs and what Import data takes, the variables an app gets, the dump filter, the accounts a backup keeps, and Move
/// in's choices and rewrites.
/// </summary>
public sealed class MySqlPartsTests
{
    [Fact]
    public void Names_and_texts_are_quoted_so_nothing_in_them_is_read_as_sql()
    {
        Assert.Equal("`shop`", MySqlSql.Ident("shop"));
        Assert.Equal("`a``; DROP DATABASE x; --`", MySqlSql.Ident("a`; DROP DATABASE x; --"));
        Assert.Equal("'it''s'", MySqlSql.Literal("it's"));
        // A backslash escapes in MySQL's default mode: it's doubled, so a password ending in one can't eat the quote.
        Assert.Equal("'back\\\\slash\\\\'", MySqlSql.Literal("back\\slash\\"));
        Assert.Equal("'a\\0b'", MySqlSql.Literal("a\0b"));
        Assert.Equal("'shop'@'%'", MySqlSql.Account("shop"));
    }

    [Fact]
    public void An_apps_user_gets_every_right_on_its_own_database_and_none_beyond()
    {
        var sql = MySqlSql.Create("shop", "shop", "pa'ss");
        Assert.Equal("CREATE DATABASE `shop` CHARACTER SET utf8mb4;\nCREATE USER 'shop'@'%' IDENTIFIED BY 'pa''ss';\nGRANT ALL PRIVILEGES ON `shop`.* TO 'shop'@'%';\n", sql);
        Assert.DoesNotContain("*.*", sql, StringComparison.Ordinal);
        Assert.Equal("DROP DATABASE IF EXISTS `shop`;\nDROP USER IF EXISTS 'shop'@'%';\n", MySqlSql.Drop("shop", "shop"));
        Assert.Equal("DROP DATABASE IF EXISTS `shop`;\n", MySqlSql.Drop("shop", null));
        Assert.Equal("KILL 12;\nKILL 40;\n", MySqlSql.Kill("12\n40\nnot a number\n"));
        Assert.Equal(2, MySqlSql.FailedLine("ERROR 1396 (HY000) at line 2: Operation CREATE USER failed for 'shop'@'%'"));
        Assert.Equal(0, MySqlSql.FailedLine("ERROR 2002 (HY000): Can't connect"));
        Assert.Contains("GRANT ALL PRIVILEGES ON `shop\\_copy`.* TO 'shop_copy'@'%'", MySqlSql.EnsureUser("shop_copy", "shop_copy", "x"));
    }

    [Fact]
    public void A_grant_names_the_apps_database_alone_never_a_pattern_of_it()
    {
        // A database-level grant reads _ and % as wildcards: api-2's user (database api_2) could use apiv2's database, make
        // any database whose name fits api?2, and a name like my_ql reached the server's own mysql (the security review of
        // 2026-12-21). Every grant Gitberth writes escapes them.
        Assert.Equal("CREATE DATABASE `api_2` CHARACTER SET utf8mb4;\nCREATE USER 'api_2'@'%' IDENTIFIED BY 'x';\nGRANT ALL PRIVILEGES ON `api\\_2`.* TO 'api_2'@'%';\n",
            MySqlSql.Create("api_2", "api_2", "x"));
        Assert.EndsWith("GRANT ALL PRIVILEGES ON `my\\_ql`.* TO 'my_ql'@'%';\n", MySqlSql.EnsureUser("my_ql", "my_ql", "x"));
        Assert.Equal("`50\\%\\_off\\\\x`", MySqlSql.GrantName("50%_off\\x"));
        Assert.Equal("`shop`", MySqlSql.GrantName("shop"));
        Assert.False(MySqlSql.IsPattern("shop2"));

        // A grant on the name as a pattern that the user has (an older Gitberth's, a backup's) goes, after its own is given.
        Assert.EndsWith("GRANT ALL PRIVILEGES ON `api\\_2`.* TO 'api_2'@'%';\nREVOKE ALL PRIVILEGES ON `api_2`.* FROM 'api_2'@'%';\n",
            MySqlSql.EnsureUser("api_2", "api_2", "x", ["api\\_2", "api_2"]));
        Assert.DoesNotContain("REVOKE", MySqlSql.EnsureUser("api_2", "api_2", "x", ["api\\_2"]), StringComparison.Ordinal);
        Assert.Equal("GRANT ALL PRIVILEGES ON `my\\_ql`.* TO 'my_ql'@'%';\nREVOKE ALL PRIVILEGES ON `my_ql`.* FROM 'my_ql'@'%';\n", MySqlSql.Escape("my_ql", "my_ql", ["my_ql"]));
        Assert.Equal("", MySqlSql.Escape("shop", "shop", ["shop"]));
        Assert.Equal("", MySqlSql.Escape("api_2", "api_2", ["api\\_2"]));
        Assert.Equal("SELECT User, Db FROM mysql.db WHERE Host = '%' AND User IN ('api_2', 'it''s') ORDER BY User, Db;\n", MySqlSql.DatabaseGrants(["api_2", "it's"]));
        Assert.Equal([("api_2", "api_2"), ("api_2", "api\\_2")], MySqlSql.ParseDatabaseGrants("api_2\tapi_2\napi_2\tapi\\_2\nbad line\n"));

        // A backup an older Gitberth made: its app users' grants on their own database come back on the name alone; anyone
        // else's grants (an account of the owner's own, with a pattern of its own) as they were.
        var shown = "CREATE USER `api_2`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x24\nGRANT USAGE ON *.* TO `api_2`@`%`\n"
            + "GRANT ALL PRIVILEGES ON `api_2`.* TO `api_2`@`%`\nGRANT SELECT ON `report_%`.* TO `analyst`@`%`\nGRANT ALL PRIVILEGES ON `web_3`.* TO 'web_3'@'%'\n";
        var script = MySqlSql.AccountsScript(shown);
        Assert.Contains("GRANT ALL PRIVILEGES ON `api\\_2`.* TO `api_2`@`%`;\n", script, StringComparison.Ordinal);
        Assert.Contains("GRANT ALL PRIVILEGES ON `web\\_3`.* TO 'web_3'@'%';\n", script, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT ON `report_%`.* TO `analyst`@`%`;\n", script, StringComparison.Ordinal);
        Assert.Contains("GRANT USAGE ON *.* TO `api_2`@`%`;\n", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_password_goes_through_the_environment_never_a_command_line()
    {
        foreach (var kind in new[] { DatabaseKind.MySql, DatabaseKind.MariaDb })
        {
            foreach (var command in new[] { MySqlSql.Dump(kind), MySqlSql.Load(kind), MySqlSql.AsUser(kind), MySqlSql.SourceDump(kind, true), MySqlSql.SourceProbe(kind, false) })
            {
                var text = string.Join(' ', command);
                Assert.DoesNotContain("-p", text.Split(' '));
                Assert.DoesNotContain("--password", text, StringComparison.Ordinal);
            }
            var env = MySqlAdmin.UserEnv("shop", "shop", "s3cret");
            Assert.Equal(("shop", "shop", "s3cret"), (env["DB_NAME"], env["DB_USER"], env["MYSQL_PWD"]));
        }
        Assert.Empty(MySqlAdmin.Env(null));
    }

    [Fact]
    public void A_dump_is_one_consistent_read_with_routines_triggers_and_events_and_a_load_runs_no_client_command()
    {
        var mysql = string.Join(' ', MySqlSql.Dump(DatabaseKind.MySql));
        Assert.StartsWith("sh -c exec mysqldump --single-transaction --routines --events --triggers --no-tablespaces --default-character-set=utf8mb4 --set-gtid-purged=OFF -u \"$DB_USER\" -- \"$DB_NAME\"", mysql);
        var maria = string.Join(' ', MySqlSql.Dump(DatabaseKind.MariaDb));
        Assert.StartsWith("sh -c exec mariadb-dump --single-transaction --routines --events --triggers --no-tablespaces --default-character-set=utf8mb4 -u", maria);
        Assert.DoesNotContain("gtid", maria, StringComparison.OrdinalIgnoreCase);
        // --binary-mode: the file's own client commands (system, source, \!) never run, only its SQL.
        Assert.Contains("--binary-mode --force", string.Join(' ', MySqlSql.Load(DatabaseKind.MySql)));
        Assert.Contains("exec mariadb --binary-mode", string.Join(' ', MySqlSql.Load(DatabaseKind.MariaDb)));
        Assert.DoesNotContain("--routines", string.Join(' ', MySqlSql.SourceDump(DatabaseKind.MySql, true, routines: false)));
        Assert.Contains("--ssl-mode=DISABLED", string.Join(' ', MySqlSql.SourceDump(DatabaseKind.MySql, false)));
        Assert.Contains("--skip-ssl", string.Join(' ', MySqlSql.SourceDump(DatabaseKind.MariaDb, false)));
    }

    [Fact]
    public void Only_the_client_is_given_a_time_to_connect_the_dump_tool_has_no_such_option()
    {
        // mysqldump stops at once on an option it doesn't know ("unknown variable 'connect-timeout=15'"): scenario 65 found it.
        foreach (var kind in new[] { DatabaseKind.MySql, DatabaseKind.MariaDb })
        {
            Assert.DoesNotContain("--connect-timeout", string.Join(' ', MySqlSql.SourceDump(kind, true)));
            Assert.DoesNotContain("--connect-timeout", string.Join(' ', MySqlSql.SourceDump(kind, false, routines: false)));
            Assert.Contains("--connect-timeout=15", string.Join(' ', MySqlSql.SourceProbe(kind, true)));
        }
    }

    [Fact]
    public void An_apps_database_name_fits_mysqls_user_names()
    {
        Assert.Equal("my_shop", DatabaseNames.ForApp("my-shop", new HashSet<string>(), MySqlSql.MaxName));
        // A name the server has (a database or a user, any case) is taken: the next number.
        Assert.Equal("mysql_2", DatabaseNames.ForApp("mysql", new HashSet<string>(MySqlSql.SystemDatabases), MySqlSql.MaxName));
        var slug = new string('a', 30) + "-" + new string('b', 20);
        var name = DatabaseNames.ForApp(slug, new HashSet<string>(), MySqlSql.MaxName);
        Assert.True(name.Length <= 32, name);
        var taken = DatabaseNames.ForApp(slug, new HashSet<string> { name }, MySqlSql.MaxName);
        Assert.True(taken.Length <= 32 && taken.EndsWith("_2", StringComparison.Ordinal), taken);
        Assert.True(DatabaseNames.ForPreview("shop", "shop-pr-12345678901234567890123", "shop", new HashSet<string>(), MySqlSql.MaxName).Length <= 32);
    }

    [Fact]
    public void A_mysql_url_is_written_escaped_and_read_back()
    {
        var url = DatabaseUrls.MySql("shop", "p@ss:w/rd?", "mysql", 3306, "shop");
        Assert.Equal("mysql://shop:p%40ss%3Aw%2Frd%3F@mysql:3306/shop", url);
        var parsed = DatabaseUrls.ParseMySql(url)!;
        Assert.Equal(("shop", "p@ss:w/rd?", "mysql", 3306, "shop"), (parsed.User, parsed.Password, parsed.Host, parsed.Port, parsed.Database));
        Assert.NotNull(DatabaseUrls.ParseMySql("mariadb://u:p@h/db"));
        Assert.Null(DatabaseUrls.ParseMySql("postgres://u:p@h/db"));
    }

    [Fact]
    public void Import_data_takes_a_mysql_connection_string_and_says_what_it_needs()
    {
        var (source, refusal) = DatabaseUrls.ReadMySqlSource("mysql://shop_owner:p%40ss@db.example.com/shop_prod");
        Assert.Null(refusal);
        Assert.Equal(new MySqlSource("db.example.com", 3306, "shop_owner", "p@ss", "shop_prod", true), source);
        Assert.Equal("db.example.com:3306/shop_prod", source!.ToString());
        Assert.False(DatabaseUrls.ReadMySqlSource("mysql://u:p@h:3307/d?ssl-mode=DISABLED").Source!.Tls);
        Assert.False(DatabaseUrls.ReadMySqlSource("mysql://u:p@h/d?sslmode=disable").Source!.Tls);
        Assert.True(DatabaseUrls.ReadMySqlSource("mysql://u:p@h/d?sslaccept=strict").Source!.Tls);
        Assert.StartsWith("Paste the connection string", DatabaseUrls.ReadMySqlSource(" ").Refusal);
        Assert.Equal(DatabaseUrls.NotMySql, DatabaseUrls.ReadMySqlSource("postgres://u:p@h/d").Refusal);
        Assert.StartsWith("It names no database", DatabaseUrls.ReadMySqlSource("mysql://u:p@h").Refusal);
        Assert.StartsWith("It names no user", DatabaseUrls.ReadMySqlSource("mysql://h/d").Refusal);
        Assert.StartsWith("70000 isn't a port", DatabaseUrls.ReadMySqlSource("mysql://u:p@h:70000/d").Refusal);
        Assert.Null(DumpFiles.MySqlNameProblem("shop.sql"));
        Assert.Null(DumpFiles.MySqlNameProblem("shop.SQL.GZ"));
        Assert.StartsWith("Upload a .sql or .sql.gz file", DumpFiles.MySqlNameProblem("shop.dump"));
    }

    [Fact]
    public void An_apps_first_mysql_database_gives_mysqls_parts_besides_its_variable()
    {
        var parts = DatabaseService.MySqlParts("mysql://shop:p%40ss@mysql:3306/shop", "the MySQL database shop on mysql", new HashSet<string> { "MYSQL_HOST" });
        Assert.Equal(["MYSQL_URL", "MYSQL_PORT", "MYSQL_USER", "MYSQL_PASSWORD", "MYSQL_DATABASE"], parts.Select(p => p.Key));
        Assert.Equal(("3306", "shop", "p@ss", "shop"), (parts[1].Value, parts[2].Value, parts[3].Value, parts[4].Value));
        // The URL and the password are secrets (masked in logs); the address and names aren't.
        Assert.True(parts[0].Secret && parts[3].Secret);
        Assert.False(parts[1].Secret || parts[2].Secret || parts[4].Secret);
        Assert.Contains("p@ss", parts[3].Secrets);

        var first = new ManagedDatabase { Id = 1, Kind = DatabaseKind.MySql, Name = "shop", Variable = "DATABASE_URL" };
        var second = new ManagedDatabase { Id = 2, Kind = DatabaseKind.MariaDb, Name = "shop", Variable = "MYSQL_DATABASE" };
        Assert.Equal(["DATABASE_URL", "MYSQL_URL", "MYSQL_HOST", "MYSQL_PORT", "MYSQL_USER", "MYSQL_PASSWORD"], DatabaseService.VariablesOf(first, [first, second], onServer: false));
        Assert.Equal(["MYSQL_DATABASE"], DatabaseService.VariablesOf(second, [first, second], onServer: false));
        Assert.Equal(("MySQL", "MariaDB"), (DatabaseService.KindText(DatabaseKind.MySql), DatabaseService.KindText(DatabaseKind.MariaDb)));
        Assert.Equal("the MariaDB database shop on mariadb", DatabaseService.From(new ManagedDatabase { Kind = DatabaseKind.MariaDb, Name = "shop", Server = "mariadb" }));
    }

    [Fact]
    public void What_the_client_answers_is_read_back()
    {
        Assert.Equal(("8.4.7", true), MySqlSql.ParseProbe("8.4.7\tY\tY\n"));
        Assert.Equal(("11.4.9-MariaDB-ubu2404", false), MySqlSql.ParseProbe("11.4.9-MariaDB-ubu2404\tY\tN"));
        Assert.Null(MySqlSql.ParseProbe("ERROR"));
        Assert.Equal("11.4.9", MySqlSql.VersionText("11.4.9-MariaDB-ubu2404"));
        var (databases, users) = MySqlSql.ParseNames("d mysql\nd shop\r\nu root\nu shop\n");
        Assert.Equal(["mysql", "shop"], databases.Order());
        Assert.Equal(["root", "shop"], users.Order());
        Assert.Equal(new Dictionary<string, long> { ["shop"] = 49152, ["empty"] = 0 }, MySqlSql.ParseSizes("shop\t49152\nempty\t0\nnonsense\n"));
        Assert.Equal(["Access denied for user 'shop'@'%' to database 'other'", "Got a packet bigger than 'max_allowed_packet' bytes"],
            MySqlSql.Errors("mysql: [Warning] Using a password\nERROR 1044 (42000) at line 3: Access denied for user 'shop'@'%' to database 'other'\nmysqldump: Got error: 1153: Got a packet bigger than 'max_allowed_packet' bytes"));
        Assert.True(MySqlSql.Fatal("ERROR 1045 (28000): Access denied for user 'shop'@'localhost' (using password: YES)"));
        Assert.False(MySqlSql.Fatal("ERROR 1227 (42000) at line 9: Access denied; you need (at least one of) the SUPER privilege(s)"));
        Assert.Equal([("shop", "%"), ("other", "localhost")], MySqlSql.ParseAccounts("root\t%\nshop\t%\nmysql.sys\tlocalhost\nother\tlocalhost\nhealthcheck\t::1\n"));
    }

    [Fact]
    public void A_backup_keeps_each_account_made_again_with_its_saved_password_and_its_grants()
    {
        var shown = "CREATE USER `shop`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x2441 REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK\n"
            + "GRANT USAGE ON *.* TO `shop`@`%`\nGRANT ALL PRIVILEGES ON `shop`.* TO `shop`@`%`\nnot a statement\n";
        Assert.Equal("CREATE USER IF NOT EXISTS `shop`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x2441 REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK;\n"
            + "ALTER USER `shop`@`%` IDENTIFIED WITH 'caching_sha2_password' AS 0x2441 REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK;\n"
            + "GRANT USAGE ON *.* TO `shop`@`%`;\nGRANT ALL PRIVILEGES ON `shop`.* TO `shop`@`%`;\n", MySqlSql.AccountsScript(shown));
        // MySQL's hashes are asked for in hex, so they read back; MariaDB has no such setting.
        Assert.StartsWith("SET SESSION print_identified_with_as_hex = ON;\nSHOW CREATE USER 'shop'@'%';\nSHOW GRANTS FOR 'shop'@'%';\n", MySqlSql.ShowAccounts(DatabaseKind.MySql, [("shop", "%")]));
        Assert.Equal("SHOW CREATE USER 'o''b'@'%';\nSHOW GRANTS FOR 'o''b'@'%';\n", MySqlSql.ShowAccounts(DatabaseKind.MariaDb, [("o'b", "%")]));
        Assert.Contains("NOT IN ('mysql', 'information_schema', 'performance_schema', 'sys', 'shop_pr_1')", MySqlSql.Databases(["shop_pr_1"]));
    }

    private static async Task<(string Text, MySqlDumpFilter Filter)> FilterAsync(string dump, bool oneDatabase = false)
    {
        var filter = new MySqlDumpFilter(new MemoryStream(Encoding.UTF8.GetBytes(dump))) { OneDatabase = oneDatabase };
        using var reader = new StreamReader(filter);
        return (await reader.ReadToEndAsync(), filter);
    }

    [Fact]
    public async Task A_dump_loses_its_definers_and_what_only_root_may_run_and_its_data_goes_through_untouched()
    {
        var dump = "/*!40101 SET NAMES utf8mb4 */;\n"
            + "/*!50717 SET @@GLOBAL.GTID_PURGED=/*!80000 '+'*/ '3E11FA47-71CA-11E1-9E33-C80AA9429562:1-5,\n"
            + "4E11FA47-71CA-11E1-9E33-C80AA9429562:1-3';\n"
            + "SET @@SESSION.SQL_LOG_BIN= 0;\n"
            + "CREATE TABLE `t` (`id` int);\n"
            + "INSERT INTO `t` VALUES (1,'DEFINER=`root`@`%` in the data');\n"
            + "/*!50013 DEFINER=`root`@`localhost` SQL SECURITY DEFINER */\n"
            + "/*!50003 CREATE*/ /*!50017 DEFINER=`admin`@`%`*/ /*!50003 TRIGGER `tr` BEFORE INSERT ON `t` FOR EACH ROW SET NEW.id = 1 */;;\n"
            + "CREATE DEFINER=`admin`@`10.0.0.%` PROCEDURE `p`()\n"
            + "/*!50106 CREATE*/ /*!50117 DEFINER='admin'@'%'*/ /*!50106 EVENT `e` ON SCHEDULE EVERY 1 DAY DO SELECT 1 */ ;;\n"
            + "CHANGE MASTER TO MASTER_LOG_FILE='binlog.000002', MASTER_LOG_POS=157;\n"
            + "last line without a newline";
        var (text, filter) = await FilterAsync(dump);
        Assert.Equal("/*!40101 SET NAMES utf8mb4 */;\n"
            + "CREATE TABLE `t` (`id` int);\n"
            + "INSERT INTO `t` VALUES (1,'DEFINER=`root`@`%` in the data');\n"
            + "/*!50013 SQL SECURITY DEFINER */\n"
            + "/*!50003 CREATE*/ /*!50017 */ /*!50003 TRIGGER `tr` BEFORE INSERT ON `t` FOR EACH ROW SET NEW.id = 1 */;;\n"
            + "CREATE PROCEDURE `p`()\n"
            + "/*!50106 CREATE*/ /*!50117 */ /*!50106 EVENT `e` ON SCHEDULE EVERY 1 DAY DO SELECT 1 */ ;;\n"
            + "last line without a newline", text);
        Assert.Equal(4, filter.Definers);
        Assert.Equal(3, filter.LeftOutCount);
        Assert.StartsWith("4 DEFINER clauses were taken out, so its views, triggers and routines are the app's user's; 3 statements only root may run were left out (", filter.Said());
    }

    [Fact]
    public async Task A_dump_of_one_database_made_with_databases_goes_into_the_apps_and_more_than_one_is_refused()
    {
        var one = "CREATE DATABASE /*!32312 IF NOT EXISTS*/ `shop_prod` /*!40100 DEFAULT CHARACTER SET utf8mb4 */;\nUSE `shop_prod`;\nCREATE TABLE a (id int);\n";
        var (text, filter) = await FilterAsync(one, oneDatabase: true);
        Assert.Equal("CREATE TABLE a (id int);\n", text);
        Assert.Equal(["shop_prod"], filter.Databases);
        var two = one + "USE `other`;\nCREATE TABLE b (id int);\n";
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => FilterAsync(two, oneDatabase: true));
        Assert.StartsWith("The file holds more than one database (other, shop_prod)", refused.Message);
        // Without it (a backup's or a preview's copy, which never hold either), nothing is left out.
        Assert.Equal(one, (await FilterAsync(one)).Text);
        Assert.Null((await FilterAsync("SELECT 1;\n")).Filter.Said());
    }

    [Fact]
    public async Task A_line_too_long_to_hold_goes_through_as_it_is()
    {
        var big = "CREATE PROCEDURE DEFINER=`x`@`y` " + new string('z', MySqlDumpFilter.MaxLine + 10);
        var (text, filter) = await FilterAsync(big + "\nDEFINER=`a`@`b` short\n");
        Assert.Equal(big + "\nshort\n", text);
        Assert.Equal(1, filter.Definers);
    }

    [Fact]
    public void Move_in_copies_a_mysql_database_and_rewrites_its_variables_without_tls()
    {
        Assert.Equal(DatabaseKind.MySql, MoveInService.DatabaseKindOf(DatastoreKind.MySql));
        var store = new MoveDatastore { Key = "mysql", Kind = DatastoreKind.MySql, Name = "shop", Pick = DataChoice.Copy };
        Assert.Equal(DataChoice.Copy, MoveInService.ChoiceOf(store));
        Assert.True(MoveInService.NeedsServer(store));
        Assert.Equal("mysql://shop:pw@mysql:3306/shop?connection_limit=5&charset=utf8mb4",
            MovedUrls.MySql("mysql://shop:pw@mysql:3306/shop", "mysql://old:x@aws.connect.psdb.cloud/shop?sslaccept=strict&connection_limit=5&ssl-mode=REQUIRED&charset=utf8mb4&ssl={\"rejectUnauthorized\":true}"));
        Assert.Equal("mysql://shop:pw@mysql:3306/shop", MovedUrls.MySql("mysql://shop:pw@mysql:3306/shop", "not a url"));
        var url = "mysql://shop:p%40ss@mysql:3306/shop";
        Assert.Equal("mysql", MoveInService.PartOf(url, DatastorePart.Host, DatastoreKind.MySql));
        Assert.Equal("3306", MoveInService.PartOf("mysql://shop:x@mysql/shop", DatastorePart.Port, DatastoreKind.MySql));
        Assert.Equal("p@ss", MoveInService.PartOf(url, DatastorePart.Password, DatastoreKind.MySql));
        Assert.Equal("shop", MoveInService.PartOf(url, DatastorePart.Database, DatastoreKind.MySql));
        Assert.Equal(url + "?charset=utf8", MoveInService.MovedValue(url, "mysql://a:b@c/d?charset=utf8&sslaccept=strict", DatastorePart.Url, DatastoreKind.MySql));
    }

    [Fact]
    public void A_project_whose_variables_name_a_mysql_is_copied_and_code_on_planetscales_driver_keeps_it_there()
    {
        var notes = new List<MoveNote>();
        var stores = Gitberth.MoveIn.Hosts.MoveVariables.Kept([("web", "DATABASE_URL", "mysql://u:p@db.example.com/shop"), ("web", "MONGO_URL", "mongodb://m/x")], notes);
        var mysql = stores.Single(s => s.Kind == DatastoreKind.MySql);
        Assert.Equal(("shop", "mysql://u:p@db.example.com/shop", DataChoice.Copy, null), (mysql.Name, mysql.Url, mysql.Suggested, mysql.Unreachable));
        // A MongoDB is copied too, since Gitberth makes them (MongoTests).
        Assert.Equal(DataChoice.Copy, stores.Single(s => s.Kind == DatastoreKind.Mongo).Suggested);
        Assert.DoesNotContain(notes, n => n.Text.Contains("MySQL", StringComparison.Ordinal));

        var project = new MoveProject
        {
            Host = HostKind.Vercel, Id = "p", Name = "shop",
            Services = [new MoveService { Key = "web", Name = "web", Role = ServiceRole.Web, Code = new MoveCode("https://github.com/acme/shop") }],
            Datastores = [mysql],
        };
        var copy = ComesUp.HintOf(project, mysql, new Dictionary<string, AppCode>());
        Assert.Equal(DataChoice.Copy, copy.Choice);
        Assert.Equal(HostDrivers.PlanetScaleDriver, HostDrivers.MySqlDriverIn(["@planetscale/database", "react"]));
        var keep = ComesUp.HintOf(project, mysql, new Dictionary<string, AppCode> { ["web"] = new([], MySqlDriver: HostDrivers.PlanetScaleDriver) });
        Assert.Equal(DataChoice.Keep, keep.Choice);
        Assert.Contains("PlanetScale's serverless driver (@planetscale/database)", keep.Why, StringComparison.Ordinal);
        // Copied here all the same: the review says the app can't reach it.
        mysql.Pick = DataChoice.Copy;
        mysql.Server = "mysql";
        var point = Assert.Single(ComesUp.Points(project, new Dictionary<string, AppCode> { ["web"] = new([], MySqlDriver: HostDrivers.PlanetScaleDriver) }, []),
            p => p.Text.StartsWith("shop would be made here", StringComparison.Ordinal));
        Assert.True(point.Stops);
        Assert.Equal("shop would be made here, where web can't reach it: PlanetScale's serverless driver (@planetscale/database) only reaches PlanetScale. "
            + "Keep it there, or switch to mysql2 first.", point.Text);
    }
}

/// <summary>
/// An app's MySQL and MariaDB databases against a stand-in for the servers' containers (their client answers the SQL it's
/// given on standard input): what's made and with what rights, what the app gets, and what goes when it's removed.
/// </summary>
public sealed class MySqlServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-my-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Factory _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly MySqlHost _host = new();
    private readonly DatabaseService _service;
    private readonly SettingsService _settings;
    private readonly int _shopId;

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public MySqlServiceTests()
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
        var settings = _settings = new SettingsService(_db, _protector);
        var home = TestEngines.Home(cli: docker);
        var postgres = new DatabaseServers(home, settings, options, NullLogger<DatabaseServers>.Instance);
        var mysql = new MySqlServers(home, settings, options, NullLogger<MySqlServers>.Instance);
        _service = new DatabaseService(_db, home, _protector, postgres, options, NullLogger<DatabaseService>.Instance, mysqlServers: mysql);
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
    public async Task An_app_gets_a_database_and_a_user_that_reaches_only_it_and_its_url_and_parts()
    {
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));

        Assert.True(done.Ok, done.Message);
        Assert.StartsWith("Added the database shop on mysql.", done.Message);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((DatabaseKind.MySql, "mysql", "shop", "shop", "DATABASE_URL", true), (row.Kind, row.Server, row.Name, row.Role, row.Variable, row.Created));
        var password = _protector.Unprotect(row.ProtectedPassword);
        Assert.Equal(32, password.Length);
        // Made as root (its password in MYSQL_PWD, never on a command line), the user's rights on its own database alone.
        var create = Assert.Single(_host.Execs, e => e.Stdin?.StartsWith("CREATE DATABASE", StringComparison.Ordinal) == true);
        Assert.Equal(["mysql", "-uroot", "-N", "-B", "-r", "--default-character-set=utf8mb4"], create.Command);
        Assert.Equal("rootpass", create.Environment!["MYSQL_PWD"]);
        Assert.Equal(MySqlSql.Create("shop", "shop", password), create.Stdin);
        Assert.DoesNotContain(_host.Execs.SelectMany(e => e.Command), a => a.Contains(password, StringComparison.Ordinal));

        var values = await _service.ValuesAsync(_shopId);
        Assert.Equal(["DATABASE_URL", "MYSQL_URL", "MYSQL_HOST", "MYSQL_PORT", "MYSQL_USER", "MYSQL_PASSWORD", "MYSQL_DATABASE"], values.Select(v => v.Key));
        Assert.Equal($"mysql://shop:{password}@mysql:3306/shop", values[0].Value);
        Assert.Equal(values[0].Value, values[1].Value);
        Assert.Equal(("mysql", "3306", "shop", password, "shop"), (values[2].Value, values[3].Value, values[4].Value, values[5].Value, values[6].Value));
        Assert.Contains(password, values[0].Secrets);
        Assert.Equal($"mysql://shop:{password}@mysql:3306/shop", await _service.ConnectionStringAsync(_shopId, row.Id));
    }

    [Fact]
    public async Task Once_after_the_update_a_grant_that_named_an_apps_database_as_a_pattern_names_it_alone()
    {
        // Databases an older Gitberth made: api_2's and web_3's users were granted their names as patterns, shop's needs nothing.
        await using (var db = _db.CreateDbContext())
        {
            foreach (var name in new[] { "api_2", "shop", "web_3" })
                db.ManagedDatabases.Add(new ManagedDatabase { AppId = _shopId, Kind = DatabaseKind.MySql, Server = "mysql", Name = name, Role = name, Variable = "DATABASE_URL" });
            await db.SaveChangesAsync();
        }
        _host.Grants.AddRange([("api_2", "api_2"), ("shop", "shop"), ("web_3", "web_3"), ("web_3", "web\\_3")]);
        var once = new MySqlGrantsOnce(new Lazy<DatabaseService>(() => _service), _settings, NullLogger<MySqlGrantsOnce>.Instance);

        Assert.True(await once.RunOnceAsync(CancellationToken.None));

        Assert.Equal([("api_2", "api\\_2"), ("shop", "shop"), ("web_3", "web\\_3")], _host.Grants.OrderBy(g => g.User, StringComparer.Ordinal).ToList());
        var fix = _host.Execs.Single(e => e.Stdin?.StartsWith("GRANT", StringComparison.Ordinal) == true).Stdin;
        Assert.Equal(MySqlSql.Escape("api_2", "api_2", ["api_2"]) + MySqlSql.Escape("web_3", "web_3", ["web_3", "web\\_3"]), fix);
        Assert.Equal("1", await _settings.GetAsync(SettingKeys.MySqlGrantsEscaped));

        // Done once: nothing's asked again.
        var asked = _host.Execs.Count;
        Assert.Equal(0, await _service.EscapeMySqlGrantsAsync(CancellationToken.None));
        Assert.DoesNotContain(_host.Execs.Skip(asked), e => e.Stdin?.StartsWith("GRANT", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_mariadb_database_goes_on_a_mariadb_server_and_a_server_of_the_other_kind_is_refused()
    {
        _host.Containers.Add(new MySqlHost.Server("mariadb", "mariadb:11.4", "11.4.9-MariaDB-ubu2404"));
        var wrong = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MariaDb, "DATABASE_URL", "mysql"));
        Assert.False(wrong.Ok);
        Assert.Equal("mysql is a MySQL server, not a MariaDB one.", wrong.Message);

        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MariaDb, "MARIADB_URL"));
        Assert.True(done.Ok, done.Message);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((DatabaseKind.MariaDb, "mariadb"), (row.Kind, row.Server));
        Assert.Contains(_host.Execs, e => e.Container == "mariadb" && e.Command[0] == "mariadb");
    }

    [Fact]
    public async Task Without_a_server_it_says_where_to_make_one_and_an_app_on_a_server_is_refused()
    {
        _host.Containers.Clear();
        var none = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        Assert.Equal(DatabaseService.NoMySqlServer(DatabaseKind.MySql), none.Message);

        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "Far", Slug = "far", Owner = "acme", Repo = "far", EngineId = "pve" });
            await db.SaveChangesAsync();
        }
        var far = await _service.AddAsync("gb-far", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        Assert.Equal(DatabaseService.MySqlOnServerRefusal(DatabaseKind.MySql), far.Message);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Removed_with_its_data_its_sessions_end_and_its_database_and_user_are_dropped_else_both_stay()
    {
        var kept = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        var removed = await _service.RemoveAsync(_shopId, kept.DatabaseId!.Value, deleteData: false);
        Assert.True(removed.Ok, removed.Message);
        Assert.Contains("its data stays on mysql", removed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_host.Execs, e => e.Stdin?.Contains("DROP", StringComparison.Ordinal) == true);
        Assert.Contains("shop", _host.Databases);

        var made = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        var name = (await RowsAsync()).Single().Name;
        Assert.Equal("shop_2", name);
        var deleted = await _service.RemoveAsync(_shopId, made.DatabaseId!.Value, deleteData: true);
        Assert.True(deleted.Ok, deleted.Message);
        var sessions = _host.Execs.FindIndex(e => e.Stdin == MySqlSql.Sessions("shop_2"));
        var drop = _host.Execs.FindIndex(e => e.Stdin == MySqlSql.Drop("shop_2", "shop_2"));
        Assert.True(sessions >= 0 && drop > sessions, "the user's sessions end before its database goes");
        Assert.Contains(_host.Execs, e => e.Stdin == "KILL 77;\n");
        Assert.DoesNotContain("shop_2", _host.Databases);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_create_that_fails_after_its_database_was_made_takes_the_database_back()
    {
        _host.UserTaken = true;
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        Assert.False(done.Ok);
        Assert.StartsWith("mysql refused the database shop: Operation CREATE USER failed", done.Message);
        Assert.Contains(_host.Execs, e => e.Stdin == MySqlSql.Drop("shop", null));
        Assert.DoesNotContain("shop", _host.Databases);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Its_size_and_the_server_it_reaches_are_listed()
    {
        await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        var view = Assert.Single(await _service.ListAsync(_shopId));
        Assert.Equal(("MySQL", "mysql", (long?)49152, (string?)null), (view.KindText, view.Host, view.SizeBytes, view.Problem));
        var sizes = Assert.Single(_host.Execs, e => e.Stdin?.Contains("information_schema_stats_expiry", StringComparison.Ordinal) == true);
        Assert.Contains("WHERE s.SCHEMA_NAME IN ('shop')", sizes.Stdin, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_data_refuses_what_it_cant_take_before_anything_changes()
    {
        var added = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.MySql, "DATABASE_URL"));
        var id = added.DatabaseId!.Value;
        Assert.Equal(DatabaseUrls.NotMySql, (await _service.ImportAsync(_shopId, id, "postgres://u:p@db.example.com/shop", replace: false)).Message);
        Assert.Equal("That's shop's own connection string: give the one of the database to copy from.",
            (await _service.ImportAsync(_shopId, id, "mysql://shop:x@mysql:3306/shop", replace: false)).Message);
        Assert.Equal("localhost would be mysql itself, where the copy runs: give the address the database is reached at from this host.",
            (await _service.ImportAsync(_shopId, id, "mysql://u:p@localhost/other", replace: false)).Message);
        var file = await Assert.ThrowsAsync<UploadRefusedException>(() => _service.ReceiveDumpAsync(_shopId, id, "shop.dump", new MemoryStream([1]), CancellationToken.None));
        Assert.StartsWith("Upload a .sql or .sql.gz file", file.Message);
        Assert.DoesNotContain(_host.Execs, e => e.Command.Contains("--binary-mode"));
    }
}

/// <summary>A stand-in for this host's MySQL and MariaDB containers: docker ps and inspect, and the client's answers.</summary>
internal sealed class MySqlHost
{
    public sealed record Exec(string Container, IReadOnlyList<string> Command, string? Stdin, IReadOnlyDictionary<string, string>? Environment);

    public sealed record Server(string Name, string Image, string Version);

    public List<Server> Containers { get; } = [new("mysql", "mysql:8.4", "8.4.7")];
    public HashSet<string> Databases { get; } = ["mysql", "information_schema", "performance_schema", "sys"];
    public HashSet<string> Users { get; } = ["root", "mysql.sys"];
    public List<Exec> Execs { get; } = [];
    /// <summary>The database-level grants (mysql.db's User and Db), as GRANT and REVOKE leave them.</summary>
    public List<(string User, string Db)> Grants { get; } = [];
    /// <summary>The user already exists: a create fails at its second statement.</summary>
    public bool UserTaken { get; set; }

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
                    ["Names"] = c.Name, ["State"] = "running", ["Status"] = "Up 1 hour", ["Image"] = c.Image, ["Ports"] = "3306/tcp", ["Labels"] = "", ["Command"] = "docker-entrypoint.sh mysqld", ["ID"] = "id-" + c.Name,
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
            ["Env"] = new JsonArray(c.Name == "mariadb" ? "MARIADB_ROOT_PASSWORD=rootpass" : "MYSQL_ROOT_PASSWORD=rootpass"),
            ["Labels"] = new JsonObject(),
            ["ExposedPorts"] = new JsonObject { ["3306/tcp"] = new JsonObject() },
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
        var sql = options?.Stdin ?? "";
        Execs.Add(new Exec(container, command, options?.Stdin, options?.Environment));
        var server = Containers.First(c => c.Name == container);
        if (sql == MySqlSql.Probe) return Ok($"{server.Version}\tY\tY\n");
        if (sql == MySqlSql.Names) return Ok(string.Concat(Databases.Select(d => $"d {d}\n")) + string.Concat(Users.Select(u => $"u {u}\n")));
        if (sql.StartsWith("CREATE DATABASE", StringComparison.Ordinal))
        {
            var database = Regex.Match(sql, "CREATE DATABASE `([^`]+)`").Groups[1].Value;
            var user = Regex.Match(sql, "CREATE USER '([^']+)'").Groups[1].Value;
            Databases.Add(database);
            if (UserTaken) return new ProcessResult(1, "", $"ERROR 1396 (HY000) at line 2: Operation CREATE USER failed for '{user}'@'%'");
            Users.Add(user);
            return Ok();
        }
        if (sql.StartsWith("SELECT User, Db FROM mysql.db", StringComparison.Ordinal))
        {
            var users = Regex.Matches(Regex.Match(sql, "IN \\(([^)]*)\\)").Groups[1].Value, "'([^']*)'").Select(m => m.Groups[1].Value).ToHashSet();
            return Ok(string.Concat(Grants.Where(g => users.Contains(g.User)).Select(g => $"{g.User}\t{g.Db}\n")));
        }
        if (sql.StartsWith("GRANT ALL PRIVILEGES ON", StringComparison.Ordinal))
        {
            // Ident's quoting: a backtick doubled; a grant's escapes stay in the name as mysql.db keeps it.
            foreach (Match m in Regex.Matches(sql, "(GRANT ALL PRIVILEGES ON|REVOKE ALL PRIVILEGES ON) `((?:[^`]|``)+)`\\.\\* (?:TO|FROM) '([^']+)'@'%';"))
            {
                var grant = (m.Groups[3].Value, m.Groups[2].Value.Replace("``", "`"));
                if (m.Groups[1].Value.StartsWith("GRANT", StringComparison.Ordinal)) { if (!Grants.Contains(grant)) Grants.Add(grant); }
                else Grants.Remove(grant);
            }
            return Ok();
        }
        if (sql.StartsWith("SELECT ID FROM information_schema.PROCESSLIST", StringComparison.Ordinal)) return Ok("77\n");
        if (sql.StartsWith("KILL", StringComparison.Ordinal)) return Ok();
        if (sql.StartsWith("DROP DATABASE", StringComparison.Ordinal))
        {
            foreach (Match m in Regex.Matches(sql, "DROP DATABASE IF EXISTS `([^`]+)`")) Databases.Remove(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(sql, "DROP USER IF EXISTS '([^']+)'")) Users.Remove(m.Groups[1].Value);
            return Ok();
        }
        if (sql.Contains("information_schema.SCHEMATA s", StringComparison.Ordinal))
            return Ok(string.Concat(Regex.Matches(sql, "IN \\(([^)]*)\\)")[0].Groups[1].Value.Split(", ").Select(n => n.Trim('\'')).Where(Databases.Contains).Select(d => $"{d}\t49152\n")));
        return new ProcessResult(1, "", "ERROR 1064 (42000): the stand-in doesn't know this script");
    }
}
