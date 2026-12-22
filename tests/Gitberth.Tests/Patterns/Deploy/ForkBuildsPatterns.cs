namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Deploy/ForkBuilds.cs: a git repo named the way scp names a file, which a fork's build may not ADD.</summary>
public sealed class ForkBuildsPatterns : IPatternTable
{
    private const string Type = "Gitberth.Deploy.ForkBuilds";

    public static IEnumerable<PatternCase> Cases =>
    [
        // user@host:path, which BuildKit fetches over SSH: any user, any host, the colon right after it.
        PatternCase.For(Type, "ScpStyle", "4e8e9d44")
            .Matches("git@github.com:acme/app.git", ("0", "git@github.com:"))
            .Matches("deploy@git.example.com:acme/secret.git", ("0", "deploy@git.example.com:"))
            .Matches("x@10.1.1.80:repo", ("0", "x@10.1.1.80:"))
            // A path with an @ in it, an address with a scheme (the "://" check has those), a user and host without a path.
            .Rejects("./a@b:c")
            .Rejects("icons/logo@2x.png")
            .Rejects("http://x@example.com:8080/a")
            .Rejects("git@github.com")
            .Rejects("@github.com:acme/app.git")
            .Rejects("git@:acme/app.git"),
    ];
}
