using Gitberth.Backup;
using Gitberth.Deploy;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A copy of production's Postgres into a preview's own on a server (M6d2, <see cref="ServerCopy"/>): pg_dump in production's
/// container streams into pg_restore in the preview's, each with only its own password in its environment; a load that ends
/// early never leaves the dump waiting; what pg_restore went past is a warning; a dump that fails is said.
/// </summary>
public sealed class ServerCopyTests
{
    private static readonly ServerAppRef Production = new(7, "shop", "install", "postgres");
    private static readonly ServerAppRef Preview = new(8, "shop-feature", "install", "postgres");
    private static readonly ServerCopy.Login Source = new("shop", "shop", "production-secret");
    private static readonly ServerCopy.Login Target = new("shop_feature", "shop_feature", "preview-secret");

    // Only a command in a container, as the test scripts it: by the container's number.
    private sealed class Execs(Func<int, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, Stream?, Stream?, Task<ExecResult>> run) : IEngineDeploys
    {
        public string Name => "Rack";
        public string? EnvProblem(string name, string value) => null;
        public Task<string?> WhyNotAppsAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin, Stream? stdout,
            CancellationToken ct = default) => run(vmid, command, env, stdin, stdout);
    }

    private static Task<ServerCopy.Result> CopyAsync(Execs deploys) => ServerCopy.CopyAsync(deploys, Production, 9001, Source, Preview, 9002, Target, CancellationToken.None);

    [Fact]
    public async Task The_dump_streams_from_productions_container_into_the_previews_each_with_its_own_password_only()
    {
        // More than the pipe holds at once, so the dump waits for the load as it reads.
        var dump = new byte[3 << 20];
        Random.Shared.NextBytes(dump);
        var loaded = new MemoryStream();
        var commands = new List<(int Vmid, IReadOnlyList<string> Command, string? Password)>();
        var deploys = new Execs(async (vmid, command, env, stdin, stdout) =>
        {
            lock (commands) commands.Add((vmid, command, env?.GetValueOrDefault("PGPASSWORD")));
            if (vmid == 9001)
                for (var at = 0; at < dump.Length; at += 64 << 10)
                    await stdout!.WriteAsync(dump.AsMemory(at, Math.Min(64 << 10, dump.Length - at)));
            else await stdin!.CopyToAsync(loaded);
            return new ExecResult(0, "");
        });

        var result = await CopyAsync(deploys);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(dump, loaded.ToArray());
        var byVmid = commands.ToDictionary(c => c.Vmid);
        Assert.Equal(["pg_dump", "-U", "shop", "-d", "shop", "-Fc", "--no-owner", "--no-privileges"], byVmid[9001].Command);
        Assert.Equal(["pg_restore", "-U", "shop_feature", "-d", "shop_feature", "--no-owner", "--no-privileges", "--role=shop_feature"], byVmid[9002].Command);
        Assert.Equal(("production-secret", "preview-secret"), (byVmid[9001].Password, byVmid[9002].Password));
        Assert.DoesNotContain(commands.SelectMany(c => c.Command), w => w.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_load_that_ends_early_never_leaves_the_dump_waiting_and_says_why()
    {
        var deploys = new Execs(async (vmid, _, _, _, stdout) =>
        {
            if (vmid == 9002) return new ExecResult(1, "pg_restore: error: could not connect to database \"shop_feature\"\n");
            // A dump far bigger than the pipe: it only ends because its writes stop waiting once the load has gone.
            var chunk = new byte[256 << 10];
            for (var i = 0; i < 64; i++) await stdout!.WriteAsync(chunk);
            return new ExecResult(0, "");
        });

        var result = await CopyAsync(deploys).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Ok);
        Assert.Equal("pg_restore: error: could not connect to database \"shop_feature\"", result.Error);
    }

    [Fact]
    public async Task What_pg_restore_went_past_is_a_warning_and_a_dump_that_fails_is_said()
    {
        var past = new Execs(async (vmid, _, _, stdin, stdout) =>
        {
            if (vmid == 9001)
            {
                await stdout!.WriteAsync("PGDMP"u8.ToArray());
                return new ExecResult(0, "");
            }
            await stdin!.CopyToAsync(Stream.Null);
            return new ExecResult(1, "pg_restore: error: could not execute query: ERROR:  extension \"postgis\" is not available\npg_restore: warning: errors ignored on restore: 1\n");
        });
        var went = await CopyAsync(past);
        Assert.True(went.Ok);
        Assert.Equal(2, went.Warnings.Count);

        var broken = new Execs(async (vmid, _, _, stdin, _) =>
        {
            if (vmid == 9001) return new ExecResult(1, "pg_dump: error: connection to server on socket failed\n");
            await stdin!.CopyToAsync(Stream.Null);
            return new ExecResult(1, "pg_restore: error: input file is too short (read 0, expected 5)\n");
        });
        var failed = await CopyAsync(broken);
        Assert.False(failed.Ok);
        Assert.Equal("pg_dump in production's container failed: pg_dump: error: connection to server on socket failed", failed.Error);
    }
}
