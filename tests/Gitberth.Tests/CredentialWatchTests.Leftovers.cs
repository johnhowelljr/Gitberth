using System.Globalization;
using System.Net;
using System.Reflection;
using Gitberth.Credentials;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Images;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What CredentialWatchTests left: every kind's words (a registry's and a Git host's titles, an API token's pill and
/// target, the expiries GitLab and Cloudflare tell, git's fetch); a check that can't ask its service says why in its first
/// sentence; a Forgejo's and a Bitbucket's token checked with their host, refused, taken, or not asked at all; a registry
/// Docker can't ask and one that says an expiry it keeps none of; what the watch kept that can't be read; a look that fails
/// as a whole, a stop that comes before the first look; an answer that can't be noted and a dismissal that can't be kept,
/// neither of them ever thrown at the call that brought it; and the observer's answer to a request whose address can't
/// be read.
/// </summary>
public sealed partial class CredentialWatchTests
{
    private const string HostToken = "tok-forgejo-saved", BitbucketSecret = "bb-api-token-saved";

    // As Watch(), with a logger the test reads, and Settings › Git hosts with their APIs when given.
    private CredentialWatch WatchWith(ILogger<CredentialWatch> logger, GitHostStore? hosts = null, GiteaApi? gitea = null, BitbucketApi? bitbucket = null)
    {
        var github = new GitHubApi(Observed(CredentialWatch.GitHubKey, r => _github(r)));
        var gitlab = new GitLabApi(Observed(CredentialWatch.GitLabKey, r => _gitlab(r)), _settings);
        var cli = new DockerCli(_options);
        var domains = new DomainService(_db, _settings, new CloudflareApi(new ImageKit.NoHttp()), new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        var watch = new CredentialWatch(_settings, github, gitlab, new GitLabSettings(_settings, gitlab, new GitLabIntegrationState(), _audit), domains, _registries,
            _apiTokens, _notifier, Board, _signals, logger, _audit, _clock, hosts, gitea, bitbucket)
        {
            CloudflareCheck = _ => Task.FromResult(_cloudflare()),
        };
        _made.Add(watch);
        return watch;
    }

    private async Task SqlAsync(string sql)
    {
        await using var db = _db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public void Every_kind_of_token_has_its_words()
    {
        var on = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var registry = new CredentialSubject("registry:ghcr.io", CredentialKind.Registry, "s", null, on, "e2e-bot", "ghcr.io");
        var host = new CredentialSubject("githost:abcdef1234", CredentialKind.GitHost, "s", null, on, "e2e-admin", "Forgejo at git.example.com");
        var gitlab = new CredentialSubject("gitlab", CredentialKind.GitLab, "s", null, on, "e2e-bot", "https://gitlab.example.com");
        var cloudflare = new CredentialSubject("cloudflare", CredentialKind.Cloudflare, "s", null, on, null);
        var api = new CredentialSubject("api-token:7", CredentialKind.ApiToken, "7", null, on, "Claude Code", LastUsedAt: null);

        Assert.Equal(["Settings › Registries", "Settings › AI agents and API"], new[] { CredentialKind.Registry, CredentialKind.ApiToken }.Select(CredentialText.Section));
        Assert.Equal("The sign-in for ghcr.io has expired", CredentialText.ExpiredTitle(registry));
        Assert.Equal("The token for Forgejo at git.example.com has expired", CredentialText.ExpiredTitle(host));
        Assert.StartsWith("GitLab stopped taking the token for e2e-bot on Dec 1, 2026: private projects don't deploy", CredentialText.ExpiredText(gitlab));
        Assert.StartsWith("Cloudflare stopped taking Gitberth's API token on Dec 1, 2026: Gitberth can't add, move or remove domains", CredentialText.ExpiredText(cloudflare));
        Assert.Equal("Gitberth stopped taking it on Dec 1, 2026. It hasn't been used for a while: whatever used it can't reach Gitberth any more. Make a new "
                     + "token in Settings › AI agents and API, give it to that agent, and revoke this one.", CredentialText.ExpiredText(api));
        Assert.Equal("API token Claude Code expired", CredentialText.Pill(api, refused: false));
        Assert.Equal(("Claude Code", "API token"), (CredentialText.Target(api), CredentialText.Target(api with { Who = null })));
        Assert.Equal("The GitLab token for e2e-bot expired on Dec 1, 2026: private projects don't deploy, and GitLab hears nothing from Gitberth, until a new one is saved.",
            CredentialText.AuditExpired(gitlab));
        Assert.Equal("Gitberth's Cloudflare API token expired on Dec 1, 2026: domains can't be added, moved or removed until a new one is saved.", CredentialText.AuditExpired(cloudflare));
        Assert.Equal("ghcr.io takes the sign-in for e2e-bot again.", CredentialText.AuditAccepted(registry));
        Assert.Equal(["while Gitberth was fetching acme/web", "while Gitberth was reading acme/web"], new[] { "fetch", "rev-parse" }.Select(c => CredentialText.GitDoing(c, "acme/web")));
        Assert.Equal("GitLab says it has expired.", CredentialText.GitLabWords(["Bearer error=\"invalid_token\", error_description=\"Token is expired. You can either do re-authorization or token refresh.\""]));
        Assert.Null(CredentialText.GitLabWords(["Bearer realm=\"GitLab\""]));

        // A check that couldn't ask: its reason's first sentence, without what a save would have said.
        Assert.Equal("Couldn't ask GitHub: api.github.com couldn't be reached (timed out). Nothing changed.",
            CredentialText.CouldNotAsk(new CredentialSubject("github", CredentialKind.GitHub, "s", null, null, null),
                "Saved, but api.github.com couldn't be reached (timed out). Try Check the token later."));
        Assert.Equal("Couldn't ask GitLab: it answered 502. Nothing changed.", CredentialText.CouldNotAsk(gitlab, "  it answered 502 "));
        Assert.Equal("Couldn't ask the Git host: it didn't answer. Nothing changed.", CredentialText.CouldNotAsk(host with { Place = null }, null));
    }

    [Fact]
    public async Task A_check_that_cant_ask_github_says_why_and_changes_nothing()
    {
        var watch = Watch();
        await SaveGitHubAsync(watch, Token, _clock.GetUtcNow().AddDays(60));
        _github = _ => Json(HttpStatusCode.ServiceUnavailable, """{"message":"Service unavailable"}""");

        var said = await watch.CheckNowAsync(CredentialWatch.GitHubKey);

        Assert.Equal((null, "Couldn't ask GitHub: GitHub answered 503 when asked who owns it. Nothing changed."), Said(said));
        Assert.Null(watch.RefusedAt(CredentialWatch.GitHubKey));
        Assert.Empty(Board.Items);
    }

    // A Forgejo's and a Bitbucket's token, saved in Settings › Git hosts, with what each API answers.
    private async Task<(GitHostStore Store, GitHostRecord Forgejo, GitHostRecord Bitbucket, Func<HttpRequestMessage, HttpResponseMessage>[] Answer)> GitHostsAsync()
    {
        var store = new GitHostStore(_settings);
        var forgejo = await store.SaveAsync(new GitHostRecord { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com", Flavor = "Forgejo", Login = "e2e-admin" }, HostToken);
        var bitbucket = await store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "ops@example.com" }, BitbucketSecret);
        Func<HttpRequestMessage, HttpResponseMessage>[] answer =
        [
            r => r.RequestUri!.AbsolutePath switch
            {
                "/api/forgejo/v1/version" => Json(HttpStatusCode.OK, """{"version":"9.0.3+gitea-1.22.0"}"""),
                "/api/v1/user" => Json(HttpStatusCode.OK, """{"login":"e2e-admin"}"""),
                "/2.0/user" => Json(HttpStatusCode.OK, """{"username":"ops"}"""),
                _ => Json(HttpStatusCode.NotFound),
            },
        ];
        return (store, forgejo, bitbucket, answer);
    }

    [Fact]
    public async Task A_forgejo_or_bitbucket_token_is_checked_with_its_host_and_one_gitberth_cant_ask_changes_nothing()
    {
        await WithDestinationAsync();
        var (store, forgejo, bitbucket, answer) = await GitHostsAsync();
        var http = new Factory(() => new Stub(r => answer[0](r)));
        var log = new LogLines<CredentialWatch>();
        var watch = WatchWith(log, store, new GiteaApi(http, store), new BitbucketApi(http, store));
        await LookAsync(watch);

        // Taken: each says whose it is.
        Assert.Equal((true, "Forgejo at git.example.com took the token: it's e2e-admin's."), Said(await watch.CheckNowAsync(forgejo.WatchKey)));
        Assert.Equal(true, (await watch.CheckNowAsync(bitbucket.WatchKey)).Took);

        // The Forgejo doesn't answer like one: nothing changes, and the check says why.
        var before = answer[0];
        answer[0] = r => r.RequestUri!.AbsolutePath.Contains("version", StringComparison.Ordinal) ? Json(HttpStatusCode.BadGateway) : before(r);
        var unasked = await watch.CheckNowAsync(forgejo.WatchKey);
        Assert.Null(unasked.Took);
        Assert.StartsWith("Couldn't ask Forgejo at git.example.com: git.example.com didn't answer like Forgejo or Gitea (HTTP 502 for its version).", unasked.Message);
        // A call that fails as nothing expects: its words, and nothing changes either.
        answer[0] = _ => throw new InvalidOperationException("The handler was disposed.");
        Assert.Equal((null, "Couldn't ask Forgejo at git.example.com: The handler was disposed. Nothing changed."), Said(await watch.CheckNowAsync(forgejo.WatchKey)));
        Assert.Contains(log.All, l => l.StartsWith($"Debug: The {forgejo.WatchKey} token couldn't be checked", StringComparison.Ordinal));
        Assert.Null(watch.RefusedAt(forgejo.WatchKey));

        // Refused by both: said at once.
        answer[0] = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/forgejo/v1/version" => Json(HttpStatusCode.OK, """{"version":"9.0.3+gitea-1.22.0"}"""),
            _ => Json(HttpStatusCode.Unauthorized, """{"message":"invalid token"}"""),
        };
        Assert.Equal((false, "Forgejo at git.example.com refused the token: it has expired or was revoked. Save a new one."), Said(await watch.CheckNowAsync(forgejo.WatchKey)));
        Assert.Equal(false, (await watch.CheckNowAsync(bitbucket.WatchKey)).Took);
        Assert.NotNull(watch.RefusedAt(forgejo.WatchKey));
        Assert.NotNull(watch.RefusedAt(bitbucket.WatchKey));
        Assert.Equal(2, Published().Count(n => n.Event == NotifyEvent.TokenRefused));
    }

    private static (bool? Took, string Message) Said(CredentialCheck check) => (check.Took, check.Message);

    [Fact]
    public async Task A_git_hosts_refusal_heard_from_git_is_confirmed_with_its_api_and_a_host_without_one_is_left_as_it_is()
    {
        var (store, forgejo, _, answer) = await GitHostsAsync();
        var http = new Factory(() => new Stub(r => answer[0](r)));
        // Gitberth without Forgejo's API: a refusal git heard can't be confirmed, so nothing is said.
        var blind = WatchWith(NullLogger<CredentialWatch>.Instance, store, gitea: null, bitbucket: new BitbucketApi(http, store));
        await LookAsync(blind);
        _signals.Report(new CredentialAnswer(forgejo.WatchKey, CredentialSignals.Hash(HostToken), CredentialVerdict.Refused, CredentialText.GitDoing("fetch", "acme/web")));
        await LookAsync(blind);
        Assert.Null(blind.RefusedAt(forgejo.WatchKey));
        Assert.Equal((null, "Couldn't ask Forgejo at git.example.com: it didn't answer. Nothing changed."), Said(await blind.CheckNowAsync(forgejo.WatchKey)));

        // With it: git's refusal is asked about, and the API refusing too makes it refused.
        foreach (var watch in _made.ToList()) watch.Dispose();
        answer[0] = r => r.RequestUri!.AbsolutePath.EndsWith("version", StringComparison.Ordinal) ? Json(HttpStatusCode.OK, """{"version":"1.22.0"}""") : Json(HttpStatusCode.Unauthorized);
        var watching = WatchWith(NullLogger<CredentialWatch>.Instance, store, new GiteaApi(http, store), new BitbucketApi(http, store));
        await LookAsync(watching);
        _clock.Advance(CredentialWatch.ConfirmEvery);
        _signals.Report(new CredentialAnswer(forgejo.WatchKey, CredentialSignals.Hash(HostToken), CredentialVerdict.Refused, CredentialText.GitDoing("fetch", "acme/web")));
        await LookAsync(watching);
        Assert.Equal(_clock.GetUtcNow(), watching.RefusedAt(forgejo.WatchKey));
        Assert.Equal("settings#git-hosts", Assert.Single(Board.Items).Href);
    }

    [Fact]
    public async Task A_registry_docker_cant_ask_changes_nothing_and_an_expiry_said_of_a_sign_in_is_kept_nowhere()
    {
        Assert.True((await _registries.SaveAsync(new RegistryInput(null, "ghcr.io", "e2e-bot", "ghp_registry_secret"))).Ok);
        var log = new LogLines<CredentialWatch>();
        var watch = WatchWith(log);
        await LookAsync(watch);

        // An update check was turned away; signing in again can't be tried (Docker can't reach the registry).
        _engine.Auth = _ => new DockerApiException(500, "Get \"https://ghcr.io/v2/\": dial tcp: i/o timeout");
        _signals.Report(new CredentialAnswer("registry:ghcr.io", null, CredentialVerdict.Refused, CredentialText.RegistryDoing("ghcr.io/acme/web:latest")));
        await LookAsync(watch);
        Assert.Null(watch.RefusedAt("registry:ghcr.io"));
        Assert.Contains("Debug: The registry:ghcr.io token couldn't be checked: ghcr.io or Docker couldn't be asked.", log.All);

        // An answer that says when the sign-in expires: a sign-in has no expiry setting to keep it in, and nothing is told.
        _signals.Report(new CredentialAnswer("registry:ghcr.io", null, CredentialVerdict.Accepted, ExpiresAt: _clock.GetUtcNow().AddDays(3)));
        await LookAsync(watch);
        Assert.Empty(Board.Items);
        Assert.Empty(Published());
        Assert.Null(watch.RefusedAt("registry:ghcr.io"));
    }

    [Fact]
    public async Task Gitberths_own_api_token_is_asked_of_no_service_and_checking_it_changes_nothing()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var id = await ApiTokenAsync("Claude Code", now.AddDays(20), now.AddDays(-1), "192.0.2.10");
        var watch = Watch();
        await LookAsync(watch);
        var key = CredentialWatch.ApiTokenPrefix + id.ToString(CultureInfo.InvariantCulture);

        var said = await watch.CheckNowAsync(key);

        Assert.Null(said.Took);
        Assert.Null(watch.RefusedAt(key));
        Assert.Null(watch.CheckedAt(key));
    }

    [Fact]
    public async Task A_check_that_couldnt_ask_says_it_in_each_kinds_own_words()
    {
        // A registry's check is a sign-in, which Docker can't try now; an API token is Gitberth's own, asked of no one.
        Assert.True((await _registries.SaveAsync(new RegistryInput(null, "ghcr.io", "e2e-bot", "ghp_registry_secret"))).Ok);
        var now = _clock.GetUtcNow().UtcDateTime;
        var id = await ApiTokenAsync("Claude Code", now.AddDays(20), now.AddDays(-1), "192.0.2.10");
        var watch = Watch();
        await LookAsync(watch);
        _engine.Auth = _ => new DockerApiException(500, "Get \"https://ghcr.io/v2/\": dial tcp: i/o timeout");

        Assert.Equal((null, "Couldn't check the sign-in for ghcr.io: ghcr.io or Docker couldn't be asked. Nothing changed."),
            Said(await watch.CheckNowAsync("registry:ghcr.io")));
        Assert.Equal((null, "The API token Claude Code is Gitberth's own: there's no one else to ask about it. Nothing changed."),
            Said(await watch.CheckNowAsync(CredentialWatch.ApiTokenPrefix + id.ToString(CultureInfo.InvariantCulture))));

        // Docker Hub when no host is named, and Cloudflare keeps its own.
        var hub = new CredentialSubject("registry:docker.io", CredentialKind.Registry, "s", null, null, "e2e-bot", null);
        Assert.Equal("Couldn't check the sign-in for Docker Hub: it didn't answer. Nothing changed.", CredentialText.CouldNotAsk(hub, null));
        Assert.Equal("Couldn't ask Cloudflare: it didn't answer. Nothing changed.",
            CredentialText.CouldNotAsk(new CredentialSubject("cloudflare", CredentialKind.Cloudflare, "s", null, null, null), null));
    }

    [Fact]
    public async Task What_the_watch_kept_that_cant_be_read_is_started_over()
    {
        await _settings.SetAsync(CredentialKeys.State, "{\"github\": [not json");
        var log = new LogLines<CredentialWatch>();
        var watch = WatchWith(log);
        await SaveGitHubAsync(watch, Token, _clock.GetUtcNow().AddDays(60));

        Assert.Contains(log.All, l => l.StartsWith("Warning: What the token watch had told couldn't be read: it starts over", StringComparison.Ordinal));
        // Started over: kept again as it is now.
        Assert.Contains("\"github\"", await _settings.GetAsync(CredentialKeys.State));
    }

    [Fact]
    public async Task A_look_that_fails_is_logged_and_the_watch_goes_on_and_a_stop_before_the_first_look_looks_at_nothing()
    {
        // Stopped before it began: no look at all.
        var early = WatchWith(NullLogger<CredentialWatch>.Instance);
        var execute = typeof(CredentialWatch).GetMethod("ExecuteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using (var stopped = new CancellationTokenSource())
        {
            stopped.Cancel();
            await (Task)execute.Invoke(early, [stopped.Token])!;
        }
        Assert.Null(await _settings.GetAsync(CredentialKeys.State));

        // Gitberth's settings can't be read: each look fails, is logged, and the next one is waited for.
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        var log = new LogLines<CredentialWatch>();
        var watch = WatchWith(log);
        using var stop = new CancellationTokenSource();
        await watch.StartAsync(stop.Token);
        try
        {
            await Eventually.UntilAsync(() => log.Has("Looking at the tokens Gitberth uses failed"), "the failed look logged");
            // It sleeps till the next tick, an hour on the watch's clock.
            Assert.Equal(CredentialWatch.Tick, (await _clock.NextWaitAsync()).Due);
        }
        finally
        {
            stop.Cancel();
            await watch.StopAsync(CancellationToken.None);
            await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"SettingsGone\" RENAME TO \"Settings\";");
        }
    }

    [Fact]
    public async Task An_answer_that_cant_be_noted_or_a_dismissal_that_cant_be_kept_is_logged_never_thrown()
    {
        await _settings.SetSecretAsync(SettingKeys.GitHubToken, Token);
        await _settings.SetAsync(SettingKeys.GitHubTokenExpires, _clock.GetUtcNow().AddDays(5).ToString("O", CultureInfo.InvariantCulture));
        var log = new LogLines<CredentialWatch>();
        var watch = WatchWith(log);
        await LookAsync(watch);

        // An answer with no kind at all (no reporter sends one): the call that reported it goes on.
        _signals.Report(new CredentialAnswer(null!, null, CredentialVerdict.Refused));
        Assert.Contains(log.All, l => l.StartsWith("Debug: An answer about the", StringComparison.Ordinal) && l.Contains("couldn't be noted", StringComparison.Ordinal));

        // The banner is dismissed while Gitberth's settings refuse every change: shown dismissed here, and logged.
        await SqlAsync(string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_Settings\" BEFORE {on} ON \"Settings\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));
        Assert.True(Board.Dismiss(CredentialWatch.BoardKey(CredentialWatch.GitHubKey)));
        await Eventually.UntilAsync(() => log.Has("The dismissal of the github token's banner couldn't be kept"), "the dismissal's failure logged");
        Assert.Empty(Board.Shown);
    }

    [Fact]
    public async Task The_observer_answers_a_request_whose_address_it_cant_read_as_it_came()
    {
        var heard = new List<CredentialAnswer>();
        _signals.Answered += heard.Add;
        using var invoker = new HttpMessageInvoker(new CredentialObserver(CredentialWatch.GitHubKey, _signals)
        {
            InnerHandler = new Stub(_ => Json(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}""")),
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("user", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(heard);
    }
}
