using System.Text.RegularExpressions;
using Gitberth.Agents;
using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// A change the database refuses is said in plain words (<see cref="SaveProblem"/>), never EF Core's "An error occurred
/// while saving the entity changes" or SQLite's "SQLite Error 19: ...": from real SQLite refusals through
/// <see cref="GitberthDb"/> (a name that's taken, and which; the database busy, full, read-only; a row gone or changed
/// meanwhile), every unique value Gitberth keeps, every write that doesn't go through SaveChanges, and an agent's tool.
/// </summary>
public sealed class SaveProblemTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-save-" + Guid.NewGuid().ToString("N")[..8]);

    public SaveProblemTests()
    {
        Directory.CreateDirectory(_dir);
        using var db = New();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string DbPath => Path.Combine(_dir, "gitberth.db");

    private GitberthDb New(string? connection = null) =>
        new(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection ?? $"Data Source={DbPath}").Options);

    private async Task<AppDefinition> AppAsync(string slug)
    {
        await using var db = New();
        var app = new AppDefinition { Name = slug, Slug = slug, Owner = "acme", Repo = slug };
        db.Apps.Add(app);
        await db.SaveChangesAsync();
        return app;
    }

    [Fact]
    public async Task A_network_name_thats_taken_is_named_and_the_refusal_keeps_its_type_its_row_and_SQLites_error()
    {
        await AppAsync("web");
        await using var db = New();
        db.Apps.Add(new AppDefinition { Name = "Web two", Slug = "web", Owner = "acme", Repo = "web2" });

        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Equal("The network name web is taken: another app has it.", refused.Message);
        var sqlite = Assert.IsType<SqliteException>(refused.InnerException);
        Assert.Equal((19, 2067), (sqlite.SqliteErrorCode, sqlite.SqliteExtendedErrorCode));
        Assert.Equal("Web two", Assert.IsType<AppDefinition>(Assert.Single(refused.Entries).Entity).Name);
        // Said again, it says the same.
        Assert.Equal(refused.Message, SaveProblem.Words(refused));
    }

    [Fact]
    public async Task A_write_that_isnt_a_save_says_what_is_taken_without_a_value_it_doesnt_have()
    {
        await AppAsync("web");
        await AppAsync("shop");
        await using var db = New();

        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Apps.Where(a => a.Slug == "shop").ExecuteUpdateAsync(s => s.SetProperty(a => a.Slug, "web")).InPlainWords());

        Assert.Equal("That network name is taken: another app has it.", refused.Message);
        Assert.Equal((19, 2067), (refused.SqliteErrorCode, refused.SqliteExtendedErrorCode));
        // Anything else such a write throws goes as it is.
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.FromException<int>(new InvalidOperationException("Not a refusal.")).InPlainWords());
        Assert.Equal("Not a refusal.", other.Message);
        Assert.Equal(1, await db.Apps.Where(a => a.Slug == "shop").ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, "Shop")).InPlainWords());
    }

    [Fact]
    public async Task Variables_domains_networks_and_sign_ins_that_are_there_already_are_named_and_a_tokens_hash_never_is()
    {
        var web = await AppAsync("web");
        async Task<string> RefusedAsync(Action<GitberthDb> add)
        {
            await using (var first = New())
            {
                add(first);
                await first.SaveChangesAsync();
            }
            await using var again = New();
            add(again);
            return (await Assert.ThrowsAsync<DbUpdateException>(() => again.SaveChangesAsync())).Message;
        }

        Assert.Equal("It has a variable called API_KEY for production already.",
            await RefusedAsync(db => db.EnvVars.Add(new EnvVar { AppId = web.Id, Key = "API_KEY", Scope = EnvScope.Production })));
        Assert.Equal("It has a variable called API_KEY for previews already.",
            await RefusedAsync(db => db.EnvVars.Add(new EnvVar { AppId = web.Id, Key = "API_KEY", Scope = EnvScope.Preview })));
        Assert.Equal("There's a shared variable called REGION already.",
            await RefusedAsync(db => db.SharedVariables.Add(new SharedVariable { Key = "REGION" })));
        Assert.Equal("The domain shop.example.com is in use already.",
            await RefusedAsync(db => db.Domains.Add(new CustomDomain { AppId = web.Id, Hostname = "shop.example.com" })));
        Assert.Equal("There's a sign-in for ghcr.io already.",
            await RefusedAsync(db => db.Registries.Add(new RegistryCredential { Host = "ghcr.io", Username = "acme" })));
        Assert.Equal("It's on the network gitberth already.",
            await RefusedAsync(db => db.AppNetworks.Add(new AppNetwork { AppId = web.Id, Network = "gitberth" })));
        Assert.Equal("sample-pg is on the network gitberth already.",
            await RefusedAsync(db => db.KeptNetworks.Add(new KeptNetwork { ContainerName = "sample-pg", Network = "gitberth" })));
        Assert.Equal("It has a config file at /app/config.json already.",
            await RefusedAsync(db => db.ConfigFiles.Add(new ConfigFile { AppId = web.Id, Path = "/app/config.json" })));
        // A key saved twice at once (a primary key): the other change won.
        Assert.Equal(SaveProblem.Raced, await RefusedAsync(db => db.Settings.Add(new Setting { Key = "updates.window", Value = "03:00-05:00" })));

        const string hash = "0f3c9a1b5e7d2c4f6a8b0d1e3f5a7c9b1d3e5f7a9c1b3d5e7f9a1c3b5d7e9f1a";
        var token = await RefusedAsync(db => db.ApiTokens.Add(new ApiToken { Name = "ci", TokenHash = hash, Prefix = "gbt_0f3c" }));
        Assert.Equal("Its new token happened to match another one, so it wasn't saved. Try again.", token);
        Assert.DoesNotContain(hash, token, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_unique_value_Gitberth_keeps_has_words_of_its_own()
    {
        using var db = New();
        var keys = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName()!;
            var unique = entity.GetIndexes().Where(i => i.IsUnique).Select(i => i.Properties)
                .Concat(entity.GetKeys().Select(k => k.Properties))
                // A number the database gives each row can't clash.
                .Where(columns => columns is not [{ ValueGenerated: ValueGenerated.OnAdd }]);
            keys.AddRange(unique.Select(columns => string.Join(", ", columns.Select(c => $"{table}.{c.GetColumnName()}"))));
        }

        Assert.True(keys.Count >= 15, string.Join("\n", keys));
        Assert.All(keys, key => Assert.NotEqual(SaveProblem.Duplicate, SaveProblem.Words(Unique(key))));
        // One a newer table might have, and SQLite's words when they can't be read: still plain.
        Assert.Equal(SaveProblem.Duplicate, SaveProblem.Words(Unique("Widgets.Name")));
        Assert.Equal(SaveProblem.Duplicate, SaveProblem.Words(new SqliteException("SQLite Error 19: 'UNIQUE constraint failed: index 'by_name''.", 19, 2067)));
    }

    private static SqliteException Unique(string columns) => new($"SQLite Error 19: 'UNIQUE constraint failed: {columns}'.", 19, 2067);

    [Fact]
    public async Task A_database_another_program_holds_is_busy_for_a_moment()
    {
        await using var holder = new SqliteConnection($"Data Source={DbPath}");
        await holder.OpenAsync();
        await using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        // SQLite waits this long for the other program before it gives up (Gitberth's own wait is 30 seconds).
        await using var db = New(new SqliteConnectionStringBuilder { DataSource = DbPath, DefaultTimeout = 1, Pooling = false }.ToString());
        db.Settings.Add(new Setting { Key = "updates.window", Value = "03:00-05:00" });

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());

        Assert.Equal("The database was busy, so the change wasn't saved. Try again in a moment.", refused.Message);
        Assert.Equal(5, Assert.IsType<SqliteException>(refused is DbUpdateException ? refused.InnerException : refused).SqliteErrorCode & 0xFF);
    }

    [Fact]
    public async Task A_full_disk_and_a_read_only_database_are_said_as_such()
    {
        // Full: the file may not grow any more, as on a full disk.
        await using (var connection = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using (var limit = connection.CreateCommand())
            {
                limit.CommandText = "PRAGMA page_count;";
                var pages = Convert.ToInt64(await limit.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                limit.CommandText = $"PRAGMA max_page_count = {pages};";
                await limit.ExecuteNonQueryAsync();
            }
            await using var db = new GitberthDb(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options);
            db.Settings.Add(new Setting { Key = "big", Value = new string('x', 256 * 1024) });

            var full = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());

            Assert.Equal("The disk Gitberth keeps its data on is full, so the change wasn't saved. Free some space, then try again.", full.Message);
        }

        // Read-only: the file can be read but not written.
        await using var reader = New(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        reader.Settings.Add(new Setting { Key = "updates.window", Value = "03:00-05:00" });

        var readOnly = await Assert.ThrowsAnyAsync<Exception>(() => reader.SaveChangesAsync());

        Assert.Equal("Gitberth's database is read-only, so the change wasn't saved. Make its data folder writable, then try again.", readOnly.Message);
        await using var after = New();
        Assert.Empty(await after.Settings.ToListAsync());
    }

    [Fact]
    public async Task A_row_whose_app_went_or_that_changed_meanwhile_isnt_saved_and_says_so()
    {
        // Gone: the app it belongs to was removed meanwhile.
        await using (var db = New())
        {
            db.EnvVars.Add(new EnvVar { AppId = 999, Key = "API_KEY" });
            var gone = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal("The change wasn't saved: what it belongs to was removed in the meantime.", gone.Message);
        }

        // Changed: removed elsewhere after this page read it. A concurrency refusal stays one, with EF Core's own inside.
        await using (var first = New())
        {
            first.Settings.Add(new Setting { Key = "updates.window", Value = "03:00-05:00" });
            await first.SaveChangesAsync();
        }
        await using var page = New();
        var row = await page.Settings.SingleAsync(s => s.Key == "updates.window");
        await using (var other = New())
        {
            other.Settings.Remove(await other.Settings.SingleAsync(s => s.Key == "updates.window"));
            await other.SaveChangesAsync();
        }
        row.Value = "04:00-06:00";

        var changed = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => page.SaveChangesAsync());

        Assert.Equal("It was changed or removed in the meantime, so this change wasn't saved. Try again.", changed.Message);
        Assert.Single(Assert.IsType<DbUpdateConcurrencyException>(changed.InnerException).Entries);
    }

    [Fact]
    public async Task Any_other_refusal_gets_a_general_sentence_that_points_at_the_log_also_from_a_save_that_doesnt_wait()
    {
        await using (var db = New())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_settings BEFORE INSERT ON Settings BEGIN SELECT RAISE(ABORT, 'Not here.'); END;");
        await using var page = New();
        page.Settings.Add(new Setting { Key = "updates.window", Value = "03:00-05:00" });

        var refused = Assert.Throws<DbUpdateException>(() => page.SaveChanges());

        Assert.Equal("The database refused the change, so it wasn't saved. Gitberth's log says why.", refused.Message);
        Assert.Equal((19, 1811), (((SqliteException)refused.InnerException!).SqliteErrorCode, ((SqliteException)refused.InnerException!).SqliteExtendedErrorCode));
        Assert.DoesNotContain("Not here", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_save_whose_commit_is_refused_is_said_too_and_keeps_sqlites_own_exception_and_codes()
    {
        // Another program reads the file in a transaction of its own: the save's change is made, but its commit (EF Core's
        // own, after the change, so SQLite's exception itself, not a DbUpdateException) waits for the reader, then gives up.
        // A full disk shows up there too, in WAL mode, where the pages are written as the change is committed. With a
        // rollback journal (not WAL, which EF Core makes new files with) a reader holds a commit up: the file is switched.
        SqliteConnection.ClearAllPools();
        await using var reader = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await reader.OpenAsync();
        await using (var read = reader.CreateCommand())
        {
            read.CommandText = "PRAGMA journal_mode = DELETE;";
            Assert.Equal("delete", await read.ExecuteScalarAsync());
            read.CommandText = "BEGIN; SELECT count(*) FROM Settings;";
            await read.ExecuteScalarAsync();
        }
        var quick = new SqliteConnectionStringBuilder { DataSource = DbPath, DefaultTimeout = 1, Pooling = false }.ToString();
        // Two changes, so EF Core saves them in a transaction of its own (one change commits as it's made).
        static void Two(GitberthDb db) => db.Settings.AddRange(
            new Setting { Key = "updates.window", Value = "03:00-05:00" }, new Setting { Key = "updates.policy", Value = "notify" });

        await using (var db = New(quick))
        {
            Two(db);
            var refused = await Assert.ThrowsAsync<SqliteException>(() => db.SaveChangesAsync());
            Assert.Equal((SaveProblem.Busy, 5), (refused.Message, refused.SqliteErrorCode & 0xFF));
        }
        using (var db = New(quick))
        {
            Two(db);
            var refused = Assert.Throws<SqliteException>(() => db.SaveChanges());
            Assert.Equal((SaveProblem.Busy, 5), (refused.Message, refused.SqliteErrorCode & 0xFF));
        }

        // Nothing was kept.
        await using (var end = reader.CreateCommand())
        {
            end.CommandText = "ROLLBACK;";
            await end.ExecuteNonQueryAsync();
        }
        await using var after = New();
        Assert.Empty(await after.Settings.ToListAsync());
    }

    [Theory]
    [InlineData(10, 778, "The disk Gitberth keeps its data on couldn't be written to, so the change wasn't saved. Check the disk, then try again.")]
    [InlineData(6, 262, "The database was busy, so the change wasn't saved. Try again in a moment.")]
    [InlineData(3, 3, "Gitberth's database is read-only, so the change wasn't saved. Make its data folder writable, then try again.")]
    [InlineData(11, 11, "The database refused the change, so it wasn't saved. Gitberth's log says why.")]
    [InlineData(19, 1299, "The database refused the change, so it wasn't saved. Gitberth's log says why.")]
    [InlineData(1, 1, "The database refused the change, so it wasn't saved. Gitberth's log says why.")]
    public void What_sqlite_says_is_put_in_plain_words_wherever_it_is_inside(int code, int extended, string words)
    {
        var sqlite = new SqliteException($"SQLite Error {code}: 'something'.", code, extended);

        Assert.Equal(words, SaveProblem.Words(sqlite));
        Assert.Equal(words, SaveProblem.Say(new DbUpdateException("An error occurred while saving the entity changes.", sqlite)));
        Assert.Equal(words, SaveProblem.Say(new InvalidOperationException("Couldn't do it.", new DbUpdateException("x", sqlite))));
    }

    [Fact]
    public void A_failure_that_isnt_the_databases_keeps_its_own_words()
    {
        var docker = new InvalidOperationException("Docker's socket was reset.");

        Assert.Null(SaveProblem.Words(docker));
        Assert.Equal("Docker's socket was reset.", SaveProblem.Say(docker));
        // A save EF Core refused for a reason of its own (no SQLite error inside): the general sentence.
        Assert.Equal(SaveProblem.General, SaveProblem.Say(new DbUpdateException("An error occurred while saving the entity changes.", docker)));
    }

    [Fact]
    public async Task An_agents_tool_whose_save_is_refused_says_why_in_plain_words()
    {
        await using var page = new PageRig();
        await RefuseWritesAsync(page, "Deployments");

        var (status, error) = await page.RefusedAsync("deploy_app", new { app = "orb" });

        Assert.Equal((500, "The database refused the change, so it wasn't saved. Gitberth's log says why."), (status, error));
    }

    // Every write that doesn't go through SaveChanges (ExecuteUpdate, ExecuteDelete) ends in InPlainWords, so its refusal reads
    // as a save's does wherever it's shown.
    [Fact]
    public void Every_write_outside_SaveChanges_says_its_refusal_in_plain_words()
    {
        var src = Path.Combine(HelpTests.RepoRoot, "src", "Gitberth");
        var calls = new List<string>();
        var bare = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                 && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match call in Regex.Matches(text, @"\.(ExecuteUpdate|ExecuteDelete)(Async)?\("))
            {
                var end = ClosingParenthesis(text, call.Index + call.Length - 1);
                var where = $"{Path.GetRelativePath(src, file)}:{text[..call.Index].Count(c => c == '\n') + 1}";
                calls.Add(where);
                if (!text.AsSpan(end + 1).StartsWith(".InPlainWords()", StringComparison.Ordinal)) bare.Add(where);
            }
        }

        Assert.True(calls.Count >= 40, string.Join("\n", calls));
        Assert.Empty(bare);
    }

    private static int ClosingParenthesis(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        throw new InvalidOperationException("No closing parenthesis.");
    }
}
