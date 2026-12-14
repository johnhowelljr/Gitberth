using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Deploy;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A move's data as its deploy to the server puts it in (M6e1, <see cref="MoveFill"/>): each volume's files read from the
/// app's stopped container here and written into the held container there, through its agent, then its app let start; a
/// path it has no volume at there is said; its Postgres database dumped here (as this host's server's superuser) straight
/// into pg_restore there (as its own role), each password only in its own command's environment; its Redis's files from its
/// Redis here into its own there. A move from another server (M6e2) puts in what it read there, from the move's own files.
/// </summary>
public sealed class ServerMoveFillTests
{
    private static readonly ServerAppRef App = new(7, "shop", "install");

    private sealed class Here : IMoveHere
    {
        public List<string> Read { get; } = [];
        public List<(IReadOnlyList<string> Command, string? Password)> Ran { get; } = [];
        public byte[] Dump { get; init; } = [];

        public Task<JsonObject?> InspectAsync(string container, CancellationToken ct) => Task.FromResult<JsonObject?>(null);
        public Task<JsonObject?> InspectImageAsync(string image, CancellationToken ct) => Task.FromResult<JsonObject?>(null);
        public Task<bool> RunningAsync(string container, CancellationToken ct) => Task.FromResult(false);
        public Task StopAsync(string container, int seconds, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> StartAsync(string container, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> TagAsync(string image, string name, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> RemoveAsync(string container, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> RemoveVolumeAsync(string volume, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> VolumeExistsAsync(string volume, CancellationToken ct) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> MovedVolumesAsync(string slug, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task FillVolumeAsync(string volume, string slug, string path, Stream tar, int deploymentId, CancellationToken ct) => Task.CompletedTask;
        public Task<ExecResult> LoadAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdin, CancellationToken ct) =>
            Task.FromResult(new ExecResult(0, ""));
        public Task<string?> PullAsync(string image, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> CreateAsync(Gitberth.Apps.NewContainerRequest request, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<Stream> FilesAsync(string container, string path, CancellationToken ct)
        {
            Read.Add($"{container} {path}");
            return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("tar of " + path)));
        }

        public async Task<ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdout, CancellationToken ct)
        {
            Ran.Add((command, env?.GetValueOrDefault("PGPASSWORD")));
            await stdout.WriteAsync(Dump, ct);
            return new ExecResult(0, "");
        }
    }

    // The server as the fill reaches it: its container's volumes, and what its agent is asked.
    private sealed class There(params string[] volumes) : IEngineDeploys
    {
        public List<string> Calls { get; } = [];
        public MemoryStream Loaded { get; } = new();
        public string? LoadPassword { get; private set; }
        public IReadOnlyList<string>? LoadCommand { get; private set; }

        private ServerContainer Made => new(9001, "gb-shop--next", true, "BC:24:11:0A:0B:0C",
            [.. volumes.Select((v, i) => new ServerVolume($"mp{i}", $"local-lvm:vm-9001-disk-{i + 1}", v, false))], new Dictionary<string, string>());

        public string Name => "Rack";
        public string? EnvProblem(string name, string value) => null;
        public Task<string?> WhyNotAppsAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ServerContainer>>([Made]);
        public Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();

        public async Task WriteFilesAsync(ServerAppRef app, int vmid, string path, Stream tar, CancellationToken ct = default)
        {
            using var read = new StreamReader(tar);
            Calls.Add($"write {vmid} {path}: {await read.ReadToEndAsync(ct)}");
        }

        public Task LetStartAsync(ServerAppRef app, int vmid, CancellationToken ct = default)
        {
            Calls.Add($"start {vmid}");
            return Task.CompletedTask;
        }

        public async Task<ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin, Stream? stdout,
            CancellationToken ct = default)
        {
            (LoadCommand, LoadPassword) = (command, env?.GetValueOrDefault("PGPASSWORD"));
            await stdin!.CopyToAsync(Loaded, ct);
            return new ExecResult(0, "");
        }
    }

    [Fact]
    public async Task Each_volumes_files_go_from_the_stopped_container_here_into_the_held_one_there_and_then_its_app_starts()
    {
        var here = new Here();
        var there = new There("/data");
        var fill = new MoveFill(here, "gb-shop", ["/data", "/cache"], null, null);
        Assert.True(fill.Holds(null));
        Assert.False(fill.Holds("redis"));

        var said = await fill.PutBackAsync(null, there, App, new ServerContainer(9001, "gb-shop--next", true, "BC:24:11:0A:0B:0C", [], new Dictionary<string, string>()), CancellationToken.None);

        Assert.Equal(["gb-shop /data"], here.Read);
        Assert.Equal(["write 9001 /: tar of /data", "start 9001"], there.Calls);
        Assert.Equal("/data: its files are in; /cache: it has no volume there, so its files stay here. Its app starts now.", said);
        Assert.StartsWith("Copying its data from this host into its volumes on Rack", ((IServerFill)fill).StepFor(null, "its volumes", "Rack"), StringComparison.Ordinal);
    }

    private static ServerContainer Made(int vmid, string name) => new(vmid, name, true, "BC:24:11:0A:0B:0C", [], new Dictionary<string, string>());

    [Fact]
    public async Task Its_redis_files_go_from_its_stopped_redis_here_into_its_held_redis_there_and_then_it_starts()
    {
        var here = new Here();
        var there = new There("/data");
        var fill = new MoveFill(here, "gb-shop", [], "gb-shop_redis", null);
        Assert.False(fill.Holds(null));
        Assert.True(fill.Holds("redis"));

        var said = await fill.PutBackAsync("redis", there, App with { Member = "redis" }, Made(9003, "gb-shop--redis"), CancellationToken.None);

        // Read from its Redis's container here (stopped by the move), written where a Redis keeps its files there, then let start.
        Assert.Equal(["gb-shop_redis /data"], here.Read);
        Assert.Equal(["write 9003 /: tar of /data", "start 9003"], there.Calls);
        Assert.Equal("Its Redis's files are in /data; it starts now.", said);
        // Without a Redis, nothing of one is held or read.
        Assert.False(new MoveFill(here, "gb-shop", [], null, null).Holds("redis"));
    }

    [Fact]
    public async Task A_move_from_another_server_puts_in_what_it_read_there_from_the_moves_own_files()
    {
        var dir = Directory.CreateTempSubdirectory("gb-move-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "files0.tar"), "tar of /data there");
            File.WriteAllText(Path.Combine(dir, "redis.tar"), "tar of its redis there");
            var dump = new byte[1 << 20];
            Random.Shared.NextBytes(dump);
            File.WriteAllBytes(Path.Combine(dir, "postgres.dump"), dump);
            var staged = new ServerMove.Staged([("/data", Path.Combine(dir, "files0.tar"))], Path.Combine(dir, "redis.tar"), Path.Combine(dir, "postgres.dump"));
            var fill = MoveFill.FromFiles(staged, "Shelf", new ServerCopy.Login("shop", "shop", "role-secret"));
            var there = new There("/data");
            Assert.True(fill.Holds(null));
            Assert.True(fill.Holds("redis"));

            Assert.Equal("/data: its files are in. Its app starts now.", await fill.PutBackAsync(null, there, App, Made(9001, "gb-shop--next"), CancellationToken.None));
            Assert.Equal("Its Redis's files are in /data; it starts now.", await fill.PutBackAsync("redis", there, App with { Member = "redis" }, Made(9003, "gb-shop--redis"), CancellationToken.None));
            Assert.Equal("Its database shop is copied.", await fill.PutBackAsync("postgres", there, App with { Member = "postgres" }, Made(9002, "gb-shop--postgres"), CancellationToken.None));

            Assert.Equal(["write 9001 /: tar of /data there", "start 9001", "write 9003 /: tar of its redis there", "start 9003"], there.Calls);
            Assert.Equal(dump, there.Loaded.ToArray());
            Assert.Equal(["pg_restore", "-U", "shop", "-d", "shop", "--no-owner", "--no-privileges", "--role=shop"], there.LoadCommand);
            Assert.Equal("role-secret", there.LoadPassword);
            Assert.StartsWith("Copying its data from Shelf into its volumes on Rack", ((IServerFill)fill).StepFor(null, "its volumes", "Rack"), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Its_postgres_database_is_dumped_here_straight_into_its_own_there_each_password_in_its_own_command_only()
    {
        var dump = new byte[2 << 20];
        Random.Shared.NextBytes(dump);
        var here = new Here { Dump = dump };
        var there = new There();
        var fill = new MoveFill(here, "gb-shop", [], null,
            new MoveFill.Postgres("postgres", "postgres", "superuser-secret", "shop", new ServerCopy.Login("shop", "shop", "role-secret")));
        Assert.False(fill.Holds(null));

        var said = await fill.PutBackAsync("postgres", there, App with { Member = "postgres" },
            new ServerContainer(9002, "gb-shop--postgres", true, "BC:24:11:0A:0B:0D", [], new Dictionary<string, string>()), CancellationToken.None);

        Assert.Equal("Its database shop is copied.", said);
        Assert.Equal(dump, there.Loaded.ToArray());
        var (command, password) = Assert.Single(here.Ran);
        Assert.Equal(["pg_dump", "-U", "postgres", "-d", "shop", "-Fc", "--no-owner", "--no-privileges"], command);
        Assert.Equal("superuser-secret", password);
        Assert.Equal(["pg_restore", "-U", "shop", "-d", "shop", "--no-owner", "--no-privileges", "--role=shop"], there.LoadCommand);
        Assert.Equal("role-secret", there.LoadPassword);
    }
}
