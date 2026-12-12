using System.Net;
using System.Text;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Settings › Git hosts' refusals and Test's answers, the webhook endpoints' bare codes for what they won't read, GitLab's
/// address saved again, a repo's variables where the host refuses or Gitberth can't keep its copy, and the webhook keeper
/// when a second copy of its webhook won't go. Every host is a stand-in; nothing reaches the network.
/// </summary>
public sealed class GitHostSettingsAndHooksTests : IDisposable
{
    private readonly HostsDb _hosts = new();
    private readonly GitLabStub _host = new();
    private readonly AuditLog _audit = new();

    public void Dispose() => _hosts.Dispose();

    private GitHostSettings Settings() => new(_hosts.Store, new GiteaApi(new GitLabStub.Factory(_host), _hosts.Store),
        new BitbucketApi(new GitLabStub.Factory(_host), _hosts.Store), new GitHostStates(),
        new GitClient(new GitberthOptions { DataDir = Path.GetTempPath() }, _hosts.Settings), _audit);

    // ---- Settings › Git hosts ----

    [Fact]
    public async Task A_host_already_in_the_list_or_a_name_thats_another_kinds_is_refused_before_anything_is_asked()
    {
        var settings = Settings();
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge11111", Kind = GitHostKind.Gitea, Address = "https://forge1.example.net", Flavor = "Forgejo" }, "tok-1");
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "plain11111", Kind = GitHostKind.Plain, Address = "git.example.com" });

        Assert.Equal(new GitHostSave(false, "Forgejo at forge1.example.net is in the list already."), await settings.SaveGiteaAsync(null, "https://forge1.example.net/", "tok-2"));
        Assert.Equal(new GitHostSave(false, "github.com's token is in Settings › GitHub access."), await settings.SavePlainAsync(null, "github.com", null, null));
        Assert.Equal(new GitHostSave(false, "Add Bitbucket as Bitbucket, above."), await settings.SavePlainAsync(null, "bitbucket.org", null, null));
        Assert.Equal(new GitHostSave(false, "forge1.example.net is a Forgejo or Gitea instance in the list: its token signs in already."),
            await settings.SavePlainAsync(null, "forge1.example.net", "otis", "pw"));
        Assert.Equal(new GitHostSave(false, "git.example.com is in the list already."), await settings.SavePlainAsync(null, "GIT.example.com", "otis", "pw"));
        Assert.Empty(_host.Calls);

        // Bitbucket refuses the user name and token: nothing is saved, and the refusal is recorded.
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.Unauthorized, "{}");
        var refused = await settings.SaveBitbucketAsync(null, "acme", "wrong-token");
        Assert.False(refused.Ok);
        Assert.StartsWith("Bitbucket refused the user name and token: check both", refused.Message);
        Assert.Null(await _hosts.Store.BitbucketAsync());
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("Didn't save the Bitbucket token: Bitbucket refused it.", AuditOutcome.Failed), (entry.Summary, entry.Outcome));
    }

    [Fact]
    public async Task Test_says_what_each_host_answered()
    {
        var settings = Settings();
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge22222", Kind = GitHostKind.Gitea, Address = "https://forge2.example.net", Flavor = "Forgejo" }, "tok-2");
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge33333", Kind = GitHostKind.Gitea, Address = "https://forge3.example.net", Flavor = "Forgejo" });
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "bbbbb22222", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t");
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "plain22222", Kind = GitHostKind.Plain, Address = "git.example.com" });
        _host.Respond = r => r.RequestUri!.Host switch
        {
            "api.bitbucket.org" => GitLabStub.Json(HttpStatusCode.InternalServerError, "{}"),
            _ => r.RequestUri.AbsolutePath == "/api/forgejo/v1/version" ? GitLabStub.Json(HttpStatusCode.OK, """{"version":"11.0.1"}""")
                : GitLabStub.Json(HttpStatusCode.Unauthorized, "{}"),
        };

        // The token was deleted on the instance.
        var refused = await settings.TestAsync("forge22222");
        Assert.Equal((false, "Forgejo says this token is invalid, or it was deleted."), (refused.Ok, refused.Message));
        // No token: the instance answers, and reads only.
        var anonymous = await settings.TestAsync("forge33333");
        Assert.Equal((true, "Forgejo at forge3.example.net answers (Forgejo 11.0.1).", "No token is saved: public repositories only, with nothing reported to it."),
            (anonymous.Ok, anonymous.Message, anonymous.Warning));
        // Bitbucket fails itself: nothing changes.
        var bitbucket = await settings.TestAsync("bbbbb22222");
        Assert.Equal((false, "Couldn't ask Bitbucket: Bitbucket answered 500 when asked who the token is. Nothing changed."), (bitbucket.Ok, bitbucket.Message));
        // A Git server is tested with one of its own repositories.
        var elsewhere = await settings.TestAsync("plain22222", "https://other.example.com/team/web.git");
        Assert.Equal((false, "That repository is on other.example.com, not git.example.com."), (elsewhere.Ok, elsewhere.Message));
    }

    // ---- The webhook endpoints ----

    private GitHostWebhookEndpoint Hooks() => new(_hosts.Db, _hosts.Store, new WatchState(), new WebhookThrottle(), NullLogger<GitHostWebhookEndpoint>.Instance);

    // A request whose body has no length (chunked), so it's read until it's too big; or a body that fails when read.
    private static DefaultHttpContext Post(Stream body, long? length = null, string method = "POST")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Headers["CF-Connecting-IP"] = "10.1.1.9";
        context.Request.Body = body;
        context.Request.ContentLength = length;
        return context;
    }

    /// <summary>A request body the connection loses while it's read.</summary>
    private sealed class BrokenBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The connection was lost.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The connection was lost.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_git_host_endpoints_answer_bare_codes_for_what_they_wont_read_and_500_when_reading_fails()
    {
        var endpoint = Hooks();

        // Forgejo's, Gitea's and Bitbucket's: a POST only, and at most MaxBody, said or not.
        var get = Post(new MemoryStream(), method: "GET");
        await endpoint.HandleAsync(get, "forge11111");
        Assert.Equal((405, "POST"), (get.Response.StatusCode, get.Response.Headers.Allow.ToString()));
        var said = Post(new MemoryStream([1]), GitHostWebhookEndpoint.MaxBody + 1L);
        await endpoint.HandleAsync(said, "forge11111");
        Assert.Equal(413, said.Response.StatusCode);
        var chunked = Post(new MemoryStream(new byte[GitHostWebhookEndpoint.MaxBody + 1]));
        await endpoint.HandleAsync(chunked, "forge11111");
        Assert.Equal(413, chunked.Response.StatusCode);
        var broken = Post(new BrokenBody());
        await endpoint.HandleAsync(broken, "forge11111");
        Assert.Equal(500, broken.Response.StatusCode);

        // A plain Git server's: its text body too.
        var plainChunked = Post(new MemoryStream(new byte[GitHostWebhookEndpoint.MaxPlainBody + 1]));
        await endpoint.HandlePlainAsync(plainChunked, "plain11111", "key");
        Assert.Equal(413, plainChunked.Response.StatusCode);
        var plainBroken = Post(new BrokenBody());
        await endpoint.HandlePlainAsync(plainBroken, "plain11111", "key");
        Assert.Equal(500, plainBroken.Response.StatusCode);

        // A delivery that isn't JSON names no repository.
        Assert.Null(GitHostWebhookEvents.RepoOf("{\"repository\": nope}"u8));
    }

    [Fact]
    public async Task Gitlabs_endpoint_takes_a_delivery_too_big_to_read_and_answers_500_when_reading_fails()
    {
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabWebhookSecret, "s3cret");
        var watch = new WatchState();
        var endpoint = new GitLabWebhookEndpoint(_hosts.Db, _hosts.Settings, watch, new WebhookThrottle(), NullLogger<GitLabWebhookEndpoint>.Instance);

        // GitLab's own (its token), but more than MaxBody without a length: taken all the same, so GitLab never turns the hook off.
        var huge = Post(new MemoryStream(new byte[GitLabWebhookEndpoint.MaxBody + 1]));
        huge.Request.Headers["X-Gitlab-Token"] = "s3cret";
        huge.Request.Headers["X-Gitlab-Event"] = "Push Hook";
        await endpoint.HandleAsync(huge);
        Assert.Equal(202, huge.Response.StatusCode);

        var broken = Post(new BrokenBody());
        broken.Request.Headers["X-Gitlab-Token"] = "s3cret";
        await endpoint.HandleAsync(broken);
        Assert.Equal(500, broken.Response.StatusCode);
    }

    [Fact]
    public async Task A_refused_webhook_whose_words_arent_json_isnt_taken_for_one_that_exists_already()
    {
        _host.Respond = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("Validation Failed") };
        var refused = await Assert.ThrowsAsync<GitHubWriteException>(() =>
            new GitHubWrites(new GitLabStub.Factory(_host)).SaveHookAsync("ghp_x", "acme", "web", null, "https://hooks.example.com/hooks/github", "secret"));
        Assert.False(refused.RetrySoon);
        Assert.EndsWith("(HTTP 422).", refused.Message);
    }

    // ---- Settings › GitLab ----

    [Fact]
    public async Task Gitlabs_saved_token_is_checked_at_a_new_address_and_the_same_address_saves_nothing()
    {
        var api = new GitLabApi(new GitLabStub.Factory(_host), _hosts.Settings);
        var state = new GitLabIntegrationState();
        var gitLab = new GitLabSettings(_hosts.Settings, api, state, _audit);
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-saved");
        _host.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal) ? GitLabStub.Json(HttpStatusCode.OK, """{"username":"otis"}""")
            : GitLabStub.Json(HttpStatusCode.OK, """{"scopes":["api"]}""");

        // The same token, at a new address: checked there.
        var moved = await gitLab.SaveAsync("https://gitlab.example.net", null);
        Assert.Equal((true, "Saved: Gitberth's GitLab is gitlab.example.net.", "otis"), (moved.Ok, moved.Message, moved.Check?.Username));
        var asked = Assert.Single(_host.Requests, r => r.RequestUri!.AbsoluteUri == "https://gitlab.example.net/api/v4/user");
        Assert.Equal("glpat-saved", Assert.Single(asked.Headers.GetValues("PRIVATE-TOKEN")));

        // The address it has, and no token: nothing to save.
        var same = await gitLab.SaveAsync("https://gitlab.example.net", null);
        Assert.Equal(new GitLabSave(false, "Nothing to save: that's GitLab's address already."), same);
    }

    // ---- A repo's variables ----

    private RepoVariables Variables(GitLabApi? gitLab = null) => new(new GitHubApi(new GitLabStub.Factory(_host)), _hosts.Settings, _audit, gitLab,
        gitea: new GiteaApi(new GitLabStub.Factory(_host), _hosts.Store), bitbucket: new BitbucketApi(new GitLabStub.Factory(_host), _hosts.Store));

    [Fact]
    public async Task A_bitbucket_repos_variables_say_why_they_cant_be_read()
    {
        var variables = Variables();
        var unsigned = await variables.GetAsync("bitbucket:acme", "site");
        Assert.Equal("Bitbucket isn't signed in, so the repo's repository variables can't be read. Add Bitbucket in Settings › Git hosts.", unsigned.Error);
        Assert.Empty(_host.Calls);

        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "bbbbb33333", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t");
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.Forbidden, "{}");
        Assert.Equal("The Bitbucket token isn't allowed to read acme/site's repository variables: it needs the pipelines read permission.",
            (await variables.GetAsync("bitbucket:acme", "site")).Error);
    }

    [Fact]
    public async Task A_deploy_still_gets_the_repos_variables_when_gitberths_copy_of_them_cant_be_written()
    {
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge44444", Kind = GitHostKind.Gitea, Address = "https://forge4.example.net", Flavor = "Forgejo" }, "tok-4");
        _host.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("/actions/variables", StringComparison.Ordinal)
            ? GitLabStub.Json(HttpStatusCode.OK, """[{"name":"APP_MODE","data":"demo"}]""") : GitLabStub.Json(HttpStatusCode.OK, "[]");
        await using (var db = _hosts.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse_copies BEFORE INSERT ON Settings WHEN NEW.Key LIKE 'repoVariables.%' BEGIN SELECT RAISE(ABORT, 'refused'); END");

        var read = await Variables().ForDeployAsync("gitea:https://forge4.example.net/acme", "web");
        Assert.Null(read.Error);
        Assert.Equal(("APP_MODE", "demo"), (Assert.Single(read.Variables).Name, read.Variables[0].Value));
        Assert.Null(await _hosts.Settings.GetAsync(RepoVariables.SavedKey("gitea:https://forge4.example.net/acme", "web")));
    }

    [Fact]
    public async Task Variables_go_nowhere_for_a_plain_git_server_and_a_refused_delete_is_recorded_for_each_host()
    {
        var api = new GitLabApi(new GitLabStub.Factory(_host), _hosts.Settings);
        var variables = Variables(api);
        Assert.Equal("Git repositories have no variables Gitberth saves. Set the variable on the app's Environment tab instead.",
            (await Assert.ThrowsAsync<GiteaApiException>(() => variables.SetAsync("git:https://git.example.com/team/web.git", "web", "X", "1"))).Message);
        Assert.Equal("Git repositories have no variables Gitberth saves.",
            (await Assert.ThrowsAsync<GiteaApiException>(() => variables.DeleteAsync("git:https://git.example.com/team/web.git", "web", "X"))).Message);

        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-x");
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitHubToken, "ghp_x");
        await _hosts.Store.SaveAsync(new GitHostRecord { Id = "bbbbb55555", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t");
        _host.Respond = r => r.Method == HttpMethod.Get && r.RequestUri!.Host == "api.bitbucket.org"
            ? GitLabStub.Json(HttpStatusCode.OK, """{"values":[{"uuid":"{v-1}","key":"X","value":"1"}]}""")
            : GitLabStub.Json(HttpStatusCode.Forbidden, """{"message":"403 Forbidden"}""");
        await Assert.ThrowsAsync<GitLabApiException>(() => variables.DeleteAsync("gitlab:acme", "web", "X", previous: "1"));
        await Assert.ThrowsAsync<BitbucketApiException>(() => variables.DeleteAsync("bitbucket:acme", "site", "X", previous: "1"));
        await Assert.ThrowsAsync<GitHubApiException>(() => variables.DeleteAsync("acme", "web", "X", previous: "1"));
        Assert.Equal(["app.env.gitlab.removed", "app.env.bitbucket.removed", "app.env.github.removed"], _audit.Entries.Select(e => e.Action));
        Assert.All(_audit.Entries, e => Assert.Equal(AuditOutcome.Failed, e.Outcome));
    }

    // ---- The webhook keeper ----

    [Fact]
    public async Task A_second_copy_of_the_webhook_that_wont_go_is_left_for_the_next_look()
    {
        await _hosts.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _hosts.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-test");
        await _hosts.AddAppAsync("web", "gitlab:acme", "web");
        const string url = "https://hooks.example.com/hooks/gitlab";
        var deletes = 0;
        _host.Respond = r => r.Method == HttpMethod.Get
            ? GitLabStub.Json(HttpStatusCode.OK, $$"""[{"id":21,"url":"{{url}}","push_events":true,"merge_requests_events":true},{"id":22,"url":"{{url}}","push_events":true,"merge_requests_events":true}]""")
            : r.Method == HttpMethod.Delete ? (Interlocked.Increment(ref deletes) == 1 ? GitLabStub.Json(HttpStatusCode.BadGateway, """{"message":"502 Bad Gateway"}""")
                : new HttpResponseMessage(HttpStatusCode.NoContent))
            : GitLabStub.Json(HttpStatusCode.OK, """{"id":21}""");
        var keeper = new WebhookKeeper(_hosts.Db, _hosts.Settings, new GitHubWrites(new GitLabStub.Factory(new GitLabStub())), new GitHubIntegrationState(),
            NullLogger<WebhookKeeper>.Instance, audit: _audit, gitLab: new GitLabApi(new GitLabStub.Factory(_host), _hosts.Settings), gitLabState: new GitLabIntegrationState());

        await keeper.EnsureAllAsync();
        Assert.Equal(1, deletes);
        Assert.DoesNotContain(_audit.Entries, e => e.Action == "gitlab.webhook.removed");

        // The next look takes it away.
        await keeper.EnsureAllAsync();
        Assert.Equal(2, deletes);
        Assert.Single(_audit.Entries, e => e.Action == "gitlab.webhook.removed");
    }

    [Fact]
    public async Task A_look_that_fails_as_a_whole_waits_for_the_next_one()
    {
        await _hosts.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _hosts.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-test");
        await _hosts.AddAppAsync("web", "gitlab:acme", "web");
        // Gitberth's database loses its apps' table.
        await using (var db = _hosts.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Apps RENAME TO AppsGone");
        var clock = new HeldClock();
        var keeper = new WebhookKeeper(_hosts.Db, _hosts.Settings, new GitHubWrites(new GitLabStub.Factory(new GitLabStub())), new GitHubIntegrationState(),
            NullLogger<WebhookKeeper>.Instance, gitLab: new GitLabApi(new GitLabStub.Factory(_host), _hosts.Settings), gitLabState: new GitLabIntegrationState()) { Time = clock };

        await keeper.StartAsync(CancellationToken.None);
        try
        {
            var first = await clock.NextWaitAsync();
            Assert.Equal(keeper.FirstLookAfter, first.Due);
            clock.Advance(first.Due);
            // The look failed: no quick try, the next full look in 10 minutes.
            var next = await clock.NextWaitAsync();
            Assert.Equal(WebhookKeeper.Every, next.Due);
            Assert.Empty(_host.Calls);
        }
        finally
        {
            await keeper.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>What a service logged, by its message.</summary>
    private sealed class Lines<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly List<string> _lines = [];

        public bool Has(string text)
        {
            lock (_lines) return _lines.Any(l => l.Contains(text, StringComparison.Ordinal));
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task A_webhook_is_added_anyway_when_cloudflared_doesnt_confirm_a_route_changed_a_moment_ago()
    {
        await _hosts.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _hosts.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await _hosts.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-test");
        await _hosts.AddAppAsync("web", "gitlab:acme", "web");
        _host.Respond = r => r.Method == HttpMethod.Get ? GitLabStub.Json(HttpStatusCode.OK, "[]") : GitLabStub.Json(HttpStatusCode.Created, """{"id":31}""");
        // The tunnel's routes changed a moment ago, and no cloudflared runs here to confirm it.
        var cli = new Gitberth.Docker.DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = (_, _, _) => Task.FromResult(new Gitberth.Docker.ProcessResult(0, "", "")),
        };
        var domains = new Gitberth.Domains.DomainService(_hosts.Db, _hosts.Settings, new Gitberth.Domains.CloudflareApi(new GitLabStub.Factory(new GitLabStub())),
            new Gitberth.Domains.TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<Gitberth.Domains.DomainService>.Instance);
        typeof(Gitberth.Domains.DomainService).GetProperty(nameof(Gitberth.Domains.DomainService.LastTunnelChange))!
            .SetValue(domains, new Gitberth.Domains.TunnelChange(7, DateTime.UtcNow));
        var log = new Lines<WebhookKeeper>();
        var keeper = new WebhookKeeper(_hosts.Db, _hosts.Settings, new GitHubWrites(new GitLabStub.Factory(new GitLabStub())), new GitHubIntegrationState(), log, domains,
            gitLab: new GitLabApi(new GitLabStub.Factory(_host), _hosts.Settings), gitLabState: new GitLabIntegrationState()) { RouteWait = TimeSpan.FromMilliseconds(50) };

        await keeper.EnsureAllAsync();

        Assert.True(log.Has("cloudflared didn't confirm the webhook's route within"));
        Assert.Contains(_host.Calls, c => c.Contains("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gitberth_stopping_while_a_wait_ends_ends_the_keeper_before_another_look()
    {
        var clock = new HeldClock();
        using var stopping = new CancellationTokenSource();
        var keeper = new WebhookKeeper(_hosts.Db, _hosts.Settings, new GitHubWrites(new GitLabStub.Factory(new GitLabStub())), new GitHubIntegrationState(),
            NullLogger<WebhookKeeper>.Instance) { Time = clock };
        // Gitberth stops right as the wait after a look ends: the keeper reads the time, and goes no further.
        var stopsNow = false;
        keeper.Now = () =>
        {
            if (stopsNow) stopping.Cancel();
            return clock.GetUtcNow().UtcDateTime;
        };

        await keeper.StartAsync(stopping.Token);
        var first = await clock.NextWaitAsync();
        clock.Advance(first.Due);
        var next = await clock.NextWaitAsync();
        stopsNow = true;
        clock.Advance(next.Due);

        await keeper.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(keeper.ExecuteTask.IsCompletedSuccessfully);
        Assert.Empty(_host.Calls);
    }
}
