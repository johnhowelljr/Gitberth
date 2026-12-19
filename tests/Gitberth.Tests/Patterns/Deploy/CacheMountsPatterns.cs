namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Deploy/CacheMounts.cs: a RUN instruction's flags, and a mount among them.</summary>
public sealed class CacheMountsPatterns : IPatternTable
{
    private const string Type = "Gitberth.Deploy.CacheMounts";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A RUN and its flags (group 1 the RUN with its indent, group 2 every flag after it, each after spaces and maybe a
        // line's continuation), up to its command: what's after a flag that isn't one is the command's own.
        PatternCase.For(Type, "RunFlags", "110bba13")
            .Matches("RUN --mount=type=cache,id=npm,target=/root/.npm npm ci",
                ("1", "RUN"), ("2", " --mount=type=cache,id=npm,target=/root/.npm"))
            .Matches("    run --network=none --mount=type=cache,id=x,target=/x make",
                ("1", "    run"), ("2", " --network=none --mount=type=cache,id=x,target=/x"))
            .Matches("RUN --mount=type=cache,id=a,target=/a \\\n    --mount=type=cache,id=b,target=/b \\\n    cargo build",
                ("1", "RUN"), ("2", " --mount=type=cache,id=a,target=/a \\\n    --mount=type=cache,id=b,target=/b"))
            .Matches("RUN --mount=type=cache,id=a,target=/a \\\r\n  --mount=type=cache,id=b,target=/b go build",
                ("2", " --mount=type=cache,id=a,target=/a \\\r\n  --mount=type=cache,id=b,target=/b"))
            // Each RUN of a Dockerfile, on its own line.
            .FindsAll("FROM node:24\nRUN --mount=type=cache,id=npm,target=/root/.npm npm ci\nCOPY . .\nRUN --mount=type=cache,id=x,target=/x npm run build\n",
                "RUN --mount=type=cache,id=npm,target=/root/.npm", "RUN --mount=type=cache,id=x,target=/x")
            // A RUN without flags, a flag-like word inside its command, another instruction, a RUN not at a line's start.
            .Rejects("RUN npm ci --mount=type=cache,id=x")
            .Rejects("RUN npm ci")
            .Rejects("COPY --from=deps /app /app")
            .Rejects("# RUN --mount=type=cache,id=x,target=/x")
            .Rejects("RUNNER --mount=type=cache,id=x"),

        // A mount flag and its options (group 1), whatever its type: CacheMounts picks the cache ones.
        PatternCase.For(Type, "Mount", "3fae0394")
            .Matches("--mount=type=cache,id=npm,target=/root/.npm", ("1", "type=cache,id=npm,target=/root/.npm"))
            .Matches("--mount=id=gems,type=cache,target=/gems", ("1", "id=gems,type=cache,target=/gems"))
            .FindsAll(" --mount=type=secret,id=A,env=A --mount=type=cache,target=/x", "--mount=type=secret,id=A,env=A", "--mount=type=cache,target=/x")
            .Rejects("--mount= nothing")
            .Rejects("--network=none")
            .Rejects("-mount=type=cache"),
    ];
}
