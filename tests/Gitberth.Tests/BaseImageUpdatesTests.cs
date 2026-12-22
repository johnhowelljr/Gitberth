using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Base image updates: what a Dockerfile's FROM lines start from, the digests a build's output names, what's kept, the
/// checks (one per tag), what each app's Base image updates does with a new build, and the setting itself.
/// </summary>
public sealed class BaseImageUpdatesTests : IDisposable
{
    private static readonly string Built = "sha256:" + new string('a', 64);
    private static readonly string Newer = "sha256:" + new string('b', 64);
    private static readonly string Newest = "sha256:" + new string('c', 64);
    private const string Node = "docker.io/library/node:22-alpine";
    private const string Nginx = "docker.io/library/nginx:stable-alpine";

    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.UpdateSteps _steps;
    private readonly ImageKit.Clock _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly UpdateService _updates;
    private readonly List<(int App, string Names)> _rebuilds = [];

    public BaseImageUpdatesTests()
    {
        _steps = new ImageKit.UpdateSteps(_db);
        _updates = new UpdateService(_steps, ImageKit.Images(_engine, _db, ImageKit.Protector()), _db, NullLogger<UpdateService>.Instance) { Time = _clock };
    }

    public void Dispose() => _db.Dispose();

    // ---- FROM lines ----

    [Fact]
    public void Every_stage_is_read_with_its_args_and_stage_names_scratch_and_platform_flags_are_left_out()
    {
        var bases = BaseImages.FromDockerfile("""
            # syntax=docker/dockerfile:1
            ARG NODE=22
            ARG VARIANT="alpine"
            FROM --platform=$BUILDPLATFORM node:${NODE}-${VARIANT} AS deps
            RUN npm ci
            FROM deps AS build
            ARG INSIDE=ignored
            FROM nginx:stable-alpine
            COPY --from=build /app/dist /usr/share/nginx/html
            FROM scratch AS empty
            FROM ghcr.io/acme/tools:1.2 AS tools
            FROM node:22-alpine
            """);

        Assert.Equal([Node, Nginx, "ghcr.io/acme/tools:1.2"], bases.Tags);
        Assert.Empty(bases.Pinned);
    }

    [Fact]
    public void A_tag_pinned_to_a_digest_never_updates_and_an_unknown_variable_is_left_out()
    {
        var bases = BaseImages.FromDockerfile($"""
            FROM node:22@{Built} AS deps
            FROM tonistiigi/xx:${"{"}TARGETARCH{"}"} AS cross
            FROM python:${"{"}PY:-3.12{"}"}-slim
            FROM python
            """);

        Assert.Equal(["docker.io/library/python:3.12-slim", "docker.io/library/python:latest"], bases.Tags);
        Assert.Equal([$"node:22@{Built}"], bases.Pinned);
    }

    [Fact]
    public void A_build_arg_wins_over_an_arg_default_and_continuations_comments_and_heredocs_are_read_past()
    {
        var text = """
            ARG BASE=node:20 \
                # a comment inside the continued line
            ARG TAG=22
            FROM ${BASE} AS one
            RUN <<EOF
            FROM nginx:1.0
            EOF
            FROM node:${TAG}-alpine
            """;

        Assert.Equal(["docker.io/library/node:20", Node], BaseImages.FromDockerfile(text).Tags);
        Assert.Equal(["docker.io/library/node:18", "docker.io/library/node:24-alpine"],
            BaseImages.FromDockerfile(text, new Dictionary<string, string> { ["BASE"] = "node:18", ["TAG"] = "24" }).Tags);
    }

    [Fact]
    public void A_backtick_escape_directive_continues_lines_with_a_backtick()
    {
        var bases = BaseImages.FromDockerfile("# escape=`\nFROM mcr.microsoft.com/dotnet/sdk:10.0 `\n  AS build\nFROM mcr.microsoft.com/dotnet/aspnet:10.0\n");

        Assert.Equal(["mcr.microsoft.com/dotnet/sdk:10.0", "mcr.microsoft.com/dotnet/aspnet:10.0"], bases.Tags);
    }

    [Theory]
    [InlineData("#7 [deps 1/4] FROM docker.io/library/node:22-alpine@sha256:", Node)]
    [InlineData("#7 resolve docker.io/library/node:22-alpine@sha256:", Node)]
    [InlineData("#3 [1/2] FROM localhost:5064/gbe2e/base:1@sha256:", "localhost:5064/gbe2e/base:1")]
    [InlineData("#9 docker-image://ghcr.io/railwayapp/railpack-runtime:latest@sha256:", "ghcr.io/railwayapp/railpack-runtime:latest")]
    public void A_builds_output_names_the_digest_it_used(string prefix, string reference)
    {
        Assert.Equal((reference, Built), BaseImages.Resolved(prefix + Built[7..] + " 0.1s done"));
    }

    [Fact]
    public void Other_lines_name_no_digest_and_kept_bases_carry_what_was_told_and_tried()
    {
        Assert.Null(BaseImages.Resolved("#2 [internal] load metadata for docker.io/library/node:22-alpine"));
        Assert.Null(BaseImages.Resolved("#8 [2/3] RUN npm ci"));
        var collector = new BaseImages.Collector();
        collector.Line($"#5 [1/2] FROM docker.io/library/node:22-alpine@{Built}");

        var before = new List<BaseImage> { new(Node, "sha256:" + new string('0', 64)) { Told = Newer, Tried = Newer } };
        var kept = BaseImages.Record([Node, Nginx], collector.Digests, null, before);

        Assert.Equal([new BaseImage(Node, Built) { Told = Newer, Tried = Newer }, new BaseImage(Nginx, null)], kept);
        Assert.Equal(kept, BaseImages.Read(BaseImages.Write(kept)));
        Assert.Empty(BaseImages.Read("not json"));
        Assert.Null(BaseImages.Write([]));
    }

    // ---- The checks and what each choice does ----

    private async Task<AppDefinition> AppAsync(string slug, UpdatePolicy policy, params BaseImage[] bases)
    {
        var app = new AppDefinition
        {
            Name = slug, Slug = slug, Owner = "acme", Repo = slug, Source = AppSource.Git, BaseImagePolicy = policy, CurrentCommit = new string('1', 40),
            BaseImages = BaseImages.Write(bases),
        };
        return await _db.AddAsync(app);
    }

    private void Registry(string reference, string digest) =>
        _engine.Distribution[reference] = () => new JsonObject { ["Descriptor"] = new JsonObject { ["digest"] = digest } };

    private int Asked(string reference) => _engine.Calls.Count(c => c == $"distribution {reference}");

    private Task<int?> Rebuild(int appId, string names, CancellationToken ct)
    {
        _rebuilds.Add((appId, names));
        return Task.FromResult<int?>(_rebuilds.Count);
    }

    private async Task<BaseImage> KeptAsync(int appId, string reference)
    {
        await using var db = _db.CreateDbContext();
        return BaseImages.Read((await db.Apps.SingleAsync(a => a.Id == appId)).BaseImages).Single(b => b.Reference == reference);
    }

    [Fact]
    public async Task One_check_per_tag_however_many_apps_use_it_and_none_for_an_app_set_to_off()
    {
        await AppAsync("web", UpdatePolicy.Notify, new BaseImage(Node, Built));
        await AppAsync("api", UpdatePolicy.Auto, new BaseImage(Node, Built), new BaseImage(Nginx, Built));
        await AppAsync("docs", UpdatePolicy.Off, new BaseImage("docker.io/library/caddy:2", Built));
        // A base whose digest no build said, and Gitberth's own builds, are never asked.
        await AppAsync("misc", UpdatePolicy.Notify, new BaseImage("docker.io/library/redis:8", null), new BaseImage("docker.io/gitberth/shop:abc1234", Built));
        Registry(Node, Newer);
        Registry(Nginx, Built);

        var checkedNow = await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);

        Assert.Equal([Node, Nginx], checkedNow);
        Assert.Equal((1, 1), (Asked(Node), Asked(Nginx)));
        Assert.Equal(2, _engine.Calls.Count);
        // Not due again within the hours.
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);
        Assert.Equal(2, _engine.Calls.Count);
    }

    [Fact]
    public async Task Tell_me_says_a_new_build_once_and_again_for_the_next_one()
    {
        var web = await AppAsync("web", UpdatePolicy.Notify, new BaseImage(Node, Built));
        Registry(Node, Newer);
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);

        Assert.Empty(await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default));
        await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default);

        var found = Assert.Single(_steps.Activity, a => a.Kind == ActivityKind.UpdateFound);
        Assert.Equal(("gb-web", "node:22-alpine has a new build: Rebuild on its page builds the commit it runs again with it."), (found.Container, found.Text));
        Assert.Equal(Newer, (await KeptAsync(web.Id, Node)).Told);
        Assert.Empty(_rebuilds);
        var status = await _updates.BaseStatusAsync(web.Id);
        Assert.Equal(("Base image update: node:22-alpine", UpdatePolicy.Notify), (status!.Text, status.Policy));

        // The next new build is said once more.
        _clock.Now += TimeSpan.FromHours(7);
        Registry(Node, Newest);
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);
        await _updates.ActOnBasesAsync(windowOpen: false, Rebuild, default);
        Assert.Equal(2, _steps.Activity.Count(a => a.Kind == ActivityKind.UpdateFound));
        Assert.Equal(Newest, (await KeptAsync(web.Id, Node)).Told);
    }

    [Fact]
    public async Task Rebuild_queues_one_rebuild_per_new_build_only_while_the_window_is_open()
    {
        var api = await AppAsync("api", UpdatePolicy.Auto, new BaseImage(Node, Built), new BaseImage(Nginx, Built));
        Registry(Node, Newer);
        Registry(Nginx, Newer);
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);

        // Outside the window it's said, not rebuilt.
        Assert.Empty(await _updates.ActOnBasesAsync(windowOpen: false, Rebuild, default));
        Assert.Empty(_rebuilds);
        Assert.Contains("Gitberth builds the commit it runs again in the automatic updates' hours", Assert.Single(_steps.Activity).Text);

        Assert.Equal(["gb-api"], await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default));
        Assert.Equal([(api.Id, "node:22-alpine and nginx:stable-alpine")], _rebuilds);
        Assert.Equal((Newer, Newer), ((await KeptAsync(api.Id, Node)).Tried, (await KeptAsync(api.Id, Nginx)).Tried));

        // A rebuild that failed keeps the running version: the same new build isn't tried again by itself.
        await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default);
        Assert.Single(_rebuilds);
        Assert.Single(_steps.Activity);
    }

    [Fact]
    public async Task One_apps_rebuild_that_cant_be_queued_never_keeps_the_others_from_theirs()
    {
        var moving = await AppAsync("moving", UpdatePolicy.Auto, new BaseImage(Node, Built));
        var api = await AppAsync("api", UpdatePolicy.Auto, new BaseImage(Node, Built));
        Registry(Node, Newer);
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);

        var queued = await _updates.ActOnBasesAsync(windowOpen: true, (id, names, ct) =>
            id == moving.Id ? throw new InvalidOperationException("moving is moving to a server.") : Rebuild(id, names, ct), default);

        Assert.Equal(["gb-api"], queued);
        Assert.Equal([(api.Id, "node:22-alpine")], _rebuilds);
        // The one that couldn't be queued is tried again on the next look; its new build was told once all the same.
        Assert.Equal(((string?)null, Newer), ((await KeptAsync(moving.Id, Node)).Tried, (await KeptAsync(moving.Id, Node)).Told));
    }

    [Fact]
    public async Task Rebuild_waits_for_a_deploy_under_way_and_never_starts_a_stopped_app()
    {
        var api = await AppAsync("api", UpdatePolicy.Auto, new BaseImage(Node, Built));
        await using (var db = _db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { AppId = api.Id, Trigger = DeployTrigger.Poll, Status = DeployStatus.Building });
            await db.SaveChangesAsync();
        }
        Registry(Node, Newer);
        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default);

        Assert.Empty(await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default));
        await using (var db = _db.CreateDbContext())
        {
            await db.Deployments.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Succeeded));
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        }
        Assert.Empty(await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default));
        Assert.Empty(_rebuilds);
    }

    [Fact]
    public async Task Off_does_nothing_and_a_preview_follows_its_app()
    {
        var parent = await AppAsync("site", UpdatePolicy.Off, new BaseImage(Node, Built));
        var preview = await AppAsync("site-pr-3", UpdatePolicy.Notify, new BaseImage(Node, Built));
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == preview.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ParentAppId, parent.Id));
        Registry(Node, Newer);

        Assert.Empty(await _updates.CheckBasesDueAsync(TimeSpan.FromHours(6), default));
        Assert.Empty(await _updates.ActOnBasesAsync(windowOpen: true, Rebuild, default));
        Assert.Empty(_steps.Activity);
        Assert.Equal(UpdatePolicy.Off, (await _updates.BaseStatusAsync(preview.Id))!.Policy);

        // Check now asks anyway, and the page says what it found.
        var status = await _updates.CheckBasesAsync(parent.Id);
        Assert.Equal((true, "Base image update: node:22-alpine"), (status!.Available, status.Text));
    }

    [Fact]
    public async Task A_registry_that_says_too_many_requests_is_left_alone_for_an_hour()
    {
        await AppAsync("web", UpdatePolicy.Notify, new BaseImage(Node, Built));
        _engine.Distribution[Node] = () => throw new DockerApiException(500, "toomanyrequests: You have reached your pull rate limit.");

        await _updates.CheckBasesDueAsync(TimeSpan.FromHours(1), default);

        await using var db = _db.CreateDbContext();
        var check = await db.ImageChecks.SingleAsync();
        Assert.Equal(_clock.Now.UtcDateTime + UpdateService.RateLimitWait, check.RetryAfter);
        Assert.True(UpdateService.RateLimited(check.Error));
    }

    [Fact]
    public async Task A_built_apps_badge_says_its_base_image_update()
    {
        await AppAsync("web", UpdatePolicy.Notify, new BaseImage(Node, Built));
        await AppAsync("docs", UpdatePolicy.Off, new BaseImage(Node, Built));
        Registry(Node, Newer);
        await _updates.CheckBasesAsync((await _db.CreateDbContext().Apps.SingleAsync(a => a.Slug == "web")).Id);

        var badges = await _updates.BadgesAsync([new UpdateSubject("gb-web", null, null, Git: true), new UpdateSubject("gb-docs", null, null, Git: true)]);

        Assert.Equal("Base image update: node:22-alpine", Assert.Single(badges).Value.Text);
        Assert.Equal("gb-web", badges.Keys.Single());
    }

    // ---- The setting ----

    [Fact]
    public void The_setting_goes_through_the_settings_tab_and_its_change_needs_no_build()
    {
        var app = new AppDefinition { Name = "web", Slug = "web", Source = AppSource.Git };
        var loaded = GitAppSettings.ToGit(app);
        Assert.Equal(UpdatePolicy.Notify, loaded.BaseImages);

        var draft = Components.Apps.GitOptionsDraft.From(loaded);
        draft.BaseImages = UpdatePolicy.Auto;
        Assert.True(draft.SourceDirty);
        Assert.False(draft.NeedsBuild);
        var line = Assert.Single(AppSettingsService.GitLines(loaded, draft.ToOptions()));
        Assert.Equal(("Base image updates", "Tell me", "Rebuild", ApplyKind.Gitberth), (line.Label, line.Before, line.After, line.How));

        GitAppSettings.Apply(app, draft.ToOptions());
        Assert.Equal(UpdatePolicy.Auto, app.BaseImagePolicy);
    }

    [Fact]
    public async Task Settings_updates_keeps_the_default_for_new_apps_and_says_its_change()
    {
        var settings = new SettingsService(_db, ImageKit.Protector());
        Assert.Equal(UpdatePolicy.Notify, await UpdateWatcher.DefaultBasePolicyAsync(settings));

        Assert.Null(await UpdateSettingsSave.SaveAsync(settings, null, 6, "03:00", "05:00", UpdatePolicy.Notify, basePolicy: UpdatePolicy.Auto));
        Assert.Equal(UpdatePolicy.Auto, await UpdateWatcher.DefaultBasePolicyAsync(settings));

        // Saved without it (an older caller), it stays.
        Assert.Null(await UpdateSettingsSave.SaveAsync(settings, null, 6, "03:00", "05:00", UpdatePolicy.Notify));
        Assert.Equal(UpdatePolicy.Auto, await UpdateWatcher.DefaultBasePolicyAsync(settings));
    }

    [Fact]
    public void An_app_from_before_is_set_to_tell_me_and_the_new_columns_come_empty()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate("20261220150000_VercelSwitches");
        OldAppRows.Insert(connection, "inkwell");

        using (var db = new GitberthDb(options))
        {
            db.Database.Migrate();
            var app = db.Apps.Single();
            Assert.Equal((UpdatePolicy.Notify, (string?)null), (app.BaseImagePolicy, app.BaseImages));
            app.BaseImagePolicy = UpdatePolicy.Off;
            db.SaveChanges();
        }
        using (var db = new GitberthDb(options)) Assert.Equal(UpdatePolicy.Off, db.Apps.Single().BaseImagePolicy);
    }

    [Fact]
    public void A_base_image_update_is_worded_as_a_new_build()
    {
        var dep = new Deployment { Trigger = DeployTrigger.BaseImage, RebuiltFor = "node:22-alpine", CommitSha = new string('1', 40) };
        Assert.Equal("Base image update: node:22-alpine", Format.Trigger(dep));
        Assert.Equal("node:22-alpine has a new build", Format.TriggerInLine(dep));
        Assert.Equal("node:22-alpine and nginx:stable-alpine have a new build", BaseImageWords.NewBuild("node:22-alpine and nginx:stable-alpine"));
        Assert.Equal("Queued a rebuild of web (1111111): node:22-alpine has a new build.", Audit.AuditText.Queued("web", dep));
    }
}
