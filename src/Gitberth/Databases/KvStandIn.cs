using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

/// <summary>Why the KV stand-in couldn't be made, in a sentence for people.</summary>
public sealed class KvStandInException(string message) : Exception(message);

/// <summary>
/// The KV stand-in: one helper container for the whole Gitberth that answers Upstash's REST API in front of each app's own
/// Redis (<see cref="KvStandInServer"/>), so code written for Vercel KV or Upstash (@vercel/kv, @upstash/redis) runs
/// unchanged on Gitberth's Redis. Each app's Redis on this host gets two tokens of its own, one that reads and writes and one
/// that only reads; the app gets them with the stand-in's address in the variables Vercel and Upstash give
/// (<see cref="VariablesAsync"/>), and a token reaches only its own app's Redis.
/// <para>
/// gitberth-kv: Gitberth's own image (nothing to pull; made again when Gitberth's image changes), labelled as Gitberth's
/// helper (its lists, counts, charts and backups leave it out), back after a reboot, on Gitberth's network as
/// kv.gitberth.internal (port 80), nothing published on the host. It runs as nobody, read-only, without capabilities. Its
/// tokens come from /data/kv/tokens.json, which Gitberth writes and mounts read-only into it (<see cref="KvTokens"/>: IDs
/// and sealed passwords, never a token); the tokens themselves are kept in Gitberth's settings, protected as its other
/// secrets are.
/// </para>
/// <para>
/// It's made when the first app's Redis needs it (<see cref="RefreshAsync"/>), and the keeper (<see cref="TidyAsync"/>, soon
/// after Gitberth starts and every 10 minutes) writes the file again, makes the stand-in again when it's gone, stopped or on
/// an older image, and removes it when no app has a Redis here any more. Apps on a server (another engine) keep only their
/// REDIS_URL: the stand-in runs here.
/// </para>
/// </summary>
public sealed class KvStandIn(IDockerCli docker, GitberthOptions options, SelfContainer self, SecretProtector protector, ILogger<KvStandIn> logger,
    IDbContextFactory<GitberthDb>? dbFactory = null, TimeProvider? time = null)
{
    /// <summary>Its gitberth.helper label: Gitberth's lists, counts and logs leave it out.</summary>
    public const string HelperKind = "kv";

    /// <summary>Its container.</summary>
    public const string Container = "gitberth-kv";

    /// <summary>Its name on Gitberth's network: .internal is for private use only (ICANN, 2024).</summary>
    public const string Host = "kv.gitberth.internal";

    /// <summary>Where it answers HTTP.</summary>
    public const int Port = 80;

    /// <summary>The address apps call (KV_REST_API_URL, UPSTASH_REDIS_REST_URL).</summary>
    public const string Url = "http://" + Host;

    /// <summary>The image it was made from: Gitberth's own, by its ID.</summary>
    public const string ImageLabel = "gitberth.kv-image";

    /// <summary>The host folder its tokens come from.</summary>
    public const string FolderLabel = "gitberth.kv-folder";

    /// <summary>When it was made (seconds since 1970).</summary>
    public const string MadeLabel = "gitberth.kv-made";

    /// <summary>How much memory it may use: requests of up to 16 MiB, a few at once, and a few idle connections to each Redis.</summary>
    public const string Memory = "256m";

    /// <summary>How many CPUs it may use (HelperCpus): every app's KV calls share it, and one app's never take the host's cores.</summary>
    public const double Cpus = 1;

    /// <summary>How long a stand-in no Redis needs is kept after it was made: an app's Redis may come back at once.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    /// <summary>What it is, after "This is" or "&lt;name&gt; is".</summary>
    public const string What =
        "Gitberth's KV stand-in: it answers Upstash's REST API (Vercel KV) in front of each app's own Redis, so @vercel/kv and @upstash/redis work unchanged. Gitberth makes it when an app has a Redis, and removes it when none has.";

    /// <summary>The variables an app with a Redis here gets from it, besides its own REDIS_URL, in the order they're listed.</summary>
    public static readonly IReadOnlyList<string> VariableNames =
        ["KV_REST_API_URL", "KV_REST_API_TOKEN", "KV_REST_API_READ_ONLY_TOKEN", "KV_URL", "UPSTASH_REDIS_REST_URL", "UPSTASH_REDIS_REST_TOKEN"];

    /// <summary>Of those, the ones that hold the REST API's address or a token (never a redis:// URL).</summary>
    public static readonly IReadOnlySet<string> RestNames = new HashSet<string>(StringComparer.Ordinal)
        { "KV_REST_API_URL", "KV_REST_API_TOKEN", "KV_REST_API_READ_ONLY_TOKEN", "UPSTASH_REDIS_REST_URL", "UPSTASH_REDIS_REST_TOKEN" };

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // What the file was last written with (each token's ID and its Redis), so it's written only when that changes.
    private string? _written;
    private HashSet<string> _writtenIds = new(StringComparer.Ordinal);

    /// <summary>The setting that keeps a Redis's two tokens, protected.</summary>
    public static string TokenKey(int databaseId) => "databases.kv." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Where Gitberth writes the tokens file.</summary>
    public string Folder => Path.Combine(options.DataDir, "kv");

    private sealed record Tokens(string Full, string ReadOnly);

    // ---- An app's variables ----

    /// <summary>
    /// What an app's Redis on this host gives it besides its own variable: the REST API's address and its two tokens under
    /// Vercel's and Upstash's names, and KV_URL (its redis:// URL, <paramref name="redisUrl"/>). Its tokens are made the
    /// first time; the stand-in learns them (and is made) when it doesn't know them yet. Names in <paramref name="taken"/>
    /// (the app's own databases' variables) are left out.
    /// </summary>
    public async Task<IReadOnlyList<ProvidedVariable>> VariablesAsync(ManagedDatabase row, string redisUrl, IReadOnlySet<string> taken, CancellationToken ct = default)
    {
        if (row.Kind != DatabaseKind.Redis || row.Id == 0 || dbFactory is null) return [];
        var tokens = await TokensAsync(row.Id, ct);
        if (!_writtenIds.Contains(KvTokens.Id(tokens.Full)))
        {
            try
            {
                await RefreshAsync(ct);
            }
            catch (Exception ex) when (ex is KvStandInException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The KV stand-in couldn't take {Redis}'s tokens: {Why}", row.Name, ex.Message);
            }
        }
        var from = $"Upstash's REST API for its Redis, {row.Name}";
        var password = protector.TryUnprotect(row.ProtectedPassword);
        List<ProvidedVariable> all =
        [
            new("KV_REST_API_URL", Url, from, Secret: false),
            new("KV_REST_API_TOKEN", tokens.Full, from),
            new("KV_REST_API_READ_ONLY_TOKEN", tokens.ReadOnly, from),
            new("KV_URL", redisUrl, $"its Redis, {row.Name}", password),
            new("UPSTASH_REDIS_REST_URL", Url, from, Secret: false),
            new("UPSTASH_REDIS_REST_TOKEN", tokens.Full, from),
        ];
        return all.Where(v => !taken.Contains(v.Key)).ToList();
    }

    // The Redis's two tokens, made and kept the first time.
    private async Task<Tokens> TokensAsync(int databaseId, CancellationToken ct)
    {
        var key = TokenKey(databaseId);
        await using var db = await dbFactory!.CreateDbContextAsync(ct);
        if (await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) is { Length: > 0 } kept
            && Parse(protector.TryUnprotect(kept)) is { } known)
            return known;
        var made = new Tokens(KvTokens.NewToken(readOnly: false), KvTokens.NewToken(readOnly: true));
        var value = protector.Protect(JsonSerializer.Serialize(new Dictionary<string, string> { ["full"] = made.Full, ["readOnly"] = made.ReadOnly }));
        if (await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct) is { } row) row.Value = value;
        else db.Settings.Add(new Setting { Key = key, Value = value });
        await db.SaveChangesAsync(ct);
        return made;
    }

    private static Tokens? Parse(string json)
    {
        if (json.Length == 0) return null;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return map is not null && map.TryGetValue("full", out var full) && map.TryGetValue("readOnly", out var readOnly) && full.Length > 0 && readOnly.Length > 0
                ? new Tokens(full, readOnly) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- The file and the container ----

    /// <summary>
    /// Writes the tokens file for every app's Redis on this host (each Redis's tokens made the first time) and makes sure the
    /// stand-in runs when there's one: made, started or made again. With none, the file is emptied and the keeper removes
    /// the stand-in later. Safe to call again: what's there and right is left as it is.
    /// </summary>
    /// <exception cref="KvStandInException">The stand-in couldn't be made (Gitberth doesn't run in a container here, or Docker refused).</exception>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var count = await WriteFileAsync(ct);
            if (count > 0) await EnsureContainerAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The file, written again (atomically, readable by the stand-in's user) when what it holds changed; how many Redis it has.
    private async Task<int> WriteFileAsync(CancellationToken ct)
    {
        if (dbFactory is null) return 0;
        List<ManagedDatabase> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var here = db.Apps.Where(a => a.EngineId == null).Select(a => a.Id);
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Redis && here.Contains(d.AppId)).OrderBy(d => d.Id).ToListAsync(ct);
        }
        var entries = new List<(string Token, KvBackend Backend)>();
        foreach (var row in rows)
        {
            var password = protector.TryUnprotect(row.ProtectedPassword);
            if (password.Length == 0) continue;
            var tokens = await TokensAsync(row.Id, ct);
            entries.Add((tokens.Full, new KvBackend(row.Name, DatabaseService.RedisPort, password, ReadOnly: false)));
            entries.Add((tokens.ReadOnly, new KvBackend(row.Name, DatabaseService.RedisPort, password, ReadOnly: true)));
        }
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            entries.Select(e => $"{KvTokens.Id(e.Token)} {e.Backend.Host} {e.Backend.Port} {e.Backend.ReadOnly} {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(e.Backend.Password)))}")))));
        var path = Path.Combine(Folder, KvTokens.FileName);
        if (fingerprint == _written && File.Exists(path)) return rows.Count;
        Directory.CreateDirectory(Folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Folder, (UnixFileMode)0b111_101_101);
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, KvTokens.Write(entries), ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, (UnixFileMode)0b110_100_100);
        File.Move(temp, path, overwrite: true);
        _written = fingerprint;
        _writtenIds = entries.Select(e => KvTokens.Id(e.Token)).ToHashSet(StringComparer.Ordinal);
        return rows.Count;
    }

    private sealed record Found(bool Running, string ImageId, IReadOnlyDictionary<string, string> Labels);

    // The stand-in as it should be: left alone when it is, started when it's only stopped, else made (again).
    private async Task EnsureContainerAsync(CancellationToken ct)
    {
        var image = await self.OwnImageAsync(ct)
            ?? throw new KvStandInException("The KV stand-in runs Gitberth's own image, and Gitberth isn't running in a container here.");
        var folder = await self.HostPathAsync(Folder, ct)
            ?? throw new KvStandInException("Gitberth's data folder isn't a mount Docker can give the KV stand-in.");
        var details = (await docker.InspectContainersAsync([Container], ct)).FirstOrDefault();
        var found = details is null ? null : new Found(details.Running, details.ImageId, details.Labels);
        if (found is not null && found.Labels.GetValueOrDefault(HostScanHelper.Label) != HelperKind)
            throw new KvStandInException($"There's a container called {Container} that isn't Gitberth's KV stand-in: Gitberth leaves it alone.");
        if (found is not null && (found.ImageId == image || found.Labels.GetValueOrDefault(ImageLabel) == image) && found.Labels.GetValueOrDefault(FolderLabel) == folder)
        {
            if (found.Running) return;
            var start = await docker.StartAsync(Container, ct);
            if (start.Ok) return;
            logger.LogWarning("{Container} didn't start ({Why}): it's made again", Container, Words(start));
        }
        if (found is not null)
        {
            var removed = await docker.RemoveAsync(Container, ct);
            if (!removed.Ok) throw new KvStandInException($"{Container} couldn't be made again ({Words(removed)}).");
        }
        var run = RunArgs(options.Network, image, folder, _time.GetUtcNow(), await docker.ImageVolumesAsync(image, ct), await docker.GetLogOptionsAsync(ct));
        var r = await docker.RunContainerAsync(run, new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!r.Ok)
        {
            await docker.RemoveAsync(Container, CancellationToken.None);
            throw new KvStandInException($"{Container} couldn't be made ({Words(r)}).");
        }
        logger.LogInformation("Made {Container}, the KV stand-in", Container);
    }

    /// <summary>
    /// Its docker run: Gitberth's own image by its ID, labelled as Gitberth's helper; back after a reboot; on Gitberth's
    /// network as kv.gitberth.internal, nothing published; nobody's user, a read-only root (a tmpfs for /tmp and for each
    /// VOLUME of the image, so no volume is made), no capabilities or new privileges, port 80 open to it through its own
    /// network namespace's sysctl; 256 MiB, 1 CPU and 256 processes at most; the tokens folder read-only at /kv.
    /// </summary>
    internal static List<string> RunArgs(string network, string image, string folder, DateTimeOffset made, IReadOnlyList<string> imageVolumes, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", Container,
            "--label", $"{HostScanHelper.Label}={HelperKind}", "--label", $"{ImageLabel}={image}", "--label", $"{FolderLabel}={folder}",
            "--label", $"{MadeLabel}={made.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            "--restart", "unless-stopped", "--pull", "never",
            "--network", network, "--network-alias", Host,
            "--user", "65534:65534", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--sysctl", "net.ipv4.ip_unprivileged_port_start=0", "--memory", Memory, "--cpus", HelperCpus.Of(Cpus), "--pids-limit", "256",
            "--tmpfs", "/tmp:size=16m",
        ];
        foreach (var volume in imageVolumes.Where(v => v != "/tmp" && v != "/kv").Distinct(StringComparer.Ordinal)) args.AddRange(["--tmpfs", $"{volume}:size=1m"]);
        args.AddRange(
        [
            "-v", $"{folder}:/kv:ro",
            "-e", $"{KvStandInServer.TokensVariable}={KvStandInServer.TokensPath}",
            "-e", "ASPNETCORE_HTTP_PORTS=", "-e", "ASPNETCORE_URLS=", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0", "-e", "DOTNET_gcServer=0",
        ]);
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange(["--entrypoint", "dotnet", image, "Gitberth.dll", KvStandInServer.Flag]);
        return args;
    }

    // ---- Tidying ----

    /// <summary>
    /// The keeper's turn: the file written again; with a Redis on this host, the stand-in made again when it's missing,
    /// stopped or on another image; with none, a stand-in older than <see cref="Grace"/> removed. Only a container labelled as
    /// Gitberth's KV stand-in, named gitberth-kv, is ever touched.
    /// </summary>
    public async Task TidyAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var count = await WriteFileAsync(ct);
            if (count > 0)
            {
                try
                {
                    await EnsureContainerAsync(ct);
                }
                catch (KvStandInException ex)
                {
                    logger.LogWarning("The KV stand-in couldn't be made: {Why}", ex.Message);
                }
                return;
            }
            var details = (await docker.InspectContainersAsync([Container], ct)).FirstOrDefault();
            if (details is null || details.Labels.GetValueOrDefault(HostScanHelper.Label) != HelperKind) return;
            if (long.TryParse(details.Labels.GetValueOrDefault(MadeLabel), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                && _time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(at) < Grace) return;
            var removed = await docker.RemoveAsync(Container, ct);
            if (removed.Ok) logger.LogInformation("Removed {Container}: no app has a Redis here any more", Container);
            else logger.LogWarning("Removing {Container} failed: {Why}", Container, Words(removed));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A Redis's tokens forgotten (it's gone): the stand-in stops taking them once the file is written again.</summary>
    public async Task ForgetAsync(IEnumerable<int> databaseIds, CancellationToken ct = default)
    {
        if (dbFactory is null) return;
        var keys = databaseIds.Select(TokenKey).ToList();
        if (keys.Count == 0) return;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await db.Settings.Where(s => keys.Contains(s.Key)).ExecuteDeleteAsync(ct).InPlainWords();
        try
        {
            await RefreshAsync(ct);
        }
        catch (Exception ex) when (ex is KvStandInException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The KV stand-in's tokens couldn't be written again: {Why}", ex.Message);
        }
    }

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// Keeps the KV stand-in as the apps' Redis need it (<see cref="KvStandIn.TidyAsync"/>): soon after Gitberth starts (after an
/// update, so it's made again on the new image, and after a restore, so the file matches the restored apps), then every
/// <see cref="Every"/>.
/// </summary>
public sealed class KvStandInKeeper(KvStandIn standIn, ILogger<KvStandInKeeper> logger) : BackgroundService
{
    /// <summary>How long after Gitberth starts the first look comes (shorter in tests).</summary>
    internal TimeSpan FirstAfter { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How often it looks after the first (shorter in tests).</summary>
    internal TimeSpan Every { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstAfter, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await standIn.TidyAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Looking after the KV stand-in failed");
            }
            try
            {
                await Task.Delay(Every, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
