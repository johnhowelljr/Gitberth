using System.Text.RegularExpressions;

namespace Gitberth.Git;

/// <summary>
/// Where a Git app's code lives. Gitea covers Forgejo too (their APIs are the same; Settings › Git hosts says which one an
/// instance is); Plain is any other Git server, by its URL alone.
/// </summary>
public enum GitHost { GitHub, GitLab, Gitea, Bitbucket, Plain }

/// <summary>
/// A repository a Git app deploys from, on GitHub (<see cref="GitHubRepoRef"/>), GitLab (<see cref="GitLabRepoRef"/>), a
/// Forgejo or Gitea instance (<see cref="GiteaRepoRef"/>), Bitbucket Cloud (<see cref="BitbucketRepoRef"/>) or any other Git
/// server (<see cref="PlainGitRepoRef"/>). An app keeps it in its Owner and Repo columns: a GitHub repo as owner and name, a
/// GitLab project as "gitlab:" and its namespace (groups and subgroups) and its path, a Forgejo or Gitea repo as "gitea:",
/// its instance's address and its owner, a Bitbucket repo as "bitbucket:" and its workspace, and any other as "git:" and
/// its clone URL. GitHub never allows a ':' in an owner, so no form is ever read as another, and "{Owner}/{Repo}" names one
/// repo on one host wherever Gitberth keys something by it.
/// </summary>
public abstract record RepoRef
{
    /// <summary>What a GitLab project's Owner column starts with.</summary>
    public const string GitLabPrefix = "gitlab:";

    /// <summary>What a Forgejo or Gitea repo's Owner column starts with: then its instance's address, a '/' and its owner.</summary>
    public const string GiteaPrefix = "gitea:";

    /// <summary>What a Bitbucket repo's Owner column starts with: then its workspace.</summary>
    public const string BitbucketPrefix = "bitbucket:";

    /// <summary>What a plain Git repo's Owner column starts with: then its whole clone URL (its Repo column is its name).</summary>
    public const string PlainPrefix = "git:";

    public abstract GitHost Host { get; }

    /// <summary>The app's Owner column for it.</summary>
    public abstract string AppOwner { get; }

    /// <summary>The app's Repo column for it.</summary>
    public abstract string AppRepo { get; }

    /// <summary>owner/repo on GitHub; group/subgroup/project on GitLab.</summary>
    public abstract string FullName { get; }

    /// <summary>The repo's own name (its last part): what a new app is called after.</summary>
    public abstract string Name { get; }

    /// <summary>The branch and folder a pasted link pointed at (/tree/&lt;branch&gt;/&lt;folder&gt;), or null.</summary>
    public abstract string? TreeOf { get; }

    /// <summary>The host's name, as sentences say it (a Forgejo or Gitea instance's as Settings › Git hosts knows it).</summary>
    public string HostName => GitHostWords.Name(Host, this is GiteaRepoRef gitea ? gitea.Instance : null);

    /// <summary>Whether an app's Owner column is a GitLab project's.</summary>
    public static bool IsGitLab(string? owner) => owner?.StartsWith(GitLabPrefix, StringComparison.Ordinal) == true;

    /// <summary>The host of an app's repo, from its Owner column.</summary>
    public static GitHost HostOf(string? owner) =>
        owner is null ? GitHost.GitHub
        : owner.StartsWith(GitLabPrefix, StringComparison.Ordinal) ? GitHost.GitLab
        : owner.StartsWith(GiteaPrefix, StringComparison.Ordinal) ? GitHost.Gitea
        : owner.StartsWith(BitbucketPrefix, StringComparison.Ordinal) ? GitHost.Bitbucket
        : owner.StartsWith(PlainPrefix, StringComparison.Ordinal) ? GitHost.Plain
        : GitHost.GitHub;

    /// <summary>
    /// Whether the repo's host keeps variables with it that its apps get: GitHub's and Forgejo's or Gitea's Actions variables,
    /// GitLab's CI/CD variables, Bitbucket's repository variables. A plain Git server has none.
    /// </summary>
    public static bool HasRepoVariables(string? owner) => HostOf(owner) is not GitHost.Plain;

    /// <summary>The repo an app's Owner and Repo columns name.</summary>
    public static RepoRef Of(string owner, string repo) => HostOf(owner) switch
    {
        GitHost.GitLab => new GitLabRepoRef(owner[GitLabPrefix.Length..], repo),
        GitHost.Gitea => GiteaRepoRef.FromColumns(owner, repo),
        GitHost.Bitbucket => new BitbucketRepoRef(owner[BitbucketPrefix.Length..], repo),
        GitHost.Plain => new PlainGitRepoRef(owner[PlainPrefix.Length..], repo),
        _ => new GitHubRepoRef(owner, repo),
    };

    /// <summary>
    /// owner/repo; group/subgroup/project for a GitLab app; git.example.com/owner/repo for a Forgejo or Gitea one (its
    /// instance named, since there can be several); workspace/repo on Bitbucket; a plain Git repo's URL without its scheme.
    /// As people read it.
    /// </summary>
    public static string FullNameOf(string owner, string repo) => HostOf(owner) switch
    {
        GitHost.GitHub => $"{owner}/{repo}",
        GitHost.GitLab => $"{owner[GitLabPrefix.Length..]}/{repo}",
        _ => Of(owner, repo).FullName,
    };
}

/// <summary>
/// A project on Gitberth's GitLab (gitlab.com, or the self-hosted one in Settings › GitLab), by its namespace (a user or a
/// group, with subgroups: group/subgroup) and its path. The instance isn't part of it: it's Settings', so a project's URLs
/// are made with the instance's address (<see cref="CloneUrl"/>, <see cref="WebUrl"/>).
/// </summary>
public sealed partial record GitLabRepoRef(string Namespace, string Project, string? TreePath = null) : RepoRef
{
    /// <summary>The address Gitberth's GitLab has when none is set: gitlab.com.</summary>
    public const string DefaultInstance = "https://gitlab.com";

    public override GitHost Host => GitHost.GitLab;
    public override string AppOwner => GitLabPrefix + Namespace;
    public override string AppRepo => Project;
    public override string FullName => PathWithNamespace;
    public override string Name => Project;
    public override string? TreeOf => TreePath;

    /// <summary>group/subgroup/project, as GitLab's API names it (path_with_namespace).</summary>
    public string PathWithNamespace => $"{Namespace}/{Project}";

    /// <summary>The project as the API's :id: its path_with_namespace, URL-encoded (group%2Fsub%2Fproject).</summary>
    public string ApiId => Uri.EscapeDataString(PathWithNamespace);

    /// <summary>Where git clones it from on <paramref name="instance"/>.</summary>
    public string CloneUrl(string instance) => $"{instance.TrimEnd('/')}/{PathWithNamespace}.git";

    /// <summary>Its page on <paramref name="instance"/>.</summary>
    public string WebUrl(string instance) => $"{instance.TrimEnd('/')}/{PathWithNamespace}";

    /// <summary>
    /// The instance's address as Gitberth keeps it: scheme, host, port and any path GitLab is served under, without a
    /// trailing slash (https://gitlab.example.com, http://10.1.1.5:8929/gitlab). Null, with why, for anything else.
    /// </summary>
    public static string? NormalizeInstance(string? input, out string? error)
    {
        error = null;
        var s = input?.Trim() ?? "";
        if (s.Length == 0) return DefaultInstance;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            error = "Give GitLab's address, like https://gitlab.com or https://gitlab.example.com.";
            return null;
        }
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "Give GitLab's address alone, without a user, a query or a #.";
            return null;
        }
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.Authority.ToLowerInvariant()}{path}";
    }

    /// <summary>
    /// A GitLab project parsed from what was pasted: https://&lt;instance&gt;/group/sub/project, with .git, with a page of
    /// it after /-/ (/-/tree/&lt;branch&gt;/&lt;folder&gt; keeps the branch and folder), without a scheme, or as
    /// git@host:group/project.git or ssh://git@host[:port]/group/project.git. Only projects on <paramref name="instance"/>
    /// (Settings › GitLab) are taken.
    /// </summary>
    public static bool TryParse(string? input, string instance, out GitLabRepoRef? project, out string? error)
    {
        project = null;
        error = null;
        var s = input?.Trim() ?? "";
        if (s.Length == 0)
        {
            error = "Paste a GitLab project URL.";
            return false;
        }
        if (!Uri.TryCreate(instance, UriKind.Absolute, out var root))
        {
            error = "GitLab's address in Settings › GitLab isn't a URL.";
            return false;
        }
        var prefix = root.AbsolutePath.Trim('/');

        string path;
        var ssh = SshUrl().Match(s);
        if (ssh.Success)
        {
            if (!string.Equals(ssh.Groups["host"].Value, root.Host, StringComparison.OrdinalIgnoreCase))
            {
                error = $"That's on {ssh.Groups["host"].Value}, and Gitberth's GitLab is {root.Host} (Settings › GitLab).";
                return false;
            }
            path = ssh.Groups["path"].Value;
        }
        else
        {
            // Without a scheme (gitlab.example.com/group/project), it's the instance's, port and all.
            var bare = !s.Contains("://", StringComparison.Ordinal);
            if (bare) s = root.Scheme + "://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                error = "That doesn't look like a URL.";
                return false;
            }
            var samePort = uri.Port == root.Port || bare && uri.IsDefaultPort || uri.IsDefaultPort && root.IsDefaultPort;
            if (!string.Equals(uri.Host, root.Host, StringComparison.OrdinalIgnoreCase) || !samePort)
            {
                error = $"That's on {uri.Authority}, and Gitberth's GitLab is {root.Authority} (Settings › GitLab).";
                return false;
            }
            path = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
            if (prefix.Length > 0)
            {
                if (!path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"GitLab is at {instance.TrimEnd('/')}: the project's URL starts with that.";
                    return false;
                }
                path = path[(prefix.Length + 1)..];
            }
        }

        // A page of the project: everything from /-/ on is GitLab's, not the project's path.
        string? tree = null;
        var dash = path.IndexOf("/-/", StringComparison.Ordinal);
        if (dash >= 0)
        {
            var page = path[(dash + 3)..];
            path = path[..dash];
            if (page.StartsWith("tree/", StringComparison.Ordinal) && page.Length > "tree/".Length) tree = page["tree/".Length..].Trim('/');
        }
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            error = "The URL needs a group or user and a project, e.g. https://gitlab.com/you/your-app";
            return false;
        }
        var name = segments[^1];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var ns = segments[..^1];
        if (ns.Length > 20 || ns.Append(name).Any(p => !PathPart().IsMatch(p) || p is "." or ".." || p.EndsWith(".git", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".atom", StringComparison.OrdinalIgnoreCase)))
        {
            error = $"'{string.Join('/', ns.Append(name))}' isn't a valid GitLab project path.";
            return false;
        }
        project = new GitLabRepoRef(string.Join('/', ns), name, string.IsNullOrEmpty(tree) ? null : tree);
        return true;
    }

    [GeneratedRegex(@"^(?:ssh://)?git@(?<host>[^:/\s]+)(?::\d+/|:|/)(?<path>[^\s]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SshUrl();

    // A group's or project's path: letters, digits, '_', '-' and '.', starting with a letter, digit or '_'.
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,254}$")]
    private static partial Regex PathPart();
}

/// <summary>Reads a repository URL as the host's it's on: GitHub, Gitberth's GitLab, an added Git host, or plain Git.</summary>
public static class RepoUrls
{
    /// <summary>What New app asks for when nothing is pasted.</summary>
    public const string Empty = "Paste a repository's URL.";

    /// <summary>The repository a pasted URL names, as <see cref="TryParse(string?, string, IReadOnlyList{GitHostRecord}, out RepoRef?, out string?)"/> reads it without added hosts.</summary>
    public static bool TryParse(string? input, string gitLabInstance, out RepoRef? repo, out string? error) =>
        TryParse(input, gitLabInstance, [], out repo, out error);

    /// <summary>
    /// The repository a pasted URL names: a github.com repository (<see cref="GitHubRepoRef.TryParse"/>); a project on
    /// Gitberth's GitLab at <paramref name="gitLabInstance"/> (<see cref="GitLabRepoRef.TryParse"/>); a repo on a Forgejo or
    /// Gitea instance in <paramref name="hosts"/> (<see cref="GiteaRepoRef.TryParse"/>); a bitbucket.org repository
    /// (<see cref="BitbucketRepoRef.TryParse"/>, added in Settings or not: a public one clones without a sign-in); else any
    /// other Git URL, https or ssh, as plain Git (<see cref="PlainGitRepoRef.TryParse"/>).
    /// </summary>
    public static bool TryParse(string? input, string gitLabInstance, IReadOnlyList<GitHostRecord> hosts, out RepoRef? repo, out string? error)
    {
        repo = null;
        var s = input?.Trim() ?? "";
        if (s.Length == 0)
        {
            error = Empty;
            return false;
        }
        if (IsOn(s, "github.com", "www.github.com"))
        {
            var ok = GitHubRepoRef.TryParse(s, out var github, out error);
            repo = github;
            return ok;
        }
        if (GitLabRepoRef.TryParse(s, gitLabInstance, out var gitlab, out var gitLabError))
        {
            (repo, error) = (gitlab, null);
            return true;
        }
        // On Gitberth's GitLab, but not a project path GitLab takes: GitLab's own words.
        if (gitLabError is not null && !gitLabError.StartsWith("That's on", StringComparison.Ordinal) && !gitLabError.StartsWith("That doesn't", StringComparison.Ordinal)
            && !gitLabError.StartsWith("GitLab's address", StringComparison.Ordinal))
        {
            error = gitLabError;
            return false;
        }
        foreach (var host in hosts.Where(h => h.Kind == GitHostKind.Gitea))
        {
            if (!GiteaRepoRef.IsOn(s, host.Address)) continue;
            var ok = GiteaRepoRef.TryParse(s, host.Address, out var gitea, out error);
            repo = gitea;
            return ok;
        }
        if (IsOn(s, "bitbucket.org", "www.bitbucket.org"))
        {
            var ok = BitbucketRepoRef.TryParse(s, out var bitbucket, out error);
            repo = bitbucket;
            return ok;
        }
        var plain = PlainGitRepoRef.TryParse(s, out var any, out error);
        repo = any;
        return plain;
    }

    /// <summary>The host name a pasted URL is on (git@host:path, ssh://, https://, or none: https), lower case; null when it names none.</summary>
    public static string? HostNameOf(string s)
    {
        var t = s.Trim();
        var scp = PlainGitRepoRef.ScpUrl().Match(t);
        if (scp.Success && !t.Contains("://", StringComparison.Ordinal)) return scp.Groups["host"].Value.ToLowerInvariant();
        var withScheme = t.Contains("://", StringComparison.Ordinal) ? t : "https://" + t;
        return Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host.ToLowerInvariant() : null;
    }

    // On one of these host names, with or without a scheme, over https or ssh.
    private static bool IsOn(string s, params string[] names) => HostNameOf(s) is { } host && names.Contains(host, StringComparer.Ordinal);
}
