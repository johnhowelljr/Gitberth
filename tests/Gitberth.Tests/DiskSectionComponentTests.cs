using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Disk;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Settings › Disk as someone uses it: the section when Gitberth's database can't be read, cleaning up by itself turned off
/// and on, how long unused build cache is kept, Clean up now when Docker's disk can't be read after the run, and the images
/// of deleted apps removed only after asking. Docker's disk is a fixed 200 GiB with 150 free.
/// </summary>
public sealed class DiskSectionComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const long GiB = 1L << 30;

    [Fact]
    public async Task A_section_whose_settings_cant_be_read_says_so_in_place()
    {
        await using var page = new PageRig();
        Disk(page, out _);
        await LoseAsync(page, "Settings");
        var cut = page.Show<DiskSection>();

        cut.WaitForAssertion(() => Assert.StartsWith("Settings › Disk couldn't be read: ", Text(cut.Find("#disk .gb-help"))), Wait);
        Assert.Contains("no such table: Settings", Text(cut.Find("#disk .gb-help")));
        Assert.Empty(cut.FindAll("#disk-free"));
    }

    [Fact]
    public async Task Cleaning_up_by_itself_turns_off_and_on_and_a_change_the_database_refuses_puts_the_switch_back()
    {
        await using var page = new PageRig();
        Disk(page, out _);
        var cut = Shown(page);
        var auto = () => cut.Find("#disk button[role=switch]");
        Assert.Equal("true", auto().GetAttribute("aria-checked"));

        await auto().PressAsync();
        Assert.Contains("Gitberth no longer cleans up Docker's disk by itself.", page.Snacks);
        Assert.Equal("false", await page.Rig.Settings.GetAsync(SettingKeys.DiskCleanup));
        cut.WaitForAssertion(() => Assert.Equal("false", auto().GetAttribute("aria-checked")), Wait);

        await auto().PressAsync();
        Assert.Contains("Gitberth cleans up Docker's disk by itself now.", page.Snacks);
        cut.WaitForAssertion(() => Assert.Equal("true", auto().GetAttribute("aria-checked")), Wait);

        // The database takes nothing: said, and the switch shows what's saved (on).
        await RefuseWritesAsync(page, "Settings");
        await auto().PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Couldn't save it: ", page.Said[^1].Text);
        Assert.Equal("true", auto().GetAttribute("aria-checked"));
        Assert.False(auto().HasAttribute("disabled"));
    }

    [Fact]
    public async Task How_long_unused_build_cache_is_kept_is_saved_from_1_to_90_days()
    {
        await using var page = new PageRig();
        Disk(page, out _);
        var cut = Shown(page);
        var days = () => cut.Find("#disk-keep-days");
        var save = () => PageRig.Button(cut.Find("#disk"), "Save");
        Assert.Equal("7", days().GetAttribute("value"));

        days().Change("14");
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved: unused build cache is kept for 14 days."), page.Said[^1]);
        Assert.Equal("14", await page.Rig.Settings.GetAsync(SettingKeys.DiskKeepDays));

        // Not a number: the field keeps the last one.
        days().Change("two weeks");
        Assert.Equal("14", days().GetAttribute("value"));

        days().Change("120");
        await save().PressAsync();
        Assert.Equal((Severity.Warning, "Keep it from 1 to 90 days."), page.Said[^1]);
        Assert.Equal("14", await page.Rig.Settings.GetAsync(SettingKeys.DiskKeepDays));

        await RefuseWritesAsync(page, "Settings");
        days().Change("30");
        await save().PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Couldn't save it: ", page.Said[^1].Text);
        Assert.False(save().HasAttribute("disabled"));
    }

    [Fact]
    public async Task Clean_up_now_whose_disk_cant_be_read_after_the_run_says_it_couldnt()
    {
        await using var page = new PageRig();
        var disk = Disk(page, out var reads);
        var cut = Shown(page);

        // The run reads the disk before and after; the read that follows it fails.
        disk.FailFrom = reads() + 3;
        await PageRig.Button(cut, "Clean up now").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("Couldn't clean up: Docker's disk couldn't be read.", page.Said[^1].Text);
        Assert.False(PageRig.Button(cut, "Clean up now").HasAttribute("disabled"));
    }

    [Fact]
    public async Task The_images_of_deleted_apps_are_listed_and_removed_only_after_asking()
    {
        await using var page = new PageRig();
        Disk(page, out _);
        var images = new List<string> { "gitberth/oldapp:abc1234", "gitberth/oldapp:def5678" };
        page.Rig.Engine.Answers = r => Images(r, images);
        var cut = Shown(page);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[aria-label='Images of deleted apps'] .gb-notirow")), Wait);
        var row = Text(cut.Find("[aria-label='Images of deleted apps'] .gb-notirow"));
        Assert.StartsWith("oldapp ", row);
        Assert.EndsWith("gitberth/oldapp:abc1234, gitberth/oldapp:def5678", row);

        // Asked first: cancelled, nothing goes.
        await AnswerAsync(page, PageRig.Button(cut, "Remove these images"), "Remove the images of deleted apps?", "Cancel");
        Assert.DoesNotContain(page.Rig.Engine.Requests, r => r.StartsWith("DELETE ", StringComparison.Ordinal));

        await AnswerAsync(page, PageRig.Button(cut, "Remove these images"),
            "Docker removes 2 images of apps that are gone: gitberth/oldapp:abc1234, gitberth/oldapp:def5678.", "Remove these images");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[aria-label='Images of deleted apps']")), Wait);
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.Empty(images);
    }

    // ---- helpers ----

    private static string Text(IElement e) => PageRig.Text(e);

    // Docker's disk as the section reads it: 200 GiB with 150 free, until FailFrom reads.
    private sealed class FixedDisk
    {
        public int Reads;
        public int FailFrom = int.MaxValue;

        public DiskSpace Read() => Interlocked.Increment(ref Reads) >= FailFrom
            ? throw new IOException("Docker's disk couldn't be read.")
            : new DiskSpace(150 * GiB, 200 * GiB);
    }

    // The disk cleanup Gitberth runs, on the fixed disk.
    private static FixedDisk Disk(PageRig page, out Func<int> reads)
    {
        var disk = new FixedDisk();
        reads = () => Volatile.Read(ref disk.Reads);
        page.Services.AddSingleton(sp => new DiskCleanup(page.Rig.Home, null, sp.GetRequiredService<DeployPipeline>(), page.Rig.Db, page.Rig.Settings,
            sp.GetRequiredService<DiskSettings>(), page.Rig.AppLocks, sp.GetRequiredService<Notifier>(), sp.GetRequiredService<AttentionBoard>(),
            NullLogger<DiskCleanup>.Instance, page.Audit) { ReadDisk = disk.Read });
        return disk;
    }

    // The section once it has read the disk.
    private static IRenderedComponent<DiskSection> Shown(PageRig page)
    {
        var cut = page.Show<DiskSection>();
        cut.WaitForAssertion(() => Assert.Contains("150.0 GB free of 200.0 GB", Text(cut.Find("#disk-free"))), Wait);
        return cut;
    }

    // Docker's images: the tags given, each its own image of 100 MiB; DELETE /images/{tag} takes one away.
    private static HttpResponseMessage? Images(HttpRequestMessage request, List<string> tags)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path.EndsWith("/system/df", StringComparison.Ordinal))
            lock (tags) return Json(new JsonObject { ["LayersSize"] = 104857600L * tags.Count }.ToJsonString());
        if (request.Method == HttpMethod.Get && path.EndsWith("/images/json", StringComparison.Ordinal))
        {
            JsonArray list;
            lock (tags)
                list = new JsonArray([.. tags.Select((t, i) => (JsonNode)new JsonObject
                {
                    ["Id"] = "sha256:" + new string((char)('a' + i), 64), ["RepoTags"] = new JsonArray(t), ["Size"] = 104857600, ["Created"] = 1764800000,
                })]);
            return Json(list.ToJsonString());
        }
        if (request.Method == HttpMethod.Delete && path.Contains("/images/", StringComparison.Ordinal))
        {
            var tag = Uri.UnescapeDataString(path[(path.IndexOf("/images/", StringComparison.Ordinal) + "/images/".Length)..]);
            lock (tags) tags.Remove(tag);
            return Json(new JsonArray(new JsonObject { ["Untagged"] = tag }).ToJsonString());
        }
        return null;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, page.Layer.Markup), Wait);
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.DoesNotContain(question, page.Layer.Markup), Wait);
    }

    private static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    // The database refuses every change to the table from now on, as a full disk would; it reads as before.
    private static Task RefuseWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));

    // The table is gone: every read and change of it fails.
    private static Task LoseAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");
}
