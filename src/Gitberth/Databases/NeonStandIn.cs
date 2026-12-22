using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Databases;

/// <summary>
/// What an app needs to reach one of Gitberth's Postgres databases through its server's Neon stand-in, unchanged, with
/// Neon's own driver (<see cref="NeonStandIn.EnsureAsync"/>): the names its connection strings use, and the local CA's
/// certificate to trust, as a file in the app's container (<see cref="CaFile"/>) and NODE_EXTRA_CA_CERTS naming it
/// (<see cref="Variables"/>).
/// </summary>
/// <param name="Host">The direct name (db.&lt;server&gt;.neon.gitberth.internal): DATABASE_URL, DATABASE_URL_UNPOOLED, POSTGRES_URL_NON_POOLING, PGHOST_UNPOOLED…</param>
/// <param name="PooledHost">
/// The pooled-looking name (db-pooler.…): @vercel/postgres's sql and createPool take only a connection string with -pooler.
/// in it (POSTGRES_URL), and createClient only one without. Both reach the same stand-in.
/// </param>
/// <param name="ApiHost">Where the driver (0.8.1 and later) sends its HTTP queries (api.…): never in a variable.</param>
/// <param name="CaPem">The local CA's certificate, PEM (public): <see cref="CaFile"/>'s contents.</param>
public sealed record NeonStandInUse(string Server, string Database, string Role, string Container, string Host, string PooledHost, string ApiHost, string CaPem)
{
    /// <summary>Where the CA's certificate goes in the app's container.</summary>
    public const string CaPath = "/etc/gitberth/neon-ca.pem";

    /// <summary>The variable Node reads extra CAs from when it starts (with no change to the app's code).</summary>
    public const string CaVariable = "NODE_EXTRA_CA_CERTS";

    /// <summary>The app's variables for it: NODE_EXTRA_CA_CERTS=/etc/gitberth/neon-ca.pem. Not secret.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Variables => [new(CaVariable, CaPath)];

    /// <summary>The CA's certificate as one of the app's config files (Settings › Config files): not secret, readable by anyone in the container.</summary>
    public Workbench.ConfigFileInput CaFile => new(CaPath, CaPem, Secret: false, Mode: "0644", Service: null);

    /// <summary>postgres://role:password@db.….neon.gitberth.internal:5432/database, or with the pooled name.</summary>
    public string Url(string password, bool pooled = false) => DatabaseUrls.Postgres(Role, password, pooled ? PooledHost : Host, NeonStandIn.PostgresPort, Database);

    /// <summary>The name for a variable whose value at Neon was <paramref name="neonValue"/> (a URL or a host): the pooled one when it was pooled.</summary>
    public string HostLike(string? neonValue) => NeonStandIn.IsPooled(neonValue) ? PooledHost : Host;
}

/// <summary>Why a Neon stand-in couldn't be made, in a sentence for people.</summary>
public sealed class NeonStandInException(string message) : Exception(message);

/// <summary>
/// Neon stand-ins: for an app that reaches its database with Neon's own driver (@neondatabase/serverless, and what's built
/// on it: @vercel/postgres, Prisma's Neon adapter, Drizzle's neon-http and neon-serverless), whose database was copied to
/// one of Gitberth's Postgres servers, a helper container that answers that driver the way Neon's endpoint does, in front of
/// the server (<see cref="NeonStandInServer"/>). The app keeps its code: its connection string names the stand-in, and Node
/// trusts the stand-in's certificate through NODE_EXTRA_CA_CERTS (<see cref="NeonStandInUse"/>).
/// <para>
/// One per server, gitberth-neon-&lt;server&gt;: Gitberth's own image (nothing to pull; made again when Gitberth's image
/// changes), labelled as Gitberth's helper (its lists, counts, charts and backups leave it out), back after a reboot, on
/// Gitberth's network under three names that never change: db.&lt;server&gt;.neon.gitberth.internal, db-pooler.… and api.…
/// (where the driver sends its HTTP queries). Nothing is published on the host. It runs as nobody, read-only, without
/// capabilities, with its certificate from Gitberth's local CA (<see cref="NeonCertificates"/>, whose key stays in /data),
/// and it holds no password: each client signs in with its own role and password, and Postgres decides.
/// </para>
/// <para>
/// A database goes through it once <see cref="EnsureAsync"/> marks it (the setting databases.neon.&lt;id&gt;): its own
/// variable is the stand-in's URL from then on (<see cref="HostForAsync"/>, which the deploys read). The keeper
/// (<see cref="TidyAsync"/>, at start and every 10 minutes) makes a marked server's stand-in again when it's gone, stopped,
/// on an older image or near its certificate's end, and removes one no app's database goes through any more. It never
/// touches a container that isn't its own.
/// </para>
/// </summary>
public sealed class NeonStandIn(IDockerCli docker, GitberthOptions options, SelfContainer self, NeonCertificates certificates, ILogger<NeonStandIn> logger,
    IDbContextFactory<GitberthDb>? dbFactory = null, TimeProvider? time = null)
{
    /// <summary>Its gitberth.helper label: Gitberth's lists, counts and logs leave it out.</summary>
    public const string HelperKind = "neon";

    /// <summary>What every stand-in's container name starts with.</summary>
    public const string NamePrefix = "gitberth-neon-";

    /// <summary>The domain the stand-ins' names are under: .internal is for private use only (ICANN, 2024).</summary>
    public const string Domain = "neon.gitberth.internal";

    /// <summary>Where it answers HTTPS (/sql) and WebSockets, as Neon does: the driver always uses 443.</summary>
    public const int HttpsPort = 443;

    /// <summary>Where it answers Postgres's own protocol, as Neon's hosts do.</summary>
    public const int PostgresPort = 5432;

    /// <summary>The server it stands in front of (its container).</summary>
    public const string ServerLabel = "gitberth.neon-server";

    /// <summary>Where it reaches the server: its name on Gitberth's network and its port.</summary>
    public const string BackendLabel = "gitberth.neon-backend";

    /// <summary>The image it was made from: Gitberth's own, by its ID.</summary>
    public const string ImageLabel = "gitberth.neon-image";

    /// <summary>When its certificate ends (seconds since 1970).</summary>
    public const string UntilLabel = "gitberth.neon-until";

    /// <summary>When it was made (seconds since 1970).</summary>
    public const string MadeLabel = "gitberth.neon-made";

    /// <summary>The argument that makes Gitberth.dll ensure a stand-in from the command line (<see cref="EnsureFromCommandLineAsync"/>).</summary>
    public const string EnsureFlag = "--neon-standin-ensure";

    /// <summary>What it is, after "This is" or "&lt;name&gt; is".</summary>
    public const string What =
        "Gitberth's Neon stand-in: apps that use Neon's own driver reach their copied database through it, as they reached Neon. Gitberth makes it when such an app's database is copied here, and removes it when none uses it any more.";

    /// <summary>
    /// How much memory it may use: its /sql requests run four at once (<see cref="NeonStandInServer.SqlAtOnce"/>), each taking up
    /// to Neon's 10 MiB in and 10 MiB out, beside its WebSockets and connections on 5432, each a connection to Postgres and two
    /// small buffers.
    /// </summary>
    public const string Memory = "512m";

    /// <summary>How many CPUs it may use (HelperCpus): it passes queries on, and Postgres does the work.</summary>
    public const double Cpus = 1;

    /// <summary>How long before its certificate ends it's made again with a new one.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(60);

    /// <summary>How long a stand-in no database goes through is kept after it was made: a move marks its database right after.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // ---- Names ----

    /// <summary>
    /// The server's name as a DNS label: lower case, letters, digits and hyphens, 40 at most; a name that isn't one as it is
    /// (my_pg, Postgres) gets 6 hex digits of its hash too, so two servers never share one.
    /// </summary>
    public static string LabelOf(string server)
    {
        var chars = server.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-').ToArray();
        var label = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (label.Length > 40) label = label[..40].TrimEnd('-');
        if (label == server && label.Length > 0) return label;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server)))[..6];
        return (label.Length == 0 ? "pg" : label) + "-" + hash;
    }

    /// <summary>Its container: gitberth-neon-&lt;server&gt;.</summary>
    public static string ContainerFor(string server) => NamePrefix + LabelOf(server);

    /// <summary>&lt;server&gt;.neon.gitberth.internal.</summary>
    public static string DomainOf(string server) => $"{LabelOf(server)}.{Domain}";

    /// <summary>db.&lt;server&gt;.neon.gitberth.internal: the direct name.</summary>
    public static string HostOf(string server) => "db." + DomainOf(server);

    /// <summary>db-pooler.&lt;server&gt;.neon.gitberth.internal: the pooled-looking name.</summary>
    public static string PooledHostOf(string server) => "db-pooler." + DomainOf(server);

    /// <summary>api.&lt;server&gt;.neon.gitberth.internal: where the driver sends /sql (it swaps the first label of the host for api.).</summary>
    public static string ApiHostOf(string server) => "api." + DomainOf(server);

    /// <summary>Its names on Gitberth's network, and its certificate's.</summary>
    public static IReadOnlyList<string> NamesOf(string server) => [HostOf(server), PooledHostOf(server), ApiHostOf(server)];

    /// <summary>Whether a Neon value (a URL or a host) is a pooled one: -pooler. in it, as @vercel/postgres looks.</summary>
    public static bool IsPooled(string? neonValue) => neonValue?.Contains("-pooler.", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The setting that marks a database going through its server's stand-in: "pooled" or "direct", the name its own variable gets.</summary>
    public static string MarkKey(int databaseId) => "databases.neon." + databaseId.ToString(CultureInfo.InvariantCulture);

    /// <summary>What it is for a database on <paramref name="server"/>: its names, and the CA to trust.</summary>
    public NeonStandInUse Use(string server, string database, string role) =>
        new(server, database, role, ContainerFor(server), HostOf(server), PooledHostOf(server), ApiHostOf(server), certificates.AuthorityPem());

    // ---- Ensuring ----

    /// <summary>
    /// After a Postgres database is copied here for an app that uses Neon's own driver: makes sure its server has its
    /// stand-in, running on Gitberth's current image with a certificate that isn't near its end (made, started or made
    /// again; the local CA too, the first time), and marks the database as going through it, so its own variable is the
    /// stand-in's URL at every deploy from now on (<paramref name="pooled"/>: the pooled-looking name, for a variable that
    /// had Neon's pooled host; null keeps the name a mark has, the direct one for a new mark). Returns what the app needs:
    /// the names for its connection strings, the CA's certificate as a config file, and NODE_EXTRA_CA_CERTS. Safe to call
    /// again: what's there and right is left as it is.
    /// </summary>
    /// <param name="server">The Postgres server's container (ManagedDatabase.Server).</param>
    /// <param name="database">The database's name on it (ManagedDatabase.Name).</param>
    /// <param name="role">Its role (ManagedDatabase.Role): the user of its URLs.</param>
    /// <exception cref="NeonStandInException">It couldn't be made: the server isn't there or isn't on Gitberth's network, Gitberth doesn't run in a container, or Docker refused.</exception>
    public async Task<NeonStandInUse> EnsureAsync(string server, string database, string role, bool? pooled = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureContainerAsync(server, ct);
            await MarkAsync(server, database, pooled, ct);
        }
        finally
        {
            _gate.Release();
        }
        return Use(server, database, role);
    }

    /// <summary>
    /// The stand-in's name a database's own variable gets: its pooled or direct name when the database goes through its
    /// server's stand-in (marked), else null. A Redis never does.
    /// </summary>
    public async Task<string?> HostForAsync(ManagedDatabase row, CancellationToken ct = default)
    {
        if (row.Kind != DatabaseKind.Postgres || dbFactory is null) return null;
        var key = MarkKey(row.Id);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) switch
        {
            "pooled" => PooledHostOf(row.Server),
            "direct" => HostOf(row.Server),
            _ => null,
        };
    }

    // Each row of that database on that server is marked, with the name its own variable gets (null: the one it has, else
    // the direct one).
    private async Task MarkAsync(string server, string database, bool? pooled, CancellationToken ct)
    {
        if (dbFactory is null) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Postgres && d.Server == server && d.Name == database)
            .Select(d => d.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            var key = MarkKey(id);
            var kept = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
            var value = pooled is { } named ? named ? "pooled" : "direct" : kept?.Value is "pooled" or "direct" ? kept.Value : "direct";
            if (kept is not null) kept.Value = value;
            else db.Settings.Add(new Setting { Key = key, Value = value });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The stand-in as Docker has it; null when there's none.</summary>
    private sealed record Found(bool Running, string ImageId, IReadOnlyDictionary<string, string> Labels);

    // The server's stand-in as it should be: left alone when it is, started when it's only stopped, else made (again).
    private async Task EnsureContainerAsync(string server, CancellationToken ct)
    {
        var image = await self.OwnImageAsync(ct)
            ?? throw new NeonStandInException("The Neon stand-in runs Gitberth's own image, and Gitberth isn't running in a container here.");
        var backend = await BackendAsync(server, ct);
        var name = ContainerFor(server);
        var found = await FindAsync(name, ct);
        if (found is not null && found.Labels.GetValueOrDefault(HostScanHelper.Label) != HelperKind)
            throw new NeonStandInException($"There's a container called {name} that isn't Gitberth's Neon stand-in: Gitberth leaves it alone.");
        if (found is not null && Current(found, server, backend, image))
        {
            if (found.Running) return;
            var start = await docker.StartAsync(name, ct);
            if (start.Ok) return;
            logger.LogWarning("{Container} didn't start ({Why}): it's made again", name, Words(start));
        }
        if (found is not null)
        {
            var removed = await docker.RemoveAsync(name, ct);
            if (!removed.Ok) throw new NeonStandInException($"{name} couldn't be made again ({Words(removed)}).");
        }
        var (certificatePem, keyPem, until) = certificates.Issue(NamesOf(server));
        var volumes = await docker.ImageVolumesAsync(image, ct);
        var run = RunArgs(options.Network, server, backend, image, until, _time.GetUtcNow(), volumes, await docker.GetLogOptionsAsync(ct));
        var r = await docker.RunContainerAsync(run, new ProcessOptions
        {
            // Its certificate and key are named on the command line, never written there.
            Environment = new Dictionary<string, string> { [NeonStandInServer.CertificateVariable] = certificatePem, [NeonStandInServer.KeyVariable] = keyPem },
            MaxCapture = 64 * 1024,
        }, ct);
        if (!r.Ok)
        {
            await docker.RemoveAsync(name, CancellationToken.None);
            throw new NeonStandInException($"{name} couldn't be made ({Words(r)}).");
        }
        logger.LogInformation("Made {Container}, the Neon stand-in for {Server} ({Backend})", name, server, backend);
    }

    // Made from this image, for this server where it is now, with a certificate that isn't near its end.
    private bool Current(Found found, string server, string backend, string image) =>
        found.Labels.GetValueOrDefault(ServerLabel) == server
        && found.Labels.GetValueOrDefault(BackendLabel) == backend
        && (found.ImageId == image || found.Labels.GetValueOrDefault(ImageLabel) == image)
        && Seconds(found.Labels.GetValueOrDefault(UntilLabel)) is long until
        && DateTimeOffset.FromUnixTimeSeconds(until) - _time.GetUtcNow() > RenewBefore;

    // Where the stand-in reaches the server: its name on Gitberth's network (an alias of its own, else its name) and its port.
    private async Task<string> BackendAsync(string server, CancellationToken ct)
    {
        var details = (await docker.InspectContainersAsync([server], ct)).FirstOrDefault()
            ?? throw new NeonStandInException($"There's no Postgres server called {server}.");
        if (ConnectionDetails.EngineOf(details.Image) != DatabaseEngine.Postgres) throw new NeonStandInException($"{server} isn't a Postgres server.");
        var shared = details.Networks.FirstOrDefault(n => n.Name == options.Network)
            ?? throw new NeonStandInException($"{server} isn't on Gitberth's network ({options.Network}), so its stand-in couldn't reach it.");
        var alias = shared.Aliases.FirstOrDefault(a => a.Length > 0 && a != details.Name && !(a.Length == 12 && a.All(char.IsAsciiHexDigitLower))) ?? details.Name;
        var port = ConnectionDetails.For(details, alias)?.Port ?? 5432;
        return $"{alias}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    private async Task<Found?> FindAsync(string name, CancellationToken ct)
    {
        var details = (await docker.InspectContainersAsync([name], ct)).FirstOrDefault();
        return details is null ? null : new Found(details.Running, details.ImageId, details.Labels);
    }

    /// <summary>
    /// Its docker run: Gitberth's own image by its ID, labelled as Gitberth's helper with what it stands in for; back after a
    /// reboot; on Gitberth's network under its three names, nothing published; nobody's user, a read-only root (a tmpfs for
    /// /tmp and for each VOLUME of the image, so no volume is made), no capabilities or new privileges, ports below 1024
    /// open to it (443) through its own network namespace's sysctl; 512 MiB, 1 CPU and 256 processes at most. Its certificate and
    /// key come from docker's own environment (-e NAME), so neither is on a command line; Gitberth's own HTTP port isn't
    /// opened in it.
    /// </summary>
    internal static List<string> RunArgs(string network, string server, string backend, string image, DateTimeOffset until, DateTimeOffset made,
        IReadOnlyList<string> imageVolumes, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", ContainerFor(server),
            "--label", $"{HostScanHelper.Label}={HelperKind}", "--label", $"{ServerLabel}={server}", "--label", $"{BackendLabel}={backend}",
            "--label", $"{ImageLabel}={image}", "--label", $"{UntilLabel}={until.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            "--label", $"{MadeLabel}={made.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            "--restart", "unless-stopped", "--pull", "never",
            "--network", network,
        ];
        foreach (var alias in NamesOf(server)) args.AddRange(["--network-alias", alias]);
        args.AddRange(
        [
            "--user", "65534:65534", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--sysctl", "net.ipv4.ip_unprivileged_port_start=0", "--memory", Memory, "--cpus", HelperCpus.Of(Cpus), "--pids-limit", "256",
            "--tmpfs", "/tmp:size=16m",
        ]);
        foreach (var volume in imageVolumes.Where(v => v != "/tmp").Distinct(StringComparer.Ordinal)) args.AddRange(["--tmpfs", $"{volume}:size=1m"]);
        args.AddRange(
        [
            "-e", $"{NeonStandInServer.BackendVariable}={backend}",
            "-e", NeonStandInServer.CertificateVariable, "-e", NeonStandInServer.KeyVariable,
            "-e", "ASPNETCORE_HTTP_PORTS=", "-e", "ASPNETCORE_URLS=", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0", "-e", "DOTNET_gcServer=0",
        ]);
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange(["--entrypoint", "dotnet", image, "Gitberth.dll", NeonStandInServer.Flag]);
        return args;
    }

    // ---- Tidying ----

    /// <summary>
    /// The keeper's turn: marks of databases that are gone are dropped; a stand-in whose server no marked database is on
    /// goes (once it's older than <see cref="Grace"/>), and so does one whose server is gone; a marked server's stand-in is
    /// made again when it's missing, stopped, on another image or near its certificate's end. Only containers labelled as
    /// Gitberth's stand-ins, named gitberth-neon-…, are ever touched.
    /// </summary>
    public async Task TidyAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var used = await ServersInUseAsync(ct);
            var listed = await docker.ContainerIdsAsync([$"label={HostScanHelper.Label}={HelperKind}"], ct);
            if (!listed.Ok)
            {
                logger.LogWarning("Docker didn't list the Neon stand-ins: {Why}", Words(listed));
                return;
            }
            var ids = listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            List<ContainerDetails> ours = ids.Count == 0 ? [] : await docker.InspectContainersAsync(ids, ct);
            foreach (var c in ours.Where(c => c.Labels.GetValueOrDefault(HostScanHelper.Label) == HelperKind && c.Name.StartsWith(NamePrefix, StringComparison.Ordinal)))
            {
                var server = c.Labels.GetValueOrDefault(ServerLabel);
                var serverThere = server is not null && (await docker.InspectContainersAsync([server], ct)).Count > 0;
                if (server is not null && serverThere && used.Contains(server)) continue;
                var made = Seconds(c.Labels.GetValueOrDefault(MadeLabel)) is long at ? DateTimeOffset.FromUnixTimeSeconds(at) : (DateTimeOffset?)null;
                if (serverThere && made is { } when && _time.GetUtcNow() - when < Grace) continue;
                var removed = await docker.RemoveAsync(c.Name, ct);
                if (removed.Ok)
                    logger.LogInformation("Removed {Container}: {Why}", c.Name, serverThere ? "no app's database goes through it any more" : $"its Postgres server {server} is gone");
                else logger.LogWarning("Removing {Container} failed: {Why}", c.Name, Words(removed));
            }
            foreach (var server in used)
            {
                try
                {
                    if ((await docker.InspectContainersAsync([server], ct)).Count == 0) continue;
                    await EnsureContainerAsync(server, ct);
                }
                catch (NeonStandInException ex)
                {
                    logger.LogWarning("The Neon stand-in for {Server} couldn't be made: {Why}", server, ex.Message);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // The servers a marked database is on; marks whose database is gone (or is no Postgres any more) are dropped.
    private async Task<HashSet<string>> ServersInUseAsync(CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (dbFactory is null) return used;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var marks = await db.Settings.Where(s => s.Key.StartsWith("databases.neon.")).ToListAsync(ct);
        if (marks.Count == 0) return used;
        var rows = await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Postgres).Select(d => new { d.Id, d.Server }).ToListAsync(ct);
        var serverOf = rows.ToDictionary(r => MarkKey(r.Id), r => r.Server, StringComparer.Ordinal);
        foreach (var mark in marks)
        {
            if (serverOf.TryGetValue(mark.Key, out var server)) used.Add(server);
            else db.Settings.Remove(mark);
        }
        await db.SaveChangesAsync(ct);
        return used;
    }

    private static long? Seconds(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}";

    // ---- From the command line ----

    /// <summary>
    /// dotnet Gitberth.dll --neon-standin-ensure &lt;server&gt; &lt;database&gt; &lt;role&gt; [pooled], in Gitberth's own container
    /// (docker exec): <see cref="EnsureAsync"/> as Gitberth runs it, with its data folder, its database and its Docker, and
    /// what it returns printed as JSON (the CA's certificate, never its key). For a test rig and for repairs by hand.
    /// </summary>
    public static async Task<int> EnsureFromCommandLineAsync(string server, string database, string role, bool pooled)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var options = GitberthOptions.FromConfiguration(config, AppContext.BaseDirectory);
        var cli = new DockerCli(options);
        var db = new PooledDbContextFactory<GitberthDb>(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={options.DbPath}").Options);
        var standIn = new NeonStandIn(cli, options, new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), new NeonCertificates(options),
            NullLogger<NeonStandIn>.Instance, db);
        try
        {
            var use = await standIn.EnsureAsync(server, database, role, pooled);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                container = use.Container,
                host = use.Host,
                pooledHost = use.PooledHost,
                apiHost = use.ApiHost,
                caPath = NeonStandInUse.CaPath,
                caPem = use.CaPem,
                variables = use.Variables.ToDictionary(v => v.Key, v => v.Value),
            }));
            return 0;
        }
        catch (NeonStandInException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
    }
}

/// <summary>
/// Keeps the Neon stand-ins as their databases need them (<see cref="NeonStandIn.TidyAsync"/>): a minute after Gitberth
/// starts (after an update, so each is made again on the new image), then every <see cref="Every"/>.
/// </summary>
public sealed class NeonStandInKeeper(NeonStandIn standIns, ILogger<NeonStandInKeeper> logger) : BackgroundService
{
    /// <summary>How long after Gitberth starts the first look comes (shorter in tests).</summary>
    internal TimeSpan FirstAfter { get; init; } = TimeSpan.FromMinutes(1);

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
                await standIns.TidyAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Looking after the Neon stand-ins failed");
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
