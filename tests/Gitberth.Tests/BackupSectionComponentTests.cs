using AngleSharp.Dom;
using Bunit;
using Gitberth.Backup;
using Gitberth.Components.Shared;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Settings › Save and restore as someone uses it, with the backup and restore services scripted: a save started with its
/// passphrase (everything stopped or not), and one that doesn't start or whose download never begins; a file uploaded (and
/// cancelled), opened with its passphrase (Enter opens it too), its items picked and restored as they were, replaced after
/// typing restore, or copied under a name of their own; everything restored onto an empty Gitberth; and what the section
/// says when the restore, the automatic backups or the browser can't be read.
/// </summary>
public sealed class BackupSectionComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_save_starts_with_its_passphrase_and_one_that_doesnt_start_says_why()
    {
        await using var page = new PageRig();
        var (backup, _) = StandIns(page);
        var cut = Shown(page);

        await cut.Find("#backup button[role=switch]").PressAsync();
        await PassphraseAsync(cut, "correct horse battery");
        await PageRig.Button(cut, "Save backup").PressAsync();
        Assert.True(backup.Saves[^1].Choice.StopEverything);
        Assert.Equal("correct horse battery", backup.Saves[^1].Passphrase);
        Assert.Equal((Severity.Info, "Saving gitberth-20261204.gbak: your browser downloads it as it's made."), page.Said[^1]);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.download");
        Assert.Equal("Starting the download of gitberth-20261204.gbak…", cut.Find("#bk-progress").TextContent.Trim());

        // Refused as it is (nothing chosen, say), then failing: each said, and nothing saved.
        var again = Shown(page);
        backup.Starts = (_, _) => throw new ArgumentException("Pick something to save.");
        await PassphraseAsync(again, "correct horse battery");
        await PageRig.Button(again, "Save backup").PressAsync();
        Assert.Equal((Severity.Warning, "Pick something to save."), page.Said[^1]);
        backup.Starts = (_, _) => throw new IOException("The disk is full.");
        await PageRig.Button(again, "Save backup").PressAsync();
        Assert.Equal((Severity.Error, "The save didn't start: The disk is full."), page.Said[^1]);
    }

    [Fact]
    public async Task A_save_whose_download_never_starts_says_so_and_one_whose_ticket_ends_is_over()
    {
        await using var page = new PageRig();
        var (backup, _) = StandIns(page);
        backup.Starts = (_, _) => new SaveTicket("old", "gitberth-old.gbak", DateTime.UtcNow.AddSeconds(-1));
        var cut = Shown(page);
        await PassphraseAsync(cut, "correct horse battery");
        await PageRig.Button(cut, "Save backup").PressAsync();
        Eventually(() => Assert.Contains("The download never started, so nothing was saved: save again.", page.Snacks));

        // A download that began: its progress read once, then its ticket gone, and the save is over.
        var once = 0;
        backup.Starts = (_, _) => new SaveTicket("t2", "gitberth-t2.gbak", DateTime.UtcNow.AddMinutes(1));
        backup.Progresses = _ => Interlocked.Increment(ref once) == 1 ? new SaveProgress("Saving", "volume gb-orb-data", 1024, 1, 3, false, null) : null;
        cut.WaitForAssertion(() => Assert.False(cut.Find("#bk-pass").HasAttribute("disabled")), Wait);
        await PassphraseAsync(cut, "correct horse battery");
        cut.WaitForAssertion(() => Assert.False(PageRig.Button(cut, "Save backup").HasAttribute("disabled"),
            $"pass={cut.Find("#bk-pass").GetAttribute("value")} again={cut.Find("#bk-pass-again").GetAttribute("value")} progress={cut.Find("#bk-progress").TextContent.Trim()}"), Wait);
        await PageRig.Button(cut, "Save backup").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("volume gb-orb-data", cut.Find("#bk-progress").TextContent), Wait);
        cut.WaitForAssertion(() => Assert.False(cut.Find("#bk-pass").HasAttribute("disabled")), Wait);
    }

    [Fact]
    public async Task A_file_is_uploaded_opened_with_its_passphrase_and_its_picked_items_restored_after_asking()
    {
        await using var page = new PageRig();
        var (_, restore) = StandIns(page);
        var cut = Shown(page);

        // Chosen, uploading: cancelled from here.
        await cut.Find("#gb-restore-file").ChangeToAsync(@"C:\fakepath\gitberth-old.gbak");
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.backupUpload");
        await cut.InvokeAsync(() => cut.Instance.Uploading(512, 2048));
        cut.WaitForAssertion(() => Assert.Contains("gitberth-old.gbak", PageRig.Text(cut.Find("#backup [role=status] .gb-help"))), Wait);
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.backupUploadCancel");
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, true, 0, null));
        Assert.Contains("The upload was cancelled.", page.Snacks);

        // Uploaded: its passphrase asked for; a wrong one (Enter tries it), a file that isn't a backup, one that can't be read.
        restore.Uploaded = () => 2048;
        await cut.Find("#gb-restore-file").ChangeToAsync(@"C:\fakepath\gitberth-old.gbak");
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, false, 200, null));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#bk-restore-pass")), Wait);
        restore.Checks = _ => new UploadCheck(UploadProblem.WrongPassphrase, null, null);
        cut.Find("#bk-restore-pass").Input("wrong one");
        await cut.Find("#bk-restore-pass").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.NotEmpty(cut.FindAll("#backup .gb-field-error"));
        restore.Checks = _ => new UploadCheck(UploadProblem.NotABackup, "It isn't a Gitberth backup.", null);
        await PageRig.Button(cut, "Open the file").PressAsync();
        Assert.Contains("It isn't a Gitberth backup", PageRig.Text(cut.Find("#backup .gb-banner")));
        restore.Checks = _ => throw new IOException("The file is cut short.");
        await PageRig.Button(cut, "Open the file").PressAsync();
        Assert.Contains("The file couldn't be read: The file is cut short.", PageRig.Text(cut.Find("#backup .gb-banner")));

        // Opened: orb is here (replace it, or copy it under a name), kanban isn't.
        restore.Checks = _ => Opened(everything: false);
        await PageRig.Button(cut, "Open the file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#bk-summary")), Wait);
        var restorePicked = () => PageRig.Button(cut, "Restore the picked items");
        Assert.True(restorePicked().HasAttribute("disabled"));
        await cut.Find("input[aria-label='Restore orb']").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        cut.Find("input[aria-label=\"The name of orb's copy\"]").Input("");
        Assert.NotEmpty(cut.FindAll("#bk-summary .gb-field-error"));
        Assert.True(restorePicked().HasAttribute("disabled"));
        cut.Find("input[aria-label=\"The name of orb's copy\"]").Input("orb-copy");
        Assert.False(restorePicked().HasAttribute("disabled"));
        await cut.FindAll("input[name='bk-how-app:1']")[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "on" });

        // Replacing asks for restore to be typed.
        restore.Starts = (_, _) => throw new InvalidOperationException("A restore is running.");
        var go = restorePicked().PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog input")), Wait);
        page.Layer.Find(".mud-dialog input").Input("restore");
        await PageRig.Button(page.Layer, "Restore").PressAsync();
        await go.WaitAsync(Wait);
        Assert.Equal((Severity.Error, "The restore didn't start: A restore is running."), page.Said[^1]);
        Assert.Equal(RestoreAction.Replace, restore.Started[^1].Picks![0].Action);

        // As a copy: asked plainly, and on to the Restoring page.
        restore.Starts = (_, _) => Task.CompletedTask;
        await cut.FindAll("input[name='bk-how-app:1']")[1].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "on" });
        var copy = restorePicked().PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("orb-copy", page.Layer.Markup), Wait);
        await PageRig.Button(page.Layer, "Restore").PressAsync();
        await copy.WaitAsync(Wait);
        Assert.Equal("http://localhost/restoring?picked=1", page.Nav.Uri);
        Assert.Equal(new RestorePick("app:1", RestoreAction.Copy, "orb-copy"), restore.Started[^1].Picks![0]);

        // The file can't be removed: said.
        restore.Discards = () => throw new IOException("The file is in use.");
        await PageRig.Button(cut, "Remove the file").PressAsync();
        Assert.Equal((Severity.Error, "Couldn't remove it: The file is in use."), page.Said[^1]);
    }

    [Fact]
    public async Task Everything_restored_onto_an_empty_gitberth_asks_for_restore_and_says_when_it_didnt_start()
    {
        await using var page = new PageRig();
        var (_, restore) = StandIns(page);
        restore.Uploaded = () => 2048;
        restore.Checks = _ => Opened(everything: true);
        restore.Starts = (_, _) => throw new InvalidOperationException("The check didn't pass.");
        // The page's watch for the restart can't be stopped the first time (the browser has none), and can the second.
        var noWatch = true;
        page.JSInterop.SetupVoid("gitberth.stopRestartWatch", _ => noWatch).SetException(new JSException("No watch to stop."));
        var cut = Shown(page);
        cut.Find("#bk-restore-pass").Input("correct horse battery");
        await PageRig.Button(cut, "Open the file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#bk-sign-in-note")), Wait);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var go = PageRig.Button(cut, "Restore everything…").PressAsync();
            page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog input")), Wait);
            page.Layer.Find(".mud-dialog input").Input("restore");
            await PageRig.Button(page.Layer, "Restore").PressAsync();
            await go.WaitAsync(Wait);
            page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
            Assert.Equal((Severity.Error, "The restore didn't start: The check didn't pass."), page.Said[^1]);
            Assert.Equal(attempt, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberth.reloadAfterRestart"));
            Assert.Equal(attempt, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberth.stopRestartWatch"));
            Assert.Null(restore.Started[^1].Picks);
            noWatch = false;
        }
        Assert.Equal(2, restore.Started.Count);
    }

    [Fact]
    public async Task An_automatic_backup_is_listed_and_one_that_cant_be_fetched_says_why_and_can_be_listed_again()
    {
        await using var page = new PageRig();
        StandIns(page);
        var share = new UnreadableShare();
        page.Services.AddSingleton(sp => new AutoDestinations(sp.GetRequiredService<Gitberth.Engines.HomeEngine>(), sp.GetRequiredService<Gitberth.Security.SecretProtector>(),
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<GitberthOptions>()) { Open = _ => share });
        var autoBackups = page.Services.GetRequiredService<AutoBackups>();
        await autoBackups.SetPassphraseAsync("correct horse battery", "correct horse battery");
        await autoBackups.SaveAsync((await autoBackups.ConfigAsync()) with { Schedule = AutoSchedule.Daily, At = "03:00", Folder = "/mnt/backups" }, null, null);

        var cut = Shown(page);
        Assert.Contains("Or restore one of the automatic backups at ", PageRig.Text(cut.Find("#ab-restore")));
        await PageRig.Button(cut, "List them").PressAsync();
        var row = cut.Find($"#ab-files li[data-file='{UnreadableShare.Name}']");
        Assert.Equal("Use this one", PageRig.Text(row.QuerySelector("button")!));

        // Its file can't be read from the share: said, nothing is uploaded, and the backups can be listed again.
        await PageRig.Button(cut, "Use this one").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("The share went away", PageRig.Text(cut.Find("#ab-restore .gb-banner"))), Wait);
        Assert.StartsWith("The automatic backups couldn't be read ", PageRig.Text(cut.Find("#ab-restore .gb-banner")));
        Assert.Null(autoBackups.Fetching);
        Assert.Equal(1, share.Reads);
        await PageRig.Button(cut, "List them").PressAsync();
        Assert.Empty(cut.FindAll("#ab-restore .gb-banner"));
        Assert.Single(cut.FindAll("#ab-files li"));
    }

    [Fact]
    public async Task What_the_restore_the_automatic_backups_or_the_browser_cant_do_is_said_in_the_section()
    {
        await using var page = new PageRig();
        var (_, restore) = StandIns(page);
        restore.CantRestoreSays = () => throw new IOException("restore.json can't be read");
        var broken = Shown(page);
        Assert.Equal("Restoring can't be offered: restore.json can't be read.", broken.Find("#bk-cant-restore").TextContent);

        restore.CantRestoreSays = () => "A restore is running.";
        Assert.Equal("A restore is running.", Shown(page).Find("#bk-cant-restore").TextContent);

        // The browser can't take the file: said until dismissed.
        restore.CantRestoreSays = () => null;
        page.JSInterop.SetupVoid("gitberth.backupUpload", _ => true).SetException(new JSException("The file is gone."));
        var cut = Shown(page);
        await cut.Find("#gb-restore-file").ChangeToAsync(@"C:\fakepath\gitberth-old.gbak");
        Assert.Equal("Not uploaded The file wasn't uploaded: The file is gone.", PageRig.Text(cut.Find("#backup .gb-banner")));
        await cut.Find("#backup .gb-banner button").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#backup .gb-banner"));

        // Automatic backups to a folder whose helper can't run here: listing them says why, until dismissed.
        var autoBackups = page.Services.GetRequiredService<AutoBackups>();
        await autoBackups.SetPassphraseAsync("correct horse battery", "correct horse battery");
        await autoBackups.SaveAsync((await autoBackups.ConfigAsync()) with { Schedule = AutoSchedule.Daily, At = "03:00", Folder = "/mnt/backups" }, null, null);
        var auto = Shown(page);
        await PageRig.Button(auto, "List them").PressAsync();
        Assert.StartsWith("The automatic backups couldn't be read ", PageRig.Text(auto.Find("#ab-restore .gb-banner")));
        await auto.Find("#ab-restore .gb-banner button").ClickAsync(new MouseEventArgs());
        Assert.Empty(auto.FindAll("#ab-restore .gb-banner"));

        // Nor can their settings be read: there's nothing to offer.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        page.Services.GetRequiredService<AutoBackups>().GetType().GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(page.Services.GetRequiredService<AutoBackups>(), null);
        Assert.Empty(Shown(page).FindAll("#ab-restore"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_automatic_backup_that_cant_be_told_from_a_forgery_is_restored_only_once_the_owner_says_its_theirs(bool everything)
    {
        await using var page = new PageRig();
        var (_, restore) = StandIns(page);
        restore.Uploaded = () => 2048;
        var opened = Opened(everything);
        restore.Checks = _ => opened with
        {
            Summary = opened.Summary! with { Warnings = [new RestoreWarning(RestoreWarningKind.Unmarked, "Not marked as Gitberth's.", Blocks: false), .. opened.Summary.Warnings] },
        };
        var cut = Shown(page);
        cut.Find("#bk-restore-pass").Input("correct horse battery");
        await PageRig.Button(cut, "Open the file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#bk-summary")), Wait);

        // Said once, whatever is restored; a whole restore's own warnings only for it.
        var banners = cut.FindAll("#bk-summary .gb-banner").Select(PageRig.Text).ToList();
        Assert.Single(banners, b => b.Contains("Can't be told from a forgery", StringComparison.Ordinal) && b.Contains("Not marked as Gitberth's.", StringComparison.Ordinal));
        Assert.Equal(everything ? 2 : 1, banners.Count);

        // Nothing starts until the owner says it's theirs.
        var restoreIt = () => PageRig.Button(cut, everything ? "Restore everything…" : "Restore the picked items");
        if (!everything) await cut.Find("input[aria-label='Restore kanban']").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        Assert.True(restoreIt().HasAttribute("disabled"));
        await cut.Find("#bk-trust-unmarked input").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        Assert.False(restoreIt().HasAttribute("disabled"));
        var go = restoreIt().PressAsync();
        if (everything)
        {
            page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog input")), Wait);
            page.Layer.Find(".mud-dialog input").Input("restore");
        }
        else page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await PageRig.Button(page.Layer, "Restore").PressAsync();
        await go.WaitAsync(Wait);
        Assert.Equal(1, restore.Trusted);
        Assert.Single(restore.Started);
    }

    // ---- helpers ----

    // A destination that lists one automatic backup, whose file can't be read back.
    private sealed class UnreadableShare : IBackupDestination
    {
        public const string Name = "gitberth-auto-ct101-20261203-030000.gbak";

        public int Reads { get; private set; }

        public string Where => "the folder /mnt/backups on this host";

        public Task WriteAsync(string name, Stream content, CancellationToken ct) => throw new DestinationException("The share is read-only.");

        public Task<IReadOnlyList<DestinationFile>> ListAsync(bool headers, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DestinationFile>>([new DestinationFile(Name, 2048, new DateTime(2026, 12, 3, 3, 0, 5, DateTimeKind.Utc), null)]);

        public Task ReadAsync(string name, Stream into, CancellationToken ct)
        {
            Reads++;
            throw new DestinationException("The share went away.");
        }

        public Task DeleteAsync(string name, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static (BackupStandIn Backup, RestoreStandIn Restore) StandIns(PageRig page)
    {
        var backup = new BackupStandIn();
        var restore = new RestoreStandIn();
        page.Services.AddSingleton<IBackupService>(backup);
        page.Services.AddSingleton<IRestoreService>(restore);
        return (backup, restore);
    }

    // The section once it has read what can be saved.
    private static IRenderedComponent<BackupSection> Shown(PageRig page)
    {
        var cut = page.Show<BackupSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#backup .gb-skel")), Wait);
        return cut;
    }

    private static Task PassphraseAsync(IRenderedComponent<BackupSection> cut, string passphrase)
    {
        cut.Find("#bk-pass").Input(passphrase);
        cut.Find("#bk-pass-again").Input(passphrase);
        return Task.CompletedTask;
    }

    // A backup opened: orb, which is here, and kanban, which isn't.
    private static UploadCheck Opened(bool everything) => new(UploadProblem.None, null,
        new BackupSummary("1.12.0", new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc), "ct101", "amd64", "28.5.1",
        [
            new BackupItem("app:1", BackupItemKind.App, "orb", "acme/orb", 120_000_000, false, true, null),
            new BackupItem("volume:gb-orb-data", BackupItemKind.Volume, "gb-orb-data", null, 4_000_000, false, true, "app:1"),
            new BackupItem("app:2", BackupItemKind.App, "kanban", "acme/kanban", null, false, true, null),
        ], everything ? [new RestoreWarning(RestoreWarningKind.TunnelElsewhere, "The old machine may still run cloudflared.", Blocks: false)] : []),
        [new RestoreTarget("app:1", Here: true, CopyName: "orb2", Note: "Port 3000 is taken here: it gets a free one."), new RestoreTarget("app:2", Here: false, "kanban2", null)],
        Everything: everything);

    // What happens without a render (a snackbar from the section's timer): asked again until it holds.
    private static void Eventually(Action holds)
    {
        var until = DateTime.UtcNow + Wait;
        while (true)
        {
            try
            {
                holds();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(50);
            }
        }
    }
}
