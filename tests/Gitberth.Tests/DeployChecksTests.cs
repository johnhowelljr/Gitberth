using System.Net;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace Gitberth.Tests;

/// <summary>
/// Wait for checks before going live: the app's gate (its JSON, its problems, which deploys wait, its words), each Git
/// host's checks read into one verdict (passed, failed, waiting, a named check that isn't there, Gitberth's own status left
/// out, a name as GitHub's pages show it), the reader's calls and refusals, and the wait's loop with its time played
/// (passed, failed, run out of time, a host that can't be read, a used-up rate limit, cancelled).
/// </summary>
public sealed class DeployChecksTests : IDisposable
{
    private const string Sha = "2222222222222222222222222222222222222222";

    private readonly ImageKit.Db _db = new();
    private readonly SettingsService _settings;
    private readonly FakeHttp _http = new();

    public DeployChecksTests() => _settings = new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider()));

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
    }

    private static ChecksGate All(int minutes = 60) => new() { Mode = ChecksMode.All, Minutes = minutes };

    private static ChecksGate Named(string names, int minutes = 60) => new() { Mode = ChecksMode.Named, Names = names, Minutes = minutes };

    private static CommitCheck Check(string name, CheckState state, string said) => new(name, state, said);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static IEnumerable<JsonElement> Items(string json) => Json(json).EnumerateArray().Select(e => e.Clone()).ToList();

    // ---- The gate ----

    [Fact]
    public void The_gate_keeps_its_json_and_off_keeps_none()
    {
        var gate = new ChecksGate { Mode = ChecksMode.Named, Names = " build \r\n\r\ntest\nBUILD\n", Previews = true, Minutes = 30 };

        var json = ChecksGate.ToJson(gate);

        Assert.Equal("""{"mode":"named","names":"build\ntest","previews":true,"minutes":30}""", json);
        Assert.Equal(gate.Normalized(), ChecksGate.FromJson(json));
        Assert.Equal(["build", "test"], ChecksGate.FromJson(json).NameList);
        Assert.Null(ChecksGate.ToJson(ChecksGate.Off));
        // Off is off, whatever else it still holds.
        Assert.Null(ChecksGate.ToJson(gate with { Mode = ChecksMode.Off }));
        Assert.Equal(ChecksGate.Off, ChecksGate.FromJson(null));
        Assert.Equal(ChecksGate.Off, ChecksGate.FromJson("{not json"));
        Assert.Equal(ChecksGate.DefaultMinutes, ChecksGate.FromJson("""{"mode":"all","minutes":0}""").Minutes);
    }

    [Fact]
    public void The_gate_says_what_is_wrong_with_it_in_plain_words()
    {
        Assert.Null(ChecksGate.Problem(ChecksGate.Off));
        Assert.Null(ChecksGate.Problem(All()));
        Assert.Null(ChecksGate.Problem(Named("build (ubuntu-latest, 22)\nCI / test (push)")));
        Assert.Equal("Wait for checks: name the checks to wait for, one per line, as your Git host shows them (like build).", ChecksGate.Problem(Named(" \n ")));
        Assert.Equal("Wait for checks: it gives up after 1 to 720 minutes.", ChecksGate.Problem(All(0)));
        Assert.Equal("Wait for checks: it gives up after 1 to 720 minutes.", ChecksGate.Problem(All(721)));
        Assert.Equal("Wait for checks: up to 20 checks, and there are 21.",
            ChecksGate.Problem(Named(string.Join('\n', Enumerable.Range(1, 21).Select(i => $"job-{i}")))));
        Assert.StartsWith("Wait for checks: " + new string('x', 39) + "… is longer than 100 characters.", ChecksGate.Problem(Named(new string('x', 101))));
        Assert.Equal("Wait for checks: Gitberth: website is Gitberth's own status, which never counts.", ChecksGate.Problem(Named("build\nGitberth: website")));
    }

    [Theory]
    [InlineData(DeployTrigger.Poll, false, false, true)]
    [InlineData(DeployTrigger.Webhook, false, false, true)]
    [InlineData(DeployTrigger.Retry, false, false, true)]
    [InlineData(DeployTrigger.Manual, false, false, false)]
    [InlineData(DeployTrigger.Manual, false, true, true)]
    [InlineData(DeployTrigger.Promote, false, false, false)]
    [InlineData(DeployTrigger.Rollback, false, false, false)]
    [InlineData(DeployTrigger.Hook, false, false, false)]
    [InlineData(DeployTrigger.BaseImage, false, false, false)]
    [InlineData(DeployTrigger.Created, false, false, false)]
    [InlineData(DeployTrigger.Poll, true, false, false)]
    public void Only_a_new_commit_that_deploys_by_itself_waits_unless_asked(DeployTrigger trigger, bool preview, bool asked, bool waits)
    {
        Assert.Equal(waits, ChecksGate.Waits(All(), trigger, preview, asked));
        Assert.False(ChecksGate.Waits(ChecksGate.Off, trigger, preview, asked: true));
        // A preview waits only when its app's gate says previews wait too.
        Assert.Equal(trigger is DeployTrigger.Poll or DeployTrigger.Webhook or DeployTrigger.Retry || asked,
            ChecksGate.Waits(All() with { Previews = true }, trigger, preview: true, asked));
    }

    [Fact]
    public void The_gates_words_say_what_it_waits_for()
    {
        Assert.Equal("Off", ChecksGate.Off.Words());
        Assert.Equal("All checks, up to 60 minutes", All().Words());
        Assert.Equal("These checks: build, test, previews too, up to 15 minutes", (Named("build\ntest", 15) with { Previews = true }).Words());
    }

    // ---- The verdict ----

    [Fact]
    public void Every_wanted_check_passed_lets_it_go_live()
    {
        var verdict = ChecksWords.Judge(All(), [Check("build", CheckState.Passed, "success"), Check("docs", CheckState.Passed, "skipped")]);

        Assert.Equal(ChecksOutcome.Passed, verdict.Outcome);
        Assert.Equal("Checks passed: build, docs (skipped)", verdict.Line);
    }

    [Fact]
    public void One_failed_check_fails_it_even_while_others_run()
    {
        var verdict = ChecksWords.Judge(All(), [Check("test", CheckState.Pending, "in progress"), Check("build", CheckState.Failed, "failure"),
            Check("lint", CheckState.Failed, "cancelled")]);

        Assert.Equal(ChecksOutcome.Failed, verdict.Outcome);
        Assert.Equal("CI didn't pass: build (failure), lint (cancelled)", verdict.Line);
    }

    [Fact]
    public void Checks_still_going_keep_it_waiting_and_say_which_first()
    {
        var verdict = ChecksWords.Judge(All(), [Check("lint", CheckState.Passed, "success"), Check("build", CheckState.Pending, "in progress"),
            Check("test", CheckState.Pending, "queued")]);

        Assert.Equal(ChecksOutcome.Waiting, verdict.Outcome);
        Assert.Equal("Waiting for checks: build (in progress), test (queued), lint (success)", verdict.Line);
    }

    [Fact]
    public void A_named_check_that_isnt_there_counts_as_not_finished_and_others_dont_count()
    {
        var checks = new[] { Check("lint", CheckState.Failed, "failure"), Check("build", CheckState.Passed, "success") };

        var waiting = ChecksWords.Judge(Named("build\ntest"), checks);
        var passed = ChecksWords.Judge(Named("build"), checks);

        Assert.Equal(ChecksOutcome.Waiting, waiting.Outcome);
        Assert.Equal("Waiting for checks: test (not there yet), build (success)", waiting.Line);
        // lint failed, but it isn't one of the checks the app waits for.
        Assert.Equal(ChecksOutcome.Passed, passed.Outcome);
    }

    [Fact]
    public void A_commit_with_no_checks_waits_when_every_check_is_wanted()
    {
        var verdict = ChecksWords.Judge(All(), []);

        Assert.Equal(ChecksOutcome.Waiting, verdict.Outcome);
        Assert.Equal("Waiting for checks: the commit has none yet", verdict.Line);
        Assert.Equal("CI didn't finish in 60 minutes: the commit has no checks", ChecksWords.TimedOut(60, verdict, null));
    }

    [Fact]
    public void Gitberths_own_status_never_counts_whoever_posted_it()
    {
        var mine = new[]
        {
            Check("Gitberth: website", CheckState.Pending, "pending"), Check("Gitberth preview: api", CheckState.Failed, "failure"),
            new CommitCheck("Gitberth: api", CheckState.Pending, "in progress", "gitberth-0123456789abcdef"),
        };

        Assert.Equal(ChecksOutcome.Waiting, ChecksWords.Judge(All(), mine).Outcome);
        Assert.Empty(ChecksWords.Judge(All(), mine).Wanted);
        Assert.Equal(ChecksOutcome.Passed, ChecksWords.Judge(All(), [.. mine, Check("build", CheckState.Passed, "success")]).Outcome);
        // Not even by its name.
        Assert.Equal("Waiting for checks: Gitberth: website (not there yet)", ChecksWords.Judge(Named("Gitberth: website"), mine).Line);
    }

    [Theory]
    [InlineData("build", "build")]
    [InlineData("BUILD", "build")]
    [InlineData("CI / build (push)", "build")]
    [InlineData("CI / test (ubuntu-latest, 22) (pull_request)", "test (ubuntu-latest, 22)")]
    [InlineData("Deploy / Pages / publish", "publish")]
    public void A_name_matches_its_check_as_written_or_as_githubs_pages_show_it(string wanted, string name) =>
        Assert.True(ChecksWords.Matches(wanted, Check(name, CheckState.Passed, "success")));

    [Fact]
    public void A_name_doesnt_match_another_check_and_a_bitbucket_key_matches_too()
    {
        Assert.False(ChecksWords.Matches("build", Check("build-docs", CheckState.Passed, "success")));
        Assert.False(ChecksWords.Matches("CI / build (push)", Check("test", CheckState.Passed, "success")));
        Assert.True(ChecksWords.Matches("pipelines-42", new CommitCheck("Pipeline #42 for main", CheckState.Passed, "successful", "pipelines-42")));
    }

    [Fact]
    public void Two_checks_of_one_name_both_count()
    {
        // Two workflows each with a job called build: both must pass.
        var verdict = ChecksWords.Judge(Named("build"), [Check("build", CheckState.Passed, "success"), Check("build", CheckState.Pending, "queued")]);

        Assert.Equal(ChecksOutcome.Waiting, verdict.Outcome);
        Assert.Equal(2, verdict.Wanted.Count);
    }

    [Fact]
    public void A_wait_that_ran_out_says_what_wasnt_done_and_what_stood_in_the_way()
    {
        var last = ChecksWords.Judge(All(), [Check("build", CheckState.Passed, "success"), Check("test", CheckState.Pending, "in progress")]);

        Assert.Equal("CI didn't finish in 60 minutes: test (in progress)", ChecksWords.TimedOut(60, last, null));
        Assert.Equal("CI didn't finish in 1 minute: test (in progress). The checks couldn't be read: GitHub says the token is invalid or expired.",
            ChecksWords.TimedOut(1, last, "GitHub says the token is invalid or expired."));
        Assert.Equal("CI didn't finish in 60 minutes. The checks couldn't be read: no answer.", ChecksWords.TimedOut(60, null, "no answer."));
    }

    [Fact]
    public void A_long_list_names_the_first_few_and_counts_the_rest()
    {
        var checks = Enumerable.Range(1, 9).Select(i => Check($"job-{i}", CheckState.Pending, "queued")).ToList();

        Assert.Equal("Waiting for checks: job-1 (queued), job-2 (queued), job-3 (queued), job-4 (queued), job-5 (queued), job-6 (queued) and 3 more",
            ChecksWords.Judge(All(), checks).Line);
    }

    // ---- Each host's words ----

    [Fact]
    public void Githubs_check_runs_pass_on_success_neutral_or_skipped_and_fail_on_anything_else_done()
    {
        var checks = HostChecks.GitHubRuns(Json("""
            {"total_count": 8, "check_runs": [
              {"name": "build", "status": "completed", "conclusion": "success"},
              {"name": "docs", "status": "completed", "conclusion": "skipped"},
              {"name": "notes", "status": "completed", "conclusion": "neutral"},
              {"name": "test", "status": "in_progress", "conclusion": null},
              {"name": "e2e", "status": "queued"},
              {"name": "lint", "status": "completed", "conclusion": "timed_out"},
              {"name": "deploy", "status": "completed", "conclusion": "action_required"},
              {"name": "fmt", "status": "completed", "conclusion": "cancelled"}
            ]}
            """)).ToList();

        Assert.Equal([
            Check("build", CheckState.Passed, "success"), Check("docs", CheckState.Passed, "skipped"), Check("notes", CheckState.Passed, "neutral"),
            Check("test", CheckState.Pending, "in progress"), Check("e2e", CheckState.Pending, "queued"), Check("lint", CheckState.Failed, "timed out"),
            Check("deploy", CheckState.Failed, "action required"), Check("fmt", CheckState.Failed, "cancelled"),
        ], checks);
    }

    [Fact]
    public void Githubs_commit_statuses_leave_gitberths_own_out()
    {
        var checks = HostChecks.GitHubStatuses(Json("""
            {"state": "pending", "statuses": [
              {"context": "ci/circleci: build", "state": "success"},
              {"context": "Gitberth: website", "state": "pending"},
              {"context": "Gitberth preview: website", "state": "failure"},
              {"context": "coverage", "state": "error"},
              {"context": "travis", "state": "pending"}
            ]}
            """)).ToList();

        Assert.Equal([Check("ci/circleci: build", CheckState.Passed, "success"), Check("coverage", CheckState.Failed, "error"), Check("travis", CheckState.Pending, "pending")],
            checks);
    }

    [Fact]
    public void Gitlabs_jobs_may_fail_when_allowed_and_a_manual_one_holds_it_unless_it_may()
    {
        var checks = HostChecks.GitLabStatuses(Items("""
            [
              {"id": 1, "name": "build", "status": "failed", "allow_failure": false},
              {"id": 7, "name": "build", "status": "success", "allow_failure": false},
              {"id": 2, "name": "lint", "status": "failed", "allow_failure": true},
              {"id": 3, "name": "deploy", "status": "manual", "allow_failure": false},
              {"id": 4, "name": "review", "status": "manual", "allow_failure": true},
              {"id": 5, "name": "test", "status": "waiting_for_resource"},
              {"id": 6, "name": "Gitberth: website", "status": "running"},
              {"id": 8, "name": "e2e", "status": "canceled"}
            ]
            """)).ToList();

        Assert.Equal([
            Check("build", CheckState.Passed, "success"), Check("lint", CheckState.Passed, "failed, allowed to fail"),
            Check("deploy", CheckState.Pending, "manual: waits for someone to run it"), Check("review", CheckState.Passed, "manual, not run"),
            Check("test", CheckState.Pending, "waiting for a resource"), Check("e2e", CheckState.Failed, "canceled"),
        ], checks);
    }

    [Fact]
    public void A_gitlab_pipeline_without_jobs_counts_and_gitberths_own_external_one_doesnt()
    {
        var failed = HostChecks.GitLabPipelines(Items("""
            [{"id": 12, "status": "running", "source": "external"}, {"id": 11, "status": "failed", "source": "push"}]
            """)).ToList();
        var none = HostChecks.GitLabPipelines(Items("""[{"id": 12, "status": "running", "source": "external"}]""")).ToList();

        Assert.Equal([Check("pipeline", CheckState.Failed, "failed")], failed);
        Assert.Empty(none);
    }

    [Fact]
    public void Forgejos_statuses_pass_on_warning_and_skipped()
    {
        var checks = HostChecks.GiteaStatuses(Items("""
            [
              {"context": "CI / build (push)", "status": "success"},
              {"context": "CI / lint (push)", "status": "warning"},
              {"context": "CI / docs (push)", "status": "skipped"},
              {"context": "CI / test (push)", "status": "pending"},
              {"context": "CI / e2e (push)", "status": "failure"},
              {"context": "Gitberth: website", "status": "pending"}
            ]
            """)).ToList();

        Assert.Equal([
            Check("CI / build (push)", CheckState.Passed, "success"), Check("CI / lint (push)", CheckState.Passed, "warning"),
            Check("CI / docs (push)", CheckState.Passed, "skipped"), Check("CI / test (push)", CheckState.Pending, "pending"),
            Check("CI / e2e (push)", CheckState.Failed, "failure"),
        ], checks);
    }

    [Fact]
    public void Bitbuckets_build_statuses_fail_when_stopped_and_leave_gitberths_key_out()
    {
        var checks = HostChecks.BitbucketStatuses(Items("""
            [
              {"key": "pipelines-1", "name": "Pipeline #1 for main", "state": "SUCCESSFUL"},
              {"key": "pipelines-2", "name": "Pipeline #2 for main", "state": "STOPPED"},
              {"key": "jenkins", "state": "INPROGRESS"},
              {"key": "gitberth-0123456789abcdef", "name": "Gitberth: website", "state": "INPROGRESS"}
            ]
            """)).ToList();

        Assert.Equal([
            new CommitCheck("Pipeline #1 for main", CheckState.Passed, "successful", "pipelines-1"),
            new CommitCheck("Pipeline #2 for main", CheckState.Failed, "stopped", "pipelines-2"),
            new CommitCheck("jenkins", CheckState.Pending, "in progress", "jenkins"),
        ], checks);
    }

    // ---- Reading them ----

    [Fact]
    public async Task Github_is_asked_for_the_commits_check_runs_and_statuses_with_the_token_page_after_page()
    {
        await _settings.SetSecretAsync(SettingKeys.GitHubToken, "ghp_test");
        _http.Answer = r => r.RequestUri!.PathAndQuery switch
        {
            var p when p.Contains("/check-runs") && !p.Contains("page=2") => FakeHttp.Linked(
                FakeHttp.Json("""{"total_count": 2, "check_runs": [{"name": "build", "status": "completed", "conclusion": "success"}]}"""),
                $"<https://api.github.com/repos/acme/orb/commits/{Sha}/check-runs?per_page=100&page=2>; rel=\"next\""),
            var p when p.Contains("/check-runs") => FakeHttp.Json("""{"total_count": 2, "check_runs": [{"name": "test", "status": "queued"}]}"""),
            var p when p.EndsWith("/status?per_page=100", StringComparison.Ordinal) =>
                FakeHttp.Json("""{"state": "success", "statuses": [{"context": "ci/x", "state": "success"}, {"context": "Gitberth: orb", "state": "pending"}]}"""),
            _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
        };

        var checks = await new CommitChecks(_http, _settings).ReadAsync("acme", "orb", Sha, CancellationToken.None);

        Assert.Equal([Check("build", CheckState.Passed, "success"), Check("test", CheckState.Pending, "queued"), Check("ci/x", CheckState.Passed, "success")], checks);
        Assert.Equal([
            $"https://api.github.com/repos/acme/orb/commits/{Sha}/check-runs?per_page=100 Bearer ghp_test",
            $"https://api.github.com/repos/acme/orb/commits/{Sha}/check-runs?per_page=100&page=2 Bearer ghp_test",
            $"https://api.github.com/repos/acme/orb/commits/{Sha}/status?per_page=100 Bearer ghp_test",
        ], _http.Calls);
    }

    [Fact]
    public async Task Githubs_used_up_rate_limit_says_when_it_resets_and_a_refusal_names_the_permissions()
    {
        await _settings.SetSecretAsync(SettingKeys.GitHubToken, "ghp_test");
        var reset = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        _http.Answer = _ =>
        {
            var limited = FakeHttp.Json("""{"message": "API rate limit exceeded"}""", HttpStatusCode.Forbidden);
            limited.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
            limited.Headers.TryAddWithoutValidation("x-ratelimit-reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return limited;
        };
        var reader = new CommitChecks(_http, _settings);

        var limit = await Assert.ThrowsAsync<ChecksReadException>(() => reader.ReadAsync("acme", "orb", Sha, CancellationToken.None));
        _http.Answer = _ => FakeHttp.Json("""{"message": "Resource not accessible by personal access token"}""", HttpStatusCode.Forbidden);
        var refused = await Assert.ThrowsAsync<ChecksReadException>(() => reader.ReadAsync("acme", "orb", Sha, CancellationToken.None));

        Assert.True(limit.RateLimited);
        Assert.InRange(limit.Wait!.Value, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
        Assert.False(refused.RateLimited);
        Assert.Equal("GitHub didn't show acme/orb's checks to the token. A fine-grained token needs Checks: Read-only and Commit statuses: Read-only on the repo; a classic one the repo scope.",
            refused.Message);
    }

    [Fact]
    public async Task A_public_github_repo_is_read_without_a_token_when_there_is_none()
    {
        _http.Answer = r => FakeHttp.Json(r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal) ? """{"statuses": []}""" : """{"check_runs": []}""");

        var checks = await new CommitChecks(_http, _settings).ReadAsync("acme", "orb", Sha, CancellationToken.None);

        Assert.Empty(checks);
        Assert.All(_http.Requests, r => Assert.Null(r.Authorization));
    }

    [Fact]
    public async Task A_gitlab_commit_is_read_from_its_jobs_and_from_its_pipeline_when_it_lists_none()
    {
        await _settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-test");
        var jobs = """[{"id": 1, "name": "test", "status": "running"}]""";
        _http.Answer = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith($"/repository/commits/{Sha}/statuses", StringComparison.Ordinal) => FakeHttp.Json(jobs),
            var p when p.EndsWith("/pipelines", StringComparison.Ordinal) => FakeHttp.Json("""[{"id": 3, "status": "failed", "source": "push"}]"""),
            _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
        };
        var reader = new CommitChecks(_http, _settings, gitLab: new GitLabApi(_http, _settings));

        var running = await reader.ReadAsync("gitlab:acme", "web", Sha, CancellationToken.None);
        jobs = "[]";
        var broken = await reader.ReadAsync("gitlab:acme", "web", Sha, CancellationToken.None);

        Assert.Equal([Check("test", CheckState.Pending, "running")], running);
        Assert.Equal([Check("pipeline", CheckState.Failed, "failed")], broken);
        Assert.Contains($"https://gitlab.com/api/v4/projects/acme%2Fweb/repository/commits/{Sha}/statuses?per_page=100&page=1", _http.Urls);
        Assert.Contains($"https://gitlab.com/api/v4/projects/acme%2Fweb/pipelines?sha={Sha}&per_page=100&page=1", _http.Urls);
    }

    [Fact]
    public async Task Gitlabs_rate_limit_comes_through_with_its_wait()
    {
        _http.Answer = _ =>
        {
            var limited = FakeHttp.Json("""{"message": "Retry later"}""", HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return limited;
        };

        var ex = await Assert.ThrowsAsync<ChecksReadException>(() =>
            new CommitChecks(_http, _settings, gitLab: new GitLabApi(_http, _settings)).ReadAsync("gitlab:acme", "web", Sha, CancellationToken.None));

        Assert.True(ex.RateLimited);
        Assert.Equal(TimeSpan.FromSeconds(90), ex.Wait);
    }

    [Fact]
    public async Task A_forgejo_and_a_bitbucket_commit_are_read_from_their_statuses()
    {
        _http.Answer = r => r.RequestUri!.Host switch
        {
            "git.example.com" => FakeHttp.Json("""{"state": "pending", "statuses": [{"context": "CI / build (push)", "status": "success"}]}"""),
            "api.bitbucket.org" => FakeHttp.Json("""{"values": [{"key": "pipelines-1", "name": "Pipeline #1", "state": "FAILED"}]}"""),
            _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
        };
        var hosts = new GitHostStore(_settings);
        var reader = new CommitChecks(_http, _settings, gitea: new GiteaApi(_http, hosts), bitbucket: new BitbucketApi(_http, hosts));

        var forgejo = await reader.ReadAsync("gitea:https://git.example.com/acme", "orb", Sha, CancellationToken.None);
        var bitbucket = await reader.ReadAsync("bitbucket:acme", "orb", Sha, CancellationToken.None);

        Assert.Equal([Check("CI / build (push)", CheckState.Passed, "success")], forgejo);
        Assert.Equal([new CommitCheck("Pipeline #1", CheckState.Failed, "failed", "pipelines-1")], bitbucket);
        Assert.Contains($"https://git.example.com/api/v1/repos/acme/orb/commits/{Sha}/status?limit=50&page=1", _http.Urls);
        Assert.Contains($"https://api.bitbucket.org/2.0/repositories/acme/orb/commit/{Sha}/statuses?pagelen=50", _http.Urls);
    }

    [Fact]
    public async Task A_plain_git_server_has_no_checks_to_read()
    {
        var ex = await Assert.ThrowsAsync<ChecksReadException>(() =>
            new CommitChecks(_http, _settings).ReadAsync("git:git.example.com/srv", "orb.git", Sha, CancellationToken.None));

        Assert.Equal("A plain Git server has no API Gitberth can read a commit's checks from.", ex.Message);
        Assert.Empty(_http.Requests);
    }

    // ---- The wait ----

    /// <summary>The host as a test says it answers, one look at a time; the last answer stays once the list runs out.</summary>
    private sealed class Answers : ICommitChecks
    {
        private readonly Queue<Func<IReadOnlyList<CommitCheck>>> _next = new();
        public int Looks { get; private set; }

        public Answers Then(params CommitCheck[] checks)
        {
            _next.Enqueue(() => checks);
            return this;
        }

        public Answers ThenFails(ChecksReadException ex)
        {
            _next.Enqueue(() => throw ex);
            return this;
        }

        private Func<IReadOnlyList<CommitCheck>>? _last;

        public Task<IReadOnlyList<CommitCheck>> ReadAsync(string owner, string repo, string sha, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Looks++;
            if (_next.Count > 0) _last = _next.Dequeue();
            return Task.FromResult(_last!());
        }
    }

    /// <summary>The waiter with its clock played: each pause moves the clock on at once, and is kept.</summary>
    private sealed class Played
    {
        public DateTime Now { get; private set; } = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        public List<TimeSpan> Pauses { get; } = [];
        public List<string> Progress { get; } = [];
        public ChecksWaiter Waiter { get; }

        public Played(ICommitChecks reader, double jitter = 0.5)
        {
            Waiter = new ChecksWaiter(reader)
            {
                Now = () => Now,
                Jitter = () => jitter,
                Delay = (pause, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Pauses.Add(pause);
                    Now += pause;
                    return Task.CompletedTask;
                },
            };
        }

        public Task<string> WaitAsync(ChecksGate gate, DeployLog log, CancellationToken ct = default) =>
            Waiter.WaitAsync(gate, "acme", "orb", Sha, line =>
            {
                Progress.Add(line);
                return Task.CompletedTask;
            }, log, ct);
    }

    private static DeployLog Log(out string path)
    {
        path = Path.Combine(Path.GetTempPath(), $"gitberth-checks-{Guid.NewGuid():N}.log");
        return new DeployLog(path, new LiveLog(), []);
    }

    [Fact]
    public async Task The_wait_reads_every_25_seconds_and_goes_live_once_they_passed()
    {
        var host = new Answers()
            .Then(Check("build", CheckState.Pending, "queued"))
            .Then(Check("build", CheckState.Pending, "in progress"))
            .Then(Check("build", CheckState.Pending, "in progress"))
            .Then(Check("build", CheckState.Passed, "success"));
        var played = new Played(host);
        string line;
        string path;
        using (var log = Log(out path)) line = await played.WaitAsync(All(), log);

        Assert.Equal("Checks passed: build", line);
        Assert.Equal(4, host.Looks);
        Assert.Equal([TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25)], played.Pauses);
        // Each new line once, for the deploy's page.
        Assert.Equal(["Waiting for checks: build (queued)", "Waiting for checks: build (in progress)"], played.Progress);
        var text = await File.ReadAllTextAsync(path);
        Assert.Contains("Waiting for checks: build (in progress)", text);
        Assert.Contains("Checks passed: build", text);
        File.Delete(path);
    }

    [Theory]
    [InlineData(0.0, 20)]
    [InlineData(1.0, 30)]
    public async Task The_pause_is_20_to_30_seconds(double jitter, int seconds)
    {
        var played = new Played(new Answers().Then(Check("build", CheckState.Pending, "queued")).Then(Check("build", CheckState.Passed, "success")), jitter);
        using var log = Log(out var path);

        await played.WaitAsync(All(), log);

        Assert.Equal([TimeSpan.FromSeconds(seconds)], played.Pauses);
        log.Dispose();
        File.Delete(path);
    }

    [Fact]
    public async Task A_failed_check_ends_the_wait_with_why()
    {
        var host = new Answers().Then(Check("build", CheckState.Pending, "in progress")).Then(Check("build", CheckState.Failed, "failure"));
        var played = new Played(host);
        using var log = Log(out var path);

        var ex = await Assert.ThrowsAsync<DeployException>(() => played.WaitAsync(All(), log));

        Assert.Equal("CI didn't pass: build (failure)", ex.Message);
        Assert.Equal(2, host.Looks);
        log.Dispose();
        File.Delete(path);
    }

    [Fact]
    public async Task Checks_not_done_in_time_end_it_failed_after_one_last_look_at_the_deadline()
    {
        var host = new Answers().Then(Check("build", CheckState.Passed, "success"), Check("test", CheckState.Pending, "in progress"));
        var played = new Played(host);
        using var log = Log(out var path);

        var ex = await Assert.ThrowsAsync<DeployException>(() => played.WaitAsync(All(minutes: 2), log));

        Assert.Equal("CI didn't finish in 2 minutes: test (in progress)", ex.Message);
        // At 0, 25, 50, 75, 100 seconds, and the last at 120.
        Assert.Equal(6, host.Looks);
        Assert.Equal(TimeSpan.FromSeconds(20), played.Pauses[^1]);
        Assert.Equal(TimeSpan.FromMinutes(2), played.Pauses.Aggregate(TimeSpan.Zero, (a, b) => a + b));
        log.Dispose();
        File.Delete(path);
    }

    [Fact]
    public async Task A_host_that_cant_be_read_is_asked_again_and_a_used_up_limit_waits_as_long_as_it_asks()
    {
        var host = new Answers()
            .ThenFails(new ChecksReadException("api.github.com didn't answer in time."))
            .ThenFails(new ChecksReadException("GitHub's API rate limit for this token is used up for the moment.", TimeSpan.FromMinutes(4), rateLimited: true))
            .Then(Check("build", CheckState.Passed, "success"));
        var played = new Played(host);
        using var log = Log(out var path);

        var line = await played.WaitAsync(All(), log);

        Assert.Equal("Checks passed: build", line);
        Assert.Equal([TimeSpan.FromSeconds(25), TimeSpan.FromMinutes(4)], played.Pauses);
        Assert.Equal("Waiting for checks: they couldn't be read just now (api.github.com didn't answer in time.)", played.Progress[0]);
        log.Dispose();
        Assert.Contains("warning: the checks couldn't be read, so Gitberth asks again: api.github.com didn't answer in time.", await File.ReadAllTextAsync(path));
        File.Delete(path);
    }

    [Fact]
    public async Task A_limit_that_doesnt_say_how_long_backs_off_a_minute_doubling_up_to_ten()
    {
        var host = new Answers().ThenFails(new ChecksReadException("Bitbucket's rate limit is used up for the moment.", rateLimited: true));
        var played = new Played(host);
        using var log = Log(out var path);

        var ex = await Assert.ThrowsAsync<DeployException>(() => played.WaitAsync(All(minutes: 30), log));

        Assert.Equal([1, 2, 4, 8, 10, 5], played.Pauses.Select(p => (int)p.TotalMinutes).ToList());
        Assert.Equal("CI didn't finish in 30 minutes. The checks couldn't be read: Bitbucket's rate limit is used up for the moment.", ex.Message);
        log.Dispose();
        File.Delete(path);
    }

    [Fact]
    public async Task Cancelling_ends_the_wait_at_once()
    {
        using var cts = new CancellationTokenSource();
        var host = new Answers().Then(Check("build", CheckState.Pending, "queued"));
        var played = new Played(host);
        played.Waiter.Delay = (_, _) =>
        {
            cts.Cancel();
            return Task.FromCanceled(cts.Token);
        };
        using var log = Log(out var path);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => played.WaitAsync(All(), log, cts.Token));

        Assert.Equal(1, host.Looks);
        log.Dispose();
        File.Delete(path);
    }

    [Fact]
    public void The_waits_first_line_says_what_it_waits_for_and_how_long()
    {
        Assert.Equal("Waiting for every check on 2222222 to pass before orb goes live (up to 60 minutes). The running version stays until then.",
            ChecksWaiter.Starting(All(), Sha, "orb"));
        Assert.Equal("Waiting for the checks build, test on 2222222 to pass before orb goes live (up to 1 minute). The running version stays until then.",
            ChecksWaiter.Starting(Named("build\ntest", 1), Sha, "orb"));
    }
}
