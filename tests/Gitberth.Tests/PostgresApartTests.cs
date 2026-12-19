using System.Text;
using Gitberth.Backup;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// A Postgres server saved and restored a database at a time (PostgresApart): its SQL and the reading of Postgres's answers,
/// against what Postgres 14, 16 and 18 really answered (the security review's proof of 2026-12-18).
/// </summary>
public class PostgresApartTests
{
    // What Postgres 18's catalog said of a server with an app's database (settings, privileges, a comment) beside postgres
    // and template1, as psql -t -A prints json_agg.
    private const string Catalog = """
        [{"name" : "app1", "owner" : "app1", "ownerSuper" : false, "encoding" : "UTF8", "collate" : "en_US.utf8", "ctype" : "en_US.utf8", "provider" : "c", "locale" : null, "icuRules" : null, "connectionLimit" : -1, "isTemplate" : false, "grants" : [{"grantee" : "app1", "privilege" : "CONNECT", "grantable" : false}, {"grantee" : "app1", "privilege" : "CREATE", "grantable" : false}, {"grantee" : "app1", "privilege" : "TEMPORARY", "grantable" : false}, {"grantee" : "app2", "privilege" : "CONNECT", "grantable" : false}], "settings" : ["search_path=\"$user\", public, \"My Schema\"","work_mem=8MB"], "roleSettings" : { "app1" : ["statement_timeout=5min"] }, "comment" : "app one's data", "subscriptions" : false},
         {"name" : "postgres", "owner" : "postgres", "ownerSuper" : true, "encoding" : "UTF8", "collate" : "en_US.utf8", "ctype" : "en_US.utf8", "provider" : "c", "locale" : null, "icuRules" : null, "connectionLimit" : -1, "isTemplate" : false, "grants" : null, "settings" : null, "roleSettings" : null, "comment" : "default administrative connection database", "subscriptions" : false}]
        """;

    // pg_restore -l of Postgres 16's postgres database, where app2 (an app's role) made a table.
    private const string ListWithApp2 = """
        ;
        ; Archive created at 2026-12-18 11:27:30 UTC
        ;     dbname: postgres
        ;     TOC Entries: 8
        ;
        ; Selected TOC Entries:
        ;
        3417; 0 0 ACL - SCHEMA public pg_database_owner
        215; 1259 16436 TABLE public app2_note app2
        3409; 0 16436 TABLE DATA public app2_note app2

        """;

    [Fact]
    public void The_catalog_postgres_gives_becomes_the_manifests_databases_with_what_pg_restore_doesnt_make_again()
    {
        var databases = PostgresApart.ParseDatabases(Catalog)!;
        Assert.Equal(["app1", "postgres"], databases.Select(d => d.Name));
        var app1 = PostgresApart.ToSaved(databases[0], "dump/db/1", "app1", [new SavedExtension("pgcrypto", "public")]);
        Assert.Equal(("app1", "dump/db/1", "app1", "app1"), (app1.Name, app1.Part, app1.Owner, app1.DumpedAs));
        Assert.Equal(("UTF8", "en_US.utf8", "en_US.utf8", "c"), (app1.Encoding, app1.Collate, app1.Ctype, app1.Provider));
        Assert.Equal(new SavedGrant("app2", "CONNECT", false), app1.Grants![3]);
        Assert.Equal(["search_path=\"$user\", public, \"My Schema\"", "work_mem=8MB"], app1.Settings);
        Assert.Equal(["statement_timeout=5min"], app1.RoleSettings!["app1"]);
        Assert.Equal("app one's data", app1.Comment);
        Assert.Equal([new SavedExtension("pgcrypto", "public")], app1.Extensions);
        // The default privileges are none of its own; and through the manifest's JSON and back, all of it stays.
        var postgres = PostgresApart.ToSaved(databases[1], "dump/db/2", "postgres", []);
        Assert.Null(postgres.Grants);
        Assert.Null(postgres.Extensions);
        var manifest = new BackupManifest { Databases = [new SavedDatabase("db", "postgres", "postgres", "c", "dump/db", []) { Apart = [app1, postgres] }] };
        var back = BackupManifest.Parse(manifest.ToBytes()).Databases[0].Apart!;
        Assert.Equal(PostgresApart.Replay(app1, "x"), PostgresApart.Replay(back[0], "x"));
        Assert.Equal(PostgresApart.Create(app1, "x", true), PostgresApart.Create(back[0], "x", true));
        Assert.Equal(PostgresApart.Extensions(app1.Extensions!, "app1"), PostgresApart.Extensions(back[0].Extensions!, "app1"));
        Assert.Null(PostgresApart.ParseDatabases("ERROR:  relation \"pg_subscription\" does not exist"));
    }

    [Fact]
    public void A_database_is_made_from_template0_with_its_saved_locale_the_superusers_and_closed_to_public()
    {
        var libc = new SavedPostgresDatabase("shop", "p", "shop", "shop") { Encoding = "UTF8", Collate = "en_US.utf8", Ctype = "en_US.utf8", Provider = "c" };
        Assert.Equal("CREATE DATABASE \"gitberth_restoring_0a1b2c3d4e5f\" TEMPLATE template0 ENCODING 'UTF8' LC_COLLATE 'en_US.utf8' LC_CTYPE 'en_US.utf8';\n"
            + "REVOKE CONNECT, TEMPORARY ON DATABASE \"gitberth_restoring_0a1b2c3d4e5f\" FROM PUBLIC;\n", PostgresApart.Create(libc, "gitberth_restoring_0a1b2c3d4e5f", true));
        Assert.Equal("CREATE DATABASE \"x\" TEMPLATE template0;\nREVOKE CONNECT, TEMPORARY ON DATABASE \"x\" FROM PUBLIC;\n", PostgresApart.Create(libc, "x", false));
        var icu = libc with { Provider = "i", Locale = "de-DE", IcuRules = "&a < b" };
        Assert.Contains(" LOCALE_PROVIDER icu ICU_LOCALE 'de-DE' ICU_RULES '&a < b';", PostgresApart.Create(icu, "x", true), StringComparison.Ordinal);
        Assert.Contains(" LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8';", PostgresApart.Create(libc with { Provider = "b", Locale = "C.UTF-8" }, "x", true), StringComparison.Ordinal);
        // A quote in a saved value stays inside its literal.
        Assert.Contains("LC_COLLATE 'it''s'", PostgresApart.Create(libc with { Collate = "it's" }, "x", true), StringComparison.Ordinal);
    }

    [Fact]
    public void What_pg_restore_doesnt_bring_back_is_made_again_as_saved()
    {
        var app1 = PostgresApart.ToSaved(PostgresApart.ParseDatabases(Catalog)![0], "p", "app1", []) with { ConnectionLimit = 5, IsTemplate = true };
        // What Postgres 14, 16 and 18 took, and gave back as the saved server had them.
        Assert.Equal("""
            REVOKE ALL ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" FROM PUBLIC;
            REVOKE ALL ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" FROM "app1";
            GRANT CONNECT ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" TO "app1";
            GRANT CREATE ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" TO "app1";
            GRANT TEMPORARY ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" TO "app1";
            GRANT CONNECT ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" TO "app2";
            ALTER DATABASE "gitberth_restoring_0a1b2c3d4e5f" SET "search_path" TO '$user', 'public', 'My Schema';
            ALTER DATABASE "gitberth_restoring_0a1b2c3d4e5f" SET "work_mem" TO '8MB';
            ALTER ROLE "app1" IN DATABASE "gitberth_restoring_0a1b2c3d4e5f" SET "statement_timeout" TO '5min';
            COMMENT ON DATABASE "gitberth_restoring_0a1b2c3d4e5f" IS 'app one''s data';
            ALTER DATABASE "gitberth_restoring_0a1b2c3d4e5f" CONNECTION LIMIT 5;
            ALTER DATABASE "gitberth_restoring_0a1b2c3d4e5f" IS_TEMPLATE true;

            """.Replace("\r\n", "\n", StringComparison.Ordinal), PostgresApart.Replay(app1, "gitberth_restoring_0a1b2c3d4e5f"));
        // Default privileges: PUBLIC's again. PUBLIC by name, grant options, and no privilege a database can't have.
        Assert.Equal("REVOKE ALL ON DATABASE \"d\" FROM PUBLIC;\nGRANT CONNECT, TEMPORARY ON DATABASE \"d\" TO PUBLIC;\n",
            PostgresApart.Replay(new SavedPostgresDatabase("d", "p", "o", "o"), "d"));
        var granted = new SavedPostgresDatabase("d", "p", "o", "o") { Grants = [new("", "CONNECT", false), new("ops", "CREATE", true), new("x", "SELECT; DROP DATABASE d", false)] };
        Assert.Equal("REVOKE ALL ON DATABASE \"d\" FROM PUBLIC;\nREVOKE ALL ON DATABASE \"d\" FROM \"o\";\nGRANT CONNECT ON DATABASE \"d\" TO PUBLIC;\n"
            + "GRANT CREATE ON DATABASE \"d\" TO \"ops\" WITH GRANT OPTION;\n", PostgresApart.Replay(granted, "d"));
    }

    [Theory]
    [InlineData("\"$user\", public, \"My Schema\"", new[] { "$user", "public", "My Schema" })]
    [InlineData("a,b", new[] { "a", "b" })]
    [InlineData("  a ,\tb  ", new[] { "a", "b" })]
    [InlineData("\"a\"\"b\", \"\"", new[] { "a\"b", "" })]
    [InlineData("Mixed", new[] { "Mixed" })]
    [InlineData("", new string[0])]
    [InlineData("   ", new string[0])]
    public void A_list_setting_splits_as_postgres_splits_it(string raw, string[] items) => Assert.Equal(items, PostgresApart.SplitList(raw));

    [Theory]
    [InlineData("\"unterminated")]
    [InlineData("a,")]
    [InlineData("a b")]
    [InlineData(",a")]
    [InlineData("\"a\"b")]
    public void A_list_setting_that_isnt_one_isnt_split(string raw) => Assert.Null(PostgresApart.SplitList(raw));

    [Fact]
    public void A_setting_is_set_as_pg_dump_sets_it()
    {
        Assert.Equal("ALTER DATABASE \"d\" SET \"search_path\" TO '$user', 'public';\n", PostgresApart.AlterConfig("DATABASE \"d\"", "search_path=\"$user\", public"));
        Assert.Equal("ALTER DATABASE \"d\" SET \"TimeZone\" TO 'Europe/Berlin';\n", PostgresApart.AlterConfig("DATABASE \"d\"", "TimeZone=Europe/Berlin"));
        // A value is one literal, whatever it holds; a list that isn't one is set as it was given.
        Assert.Equal("ALTER DATABASE \"d\" SET \"app.note\" TO 'a, b''; DROP DATABASE d';\n", PostgresApart.AlterConfig("DATABASE \"d\"", "app.note=a, b'; DROP DATABASE d"));
        Assert.Equal("ALTER DATABASE \"d\" SET \"search_path\" TO '\"broken';\n", PostgresApart.AlterConfig("DATABASE \"d\"", "search_path=\"broken"));
        Assert.Equal("ALTER DATABASE \"d\" SET \"we\"\"ird\" TO '1';\n", PostgresApart.AlterConfig("DATABASE \"d\"", "we\"ird=1"));
        Assert.Equal("", PostgresApart.AlterConfig("DATABASE \"d\"", "nothing"));
        Assert.Equal("", PostgresApart.AlterConfig("DATABASE \"d\"", "=1"));
    }

    [Fact]
    public void Extensions_a_superuser_made_are_made_again_each_in_its_schema_made_for_the_owner()
    {
        Assert.Equal("CREATE EXTENSION IF NOT EXISTS \"pgcrypto\" WITH SCHEMA \"public\";\nCREATE SCHEMA IF NOT EXISTS \"extensions\" AUTHORIZATION \"shop\";\n"
            + "CREATE EXTENSION IF NOT EXISTS \"vector\" WITH SCHEMA \"extensions\";\nCREATE EXTENSION IF NOT EXISTS \"adminpack\" WITH SCHEMA \"pg_catalog\";\n",
            PostgresApart.Extensions([new("pgcrypto", "public"), new("vector", "extensions"), new("adminpack", "pg_catalog")], "shop"));
    }

    [Fact]
    public void A_dumps_list_says_whether_an_apps_role_owns_anything_in_it()
    {
        Assert.True(PostgresApart.HeldBy(ListWithApp2, ["app1", "app2"]));
        Assert.False(PostgresApart.HeldBy(ListWithApp2, ["app1"]));
        // pg_database_owner's public schema, and the list's own lines, are no one's.
        Assert.False(PostgresApart.HeldBy(ListWithApp2.Replace("app2", "postgres", StringComparison.Ordinal), ["app1", "pg_monitor"]));
        // A name with a newline in it is listed with a space; a line that only seems to end in a name counts too.
        Assert.True(PostgresApart.HeldBy("215; 1259 16436 TABLE public t two words\n", ["two\nwords"]));
        Assert.True(PostgresApart.HeldBy("215; 1259 16436 TABLE public t admin app2\r\n", ["app2"]));
        Assert.False(PostgresApart.HeldBy("215; 1259 16436 TABLE public app2 postgres\n", ["app2"]));
    }

    [Fact]
    public void A_restores_problems_are_its_errors_but_those_a_load_expects()
    {
        // What Postgres 16's pg_restore said, loading as an app's role, of an extension a superuser made first: nothing wrong.
        var expected = new ExecResult(1, "pg_restore: error: could not execute query: ERROR:  must be owner of extension pgcrypto\n"
            + "Command was: COMMENT ON EXTENSION pgcrypto IS 'cryptographic functions';\n\n\npg_restore: warning: errors ignored on restore: 1\n");
        Assert.Empty(PostgresApart.Problems(expected, out var fatal));
        Assert.False(fatal);
        Assert.Empty(PostgresApart.Problems(new ExecResult(1, "pg_restore: error: could not execute query: ERROR:  schema \"public\" already exists\n"
            + "pg_restore: warning: errors ignored on restore: 1"), out _));
        // One it went on past, and one that stopped it.
        Assert.Equal(["permission denied for table secrets"], PostgresApart.Problems(new ExecResult(1,
            "pg_restore: error: could not execute query: ERROR:  permission denied for table secrets\npg_restore: warning: errors ignored on restore: 1"), out fatal));
        Assert.False(fatal);
        Assert.Equal(["connection to server on socket \"/var/run/postgresql/.s.PGSQL.5432\" failed: FATAL:  role \"x\" does not exist"],
            PostgresApart.Problems(new ExecResult(1, "pg_restore: error: connection to server on socket \"/var/run/postgresql/.s.PGSQL.5432\" failed: FATAL:  role \"x\" does not exist"), out fatal));
        Assert.True(fatal);
        Assert.Equal(["pg_restore: [archiver] did not find magic string in file header"], PostgresApart.Problems(new ExecResult(1, "pg_restore: [archiver] did not find magic string in file header"), out fatal));
        Assert.True(fatal);
        Assert.Equal(["exit code 137"], PostgresApart.Problems(new ExecResult(137, ""), out fatal));
        Assert.True(fatal);
        Assert.Empty(PostgresApart.Problems(new ExecResult(0, "pg_restore: warning: something"), out fatal));
        Assert.False(fatal);
    }

    [Fact]
    public async Task An_older_dumps_roles_are_its_start_up_to_its_first_database()
    {
        var dump = "--\n-- PostgreSQL database cluster dump\n--\n\\restrict k1\nCREATE ROLE app1;\nALTER ROLE app1 WITH LOGIN;\n"
            + "COMMENT ON ROLE app1 IS 'a\n\\connectish';\n\\unrestrict k1\n\\connect template1\nCREATE TABLE t ();\n\\connect app1\nINSERT INTO t VALUES ();\n";
        var roles = "--\n-- PostgreSQL database cluster dump\n--\n\\restrict k1\nCREATE ROLE app1;\nALTER ROLE app1 WITH LOGIN;\nCOMMENT ON ROLE app1 IS 'a\n\\connectish';\n\\unrestrict k1\n";
        Assert.Equal(roles, Encoding.UTF8.GetString(await PostgresApart.GlobalsAsync(new MemoryStream(Encoding.UTF8.GetBytes(dump)), default)));
        // Read a byte at a time, the same; a \connect that isn't at a line's start isn't one; a dump with none is all roles.
        Assert.Equal(roles, Encoding.UTF8.GetString(await PostgresApart.GlobalsAsync(new Trickle(Encoding.UTF8.GetBytes(dump)), default)));
        Assert.Equal("x \\connect y\n\\conn", Encoding.UTF8.GetString(await PostgresApart.GlobalsAsync(new MemoryStream("x \\connect y\n\\conn"u8.ToArray()), default)));
        // A comment's line that does start so ends it early: less of the roles, never anything past them.
        Assert.Equal("COMMENT ON ROLE a IS 'x\n", Encoding.UTF8.GetString(await PostgresApart.GlobalsAsync(new MemoryStream("COMMENT ON ROLE a IS 'x\n\\connect y';\n\\connect z\n"u8.ToArray()), default)));
        Assert.Equal("", Encoding.UTF8.GetString(await PostgresApart.GlobalsAsync(new MemoryStream("\\connect postgres\n"u8.ToArray()), default)));
    }

    [Fact]
    public void Roles_say_who_has_more_than_an_apps_rights()
    {
        var roles = PostgresApart.ParseRoles("""{ "pg_database_owner" : false, "pg_read_all_data" : true, "pg_monitor" : false, "postgres" : true, "app1" : false }""")!;
        Assert.False(roles.Privileged("app1"));
        Assert.True(roles.Privileged("postgres"));
        // A role that isn't here is never taken for an app's.
        Assert.True(roles.Privileged("gone"));
        Assert.False(roles.Has("gone"));
        Assert.False(roles.SingleTenant);
        Assert.Equal(["pg_monitor", "app1"], roles.Tenants);
        // A server whose only roles that sign in have more: nothing on it can reach more than they have.
        Assert.True(PostgresApart.ParseRoles("""{ "pg_monitor" : false, "postgres" : true, "admin" : true }""")!.SingleTenant);
        Assert.Null(PostgresApart.ParseRoles("psql: error"));
    }

    [Fact]
    public void A_name_goes_to_psql_pg_dump_and_pg_restore_as_a_name_alone()
    {
        Assert.Equal("dbname='shop'", PostgresApart.DbArg("shop"));
        Assert.Equal(@"dbname='host=evil it\'s a \\ name'", PostgresApart.DbArg(@"host=evil it's a \ name"));
        Assert.True(PostgresApart.Leftover("gitberth_restoring_0a1b2c3d4e5f", PostgresApart.Restoring));
        Assert.False(PostgresApart.Leftover("gitberth_restoring_0a1b2c3d4e5", PostgresApart.Restoring));
        Assert.False(PostgresApart.Leftover("gitberth_restoring_0A1B2C3D4E5F", PostgresApart.Restoring));
        Assert.False(PostgresApart.Leftover("shop_restoring_0a1b2c3d4e5f", PostgresApart.Restoring));
        Assert.True(PostgresApart.Leftover("gitberth_loading_0a1b2c3d4e5f", PostgresApart.Loading));
    }

    // A stream that gives a byte a read.
    private sealed class Trickle(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }
}
