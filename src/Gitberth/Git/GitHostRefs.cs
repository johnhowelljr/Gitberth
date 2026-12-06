using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Gitberth.Git;

/// <summary>
/// A repository on a Forgejo or Gitea instance added in Settings › Git hosts: its instance's address (scheme, host, port and
/// any path it's served under, without a trailing slash), its owner (a user or an organization) and its name. Kept in an
/// app's Owner column as "gitea:" + instance + "/" + owner, so a repo always says which instance it's on, and any Gitberth
/// can clone a public one from it.
/// </summary>
public sealed partial record GiteaRepoRef(string Instance, string Owner, string Repo, string? TreePath = null) : RepoRef
{
    public override GitHost Host => GitHost.Gitea;
    public override string AppOwner => GiteaPrefix + Instance + "/" + Owner;
    public override string AppRepo => Repo;
    public override string FullName => $"{Authority}/{Owner}/{Repo}";
    public override string Name => Repo;
    public override string? TreeOf => TreePath;

    /// <summary>git.example.com or git.example.com:3000/gitea: the instance as sentences name it.</summary>
    public string Authority => GitHostRecord.AuthorityOf(Instance);

    /// <summary>Where git clones it from.</summary>
    public string CloneUrl => $"{Instance}/{Owner}/{Repo}.git";

    /// <summary>Its page on the instance.</summary>
    public string WebUrl => $"{Instance}/{Owner}/{Repo}";

    /// <summary>owner/repo, as the instance's API names it.</summary>
    public string Path => $"{Owner}/{Repo}";

    /// <summary>The repo an app's columns name ("gitea:https://git.example.com/acme", "web").</summary>
    public static GiteaRepoRef FromColumns(string owner, string repo)
    {
        var rest = owner[GiteaPrefix.Length..];
        var cut = rest.LastIndexOf('/');
        return cut <= 0 ? new GiteaRepoRef(rest, "", repo) : new GiteaRepoRef(rest[..cut], rest[(cut + 1)..], repo);
    }

    /// <summary>Whether a pasted URL is on the instance at <paramref name="instance"/>: its host (and, over https, its port and path).</summary>
    public static bool IsOn(string input, string instance)
    {
        if (!Uri.TryCreate(instance, UriKind.Absolute, out var root)) return false;
        var s = input.Trim();
        var ssh = SshUrl().Match(s);
        if (ssh.Success) return string.Equals(ssh.Groups["host"].Value, root.Host, StringComparison.OrdinalIgnoreCase);
        if (!s.Contains("://", StringComparison.Ordinal)) s = root.Scheme + "://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        if (!string.Equals(uri.Host, root.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != root.Port) return false;
        var prefix = root.AbsolutePath.Trim('/');
        return prefix.Length == 0 || uri.AbsolutePath.Trim('/').StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A repo parsed from what was pasted: https://&lt;instance&gt;/owner/repo, with .git, with a page of it
    /// (/src/branch/&lt;branch&gt;/&lt;folder&gt; keeps the branch and folder), without a scheme, or as git@host:owner/repo.git or
    /// ssh://git@host[:port]/owner/repo.git. Only repos on <paramref name="instance"/> are taken.
    /// </summary>
    public static bool TryParse(string? input, string instance, out GiteaRepoRef? repo, out string? error)
    {
        repo = null;
        error = null;
        var s = input?.Trim() ?? "";
        if (!Uri.TryCreate(instance, UriKind.Absolute, out var root))
        {
            error = "That Git host's address in Settings › Git hosts isn't a URL.";
            return false;
        }
        string path;
        var ssh = SshUrl().Match(s);
        if (ssh.Success)
        {
            path = ssh.Groups["path"].Value;
        }
        else
        {
            if (!s.Contains("://", StringComparison.Ordinal)) s = root.Scheme + "://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            {
                error = "That doesn't look like a URL.";
                return false;
            }
            path = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
            var prefix = root.AbsolutePath.Trim('/');
            if (prefix.Length > 0) path = path.Length > prefix.Length ? path[(prefix.Length + 1)..] : "";
        }
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            error = $"The URL needs an owner and a repository, e.g. {instance}/you/your-app";
            return false;
        }
        var name = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];
        // A page of the repo: /src/branch/<branch>/<folder> (or /src/commit/… and /src/tag/…, which name no branch).
        string? tree = segments.Length > 4 && segments[2] == "src" && segments[3] == "branch" ? string.Join('/', segments.Skip(4)) : null;
        if (!NamePart().IsMatch(segments[0]) || !NamePart().IsMatch(name) || name is "." or "..")
        {
            error = $"'{segments[0]}/{name}' isn't a valid repository name.";
            return false;
        }
        repo = new GiteaRepoRef(GitHostRecord.NormalizeAddress(instance, out _) ?? instance.TrimEnd('/'), segments[0], name, tree);
        return true;
    }

    [GeneratedRegex(@"^(?:ssh://)?[A-Za-z0-9._-]+@(?<host>[^:/\s]+)(?::\d+/|:|/)(?<path>[^\s]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SshUrl();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex NamePart();
}

/// <summary>
/// A repository on Bitbucket Cloud (bitbucket.org): its workspace and its slug. Kept in an app's Owner column as
/// "bitbucket:" + workspace.
/// </summary>
public sealed partial record BitbucketRepoRef(string Workspace, string Slug, string? TreePath = null) : RepoRef
{
    /// <summary>Where Bitbucket Cloud is.</summary>
    public const string WebRoot = "https://bitbucket.org";

    public override GitHost Host => GitHost.Bitbucket;
    public override string AppOwner => BitbucketPrefix + Workspace;
    public override string AppRepo => Slug;
    public override string FullName => $"{Workspace}/{Slug}";
    public override string Name => Slug;
    public override string? TreeOf => TreePath;

    public string CloneUrl => $"{WebRoot}/{Workspace}/{Slug}.git";
    public string WebUrl => $"{WebRoot}/{Workspace}/{Slug}";

    /// <summary>
    /// https://bitbucket.org/workspace/repo, with .git, with a page of it (/src/&lt;branch&gt;/&lt;folder&gt; keeps the branch and
    /// folder), without a scheme, with a user before the host (as Bitbucket's clone box writes it), or as
    /// git@bitbucket.org:workspace/repo.git.
    /// </summary>
    public static bool TryParse(string? input, out BitbucketRepoRef? repo, out string? error)
    {
        repo = null;
        error = null;
        var s = input?.Trim() ?? "";
        string[] segments;
        var ssh = PlainGitRepoRef.ScpUrl().Match(s);
        if (ssh.Success && !s.Contains("://", StringComparison.Ordinal))
        {
            segments = ssh.Groups["path"].Value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            {
                error = "That doesn't look like a URL.";
                return false;
            }
            segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        }
        if (segments.Length < 2)
        {
            error = "The URL needs a workspace and a repository, e.g. https://bitbucket.org/you/your-app";
            return false;
        }
        var slug = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];
        if (!Part().IsMatch(segments[0]) || !Part().IsMatch(slug))
        {
            error = $"'{segments[0]}/{slug}' isn't a valid Bitbucket repository.";
            return false;
        }
        var tree = segments.Length > 3 && segments[2] == "src" ? string.Join('/', segments.Skip(3)) : null;
        repo = new BitbucketRepoRef(segments[0], slug, string.IsNullOrEmpty(tree) ? null : tree);
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex Part();
}

/// <summary>
/// A repository on any other Git server, by its clone URL alone: https://, http://, ssh:// or git@host:path. Kept in an
/// app's Owner column as "git:" + the URL, its name (the last part, without .git) in its Repo column. A password is never
/// part of it: credentials are the host's, in Settings › Git hosts.
/// </summary>
public sealed partial record PlainGitRepoRef(string Url, string RepoName) : RepoRef
{
    public override GitHost Host => GitHost.Plain;
    public override string AppOwner => PlainPrefix + Url;
    public override string AppRepo => RepoName;
    public override string Name => RepoName;
    public override string? TreeOf => null;

    /// <summary>The URL without its scheme or .git: git.example.com/srv/web, or git.example.com:srv/web for git@host:path.</summary>
    public override string FullName
    {
        get
        {
            var s = Url;
            var scp = ScpUrl().Match(s);
            if (scp.Success && !s.Contains("://", StringComparison.Ordinal)) s = $"{scp.Groups["host"].Value}:{scp.Groups["path"].Value}";
            else if (s.IndexOf("://", StringComparison.Ordinal) is var at and >= 0)
            {
                s = s[(at + 3)..];
                if (s.IndexOf('@') is var user and >= 0 && (s.IndexOf('/') is var slash && (slash < 0 || user < slash))) s = s[(user + 1)..];
            }
            return s.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s.TrimEnd('/');
        }
    }

    /// <summary>Over ssh (ssh:// or git@host:path): Gitberth's key for the host signs in.</summary>
    public bool Ssh => Url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || !Url.Contains("://", StringComparison.Ordinal);

    /// <summary>The host it's on, lower case: what its credentials in Settings › Git hosts are found by.</summary>
    public string Server => RepoUrls.HostNameOf(Url) ?? "";

    /// <summary>The ssh port, when the URL names one (ssh://git@host:2222/…); null for ssh's own 22, or over https.</summary>
    public int? SshPort => Url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Port > 0 && u.Port != 22 ? u.Port : null;

    /// <summary>
    /// Any Git URL: https:// or http:// (without a password: that goes in Settings › Git hosts), ssh://[user@]host[:port]/path,
    /// or user@host:path. The repo's name is its last part.
    /// </summary>
    public static bool TryParse(string? input, out PlainGitRepoRef? repo, out string? error)
    {
        repo = null;
        error = null;
        var s = input?.Trim() ?? "";
        if (s.Any(char.IsWhiteSpace) || s.Any(char.IsControl) || s.StartsWith('-'))
        {
            error = "That doesn't look like a Git URL.";
            return false;
        }
        var scp = ScpUrl().Match(s);
        string path;
        if (scp.Success && !s.Contains("://", StringComparison.Ordinal))
        {
            path = scp.Groups["path"].Value;
        }
        else
        {
            if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
            // A host name never starts with '-' (ssh would read it as an option) and has only a name's characters.
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ssh") || uri.Host.Length == 0
                || !HostPattern().IsMatch(uri.Host.Trim('[', ']')))
            {
                error = "Paste a Git URL: https://, ssh://, or git@host:path.";
                return false;
            }
            if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                error = "Paste the repository's clone URL, without a query or a #.";
                return false;
            }
            if (uri.UserInfo.Contains(':'))
            {
                error = "Leave the password out of the URL: add it for the host in Settings › Git hosts.";
                return false;
            }
            // Over https the host's credentials sign in, never a user written into the URL.
            if (uri.Scheme != "ssh" && uri.UserInfo.Length > 0)
                s = $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
            path = Uri.UnescapeDataString(uri.AbsolutePath);
            // The host in lower case (a Uri's Authority never has the user in it), the path as it was.
            s = s.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(s, UriKind.Absolute, out var clean)
                ? $"{clean.Scheme}://{(clean.UserInfo.Length > 0 ? clean.UserInfo + "@" : "")}{clean.Authority.ToLowerInvariant()}{clean.AbsolutePath.TrimEnd('/')}"
                : s;
        }
        var name = path.TrimEnd('/').Split('/', ':').LastOrDefault(p => p.Length > 0) ?? "";
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0 || !NamePattern().IsMatch(name))
        {
            error = "The URL needs a repository's path, e.g. https://git.example.com/team/web.git";
            return false;
        }
        repo = new PlainGitRepoRef(s, name);
        return true;
    }

    /// <summary>
    /// user@host:path, as scp writes it (and git takes it): never a Windows drive letter, never a URL with a scheme, and
    /// neither the user nor the host starting with '-', which ssh would read as an option.
    /// </summary>
    [GeneratedRegex(@"^(?<user>[A-Za-z0-9_][A-Za-z0-9._-]*)@(?<host>[A-Za-z0-9][A-Za-z0-9.-]*):(?<path>[^\s]+)$")]
    internal static partial Regex ScpUrl();

    // A host name or an IP address: letters, digits, '.', '-' and ':' (IPv6), never starting with '-'.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.:-]*$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex NamePattern();
}

/// <summary>
/// How sentences and the UI name each host: GitHub, GitLab, Forgejo or Gitea (as the instance said when it was added), Bitbucket,
/// or Git. A Forgejo or Gitea instance's flavor is kept here from Settings › Git hosts (<see cref="Remember"/>), so code that
/// has only an app's Owner column says the right one.
/// </summary>
public static class GitHostWords
{
    private static readonly ConcurrentDictionary<string, string> Flavors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The instances' flavors as Settings › Git hosts has them now (instance address → Forgejo or Gitea).</summary>
    public static void Remember(IEnumerable<(string Instance, string? Flavor)> instances)
    {
        foreach (var (instance, flavor) in instances)
            if (!string.IsNullOrEmpty(flavor)) Flavors[instance.TrimEnd('/')] = flavor;
    }

    /// <summary>The host's name: a Forgejo or Gitea instance's flavor ("Forgejo" when it isn't known yet, the commoner of the two).</summary>
    public static string Name(GitHost host, string? instance = null) => host switch
    {
        GitHost.GitLab => "GitLab",
        GitHost.Gitea => instance is not null && Flavors.TryGetValue(instance.TrimEnd('/'), out var flavor) ? flavor : "Forgejo",
        GitHost.Bitbucket => "Bitbucket",
        GitHost.Plain => "Git",
        _ => "GitHub",
    };

    /// <summary>The host's name, from an app's Owner column.</summary>
    public static string NameOf(string? owner) =>
        RepoRef.HostOf(owner) is GitHost.Gitea && owner is not null ? Name(GitHost.Gitea, GiteaRepoRef.FromColumns(owner, "").Instance) : Name(RepoRef.HostOf(owner));

    /// <summary>What the host calls a change asked to be merged: a merge request on GitLab, a pull request everywhere else.</summary>
    public static string PullWord(GitHost host) => host == GitHost.GitLab ? "merge request" : "pull request";

    // Every host but plain Git has pull requests Gitberth can read (and so previews of them): the previews' own checks say
    // so where they're made (PreviewService lists none for a plain Git repo).

    /// <summary>A link to the repo's page, or null for plain Git (its clone URL needn't be a page).</summary>
    public static string? WebUrl(string owner, string repo, string gitLabInstance) => RepoRef.Of(owner, repo) switch
    {
        GitHubRepoRef github => github.WebUrl,
        GitLabRepoRef gitlab => gitlab.WebUrl(gitLabInstance),
        GiteaRepoRef gitea => gitea.WebUrl,
        BitbucketRepoRef bitbucket => bitbucket.WebUrl,
        _ => null,
    };

    /// <summary>A pull request's page (a merge request's on GitLab), or a branch's code; null for plain Git.</summary>
    public static string? PullOrBranchUrl(string owner, string repo, string gitLabInstance, bool pull, int? number, string branch)
    {
        var web = WebUrl(owner, repo, gitLabInstance);
        if (web is null) return null;
        var b = Uri.EscapeDataString(branch).Replace("%2F", "/", StringComparison.Ordinal);
        var n = number?.ToString(CultureInfo.InvariantCulture);
        return RepoRef.HostOf(owner) switch
        {
            GitHost.GitLab => pull ? $"{web}/-/merge_requests/{n}" : $"{web}/-/tree/{b}",
            GitHost.Gitea => pull ? $"{web}/pulls/{n}" : $"{web}/src/branch/{b}",
            GitHost.Bitbucket => pull ? $"{web}/pull-requests/{n}" : $"{web}/src/{b}",
            _ => pull ? $"{web}/pull/{n}" : $"{web}/tree/{b}",
        };
    }
}
