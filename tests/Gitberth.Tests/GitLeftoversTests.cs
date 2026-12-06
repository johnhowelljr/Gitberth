using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;

namespace Gitberth.Tests;

/// <summary>
/// What the Git tests left: an address or host name Settings › Git hosts can't keep, a key line with no key or a broken
/// one, a plain server's kind; Forgejo, Bitbucket, GitHub and GitLab URLs that aren't theirs to take; git's words for a repo
/// GitHub can't find, a GitLab or another host it can't reach, and an error with none; a fetch whose commit or ref is gone
/// or won't check out; a repo of a kind Gitberth can't clone; an ssh server with no key yet; and git that isn't there.
/// </summary>
public sealed class GitLeftoversTests : IDisposable
{
    private readonly ImageKit.Db _db = new();
    private readonly SettingsService _settings;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "gitberth-git-" + Guid.NewGuid().ToString("N")[..8]);

    public GitLeftoversTests() => _settings = new SettingsService(_db, ImageKit.Protector());

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_data, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Addresses_host_names_and_key_lines_git_hosts_cant_keep_are_refused_with_why()
    {
        Assert.Equal("Git", new GitHostRecord { Kind = GitHostKind.Plain, Address = "git.example.com" }.KindName);
        string? Why(string? input)
        {
            Assert.Null(GitHostRecord.NormalizeAddress(input, out var error));
            return error;
        }
        Assert.Equal("Give the instance's address, like https://git.example.com.", Why("  "));
        Assert.Equal("Give the instance's address, like https://git.example.com.", Why("ftp://git.example.com"));
        Assert.Equal("Give the address alone, without a user, a query or a #.", Why("https://me@git.example.com"));
        Assert.Null(GitHostRecord.NormalizeHostName("not a host!", out var hostError));
        Assert.Equal("Give the server's host name, like git.example.com, or a URL on it.", hostError);

        Assert.Null(SshKeys.Fingerprint("ssh-ed25519 AAAA" + new string('!', 40) + " broken"));
        Assert.Null(SshKeys.Fingerprint("git.example.com ssh-ed25519 short"));
    }

    [Fact]
    public void Urls_that_arent_a_hosts_to_take_say_why()
    {
        Assert.False(GiteaRepoRef.TryParse("acme/web", "not a url", out _, out var instance));
        Assert.Equal("That Git host's address in Settings › Git hosts isn't a URL.", instance);
        Assert.False(GiteaRepoRef.TryParse("git.example.com:99999999/acme/web", "https://git.example.com", out _, out var notUrl));
        Assert.Equal("That doesn't look like a URL.", notUrl);
        Assert.False(GiteaRepoRef.TryParse("https://git.example.com/acme/we$b", "https://git.example.com", out _, out var name));
        Assert.Equal("'acme/we$b' isn't a valid repository name.", name);

        Assert.False(BitbucketRepoRef.TryParse("bitbucket.org:99999999/acme/web", out _, out var bitbucketUrl));
        Assert.Equal("That doesn't look like a URL.", bitbucketUrl);
        Assert.False(BitbucketRepoRef.TryParse("https://bitbucket.org/acme/we$b", out _, out var bitbucketName));
        Assert.Equal("'acme/we$b' isn't a valid Bitbucket repository.", bitbucketName);

        Assert.False(GitHubRepoRef.TryParse("https://github.com/-acme-/web", out _, out var github));
        Assert.Equal("'-acme-/web' isn't a valid GitHub repository.", github);
        Assert.False(GitLabRepoRef.TryParse("group/project", "not a url", out _, out var gitlab));
        Assert.Equal("GitLab's address in Settings › GitLab isn't a URL.", gitlab);
        // On Gitberth's GitLab, but no project path: GitLab's own words, not plain Git's.
        Assert.False(RepoUrls.TryParse("https://gitlab.com/just-a-group", GitLabRepoRef.DefaultInstance, out _, out var onGitLab));
        Assert.Equal("The URL needs a group or user and a project, e.g. https://gitlab.com/you/your-app", onGitLab);
    }

    [Fact]
    public void Gits_words_say_where_it_couldnt_reach_and_what_it_couldnt_find()
    {
        var github = new GitHubRepoRef("acme", "web");
        Assert.Equal("GitHub can't find acme/web. If it's private, add a token in Settings.", GitClient.Explain("remote: Repository not found.", github, null, hasToken: false));
        Assert.Equal("Can't reach GitLab at gitlab.example.com: fatal: Failed to connect to gitlab.example.com port 443",
            GitClient.Explain("Cloning into 'x'...\nfatal: Failed to connect to gitlab.example.com port 443", new GitLabRepoRef("acme", "web"), null, true, "https://gitlab.example.com"));
        Assert.True(PlainGitRepoRef.TryParse("git@git.example.com:team/web.git", out var ssh, out _));
        Assert.Equal("Can't reach git.example.com over ssh: ssh: connect to host git.example.com port 22: Connection refused",
            GitClient.ExplainOther("ssh: connect to host git.example.com port 22: Connection refused", ssh!, null, true));
        Assert.Equal("Can't reach Forgejo at git.example.com: fatal: unable to access 'https://git.example.com/acme/web.git/': Could not resolve host: git.example.com",
            GitClient.ExplainOther("fatal: unable to access 'https://git.example.com/acme/web.git/': Could not resolve host: git.example.com",
                new GiteaRepoRef("https://git.example.com", "acme", "web"), null, true));
        Assert.Equal("git failed without saying why.", GitClient.ExplainOther("", new BitbucketRepoRef("acme", "web"), null, false));
    }

    // git as a test answers it: each command in turn, by its first word.
    private GitClient Git(Func<IReadOnlyList<string>, ProcessOptions, ProcessResult> answer, string gitPath = "git") =>
        new(new GitberthOptions { DataDir = _data, GitPath = gitPath }, _settings, hosts: new GitHostStore(_settings))
        {
            Runner = (args, options, _) => Task.FromResult(answer(args, options)),
        };

    private static ProcessResult Ok() => new(0, "", "");
    private static ProcessResult Fail(string error) => new(128, "", error);

    [Fact]
    public async Task A_fetch_whose_commit_or_ref_is_gone_or_wont_check_out_says_which()
    {
        var repo = new GitHubRepoRef("acme", "web");
        var target = Path.Combine(_data, "src");
        const string Sha = "1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b";

        // The commit isn't served by its SHA: the branch's last 50 are fetched, and it isn't among them.
        var asked = new List<string>();
        var gone = await Assert.ThrowsAsync<GitException>(() => Git((a, _) =>
        {
            asked.Add(string.Join(' ', a.Take(3)));
            return a[0] switch { "fetch" when a[2] == "1" => Fail("fatal: remote error: upload-pack: not our ref"), "checkout" => Fail("fatal: reference is not a tree"), _ => Ok() };
        }).FetchAsync(repo, "refs/heads/main", Sha, target, null));
        Assert.Equal("Commit 1a2b3c4 isn't in acme/web any more, so it can't be built.", gone.Message);
        Assert.Contains("fetch --depth 50", asked);

        // The branch is gone; another failure is said in git's words, explained.
        Assert.Equal("refs/heads/old doesn't exist in acme/web any more.", (await Assert.ThrowsAsync<GitException>(() =>
            Git((a, _) => a[0] == "fetch" ? Fail("fatal: couldn't find remote ref refs/heads/old") : Ok()).FetchAsync(repo, "refs/heads/old", null, target, null))).Message);
        Assert.Equal("GitHub can't find acme/web. If it's private, add a token in Settings.", (await Assert.ThrowsAsync<GitException>(() =>
            Git((a, _) => a[0] == "fetch" ? Fail("remote: Repository not found.") : Ok()).FetchAsync(repo, "refs/heads/main", null, target, null))).Message);
        // Fetched, but it won't check out.
        Assert.Equal("Fetched, but couldn't check out the code: error: unable to create file x: No space left on device", (await Assert.ThrowsAsync<GitException>(() =>
            Git((a, _) => a[0] == "checkout" ? Fail("error: unable to create file x: No space left on device") : Ok()).FetchAsync(repo, "refs/heads/main", null, target, null))).Message);
    }

    private sealed record ElsewhereRepo : RepoRef
    {
        public override GitHost Host => GitHost.GitHub;
        public override string AppOwner => "elsewhere";
        public override string AppRepo => "web";
        public override string FullName => "elsewhere/web";
        public override string Name => "web";
        public override string? TreeOf => null;
    }

    [Fact]
    public async Task A_repo_of_a_kind_gitberth_cant_clone_an_ssh_server_with_no_key_yet_and_git_that_isnt_there_say_so()
    {
        Assert.Equal("Gitberth can't clone from elsewhere/web.", (await Assert.ThrowsAsync<GitException>(() => Git((_, _) => Ok()).LsRemoteAsync(new ElsewhereRepo()))).Message);

        // A plain server over ssh with no key made for it yet: ssh signs in with none, not with any key of the machine's.
        string? command = null;
        Assert.True(PlainGitRepoRef.TryParse("git@git.example.com:team/web.git", out var ssh, out _));
        await Git((_, options) =>
        {
            command = options.Environment!["GIT_SSH_COMMAND"];
            return new ProcessResult(0, "ref: refs/heads/main\tHEAD\nabc1234abc1234abc1234abc1234abc1234abc12\trefs/heads/main\n", "");
        }).LsRemoteAsync(ssh!);
        Assert.Contains("-o PubkeyAuthentication=no", command);

        // git isn't installed where Gitberth looks.
        var missing = Path.Combine(_data, "no-such-git");
        var git = new GitClient(new GitberthOptions { DataDir = _data, GitPath = missing }, _settings);
        Assert.Null(await git.VersionAsync());
        Assert.Equal($"git isn't installed or isn't on PATH ('{missing}').", (await Assert.ThrowsAsync<GitException>(() => git.LsRemoteAsync(new GitHubRepoRef("acme", "web")))).Message);
    }
}
