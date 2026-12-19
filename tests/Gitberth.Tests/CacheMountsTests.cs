using Gitberth.Deploy;

namespace Gitberth.Tests;

/// <summary>
/// A Dockerfile Gitberth writes has cache mounts of the app's own: BuildKit keys a cache mount by its id alone, for every
/// build on the engine, so plain ids would let one repo's build put files in another app's (the security review, 2026-12-17).
/// </summary>
public class CacheMountsTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Each_app_has_a_scope_no_build_can_work_out()
    {
        var scope = CacheMounts.Scope(Key, 12);
        Assert.Matches("^[0-9a-f]{16}$", scope);
        Assert.Equal(scope, CacheMounts.Scope(Key, 12));
        // Another app, or another installation: another scope. It isn't the app's ID, nor anything made from it alone.
        Assert.NotEqual(scope, CacheMounts.Scope(Key, 13));
        Assert.NotEqual(scope, CacheMounts.Scope(Key.Select(b => (byte)(b ^ 0xFF)).ToArray(), 12));
    }

    [Fact]
    public void Every_cache_mount_gets_the_scope_and_nothing_else_changes()
    {
        const string dockerfile = """
            FROM node:24-slim AS build
            RUN --mount=type=secret,id=DATABASE_URL,env=DATABASE_URL --mount=type=cache,id=npm,target=/root/.npm npm ci
            RUN --mount=type=cache,target=/root/.cache/go-build,sharing=locked go build ./...
            RUN --mount=id=gems-3.3-ab12,type=cache,target=/gems bundle install
            RUN --mount=type=bind,from=deps,target=/deps echo --mount=type=cache in words
            RUN echo done
            """;

        Assert.Equal("""
            FROM node:24-slim AS build
            RUN --mount=type=secret,id=DATABASE_URL,env=DATABASE_URL --mount=type=cache,id=0123456789abcdef-npm,target=/root/.npm npm ci
            RUN --mount=type=cache,target=/root/.cache/go-build,sharing=locked,id=0123456789abcdef-/root/.cache/go-build go build ./...
            RUN --mount=id=0123456789abcdef-gems-3.3-ab12,type=cache,target=/gems bundle install
            RUN --mount=type=bind,from=deps,target=/deps echo --mount=type=cache in words
            RUN echo done
            """, CacheMounts.Apply(dockerfile, "0123456789abcdef"));

        // Flags continued on the next lines (Gitberth's Rust template) are the RUN's too; its command's words aren't.
        const string rust = "RUN --mount=type=cache,id=cargo-registry,target=/usr/local/cargo/registry \\\n    --mount=type=cache,id=cargo-target-app,target=/app/target \\\n    cargo build --release --mount=type=cache,id=x\n";
        Assert.Equal("RUN --mount=type=cache,id=s-cargo-registry,target=/usr/local/cargo/registry \\\n    --mount=type=cache,id=s-cargo-target-app,target=/app/target \\\n    cargo build --release --mount=type=cache,id=x\n",
            CacheMounts.Apply(rust, "s"));
    }
}
