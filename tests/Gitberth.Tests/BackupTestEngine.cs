using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Gitberth host for save and restore's tests: a data folder with its own database (no apps), its own engine
/// (<see cref="BackupTestEngine"/>) with Gitberth's own container in it, and the services made over them.
/// </summary>
internal sealed class BackupHost : IDisposable
{
    public const string Passphrase = "correct horse battery staple";
    public const string Self = "gitberth";

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    /// <summary>An application lifetime whose stopping a test sets off.</summary>
    public sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationTokenSource Stopping { get; } = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => Stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public int Stops { get; private set; }
        public void StopApplication() => Stops++;
    }

    /// <param name="migrated">Its database made by migrations, as Gitberth makes it (a restore reads a saved one so).</param>
    /// <param name="podman">Its engine Podman: its GET /version says so, and its archive calls are Podman's (<see cref="BackupTestEngine.Podman"/>).</param>
    public BackupHost(bool migrated = false, bool podman = false)
    {
        Engine.Podman = podman;
        _podman = podman;
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-backup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var self = Engine.AddContainer(Self, "gitberth:local", "sha256:own", volumes: ["gitberth_gitberth-data:/data"]);
        Options = new GitberthOptions { DataDir = dir, RunningInContainer = true, OwnContainer = ((string)self["Id"]!)[..12] };
        Db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Options.DbPath}").Options);
        using var db = Db.CreateDbContext();
        if (migrated) db.Database.Migrate();
        else db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        _protector = new Lazy<SecretProtector>(() =>
            new SecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Options.KeysDir), b => b.SetApplicationName("Gitberth"))));
    }

    private readonly Lazy<SecretProtector> _protector;
    private readonly bool _podman;

    /// <summary>This host's engine over its own: Docker, or Podman when it's made so.</summary>
    public Gitberth.Engines.HomeEngine Home() => _podman ? TestEngines.Home(api: TestEngines.PodmanApi(), backup: Engine) : TestEngines.Home(backup: Engine);

    /// <summary>Its secrets' protector: a key ring of its own in its keys folder, as Gitberth's (made when first used).</summary>
    public SecretProtector Protector => _protector.Value;

    public BackupTestEngine Engine { get; } = new();
    public GitberthOptions Options { get; }
    public IDbContextFactory<GitberthDb> Db { get; }
    public RestoreGate Gate { get; } = new();
    public Lifetime App { get; } = new();
    public BackupPaths Paths => new(Options);

    public BackupService Backup() => new(Home(), Db, Options, NullLogger<BackupService>.Instance) { Iterations = 1000, ChunkSize = 4096 };

    /// <param name="values">A copy's database URLs, as Gitberth's databases would give them.</param>
    /// <param name="chooseSlug">New app's naming, as Gitberth's apps would answer.</param>
    public RestoreService Restore(Func<int, CancellationToken, Task<IReadOnlyList<Databases.ProvidedVariable>>>? values = null,
        Func<string, CancellationToken, Task<Services.NetworkName>>? chooseSlug = null) =>
        new(Home(), Db, Options, Gate, NullLogger<RestoreService>.Instance, App, Protector)
        {
            ExitDelay = TimeSpan.Zero, DatabaseReady = TimeSpan.FromSeconds(5), CopyValues = values, ChooseSlug = chooseSlug,
        };

    /// <summary>
    /// Its database closed, as Gitberth's is when it starts: the connections the set-up left open in the pool go now, and the
    /// last one writes the log (where every table is still) into gitberth.db as it closes. Left open, one would do that
    /// whenever the pool is cleared (any test's Dispose clears every pool), over what a test wrote into the file.
    /// </summary>
    public void CloseDatabase() => SqliteConnection.ClearPool(new SqliteConnection($"Data Source={Options.DbPath}"));

    /// <summary>Gitberth's own files, as a running Gitberth has them (its database is the host's own).</summary>
    public void Files(string key)
    {
        Directory.CreateDirectory(Options.KeysDir);
        File.WriteAllText(Path.Combine(Options.KeysDir, "key-1.xml"), $"<key id=\"{key}\"/>");
        Directory.CreateDirectory(Options.LogsDir);
        File.WriteAllText(Path.Combine(Options.LogsDir, "deploy-1.log"), "Building site…\n");
        Directory.CreateDirectory(Path.Combine(Options.DataDir, "compose", "site", "data"));
        File.WriteAllText(Path.Combine(Options.DataDir, "compose", "site", "data", "notes.txt"), "compose data");
        Directory.CreateDirectory(Path.Combine(Options.DataDir, "compose", ".run"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Options.DataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>
/// A Docker engine for save and restore's tests, in memory: containers, volumes (their files as a tar), images and
/// networks, every change written to <see cref="Calls"/> in order. A helper container's archive is its volume's; a
/// pg_dumpall prints a dump, and psql takes one on its standard input.
/// </summary>
internal sealed class BackupTestEngine : IBackupEngine
{
    private readonly object _gate = new();
    private int _ids;

    public Dictionary<string, JsonObject> Containers { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, JsonObject> Images { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, JsonObject> Volumes { get; } = new(StringComparer.Ordinal);

    /// <summary>Each volume's files, as the tar Docker's archive gives (entries v/…).</summary>
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public List<JsonObject> Networks { get; } = [new JsonObject { ["Name"] = "bridge", ["Driver"] = "bridge" }];
    public Dictionary<string, long> Sizes { get; } = new(StringComparer.Ordinal);

    /// <summary>What registries have, by reference: its digest.</summary>
    public Dictionary<string, string> Registry { get; } = new(StringComparer.Ordinal);

    /// <summary>The dump pg_dumpall prints, and every dump psql was given.</summary>
    public string Dump { get; set; } = "CREATE ROLE shop;\nCREATE DATABASE shop OWNER shop;\n\\connect shop\nINSERT INTO orders VALUES (1, 'row-7f3a');\n"
        + string.Concat(Enumerable.Range(2, 300).Select(i => $"INSERT INTO orders VALUES ({i}, 'note {i % 7}');\n"));

    public List<string> Loaded { get; } = [];

    /// <summary>What psql prints for the names query (PostgresSql.Names): "d:shop", "r:shop"…</summary>
    public List<string> PgNames { get; } = ["d:postgres", "r:postgres"];

    /// <summary>Every script of Gitberth's own psql ran (ON_ERROR_STOP=1), as "&lt;container&gt;: &lt;script&gt;".</summary>
    public List<string> Scripts { get; } = [];

    /// <summary>What pg_restore was given, by "&lt;container&gt;/&lt;database&gt;": pg_dump's archive and the role it ran as.</summary>
    public Dictionary<string, string> Restored { get; } = new(StringComparer.Ordinal);

    /// <summary>Every change and stream, in order: "create web", "start web", "pause web", "volume web-data", "put helper v", "exec db pg_dumpall"…</summary>
    public List<string> Calls { get; } = [];

    /// <summary>A call that fails, by its line's start, with Docker's message.</summary>
    public Dictionary<string, string> Failing { get; } = new(StringComparer.Ordinal);

    /// <summary>The HTTP status a <see cref="Failing"/> call fails with, by the same key (500 when it isn't here).</summary>
    public Dictionary<string, int> FailingStatus { get; } = new(StringComparer.Ordinal);

    /// <summary>What GET /info throws instead of answering (Docker away).</summary>
    public Exception? InfoFails { get; set; }

    /// <summary>What an inspect of a container throws instead of answering, by its name or ID; null answers.</summary>
    public Func<string, Exception?>? InspectFails { get; set; }

    public string Architecture { get; set; } = "x86_64";

    /// <summary>Told each call as it's made (a test stops Gitberth in the middle of one).</summary>
    public Action<string>? OnCall { get; set; }

    /// <summary>
    /// Answers an exec itself (a destination's helper, a database that refuses) when it returns a result; null leaves it to
    /// the usual answers. Given the container, the command, its standard input and output.
    /// </summary>
    public Func<string, IReadOnlyList<string>, Stream?, Stream?, Task<ExecResult?>>? Exec { get; set; }

    /// <summary>As <see cref="Exec"/>, with the call's token: a command that runs until it's stopped.</summary>
    public Func<string, IReadOnlyList<string>, Stream?, Stream?, CancellationToken, Task<ExecResult?>>? ExecUntilStopped { get; set; }

    private void Call(string line)
    {
        lock (_gate)
        {
            Calls.Add(line);
            if (Failing.FirstOrDefault(f => line.StartsWith(f.Key, StringComparison.Ordinal)) is { Key: not null } failing)
            {
                Failing.Remove(failing.Key);
                throw new DockerApiException(FailingStatus.Remove(failing.Key, out var status) ? status : 500, failing.Value);
            }
        }
        OnCall?.Invoke(line);
    }

    // ---- making the host ----

    public JsonObject AddImage(string id, string? tag, params string[] digests)
    {
        var image = new JsonObject
        {
            ["Id"] = id,
            ["RepoTags"] = new JsonArray(tag is null ? [] : [(JsonNode)tag]),
            ["RepoDigests"] = new JsonArray([.. digests.Select(d => (JsonNode?)d)]),
            ["Size"] = 1_000_000,
            ["Config"] = new JsonObject { ["Env"] = new JsonArray("PATH=/usr/bin") },
        };
        Images[id] = image;
        if (tag is not null) Images[tag] = image;
        return image;
    }

    /// <summary>A container as an inspect has it, its volumes made, on its networks.</summary>
    /// <param name="folders">Host folders it bind-mounts: "/srv/photos:/photos".</param>
    public JsonObject AddContainer(string name, string image, string imageId, bool running = true, string[]? env = null, string[]? volumes = null,
        IDictionary<string, string>? labels = null, string[]? networks = null, int? hostPort = null, string[]? folders = null)
    {
        // Stable, and never read as a name: Get() falls back to an ID prefix, and "db" starts a random hex ID 1 time in 256.
        var id = ("0" + System.Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))))[..64];
        var mounts = new JsonArray();
        var binds = new JsonArray();
        foreach (var v in volumes ?? [])
        {
            var (volume, target) = (v.Split(':')[0], v.Split(':')[1]);
            mounts.Add(new JsonObject { ["Type"] = "volume", ["Name"] = volume, ["Source"] = "/var/lib/docker/volumes/" + volume, ["Destination"] = target, ["RW"] = true });
            binds.Add(v);
            AddVolume(volume);
        }
        foreach (var f in folders ?? [])
        {
            var (source, target) = (f.Split(':')[0], f.Split(':')[1]);
            mounts.Add(new JsonObject { ["Type"] = "bind", ["Source"] = source, ["Destination"] = target, ["RW"] = true });
            binds.Add(f);
        }
        var endpoints = new JsonObject();
        foreach (var n in networks ?? ["bridge"])
        {
            endpoints[n] = new JsonObject { ["Aliases"] = new JsonArray(name) };
            if (!Networks.Any(x => (string?)x["Name"] == n)) Networks.Add(new JsonObject { ["Name"] = n, ["Driver"] = "bridge", ["Labels"] = new JsonObject { ["made-by"] = "test" } });
        }
        var ports = new JsonObject();
        if (hostPort is { } port) ports["80/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = "", ["HostPort"] = port.ToString() });
        var inspect = new JsonObject
        {
            ["Id"] = id,
            ["Name"] = "/" + name,
            ["Image"] = imageId,
            ["Config"] = new JsonObject
            {
                ["Image"] = image, ["Hostname"] = id[..12],
                ["Env"] = new JsonArray([.. (env ?? []).Select(e => (JsonNode?)e)]),
                ["Labels"] = new JsonObject([.. (labels ?? new Dictionary<string, string>()).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
                ["Cmd"] = new JsonArray("run"),
            },
            ["HostConfig"] = new JsonObject
            {
                ["Binds"] = binds, ["NetworkMode"] = (networks ?? ["bridge"])[0], ["PortBindings"] = ports,
                ["RestartPolicy"] = new JsonObject { ["Name"] = "unless-stopped", ["MaximumRetryCount"] = 0 },
            },
            ["Mounts"] = mounts,
            ["State"] = State(running),
            ["NetworkSettings"] = new JsonObject { ["Networks"] = endpoints },
        };
        lock (_gate) Containers[name] = inspect;
        return inspect;
    }

    public void AddVolume(string name, string? marker = null)
    {
        lock (_gate)
        {
            if (!Volumes.ContainsKey(name)) Volumes[name] = new JsonObject { ["Name"] = name, ["Driver"] = "local", ["Labels"] = new JsonObject { ["kept"] = "yes" } };
            if (marker is not null) Files[name] = Tar(marker);
        }
    }

    /// <summary>A volume's files as Docker's archive of /v gives them: the folder, a marker file, and a sub-folder.</summary>
    public static byte[] Tar(string marker)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "v/") { Uid = 999, Gid = 999 });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "v/marker.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(marker)) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "v/sub/data.bin") { DataStream = new MemoryStream(new byte[50_000]) });
        }
        return tar.ToArray();
    }

    private static JsonObject State(bool running) => new() { ["Running"] = running, ["Paused"] = false, ["Status"] = running ? "running" : "exited" };

    private JsonObject Get(string idOrName) =>
        Containers.TryGetValue(idOrName, out var c) ? c
        : Containers.Values.FirstOrDefault(x => ((string)x["Id"]!).StartsWith(idOrName, StringComparison.Ordinal)) ?? throw new DockerApiException(404, "No such container: " + idOrName);

    private static string NameOf(JsonObject c) => ((string)c["Name"]!).TrimStart('/');

    // ---- IBackupEngine ----

    /// <summary>The Engine API version it answers, and its own version.</summary>
    public Version Api { get; set; } = new(1, 51);

    public string DockerVersion { get; set; } = "29.0.1";

    /// <summary>What asking for the API version throws instead of answering (Docker not up yet); null answers.</summary>
    public Func<Exception?>? ApiFails { get; set; }

    public Task<Version> ApiVersionAsync(CancellationToken ct = default) =>
        ApiFails?.Invoke() is { } fails ? Task.FromException<Version>(fails) : Task.FromResult(Api);

    public Task<string> EngineVersionAsync(CancellationToken ct = default) => Task.FromResult(DockerVersion);

    public Task<JsonObject> InfoAsync(CancellationToken ct = default) =>
        InfoFails is { } fails ? Task.FromException<JsonObject>(fails) : Task.FromResult(new JsonObject { ["Name"] = "homelab", ["Architecture"] = Architecture });

    public Task<List<RunningContainer>> ListAllAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(Containers.Values.Select(c => new RunningContainer((string)c["Id"]!, NameOf(c), (string)c["Config"]!["Image"]!,
                (bool)c["State"]!["Running"]! ? "running" : "exited", "", null,
                (c["Config"]!["Labels"] as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => (string)kv.Value!))).ToList());
    }

    public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct = default)
    {
        if (InspectFails?.Invoke(idOrName) is { } fails) return Task.FromException<JsonObject?>(fails);
        lock (_gate)
        {
            try
            {
                return Task.FromResult<JsonObject?>((JsonObject)Get(idOrName).DeepClone());
            }
            catch (DockerApiException)
            {
                return Task.FromResult<JsonObject?>(null);
            }
        }
    }

    public Task<JsonObject?> InspectImageAsync(string idOrName, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(Images.TryGetValue(idOrName, out var image) ? (JsonObject?)image.DeepClone() : null);
    }

    public Task<JsonArray> ListVolumesAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(new JsonArray([.. Volumes.Values.Select(v => (JsonNode?)v.DeepClone())]));
    }

    public Task<IReadOnlyDictionary<string, long>> VolumeSizesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>(Sizes));

    public Task<JsonArray> ListNetworksJsonAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(new JsonArray([.. Networks.Select(n => (JsonNode?)n.DeepClone())]));
    }

    public Task<string> CreateContainerAsync(string name, JsonObject body, CancellationToken ct = default)
    {
        Call("create " + name);
        lock (_gate)
        {
            if (Containers.ContainsKey(name)) throw new DockerApiException(409, "Conflict: the name is in use.");
            var id = (++_ids).ToString("x8") + new string('a', 56);
            var mounts = new JsonArray();
            foreach (var bind in (body["HostConfig"]?["Binds"] as JsonArray ?? []).Select(b => (string)b!))
            {
                var parts = bind.Split(':');
                // A host folder (a path), mounted as it is: its files are kept by path, like a volume's by name.
                if (parts[0].StartsWith('/'))
                {
                    mounts.Add(new JsonObject { ["Type"] = "bind", ["Source"] = parts[0], ["Destination"] = parts[1], ["RW"] = parts.Length < 3 });
                    continue;
                }
                if (!Volumes.ContainsKey(parts[0])) Volumes[parts[0]] = new JsonObject { ["Name"] = parts[0], ["Driver"] = "local" };
                mounts.Add(new JsonObject { ["Type"] = "volume", ["Name"] = parts[0], ["Destination"] = parts[1], ["RW"] = parts.Length < 3 });
            }
            foreach (var m in (body["HostConfig"]?["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Where(m => (string?)m["Type"] == "volume"))
                mounts.Add(new JsonObject { ["Type"] = "volume", ["Name"] = m["Source"]?.DeepClone(), ["Destination"] = m["Target"]?.DeepClone(), ["RW"] = true });
            var config = (JsonObject)body.DeepClone();
            config.Remove("HostConfig");
            config.Remove("NetworkingConfig");
            var endpoints = new JsonObject();
            foreach (var (n, e) in body["NetworkingConfig"]?["EndpointsConfig"] as JsonObject ?? [])
                endpoints[n] = e?.DeepClone();
            Containers[name] = new JsonObject
            {
                ["Id"] = id, ["Name"] = "/" + name, ["Image"] = (string?)body["Image"] ?? "",
                ["Config"] = config, ["HostConfig"] = body["HostConfig"]?.DeepClone(), ["Mounts"] = mounts, ["State"] = State(false),
                ["NetworkSettings"] = new JsonObject { ["Networks"] = endpoints },
                ["Body"] = body.DeepClone(),
            };
            return Task.FromResult(id);
        }
    }

    public Task StartContainerAsync(string idOrName, CancellationToken ct = default)
    {
        Call("start " + idOrName);
        lock (_gate) Get(idOrName)["State"] = State(true);
        return Task.CompletedTask;
    }

    // Like Docker's, a stop or pause asked for is done even when the call's token is cancelled meanwhile: the call then
    // says it was cancelled, though the container is stopped or frozen.
    public Task StopContainerAsync(string idOrName, int timeoutSeconds, CancellationToken ct = default)
    {
        Call("stop " + idOrName);
        lock (_gate) Get(idOrName)["State"] = State(false);
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task RemoveContainerAsync(string idOrName, bool force, CancellationToken ct = default)
    {
        Call("rm " + idOrName);
        lock (_gate)
        {
            var c = Get(idOrName);
            Containers.Remove(NameOf(c));
        }
        return Task.CompletedTask;
    }

    public Task PauseContainerAsync(string idOrName, CancellationToken ct = default)
    {
        Call("pause " + idOrName);
        lock (_gate) Get(idOrName)["State"]!["Paused"] = true;
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task UnpauseContainerAsync(string idOrName, CancellationToken ct = default)
    {
        Call("unpause " + idOrName);
        lock (_gate) Get(idOrName)["State"]!["Paused"] = false;
        return Task.CompletedTask;
    }

    public Task CreateVolumeAsync(JsonObject body, CancellationToken ct = default)
    {
        Call("volume " + body["Name"]);
        lock (_gate) Volumes[(string)body["Name"]!] = (JsonObject)body.DeepClone();
        return Task.CompletedTask;
    }

    public Task RemoveVolumeAsync(string name, CancellationToken ct = default)
    {
        Call("volume-rm " + name);
        lock (_gate)
        {
            Volumes.Remove(name);
            Files.Remove(name);
        }
        return Task.CompletedTask;
    }

    // A helper that runs to its end (emptying a volume): its volume's files are gone.
    public Task<int> WaitContainerAsync(string idOrName, CancellationToken ct = default)
    {
        Call("wait " + idOrName);
        lock (_gate)
        {
            var c = Get(idOrName);
            if ((c["Config"]?["Entrypoint"] as JsonArray)?.FirstOrDefault()?.GetValue<string>() == "find")
                foreach (var m in (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Where(m => (string?)m["Destination"] == "/v"))
                    Files.Remove((string)m["Name"]!);
            // A host folder's files moved aside (HostFolders.MoveAsideAsync): from the folder at /h to the one at /b.
            var mounts = (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (mounts.FirstOrDefault(m => (string?)m["Destination"] == "/h") is { } from && mounts.FirstOrDefault(m => (string?)m["Destination"] == "/b") is { } to
                && Files.Remove((string)from["Source"]!, out var moved))
                Files[(string)to["Source"]!] = moved;
            c["State"] = State(false);
        }
        return Task.FromResult(0);
    }

    public Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct = default)
    {
        Call("network " + body["Name"]);
        lock (_gate) Networks.Add((JsonObject)body.DeepClone());
        return Task.FromResult("net-" + body["Name"]);
    }

    // A helper's archive of /v is its volume's files; of /h, its host folder's (kept by its path).
    private string VolumeAt(string container, string path)
    {
        lock (_gate)
        {
            var c = Get(container);
            var mount = (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(m => (string?)m["Destination"] == path)
                ?? (path == "/" ? (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(m => (string?)m["Destination"] is "/v" or "/h") : null)
                ?? throw new DockerApiException(404, $"Could not find the file {path} in container {container}");
            return (string?)mount["Name"] ?? (string)mount["Source"]!;
        }
    }

    /// <summary>
    /// Its archive calls as Podman's: a read names a folder's entries from / (/, /marker.txt) and gives every file the
    /// container's own user (root), and a write into a container that isn't running, at anything but a mount's own path,
    /// goes beside the mount: lost with the container. tar run in a running helper reads and writes its mounts, as GNU tar
    /// in Gitberth's own image does.
    /// </summary>
    public bool Podman { get; set; }

    public Task<Stream> GetArchiveAsync(string container, string path, CancellationToken ct = default)
    {
        var volume = VolumeAt(container, path);
        Call($"get {container} {path} ({volume})");
        // A host folder with nothing in it: the folder alone.
        byte[] files;
        lock (_gate) files = Files.GetValueOrDefault(volume) ?? (path == "/h" ? EmptyFolder("h") : Tar(""));
        return Task.FromResult<Stream>(new MemoryStream(Podman ? PodmansNames(files) : files));
    }

    // A folder's tar as Podman's archive gives it: its entries named from / and every one root's.
    private static byte[] PodmansNames(byte[] docker)
    {
        var output = new MemoryStream();
        using (var reader = new TarReader(new MemoryStream(docker)))
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
            while (reader.GetNextEntry(copyData: true) is { } entry)
            {
                var slash = entry.Name.IndexOf('/');
                var copy = new PaxTarEntry(entry.EntryType, slash < 0 ? "/" : "/" + entry.Name[(slash + 1)..]) { Uid = 0, Gid = 0, Mode = entry.Mode };
                if (entry.DataStream is { } data) copy.DataStream = data;
                writer.WriteEntry(copy);
            }
        return output.ToArray();
    }

    /// <summary>An empty folder as Docker's archive of it gives it.</summary>
    public static byte[] EmptyFolder(string name)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name + "/"));
        return tar.ToArray();
    }

    /// <summary>A host folder's files as Docker's archive of /h gives them: the folder and a marker file.</summary>
    public static byte[] FolderTar(string marker)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "h/") { Uid = 1000, Gid = 1000 });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "h/photo.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(marker)) });
        }
        return tar.ToArray();
    }

    public async Task PutArchiveAsync(string container, string path, Stream tar, CancellationToken ct = default)
    {
        var volume = VolumeAt(container, "/");
        var bytes = new MemoryStream();
        await tar.CopyToAsync(bytes, ct);
        bool beside;
        lock (_gate)
        {
            var c = Get(container);
            beside = Podman && c["State"]?["Running"]?.GetValue<bool>() != true
                && !(c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Any(m => (string?)m["Destination"] == path);
        }
        Call($"put {container} {path} ({(beside ? "beside the mount: lost" : volume)})");
        if (!beside) lock (_gate) Files[volume] = bytes.ToArray();
    }

    // tar in a running helper, as Gitberth's VolumeFiles runs it: -cf writes the folder's files (its mount at -C's folder
    // and the name last), -xf takes them into the mount under -C's folder.
    private async Task<ExecResult> TarAsync(string container, IReadOnlyList<string> command, Stream? stdin, Stream? stdout, CancellationToken ct)
    {
        JsonArray mounts;
        lock (_gate)
        {
            var c = Get(container);
            if (c["State"]?["Running"]?.GetValue<bool>() != true) throw new DockerApiException(409, $"Container {container} is not running");
            mounts = (JsonArray)c["Mounts"]!.DeepClone();
        }
        var folder = command[command.ToList().IndexOf("-C") + 1].TrimEnd('/');
        string VolumeOf(JsonObject m) => (string?)m["Name"] ?? (string)m["Source"]!;
        if (command.Contains("-cf"))
        {
            var at = folder + "/" + command[^1];
            var mount = mounts.OfType<JsonObject>().FirstOrDefault(m => (string?)m["Destination"] == at)
                ?? throw new DockerApiException(404, $"No mount at {at} in {container}");
            byte[] files;
            lock (_gate) files = Files.GetValueOrDefault(VolumeOf(mount)) ?? (at == "/h" ? EmptyFolder("h") : Tar(""));
            if (stdout is not null) await stdout.WriteAsync(files, ct);
            return new ExecResult(0, "");
        }
        var under = mounts.OfType<JsonObject>().Single(m => ((string)m["Destination"]!).StartsWith(folder + "/", StringComparison.Ordinal));
        var bytes = new MemoryStream();
        if (stdin is not null) await stdin.CopyToAsync(bytes, ct);
        lock (_gate) Files[VolumeOf(under)] = bytes.ToArray();
        return new ExecResult(0, "");
    }

    public async Task<ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin, Stream? stdout,
        CancellationToken ct = default)
    {
        Call($"exec {container} {command[0]}" + (command[0] == "sh" ? " " + command[2][..Math.Min(40, command[2].Length)] : ""));
        if (env is not null && env.Values.Any(v => command.Any(c => c.Contains(v, StringComparison.Ordinal))))
            throw new InvalidOperationException("A secret went on a command line.");
        if (ExecUntilStopped is { } until && await until(container, command, stdin, stdout, ct) is { } stoppedAnswer) return stoppedAnswer;
        if (Exec is { } exec && await exec(container, command, stdin, stdout) is { } answered) return answered;
        switch (command[0])
        {
            case "tar":
                return await TarAsync(container, command, stdin, stdout, ct);
            case "pg_dumpall":
                if (stdout is not null) await stdout.WriteAsync(Encoding.UTF8.GetBytes(Dump), ct);
                return new ExecResult(0, "");
            case "psql" when command.Contains("ON_ERROR_STOP=1"):
                // A script of Gitberth's own, as the server's admin: the names query answers PgNames.
                var script = await TextAsync(stdin, ct);
                lock (_gate) Scripts.Add($"{container}: {script}");
                if (script.Contains("FROM pg_database", StringComparison.Ordinal) && stdout is not null)
                    await stdout.WriteAsync(Encoding.UTF8.GetBytes(string.Join("\n", PgNames) + "\n"), ct);
                return new ExecResult(0, "");
            case "pg_dump":
                if (stdout is not null) await stdout.WriteAsync(Encoding.UTF8.GetBytes($"PGDMP {command[command.ToList().IndexOf("-d") + 1]}"), ct);
                return new ExecResult(0, "");
            case "pg_restore":
                var archive = await TextAsync(stdin, ct);
                lock (_gate) Restored[$"{container}/{command[command.ToList().IndexOf("-d") + 1]}"] = $"{archive} {command.First(c => c.StartsWith("--role=", StringComparison.Ordinal))}";
                return new ExecResult(0, "");
            case "psql":
                var dump = new MemoryStream();
                if (stdin is not null) await stdin.CopyToAsync(dump, ct);
                lock (_gate) Loaded.Add(Encoding.UTF8.GetString(dump.ToArray()));
                return new ExecResult(0, "psql:<stdin>:1: ERROR:  role \"postgres\" already exists");
            default:
                return new ExecResult(0, "");
        }
    }

    private static async Task<string> TextAsync(Stream? stream, CancellationToken ct)
    {
        if (stream is null) return "";
        var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, ct);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    public Task<Stream> SaveImagesAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        Call("save " + string.Join(',', names));
        return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("image tar of " + string.Join(',', names) + new string('x', 20_000))));
    }

    public async Task<string> LoadImagesAsync(Stream tar, CancellationToken ct = default)
    {
        var bytes = new MemoryStream();
        await tar.CopyToAsync(bytes, ct);
        var text = Encoding.UTF8.GetString(bytes.ToArray());
        Call("load " + text[..Math.Min(40, text.Length)].Replace("x", ""));
        return "Loaded image: " + text["image tar of ".Length..].TrimEnd('x');
    }

    public Task PullImageAsync(string fromImage, string tagOrDigest, string? registryAuth, CancellationToken ct = default)
    {
        Call($"pull {fromImage} {tagOrDigest}");
        return Task.CompletedTask;
    }

    public Task TagImageAsync(string image, string repository, string tag, CancellationToken ct = default)
    {
        Call($"tag {image} {repository}:{tag}");
        return Task.CompletedTask;
    }

    public Task<string?> RegistryDigestAsync(string reference, CancellationToken ct = default) =>
        Task.FromResult(Registry.TryGetValue(reference, out var digest) ? digest : null);
}
