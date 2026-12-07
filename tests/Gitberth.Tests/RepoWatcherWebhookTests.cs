using System.Collections.Concurrent;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A repo whose webhook works tells Gitberth about a push at once, so the watcher asks it for its branches only every 10
/// minutes, in case a delivery was lost; a delivery, Check now, a webhook the keeper finds failing, a word of the keeper's
/// that ran out and a push the watcher found without a delivery each put it back on the watcher's own interval or ask it
/// at once. Every other repo is asked at each pass, as before.
/// </summary>
public sealed class RepoWatcherWebhookTests : IDisposable
{
    private readonly AppsRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // git ls-remote as a stand-in, counted by repo: the repos' only branch is one no app runs, so nothing deploys.
    private sealed class Remotes
    {
        private readonly ConcurrentDictionary<string, int> _asked = new(StringComparer.Ordinal);

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
        {
            if (args.Count > 0 && args[0] == "ls-remote") _asked.AddOrUpdate(args[^1], 1, (_, n) => n + 1);
            return Task.FromResult(new ProcessResult(0, $"ref: refs/heads/elsewhere\tHEAD\n{new string('a', 40)}\trefs/heads/elsewhere\n", ""));
        }

        public int Of(string repo) => _asked.Where(a => a.Key.Contains(repo, StringComparison.Ordinal)).Sum(a => a.Value);
    }

    [Fact]
    public async Task A_repo_whose_webhook_works_is_asked_every_ten_minutes_unless_a_delivery_check_now_or_a_failing_hook_asks_sooner()
    {
        var remotes = new Remotes();
        var git = new GitClient(_rig.Options, _rig.Settings) { Runner = remotes.RunAsync };
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var state = new WatchState { Now = () => now };
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, state, NullLogger<RepoWatcher>.Instance);
        (int Orb, int Kanban) Asked() => (remotes.Of("acme/orb"), remotes.Of("acme/kanban"));
        async Task PassAsync(TimeSpan after)
        {
            now += after;
            await watcher.CheckAsync(CancellationToken.None);
        }

        // orb's webhook works; kanban has none. The first pass asks both.
        state.WebhookWorks("acme", "orb", true);
        await PassAsync(TimeSpan.Zero);
        Assert.Equal((1, 1), Asked());

        // 30 seconds on: kanban is asked again, orb isn't (its pushes come in by the webhook).
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((1, 2), Asked());

        // A delivery about orb: asked at once.
        state.CheckNowFromWebhook("acme", "orb");
        await PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal((2, 3), Asked());

        // The keeper says again that it works. Nine minutes on: not yet; ten: its look in case a delivery was lost.
        state.WebhookWorks("acme", "orb", true);
        await PassAsync(TimeSpan.FromMinutes(9));
        Assert.Equal(2, Asked().Orb);
        await PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(3, Asked().Orb);

        // Check now (the interval or a token saved): every repo, orb too.
        state.CheckNow();
        await PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(4, Asked().Orb);

        // The keeper finds its webhook failing: back on the interval at once.
        state.WebhookWorks("acme", "orb", false);
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(5, Asked().Orb);

        // Working again: skipped. Then no look of the keeper's says so for longer than its word holds (the webhooks turned
        // off, say): asked at each pass again.
        state.WebhookWorks("acme", "orb", true);
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(5, Asked().Orb);
        await PassAsync(WatchState.WebhookWordHolds);
        Assert.Equal(6, Asked().Orb);
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(7, Asked().Orb);

        // Turned off from Settings: every repo's word goes at once.
        state.WebhookWorks("acme", "orb", true);
        state.ForgetWebhooks();
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(8, Asked().Orb);
        Assert.False(state.HasWebhook("acme", "orb"));
    }

    // git ls-remote as a stand-in whose branches move: each repo's only branch (one no app runs, so nothing deploys) at the
    // commit the test pushes. During runs while a repo is asked (a delivery that comes mid-look, say); Throws fails one.
    private sealed class MovingRemotes
    {
        private readonly ConcurrentDictionary<string, int> _asked = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, char> _commit = new(StringComparer.Ordinal);
        public Action<string>? During { get; set; }
        public string? Throws { get; set; }

        public void Push(string repo, char commit) => _commit[repo] = commit;

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
        {
            var repo = new[] { "acme/orb", "acme/kanban" }.FirstOrDefault(r => args[^1].Contains(r, StringComparison.Ordinal)) ?? args[^1];
            if (args.Count > 0 && args[0] == "ls-remote")
            {
                _asked.AddOrUpdate(repo, 1, (_, n) => n + 1);
                During?.Invoke(repo);
                if (Throws == repo) throw new InvalidOperationException("Something under the watcher failed mid-pass.");
            }
            var sha = new string(_commit.GetValueOrDefault(repo, 'a'), 40);
            return Task.FromResult(new ProcessResult(0, $"ref: refs/heads/elsewhere\tHEAD\n{sha}\trefs/heads/elsewhere\n", ""));
        }

        public int Of(string repo) => _asked.GetValueOrDefault(repo);
    }

    [Fact]
    public async Task A_push_found_without_a_delivery_puts_the_repo_back_on_the_interval_until_its_webhook_delivers_again()
    {
        var remotes = new MovingRemotes();
        var git = new GitClient(_rig.Options, _rig.Settings) { Runner = remotes.RunAsync };
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var state = new WatchState { Now = () => now };
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, state, NullLogger<RepoWatcher>.Instance);
        async Task PassAsync(TimeSpan after)
        {
            now += after;
            // The keeper's word, said again as its looks say it: it never outweighs a push the webhook missed.
            state.WebhookWorks("acme", "orb", true);
            await watcher.CheckAsync(CancellationToken.None);
        }

        // Gitberth's first look has nothing to compare with; then orb waits for its safety net.
        await PassAsync(TimeSpan.Zero);
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, remotes.Of("acme/orb"));
        Assert.False(state.MissedPush("acme", "orb"));

        // A push whose delivery never came: the safety net's look finds it, so the webhook missed it. Asked at the interval
        // from then on, whatever the keeper says.
        remotes.Push("acme/orb", 'b');
        await PassAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(2, remotes.Of("acme/orb"));
        Assert.True(state.MissedPush("acme", "orb"));
        Assert.False(state.HasWebhook("acme", "orb"));
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, remotes.Of("acme/orb"));

        // Its webhook delivers again (a push it told of): back on the safety net, and the delivery's look counts nothing missed.
        remotes.Push("acme/orb", 'c');
        state.CheckNowFromWebhook("acme", "orb");
        Assert.True(state.HasWebhook("acme", "orb"));
        await PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(4, remotes.Of("acme/orb"));
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(4, remotes.Of("acme/orb"));
        Assert.False(state.MissedPush("acme", "orb"));

        // A delivery that comes while a look it didn't ask for (Check now's) is under way, about the push that look finds: the
        // look takes it for missed, and the delivery's own look right after says the webhook delivers.
        remotes.Push("acme/orb", 'd');
        remotes.During = repo =>
        {
            if (repo == "acme/orb") state.CheckNowFromWebhook("acme", "orb");
        };
        state.CheckNow();
        await PassAsync(TimeSpan.FromSeconds(1));
        remotes.During = null;
        Assert.True(state.MissedPush("acme", "orb"));
        await PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(6, remotes.Of("acme/orb"));
        Assert.False(state.MissedPush("acme", "orb"));
        Assert.True(state.HasWebhook("acme", "orb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pass_that_fails_part_way_looks_at_every_repo_at_the_next(bool checkNow)
    {
        var remotes = new MovingRemotes();
        var git = new GitClient(_rig.Options, _rig.Settings) { Runner = remotes.RunAsync };
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var state = new WatchState { Now = () => now };
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, state, NullLogger<RepoWatcher>.Instance);
        state.WebhookWorks("acme", "orb", true);
        await watcher.CheckAsync(CancellationToken.None);
        Assert.Equal(1, remotes.Of("acme/orb"));

        // The pass fails at kanban (after Check now, or a delivery's look it took, say): whether or not it got to orb first,
        // orb is asked at the next pass, though its safety net isn't due.
        if (checkNow) state.CheckNow();
        remotes.Throws = "acme/kanban";
        now += TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => watcher.CheckAsync(CancellationToken.None));
        remotes.Throws = null;
        var before = remotes.Of("acme/orb");
        now += TimeSpan.FromSeconds(30);
        await watcher.CheckAsync(CancellationToken.None);
        Assert.Equal(before + 1, remotes.Of("acme/orb"));

        // Once: the pass after that leaves orb to its safety net again.
        now += TimeSpan.FromSeconds(30);
        await watcher.CheckAsync(CancellationToken.None);
        Assert.Equal(before + 1, remotes.Of("acme/orb"));
    }

    [Fact]
    public async Task A_change_to_what_a_webhooks_repo_is_watched_for_is_looked_at_the_next_pass()
    {
        var remotes = new MovingRemotes();
        var git = new GitClient(_rig.Options, _rig.Settings) { Runner = remotes.RunAsync };
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var state = new WatchState { Now = () => now };
        var watcher = new RepoWatcher(_rig.Db, git, _rig.Actions, _rig.Pipeline, _rig.Settings, state, NullLogger<RepoWatcher>.Instance);
        async Task PassAsync(TimeSpan after)
        {
            now += after;
            state.WebhookWorks("acme", "orb", true);
            await watcher.CheckAsync(CancellationToken.None);
        }
        await PassAsync(TimeSpan.Zero);
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, remotes.Of("acme/orb"));

        // orb's app moves to another branch (Settings or the API saved it): looked at the next pass, not in 10 minutes.
        await using (var db = _rig.Db.CreateDbContext())
        {
            var app = await db.Apps.SingleAsync(a => a.Id == _rig.OrbId);
            app.Branch = "release";
            await db.SaveChangesAsync();
        }
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, remotes.Of("acme/orb"));
        Assert.Equal("Branch 'release' doesn't exist anymore.", state.Get(_rig.OrbId)?.Error);

        // Then the safety net again.
        await PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, remotes.Of("acme/orb"));
    }

    [Fact]
    public void A_repos_branches_value_changes_with_a_branch_moved_made_or_deleted_and_not_with_their_order()
    {
        static RemoteInfo Of(params (string Name, char Commit)[] branches) =>
            new(null, [.. branches.Select(b => new RemoteBranch(b.Name, new string(b.Commit, 40)))]);
        var two = RepoWatcher.BranchesOf(Of(("main", 'a'), ("dev", 'b')));
        Assert.Equal(two, RepoWatcher.BranchesOf(Of(("dev", 'b'), ("main", 'a'))));
        Assert.NotEqual(two, RepoWatcher.BranchesOf(Of(("main", 'c'), ("dev", 'b'))));
        Assert.NotEqual(two, RepoWatcher.BranchesOf(Of(("main", 'a'))));
        Assert.NotEqual(two, RepoWatcher.BranchesOf(Of(("main", 'a'), ("dev", 'b'), ("fix", 'd'))));
    }
}
