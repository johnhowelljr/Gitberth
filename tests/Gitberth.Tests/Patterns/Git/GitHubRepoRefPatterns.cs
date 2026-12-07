namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Git/GitHubRepoRef.cs: a GitHub repository's address as people paste it, and GitHub's naming rules.</summary>
public sealed class GitHubRepoRefPatterns : IPatternTable
{
    private const string Type = "Gitberth.Git.GitHubRepoRef";

    public static IEnumerable<PatternCase> Cases =>
    [
        // The SSH forms: git@github.com:owner/repo(.git) and ssh://git@github.com/owner/repo(.git). The https forms go to Uri.
        PatternCase.For(Type, "SshUrl", "7fcf47d1")
            .Matches("git@github.com:octo/hello", ("owner", "octo"), ("repo", "hello"))
            .Matches("git@github.com:octo/hello.git", ("owner", "octo"), ("repo", "hello.git"))
            .Matches("ssh://git@github.com/octo/hello.git", ("owner", "octo"), ("repo", "hello.git"))
            .Matches("git@github.com:octo/hello/", ("owner", "octo"), ("repo", "hello"))
            .Matches("ssh://git@github.com:octo/hello", ("owner", "octo"), ("repo", "hello"))
            .Matches("GIT@GitHub.COM:Octo/Hello", ("owner", "Octo"), ("repo", "Hello"))
            .Rejects("https://github.com/octo/hello")
            .Rejects("github.com/octo/hello")
            .Rejects("git@gitlab.com:octo/hello")
            .Rejects("git@github.company.com:octo/hello")
            .Rejects("git@githubXcom:octo/hello")
            .Rejects("git@github.com:octo")
            .Rejects("git@github.com:octo/")
            .Rejects("git@github.com:octo/hello/tree/main")
            .Rejects("git@github.com:octo/hello//")
            .Rejects("git@github.com:oc to/hello")
            .Rejects("git@github.com:octo/hello world")
            .Rejects("xgit@github.com:octo/hello")
            .Rejects("sftp://git@github.com/octo/hello"),

        // GitHub's rule for a user or organization name: letters, digits and dashes, not starting with a dash, 39 at most.
        PatternCase.For(Type, "OwnerName", "6c6c64df")
            .Matches("o")
            .Matches("octo-cat")
            .Matches("Octo9")
            .Matches("9octo")
            .Matches("o" + new string('a', 38))
            .Rejects("")
            .Rejects("-octo")
            .Rejects("octo_cat")
            .Rejects("octo.cat")
            .Rejects("octo cat")
            .Rejects("o" + new string('a', 39))
            .Rejects("octo\n"),

        // A repository's name: letters, digits, dot, underscore and dash, 1 to 100 of them.
        PatternCase.For(Type, "RepoName", "889ce936")
            .Matches("hello")
            .Matches("hello.world_2-x")
            .Matches(".github")
            .Matches(new string('r', 100))
            .Rejects("")
            .Rejects(new string('r', 101))
            .Rejects("hello world")
            .Rejects("hello/world")
            .Rejects("héllo")
            .Rejects("hello\n"),
    ];
}
