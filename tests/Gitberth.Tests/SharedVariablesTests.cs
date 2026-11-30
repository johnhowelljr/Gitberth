using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// [B6] Settings › Shared variables: which reach an app (every app's, or the ones it picked; by scope, as its own), that an
/// app's own value and its databases' win, what isn't live yet and whether that needs a build, what an image app's
/// container holds of them, and what the service keeps (encrypted, audited without values) and marks pending.
/// </summary>
public sealed class SharedVariablesTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly AuditLog _audit = new();
    private readonly SharedStore _store;
    private readonly SharedVariableService _shared;
    private readonly int _web, _api, _redis;

    public SharedVariablesTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            // web: a Git app that runs, with its own TZ; api: a Git app never deployed; redis: an app from an image.
            var web = new AppDefinition { Name = "web", Slug = "web", Owner = "acme", Repo = "web", CurrentImage = "gitberth/web:abc1234" };
            web.EnvVars.Add(new EnvVar { Key = "OWN", ProtectedValue = _protector.Protect("the app's own") });
            var api = new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api" };
            var redis = new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, Container = "cache", ImageRef = "redis:8-alpine" };
            db.Apps.AddRange(web, api, redis);
            db.SaveChanges();
            (_web, _api, _redis) = (web.Id, api.Id, redis.Id);
        }
        _store = new SharedStore(_db, _protector);
        _shared = new SharedVariableService(_db, _protector, _store, NullLogger<SharedVariableService>.Instance, audit: _audit);
    }

    public void Dispose() => _connection.Dispose();

    private SharedVariable Row(int id, string key, string value, EnvScope scope = EnvScope.All, bool everyApp = true, bool buildTime = false, params int[] picked) => new()
    {
        Id = id, Key = key, ProtectedValue = _protector.Protect(value), Scope = scope, EveryApp = everyApp, BuildTime = buildTime,
        Apps = picked.Select(a => new SharedVariableApp { SharedVariableId = id, AppId = a }).ToList(),
    };

    private static Dictionary<string, string> Map(IEnumerable<SharedValue> values) => values.ToDictionary(v => v.Key, v => v.Value);

    // ---- The rules ----

    [Fact]
    public void Every_apps_and_picked_ones_reach_an_app_by_scope_and_its_own_value_and_its_databases_win()
    {
        var rows = new List<SharedVariable>
        {
            Row(1, "TZ", "Europe/Berlin"),
            Row(2, "API_URL", "https://api.example.com", everyApp: false, picked: 7),
            Row(3, "API_URL", "https://prod.example.com", EnvScope.Production, everyApp: false, picked: 7),
            Row(4, "PREVIEW_ONLY", "yes", EnvScope.Preview),
            Row(5, "OWN", "shared"),
            Row(6, "DATABASE_URL", "postgres://x:y@db/x"),
        };
        var taken = new HashSet<string> { "OWN", "DATABASE_URL" };

        // Production: every app's, the picked one for production over the one for all deploys; less its own and its database's.
        Assert.Equal(new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["API_URL"] = "https://prod.example.com" },
            Map(SharedEnv.Wanted(rows, 7, preview: false, taken, _protector)));
        // Previews: the one for all deploys, and the previews' own.
        Assert.Equal(new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["API_URL"] = "https://api.example.com", ["PREVIEW_ONLY"] = "yes" },
            Map(SharedEnv.Wanted(rows, 7, preview: true, taken, _protector)));
        // An app that didn't pick API_URL, and a container with no row, get every app's only.
        Assert.Equal(["TZ", "OWN", "DATABASE_URL"], SharedEnv.Wanted(rows, 8, preview: false, new HashSet<string>(), _protector).Select(v => v.Key));
        Assert.Equal(["TZ", "OWN", "DATABASE_URL"], SharedEnv.Wanted(rows, null, preview: false, new HashSet<string>(), _protector).Select(v => v.Key));
        // A URL with a password is secret whatever it's marked; a RAILPACK_ one is always build-time.
        var marked = SharedEnv.Wanted([Row(9, "DATABASE_URL", "postgres://x:y@db/x"), Row(10, "RAILPACK_NODE_VERSION", "22")], 1, false, new HashSet<string>(), _protector);
        Assert.True(marked[0].IsSecret);
        Assert.True(marked[1].BuildTime);
    }

    [Fact]
    public void What_isnt_live_yet_says_what_changed_and_whether_a_build_has_to_run()
    {
        var wanted = new Dictionary<string, string> { ["TZ"] = "Europe/Paris", ["NEW"] = "1", ["VITE_API"] = "b", ["build:VITE_API"] = "b" };
        var applied = new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["OLD"] = "x", ["VITE_API"] = "a", ["build:VITE_API"] = "a" };
        var diff = SharedEnv.Diff(wanted, applied);
        Assert.Equal(["NEW"], diff.Added);
        Assert.Equal(["TZ", "VITE_API"], diff.Changed);
        Assert.Equal(["OLD"], diff.Removed);
        Assert.True(diff.NeedsBuild);
        Assert.Equal("NEW is new; TZ and VITE_API changed; OLD goes", diff.Text);
        Assert.False(SharedEnv.Diff(wanted, wanted).Any);

        // A deploy without a build leaves the build values the last build left; one with a build takes them all.
        var ran = SharedEnv.AfterDeploy(wanted, applied, build: false);
        Assert.Equal("a", ran["build:VITE_API"]);
        Assert.Equal("b", ran["VITE_API"]);
        var diffAfter = SharedEnv.Diff(wanted, ran);
        Assert.False(diffAfter.Runtime);
        Assert.True(diffAfter.NeedsBuild);
        Assert.Equal("Its build doesn't have the newest build-time values yet", diffAfter.Text);
        Assert.False(SharedEnv.Diff(wanted, SharedEnv.AfterDeploy(wanted, applied, build: true)).Any);

        // What Gitberth applied is kept encrypted, and an unreadable one counts as nothing applied.
        var stored = SharedEnv.Write(wanted, _protector)!;
        Assert.DoesNotContain("Europe/Paris", stored);
        Assert.Equal(wanted, SharedEnv.Read(stored, _protector));
        Assert.Empty(SharedEnv.Read("not encrypted", _protector));
        Assert.Null(SharedEnv.Write(new Dictionary<string, string>(), _protector));
    }

    [Fact]
    public void In_an_image_apps_container_a_value_gitberth_didnt_put_there_is_the_apps_own()
    {
        var rows = new List<SharedVariable> { Row(1, "TZ", "Europe/Paris"), Row(2, "SMTP_HOST", "smtp.example.com"), Row(3, "MINE", "shared") };
        // TZ is Gitberth's old value, SMTP_HOST isn't there yet, MINE the app set itself, GONE Gitberth put there before.
        var container = new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["MINE"] = "its own", ["GONE"] = "old", ["OTHER"] = "x" };
        var applied = new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["GONE"] = "old" };
        var own = SharedEnv.OwnInContainer(SharedEnv.InScope(rows, 3, preview: false), container, applied, _protector);
        Assert.Equal(["MINE"], own);
        var wanted = SharedEnv.Map(SharedEnv.Wanted(rows, 3, false, own, _protector), builds: false);
        var there = SharedEnv.InContainer(wanted, applied, container);
        Assert.Equal(new Dictionary<string, string> { ["TZ"] = "Europe/Berlin", ["GONE"] = "old" }, there);
        var diff = SharedEnv.Diff(wanted, there);
        Assert.Equal(["SMTP_HOST"], diff.Added);
        Assert.Equal(["TZ"], diff.Changed);
        Assert.Equal(["GONE"], diff.Removed);
        Assert.False(diff.NeedsBuild);
        // The same value set by hand is the shared one, not the app's own.
        Assert.Empty(SharedEnv.OwnInContainer(rows, new Dictionary<string, string> { ["TZ"] = "Europe/Paris" }, new Dictionary<string, string>(), _protector));
    }

    [Theory]
    [InlineData("", "x", false, "Give it a name")]
    [InlineData("9LIVES", "x", false, "isn't a valid variable name")]
    [InlineData("TZ", "", false, "Give it a value.")]
    [InlineData("RAILPACK_START_CMD", "./run --api-key=s3cr3t-api-key", false, "RAILPACK_START_CMD")]
    public void A_shared_variable_needs_a_name_and_a_value_and_a_railpack_one_cant_be_secret(string key, string value, bool secret, string said) =>
        Assert.Contains(said, SharedEnv.Problem(key, value, secret, isNew: true) ?? "", StringComparison.Ordinal);

    // ---- The service ----

    [Fact]
    public async Task Saving_one_keeps_its_value_encrypted_marks_the_deployed_apps_it_changes_and_audits_no_value()
    {
        var saved = await _shared.SaveAsync(new SharedEdit(null, "SMTP_PASSWORD", "s3cr3t-api-key", Secret: false, BuildTime: false, EnvScope.All, EveryApp: true));
        await using (var db = _db.CreateDbContext())
        {
            var row = await db.SharedVariables.SingleAsync();
            Assert.DoesNotContain("s3cr3t-api-key", row.ProtectedValue);
            // Its name looks secret: it's saved secret, whatever was asked.
            Assert.True(row.IsSecret);
            var web = await db.Apps.SingleAsync(a => a.Id == _web);
            Assert.True(web.ConfigChangePending);
            Assert.False(web.RebuildPending);
            // One that never ran gets it with its first deploy; an image app is applied through its container.
            Assert.False((await db.Apps.SingleAsync(a => a.Id == _api)).ConfigChangePending);
        }
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal("settings.shared-variables.added", entry.Action);
        Assert.Equal("Added the shared variable SMTP_PASSWORD.", entry.Summary);
        Assert.DoesNotContain(entry.Changes!, c => c.To?.Contains("s3cr3t", StringComparison.Ordinal) == true);

        // A build-time one needs a new build; a changed value is said as changed, never shown.
        await _shared.SaveAsync(new SharedEdit(saved.Id, "SMTP_PASSWORD", "tok-9f8e7d6c5b4a", Secret: true, BuildTime: true, EnvScope.All, EveryApp: true));
        await using (var db = _db.CreateDbContext())
            Assert.True((await db.Apps.SingleAsync(a => a.Id == _web)).RebuildPending);
        var changed = _audit.Entries.Last();
        Assert.Equal("settings.shared-variables.changed", changed.Action);
        Assert.Contains(changed.Changes!, c => c.Field == "Value" && c.To == "changed");
        Assert.DoesNotContain(changed.Changes!, c => (c.From + c.To).Contains("tok-9f8e7d6c5b4a", StringComparison.Ordinal));

        // One name and scope once; another scope is another variable.
        var twice = await Assert.ThrowsAsync<ArgumentException>(() => _shared.SaveAsync(new SharedEdit(null, "SMTP_PASSWORD", "x", false, false, EnvScope.All, true)));
        Assert.Equal("There's a shared SMTP_PASSWORD already: edit that one.", twice.Message);
        await _shared.SaveAsync(new SharedEdit(null, "SMTP_PASSWORD", "for-previews", false, false, EnvScope.Preview, true));
        Assert.Equal(2, (await _shared.ListAsync()).Count);
    }

    [Fact]
    public async Task An_app_picks_one_its_own_value_wins_over_it_and_what_isnt_live_is_said_for_each_kind_of_app()
    {
        var picked = await _shared.SaveAsync(new SharedEdit(null, "API_URL", "https://api.example.com", false, false, EnvScope.All, EveryApp: false));
        await _shared.SaveAsync(new SharedEdit(null, "OWN", "shared", false, false, EnvScope.All, EveryApp: true));
        var everyApp = (await _shared.ListAsync()).Single(v => v.Key == "OWN");
        // Every app's can't be picked; a preview's are its parent's.
        Assert.Equal("Every app gets OWN already.", (await Assert.ThrowsAsync<InvalidOperationException>(() => _shared.PickAsync("gb-web", everyApp.Id, true))).Message);

        await _shared.PickAsync("gb-web", picked.Id, true);
        AppDefinition web;
        await using (var db = _db.CreateDbContext())
            web = await db.Apps.Include(a => a.EnvVars).SingleAsync(a => a.Id == _web);
        var forWeb = await _shared.ForAppAsync(Summary(web), web, null, null);
        Assert.Equal([("API_URL", SharedUse.Used, true), ("OWN", SharedUse.OwnWins, false)], forWeb.Rows.Select(r => (r.Variable.Key, r.Use, r.Picked)));
        Assert.True(forWeb.OwnWins("OWN"));
        Assert.Empty(forWeb.Pickable);
        // web runs: API_URL isn't live in it yet, and a deploy without a build makes it live.
        Assert.Equal(["API_URL"], forWeb.Pending.Added);
        var states = await _shared.StatesAsync();
        var state = Assert.Single(states);
        Assert.Equal(("web", "a deploy without a build", "API_URL is new"), (state.Name, state.How, state.Diff.Text));

        // An image app's container: it has OWN as Gitberth put it there, nothing of API_URL (it didn't pick it).
        AppDefinition cache;
        await using (var db = _db.CreateDbContext())
            cache = await db.Apps.SingleAsync(a => a.Id == _redis);
        var container = new List<EnvSetting> { new("OWN", "shared"), new("PATH", "/usr/bin", FromImage: true) };
        var forCache = await _shared.ForAppAsync(Summary(cache), cache, container, null);
        Assert.Equal(["OWN"], forCache.InContainer);
        Assert.False(forCache.Pending.Any);
        Assert.Equal([picked.Id], forCache.Pickable.Select(v => v.Id));
        // Compose made it: it can't take them, and says why.
        var compose = new EditAccess(null, null, null, false, new Network.ComposeService("stack", "app", ["/srv/docker-compose.yml"], "/srv"), new HashSet<SettingField>());
        Assert.StartsWith("Compose made its container (project stack)", (await _shared.ForAppAsync(Summary(cache), cache, container, compose)).CantTake);

        // Let go: web goes without it once that's applied.
        await _shared.PickAsync("gb-web", picked.Id, false);
        Assert.Equal(["app.shared-variables.picked", "app.shared-variables.unpicked"], _audit.Entries.Where(e => e.Action.StartsWith("app.", StringComparison.Ordinal)).Select(e => e.Action));
        Assert.True(await _shared.RemoveAsync(picked.Id));
        Assert.False(await _shared.RemoveAsync(picked.Id));
        Assert.Equal(["OWN"], (await _shared.ListAsync()).Select(v => v.Key));
    }

    private static AppSummary Summary(AppDefinition app) => new(app.ContainerName, app.Id, app.Name, app.ContainerName, app.Source, ContainerRole.App, ImageOrigin.Built,
        app.CurrentImage ?? "", null, AppState.Running, "", "id", [], null, null, null, false, false, null);
}
