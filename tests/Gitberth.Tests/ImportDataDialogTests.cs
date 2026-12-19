using Bunit;
using Gitberth.Backup;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Import data's dialog as someone uses it: the connection string in a masked field the page never writes back, Replace
/// offered only when the database holds something, the copy's result (copied, with what pg_restore went past, or why not),
/// and a connection string it can't read said under the field.
/// </summary>
public class ImportDataDialogTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    // The page, with orb's Postgres database on a server the test answers for: what it holds, the source's version, the copy.
    private sealed record Setup(PageRig Page, PostgresHost Host, DatabaseView Database);

    private static async Task<Setup> PageAsync(long relations, ProcessResult? import = null)
    {
        var page = new PageRig();
        var host = new PostgresHost
        {
            Answers = e =>
                e.Stdin == PostgresSql.Relations ? new ProcessResult(0, $"{relations}\n", "")
                : e.Command[0] == "sh" && e.Command[2].Contains("exec psql", StringComparison.Ordinal) ? new ProcessResult(0, "170004\n", "")
                : e.Command[0] == "sh" && e.Command[2].Contains("pg_dump", StringComparison.Ordinal) ? import ?? new ProcessResult(0, "", "")
                : null,
        };
        var cli = new DockerCli(page.Rig.Options) { Runner = host.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: cli), new SettingsService(page.Rig.Db, page.Rig.Protector), page.Rig.Options,
            NullLogger<DatabaseServers>.Instance);
        page.Services.AddSingleton(new DatabaseService(page.Rig.Db, TestEngines.Home(cli: cli), page.Rig.Protector, servers, page.Rig.Options,
            NullLogger<DatabaseService>.Instance));
        var row = new ManagedDatabase
        {
            AppId = page.Rig.OrbId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Role = "orb", Variable = "DATABASE_URL",
            ProtectedPassword = page.Rig.Protector.Protect("pw-orb"),
        };
        await page.Rig.AddAsync(row);
        return new Setup(page, host, new DatabaseView(row.Id, DatabaseKind.Postgres, "postgres", "orb", "orb", "DATABASE_URL", true, DateTime.UtcNow, "postgres", 8192, null));
    }

    private static Task<IDialogReference> ShowAsync(PageRig page, DatabaseView database) =>
        PageSteps.ShowDialogAsync(page, new DialogParameters<ImportDataDialog> { { d => d.AppId, page.Rig.OrbId }, { d => d.Database, database } },
            new DialogOptions { BackdropClick = false, CloseOnEscapeKey = false });

    private static string Dialog(PageRig page) => PageRig.Text(page.Layer.Find(".mud-dialog"));

    [Fact]
    public async Task The_connection_string_is_masked_and_never_written_back_and_the_copy_says_what_it_did()
    {
        var setup = await PageAsync(relations: 0);
        await using var page = setup.Page;
        var (host, database) = (setup.Host, setup.Database);
        var dialog = await ShowAsync(page, database);
        page.Layer.WaitForAssertion(() => Assert.Contains("Import data into orb", Dialog(page)), Wait);

        // Empty: nothing to replace, so Replace isn't offered; Import waits for a connection string.
        Assert.Empty(page.Layer.FindAll("[data-tip='app.settings.databases.import.replace']"));
        Assert.True(PageRig.Button(page.Layer, "Import").HasAttribute("disabled"));
        var field = page.Layer.Find("#gb-import-source");
        Assert.Equal("password", field.GetAttribute("type"));
        await field.TypeAsync(DatabaseImportPartsTests.Url);
        // What was typed is never written into the page.
        Assert.DoesNotContain("importer-7", page.Layer.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(DatabaseImportPartsTests.Password), page.Layer.Markup, StringComparison.Ordinal);
        Assert.False(page.Layer.Find("#gb-import-source").HasAttribute("value"));

        await PageRig.Button(page.Layer, "Import").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Copied the data from db.example.com into orb.", Dialog(page)), Wait);
        Assert.Contains("Copied", PageRig.Text(page.Layer.Find(".gb-banner-title")));
        Assert.Single(host.Execs, e => e.Command[0] == "sh" && e.Command[2].Contains("pg_dump", StringComparison.Ordinal));
        Assert.DoesNotContain("importer-7", page.Layer.Markup, StringComparison.Ordinal);
        await PageRig.Button(page.Layer, "Close").PressAsync();
        var closed = await dialog.Result.WaitAsync(Wait);
        Assert.False(closed!.Canceled);
        Assert.True(((ImportResult)closed.Data!).Ok);
    }

    [Fact]
    public async Task Replace_is_offered_only_when_the_database_holds_something_and_what_went_past_is_listed()
    {
        var setup = await PageAsync(relations: 4);
        await using var page = setup.Page;
        await ShowAsync(page, setup.Database);
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("button[role=switch][aria-label=\"Replace what's there\"]")), Wait);
        Assert.Contains("orb isn't empty. It's emptied first, and a copy of what it holds is kept in a new file in Gitberth's data folder, under dumps/postgres/, until you delete it.", Dialog(page));

        // Into a database that holds something, only with Replace.
        await page.Layer.Find("#gb-import-source").TypeAsync(DatabaseImportPartsTests.Url);
        Assert.True(PageRig.Button(page.Layer, "Import").HasAttribute("disabled"));
        await page.Layer.Find("button[role=switch][aria-label=\"Replace what's there\"]").PressAsync();
        Assert.False(PageRig.Button(page.Layer, "Replace and import").HasAttribute("disabled"));
        await page.Layer.Find("button[role=switch][aria-label=\"Replace what's there\"]").PressAsync();

        // Into an empty one, what pg_restore went on past is listed under what was copied.
        var other = await PageAsync(relations: 0, import: new ProcessResult(1, "",
            "pg_restore: error: could not execute query: ERROR:  extension \"postgis\" is not available\npg_restore: warning: errors ignored on restore: 1\n"));
        await using var empty = other.Page;
        await ShowAsync(empty, other.Database);
        empty.Layer.WaitForAssertion(() => Assert.Contains("Import data into orb", Dialog(empty)), Wait);
        await empty.Layer.Find("#gb-import-source").TypeAsync(DatabaseImportPartsTests.Url);
        await PageRig.Button(empty.Layer, "Import").PressAsync();
        empty.Layer.WaitForAssertion(() => Assert.Contains("Copied, with some things left out", Dialog(empty)), Wait);
        Assert.Contains("extension \"postgis\" is not available", PageRig.Text(empty.Layer.Find(".gb-import-warnings")));
    }

    [Fact]
    public async Task A_connection_string_it_cant_read_is_said_under_the_field_and_a_copy_that_fails_says_why()
    {
        var setup = await PageAsync(relations: 0, import: new ProcessResult(1, "",
            "pg_dump: error: query failed: ERROR:  permission denied for table secrets\npg_restore: error: could not read from input file: end of file\n"));
        await using var page = setup.Page;
        var (host, database) = (setup.Host, setup.Database);
        var dialog = await ShowAsync(page, database);
        page.Layer.WaitForAssertion(() => Assert.Contains("Import data into orb", Dialog(page)), Wait);

        await page.Layer.Find("#gb-import-source").TypeAsync("mysql://u:p@db/app");
        await PageRig.Button(page.Layer, "Import").PressAsync();
        Assert.Contains(DatabaseUrls.NotPostgres, PageRig.Text(page.Layer.Find(".gb-field-error")));
        Assert.DoesNotContain(host.Execs, e => e.Command[0] == "sh");

        await page.Layer.Find("#gb-import-source").TypeAsync(DatabaseImportPartsTests.Url);
        await PageRig.Button(page.Layer, "Import").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("The copy didn't go through", Dialog(page)), Wait);
        Assert.Contains("pg_dump stopped: permission denied for table secrets", Dialog(page));
        // Back: the form again, its field empty.
        await PageRig.Button(page.Layer, "Back").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-import-source")), Wait);
        Assert.True(PageRig.Button(page.Layer, "Import").HasAttribute("disabled"));
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        Assert.True((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task A_dump_is_uploaded_straight_to_gitberth_then_loaded_with_import_and_a_file_it_wont_take_is_said()
    {
        var page = new PageRig();
        await using var _ = page;
        var host = new PostgresHost { Answers = e => e.Stdin == PostgresSql.Relations ? new ProcessResult(0, "0\n", "") : null };
        var engine = new BackupTestEngine();
        var loaded = new List<(IReadOnlyList<string> Command, string Input)>();
        engine.Exec = async (container, command, stdin, stdout) =>
        {
            var input = new MemoryStream();
            if (stdin is not null) await stdin.CopyToAsync(input);
            loaded.Add((command, System.Text.Encoding.UTF8.GetString(input.ToArray())));
            return new ExecResult(0, "");
        };
        var cli = new DockerCli(page.Rig.Options) { Runner = host.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: cli), new SettingsService(page.Rig.Db, page.Rig.Protector), page.Rig.Options,
            NullLogger<DatabaseServers>.Instance);
        var databases = new DatabaseService(page.Rig.Db, TestEngines.Home(cli: cli, backup: engine), page.Rig.Protector, servers, page.Rig.Options,
            NullLogger<DatabaseService>.Instance);
        page.Services.AddSingleton(databases);
        var row = new ManagedDatabase
        {
            AppId = page.Rig.OrbId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Role = "orb", Variable = "DATABASE_URL",
            ProtectedPassword = page.Rig.Protector.Protect("pw-orb"),
        };
        await page.Rig.AddAsync(row);
        var database = new DatabaseView(row.Id, DatabaseKind.Postgres, "postgres", "orb", "orb", "DATABASE_URL", true, DateTime.UtcNow, "postgres", 8192, null);
        await ShowAsync(page, database);
        page.Layer.WaitForAssertion(() => Assert.Contains("Import data into orb", Dialog(page)), Wait);

        // Upload a dump: a file picker for the formats taken; Import waits for a file.
        await page.Layer.FindAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Upload a dump").PressAsync();
        var picker = page.Layer.Find("#gb-import-file");
        Assert.Equal(("file", ".sql,.gz,.dump,.backup,.tar"), (picker.GetAttribute("type"), picker.GetAttribute("accept")));
        Assert.Contains("up to 2 GB", Dialog(page));
        Assert.True(PageRig.Button(page.Layer, "Import").HasAttribute("disabled"));

        // A file it won't take is said under the field, and never sent.
        await page.Layer.Find("#gb-import-file").ChangeToAsync("C:\\fakepath\\orb.zip");
        Assert.Contains("Upload a .sql, .sql.gz, .dump, .backup or .tar file", page.Layer.Find(".gb-field-error").TextContent);
        Assert.DoesNotContain(page.JSInterop.Invocations, i => i.Identifier == "gitberth.backupUpload");

        // The file goes straight to Gitberth's upload address, with its progress shown.
        await page.Layer.Find("#gb-import-file").ChangeToAsync("C:\\fakepath\\orb.sql.gz");
        var call = Assert.Single(page.JSInterop.Invocations, i => i.Identifier == "gitberth.backupUpload");
        Assert.Equal(("gb-import-file", $"databases/dump-upload?app={page.Rig.OrbId}&database={row.Id}"), ((string)call.Arguments[0]!, (string)call.Arguments[1]!));
        var dialog = page.Layer.FindComponent<ImportDataDialog>();
        await dialog.InvokeAsync(() => dialog.Instance.Uploading(512, 1024));
        page.Layer.WaitForAssertion(() => Assert.Contains("Uploading orb.sql.gz: 512 bytes of 1 KB", Dialog(page)), Wait);
        // What the endpoint keeps, and its answer.
        var gz = new MemoryStream();
        using (var zip = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zip.Write("CREATE TABLE t (id int);\n"u8);
        gz.Position = 0;
        var dump = await databases.ReceiveDumpAsync(page.Rig.OrbId, row.Id, "orb.sql.gz", gz, default);
        await dialog.InvokeAsync(() => dialog.Instance.Uploaded(true, false, 200, $"{{\"id\":\"{dump.Id}\",\"name\":\"orb.sql.gz\",\"size\":{dump.Size}}}"));
        page.Layer.WaitForAssertion(() => Assert.Contains("orb.sql.gz, ", PageRig.Text(page.Layer.Find("#gb-import-uploaded"))), Wait);

        await PageRig.Button(page.Layer, "Import").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Loaded orb.sql.gz into orb.", Dialog(page)), Wait);
        var (command, input) = Assert.Single(loaded);
        // Through sh (a psql that only enters restricted mode, then the one that reads the file), as orb.
        Assert.Equal(("sh", "orb", "CREATE TABLE t (id int);\n"), (command[0], command[4], input));
        Assert.Contains("exec psql", command[2], StringComparison.Ordinal);
        Assert.Null(databases.FindDump(dump.Id, page.Rig.OrbId, row.Id));
        Assert.Contains("Copied", PageRig.Text(page.Layer.Find(".gb-banner-title")));

        // A failed upload says what the endpoint said.
        await PageRig.Button(page.Layer, "Close").PressAsync();
        await ShowAsync(page, database);
        page.Layer.WaitForAssertion(() => Assert.Contains("Import data into orb", Dialog(page)), Wait);
        await page.Layer.FindAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == "Upload a dump").PressAsync();
        var again = page.Layer.FindComponent<ImportDataDialog>();
        await again.InvokeAsync(() => again.Instance.Uploaded(false, false, 400, "The file is larger than 2 GB, the most Gitberth takes in an upload, so it isn't kept."));
        page.Layer.WaitForAssertion(() => Assert.Contains("The file is larger than 2 GB", PageRig.Text(page.Layer.Find(".gb-field-error"))), Wait);
    }
}
