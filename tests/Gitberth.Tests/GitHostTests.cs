using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Any Git host (builder A): a pasted URL is read as GitHub's, Gitberth's GitLab's, an added Forgejo or Gitea instance's,
/// Bitbucket's or plain Git's; each is kept in an app's Owner and Repo columns and read back the same; a password is never
/// part of a URL; and the links and names follow the host.
/// </summary>
public sealed class GitHostRefTests
{
    private const string GitLabCom = "https://gitlab.com";
    private static readonly GitHostRecord Forgejo = new() { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com", Flavor = "Forgejo" };
    private static readonly GitHostRecord UnderPath = new() { Id = "zyxwvu9876", Kind = GitHostKind.Gitea, Address = "http://10.1.1.5:3000/git", Flavor = "Gitea" };
    private static readonly IReadOnlyList<GitHostRecord> Hosts = [Forgejo, UnderPath];

    private static RepoRef Parse(string url)
    {
        Assert.True(RepoUrls.TryParse(url, GitLabCom, Hosts, out var repo, out var error), error);
        return repo!;
    }

    [Theory]
    [InlineData("https://github.com/acme/web", GitHost.GitHub)]
    [InlineData("git@github.com:acme/web.git", GitHost.GitHub)]
    [InlineData("https://gitlab.com/acme/platform/web", GitHost.GitLab)]
    [InlineData("https://git.example.com/acme/web", GitHost.Gitea)]
    [InlineData("git.example.com/acme/web.git", GitHost.Gitea)]
    [InlineData("git@git.example.com:acme/web.git", GitHost.Gitea)]
    [InlineData("http://10.1.1.5:3000/git/acme/web", GitHost.Gitea)]
    [InlineData("https://bitbucket.org/acme/web", GitHost.Bitbucket)]
    [InlineData("git@bitbucket.org:acme/web.git", GitHost.Bitbucket)]
    [InlineData("https://someone@bitbucket.org/acme/web.git", GitHost.Bitbucket)]
    [InlineData("https://other.example.com/srv/git/web.git", GitHost.Plain)]
    [InlineData("ssh://git@other.example.com:2222/srv/web.git", GitHost.Plain)]
    [InlineData("git@other.example.com:team/web.git", GitHost.Plain)]
    [InlineData("http://10.1.1.5:3000/acme/web", GitHost.Plain)]
    public void A_pasted_url_is_read_as_its_hosts(string url, GitHost host) => Assert.Equal(host, Parse(url).Host);

    [Fact]
    public void A_forgejo_repo_keeps_its_instance_in_its_owner_column_and_reads_back_the_same()
    {
        var repo = Assert.IsType<GiteaRepoRef>(Parse("https://git.example.com/acme/web/src/branch/main/site"));
        Assert.Equal(("gitea:https://git.example.com/acme", "web", "git.example.com/acme/web", "web", "main/site"),
            (repo.AppOwner, repo.AppRepo, repo.FullName, repo.Name, repo.TreeOf));
        Assert.Equal("https://git.example.com/acme/web.git", repo.CloneUrl);
        Assert.Equal(repo with { TreePath = null }, RepoRef.Of(repo.AppOwner, repo.AppRepo));
        Assert.Equal(GitHost.Gitea, RepoRef.HostOf(repo.AppOwner));
        // Under a path, on its own port.
        var deep = Assert.IsType<GiteaRepoRef>(Parse("http://10.1.1.5:3000/git/acme/web.git"));
        Assert.Equal(("http://10.1.1.5:3000/git", "acme", "web", "10.1.1.5:3000/git/acme/web"), (deep.Instance, deep.Owner, deep.Repo, deep.FullName));
        Assert.Equal(deep, RepoRef.Of(deep.AppOwner, deep.AppRepo));
        // An ssh URL of the instance clones over https from the instance, with its token.
        var ssh = Assert.IsType<GiteaRepoRef>(Parse("git@git.example.com:acme/web.git"));
        Assert.Equal("https://git.example.com/acme/web.git", ssh.CloneUrl);
    }

    [Fact]
    public void A_bitbucket_repo_and_a_plain_one_keep_what_clones_them()
    {
        var bitbucket = Assert.IsType<BitbucketRepoRef>(Parse("https://bitbucket.org/acme/web/src/main/api"));
        Assert.Equal(("bitbucket:acme", "web", "acme/web", "main/api", "https://bitbucket.org/acme/web.git"),
            (bitbucket.AppOwner, bitbucket.AppRepo, bitbucket.FullName, bitbucket.TreeOf, bitbucket.CloneUrl));
        Assert.Equal(bitbucket with { TreePath = null }, RepoRef.Of(bitbucket.AppOwner, bitbucket.AppRepo));

        var https = Assert.IsType<PlainGitRepoRef>(Parse("https://Other.Example.com/srv/git/web.git"));
        Assert.Equal(("git:https://other.example.com/srv/git/web.git", "web", "other.example.com/srv/git/web", false, "other.example.com"),
            (https.AppOwner, https.AppRepo, https.FullName, https.Ssh, https.Server));
        Assert.Equal(https, RepoRef.Of(https.AppOwner, https.AppRepo));

        var scp = Assert.IsType<PlainGitRepoRef>(Parse("git@other.example.com:team/web.git"));
        Assert.Equal(("git@other.example.com:team/web.git", "other.example.com:team/web", true, null), (scp.Url, scp.FullName, scp.Ssh, scp.SshPort));
        var port = Assert.IsType<PlainGitRepoRef>(Parse("ssh://git@other.example.com:2222/srv/web.git"));
        Assert.Equal((true, 2222, "other.example.com:2222/srv/web"), (port.Ssh, port.SshPort, port.FullName));
        // The same name on two hosts is two repos wherever Gitberth keys by Owner/Repo.
        Assert.NotEqual($"{https.AppOwner}/{https.AppRepo}", $"{bitbucket.AppOwner}/{bitbucket.AppRepo}");
    }

    [Theory]
    [InlineData("https://user:s3cr3t-api-key@other.example.com/web.git", "Leave the password out of the URL")]
    [InlineData("https://other.example.com/web.git?x=1", "without a query")]
    [InlineData("ftp://other.example.com/web.git", "Paste a Git URL")]
    [InlineData("https://other.example.com/", "needs a repository's path")]
    [InlineData("-uhoh@other.example.com:web.git", "doesn't look like a Git URL")]
    // A host ssh would read as an option is never taken.
    [InlineData("ssh://-oProxyCommand=x/web.git", "Paste a Git URL")]
    [InlineData("git@-oProxyCommand:web.git", "Paste a Git URL")]
    [InlineData("https://bitbucket.org/acme", "needs a workspace and a repository")]
    [InlineData("https://git.example.com/acme", "needs an owner and a repository")]
    public void A_url_gitberth_cant_take_says_why(string url, string why)
    {
        Assert.False(RepoUrls.TryParse(url, GitLabCom, Hosts, out var repo, out var error));
        Assert.Null(repo);
        Assert.Contains(why, error);
    }

    [Fact]
    public void A_user_written_into_an_https_url_is_left_out_and_a_ssh_user_is_kept()
    {
        Assert.Equal("https://other.example.com/web.git", Assert.IsType<PlainGitRepoRef>(Parse("https://deploy@other.example.com/web.git")).Url);
        Assert.Equal("ssh://deploy@other.example.com/srv/web.git", Assert.IsType<PlainGitRepoRef>(Parse("ssh://deploy@other.example.com/srv/web.git")).Url);
        Assert.False(RepoUrls.TryParse(" ", GitLabCom, Hosts, out _, out var empty));
        Assert.Equal(RepoUrls.Empty, empty);
    }

    [Fact]
    public void Names_links_and_words_follow_the_host()
    {
        GitHostWords.Remember([("https://git.example.com", "Forgejo"), ("http://10.1.1.5:3000/git", "Gitea")]);
        Assert.Equal("Forgejo", GitHostWords.NameOf("gitea:https://git.example.com/acme"));
        Assert.Equal("Gitea", GitHostWords.NameOf("gitea:http://10.1.1.5:3000/git/acme"));
        Assert.Equal(("Bitbucket", "Git", "GitLab", "GitHub"),
            (GitHostWords.NameOf("bitbucket:acme"), GitHostWords.NameOf("git:https://x.example.com/web.git"), GitHostWords.NameOf("gitlab:acme"), GitHostWords.NameOf("acme")));
        Assert.Equal("https://git.example.com/acme/web/pulls/7", GitHostWords.PullOrBranchUrl("gitea:https://git.example.com/acme", "web", GitLabCom, true, 7, "f"));
        Assert.Equal("https://git.example.com/acme/web/src/branch/feature/x", GitHostWords.PullOrBranchUrl("gitea:https://git.example.com/acme", "web", GitLabCom, false, null, "feature/x"));
        Assert.Equal("https://bitbucket.org/acme/web/pull-requests/3", GitHostWords.PullOrBranchUrl("bitbucket:acme", "web", GitLabCom, true, 3, "f"));
        Assert.Null(GitHostWords.PullOrBranchUrl("git:https://x.example.com/web.git", "web", GitLabCom, false, null, "main"));
        var app = new AppDefinition { Owner = "git:https://x.example.com/web.git", Repo = "web" };
        Assert.Equal(("", "x.example.com/web", GitHost.Plain), (app.RepoWebUrlOn(GitLabCom), app.RepoFullName, app.RepoHost));
        Assert.Equal("https://bitbucket.org/acme/web", new AppDefinition { Owner = "bitbucket:acme", Repo = "web" }.RepoWebUrlOn(GitLabCom));
        // A Bitbucket pull request's preview fetches its branch; Forgejo's, as GitHub's, its pull request's head.
        Assert.Equal("refs/heads/feature", Previews.PreviewNames.Ref(PreviewKind.PullRequest, "feature", 3, GitHost.Bitbucket));
        Assert.Equal("refs/pull/3/head", Previews.PreviewNames.Ref(PreviewKind.PullRequest, "feature", 3, GitHost.Gitea));
    }

    [Fact]
    public void Every_host_with_an_api_has_repo_variables_and_a_plain_git_server_none()
    {
        Assert.True(RepoRef.HasRepoVariables("acme"));
        Assert.True(RepoRef.HasRepoVariables("gitlab:acme"));
        Assert.True(RepoRef.HasRepoVariables("gitea:https://git.example.com/acme"));
        Assert.True(RepoRef.HasRepoVariables("bitbucket:acme"));
        Assert.False(RepoRef.HasRepoVariables("git:https://x.example.com/web.git"));
    }
}

/// <summary>Settings › Git hosts as it's kept: settings rows, secrets encrypted, SSH key pairs, pinned host keys.</summary>
public sealed class GitHostStoreTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SettingsService _settings;
    private readonly GitHostStore _store;

    public GitHostStoreTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = _db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider()));
        _store = new GitHostStore(_settings);
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task A_host_is_kept_without_its_secret_which_is_encrypted_in_its_own_row()
    {
        var host = await _store.SaveAsync(new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Gitea, Address = "https://git.example.com", Flavor = "Forgejo" },
            "tok-9f8e7d6c5b4a");
        Assert.True(host.HasSecret);
        Assert.Matches("^[a-z0-9]{10}$", host.Id);
        var list = await _settings.GetAsync(GitHostStore.ListKey);
        Assert.DoesNotContain("tok-9f8e7d6c5b4a", list);
        Assert.DoesNotContain("tok-9f8e7d6c5b4a", await _settings.GetAsync(GitHostStore.SecretKey(host.Id)));
        Assert.Equal("tok-9f8e7d6c5b4a", await _store.SecretAsync(host.Id));
        Assert.Equal(host.Id, (await _store.GiteaAsync("https://git.example.com/"))?.Id);

        // Saved again without a secret, it keeps the one it has; forgotten, it has none.
        var again = await _store.SaveAsync(host with { Version = "9.0.3" });
        Assert.True(again.HasSecret);
        var plain = await _store.SaveAsync(new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Plain, Address = "other.example.com", Username = "deploy" }, "s3cr3t-api-key");
        var forgot = await _store.SaveAsync(plain, forgetSecret: true);
        Assert.False(forgot.HasSecret);
        Assert.Null(await _store.SecretAsync(plain.Id));

        // Removed, its secrets go too.
        await _store.MakeSshKeyAsync(plain.Id);
        Assert.NotNull(await _store.SshKeyAsync(plain.Id));
        Assert.NotNull(await _store.RemoveAsync(plain.Id));
        Assert.Null(await _store.SshKeyAsync(plain.Id));
        Assert.Null(await _store.PlainAsync("other.example.com"));
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task An_ssh_key_pair_is_one_ssh_takes_and_its_public_half_is_on_the_host()
    {
        var host = await _store.SaveAsync(new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Plain, Address = "other.example.com" });
        var publicKey = await _store.MakeSshKeyAsync(host.Id);
        var parts = publicKey.Split(' ');
        Assert.Equal((SshKeys.KeyType, "gitberth@other.example.com"), (parts[0], parts[2]));
        // The blob is the key's type, its curve and the point, each length-prefixed, as authorized_keys has it.
        var blob = Convert.FromBase64String(parts[1]);
        Assert.Equal(SshKeys.KeyType, Encoding.ASCII.GetString(blob, 4, (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(blob)));
        Assert.Equal(4 + 19 + 4 + 8 + 4 + 65, blob.Length);
        var pem = await _store.SshKeyAsync(host.Id);
        Assert.StartsWith("-----BEGIN EC PRIVATE KEY-----", pem);
        using var key = ECDsa.Create();
        key.ImportFromPem(pem);
        var q = key.ExportParameters(false).Q;
        Assert.Equal([0x04, .. q.X!, .. q.Y!], blob[^65..]);
        Assert.Equal(publicKey, (await _store.GetAsync(host.Id))!.SshPublicKey);
        Assert.Matches("^SHA256:[A-Za-z0-9+/]{43}$", SshKeys.Fingerprint(publicKey));
        Assert.Equal(("[other.example.com]:2222", "ssh-ed25519"), (SshKeys.HostOf("[other.example.com]:2222 ssh-ed25519 AAAAC3Nza"), SshKeys.TypeOf("[other.example.com]:2222 ssh-ed25519 AAAAC3Nza")));
    }

    [Fact]
    public void A_list_it_can_t_read_is_none_and_one_with_unknown_fields_still_reads()
    {
        Assert.Empty(GitHostStore.Parse("not json"));
        var hosts = GitHostStore.Parse("""[{"id":"abcdef1234","kind":"Gitea","address":"https://git.example.com","later":"field"},{"id":"","kind":"Plain","address":"x"}]""");
        Assert.Equal(("abcdef1234", GitHostKind.Gitea, true, true), (hosts.Single().Id, hosts.Single().Kind, hosts.Single().Statuses, hosts.Single().Comments));
    }
}

/// <summary>Forgejo's and Gitea's API, and Bitbucket's, as Gitberth calls them: nothing here reaches either.</summary>
public sealed class GitHostApiTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SettingsService _settings;
    private readonly GitHostStore _store;
    private readonly GitLabStub _host = new();
    private readonly GiteaApi _gitea;
    private readonly BitbucketApi _bitbucket;
    private static readonly GiteaRepoRef Web = new("https://git.example.com", "acme", "web");
    private static readonly BitbucketRepoRef Site = new("acme", "site");

    public GitHostApiTests()
    {
        _connection.Open();
        var db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(db, new SecretProtector(new EphemeralDataProtectionProvider()));
        _store = new GitHostStore(_settings);
        _gitea = new GiteaApi(new GitLabStub.Factory(_host), _store);
        _bitbucket = new BitbucketApi(new GitLabStub.Factory(_host), _store);
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task Test_says_which_one_an_instance_is_and_who_the_token_is()
    {
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/forgejo/v1/version" => GitLabStub.Json(HttpStatusCode.OK, """{"version":"9.0.3+gitea-1.22.0"}"""),
            "/api/v1/user" => GitLabStub.Json(HttpStatusCode.OK, """{"login":"e2e-admin"}"""),
            _ => null,
        };
        var forgejo = await _gitea.CheckAsync("https://git.example.com", "tok-9f8e7d6c5b4a");
        Assert.Equal((true, "Forgejo", "9.0.3+gitea-1.22.0", true, "e2e-admin"), (forgejo.Reached, forgejo.Flavor, forgejo.Version, forgejo.Valid, forgejo.Login));
        Assert.Equal("token tok-9f8e7d6c5b4a", _host.Requests.Last().Headers.GetValues("Authorization").Single());

        // Gitea has no Forgejo version API; a refused token is refused.
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/forgejo/v1/version" => GitLabStub.Json(HttpStatusCode.NotFound, "{}"),
            "/api/v1/version" => GitLabStub.Json(HttpStatusCode.OK, """{"version":"1.22.3"}"""),
            "/api/v1/user" => GitLabStub.Json(HttpStatusCode.Unauthorized, """{"message":"token is required"}"""),
            _ => null,
        };
        var gitea = await _gitea.CheckAsync("https://git.example.com", "tok-9f8e7d6c5b4a");
        Assert.Equal((true, "Gitea", false), (gitea.Reached, gitea.Flavor, gitea.Valid));

        // Something that isn't Forgejo or Gitea at all.
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.NotFound, "<html></html>");
        var other = await _gitea.CheckAsync("https://git.example.com", null);
        Assert.False(other.Reached);
        Assert.Contains("didn't answer like Forgejo or Gitea", other.Warning);
    }

    [Fact]
    public async Task A_saved_token_never_goes_to_a_new_address_it_has_to_be_entered_again()
    {
        var saved = await _store.SaveAsync(new GitHostRecord { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com", Flavor = "Forgejo" },
            "tok-9f8e7d6c5b4a");
        var hosts = new GitHostSettings(_store, _gitea, _bitbucket, new GitHostStates(), new GitClient(new GitberthOptions { DataDir = Path.GetTempPath() }, _settings));

        // A new address (a typo, say) without a token: refused, and nothing is sent anywhere.
        var said = await hosts.SaveGiteaAsync(saved.Id, "https://git.exmaple.com", null);
        Assert.False(said.Ok);
        Assert.Equal("The address changed, so enter the token again: Gitberth never sends the saved one to another address.", said.Message);
        Assert.Empty(_host.Calls);
        Assert.Equal("https://git.example.com", (await _store.GetAsync(saved.Id))!.Address);

        // With the token entered again, it's checked there and kept.
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/forgejo/v1/version" => GitLabStub.Json(HttpStatusCode.OK, """{"version":"11.0.16+gitea-1.22.0"}"""),
            "/api/v1/user" => GitLabStub.Json(HttpStatusCode.OK, """{"login":"e2e-admin"}"""),
            _ => null,
        };
        Assert.True((await hosts.SaveGiteaAsync(saved.Id, "https://git.example.org", "s3cr3t-api-key")).Ok);
        Assert.All(_host.Requests, r => Assert.Equal("git.example.org", r.RequestUri!.Host));
        Assert.Equal("token s3cr3t-api-key", _host.Requests.Last().Headers.GetValues("Authorization").Single());
        Assert.Equal(("https://git.example.org", "s3cr3t-api-key"), ((await _store.GetAsync(saved.Id))!.Address, await _store.SecretAsync(saved.Id)));
    }

    [Fact]
    public async Task Pull_requests_say_which_come_from_forks_and_the_webhook_is_found_and_set()
    {
        await _store.SaveAsync(new GitHostRecord { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com" }, "tok-9f8e7d6c5b4a");
        _host.Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
        {
            // As Forgejo answers: a pull request from a branch of the repo, one from a fork, and one pushed for review (AGit,
            // git push origin HEAD:refs/for/main/topic), which anyone who can read the repo can open: its head is the repo
            // itself, with no branch.
            ("GET", "/api/v1/repos/acme/web/pulls") => GitLabStub.Json(HttpStatusCode.OK, """
                [{"number":1,"title":"Mine","html_url":"https://git.example.com/acme/web/pulls/1","head":{"label":"feature","ref":"feature","sha":"1111111111111111111111111111111111111111","repo_id":7,"repo":{"id":7}},"base":{"label":"main","ref":"main","repo_id":7,"repo":{"id":7}}},
                 {"number":2,"title":"Theirs","head":{"label":"main","ref":"main","sha":"2222222222222222222222222222222222222222","repo_id":9,"repo":{"id":9}},"base":{"label":"main","ref":"main","repo_id":7,"repo":{"id":7}}},
                 {"number":3,"title":"For review","head":{"label":"","ref":"refs/pull/3/head","sha":"3333333333333333333333333333333333333333","repo_id":7,"repo":{"id":7}},"base":{"label":"main","ref":"main","repo_id":7,"repo":{"id":7}}}]
                """),
            ("GET", "/api/v1/repos/acme/web/hooks") => GitLabStub.Json(HttpStatusCode.OK, """[{"id":5,"type":"gitea","config":{"url":"https://hooks.example.com/hooks/gitea/abcdef1234"},"events":["push"],"active":true}]"""),
            _ => null,
        };
        var pulls = await _gitea.ListOpenPullsAsync(Web);
        // Only the one from a branch of the repo is the repo's own: the one pushed for review is someone else's code, as a fork's is.
        Assert.Equal([(1, "feature", false), (2, "main", true), (3, "refs/pull/3/head", true)], pulls.Select(p => (p.Number, p.HeadRef, p.FromFork)));
        Assert.Contains("GET /api/v1/repos/acme/web/pulls?state=open&limit=50&page=1", _host.Calls);

        var conn = await _gitea.ConnectionAsync(Web);
        var hooks = await _gitea.ListHooksAsync(conn, Web);
        Assert.Equal((5L, "https://hooks.example.com/hooks/gitea/abcdef1234"), (hooks.Single().Id, hooks.Single().Url));
        Assert.Equal(5, await _gitea.SaveHookAsync(conn, Web, 5, "https://hooks.example.com/hooks/gitea/abcdef1234", "s3cr3t-api-key"));
        var patch = JsonNode.Parse(_host.BodyOf("PATCH /api/v1/repos/acme/web/hooks/5"))!;
        Assert.Equal(("json", "s3cr3t-api-key", "push,pull_request"),
            (patch["config"]!["content_type"]!.GetValue<string>(), patch["config"]!["secret"]!.GetValue<string>(), string.Join(',', patch["events"]!.AsArray().Select(e => e!.GetValue<string>()))));
        Assert.Equal(1, await _gitea.SaveHookAsync(conn, Web, null, "https://hooks.example.com/hooks/gitea/abcdef1234", "s3cr3t-api-key"));
        Assert.Equal("gitea", JsonNode.Parse(_host.BodyOf("POST /api/v1/repos/acme/web/hooks"))!["type"]!.GetValue<string>());

        // A status in GitHub's words, and a refusal said as the permission it lacks.
        await _gitea.SetStatusAsync(conn, Web, "1111111111111111111111111111111111111111", new CommitStatus("pending", "Building", "Gitberth: web", null));
        Assert.Equal("pending", JsonNode.Parse(_host.BodyOf("POST /api/v1/repos/acme/web/statuses/1111111111111111111111111111111111111111"))!["state"]!.GetValue<string>());
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.Forbidden, """{"message":"forbidden"}""");
        var refused = await Assert.ThrowsAsync<GiteaWriteException>(() => _gitea.SetStatusAsync(conn, Web, "1111111", new CommitStatus("success", "Live", "Gitberth: web", null)));
        Assert.True(refused.MissingPermission);
        _host.Respond = _ => GitLabStub.Json(HttpStatusCode.Unauthorized, "{}");
        Assert.True((await Assert.ThrowsAsync<GiteaWriteException>(() => _gitea.CreateCommentAsync(conn, Web, 1, "hi"))).BadToken);
    }

    [Fact]
    public async Task Bitbucket_signs_in_with_basic_and_its_webhooks_uuids_are_numbers_gitberth_keeps()
    {
        await _store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "ops@example.com" }, "s3cr3t-api-key");
        _host.Respond = r => (r.Method.Method, r.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/2.0/user") => GitLabStub.Json(HttpStatusCode.OK, """{"username":"acme-ops"}"""),
            ("GET", "/2.0/repositories/acme/site/pullrequests") => GitLabStub.Json(HttpStatusCode.OK, """
                {"values":[{"id":4,"title":"Fix","source":{"branch":{"name":"fix"},"commit":{"hash":"abcdef123456"},"repository":{"full_name":"acme/site"}},"destination":{"repository":{"full_name":"acme/site"}},"links":{"html":{"href":"https://bitbucket.org/acme/site/pull-requests/4"}}},
                           {"id":5,"title":"Fork","source":{"branch":{"name":"main"},"commit":{"hash":"bbbbbb123456"},"repository":{"full_name":"someone/site"}},"destination":{"repository":{"full_name":"acme/site"}}}]}
                """),
            ("GET", "/2.0/repositories/acme/site/hooks") => GitLabStub.Json(HttpStatusCode.OK, """{"values":[{"uuid":"{11111111-2222-3333-4444-555555555555}","url":"https://hooks.example.com/hooks/bitbucket","active":true,"events":["repo:push"]}]}"""),
            ("POST", "/2.0/repositories/acme/site/hooks") => GitLabStub.Json(HttpStatusCode.Created, """{"uuid":"{99999999-2222-3333-4444-555555555555}"}"""),
            _ => null,
        };
        var check = await _bitbucket.CheckAsync("ops@example.com", "s3cr3t-api-key");
        Assert.Equal((true, "acme-ops"), (check.Valid, check.Login));
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ops@example.com:s3cr3t-api-key")), _host.Requests.Last().Headers.Authorization!.ToString());

        var pulls = await _bitbucket.ListOpenPullsAsync(Site);
        Assert.Equal([(4, "fix", false), (5, "main", true)], pulls.Select(p => (p.Number, p.HeadRef, p.FromFork)));

        var conn = await _bitbucket.ConnectionAsync();
        var hooks = await _bitbucket.ListHooksAsync(conn, Site);
        var number = BitbucketApi.HookNumber("{11111111-2222-3333-4444-555555555555}");
        Assert.Equal(number, hooks.Single().Id);
        Assert.True(number > 0);
        Assert.Equal(number, await _bitbucket.SaveHookAsync(conn, Site, number, "https://hooks.example.com/hooks/bitbucket", "s3cr3t-api-key"));
        Assert.Contains("PUT /2.0/repositories/acme/site/hooks/%7B11111111-2222-3333-4444-555555555555%7D", _host.Calls);
        Assert.Equal(BitbucketApi.HookNumber("{99999999-2222-3333-4444-555555555555}"), await _bitbucket.SaveHookAsync(conn, Site, null, "https://hooks.example.com/hooks/bitbucket", "s3cr3t-api-key"));
        var made = JsonNode.Parse(_host.BodyOf("POST /2.0/repositories/acme/site/hooks"))!;
        Assert.Equal(("s3cr3t-api-key", 5), (made["secret"]!.GetValue<string>(), made["events"]!.AsArray().Count));
    }

    [Fact]
    public async Task A_bitbucket_build_status_is_in_its_words_with_a_key_per_app_and_none_without_a_link()
    {
        await _store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");
        var conn = await _bitbucket.ConnectionAsync();
        await _bitbucket.SetStatusAsync(conn, Site, "abc1234", new CommitStatus("pending", "Building", "Gitberth: site", null), "main");
        Assert.Empty(_host.Calls);
        await _bitbucket.SetStatusAsync(conn, Site, "abc1234", new CommitStatus("failure", "Deploy failed", "Gitberth: site", "http://10.1.1.80:8080/apps/1/deployments/2"), "main");
        var body = JsonNode.Parse(_host.BodyOf("POST /2.0/repositories/acme/site/commit/abc1234/statuses/build"))!;
        Assert.Equal(("FAILED", "Gitberth: site", "main"), (body["state"]!.GetValue<string>(), body["name"]!.GetValue<string>(), body["refname"]!.GetValue<string>()));
        Assert.Equal(BitbucketApi.KeyOf("Gitberth: site"), body["key"]!.GetValue<string>());
        Assert.True(BitbucketApi.KeyOf("Gitberth preview: a-very-long-app-name-indeed").Length <= 40);
        Assert.Equal(("INPROGRESS", "SUCCESSFUL", "STOPPED"), (BitbucketApi.StateOf("pending"), BitbucketApi.StateOf("success"), BitbucketApi.StateOf("error")));
    }
}

/// <summary>
/// /hooks/gitea/&lt;host&gt; and /hooks/bitbucket: the signature first, in fixed time; a delivery about a repo Gitberth
/// deploys pokes the watcher; anything else is said with a status code alone.
/// </summary>
public sealed class GitHostWebhookTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly GitHostStore _store;
    private readonly WatchState _watch = new();
    private readonly GitHostWebhookEndpoint _endpoint;

    public GitHostWebhookTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = _db.CreateDbContext()) context.Database.EnsureCreated();
        _store = new GitHostStore(new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider())));
        _endpoint = new GitHostWebhookEndpoint(_db, _store, _watch, new WebhookThrottle(), NullLogger<GitHostWebhookEndpoint>.Instance);
    }

    public void Dispose() => _connection.Dispose();

    private static string Hex(string secret, byte[] body) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();

    [Fact]
    public async Task A_signed_push_on_a_deployed_repo_pokes_the_watcher_and_a_bad_signature_is_refused()
    {
        var host = await _store.SaveAsync(new GitHostRecord { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com" }, "tok-9f8e7d6c5b4a");
        // Each repo's webhook has a secret of its own, made from the host's root for them.
        var root = await _store.RepoWebhookRootAsync(host.Id);
        var secret = GitHostStore.RepoWebhookSecret(root, "acme/web");
        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "web", Slug = "web", Source = AppSource.Git, Owner = "gitea:https://git.example.com/acme", Repo = "web", Branch = "main" });
            await db.SaveChangesAsync();
        }
        var body = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","repository":{"full_name":"acme/web"}}""");
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", Hex(secret, body), body, "10.1.1.9"));
        Assert.True(_watch.TakeWebhookPoke("gitea:https://git.example.com/acme", "web"));
        // GitHub's header form works too (Forgejo sends both).
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "push", "sha256=" + Hex(secret, body), body, "10.1.1.9"));
        // Another repo, another event: nothing to do.
        var other = Encoding.UTF8.GetBytes("""{"repository":{"full_name":"acme/other"}}""");
        Assert.Equal(204, await _endpoint.HandleAsync(host.Id, "push", Hex(GitHostStore.RepoWebhookSecret(root, "acme/other"), other), other, "10.1.1.9"));
        Assert.Equal(204, await _endpoint.HandleAsync(host.Id, "issues", Hex(secret, body), body, "10.1.1.9"));
        // Wrong, missing, another host's secret, an unknown host: 401, then 429 for that sender past the throttle's limit.
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", Hex("not-the-secret", body), body, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync(host.Id, "push", null, body, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync("nosuchhost", "push", Hex(secret, body), body, "10.1.1.8"));
        Assert.Equal(401, await _endpoint.HandleAsync(null, "repo:push", Hex(secret, body), body, "10.1.1.8"));
        for (var i = 0; i < WebhookThrottle.Limit; i++) await _endpoint.HandleAsync(host.Id, "push", "00", body, "10.1.1.7");
        Assert.Equal(429, await _endpoint.HandleAsync(host.Id, "push", "00", body, "10.1.1.7"));
        // Signed deliveries always get through, from any sender.
        Assert.Equal(202, await _endpoint.HandleAsync(host.Id, "pull_request", Hex(secret, body), body, "10.1.1.7"));
    }

    [Fact]
    public async Task Bitbucket_s_deliveries_are_checked_with_its_own_secret()
    {
        var host = await _store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");
        // No webhook made yet: no delivery is Gitberth's.
        var body = Encoding.UTF8.GetBytes("""{"repository":{"full_name":"acme/site"}}""");
        Assert.Equal(401, await _endpoint.HandleAsync(null, "repo:push", Hex("anything", body), body, "10.1.1.9"));
        var secret = GitHostStore.RepoWebhookSecret(await _store.RepoWebhookRootAsync(host.Id), "acme/site");
        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "site", Slug = "site", Source = AppSource.Git, Owner = "bitbucket:acme", Repo = "site", Branch = "main" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(202, await _endpoint.HandleAsync(null, "repo:push", "sha256=" + Hex(secret, body), body, "10.1.1.9"));
        Assert.Equal(202, await _endpoint.HandleAsync(null, "pullrequest:created", "sha256=" + Hex(secret, body), body, "10.1.1.9"));
        Assert.Equal(204, await _endpoint.HandleAsync(null, "repo:fork", "sha256=" + Hex(secret, body), body, "10.1.1.9"));
        Assert.True(GitHostWebhookEvents.Signed(secret, body, "SHA256=" + Hex(secret, body).ToUpperInvariant()));
        Assert.False(GitHostWebhookEvents.Signed(secret, body, "sha256=zz"));
    }
}

/// <summary>git with each host's credentials: a header for its address only, the SSH key and pinned host keys over ssh.</summary>
public sealed class GitHostGitTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SettingsService _settings;
    private readonly GitHostStore _store;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "gbtest-githosts-" + Guid.NewGuid().ToString("N"));
    private readonly List<(IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env)> _runs = [];

    public GitHostGitTests()
    {
        _connection.Open();
        var db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(db, new SecretProtector(new EphemeralDataProtectionProvider()));
        _store = new GitHostStore(_settings);
    }

    public void Dispose()
    {
        _connection.Dispose();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private GitClient Client(Func<IReadOnlyList<string>, ProcessOptions, ProcessResult>? answer = null) =>
        new(new GitberthOptions { DataDir = _data }, _settings, hosts: _store)
        {
            Runner = (args, options, _) =>
            {
                _runs.Add((args, new Dictionary<string, string>(options.Environment ?? new Dictionary<string, string>())));
                return Task.FromResult(answer?.Invoke(args, options) ?? new ProcessResult(0, "ref: refs/heads/main\tHEAD\nabc1234abc1234abc1234abc1234abc1234abc12\trefs/heads/main\n", ""));
            },
        };

    private static string Basic(string user, string secret) => "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + secret));

    [Fact]
    public async Task Each_host_s_token_goes_to_its_own_address_only()
    {
        await _store.SaveAsync(new GitHostRecord { Id = "abcdef1234", Kind = GitHostKind.Gitea, Address = "https://git.example.com", Login = "e2e-admin" }, "tok-9f8e7d6c5b4a");
        await _store.SaveAsync(new GitHostRecord { Id = "bbbbbb1234", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "ops@example.com" }, "s3cr3t-api-key");
        await _store.SaveAsync(new GitHostRecord { Id = "cccccc1234", Kind = GitHostKind.Plain, Address = "other.example.com", Username = "deploy" }, "s3cr3t-api-key");
        var git = Client();
        var remote = await git.LsRemoteAsync(new GiteaRepoRef("https://git.example.com", "acme", "web"));
        Assert.Equal("main", remote.DefaultBranch);
        Assert.Equal(("http.https://git.example.com/.extraheader", Basic("e2e-admin", "tok-9f8e7d6c5b4a")), (_runs[^1].Env["GIT_CONFIG_KEY_0"], _runs[^1].Env["GIT_CONFIG_VALUE_0"]));
        Assert.Equal("https://git.example.com/acme/web.git", _runs[^1].Args[^1]);

        await git.LsRemoteAsync(new BitbucketRepoRef("acme", "site"));
        // An API token goes with x-bitbucket-api-token-auth for git; an app password with the user name.
        Assert.Equal(("http.https://bitbucket.org/.extraheader", Basic("x-bitbucket-api-token-auth", "s3cr3t-api-key")), (_runs[^1].Env["GIT_CONFIG_KEY_0"], _runs[^1].Env["GIT_CONFIG_VALUE_0"]));
        Assert.Equal("acme", GitClient.BitbucketGitUser("acme"));

        Assert.True(PlainGitRepoRef.TryParse("https://other.example.com:8443/srv/web.git", out var plain, out _));
        await git.LsRemoteAsync(plain!);
        Assert.Equal(("http.https://other.example.com:8443/.extraheader", Basic("deploy", "s3cr3t-api-key")), (_runs[^1].Env["GIT_CONFIG_KEY_0"], _runs[^1].Env["GIT_CONFIG_VALUE_0"]));
        // A server with no sign-in saved: nothing is sent, never another host's token.
        Assert.True(PlainGitRepoRef.TryParse("https://nobody.example.com/web.git", out var bare, out _));
        await git.LsRemoteAsync(bare!);
        Assert.False(_runs[^1].Env.ContainsKey("GIT_CONFIG_KEY_0"));
        Assert.DoesNotContain(_runs, r => r.Args.Any(a => a.Contains("tok-9f8e7d6c5b4a") || a.Contains("s3cr3t-api-key")));
    }

    [Fact]
    public async Task Over_ssh_the_hosts_key_signs_in_and_the_server_s_key_is_pinned_the_first_time()
    {
        var host = await _store.SaveAsync(new GitHostRecord { Id = "cccccc1234", Kind = GitHostKind.Plain, Address = "other.example.com" });
        await _store.MakeSshKeyAsync(host.Id);
        const string pinned = "other.example.com ecdsa-sha2-nistp256 AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBEXAMPLE=";
        string? keyFile = null, knownFile = null;
        var git = Client((args, options) =>
        {
            var command = options.Environment!["GIT_SSH_COMMAND"];
            keyFile = command.Split(" -i '")[1].Split('\'')[0];
            knownFile = command.Split("UserKnownHostsFile='")[1].Split('\'')[0];
            Assert.StartsWith("-----BEGIN EC PRIVATE KEY-----", File.ReadAllText(keyFile));
            // ssh adds the server's key to known_hosts the first time (accept-new).
            File.AppendAllText(knownFile, pinned + "\n");
            return null!;
        });
        Assert.True(PlainGitRepoRef.TryParse("git@other.example.com:team/web.git", out var repo, out _));
        await git.LsRemoteAsync(repo!);
        var command = _runs[^1].Env["GIT_SSH_COMMAND"];
        Assert.Contains("-o StrictHostKeyChecking=accept-new", command);
        Assert.Contains("-o IdentitiesOnly=yes", command);
        Assert.Contains("-F /dev/null", command);
        Assert.Equal([pinned], (await _store.GetAsync(host.Id))!.HostKeys);
        // The key and known_hosts were in a folder of their own, which is gone after the command.
        Assert.False(File.Exists(keyFile));
        Assert.False(File.Exists(knownFile));

        // From then on ssh takes only the pinned key: one of another type is refused too, never pinned as a new one.
        await git.LsRemoteAsync(repo!);
        Assert.Contains("-o StrictHostKeyChecking=yes", _runs[^1].Env["GIT_SSH_COMMAND"]);
        // The same server on another port has nothing pinned yet: its key is taken the first time.
        Assert.True(PlainGitRepoRef.TryParse("ssh://git@other.example.com:2222/srv/web.git", out var onAnotherPort, out _));
        await git.LsRemoteAsync(onAnotherPort!);
        Assert.Contains("-o StrictHostKeyChecking=accept-new", _runs[^1].Env["GIT_SSH_COMMAND"]);
    }

    [Theory]
    [InlineData("git@other.example.com: Permission denied (publickey).", true, "refused Gitberth's SSH key")]
    [InlineData("git@other.example.com: Permission denied (publickey).", false, "needs an SSH key")]
    [InlineData("@@@@@@@@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @@@@@@@@\nHost key verification failed.", true, "isn't the one Gitberth pinned")]
    public void An_ssh_refusal_says_what_to_do(string stderr, bool hasKey, string said)
    {
        Assert.True(PlainGitRepoRef.TryParse("git@other.example.com:team/web.git", out var repo, out _));
        Assert.Contains(said, GitClient.Explain(stderr, repo!, null, hasKey));
    }

    [Fact]
    public void A_refusal_on_another_host_says_where_to_fix_it()
    {
        var gitea = new GiteaRepoRef("https://git.example.com", "acme", "web");
        Assert.Contains("Add Forgejo at git.example.com in Settings › Git hosts",
            GitClient.Explain("fatal: could not read Username for 'https://git.example.com': terminal prompts disabled", gitea, null, hasToken: false));
        Assert.Contains("refused the credentials", GitClient.Explain("fatal: Authentication failed for 'https://bitbucket.org/acme/site.git/'", new BitbucketRepoRef("acme", "site"), null, hasToken: true));
        Assert.Contains("can't find acme/site", GitClient.Explain("remote: Repository not found.", new BitbucketRepoRef("acme", "site"), null, hasToken: false));
        Assert.True(PlainGitRepoRef.TryParse("https://other.example.com/web.git", out var plain, out _));
        Assert.Contains("smart HTTP", GitClient.Explain("fatal: dumb http transport does not support shallow capabilities", plain!, null, false));
    }
}

/// <summary>The webhook's tunnel route takes the new hosts' paths, and an earlier rule is brought up to it where it stands.</summary>
public sealed class GitHostRouteTests
{
    [Fact]
    public void The_route_takes_forgejo_s_gitea_s_and_bitbucket_s_paths_and_nothing_else()
    {
        var rx = new System.Text.RegularExpressions.Regex(TunnelRoutes.WebhookPath);
        Assert.True(rx.IsMatch("/hooks/gitea/abcdef1234"));
        Assert.True(rx.IsMatch("/hooks/bitbucket"));
        Assert.True(rx.IsMatch("/hooks/gitlab"));
        Assert.False(rx.IsMatch("/hooks/gitea/"));
        Assert.False(rx.IsMatch("/hooks/gitea/ABC/../x"));
        Assert.False(rx.IsMatch("/hooks/bitbucket/x"));

        var current = JsonNode.Parse($$"""[{"hostname":"hooks.example.com","path":"{{TunnelRoutes.GitLabWebhookPath.Replace("\\", "\\\\")}}","service":"http://localhost:8080"},{"hostname":"hooks.example.com","service":"http_status:404"},{"service":"http_status:404"}]""")!.AsArray();
        var plan = TunnelRoutes.PlanWebhook(current, "hooks.example.com", "http://localhost:8080", []);
        Assert.True(plan.Changed);
        Assert.Equal(TunnelRoutes.WebhookPath, plan.Ingress[0]!["path"]!.GetValue<string>());
        Assert.Equal(3, plan.Ingress.Count);
        Assert.Contains(plan.Notes, n => n.Text.Contains("/hooks/gitea/…, /hooks/bitbucket and /hooks/git/… go to Gitberth now too", StringComparison.Ordinal));
    }
}
