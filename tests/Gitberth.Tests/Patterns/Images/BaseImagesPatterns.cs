namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Images/BaseImages.cs: a build's output naming the base image it used, and a Dockerfile's own syntax.</summary>
public sealed class BaseImagesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Images.BaseImages";
    private static readonly string Hex = new('d', 64);

    public static IEnumerable<PatternCase> Cases =>
    [
        // BuildKit's plain output: a stage's FROM with the digest it resolved (group 1 the tag, group 2 the digest), its
        // resolve line, and an LLB image source's name (Railpack's).
        PatternCase.For(Type, "ResolvedLine", "dc38db7b")
            .Matches($"#7 [deps 1/4] FROM docker.io/library/node:22-alpine@sha256:{Hex}",
                ("1", "docker.io/library/node:22-alpine"), ("2", $"sha256:{Hex}"))
            .Matches($"#5 [1/2] FROM localhost:5064/gbe2e/base64:1@sha256:{Hex}", ("1", "localhost:5064/gbe2e/base64:1"))
            .Matches($"#7 resolve docker.io/library/alpine:3.22@sha256:{Hex} 0.1s done", ("1", "docker.io/library/alpine:3.22"))
            .Matches($"#9 docker-image://ghcr.io/railwayapp/railpack-runtime:latest@sha256:{Hex}", ("1", "ghcr.io/railwayapp/railpack-runtime:latest"))
            .FindsAll($"#7 [base 1/2] FROM docker.io/library/a:1@sha256:{Hex}\n#8 [stage-1 1/2] FROM docker.io/library/b:2@sha256:{Hex}\n",
                $"] FROM docker.io/library/a:1@sha256:{Hex}", $"] FROM docker.io/library/b:2@sha256:{Hex}")
            // Metadata without a digest, a short digest, capitals in it, a FROM that isn't a stage's, a word that only ends in resolve.
            .Rejects("#2 [internal] load metadata for docker.io/library/node:22-alpine")
            .Rejects("#7 [1/2] FROM docker.io/library/node:22@sha256:abc")
            .Rejects($"#7 [1/2] FROM docker.io/library/node:22@sha256:{new string('D', 64)}")
            .Rejects($"FROM docker.io/library/node:22@sha256:{Hex}")
            .Rejects($"#7 unresolve docker.io/library/node:22@sha256:{Hex}")
            .Rejects(""),

        // A parser directive at a Dockerfile's top (group 1 its name, group 2 its value).
        PatternCase.For(Type, "Directive", "b44a9579")
            .Matches("# escape=`", ("1", "escape"), ("2", "`"))
            .Matches("#syntax=docker/dockerfile:1", ("1", "syntax"), ("2", "docker/dockerfile:1"))
            .Matches("#  check = skip=all ", ("1", "check"), ("2", "skip=all"))
            .Rejects("# a comment")
            .Rejects("# escape")
            .Rejects("# escape= two words")
            .Rejects("FROM node # escape=`")
            .Rejects(""),

        // A heredoc's start in an instruction (group 1 its dash, group 2 its end word, quoted or not).
        PatternCase.For(Type, "Heredoc", "5125efea")
            .Matches("RUN <<EOF", ("1", ""), ("2", "EOF"))
            .Matches("RUN <<-'END' bash", ("1", "-"), ("2", "END"))
            .Matches("COPY << \"file_1\" /app/file", ("2", "file_1"))
            .Rejects("RUN echo a < b")
            .Rejects("RUN cat <<1")
            .Rejects("RUN cat <<")
            .Rejects(""),

        // An ARG's name, as a Dockerfile takes one.
        PatternCase.For(Type, "ArgName", "f39d4fec")
            .Matches("NODE_VERSION")
            .Matches("_x1")
            .Matches("a")
            .Rejects("1NODE")
            .Rejects("NODE-VERSION")
            .Rejects("NODE\n")
            .Rejects(""),
    ];
}
