using System.Globalization;
using System.Text;
using Gitberth.Docker;
using Gitberth.Services;

namespace Gitberth.Git;

public sealed class GitException(string message) : Exception(message)
{
    /// <summary>The repo git was reading, when it was one (ls-remote's).</summary>
    public RepoRef? Repo { get; init; }

    /// <summary>How the repo's host said no, when it did: a token (another one, or one at all) could change that.</summary>
    public RepoRefusal? Refusal { get; init; }

    /// <summary>Gitberth signed in to the repo's host for it: with the token saved for it, or one being tried.</summary>
    public bool HadToken { get; init; }
}

/// <summary>How a repo's host said no to Gitberth reading it.</summary>
public enum RepoRefusal
{
    /// <summary>It wants a sign-in, and Gitberth gave none: it has no token for the host.</summary>
    SignInNeeded,
    /// <summary>It turned away the sign-in Gitberth gave: wrong, expired, revoked, or without the scope it needs.</summary>
    SignInRefused,
    /// <summary>It doesn't show the repo: it isn't there, or the sign-in given can't see it.</summary>
    NotFound,
}

public sealed record RemoteBranch(string Name, string Sha);

/// <summary>
/// A pull request's head as the repo advertises it (refs/pull/&lt;n&gt;/head): GitHub keeps it after the pull request closes.
/// A GitLab project advertises a merge request's the same way, as refs/merge-requests/&lt;iid&gt;/head.
/// </summary>
public sealed record RemotePull(int Number, string Sha);

/// <param name="Pulls">The pull requests' (or merge requests') heads, open or not; empty for a repo that has none.</param>
public sealed record RemoteInfo(string? DefaultBranch, IReadOnlyList<RemoteBranch> Branches, IReadOnlyList<RemotePull>? Pulls = null)
{
    public IReadOnlyList<RemotePull> PullHeads => Pulls ?? [];
}

/// <param name="Message">The whole message, subject and body; null when it wasn't read (the subject is all there is).</param>
public sealed record CommitInfo(string Sha, string Author, DateTime Date, string Subject, string? Message = null)
{
    /// <summary>The whole message, or the subject when that's all that was read.</summary>
    public string FullMessage => Message ?? Subject;
}

/// <summary>
/// Plain git (no host's API) for checking access, listing branches and cloning: from github.com, from Gitberth's GitLab (its
/// address and token in Settings › GitLab), and from the hosts in Settings › Git hosts (a Forgejo or Gitea instance's token,
/// Bitbucket's, a plain Git server's user and password for https, or the SSH key pair Gitberth made for it, with the
/// server's host key pinned on first use). A repo on a host that isn't there is cloned without credentials.
/// </summary>
/// <param name="signals">Where a host turning the saved token away is reported, for the token watch; none in tests that don't need it.</param>
/// <param name="hosts">Settings › Git hosts; without it (in older tests) repos on those hosts are cloned without credentials.</param>
public sealed class GitClient(GitberthOptions options, SettingsService settings, Credentials.CredentialSignals? signals = null, GitHostStore? hosts = null)
{
    /// <summary>The most a diff's list of files may take; a longer one counts as unknown, so the commit is built.</summary>
    internal const int DiffLimit = 8 * 1024 * 1024;

    /// <summary>Runs git's commands (without its -c options) in place of the git CLI, in tests.</summary>
    internal Func<IReadOnlyList<string>, ProcessOptions, CancellationToken, Task<ProcessResult>>? Runner { get; init; }

    /// <summary>The repo's branches (and pull requests' heads), read with the sign-in saved for its host.</summary>
    /// <exception cref="GitException">git couldn't read it: why, with how its host said no when it did.</exception>
    public Task<RemoteInfo> LsRemoteAsync(RepoRef repo, CancellationToken ct = default) => ListRemoteAsync(repo, null, ct);

    /// <summary>
    /// <see cref="LsRemoteAsync"/> with <paramref name="token"/> in place of the token saved for GitHub or Gitberth's GitLab:
    /// a token typed is tried this way before it's saved (Move in's review). Nothing is saved, and a refusal isn't the
    /// saved token's, so the token watch hears nothing of it.
    /// </summary>
    /// <exception cref="GitException">git couldn't read it with that token, or the repo isn't on GitHub or GitLab.</exception>
    public Task<RemoteInfo> LsRemoteWithAsync(RepoRef repo, string token, CancellationToken ct = default) =>
        repo.Host is not (GitHost.GitHub or GitHost.GitLab) ? throw new GitException($"Only a GitHub or GitLab token can be tried here, not one for {repo.HostName}.") { Repo = repo }
        : string.IsNullOrWhiteSpace(token) ? throw new ArgumentException("There's no token to try.", nameof(token))
        : ListRemoteAsync(repo, token, ct);

    private async Task<RemoteInfo> ListRemoteAsync(RepoRef repo, string? typed, CancellationToken ct)
    {
        var remote = await RemoteAsync(repo, ct, typed);
        var (result, hasToken) = await RunAsync(["ls-remote", "--symref", remote.Url], null, null, ct, remote: remote);
        if (!result.Ok)
            throw new GitException(Explain(result.ErrorText, repo, null, hasToken, remote.Instance))
            {
                Repo = repo, Refusal = Refusal(result.ErrorText, repo, hasToken), HadToken = hasToken,
            };
        return ParseLsRemote(result.StdOut);
    }

    /// <summary>
    /// What `git ls-remote --symref` lists: the default branch (HEAD's target), every branch, and every pull request's head
    /// (GitHub advertises refs/pull/&lt;n&gt;/head for each, open or closed; GitLab refs/merge-requests/&lt;iid&gt;/head). Tags
    /// and merge refs are left out.
    /// </summary>
    internal static RemoteInfo ParseLsRemote(string output)
    {
        string? defaultBranch = null;
        var branches = new List<RemoteBranch>();
        var pulls = new List<RemotePull>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length != 2) continue;
            if (parts[1] == "HEAD" && parts[0].StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                defaultBranch = parts[0]["ref: refs/heads/".Length..];
            else if (parts[1].StartsWith("refs/heads/", StringComparison.Ordinal))
                branches.Add(new RemoteBranch(parts[1]["refs/heads/".Length..], parts[0]));
            else if (PullNumber(parts[1]) is int number)
                pulls.Add(new RemotePull(number, parts[0]));
        }
        return new RemoteInfo(defaultBranch, branches.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList(), pulls.OrderBy(p => p.Number).ToList());
    }

    /// <summary>A pull request's head ref's number (refs/pull/12/head) or a merge request's (refs/merge-requests/12/head); null for any other ref.</summary>
    internal static int? PullNumber(string gitRef)
    {
        foreach (var prefix in PullPrefixes)
            if (gitRef.StartsWith(prefix, StringComparison.Ordinal) && gitRef.EndsWith("/head", StringComparison.Ordinal) && gitRef.Length > prefix.Length + "/head".Length
                && int.TryParse(gitRef[prefix.Length..^"/head".Length], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return number;
        return null;
    }

    private static readonly string[] PullPrefixes = ["refs/pull/", "refs/merge-requests/"];

    /// <summary>Where git reaches a repo, and the header that carries its host's token (Settings), if one is saved.</summary>
    /// <param name="Instance">Where the repo's host is (Gitberth's GitLab's address, an instance's, Bitbucket's, a plain Git server's host name); null for GitHub.</param>
    /// <param name="Repo">The repo as sentences name it (acme/web), for what a refusal says Gitberth was doing.</param>
    /// <param name="TokenHash">The token's SHA-256, for the token watch; GitHub's is read with each command.</param>
    /// <param name="WatchKey">The token watch's key for the token (gitlab, githost:&lt;id&gt;); null when nothing watches it (a plain Git server's password).</param>
    /// <param name="Host">The host that has the credentials, when it's in Settings › Git hosts.</param>
    /// <param name="SshKey">The private half of Gitberth's SSH key pair for the host, for a repo over ssh.</param>
    /// <param name="KnownHost">Over ssh, the server as known_hosts names it: git.example.com, or [git.example.com]:2222.</param>
    /// <param name="Typed">A token being tried in place of the saved one (GitHub's or GitLab's): never the token watch's business.</param>
    private sealed record Remote(string Url, string? HeaderKey, string? HeaderValue, string? Instance, string Repo = "", string? TokenHash = null,
        string? WatchKey = null, GitHostRecord? Host = null, string? SshKey = null, bool Ssh = false, string? KnownHost = null, string? Typed = null);

    // A GitHub repo: github.com, with the GitHub token. A GitLab project: on Settings' GitLab, with its token, as GitLab
    // takes it over HTTPS (user oauth2, the token as the password). The rest: the host's credentials in Settings › Git hosts.
    // A token typed (GitHub's or GitLab's) goes in place of the saved one.
    private async Task<Remote> RemoteAsync(RepoRef repo, CancellationToken ct, string? typed = null)
    {
        switch (repo)
        {
            case GitHubRepoRef github:
                return new Remote(github.CloneUrl, null, null, null, repo.FullName, Typed: typed);
            case GitLabRepoRef project:
            {
                var instance = GitLabRepoRef.NormalizeInstance(await settings.GetAsync(SettingKeys.GitLabUrl, ct), out _) ?? GitLabRepoRef.DefaultInstance;
                var token = typed ?? await settings.GetSecretAsync(SettingKeys.GitLabToken, ct);
                if (string.IsNullOrEmpty(token)) return new Remote(project.CloneUrl(instance), null, null, instance, repo.FullName);
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("oauth2:" + token));
                return new Remote(project.CloneUrl(instance), $"http.{instance}/.extraheader", "AUTHORIZATION: basic " + basic, instance, repo.FullName,
                    Credentials.CredentialSignals.Hash(token), Credentials.CredentialWatch.GitLabKey, Typed: typed);
            }
            case GiteaRepoRef gitea:
            {
                var host = hosts is null ? null : await hosts.GiteaAsync(gitea.Instance, ct);
                var token = host is { HasSecret: true } ? await hosts!.SecretAsync(host.Id, ct) : null;
                if (string.IsNullOrEmpty(token)) return new Remote(gitea.CloneUrl, null, null, gitea.Instance, repo.FullName, Host: host);
                // Forgejo and Gitea take a token as the password, whoever the user name says.
                return new Remote(gitea.CloneUrl, $"http.{gitea.Instance}/.extraheader", Basic(host!.Login ?? "gitberth", token), gitea.Instance, repo.FullName,
                    Credentials.CredentialSignals.Hash(token), host.WatchKey, host);
            }
            case BitbucketRepoRef bitbucket:
            {
                var host = hosts is null ? null : await hosts.BitbucketAsync(ct);
                var secret = host is { HasSecret: true } ? await hosts!.SecretAsync(host.Id, ct) : null;
                if (string.IsNullOrEmpty(secret)) return new Remote(bitbucket.CloneUrl, null, null, BitbucketRepoRef.WebRoot, repo.FullName, Host: host);
                return new Remote(bitbucket.CloneUrl, $"http.{BitbucketRepoRef.WebRoot}/.extraheader", Basic(BitbucketGitUser(host!.Username), secret),
                    BitbucketRepoRef.WebRoot, repo.FullName, Credentials.CredentialSignals.Hash(secret), host.WatchKey, host);
            }
            case PlainGitRepoRef plain:
            {
                var host = hosts is null ? null : await hosts.PlainAsync(plain.Server, ct);
                if (plain.Ssh)
                    return new Remote(plain.Url, null, null, plain.Server, repo.FullName, Host: host,
                        SshKey: host is null ? null : await hosts!.SshKeyAsync(host.Id, ct), Ssh: true,
                        KnownHost: plain.SshPort is int port ? $"[{plain.Server}]:{port.ToString(CultureInfo.InvariantCulture)}" : plain.Server);
                var secret = host is { HasSecret: true } ? await hosts!.SecretAsync(host.Id, ct) : null;
                if (string.IsNullOrEmpty(secret) || !Uri.TryCreate(plain.Url, UriKind.Absolute, out var url))
                    return new Remote(plain.Url, null, null, plain.Server, repo.FullName, Host: host);
                // Only for that server (its scheme, host and port), never for a redirect elsewhere.
                return new Remote(plain.Url, $"http.{url.Scheme}://{url.Authority}/.extraheader", Basic(host!.Username ?? "git", secret), plain.Server, repo.FullName,
                    Host: host);
            }
            default:
                throw new GitException($"Gitberth can't clone from {repo.FullName}.");
        }
    }

    private static string Basic(string user, string secret) => "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + secret));

    /// <summary>
    /// The user git signs in to Bitbucket as: an Atlassian API token goes with the account's email for the API, and with
    /// x-bitbucket-api-token-auth for git; an app password with the Bitbucket user name for both.
    /// </summary>
    internal static string BitbucketGitUser(string? username) =>
        username is { Length: > 0 } user && !user.Contains('@') ? user : "x-bitbucket-api-token-auth";

    /// <summary>
    /// A shallow copy of one ref of the repo (refs/heads/&lt;branch&gt;, or a pull request's head: refs/pull/&lt;n&gt;/head on
    /// GitHub, refs/merge-requests/&lt;iid&gt;/head on GitLab) in <paramref name="targetDir"/>, checked out at its tip, or at
    /// <paramref name="commit"/> when one is given (a preview promoted to production builds exactly the commit the preview
    /// ran, even after its branch moved on).
    /// </summary>
    public async Task<CommitInfo> FetchAsync(RepoRef repo, string gitRef, string? commit, string targetDir, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsSafeRef(gitRef)) throw new GitException($"'{gitRef}' isn't a branch or pull request Gitberth can fetch.");
        if (commit is not null && !IsSha(commit)) throw new GitException($"'{commit}' isn't a commit.");
        var remote = await RemoteAsync(repo, ct);
        Directory.CreateDirectory(targetDir);
        var (init, _) = await RunAsync(["init", "--quiet", targetDir], null, null, ct, remote: remote);
        if (!init.Ok) throw new GitException("Couldn't prepare the folder for the code: " + init.ErrorText);
        ProcessResult fetched;
        bool hasToken;
        if (commit is not null)
        {
            // GitHub and GitLab serve any commit they have by its SHA; one that isn't on the ref any more is still built.
            (fetched, hasToken) = await RunAsync(["fetch", "--depth", "1", "--no-tags", remote.Url, commit], targetDir, onLine, ct, remote: remote);
            if (!fetched.Ok)
                (fetched, hasToken) = await RunAsync(["fetch", "--depth", "50", "--no-tags", remote.Url, gitRef], targetDir, onLine, ct, remote: remote);
        }
        else
        {
            (fetched, hasToken) = await RunAsync(["fetch", "--depth", "1", "--no-tags", remote.Url, gitRef], targetDir, onLine, ct, remote: remote);
        }
        if (!fetched.Ok)
        {
            var explained = Explain(fetched.ErrorText, repo, null, hasToken, remote.Instance);
            throw new GitException(fetched.ErrorText.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase)
                ? $"{gitRef} doesn't exist in {repo.FullName} any more."
                : explained);
        }
        var (checkout, _) = await RunAsync(["checkout", "--quiet", "--detach", commit ?? "FETCH_HEAD"], targetDir, onLine, ct, remote: remote);
        if (!checkout.Ok)
            throw new GitException(commit is not null
                ? $"Commit {commit[..7]} isn't in {repo.FullName} any more, so it can't be built."
                : "Fetched, but couldn't check out the code: " + checkout.ErrorText);
        return await ReadCommitAsync(targetDir, ct, remote);
    }

    /// <summary>
    /// The whole SHA of <paramref name="commit"/> (whole, or its start) when it's on <paramref name="branch"/>: the branch's tip
    /// or one of its ancestors. Null when it isn't, such as a fork's commit, which GitHub serves by its SHA through the repo
    /// too. Reads the branch's history without any files (a bare, treeless clone in <paramref name="scratchDir"/>), which is
    /// quick even for a large repo, and never fetches a commit that isn't in that history.
    /// </summary>
    /// <exception cref="GitException">The branch couldn't be read.</exception>
    public async Task<string?> CommitOnBranchAsync(RepoRef repo, string branch, string commit, string scratchDir, CancellationToken ct = default)
    {
        if (!IsSha(commit)) throw new GitException($"'{commit}' isn't a commit.");
        var remote = await RemoteAsync(repo, ct);
        // A partial clone fetches what it's missing when it's asked for it: not here, so a commit that isn't in the branch's
        // history is never fetched to be looked at.
        var noLazyFetch = new Dictionary<string, string> { ["GIT_NO_LAZY_FETCH"] = "1" };
        var (clone, hasToken) = await RunAsync(["clone", "--bare", "--quiet", "--filter=tree:0", "--single-branch", "--no-tags", "--branch", branch, remote.Url, scratchDir],
            null, null, ct, extraEnv: noLazyFetch, remote: remote);
        if (!clone.Ok) throw new GitException(Explain(clone.ErrorText, repo, branch, hasToken, remote.Instance));
        var (found, _) = await RunAsync(["rev-parse", "--verify", "--quiet", commit + "^{commit}"], scratchDir, null, ct, extraEnv: noLazyFetch, remote: remote);
        var sha = found.Ok ? found.StdOut.Trim() : "";
        if (!IsSha(sha)) return null;
        var (ancestor, _) = await RunAsync(["merge-base", "--is-ancestor", sha, "HEAD"], scratchDir, null, ct, extraEnv: noLazyFetch, remote: remote);
        return ancestor.ExitCode == 0 ? sha : null;
    }

    // A ref Gitberth builds: a branch or a pull request's (or merge request's) head, never anything that git could read as an option.
    internal static bool IsSafeRef(string gitRef) =>
        (gitRef.StartsWith("refs/heads/", StringComparison.Ordinal) && gitRef.Length > "refs/heads/".Length
            || gitRef.StartsWith("refs/pull/", StringComparison.Ordinal) && gitRef.EndsWith("/head", StringComparison.Ordinal)
            || gitRef.StartsWith("refs/merge-requests/", StringComparison.Ordinal) && gitRef.EndsWith("/head", StringComparison.Ordinal))
        && !gitRef.Contains("..", StringComparison.Ordinal) && !gitRef.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\');

    internal static bool IsSha(string value) => value.Length is >= 7 and <= 64 && value.All(char.IsAsciiHexDigit);

    private async Task<CommitInfo> ReadCommitAsync(string dir, CancellationToken ct, Remote? remote = null)
    {
        // The body too (%B is the whole message), for the markers that ask a commit not to be deployed.
        var (log, _) = await RunAsync(["log", "-1", "--format=%H%x1f%an%x1f%aI%x1f%s%x1f%B"], dir, null, ct, remote: remote);
        if (!log.Ok) throw new GitException("Cloned, but couldn't read the commit: " + log.ErrorText);
        return ParseCommit(log.StdOut);
    }

    /// <summary>`git log -1 --format=%H%x1f%an%x1f%aI%x1f%s%x1f%B`: the commit, with its whole message.</summary>
    internal static CommitInfo ParseCommit(string output)
    {
        var f = output.Trim().Split('\x1f', 5);
        var date = DateTime.TryParse(f.ElementAtOrDefault(2), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? d : DateTime.UtcNow;
        var subject = f.ElementAtOrDefault(3) ?? "";
        return new CommitInfo(f[0], f.ElementAtOrDefault(1) ?? "", date, subject, f.Length > 4 ? f[4].Trim() : null);
    }

    /// <summary>
    /// Fetches one more commit, by its SHA, into a shallow copy <see cref="CloneAsync"/> or <see cref="FetchAsync"/> made:
    /// only that commit, so its files can be compared with the checked-out one's (<see cref="ChangedFilesAsync"/>). With a
    /// <paramref name="depth"/> above 1, that many of its commits: the checked-out one's, for its history (git diff HEAD^ HEAD).
    /// </summary>
    /// <exception cref="GitException">The host doesn't have it (a force-push removed it), or can't be reached.</exception>
    public async Task FetchCommitAsync(RepoRef repo, string sha, string dir, CancellationToken ct = default, int depth = 1)
    {
        if (!IsSha(sha)) throw new GitException($"'{sha}' isn't a commit.");
        var remote = await RemoteAsync(repo, ct);
        var (fetched, hasToken) = await RunAsync(["fetch", "--depth", Math.Max(1, depth).ToString(CultureInfo.InvariantCulture), "--no-tags", remote.Url, sha], dir, null, ct, remote: remote);
        if (!fetched.Ok) throw new GitException(Explain(fetched.ErrorText, repo, null, hasToken, remote.Instance));
    }

    /// <summary>
    /// The files that differ between <paramref name="baseSha"/> (fetched already) and the checked-out commit, as paths from
    /// the repo's root. A rename counts as both its old and its new path.
    /// </summary>
    /// <exception cref="GitException">git couldn't compare them, or the list is too long to read whole.</exception>
    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string dir, string baseSha, CancellationToken ct = default)
    {
        if (!IsSha(baseSha)) throw new GitException($"'{baseSha}' isn't a commit.");
        // -z: every name as it is, never quoted; the -- keeps a file called HEAD from making git ask which is meant.
        var (diff, _) = await RunAsync(["diff", "--name-only", "--no-renames", "-z", baseSha, "HEAD", "--"], dir, null, ct, DiffLimit);
        if (!diff.Ok) throw new GitException("git couldn't compare the commits: " + diff.ErrorText);
        if (diff.StdOut.Length >= DiffLimit) throw new GitException("the commits differ in too many files to list.");
        return ParseNames(diff.StdOut);
    }

    /// <summary>`git diff --name-only -z`'s names (each ends with a NUL; the output is read as lines, so a newline follows).</summary>
    internal static IReadOnlyList<string> ParseNames(string output)
    {
        var text = output.EndsWith('\n') ? output[..^1] : output;
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Shallow clone of the branch tip into <paramref name="targetDir"/>.</summary>
    public async Task<CommitInfo> CloneAsync(RepoRef repo, string branch, string targetDir, Action<string>? onLine, CancellationToken ct = default)
    {
        var remote = await RemoteAsync(repo, ct);
        var (clone, hasToken) = await RunAsync(
            ["clone", "--depth", "1", "--single-branch", "--no-tags", "--branch", branch, remote.Url, targetDir], null, onLine, ct, remote: remote);
        if (!clone.Ok) throw new GitException(Explain(clone.ErrorText, repo, branch, hasToken, remote.Instance));
        return await ReadCommitAsync(targetDir, ct, remote);
    }

    public async Task<string?> VersionAsync(CancellationToken ct = default)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(options.GitPath, ["--version"], null, ct);
            return r.Ok ? r.StdOut.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // A GitHub repo's commands (and any without a remote) carry the GitHub token's header, as they always have; any other
    // host's carry its own token's, for its address only; a repo over ssh signs in with Gitberth's key for its server.
    private async Task<(ProcessResult Result, bool HasToken)> RunAsync(IReadOnlyList<string> args, string? workDir, Action<string>? onLine, CancellationToken ct,
        int maxCapture = 4 * 1024 * 1024, IReadOnlyDictionary<string, string>? extraEnv = null, Remote? remote = null)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never",
        };
        foreach (var (key, value) in extraEnv ?? new Dictionary<string, string>()) env[key] = value;
        bool hasToken;
        var tokenHash = remote?.TokenHash;
        string? sshDir = null;
        if (remote is { Ssh: true })
        {
            hasToken = remote.SshKey is not null;
            sshDir = SshSetup(remote, env);
        }
        else if (remote is { Instance: not null })
        {
            // Passed as env-based git config, like GitHub's below: the token never lands in .git/config, the remote URL, or the
            // process arguments.
            hasToken = remote.HeaderKey is not null;
            if (remote is { HeaderKey: { } key, HeaderValue: { } header })
            {
                env["GIT_CONFIG_COUNT"] = "1";
                env["GIT_CONFIG_KEY_0"] = key;
                env["GIT_CONFIG_VALUE_0"] = header;
            }
        }
        else
        {
            var token = remote?.Typed ?? await settings.GetSecretAsync(SettingKeys.GitHubToken, ct);
            hasToken = !string.IsNullOrEmpty(token);
            if (hasToken)
            {
                // Same header actions/checkout uses. Passed as env-based git config, so the token never
                // lands in .git/config, the remote URL, or the process arguments.
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
                env["GIT_CONFIG_COUNT"] = "1";
                env["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader";
                env["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + basic;
                tokenHash = Credentials.CredentialSignals.Hash(token!);
            }
        }

        ProcessResult result;
        try
        {
            var processOptions = new ProcessOptions { WorkingDirectory = workDir, Environment = env, OnLine = onLine, MaxCapture = maxCapture };
            result = Runner is not null
                ? await Runner(args, processOptions, ct)
                : await ProcessRunner.RunAsync(options.GitPath, ["-c", "credential.helper=", .. args], processOptions, ct);
            if (sshDir is not null && remote?.Host is { } pinned) await KeepHostKeysAsync(pinned, sshDir, ct);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new GitException($"git isn't installed or isn't on PATH ('{options.GitPath}').");
        }
        finally
        {
            if (sshDir is not null) Deploy.DeployPaths.TryDeleteDirectory(sshDir);
        }
        // The host turned the saved token away: the token watch checks it at once, and says so when it's the token itself.
        // A token being tried isn't the saved one: its refusal is only the caller's.
        var watchKey = remote is null or { Typed: not null } ? null : remote.Instance is null ? Credentials.CredentialWatch.GitHubKey : remote.WatchKey;
        if (!result.Ok && hasToken && watchKey is not null && signals is not null && AuthFailed(result.ErrorText, remote!.Instance is not null))
            signals.Report(new Credentials.CredentialAnswer(watchKey, tokenHash, Credentials.CredentialVerdict.Refused, Credentials.CredentialText.GitDoing(args[0], remote.Repo)));
        return (result, hasToken);
    }

    /// <summary>
    /// What ssh needs for a repo over ssh, in a folder of its own (removed after the command): Gitberth's private key for the
    /// server (only the owner can read it), and the server's host keys pinned so far as known_hosts. ssh takes a host's key
    /// the first time (accept-new); once one is pinned for that server and port, it takes only that one (yes), so a key of
    /// another type is refused too, never pinned as a new one. No agent, no other key, no prompt, no config file of the host's.
    /// </summary>
    private string SshSetup(Remote remote, Dictionary<string, string> env)
    {
        var dir = Path.Combine(options.WorkDir, "ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var known = Path.Combine(dir, "known_hosts");
        var keys = remote.Host?.HostKeys ?? [];
        File.WriteAllText(known, string.Join('\n', keys) + "\n");
        var pinned = remote.KnownHost is { } name && keys.Any(k => SshKeys.HostOf(k).Split(',').Contains(name, StringComparer.Ordinal));
        var command = new StringBuilder("ssh -F /dev/null -o BatchMode=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o ConnectTimeout=20")
            .Append(pinned ? " -o StrictHostKeyChecking=yes" : " -o StrictHostKeyChecking=accept-new").Append(" -o HashKnownHosts=no -o UpdateHostKeys=no")
            .Append(" -o UserKnownHostsFile=").Append(ShellQuote(known));
        if (remote.SshKey is { } key)
        {
            var file = Path.Combine(dir, "id");
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(file, fileOptions))
            using (var writer = new StreamWriter(stream))
                writer.Write(key.EndsWith('\n') ? key : key + "\n");
            command.Append(" -i ").Append(ShellQuote(file));
        }
        else
        {
            command.Append(" -o PubkeyAuthentication=no");
        }
        env["GIT_SSH_COMMAND"] = command.ToString();
        env["GIT_SSH_VARIANT"] = "ssh";
        return dir;
    }

    // The host keys ssh pinned during the command (accept-new adds a server's key the first time): kept with the host.
    private async Task KeepHostKeysAsync(GitHostRecord host, string sshDir, CancellationToken ct)
    {
        if (hosts is null) return;
        var file = Path.Combine(sshDir, "known_hosts");
        if (!File.Exists(file)) return;
        var lines = (await File.ReadAllLinesAsync(file, ct)).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        var added = lines.Where(l => !host.HostKeys.Contains(l, StringComparer.Ordinal)).ToList();
        if (added.Count == 0) return;
        await hosts.UpdateAsync(host.Id, h => h with { HostKeys = [.. h.HostKeys, .. added.Where(a => !h.HostKeys.Contains(a, StringComparer.Ordinal))] }, ct);
    }

    // A path as one word for the shell that runs GIT_SSH_COMMAND.
    private static string ShellQuote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Whether git's error says the host turned the credentials away, or wanted some and got none ("Authentication
    /// failed", "could not read Username…"; GitLab's "HTTP Basic: Access denied").
    /// </summary>
    internal static bool AuthFailed(string stderr, bool gitLab)
    {
        bool Has(string text) => stderr.Contains(text, StringComparison.OrdinalIgnoreCase);
        return Has("could not read Username") || Has("terminal prompts disabled") || Has("Authentication failed") || Has("invalid credentials")
            || gitLab && Has("HTTP Basic: Access denied");
    }

    /// <summary>
    /// How git's error says the repo's host said no to reading it, as <see cref="Explain"/> reads the same error: it wants a
    /// sign-in Gitberth gave none for, it turned away the one Gitberth gave (GitLab's 403: a token without the scope), or it
    /// doesn't show the repo (it isn't there, or not to that sign-in). Null for anything else: a host out of reach, its rate
    /// limit, an SSH host key that changed, a branch that isn't there.
    /// </summary>
    internal static RepoRefusal? Refusal(string stderr, RepoRef repo, bool hasToken)
    {
        var s = stderr.Trim();
        bool Has(string text) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        var gitLab = repo.Host == GitHost.GitLab;
        var other = repo.Host is GitHost.Gitea or GitHost.Bitbucket or GitHost.Plain;
        var signIn = hasToken ? RepoRefusal.SignInRefused : RepoRefusal.SignInNeeded;
        if (Has("REMOTE HOST IDENTIFICATION HAS CHANGED") || Has("Host key verification failed")) return null;
        if (AuthFailed(s, gitLab) || repo is PlainGitRepoRef { Ssh: true } && Has("Permission denied")
            || (gitLab || other) && Has("returned error: 403") || other && Has("returned error: 401"))
            return signIn;
        if (Has("Repository not found") || (Has("repository '") && Has("not found")) || (gitLab || other) && Has("returned error: 404")
            || gitLab && Has("The project you were looking for could not be found") || other && Has("does not appear to be a git repository"))
            return RepoRefusal.NotFound;
        return null;
    }

    /// <param name="instance">Gitberth's GitLab's address, for a GitLab project.</param>
    internal static string Explain(string stderr, RepoRef repo, string? branch, bool hasToken, string? instance = null)
    {
        var s = stderr.Trim();
        bool Has(string text) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (repo.Host is GitHost.Gitea or GitHost.Bitbucket or GitHost.Plain) return ExplainOther(s, repo, branch, hasToken);
        var gitLab = repo.Host == GitHost.GitLab;

        if (AuthFailed(s, gitLab))
        {
            return (gitLab, hasToken) switch
            {
                (false, true) => "GitHub rejected the token. Check that it hasn't expired and update it in Settings.",
                (false, false) => $"{repo.FullName} needs a GitHub token. Add one in Settings (Contents: Read-only on this repo).",
                (true, true) => "GitLab rejected the token, or it can't read this project. Check that it hasn't expired, and that it has the read_repository scope, in Settings › GitLab.",
                (true, false) => $"{repo.FullName} needs a GitLab token. Add one in Settings › GitLab (read_api and read_repository scopes).",
            };
        }
        // GitLab's rate limit holds for git too: said, and tried again later, never pushed through.
        if (gitLab && Has("returned error: 429"))
            return "GitLab's rate limit for git is used up for the moment: Gitberth tries again later.";
        // GitLab answers git a 403 for a token without a repository scope.
        if (gitLab && Has("returned error: 403"))
            return $"GitLab refused the token on {repo.FullName}: it needs the read_repository (or api) scope, and its user a role on the project. Check it in Settings › GitLab.";
        if (Has("Repository not found") || (Has("repository '") && Has("not found")) || gitLab && (Has("The project you were looking for could not be found") || Has("returned error: 404")))
        {
            return (gitLab, hasToken) switch
            {
                (false, true) => $"GitHub can't find {repo.FullName}, or your token can't see it. Check the URL, and that the token has Contents: Read-only access to this repo.",
                (false, false) => $"GitHub can't find {repo.FullName}. If it's private, add a token in Settings.",
                (true, true) => $"GitLab can't find {repo.FullName}, or your token can't see it. Check the URL, and that the token's user is a member of the project.",
                (true, false) => $"GitLab can't find {repo.FullName}. If it's private, add a token in Settings › GitLab.",
            };
        }
        if (branch is not null && Has("Remote branch") && Has("not found")) return $"Branch '{branch}' doesn't exist in {repo.FullName}.";
        if (Has("Could not resolve host"))
            return gitLab
                ? $"Can't reach {HostOf(instance)}. Check its address in Settings › GitLab, and the host's network and DNS."
                : "Can't reach github.com. Check the host's internet connection and DNS.";
        if (gitLab && (Has("Failed to connect") || Has("Connection refused") || Has("SSL certificate problem")))
            return $"Can't reach GitLab at {HostOf(instance)}: {s.Split('\n')[^1].Trim()}";
        return s.Length == 0 ? "git failed without saying why." : s;
    }

    private static string HostOf(string? instance) => Uri.TryCreate(instance, UriKind.Absolute, out var uri) ? uri.Authority : instance ?? "GitLab";

    /// <summary>
    /// git's error on a Forgejo or Gitea instance, Bitbucket or a plain Git server, in a sentence that says where to fix it
    /// (Settings › Git hosts): credentials refused or missing, an SSH key or host key refused, a repo or branch that isn't
    /// there, a server out of reach.
    /// </summary>
    internal static string ExplainOther(string s, RepoRef repo, string? branch, bool hasToken)
    {
        bool Has(string text) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        var (where, what) = repo switch
        {
            GiteaRepoRef g => ($"{repo.HostName} at {g.Authority}", "a token"),
            BitbucketRepoRef => ("Bitbucket", "an API token or app password"),
            _ => (((PlainGitRepoRef)repo).Server, ((PlainGitRepoRef)repo).Ssh ? "Gitberth's SSH key" : "a user name and password"),
        };
        var ssh = repo is PlainGitRepoRef { Ssh: true };
        if (ssh && (Has("REMOTE HOST IDENTIFICATION HAS CHANGED") || Has("Host key verification failed")))
            return $"{where}'s SSH host key isn't the one Gitberth pinned the first time, so Gitberth didn't connect. If the server's key changed on purpose, "
                   + "forget the old one in Settings › Git hosts, and the next connection pins the new one.";
        if (ssh && Has("Permission denied"))
            return hasToken
                ? $"{where} refused Gitberth's SSH key for {repo.FullName}. Add the public key Settings › Git hosts shows to the repository as a deploy key (read access is enough)."
                : $"{repo.FullName} needs an SSH key. Add {where} in Settings › Git hosts, make its key pair there, and add the public key to the repository as a deploy key.";
        if (ssh && (Has("Could not resolve hostname") || Has("Connection refused") || Has("Connection timed out") || Has("No route to host")))
            return $"Can't reach {where} over ssh: {s.Split('\n')[^1].Trim()}";
        if (AuthFailed(s, gitLab: false) || Has("returned error: 401") || Has("returned error: 403"))
            return hasToken
                ? $"{where} refused the credentials Gitberth has for it, or they can't read {repo.FullName}. Check them with Test in Settings › Git hosts."
                : $"{repo.FullName} needs a sign-in. Add {where} in Settings › Git hosts, with {what}.";
        if (Has("Repository not found") || (Has("repository '") && Has("not found")) || Has("returned error: 404") || Has("does not appear to be a git repository"))
            return hasToken
                ? $"{where} can't find {repo.FullName}, or the credentials can't see it. Check the URL."
                : $"{where} can't find {repo.FullName}. If it's private, add {where} in Settings › Git hosts.";
        if (branch is not null && Has("Remote branch") && Has("not found")) return $"Branch '{branch}' doesn't exist in {repo.FullName}.";
        if (Has("Could not resolve host") || Has("Failed to connect") || Has("Connection refused") || Has("SSL certificate problem") || Has("timed out"))
            return $"Can't reach {where}: {s.Split('\n')[^1].Trim()}";
        if (Has("dumb http transport does not support shallow"))
            return $"{where} serves git only over the old \"dumb\" HTTP protocol, which can't make the shallow copies Gitberth fetches. Turn on smart HTTP (git http-backend) on the server.";
        return s.Length == 0 ? "git failed without saying why." : s;
    }
}
