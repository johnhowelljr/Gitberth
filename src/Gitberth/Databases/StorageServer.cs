using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Databases;

/// <summary>Why the file storage server couldn't do what was asked, in a sentence for people.</summary>
public sealed class StorageServerException(string message) : Exception(message);

/// <summary>One app's file storage: its bucket and the key that reaches only it.</summary>
public sealed record StorageBucket(string Bucket, string AccessKey, string SecretKey);

/// <summary>What a bucket holds: its files' bytes (in-progress uploads left out) and how many files.</summary>
public sealed record StorageUsage(long Bytes, long Files);

/// <summary>A bucket on the server no app has any more (its app was deleted with its data kept), with what it holds.</summary>
public sealed record KeptBucket(string Name, long Bytes, long Files);

/// <summary>The file storage server as Settings › Databases shows it.</summary>
/// <param name="Made">Whether its container is there.</param>
/// <param name="Endpoint">Where apps and browsers reach it (S3_ENDPOINT); null before it was ever made.</param>
/// <param name="Buckets">How many apps have file storage on it.</param>
/// <param name="Usage">What every bucket holds together; null when it couldn't be read (it's stopped).</param>
public sealed record StorageServerView(bool Made, bool Running, string? Endpoint, int Buckets, StorageUsage? Usage, IReadOnlyList<KeptBucket> Kept, string? Problem);

/// <summary>
/// File storage: one S3-compatible server for the whole Gitberth (Versity S3 Gateway, files on a plain filesystem), where
/// each app that adds file storage gets a bucket of its own and a key that reaches only that bucket. The app gets the
/// address, bucket and key in the variables S3 clients read (<see cref="VariablesAsync"/>), so the AWS SDK and other S3
/// clients work against it as they are.
/// <para>
/// gitberth-storage: <see cref="Image"/>, pinned by its digest, labelled as Gitberth's helper (its lists, counts and charts
/// leave it out), back after a reboot, on Gitberth's network as storage.gitberth.internal, and published on the LAN at the
/// port kept in <see cref="PortKey"/>, so presigned URLs and public files open in a browser: apps reach it at the same
/// LAN address (S3_ENDPOINT), which is what a presigned URL is signed for. Its files are in the named volume
/// <see cref="Volume"/>, which backups save. Its root key is made once and kept protected in Gitberth's settings, and
/// reaches the container through its environment (never a command line); its admin API listens inside it only, where
/// Gitberth's commands run through docker exec, their values in the exec's environment.
/// </para>
/// <para>
/// It's made when the first app gets file storage (<see cref="EnsureAsync"/>), and the keeper (<see cref="TidyAsync"/>,
/// soon after Gitberth starts and every 10 minutes) makes it again when it's gone, stopped or on another image, while any
/// app has file storage. Apps on a server (another engine) can't have it yet.
/// </para>
/// </summary>
public sealed partial class StorageServer(IDockerCli docker, GitberthOptions options, SecretProtector protector, ILogger<StorageServer> logger,
    IDbContextFactory<GitberthDb>? dbFactory = null, Func<CancellationToken, Task<string>>? lanAddress = null, Func<CancellationToken, Task<string>>? bindIp = null,
    Func<int, CancellationToken, Task<int>>? suggestPort = null, IHttpClientFactory? http = null)
{
    /// <summary>The server's image: Versity S3 Gateway 1.12.0, by its index digest (amd64 and arm64).</summary>
    public const string Image = "versity/versitygw:v1.12.0@sha256:6c597c8e9f7aa4ea25ebc1c414349949d1b385a08eac84705e1ec2a876bb8158";

    /// <summary>Its image as people read it.</summary>
    public const string ImageText = "versity/versitygw:v1.12.0";

    /// <summary>Its container.</summary>
    public const string Container = "gitberth-storage";

    /// <summary>The named volume its files are in (every app's buckets, their metadata and the keys).</summary>
    public const string Volume = "gitberth-storage-data";

    /// <summary>Its gitberth.helper label.</summary>
    public const string HelperKind = "storage";

    /// <summary>Its name on Gitberth's network, where Gitberth itself reaches it.</summary>
    public const string Host = "storage.gitberth.internal";

    /// <summary>Where it answers S3, in its container (and on the LAN unless that port was taken).</summary>
    public const int Port = 7070;

    /// <summary>The region apps are given; it takes requests signed for any region (code written for R2's "auto" too).</summary>
    public const string Region = "us-east-1";

    /// <summary>The label that says which LAN port it was made with.</summary>
    public const string PortLabel = "gitberth.storage-port";

    /// <summary>How much memory it may use.</summary>
    public const string Memory = "512m";

    /// <summary>How many CPUs it may use (HelperCpus): every app's files share it (checksums take some).</summary>
    public const double Cpus = 2;

    /// <summary>The setting that keeps its root key (protected JSON: access and secret).</summary>
    public const string RootKey = "storage.root";

    /// <summary>The setting that keeps the LAN port it's published on.</summary>
    public const string PortKey = "storage.port";

    /// <summary>The variable a file storage's row is kept under (its bucket's name goes in it).</summary>
    public const string Variable = "S3_BUCKET";

    /// <summary>The setting that marks an app's bucket as readable by anyone ("Anyone can read its files").</summary>
    public static string PublicKey(int databaseId) => "databases.public." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>What it is, after "This is" or "&lt;name&gt; is".</summary>
    public const string What =
        "Gitberth's file storage server: an S3-compatible server (Versity S3 Gateway) where each app with file storage keeps its files in a bucket of its own. Gitberth makes it when the first app gets file storage.";

    /// <summary>The variables an app's file storage gives it, in the order they're listed.</summary>
    public static readonly IReadOnlyList<string> VariableNames =
    [
        "S3_ENDPOINT", "S3_REGION", "S3_BUCKET", "S3_ACCESS_KEY_ID", "S3_SECRET_ACCESS_KEY",
        "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_REGION", "AWS_ENDPOINT_URL_S3", "S3_FORCE_PATH_STYLE",
    ];

    /// <summary>What its container runs, through sh: the folders made, then the gateway, its admin API inside it only.</summary>
    public const string Command =
        "mkdir -p /data/buckets /data/.iam /data/.meta && exec versitygw --iam-dir /data/.iam --admin-port 127.0.0.1:7080 --allow-any-region --cors-allow-origin '*' --quiet posix --sidecar /data/.meta /data/buckets";

    private readonly SemaphoreSlim _gate = new(1, 1);
    // Whether it was seen running as it should be, so a deploy's variables don't inspect it every time.
    private DateTime _seenAt = DateTime.MinValue;

    private sealed record Root(string Access, string Secret);

    // ---- Names and keys ----

    /// <summary>A bucket name S3 takes: 3 to 63 lower-case letters, digits and '-', starting and ending with a letter or digit.</summary>
    public static bool IsBucketName(string name) => BucketPattern().IsMatch(name);

    /// <summary>
    /// The bucket of an app: &lt;slug&gt;-files, then -files-2… while a row keeps that name or the server has a folder by it.
    /// </summary>
    public static string BucketFor(string slug, Func<string, bool> taken)
    {
        var start = DatabaseNames.Identifier(slug).Replace('_', '-').Trim('-');
        if (start.Length == 0) start = "app";
        if (start.Length > 50) start = start[..50].TrimEnd('-');
        var name = $"{start}-files";
        if (!taken(name)) return name;
        for (var n = 2; ; n++)
        {
            var candidate = $"{name}-{n.ToString(CultureInfo.InvariantCulture)}";
            if (!taken(candidate)) return candidate;
        }
    }

    /// <summary>A new access key: GB and 18 upper-case letters and digits, as AWS's keys look.</summary>
    internal static string NewAccessKey() => "GB" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567", 18);

    /// <summary>A new secret key: 40 letters and digits.</summary>
    internal static string NewSecretKey() => RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789", 40);

    // ---- An app's variables ----

    /// <summary>
    /// What an app's file storage gives it: the server's LAN address (for the app and for the browsers its presigned URLs
    /// and public files go to), the region, its bucket and key under S3's usual names and the AWS SDK's, and path-style
    /// addressing. The server is made again first when it isn't running. Names in <paramref name="taken"/> are left out.
    /// </summary>
    public async Task<IReadOnlyList<ProvidedVariable>> VariablesAsync(ManagedDatabase row, IReadOnlySet<string> taken, CancellationToken ct = default)
    {
        if (row.Kind != DatabaseKind.Storage) return [];
        if (DateTime.UtcNow - _seenAt > TimeSpan.FromMinutes(1))
        {
            try
            {
                await EnsureAsync(ct);
            }
            // Whatever stopped it, the app still gets its variables (a deploy never fails for it): the keeper tries again.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The file storage server isn't running for {Bucket}: {Why}", row.Name, ex.Message);
            }
        }
        var endpoint = await EndpointAsync(ct) ?? $"http://{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";
        var secret = protector.TryUnprotect(row.ProtectedPassword);
        var access = row.Role ?? "";
        var from = $"its file storage, {row.Name}";
        List<ProvidedVariable> all =
        [
            new("S3_ENDPOINT", endpoint, from, Secret: false),
            new("S3_REGION", Region, from, Secret: false),
            new("S3_BUCKET", row.Name, from, Secret: false),
            new("S3_ACCESS_KEY_ID", access, from, Secret: false),
            new("S3_SECRET_ACCESS_KEY", secret, from),
            new("AWS_ACCESS_KEY_ID", access, from, Secret: false),
            new("AWS_SECRET_ACCESS_KEY", secret, from),
            new("AWS_REGION", Region, from, Secret: false),
            new("AWS_ENDPOINT_URL_S3", endpoint, from, Secret: false),
            new("S3_FORCE_PATH_STYLE", "true", from, Secret: false),
        ];
        return all.Where(v => !taken.Contains(v.Key)).ToList();
    }

    /// <summary>Where apps and browsers reach it: http://&lt;this host's LAN address&gt;:&lt;its port&gt;; null before it was ever made.</summary>
    public async Task<string?> EndpointAsync(CancellationToken ct = default)
    {
        if (await SavedPortAsync(ct) is not int port) return null;
        var host = lanAddress is null ? "localhost" : await lanAddress(ct);
        return $"http://{Network.AddressBook.HostPart(host)}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>A public file's address: the endpoint, the bucket and the file's key ("…/shop-files/").</summary>
    public async Task<string?> PublicUrlAsync(string bucket, CancellationToken ct = default) =>
        await EndpointAsync(ct) is { } endpoint ? $"{endpoint}/{bucket}/" : null;

    // ---- The server ----

    /// <summary>
    /// Makes sure the server runs as it should: its root key made the first time, its port picked the first time, its image
    /// pulled, then left alone when it's right, started when it's only stopped, else made again (its volume kept), and
    /// waited for until its admin API answers.
    /// </summary>
    /// <exception cref="StorageServerException">It couldn't be made or doesn't answer.</exception>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureLockedAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureLockedAsync(CancellationToken ct)
    {
        var root = await RootAsync(ct);
        var port = await PortAsync(ct);
        var details = (await docker.InspectContainersAsync([Container], ct)).FirstOrDefault();
        if (details is not null && details.Labels.GetValueOrDefault(HostScanHelper.Label) != HelperKind)
            throw new StorageServerException($"There's a container called {Container} that isn't Gitberth's file storage server: Gitberth leaves it alone.");
        if (details is not null && IsOurImage(details.Image) && details.Labels.GetValueOrDefault(PortLabel) == port.ToString(CultureInfo.InvariantCulture))
        {
            if (!details.Running)
            {
                var start = await docker.StartAsync(Container, ct);
                if (!start.Ok)
                {
                    logger.LogWarning("{Container} didn't start ({Why}): it's made again", Container, Words(start));
                    await MakeAsync(root, port, recreate: true, ct);
                }
            }
        }
        else
        {
            await MakeAsync(root, port, recreate: details is not null, ct);
        }
        await WaitAnswerAsync(root, ct);
        _seenAt = DateTime.UtcNow;
    }

    /// <summary>Whether a container's image reference is <see cref="Image"/> (Docker may keep it with or without its tag).</summary>
    internal static bool IsOurImage(string image) => image == Image || image.EndsWith(Image[Image.IndexOf('@')..], StringComparison.Ordinal);

    private async Task MakeAsync(Root root, int port, bool recreate, CancellationToken ct)
    {
        if (recreate)
        {
            // Its volume stays: rm without -v never takes a named volume.
            var removed = await docker.RemoveAsync(Container, ct);
            if (!removed.Ok && await docker.ContainerExistsAsync(Container, ct)) throw new StorageServerException($"{Container} couldn't be made again ({Words(removed)}).");
        }
        if (!await docker.ImageExistsAsync(Image, ct))
        {
            var pull = await docker.PullAsync(Image, null, new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
            if (!pull.Ok) throw new StorageServerException($"Its image {ImageText} couldn't be pulled ({Words(pull)}).");
        }
        await docker.EnsureNetworkAsync(ct);
        var ip = bindIp is null ? "" : await bindIp(ct);
        var env = new Dictionary<string, string> { ["ROOT_ACCESS_KEY_ID"] = root.Access, ["ROOT_SECRET_ACCESS_KEY"] = root.Secret };
        var r = await docker.RunContainerAsync(RunArgs(options.Network, port, ip, await docker.GetLogOptionsAsync(ct)), new ProcessOptions { Environment = env, MaxCapture = 64 * 1024 }, ct);
        if (!r.Ok)
        {
            await docker.RemoveAsync(Container, CancellationToken.None);
            throw new StorageServerException($"{Container} couldn't be made ({Words(r)}).");
        }
        logger.LogInformation("Made {Container}, the file storage server, on port {Port}", Container, port);
    }

    /// <summary>
    /// Its docker run: the pinned image, labelled as Gitberth's helper with its port; back after a reboot; on Gitberth's
    /// network as storage.gitberth.internal and published on the LAN at its port; its files in its named volume; no
    /// capabilities or new privileges, 512 MiB, 2 CPUs and 512 processes at most; its root key by name only (-e), its value in the
    /// docker CLI's environment.
    /// </summary>
    internal static List<string> RunArgs(string network, int port, string bindIp, IReadOnlyList<string> logOptions)
    {
        var publish = (bindIp.Length > 0 ? bindIp + ":" : "") + port.ToString(CultureInfo.InvariantCulture) + ":" + Port.ToString(CultureInfo.InvariantCulture);
        List<string> args =
        [
            "run", "-d", "--name", Container,
            "--label", $"{HostScanHelper.Label}={HelperKind}", "--label", $"{PortLabel}={port.ToString(CultureInfo.InvariantCulture)}",
            "--restart", "unless-stopped",
            "--network", network, "--network-alias", Host,
            "-p", publish,
            "-v", $"{Volume}:/data",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--memory", Memory, "--cpus", HelperCpus.Of(Cpus), "--pids-limit", "512",
            "-e", "ROOT_ACCESS_KEY_ID", "-e", "ROOT_SECRET_ACCESS_KEY",
        ];
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange(["--entrypoint", "sh", Image, "-c", Command]);
        return args;
    }

    // Its admin API answers within seconds of its start.
    private async Task WaitAnswerAsync(Root root, CancellationToken ct)
    {
        ProcessResult? last = null;
        for (var i = 0; i < 40; i++)
        {
            last = await docker.ExecAsync(Container, ["versitygw", "admin", "list-users"], null, AdminEnv(root), ct, 64 * 1024);
            if (last.Ok) return;
            await Task.Delay(500, ct);
        }
        throw new StorageServerException($"{Container} didn't answer ({(last is null ? "no answer" : Words(last))}).");
    }

    private static Dictionary<string, string> AdminEnv(Root root, IReadOnlyDictionary<string, string>? more = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ADMIN_ACCESS_KEY_ID"] = root.Access, ["ADMIN_SECRET_ACCESS_KEY"] = root.Secret, ["ADMIN_ENDPOINT_URL"] = "http://127.0.0.1:7080",
        };
        foreach (var (k, v) in more ?? new Dictionary<string, string>()) env[k] = v;
        return env;
    }

    // Its root key, made and kept protected the first time.
    private async Task<Root> RootAsync(CancellationToken ct)
    {
        if (dbFactory is null) throw new StorageServerException("Gitberth can't keep the file storage server's key here.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Settings.AsNoTracking().Where(s => s.Key == RootKey).Select(s => s.Value).FirstOrDefaultAsync(ct) is { Length: > 0 } kept
            && ParseRoot(protector.TryUnprotect(kept)) is { } known)
            return known;
        var made = new Root("gitberth-" + RandomNumberGenerator.GetHexString(12, lowercase: true), NewSecretKey());
        var value = protector.Protect(JsonSerializer.Serialize(new Dictionary<string, string> { ["access"] = made.Access, ["secret"] = made.Secret }));
        if (await db.Settings.FirstOrDefaultAsync(s => s.Key == RootKey, ct) is { } row) row.Value = value;
        else db.Settings.Add(new Setting { Key = RootKey, Value = value });
        await db.SaveChangesAsync(ct);
        return made;
    }

    private static Root? ParseRoot(string json)
    {
        if (json.Length == 0) return null;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return map is not null && map.TryGetValue("access", out var a) && map.TryGetValue("secret", out var s) && a.Length > 0 && s.Length > 0 ? new Root(a, s) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<int?> SavedPortAsync(CancellationToken ct)
    {
        if (dbFactory is null) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var text = await db.Settings.AsNoTracking().Where(s => s.Key == PortKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536 ? port : null;
    }

    // Its LAN port: the one kept, else 7070 or the next free one, kept from then on (apps' S3_ENDPOINT has it).
    private async Task<int> PortAsync(CancellationToken ct)
    {
        if (await SavedPortAsync(ct) is int kept) return kept;
        var port = Port;
        try
        {
            if (suggestPort is not null) port = await suggestPort(Port, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The host's ports couldn't be read now: 7070, as the server's own.
            logger.LogWarning("The host's ports couldn't be read for the file storage server ({Why}): it takes {Port}", ex.Message, Port);
        }
        await using var db = await dbFactory!.CreateDbContextAsync(ct);
        db.Settings.Add(new Setting { Key = PortKey, Value = port.ToString(CultureInfo.InvariantCulture) });
        await db.SaveChangesAsync(ct);
        return port;
    }

    // ---- An app's bucket ----

    /// <summary>
    /// A bucket and a key of the app's own: the server made first when it isn't there, the key's user made with the role
    /// "user" (it reaches its own buckets only and can't make others), and the bucket made with it as its owner.
    /// </summary>
    public async Task<StorageBucket> MakeBucketAsync(string slug, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureLockedAsync(ct);
            var taken = await TakenAsync(ct);
            var bucket = new StorageBucket(BucketFor(slug, taken.Contains), NewAccessKey(), NewSecretKey());
            await OpenLockedAsync(bucket, ct);
            return bucket;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A bucket and key known already (a restored app's): its user made again with that key, and the bucket made, or given
    /// to it when its folder is there (its files put back).
    /// </summary>
    public async Task OpenAsync(StorageBucket bucket, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureLockedAsync(ct);
            await OpenLockedAsync(bucket, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OpenLockedAsync(StorageBucket bucket, CancellationToken ct)
    {
        if (!IsBucketName(bucket.Bucket)) throw new StorageServerException($"{bucket.Bucket} isn't a bucket name S3 takes.");
        var r = await docker.ExecAsync(Container, ["sh", "-c", OpenScript], null, AdminEnv(await RootAsync(ct), BucketEnv(bucket)), ct, 64 * 1024);
        if (!r.Ok) throw new StorageServerException($"The bucket {bucket.Bucket} couldn't be made ({Words(r)}).");
    }

    /// <summary>The values a bucket's commands read from their environment: never on a command line.</summary>
    internal static Dictionary<string, string> BucketEnv(StorageBucket bucket) =>
        new(StringComparer.Ordinal) { ["GB_BUCKET"] = bucket.Bucket, ["GB_ACCESS"] = bucket.AccessKey, ["GB_SECRET"] = bucket.SecretKey };

    /// <summary>
    /// A bucket's key made (again: one by that key is deleted first, so the secret is the one given) and its bucket made with
    /// it as its owner, or given to it when the bucket's folder is there already. Every value comes from the environment.
    /// </summary>
    internal const string OpenScript =
        "versitygw admin delete-user --access \"$GB_ACCESS\" >/dev/null 2>&1; "
        + "versitygw admin create-user --access \"$GB_ACCESS\" --secret \"$GB_SECRET\" --role user || exit 10; "
        + "if [ -d \"/data/buckets/$GB_BUCKET\" ]; then versitygw admin change-bucket-owner --bucket \"$GB_BUCKET\" --owner \"$GB_ACCESS\" || exit 12; "
        + "else versitygw admin create-bucket --owner \"$GB_ACCESS\" --bucket \"$GB_BUCKET\" || exit 11; fi";

    /// <summary>A bucket's key deleted, and with <c>files</c> its files and their metadata too.</summary>
    internal const string DeleteScript =
        "versitygw admin delete-user --access \"$GB_ACCESS\" >/dev/null 2>&1; "
        + "if [ \"$GB_FILES\" = 1 ]; then rm -rf -- \"/data/buckets/$GB_BUCKET\" \"/data/.meta/$GB_BUCKET\" || exit 13; fi";

    /// <summary>
    /// Lets go of an app's bucket: its key deleted, so nothing reaches it with it any more, and its public read taken back;
    /// with <paramref name="deleteFiles"/> its files go too, else they stay on the server (Settings › Databases lists them).
    /// Null when done, else why not.
    /// </summary>
    public async Task<string?> DeleteBucketAsync(string bucket, string accessKey, bool deleteFiles, CancellationToken ct = default)
    {
        if (!IsBucketName(bucket)) return $"{bucket} isn't a bucket name S3 takes.";
        await _gate.WaitAsync(ct);
        try
        {
            if (await docker.InspectStateAsync(Container, ct) is not { Running: true })
            {
                try
                {
                    await EnsureLockedAsync(ct);
                }
                catch (StorageServerException ex)
                {
                    return $"The file storage server isn't running, so {bucket} can't be let go of: {ex.Message.TrimEnd('.')}.";
                }
            }
            if (!deleteFiles) await PolicyAsync(bucket, null, ct);
            var env = BucketEnv(new StorageBucket(bucket, accessKey, ""));
            env["GB_FILES"] = deleteFiles ? "1" : "0";
            var r = await docker.ExecAsync(Container, ["sh", "-c", DeleteScript], null, AdminEnv(await RootAsync(ct), env), ct, 64 * 1024);
            return r.Ok ? null : $"The bucket {bucket} couldn't be deleted ({Words(r)}).";
        }
        catch (Exception ex) when (ex is HttpRequestException or S3Exception or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"The bucket {bucket}'s public read couldn't be taken back ({ex.Message.TrimEnd('.')}).";
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---- What buckets hold ----

    /// <summary>Each bucket folder on the server with what it holds; empty when the server isn't running.</summary>
    internal const string UsageScript =
        "cd /data/buckets 2>/dev/null || exit 0; for b in *; do [ -d \"$b\" ] || continue; "
        + "set -- $(find \"$b\" -path \"$b/.sgwtmp\" -prune -o -type f -print0 | xargs -0 -r stat -c %s | awk '{s+=$1;n++} END {printf \"%d %d\", s, n}'); "
        + "echo \"$b $1 $2\"; done";

    /// <summary>What each bucket holds, by its name; null when the server isn't running or didn't say.</summary>
    public async Task<IReadOnlyDictionary<string, StorageUsage>?> UsageAsync(CancellationToken ct = default)
    {
        if (await docker.InspectStateAsync(Container, ct) is not { Running: true }) return null;
        var r = await docker.ExecAsync(Container, ["sh", "-c", UsageScript], null, null, ct, 1024 * 1024);
        return r.Ok ? ParseUsage(r.StdOut) : null;
    }

    /// <summary>The usage script's lines ("shop-files 1234 5") by bucket.</summary>
    internal static Dictionary<string, StorageUsage> ParseUsage(string text)
    {
        var map = new Dictionary<string, StorageUsage>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var files))
                map[parts[0]] = new StorageUsage(bytes, files);
        }
        return map;
    }

    /// <summary>The server as Settings › Databases shows it: whether it runs, its address, what it holds, and the buckets no app has.</summary>
    public async Task<StorageServerView> ViewAsync(CancellationToken ct = default)
    {
        var rows = await RowsAsync(ct);
        var state = await docker.InspectStateAsync(Container, ct);
        var endpoint = await EndpointAsync(ct);
        IReadOnlyDictionary<string, StorageUsage>? usage = null;
        string? problem = null;
        if (state is { Running: true }) usage = await UsageAsync(ct);
        else if (rows.Count > 0) problem = state is null ? $"Its container {Container} isn't there: Gitberth makes it again within 10 minutes, or when an app is deployed." : $"Its container {Container} isn't running.";
        var mine = rows.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var kept = usage is null ? [] : usage.Where(u => !mine.Contains(u.Key)).OrderBy(u => u.Key, StringComparer.Ordinal).Select(u => new KeptBucket(u.Key, u.Value.Bytes, u.Value.Files)).ToList();
        var total = usage is null ? null : new StorageUsage(usage.Values.Sum(u => u.Bytes), usage.Values.Sum(u => u.Files));
        return new StorageServerView(state is not null, state is { Running: true }, endpoint, rows.Count, total, kept, problem);
    }

    /// <summary>A bucket no app has any more deleted with its files. Null when done, else why not.</summary>
    public async Task<string?> DeleteKeptAsync(string bucket, CancellationToken ct = default)
    {
        if (!IsBucketName(bucket)) return $"{bucket} isn't a bucket name S3 takes.";
        if ((await RowsAsync(ct)).Any(r => r.Name == bucket)) return $"An app has {bucket}: remove it on that app's Databases section.";
        return await DeleteBucketAsync(bucket, "", deleteFiles: true, ct);
    }

    // ---- Anyone can read its files ----

    /// <summary>The bucket policy that lets anyone read (GET) a bucket's files, and nothing else: no listing, no writes.</summary>
    public static string PublicPolicy(string bucket) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new { Sid = "GitberthPublicRead", Effect = "Allow", Principal = "*", Action = new[] { "s3:GetObject" }, Resource = new[] { $"arn:aws:s3:::{bucket}/*" } },
        },
    });

    /// <summary>
    /// Turns "Anyone can read its files" on or off for an app's bucket: the bucket's policy set (or deleted) with the root
    /// key, and the choice kept. Null when done, else why not.
    /// </summary>
    public async Task<string?> SetPublicAsync(ManagedDatabase row, bool on, CancellationToken ct = default)
    {
        if (row.Kind != DatabaseKind.Storage) return "Only file storage has public files.";
        try
        {
            await EnsureAsync(ct);
            await PolicyAsync(row.Name, on ? PublicPolicy(row.Name) : null, ct);
        }
        catch (Exception ex) when (ex is StorageServerException or HttpRequestException or S3Exception or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"The file storage server didn't take it: {ex.Message.TrimEnd('.')}.";
        }
        if (dbFactory is null) return null;
        var key = PublicKey(row.Id);
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var kept = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, CancellationToken.None);
        if (on && kept is null) db.Settings.Add(new Setting { Key = key, Value = "1" });
        else if (!on && kept is not null) db.Settings.Remove(kept);
        await db.SaveChangesAsync(CancellationToken.None);
        return null;
    }

    /// <summary>Whether anyone can read the bucket's files, as last chosen.</summary>
    public async Task<bool> IsPublicAsync(int databaseId, CancellationToken ct = default)
    {
        if (dbFactory is null) return false;
        var key = PublicKey(databaseId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().AnyAsync(s => s.Key == key, ct);
    }

    /// <summary>The choice forgotten (its bucket is gone or no longer the app's).</summary>
    public async Task ForgetAsync(IEnumerable<int> databaseIds, CancellationToken ct = default)
    {
        if (dbFactory is null) return;
        var keys = databaseIds.Select(PublicKey).ToList();
        if (keys.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Settings.Where(s => keys.Contains(s.Key)).ExecuteDeleteAsync(ct).InPlainWords();
    }

    // The bucket's policy put (or, for null, deleted) through S3's API with the root key, on Gitberth's network (or on its
    // port here, when Gitberth doesn't run in a container).
    private async Task PolicyAsync(string bucket, string? policy, CancellationToken ct)
    {
        var root = await RootAsync(ct);
        var endpoint = options.RunningInContainer || await SavedPortAsync(ct) is not int port
            ? new Uri($"http://{Host}:{Port.ToString(CultureInfo.InvariantCulture)}")
            : new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}");
        using var client = http?.CreateClient(ClientName) ?? new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        var s3 = new S3Client(client, new S3Target(endpoint, Region, bucket, "", PathStyle: true), root.Access, root.Secret);
        if (policy is null) await s3.DeleteBucketPolicyAsync(ct);
        else await s3.PutBucketPolicyAsync(policy, ct);
    }

    /// <summary>The HttpClient it asks the server's S3 API with (a bucket's policy).</summary>
    public const string ClientName = "storage";

    // ---- Tidying ----

    /// <summary>
    /// The keeper's turn: while any app has file storage, the server made again when it's missing, stopped or on another
    /// image. With none it's left as it is: its volume may still hold files no app has.
    /// </summary>
    public async Task TidyAsync(CancellationToken ct = default)
    {
        if ((await RowsAsync(ct)).Count == 0) return;
        try
        {
            await EnsureAsync(ct);
        }
        catch (StorageServerException ex)
        {
            logger.LogWarning("The file storage server couldn't be made: {Why}", ex.Message);
        }
    }

    // Every app's file storage, as rows.
    private async Task<List<ManagedDatabase>> RowsAsync(CancellationToken ct)
    {
        if (dbFactory is null) return [];
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Storage).OrderBy(d => d.Id).ToListAsync(ct);
    }

    // Every bucket name a row keeps or the server has a folder by.
    private async Task<HashSet<string>> TakenAsync(CancellationToken ct)
    {
        var taken = (await RowsAsync(ct)).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        if (await UsageAsync(ct) is { } here) taken.UnionWith(here.Keys);
        return taken;
    }

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}";

    // \z, not $: a name with a newline after it (which $ lets through) is no bucket name.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z")]
    private static partial Regex BucketPattern();
}

/// <summary>
/// Keeps the file storage server up while any app has file storage (<see cref="StorageServer.TidyAsync"/>): soon after
/// Gitberth starts (after a restore, so it's made on the restored volume), then every <see cref="Every"/>.
/// </summary>
public sealed class StorageServerKeeper(StorageServer server, ILogger<StorageServerKeeper> logger) : BackgroundService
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
                await server.TidyAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Looking after the file storage server failed");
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
