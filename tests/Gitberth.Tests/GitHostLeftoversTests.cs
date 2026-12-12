using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Logs;
using Gitberth.Previews;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>A settings database of its own, in memory, for the Git-host leftovers' tests.</summary>
internal sealed class HostsDb : IDisposable
{
    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public HostsDb()
    {
        _connection.Open();
        Db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = Db.CreateDbContext()) context.Database.EnsureCreated();
        Settings = new SettingsService(Db, new SecretProtector(new EphemeralDataProtectionProvider()));
        Store = new GitHostStore(Settings);
    }

    public IDbContextFactory<GitberthDb> Db { get; }
    public SettingsService Settings { get; }
    public GitHostStore Store { get; }

    public async Task AddAppAsync(string slug, string owner, string repo)
    {
        await using var db = Db.CreateDbContext();
        db.Apps.Add(new AppDefinition { Name = slug, Slug = slug, Source = AppSource.Git, Owner = owner, Repo = repo, Branch = "main" });
        await db.SaveChangesAsync();
    }

    public void Dispose() => _connection.Dispose();
}

/// <summary>
/// The variables kept with a repo on Forgejo, Gitea and Bitbucket, as on GitHub and GitLab: read for each deploy, saved and
/// deleted from the Environment tab, with what no one can read (a Forgejo secret, a Bitbucket secured variable) said and
/// never passed. Nothing here reaches a real host.
/// </summary>
public sealed class RepoVariablesOnOtherHostsTests : IDisposable
{
    // An instance of these tests' own: the hosts' flavors are remembered for the whole process.
    private const string Instance = "https://forge.example.net";
    private const string GiteaOwner = "gitea:https://forge.example.net/acme";
    private readonly HostsDb _hosts = new();
    private readonly GitLabStub _host = new();
    private readonly AuditLog _audit = new();
    private readonly RepoVariables _variables;

    public RepoVariablesOnOtherHostsTests()
    {
        var factory = new GitLabStub.Factory(_host);
        _variables = new RepoVariables(new GitHubApi(factory), _hosts.Settings, _audit, gitea: new GiteaApi(factory, _hosts.Store),
            bitbucket: new BitbucketApi(factory, _hosts.Store));
    }

    public void Dispose() => _hosts.Dispose();

    private Task ForgejoAsync() =>
        _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge12345", Kind = GitHostKind.Gitea, Address = Instance, Flavor = "Forgejo", Login = "acme" }, "tok-9f8e7d6c5b4a");

    private Task BitbucketAsync() =>
        _hosts.Store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");

    [Fact]
    public async Task Forgejo_lists_its_variables_without_values_so_each_is_read_on_its_own_and_its_secrets_are_named_never_passed()
    {
        await ForgejoAsync();
        _host.Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
        {
            // As Forgejo 11 answers: names in capitals, no values in the list.
            ("GET", "/api/v1/repos/acme/web/actions/variables") => GitLabStub.Json(HttpStatusCode.OK, """[{"owner_id":0,"repo_id":1,"name":"APP_MODE","data":""},{"owner_id":0,"repo_id":1,"name":"API_KEY","data":""}]"""),
            ("GET", "/api/v1/repos/acme/web/actions/variables/APP_MODE") => GitLabStub.Json(HttpStatusCode.OK, """{"name":"APP_MODE","data":"demo"}"""),
            ("GET", "/api/v1/repos/acme/web/actions/variables/API_KEY") => GitLabStub.Json(HttpStatusCode.OK, """{"name":"API_KEY","data":"k-123"}"""),
            ("GET", "/api/v1/repos/acme/web/actions/secrets") => GitLabStub.Json(HttpStatusCode.OK, """[{"name":"DEPLOY_KEY","created_at":"2026-11-30T18:39:20Z"}]"""),
            _ => null,
        };
        var read = await _variables.ForDeployAsync(GiteaOwner, "web");
        Assert.Null(read.Error);
        Assert.Equal([("API_KEY", "k-123"), ("APP_MODE", "demo")], read.Variables.OrderBy(v => v.Name, StringComparer.Ordinal).Select(v => (v.Name, v.Value)));
        Assert.Equal("Not used from Forgejo: the Actions secret DEPLOY_KEY. Forgejo never gives a secret's value out, so set it on the app's Environment tab, marked Secret.",
            Assert.Single(read.Notes));
        Assert.Equal("token tok-9f8e7d6c5b4a", _host.Requests.First().Headers.GetValues("Authorization").Single());
        // The Environment tab's card names them too.
        Assert.Equal(["DEPLOY_KEY"], (await _variables.GetAsync(GiteaOwner, "web")).SecretNames);

        // Gitea lists the values: nothing more is asked.
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/api/v1/repos/acme/web/actions/variables"
            ? GitLabStub.Json(HttpStatusCode.OK, """[{"name":"APP_MODE","data":"demo"}]""") : null;
        var before = _host.Calls.Count;
        Assert.Equal("demo", Assert.Single((await _variables.GetAsync(GiteaOwner, "web")).Variables).Value);
        Assert.DoesNotContain(_host.Calls.Skip(before), c => c.Contains("/actions/variables/APP_MODE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Forgejo_lets_only_the_repos_owner_read_them_and_without_a_token_nothing_is_asked()
    {
        var none = await _variables.GetAsync(GiteaOwner, "web");
        Assert.Equal("No token is saved for Forgejo at forge.example.net, so the repo's Actions variables can't be read. Add one in Settings › Git hosts.", none.Error);
        Assert.Empty(_host.Calls);

        await ForgejoAsync();
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.Forbidden, """{"message":"user should be the owner of the repo","url":"https://forge.example.net/api/swagger"}""");
        var refused = await _variables.GetAsync(GiteaOwner, "web");
        Assert.Equal("Forgejo at forge.example.net lets only the repository's owner read forge.example.net/acme/web's Actions variables, and the token's user isn't its owner. "
            + "Save the owner's token in Settings › Git hosts.", refused.Error);
        Assert.Empty(refused.Variables);
    }

    [Fact]
    public async Task Saving_a_forgejo_variable_changes_the_one_there_or_makes_it_in_capitals_and_the_audit_log_says_so()
    {
        await ForgejoAsync();
        var changed = 0;
        _host.Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
        {
            ("PUT", "/api/v1/repos/acme/web/actions/variables/APP_MODE") => Interlocked.Increment(ref changed) == 1
                ? GitLabStub.Json(HttpStatusCode.NotFound, """{"message":"variable not found"}""") : new HttpResponseMessage(HttpStatusCode.NoContent),
            ("POST", "/api/v1/repos/acme/web/actions/variables/APP_MODE") => new HttpResponseMessage(HttpStatusCode.NoContent),
            ("DELETE", "/api/v1/repos/acme/web/actions/variables/GONE") => GitLabStub.Json(HttpStatusCode.NotFound, """{"message":"variable not found"}"""),
            _ => null,
        };
        // Not there yet: the change finds none, so it's made.
        await _variables.SetAsync(GiteaOwner, "web", "app_mode", "demo");
        Assert.Equal(["PUT /api/v1/repos/acme/web/actions/variables/APP_MODE", "POST /api/v1/repos/acme/web/actions/variables/APP_MODE"], _host.Calls);
        Assert.Equal(("APP_MODE", "demo"), (JsonNode.Parse(_host.BodyOf("PUT /api/v1/repos/acme/web/actions/variables/APP_MODE"))!["name"]!.GetValue<string>(),
            JsonNode.Parse(_host.BodyOf("POST /api/v1/repos/acme/web/actions/variables/APP_MODE"))!["value"]!.GetValue<string>()));
        var saved = Assert.Single(_audit.Entries);
        Assert.Equal(("app.env.gitea.set", "APP_MODE", "Saved the variable APP_MODE to forge.example.net/acme/web's Actions variables in Forgejo: every app from the repo gets it at its next deploy."),
            (saved.Action, saved.Target, saved.Summary));

        // There now: changed in place.
        await _variables.SetAsync(GiteaOwner, "web", "APP_MODE", "live");
        Assert.Equal("PUT /api/v1/repos/acme/web/actions/variables/APP_MODE", _host.Calls[^1]);
        // Deleting one that's gone already counts as deleted.
        await _variables.DeleteAsync(GiteaOwner, "web", "GONE");
        Assert.Equal("app.env.gitea.removed", _audit.Entries[^1].Action);

        // Forgejo's rules for names, said before anything is sent.
        var calls = _host.Calls.Count;
        foreach (var (bad, said) in new[] { ("1BAD", "Use letters"), ("gitea_token", "GITEA_ or GITHUB_"), ("ci", "the name CI") })
            Assert.Contains(said, (await Assert.ThrowsAsync<GiteaApiException>(() => _variables.SetAsync(GiteaOwner, "web", bad, "x"))).Message);
        Assert.Equal(calls, _host.Calls.Count);
        Assert.Null(RepoVariables.GiteaProblem("FORGEJO_URL"));
    }

    [Fact]
    public async Task Bitbucket_repository_variables_come_with_its_secured_ones_named_and_never_passed()
    {
        await BitbucketAsync();
        _host.Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/2.0/repositories/acme/site/pipelines_config/variables") => GitLabStub.Json(HttpStatusCode.OK, """
                {"pagelen":50,"values":[{"type":"pipeline_variable","uuid":"{11111111-0000-0000-0000-000000000001}","key":"APP_MODE","value":"demo","secured":false},
                                        {"type":"pipeline_variable","uuid":"{11111111-0000-0000-0000-000000000002}","key":"STRIPE_KEY","secured":true}]}
                """),
            ("PUT", _) => GitLabStub.Json(HttpStatusCode.OK, "{}"),
            ("DELETE", _) => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => null,
        };
        var read = await _variables.ForDeployAsync("bitbucket:acme", "site");
        Assert.Null(read.Error);
        Assert.Equal([("APP_MODE", "demo", false), ("STRIPE_KEY", "", true)], read.Variables.Select(v => (v.Name, v.Value, v.Secured)));
        Assert.Equal("Not used from Bitbucket: STRIPE_KEY, secured there. Bitbucket never gives a secured value out, so set it on the app's Environment tab, marked Secret.",
            Assert.Single(read.Notes));
        // A secured one has no value, so a deploy never passes it.
        Assert.DoesNotContain(read.Variables, v => v.Secured && v.Value.Length > 0);

        // A new one is made, one there is changed by its UUID, a secured one is left alone and said.
        await _variables.SetAsync("bitbucket:acme", "site", "NEW_ONE", "v1");
        var made = JsonNode.Parse(_host.BodyOf("POST /2.0/repositories/acme/site/pipelines_config/variables"))!;
        Assert.Equal(("NEW_ONE", "v1", false), (made["key"]!.GetValue<string>(), made["value"]!.GetValue<string>(), made["secured"]!.GetValue<bool>()));
        await _variables.SetAsync("bitbucket:acme", "site", "APP_MODE", "live");
        Assert.Contains("PUT /2.0/repositories/acme/site/pipelines_config/variables/%7B11111111-0000-0000-0000-000000000001%7D", _host.Calls);
        var secured = await Assert.ThrowsAsync<BitbucketApiException>(() => _variables.SetAsync("bitbucket:acme", "site", "STRIPE_KEY", "sk-live"));
        Assert.Equal("STRIPE_KEY is secured in Bitbucket, so no app can get it from there. Delete it first to keep a plain one, or set STRIPE_KEY on the app's Environment tab, marked Secret.",
            secured.Message);
        Assert.Equal(("app.env.bitbucket.set", AuditOutcome.Failed), (_audit.Entries[^1].Action, _audit.Entries[^1].Outcome));
        await _variables.DeleteAsync("bitbucket:acme", "site", "STRIPE_KEY");
        Assert.Contains("DELETE /2.0/repositories/acme/site/pipelines_config/variables/%7B11111111-0000-0000-0000-000000000002%7D", _host.Calls);
        Assert.Equal("Bitbucket keeps names that start with BITBUCKET_ for its own variables.", RepoVariables.BitbucketProblem("BITBUCKET_BRANCH"));
    }

    [Fact]
    public void Where_the_repos_variables_are_kept_is_said_with_its_hosts_name()
    {
        // The Databases section's "it replaces …" and a preview's refusal name the repo's own host.
        Assert.Equal("It replaces the repo's Forgejo variable DATABASE_URL.", new Gitberth.Databases.VariableReplaces(false, true, "Forgejo").Text("DATABASE_URL"));
        Assert.Equal("It replaces the repo's GitHub variable DATABASE_URL.", new Gitberth.Databases.VariableReplaces(false, true).Text("DATABASE_URL"));
        Assert.StartsWith("DATABASE_URL would reach this preview with production's value (from the repo's Bitbucket repository variables),",
            PreviewDatabases.Refusal([new PreviewDatabases.Shared("DATABASE_URL", FromGitHub: true)], "web", RepoVariables.Words("bitbucket:acme").Phrase));
    }

    [Fact]
    public void Every_host_but_a_plain_git_server_keeps_variables_and_a_deploys_log_names_where()
    {
        Assert.True(RepoRef.HasRepoVariables("acme"));
        Assert.True(RepoRef.HasRepoVariables("gitlab:acme"));
        Assert.True(RepoRef.HasRepoVariables(GiteaOwner));
        Assert.True(RepoRef.HasRepoVariables("bitbucket:acme"));
        Assert.False(RepoRef.HasRepoVariables("git:https://git.example.com/web.git"));
        Assert.Equal(("the repo's GitHub variables", "GitHub"), RepoVariables.Words("acme"));
        Assert.Equal(("the project's GitLab CI/CD variables", "GitLab"), RepoVariables.Words("gitlab:acme"));
        Assert.Equal(("the repo's Bitbucket repository variables", "Bitbucket"), RepoVariables.Words("bitbucket:acme"));
        Assert.Equal("the repo's Forgejo Actions variables", RepoVariables.Words("gitea:https://unknown.example.net/acme").Phrase);
    }
}

/// <summary>
/// Each webhook Gitberth keeps on a Forgejo, Gitea or Bitbucket repo has a secret of its own (review 1): a delivery is checked
/// against the secret of the repo it names, so whoever reads one repo's webhook can't sign another's. The repos' secrets are
/// made from a root no webhook ever carried, never from the host's one secret that 1.11 put on every webhook. A webhook set
/// before, with that secret, still counts until the keeper moves it over, which it does by itself at its first look; then
/// that secret goes.
/// </summary>
public sealed class RepoWebhookSecretTests : IDisposable
{
    private const string Instance = "https://forge2.example.net";
    private const string Owner = "gitea:https://forge2.example.net/acme";
    private const string HookUrl = "https://hooks.example.com/hooks/gitea/forge23456";
    private readonly HostsDb _hosts = new();
    private readonly WatchState _watch = new();
    private readonly GitHostWebhookEndpoint _endpoint;

    public RepoWebhookSecretTests() =>
        _endpoint = new GitHostWebhookEndpoint(_hosts.Db, _hosts.Store, _watch, new WebhookThrottle(), NullLogger<GitHostWebhookEndpoint>.Instance);

    public void Dispose() => _hosts.Dispose();

    private static string Hex(string secret, byte[] body) =>
        Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();

    private static byte[] Push(string fullName) => Encoding.UTF8.GetBytes($$$"""{"ref":"refs/heads/main","repository":{"full_name":"{{{fullName}}}"}}""");

    // The host as 1.11 left it, with its one webhook secret (every webhook it added there carried it), and two apps' repos.
    private async Task<(GitHostRecord Host, string Legacy)> ForgejoAsync()
    {
        var host = await _hosts.Store.SaveAsync(new GitHostRecord { Id = "forge23456", Kind = GitHostKind.Gitea, Address = Instance, Flavor = "Forgejo" }, "tok-9f8e7d6c5b4a");
        await _hosts.AddAppAsync("web", Owner, "web");
        await _hosts.AddAppAsync("api", Owner, "api");
        return (host, await _hosts.Store.WebhookSecretAsync(host.Id));
    }

    [Fact]
    public async Task A_delivery_is_checked_against_the_secret_of_the_repo_it_names()
    {
        var (host, legacy) = await ForgejoAsync();
        var root = await _hosts.Store.RepoWebhookRootAsync(host.Id);
        // The repos' secrets come from a root of their own, never from the one secret 1.11 put on every webhook.
        Assert.NotEqual(legacy, root);
        var web = Push("acme/web");
        var webSecret = GitHostStore.RepoWebhookSecret(root, "acme/web");
        Assert.Matches("^[0-9a-f]{64}$", webSecret);
        Assert.NotEqual(webSecret, GitHostStore.RepoWebhookSecret(root, "acme/api"));
        // The host's deliveries name the repo in its own case: the same secret.
        Assert.Equal(webSecret, GitHostStore.RepoWebhookSecret(root, "Acme/Web"));

        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", Hex(webSecret, web), web, "10.1.1.9"));
        Assert.True(_watch.TakeWebhookPoke(Owner, "web"));
        // api's secret doesn't sign for web, nor does the host's one secret once nothing says web's webhook still has it,
        // nor a repo's secret made from that one: whoever read it off a 1.11 webhook could make every repo's.
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(GitHostStore.RepoWebhookSecret(root, "acme/api"), web), web, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(legacy, web), web, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(GitHostStore.RepoWebhookSecret(legacy, "acme/web"), web), web, "10.1.1.8"));
        // A delivery that names no repo has no secret to be checked against.
        var nameless = Encoding.UTF8.GetBytes("""{"zen":"hello"}""");
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(root, nameless), nameless, "10.1.1.8"));
        Assert.False(_watch.TakeWebhookPoke(Owner, "api"));
    }

    [Fact]
    public async Task A_webhook_set_with_the_hosts_secret_is_moved_to_its_own_at_the_keepers_first_look_and_the_hosts_secret_goes_once_none_has_it()
    {
        var (host, legacy) = await ForgejoAsync();
        await _hosts.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _hosts.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        // As 1.11 left it: web's webhook, recorded with the host's one secret.
        await _hosts.Settings.SetAsync(GitHostStore.WebhookIdsKey(host.Id), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["forge2.example.net/acme/web"] = new { Id = 5, Url = HookUrl },
        }));
        var web = Push("acme/web");
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", Hex(legacy, web), web, "10.1.1.9"));

        // Forgejo fails web's first change for a moment.
        var patches = 0;
        var forgejo = new GitLabStub
        {
            Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/api/v1/repos/acme/web/hooks") => GitLabStub.Json(HttpStatusCode.OK, $$"""[{"id":5,"type":"gitea","config":{"url":"{{HookUrl}}"},"events":["push"],"active":true}]"""),
                ("GET", "/api/v1/repos/acme/api/hooks") => GitLabStub.Json(HttpStatusCode.OK, "[]"),
                ("PATCH", _) => Interlocked.Increment(ref patches) == 1 ? GitLabStub.Json(HttpStatusCode.BadGateway, "{}") : GitLabStub.Json(HttpStatusCode.OK, "{}"),
                ("POST", "/api/v1/repos/acme/api/hooks") => GitLabStub.Json(HttpStatusCode.Created, """{"id":6}"""),
                _ => null,
            },
        };
        var audit = new AuditLog();
        var keeper = new WebhookKeeper(_hosts.Db, _hosts.Settings, new GitHubWrites(new GitLabStub.Factory(forgejo)), new GitHubIntegrationState(),
            NullLogger<WebhookKeeper>.Instance, audit: audit, gitHosts: _hosts.Store, gitea: new GiteaApi(new GitLabStub.Factory(forgejo), _hosts.Store),
            gitHostStates: new GitHostStates());
        await keeper.EnsureAllAsync();

        // api's webhook is made with its own secret, from a root that isn't the host's one secret. web's stays on that
        // secret for now, and it still signs for web alone.
        var root = await _hosts.Store.ReadRepoWebhookRootAsync(host.Id);
        Assert.NotNull(root);
        Assert.NotEqual(legacy, root);
        Assert.Equal(GitHostStore.RepoWebhookSecret(root, "acme/api"), JsonNode.Parse(forgejo.BodyOf("POST /api/v1/repos/acme/api/hooks"))!["config"]!["secret"]!.GetValue<string>());
        var kept = WebhookKeeper.KeptHooks(await _hosts.Store.WebhookIdsAsync(host.Id));
        Assert.Equal((false, true), (kept["forge2.example.net/acme/web"].Own, kept["forge2.example.net/acme/api"].Own));
        Assert.Equal(legacy, await _hosts.Store.ReadWebhookSecretAsync(host.Id));
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", Hex(legacy, web), web, "10.1.1.9"));
        var api = Push("acme/api");
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(legacy, api), api, "10.1.1.8"));

        // The next look moves web over, and the host's one secret goes: nothing it signs is Gitberth's any more.
        await keeper.EnsureAllAsync();
        Assert.Equal(GitHostStore.RepoWebhookSecret(root, "acme/web"), JsonNode.Parse(forgejo.BodyOf("PATCH /api/v1/repos/acme/web/hooks/5"))!["config"]!["secret"]!.GetValue<string>());
        Assert.True(WebhookKeeper.KeptHooks(await _hosts.Store.WebhookIdsAsync(host.Id))["forge2.example.net/acme/web"].Own);
        var moved = Assert.Single(audit.Entries, e => e.Action == "githost.webhook.moved");
        Assert.Equal("Gave Gitberth's webhook on forge2.example.net/acme/web a secret of its own: its deliveries are checked against that one alone now.", moved.Summary);
        Assert.Null(await _hosts.Store.ReadWebhookSecretAsync(host.Id));

        // From now on only web's own secret signs for it.
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(legacy, web), web, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex(GitHostStore.RepoWebhookSecret(legacy, "acme/web"), web), web, "10.1.1.8"));
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", Hex(GitHostStore.RepoWebhookSecret(root, "acme/web"), web), web, "10.1.1.9"));
        // Done: the next look doesn't set it again.
        var calls = forgejo.Calls.Count;
        await keeper.EnsureAllAsync();
        Assert.Equal(calls, forgejo.Calls.Count);
    }

    [Fact]
    public async Task Bitbucket_s_webhooks_have_a_secret_of_their_own_per_repo_too()
    {
        var host = await _hosts.Store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");
        var root = await _hosts.Store.RepoWebhookRootAsync(host.Id);
        await _hosts.AddAppAsync("site", "bitbucket:acme", "site");
        var site = Push("acme/site");
        Assert.Equal(202, await _endpoint.HandleAsync(null, "repo:push", "sha256=" + Hex(GitHostStore.RepoWebhookSecret(root, "acme/site"), site), site, "10.1.1.9"));
        Assert.Equal(401, await _endpoint.HandleAsync(null, "repo:push", "sha256=" + Hex(GitHostStore.RepoWebhookSecret(root, "acme/other"), site), site, "10.1.1.8"));
    }
}

/// <summary>
/// A plain Git server's webhook: a URL of its own, whose key is checked in fixed time, and the post-receive hook that calls
/// it with the repository's folder; the watcher looks at that repo, or at every repo on the server when the folder names
/// none. The tunnel's webhook rule takes its path.
/// </summary>
public sealed class PlainGitWebhookTests : IDisposable
{
    private readonly HostsDb _hosts = new();
    private readonly WatchState _watch = new();
    private readonly GitHostWebhookEndpoint _endpoint;

    public PlainGitWebhookTests() =>
        _endpoint = new GitHostWebhookEndpoint(_hosts.Db, _hosts.Store, _watch, new WebhookThrottle(), NullLogger<GitHostWebhookEndpoint>.Instance);

    public void Dispose() => _hosts.Dispose();

    private GitHostSettings Settings() => new(_hosts.Store, new GiteaApi(new GitLabStub.Factory(new GitLabStub()), _hosts.Store),
        new BitbucketApi(new GitLabStub.Factory(new GitLabStub()), _hosts.Store), new GitHostStates(),
        new GitClient(new GitberthOptions { DataDir = Path.GetTempPath() }, _hosts.Settings));

    [Fact]
    public async Task A_push_on_the_server_makes_the_watcher_look_at_that_repo_and_a_wrong_key_is_refused()
    {
        var host = await _hosts.Store.SaveAsync(new GitHostRecord { Id = "plain12345", Kind = GitHostKind.Plain, Address = "git.example.com" });
        var settings = Settings();
        var key = await settings.PlainHookKeyAsync(host.Id);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", key);
        Assert.Equal(key, await settings.PlainHookKeyAsync(host.Id));
        await _hosts.AddAppAsync("web", "git:https://git.example.com/team/web.git", "web");
        await _hosts.AddAppAsync("api", "git:git@git.example.com:team/api.git", "api");
        await _hosts.AddAppAsync("elsewhere", "git:https://other.example.com/team/web.git", "web");

        // The bare repo's folder on the server: its path ends with the app's.
        Assert.Equal(202, await _endpoint.HandlePlainAsync(host.Id, key!, "/srv/git/team/web.git", "10.1.1.9"));
        Assert.True(_watch.TakeWebhookPoke("git:https://git.example.com/team/web.git", "web"));
        Assert.False(_watch.TakeWebhookPoke("git:git@git.example.com:team/api.git", "api"));
        Assert.False(_watch.TakeWebhookPoke("git:https://other.example.com/team/web.git", "web"));
        // A folder that names none of them (or none at all): every repo on that server.
        Assert.Equal(202, await _endpoint.HandlePlainAsync(host.Id, key!, "/srv/git/somewhere/else.git", "10.1.1.9"));
        Assert.True(_watch.TakeWebhookPoke("git:https://git.example.com/team/web.git", "web"));
        Assert.True(_watch.TakeWebhookPoke("git:git@git.example.com:team/api.git", "api"));
        Assert.False(_watch.TakeWebhookPoke("git:https://other.example.com/team/web.git", "web"));

        // A wrong key, another host's id, an unknown host: 401, then 429 for the sender past the throttle's limit.
        Assert.Equal(401, await _endpoint.HandlePlainAsync(host.Id, key![..^1] + (key[^1] == 'A' ? 'B' : 'A'), "", "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandlePlainAsync("nosuchhost", key, "", "10.1.1.8"));
        for (var i = 0; i < WebhookThrottle.Limit; i++) await _endpoint.HandlePlainAsync(host.Id, "wrong-key-wrong-key-wrong-key-wrong-key-xxx", "", "10.1.1.7");
        Assert.Equal(429, await _endpoint.HandlePlainAsync(host.Id, "wrong-key-wrong-key-wrong-key-wrong-key-xxx", "", "10.1.1.7"));

        // A new URL: the old one stops working at once.
        Assert.True((await settings.NewPlainHookAsync(host.Id)).Ok);
        var fresh = await settings.PlainHookKeyAsync(host.Id);
        Assert.NotEqual(key, fresh);
        Assert.Equal(401, await _endpoint.HandlePlainAsync(host.Id, key, "", "10.1.1.6"));
        Assert.Equal(202, await _endpoint.HandlePlainAsync(host.Id, fresh!, "", "10.1.1.6"));

        // A server no app deploys from: nothing to look at.
        var lonely = await _hosts.Store.SaveAsync(new GitHostRecord { Id = "plain67890", Kind = GitHostKind.Plain, Address = "lonely.example.com" });
        Assert.Equal(204, await _endpoint.HandlePlainAsync(lonely.Id, (await settings.PlainHookKeyAsync(lonely.Id))!, "", "10.1.1.9"));
    }

    [Fact]
    public async Task The_endpoint_takes_a_post_of_a_folder_and_nothing_else()
    {
        var host = await _hosts.Store.SaveAsync(new GitHostRecord { Id = "plain24680", Kind = GitHostKind.Plain, Address = "git.example.com" });
        var key = (await Settings().PlainHookKeyAsync(host.Id))!;
        await _hosts.AddAppAsync("web", "git:https://git.example.com/team/web.git", "web");
        await _hosts.AddAppAsync("api", "git:https://git.example.com/team/api.git", "api");

        async Task<int> CallAsync(string method, string? body, string? contentType = "text/plain")
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = $"/hooks/git/{host.Id}/{key}";
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.1.1.9");
            if (body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
                context.Request.ContentType = contentType;
            }
            await _endpoint.HandlePlainAsync(context, host.Id, key);
            return context.Response.StatusCode;
        }

        // The post-receive hook's body: the folder, on one line.
        Assert.Equal(202, await CallAsync("POST", "/srv/git/team/web.git\n"));
        Assert.True(_watch.TakeWebhookPoke("git:https://git.example.com/team/web.git", "web"));
        Assert.False(_watch.TakeWebhookPoke("git:https://git.example.com/team/api.git", "api"));
        // A form's repo=… too (curl -d repo=…).
        Assert.Equal(202, await CallAsync("POST", "repo=%2Fsrv%2Fgit%2Fteam%2Fapi.git", "application/x-www-form-urlencoded"));
        Assert.True(_watch.TakeWebhookPoke("git:https://git.example.com/team/api.git", "api"));
        Assert.False(_watch.TakeWebhookPoke("git:https://git.example.com/team/web.git", "web"));
        // Only POST; nothing over 16 KB is read.
        Assert.Equal(405, await CallAsync("GET", null));
        Assert.Equal(413, await CallAsync("POST", new string('a', GitHostWebhookEndpoint.MaxPlainBody + 1)));
        Assert.False(_watch.TakeWebhookPoke("git:https://git.example.com/team/web.git", "web"));
    }

    [Fact]
    public void A_push_through_a_servers_own_webhook_is_told_as_the_servers()
    {
        var actor = RepoWatcher.WebhookActor(GitHost.Plain, "10.1.1.9", "git:git@git.example.com:team/web.git");
        Assert.Equal((AuditActorKind.GitHost, "git.example.com", AuditVia.Webhook, "10.1.1.9"), (actor.Kind, actor.Name, actor.Via, actor.Ip));
    }

    [Theory]
    [InlineData("https://git.example.com/team/web.git", "/srv/git/team/web.git", true)]
    [InlineData("git@git.example.com:team/web.git", "/home/git/repositories/team/web.git", true)]
    [InlineData("ssh://git@git.example.com:2222/srv/git/web.git", "/srv/git/web.git", true)]
    [InlineData("https://git.example.com/web", "/home/me/web/.git", true)]
    [InlineData("https://git.example.com/team/web.git", "/srv/git/other/web.git", false)]
    [InlineData("https://git.example.com/team/web.git", "/srv/git/Team/Web.git", false)]
    [InlineData("https://git.example.com/team/web.git", "web.git", false)]
    public void A_hooks_folder_is_a_repos_when_it_ends_with_the_repos_path(string url, string folder, bool matches)
    {
        Assert.True(PlainGitRepoRef.TryParse(url, out var repo, out _));
        Assert.Equal(matches, PlainGitHooks.Matches(repo!, folder));
    }

    [Fact]
    public void The_hook_posts_the_repos_folder_in_the_background_and_never_fails_a_push()
    {
        var script = PlainGitHooks.Script("https://hooks.example.com/hooks/git/plain12345/abc'def");
        Assert.StartsWith("#!/bin/sh\n", script);
        Assert.DoesNotContain("\r", script);
        Assert.Contains("for url in 'https://hooks.example.com/hooks/git/plain12345/abcdef'; do", script);
        Assert.Contains("--data-binary \"$repo\" \"$url\" && break", script);
        Assert.Contains("--post-data=\"$repo\" \"$url\" && break", script);
        Assert.Contains(") >/dev/null 2>&1 &", script);
        Assert.EndsWith("exit 0\n", script);
        // On your network first, then from the internet: the first that answers.
        Assert.Contains("for url in 'http://10.1.1.80:8080/hooks/git/plain12345/k' 'https://hooks.example.com/hooks/git/plain12345/k'; do",
            PlainGitHooks.Script("http://10.1.1.80:8080/hooks/git/plain12345/k", "https://hooks.example.com/hooks/git/plain12345/k"));
        Assert.Equal("https://hooks.example.com/hooks/git/plain12345/k", PlainGitHooks.Url("https://hooks.example.com/", "plain12345", "k"));
    }

    [Fact]
    public async Task The_hook_script_runs_in_a_real_shell_and_posts_the_folder()
    {
        // Run for real where a POSIX shell is (the test runner's Linux container): curl is swapped for a stub that writes
        // what it was given, so nothing leaves the machine.
        if (!File.Exists("/bin/sh")) return;
        var dir = Directory.CreateTempSubdirectory("gb-hook-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(dir.FullName, "bin")).FullName;
            var calls = Path.Combine(dir.FullName, "calls");
            // The first URL "fails" (as a refused one would), the second answers: the loop stops there.
            await File.WriteAllTextAsync(Path.Combine(bin, "curl"), $"#!/bin/sh\nfor last; do :; done\necho \"$*\" >> '{calls}'\ncase \"$last\" in *first*) exit 22;; esac\nexit 0\n");
            File.SetUnixFileMode(Path.Combine(bin, "curl"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var repo = Directory.CreateDirectory(Path.Combine(dir.FullName, "srv", "team", "web.git")).FullName;
            var hook = Path.Combine(dir.FullName, "post-receive");
            await File.WriteAllTextAsync(hook, PlainGitHooks.Script("http://lan.example/first", "https://hooks.example.com/second", "https://never.example/third"));
            var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", hook)
            {
                WorkingDirectory = repo,
                Environment = { ["PATH"] = $"{bin}:/usr/bin:/bin" },
            })!;
            await run.WaitForExitAsync();
            Assert.Equal(0, run.ExitCode);
            // In the background: give it a moment to write.
            for (var i = 0; i < 50 && (!File.Exists(calls) || File.ReadAllLines(calls).Length < 2); i++) await Task.Delay(100);
            var lines = await File.ReadAllLinesAsync(calls);
            Assert.Equal(2, lines.Length);
            Assert.Equal($"-fsS -m 10 -H Content-Type: text/plain --data-binary {repo} http://lan.example/first", lines[0]);
            Assert.EndsWith($"--data-binary {repo} https://hooks.example.com/second", lines[1]);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_tunnels_webhook_rule_takes_a_git_servers_url_and_an_earlier_rule_is_brought_up_to_it()
    {
        var rx = new Regex(TunnelRoutes.WebhookPath);
        var key = PlainGitHooks.Key("a-root-secret");
        Assert.Matches(rx, $"/hooks/git/plain12345/{key}");
        Assert.DoesNotMatch(rx, "/hooks/git/plain12345");
        Assert.DoesNotMatch(rx, "/hooks/git/plain12345/short");
        Assert.DoesNotMatch(rx, $"/hooks/git/plain12345/{key}/more");
        Assert.DoesNotMatch(rx, $"/hooks/git/PLAIN/{key}");

        var current = JsonNode.Parse($$"""[{"hostname":"hooks.example.com","path":"{{TunnelRoutes.GiteaWebhookPath.Replace("\\", "\\\\")}}","service":"http://localhost:8080"},{"hostname":"hooks.example.com","service":"http_status:404"},{"service":"http_status:404"}]""")!.AsArray();
        var plan = TunnelRoutes.PlanWebhook(current, "hooks.example.com", "http://localhost:8080", []);
        Assert.True(plan.Changed);
        Assert.Equal(TunnelRoutes.WebhookPath, plan.Ingress[0]!["path"]!.GetValue<string>());
        Assert.Equal(3, plan.Ingress.Count);
        Assert.Contains(plan.Notes, n => n.Text == "https://hooks.example.com/hooks/git/… goes to Gitberth now too, for Git servers' webhooks");
    }

    [Fact]
    public async Task A_git_servers_new_name_asks_for_its_password_again()
    {
        var settings = Settings();
        var saved = await settings.SavePlainAsync(null, "git.example.com", "deploy", "s3cr3t-api-key");
        Assert.True(saved.Ok);
        var id = saved.Host!.Id;
        var moved = await settings.SavePlainAsync(id, "git.exmaple.com", "deploy", null);
        Assert.Equal((false, "The server changed, so enter the password again, or forget it: Gitberth never sends the saved one to another server."), (moved.Ok, moved.Message));
        Assert.Equal("git.example.com", (await _hosts.Store.GetAsync(id))!.Address);
        // The same name keeps it; a new one with its password, or with the password forgotten, is saved.
        Assert.True((await settings.SavePlainAsync(id, "git.example.com", "ops", null)).Ok);
        Assert.Equal("s3cr3t-api-key", await _hosts.Store.SecretAsync(id));
        Assert.True((await settings.SavePlainAsync(id, "git.example.org", "ops", "an0ther-s3cr3t")).Ok);
        Assert.Equal(("git.example.org", "an0ther-s3cr3t"), ((await _hosts.Store.GetAsync(id))!.Address, await _hosts.Store.SecretAsync(id)));
        var forgot = await settings.SavePlainAsync(id, "git.example.net", "ops", null, forgetPassword: true);
        Assert.True(forgot.Ok);
        Assert.False(forgot.Host!.HasSecret);
    }
}

/// <summary>Gitberth's own container's lines stay in Gitberth unless a destination chose it (review 1).</summary>
public sealed class OwnLogsTests
{
    [Fact]
    public void A_destination_for_every_app_leaves_gitberths_own_container_out_and_one_that_chose_it_gets_it()
    {
        var own = LogCollector.SourceOf("455b8ea31b6d0123456789", "gitberth", new Dictionary<string, string>(), "455b8ea31b6d");
        Assert.True(own.Own);
        Assert.Equal("ctr:gitberth", own.Key);
        Assert.True(LogCollector.SourceOf("abc", "gitberth", new Dictionary<string, string>(), "gitberth").Own);
        var app = LogCollector.SourceOf("def0123", "gb-web", new Dictionary<string, string> { [LogSources.AppLabel] = "web" }, "455b8ea31b6d");
        Assert.False(app.Own);
        Assert.False(LogCollector.SourceOf("455b8ea31b6d", "gitberth", new Dictionary<string, string>(), null).Own);

        var every = new LogDrain { Kind = DrainKind.Http, Url = "https://logs.example.com/in", AllApps = true };
        Assert.False(every.Covers(own));
        Assert.True(every.Covers(app));
        var chosen = new LogDrain { Kind = DrainKind.Http, Url = "https://logs.example.com/in", AllApps = false, Apps = [new DrainApp("Gitberth", ["ctr:gitberth"])] };
        Assert.True(chosen.Covers(own));
        Assert.False(chosen.Covers(app));
    }
}

/// <summary>
/// A stray SSH key folder (Gitberth stopped mid-command) is swept at the next start: GitClient makes them in the work
/// folder, and the start empties it (review 1).
/// </summary>
public sealed class SshFolderSweepTests
{
    [Fact]
    public void Gitclient_keeps_its_ssh_folders_in_the_work_folder_the_start_empties()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gitberth", "Git", "GitClient.cs"));
        Assert.Contains("Path.Combine(options.WorkDir, \"ssh-\" + Guid.NewGuid()", source);
        var startup = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gitberth", "Services", "StartupTasks.cs"));
        Assert.Contains("foreach (var dir in Directory.EnumerateDirectories(options.WorkDir)) DeployPaths.TryDeleteDirectory(dir);", startup);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Gitberth"))) return dir.FullName;
        throw new InvalidOperationException("The repo's src folder wasn't found above the test's folder.");
    }
}

/// <summary>
/// Previews of forks on the watcher's pass: a Bitbucket pull request from a fork gets a preview when the app allows forks,
/// its head read from the fork, which its deploys fetch from; a Forgejo preview made before the AGit fix is put right as a
/// fork's, and its container gets its variables again; giving or taking forks' secrets does the same. No deploy runs: the
/// rig's queue never starts one, so what's asked of it is read from the deploys it queued.
/// </summary>
public sealed class ForkPreviewLeftoversTests : IDisposable
{
    private const string F = "ffffffffffffffffffffffffffffffffffffffff";
    private const string Main = "1d2948cc693a1d2948cc693a1d2948cc693a1d29";
    private readonly AppsRig _rig = new();
    private readonly GitLabStub _host = new();
    private readonly AuditLog _audit = new();
    private readonly List<string> _lsRemotes = [];
    // Each readable fork's main, by its URL: F unless a test moves it.
    private readonly Dictionary<string, string> _forkHeads = [];
    private readonly PreviewService _previews;
    private readonly int _orb;

    public ForkPreviewLeftoversTests()
    {
        var store = new GitHostStore(_rig.Settings);
        var git = new GitClient(_rig.Options, _rig.Settings, hosts: store)
        {
            Runner = (args, _, _) =>
            {
                var url = args[^1];
                lock (_lsRemotes) _lsRemotes.Add(url);
                return Task.FromResult(url == "https://bitbucket.org/someone/orb.git" || Regex.IsMatch(url, @"^https://bitbucket\.org/fork[0-9]+/orb\.git$")
                    ? new ProcessResult(0, $"ref: refs/heads/main\tHEAD\n{_forkHeads.GetValueOrDefault(url, F)}\trefs/heads/main\n", "")
                    : new ProcessResult(128, "", "remote: Repository not found.\nfatal: repository 'https://bitbucket.org/nobody/orb.git/' not found"));
            },
        };
        var factory = new GitLabStub.Factory(_host);
        _previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings), git, _rig.Home, _rig.Activity,
            new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate, audit: _audit,
            gitea: new GiteaApi(factory, store), bitbucket: new BitbucketApi(factory, store));
        _orb = _rig.OrbId;
    }

    public void Dispose() => _rig.Dispose();

    private async Task OrbAsync(string owner, bool forks, bool forkSecrets = false)
    {
        await using var db = _rig.Db.CreateDbContext();
        await db.Apps.Where(a => a.Id == _orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.Owner, owner).SetProperty(a => a.PreviewMode, PreviewMode.PullRequests)
            .SetProperty(a => a.PreviewForks, forks).SetProperty(a => a.PreviewForkSecrets, forkSecrets));
    }

    private async Task CheckAsync(string owner, RemoteInfo remote, bool poked = true)
    {
        List<AppDefinition> watched;
        await using (var db = _rig.Db.CreateDbContext())
            watched = await RepoWatcher.Watched(db.Apps.AsNoTracking()).Where(a => a.Id == _orb).ToListAsync();
        await _previews.CheckRepoAsync(owner, "orb", remote, poked, watched, new HashSet<int>());
    }

    private async Task<List<PreviewInfo>> PreviewsAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Previews.AsNoTracking().OrderBy(p => p.PullRequest).ToListAsync();
    }

    // A preview that runs, as made before (its own row, its container up).
    private async Task<int> RunningPreviewAsync(int number, bool fromFork, string headRef)
    {
        var id = await _rig.AddAsync(new AppDefinition
        {
            Name = $"orb · PR #{number}", Slug = $"orb-pr-{number}", Owner = "acme", Repo = "orb", ParentAppId = _orb, AutoDeploy = false,
            CurrentImage = $"gitberth/orb-pr-{number}:1", CurrentCommit = Main,
        });
        await _rig.AddAsync(new PreviewInfo
        {
            AppId = id, ParentAppId = _orb, Kind = PreviewKind.PullRequest, Branch = headRef, PullRequest = number, Ref = $"refs/pull/{number}/head", HeadSha = Main,
            FromFork = fromFork, LastActivityAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
        });
        _rig.Engine.AddLike("gb-kanban", $"gb-orb-pr-{number}");
        return id;
    }

    private async Task<List<(int AppId, DeployTrigger Trigger)>> QueuedAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return (await db.Deployments.AsNoTracking().OrderBy(d => d.Id).ToListAsync()).Select(d => (d.AppId, d.Trigger)).ToList();
    }

    [Fact]
    public async Task A_bitbucket_pull_request_from_a_fork_is_previewed_from_the_fork_when_the_app_allows_forks()
    {
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/2.0/repositories/acme/orb/pullrequests" ? GitLabStub.Json(HttpStatusCode.OK, """
            {"values":[{"id":4,"title":"Fix","source":{"branch":{"name":"fix"},"commit":{"hash":"aaaaaaaaaaaa"},"repository":{"full_name":"acme/orb"}},"destination":{"repository":{"full_name":"acme/orb"}}},
                       {"id":5,"title":"From a fork","source":{"branch":{"name":"main"},"commit":{"hash":"ffffffffffff"},"repository":{"full_name":"someone/orb"}},"destination":{"repository":{"full_name":"acme/orb"}}},
                       {"id":6,"title":"Unreadable","source":{"branch":{"name":"main"},"commit":{"hash":"eeeeeeeeeeee"},"repository":{"full_name":"nobody/orb"}},"destination":{"repository":{"full_name":"acme/orb"}}}]}
            """) : null;
        var remote = new RemoteInfo("main", [new RemoteBranch("fix", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), new RemoteBranch("main", Main)]);

        // Forks off: only the repo's own; no fork is asked anything.
        await OrbAsync("bitbucket:acme", forks: false);
        await CheckAsync("bitbucket:acme", remote);
        Assert.Equal([(4, false, (string?)null)], (await PreviewsAsync()).Select(p => (p.PullRequest ?? 0, p.FromFork, p.HeadRepo)));
        Assert.Empty(_lsRemotes);

        // Forks on: the fork's pull request gets one, its head read from the fork (never the repo's own main), and its deploys
        // fetch its branch from there. One whose fork can't be read gets none.
        await OrbAsync("bitbucket:acme", forks: true);
        await CheckAsync("bitbucket:acme", remote);
        var made = await PreviewsAsync();
        Assert.Equal([(4, false, (string?)null), (5, true, "someone/orb")], made.Select(p => (p.PullRequest ?? 0, p.FromFork, p.HeadRepo)));
        Assert.Equal((F, "refs/heads/main"), (made[1].HeadSha, made[1].Ref));
        Assert.Equal(["https://bitbucket.org/someone/orb.git", "https://bitbucket.org/nobody/orb.git"], _lsRemotes);
        Assert.Equal("someone/orb", PreviewNames.HeadRepoOf("bitbucket:acme", made[1])!.FullName);
        // Production can't build a fork's commit Bitbucket keeps in the fork: promoting it says so.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == made[1].AppId).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentCommit, F));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _previews.PromoteAsync(made[1].AppId));
        Assert.StartsWith("This preview's commit is in someone/orb, the fork the pull request comes from", refused.Message);
    }

    [Fact]
    public async Task A_bitbucket_fork_is_read_again_only_for_a_new_commit_and_one_look_reads_so_many_forks_at_most()
    {
        // Ten pull requests, each from a fork of its own, every fork's main at F, as Bitbucket's short hashes say.
        var hashes = Enumerable.Range(1, 10).ToDictionary(n => n, _ => F[..12]);
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/2.0/repositories/acme/orb/pullrequests" ? GitLabStub.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            values = hashes.Select(h => new
            {
                id = h.Key, title = $"PR {h.Key}",
                source = new { branch = new { name = "main" }, commit = new { hash = h.Value }, repository = new { full_name = $"fork{h.Key}/orb" } },
                destination = new { repository = new { full_name = "acme/orb" } },
            }),
        })) : null;
        var remote = new RemoteInfo("main", [new RemoteBranch("main", Main)]);
        await OrbAsync("bitbucket:acme", forks: true);
        _previews.ForkReadsPerLook = 4;
        List<string> Read() { lock (_lsRemotes) return [.. _lsRemotes]; }

        // One look reads four forks at most, the first ones; the next pass asks again by itself, for the rest.
        await CheckAsync("bitbucket:acme", remote);
        Assert.Equal(Enumerable.Range(1, 4).Select(n => $"https://bitbucket.org/fork{n}/orb.git"), Read());
        await CheckAsync("bitbucket:acme", remote, poked: false);
        Assert.Equal(Enumerable.Range(5, 4).Select(n => $"https://bitbucket.org/fork{n}/orb.git"), Read().Skip(4));
        await CheckAsync("bitbucket:acme", remote, poked: false);
        Assert.Equal(["https://bitbucket.org/fork9/orb.git", "https://bitbucket.org/fork10/orb.git"], Read().Skip(8));
        Assert.Equal(10, (await PreviewsAsync()).Count(p => p is { FromFork: true, HeadSha: F }));

        // Every pull request still names the commit its fork had: nothing is read again, however often Bitbucket pokes.
        await CheckAsync("bitbucket:acme", remote);
        await CheckAsync("bitbucket:acme", remote);
        Assert.Equal(10, Read().Count);

        // A new commit in one fork: that fork alone is read, and its preview follows it.
        const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        _forkHeads["https://bitbucket.org/fork3/orb.git"] = A;
        hashes[3] = A[..12];
        await CheckAsync("bitbucket:acme", remote);
        Assert.Equal(["https://bitbucket.org/fork3/orb.git"], Read().Skip(10));
        Assert.Equal(A, (await PreviewsAsync()).Single(p => p.PullRequest == 3).HeadSha);
    }

    [Fact]
    public async Task A_preview_made_before_the_agit_fix_is_put_right_as_a_forks_and_gets_its_variables_again()
    {
        await OrbAsync("gitea:https://forge3.example.net/acme", forks: true);
        var preview = await RunningPreviewAsync(2, fromFork: false, headRef: "refs/pull/2/head");
        // As Forgejo answers an AGit pull request: the repo itself, no branch.
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/api/v1/repos/acme/orb/pulls" ? GitLabStub.Json(HttpStatusCode.OK, """
            [{"number":2,"title":"For review","head":{"label":"","ref":"refs/pull/2/head","sha":"MAIN","repo":{"id":7}},"base":{"label":"main","ref":"main","repo":{"id":7}}}]
            """.Replace("MAIN", Main, StringComparison.Ordinal)) : null;
        await CheckAsync("gitea:https://forge3.example.net/acme", new RemoteInfo("main", [new RemoteBranch("main", Main)], [new RemotePull(2, Main)]));

        Assert.True(Assert.Single(await PreviewsAsync()).FromFork);
        var entry = Assert.Single(_audit.Entries, e => e.Action == "preview.fork");
        Assert.Contains("says its pull request is someone else's code", entry.Summary);
        // Its container gets its settings again now, without a build: what reaches the host, and the app's secrets, go.
        Assert.Contains((preview, DeployTrigger.ConfigChange), await QueuedAsync());
    }

    [Fact]
    public async Task Giving_forks_previews_the_apps_secrets_or_taking_them_away_reaches_the_running_ones_and_forks_off_takes_them_too()
    {
        await OrbAsync("acme", forks: true);
        var fork = await RunningPreviewAsync(7, fromFork: true, headRef: "patch-1");
        var own = await RunningPreviewAsync(8, fromFork: false, headRef: "feature");

        var saved = await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.PullRequests, 3, 7, Forks: true, Protect: true, ForkSecrets: true));
        Assert.Null(saved.Problem);
        Assert.True((await _rig.RowAsync(a => a.Id == _orb))!.PreviewForkSecrets);
        // The fork's preview gets them now; the repo's own had them all along.
        Assert.Equal([(fork, DeployTrigger.ConfigChange)], await QueuedAsync());
        var change = Assert.Single(_audit.Entries, e => e.Action == "app.previews.changed");
        Assert.Contains(change.Changes, c => c is { Field: "Forks' previews get secrets", From: "off", To: "on" });

        // Forks off: their previews go, and their secrets with them, so turned on again later, forks start without.
        await _previews.SaveSettingsAsync(_orb, new PreviewSettings(PreviewMode.PullRequests, 3, 7, Forks: false, Protect: true, ForkSecrets: true));
        var orb = (await _rig.RowAsync(a => a.Id == _orb))!;
        Assert.Equal((false, false), (orb.PreviewForks, orb.PreviewForkSecrets));
        Assert.NotNull(await _rig.RowAsync(a => a.Id == own));
    }
}

/// <summary>
/// Previews that changed what they are: one made before the AGit fix whose host says now it's a fork's is put right; a
/// Bitbucket pull request whose fork can't be read gets no preview, and one it has stays as it is.
/// </summary>
public sealed class PreviewPlanLeftoversTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly Dictionary<string, string> Noted = new() { [PreviewPlanner.BaselineKey] = "1" };

    private static PreviewPlan Plan(bool forks, PullRequestInfo[] pulls, params ExistingPreview[] existing) =>
        PreviewPlanner.Plan(new PreviewSettingsFacts(PreviewMode.PullRequests, "main", forks, 7), [new RemoteBranch("main", B)], pulls, [], existing, Noted, Now);

    [Fact]
    public void A_preview_its_host_says_is_a_forks_now_becomes_one_and_never_goes_back()
    {
        var made = new ExistingPreview(5, PreviewKind.PullRequest, "refs/pull/3/head", 3, "For review", A, FromFork: false, Now.AddHours(-1), GitHost.Gitea);
        var pull = new PullRequestInfo(3, "For review", "refs/pull/3/head", A, FromFork: true);
        // Forks on: put right, without a new commit.
        Assert.Equal([new PreviewUpdate(5, A, "For review", NewCommit: false, BecameFork: true)], Plan(forks: true, [pull], made).Update);
        // Forks off: it goes, as a fork's does.
        Assert.Equal([(5, PreviewPlanner.ForksOffReason)], Plan(forks: false, [pull], made).Remove.Select(r => (r.AppId, r.Reason)));
        // A fork's preview the host calls its own repo's stays a fork's: nothing to put right.
        var fork = made with { FromFork = true };
        Assert.Empty(Plan(forks: true, [pull with { FromFork = false }], fork).Update);
    }

    [Fact]
    public void A_pull_request_whose_head_couldnt_be_read_gets_no_preview_and_one_it_has_stays_as_it_is()
    {
        var unread = new PullRequestInfo(7, "From a fork", "patch-1", "", FromFork: true, HeadRepo: "someone/site");
        var plan = Plan(forks: true, [unread]);
        Assert.Empty(plan.Create);
        var has = new ExistingPreview(9, PreviewKind.PullRequest, "patch-1", 7, "From a fork", A, FromFork: true, Now.AddHours(-1), GitHost.Bitbucket);
        plan = Plan(forks: true, [unread], has);
        Assert.Empty(plan.Update);
        Assert.Empty(plan.Remove);
        // Read again: its new commit, and a new one is made from the fork.
        plan = Plan(forks: true, [unread with { HeadSha = B }]);
        var target = Assert.Single(plan.Create);
        Assert.Equal((7, true, "someone/site"), (target.PullRequest, target.FromFork, target.HeadRepo));
    }

    [Fact]
    public void A_bitbucket_forks_name_is_read_strictly()
    {
        Assert.Equal("someone/site", PreviewNames.BitbucketFork("someone/site")!.FullName);
        foreach (var bad in new[] { null, "", "someone", "a/b/c", "some one/site", "someone/site?x", "../site", "someone/si:te" })
            Assert.Null(PreviewNames.BitbucketFork(bad));
        var info = new PreviewInfo { HeadRepo = "someone/site" };
        Assert.Equal("someone/site", PreviewNames.HeadRepoOf("bitbucket:acme", info)!.FullName);
        Assert.Null(PreviewNames.HeadRepoOf("acme", info));
        Assert.Null(PreviewNames.HeadRepoOf("bitbucket:acme", new PreviewInfo()));
    }
}
