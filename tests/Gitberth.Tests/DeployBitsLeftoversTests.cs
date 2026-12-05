using System.Net.Sockets;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gitberth.Tests;

/// <summary>
/// Deploy's small parts: a build filter pattern as it was written; the build secrets' key made by two builds at once; the
/// reporter that reports nowhere; the watcher's record of an app and of a repo it can't reach; an app's traits from a repo
/// with a package.json that isn't JSON and a source file that can't be read.
/// </summary>
public sealed class DeployBitsLeftoversTests
{
    [Fact]
    public void A_build_filter_pattern_keeps_the_text_it_was_written_as()
    {
        Assert.Equal("docs/**", PathPattern.Parse("  docs/**  ").Text);
        Assert.Equal("..", PathPattern.Parse("..").Text);
    }

    // Before the first save: another build saves its own key, as if it had made one at the same moment.
    private sealed class Racer(Func<Task> before) : SaveChangesInterceptor
    {
        private int _saves;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saves) == 1) await before();
            return result;
        }
    }

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    [Fact]
    public async Task Two_builds_making_the_secrets_key_at_once_both_use_the_one_that_was_saved()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var plain = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options);
        await using (var db = plain.CreateDbContext())
            await db.Database.EnsureCreatedAsync();
        var protector = ImageKit.Protector();
        var theirs = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var racing = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).AddInterceptors(new Racer(async () =>
        {
            await using var other = plain.CreateDbContext();
            other.Settings.Add(new Setting { Key = SettingKeys.BuildSecretsKey, Value = protector.Protect(Convert.ToBase64String(theirs)) });
            await other.SaveChangesAsync();
        })).Options);

        Assert.Equal(theirs, await BuildSecrets.KeyAsync(racing, protector));
        Assert.Equal(theirs, await BuildSecrets.KeyAsync(plain, protector));
    }

    [Fact]
    public async Task The_reporter_that_reports_nowhere_takes_both_ends_of_a_deploy()
    {
        var reporter = new NoDeployReporter();
        var report = new DeployReport(1, 2, DeployTrigger.Manual, "1d2948c", DeployStatus.Succeeded, null);

        await reporter.StartedAsync(report, default);
        await reporter.FinishedAsync(report, default);
    }

    [Fact]
    public void The_watcher_keeps_each_apps_last_look_and_waits_out_a_repo_it_couldnt_reach()
    {
        var state = new WatchState();
        Assert.Null(state.Get(7));
        state.Record(7, "1d2948cc693a6d766f2145dc07e52dc2c8f718ae", null);
        Assert.Equal("1d2948cc693a6d766f2145dc07e52dc2c8f718ae", state.Get(7)!.RemoteSha);

        state.Failed("acme/site");
        Assert.True(state.InBackoff("acme/site"));
        state.Succeeded("acme/site");
        Assert.False(state.InBackoff("acme/site"));
    }

    [Fact]
    public void An_apps_traits_skip_a_package_json_that_isnt_JSON_and_a_source_file_that_cant_be_read()
    {
        var root = Path.Combine(Path.GetTempPath(), "gitberth-traits-" + Guid.NewGuid().ToString("N")[..8]);
        var app = Path.Combine(root, "apps", "web");
        try
        {
            Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(app, "package.json"), """{"name":"web","dependencies":{"next":"15.0.0","@acme/auth":"workspace:*"}}""");
            Directory.CreateDirectory(Path.Combine(root, "packages", "aaa-broken"));
            File.WriteAllText(Path.Combine(root, "packages", "aaa-broken", "package.json"), "{ not json");
            Directory.CreateDirectory(Path.Combine(root, "packages", "auth"));
            File.WriteAllText(Path.Combine(root, "packages", "auth", "package.json"), """{"name":"@acme/auth","dependencies":{"next-auth":"5.0.0"}}""");
            File.WriteAllText(Path.Combine(app, "page.tsx"), "export default function Page() { return null; }");
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            // A source file that can't be read (a socket where it was): left out (Linux).
            if (OperatingSystem.IsLinux()) socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(app, "probe.ts")));

            var traits = VercelEnv.Detect(app, root);

            Assert.True(traits.AuthJs);
            Assert.False(traits.ChecksVercel);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
