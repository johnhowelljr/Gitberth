using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>The stand-in's names, as Neon's driver and @vercel/postgres read a connection string's host.</summary>
public sealed class NeonStandInNamesTests
{
    // What the driver (0.8.1 to 1.2.2) makes of a host for its HTTP queries: host.replace(/^[^.]+\./, "api.").
    private static string DriverApiHost(string host) => Regex.Replace(host, @"^[^.]+\.", "api.");

    [Fact]
    public void A_server_has_three_names_the_driver_reaches_and_one_container()
    {
        Assert.Equal("gitberth-neon-postgres", NeonStandIn.ContainerFor("postgres"));
        Assert.Equal(["db.postgres.neon.gitberth.internal", "db-pooler.postgres.neon.gitberth.internal", "api.postgres.neon.gitberth.internal"],
            NeonStandIn.NamesOf("postgres"));
        // neon() over HTTP goes to api.<the rest>, from the direct name and from the pooled one alike.
        Assert.Equal(NeonStandIn.ApiHostOf("postgres"), DriverApiHost(NeonStandIn.HostOf("postgres")));
        Assert.Equal(NeonStandIn.ApiHostOf("postgres"), DriverApiHost(NeonStandIn.PooledHostOf("postgres")));
        // @vercel/postgres: sql and createPool take only "-pooler." strings, createClient only the others.
        Assert.True(NeonStandIn.IsPooled($"postgres://shop:pw@{NeonStandIn.PooledHostOf("postgres")}:5432/shop"));
        Assert.False(NeonStandIn.IsPooled($"postgres://shop:pw@{NeonStandIn.HostOf("postgres")}:5432/shop"));
        Assert.True(NeonStandIn.IsPooled("ep-cool-darkness-123456-pooler.us-east-2.aws.neon.tech"));
        Assert.False(NeonStandIn.IsPooled(null));
    }

    [Theory]
    [InlineData("postgres", "postgres")]
    [InlineData("postgres-2", "postgres-2")]
    [InlineData("db1", "db1")]
    public void A_server_whose_name_is_a_dns_label_keeps_it(string server, string label) => Assert.Equal(label, NeonStandIn.LabelOf(server));

    [Fact]
    public void A_server_whose_name_isnt_a_dns_label_gets_one_of_its_own_that_no_other_server_shares()
    {
        var underscore = NeonStandIn.LabelOf("my_pg");
        var hyphen = NeonStandIn.LabelOf("my-pg");
        Assert.Matches("^my-pg-[0-9a-f]{6}$", underscore);
        Assert.Equal("my-pg", hyphen);
        Assert.NotEqual(underscore, hyphen);
        Assert.NotEqual(NeonStandIn.LabelOf("Postgres"), NeonStandIn.LabelOf("postgres"));
        Assert.Matches("^pg-[0-9a-f]{6}$", NeonStandIn.LabelOf("___"));
        var longName = NeonStandIn.LabelOf(new string('a', 70));
        Assert.True(longName.Length <= 47, longName);
        Assert.All(NeonStandIn.NamesOf("my_pg.1"), n => Assert.Matches("^[a-z0-9-]+(\\.[a-z0-9-]+)+$", n));
    }
}

/// <summary>The local CA in /data/neon and the certificates it signs.</summary>
public sealed class NeonCertificatesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-neon-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private NeonCertificates Make() => new(new GitberthOptions { DataDir = _dir });

    [Fact]
    public void The_ca_is_made_once_in_the_data_folder_and_its_key_is_gitberths_alone()
    {
        var made = Make();
        var ca = made.Authority();

        Assert.True(File.Exists(Path.Combine(_dir, "neon", "ca.crt")));
        Assert.True(File.Exists(Path.Combine(_dir, "neon", "ca.key")));
        Assert.Contains("CN=Gitberth local CA for Neon stand-ins", ca.Subject, StringComparison.Ordinal);
        Assert.True(ca.HasPrivateKey);
        var basic = Assert.Single(ca.Extensions.OfType<X509BasicConstraintsExtension>());
        Assert.True(basic.CertificateAuthority && basic.Critical);
        Assert.True(Assert.Single(ca.Extensions.OfType<X509KeyUsageExtension>()).KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign));
        Assert.InRange(ca.NotAfter - ca.NotBefore, TimeSpan.FromDays(3650), TimeSpan.FromDays(3655));
        using (var key = ca.GetECDsaPublicKey()) Assert.Equal(256, key?.KeySize);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "neon", "ca.key")));
        // What an app is given: the certificate, never the key.
        var pem = made.AuthorityPem();
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", pem, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", pem, StringComparison.Ordinal);

        // Kept: the next start of Gitberth (another instance) uses the same CA, and doesn't make another.
        var written = File.ReadAllText(Path.Combine(_dir, "neon", "ca.key"));
        var again = Make();
        Assert.Equal(ca.Thumbprint, again.Authority().Thumbprint);
        Assert.Equal(pem, again.AuthorityPem());
        Assert.Equal(written, File.ReadAllText(Path.Combine(_dir, "neon", "ca.key")));
    }

    [Fact]
    public void A_stand_ins_certificate_names_its_three_hosts_and_chains_to_the_ca_alone()
    {
        var certificates = Make();
        var names = NeonStandIn.NamesOf("postgres");
        var (certificatePem, keyPem, notAfter) = certificates.Issue(names);

        using var leaf = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        Assert.True(leaf.HasPrivateKey);
        Assert.Equal("CN=db.postgres.neon.gitberth.internal", leaf.Subject);
        var san = Assert.Single(leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>());
        Assert.Equal(names, san.EnumerateDnsNames().ToList());
        Assert.False(Assert.Single(leaf.Extensions.OfType<X509BasicConstraintsExtension>()).CertificateAuthority);
        Assert.Contains(Assert.Single(leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()).EnhancedKeyUsages.Cast<Oid>(), o => o.Value == "1.3.6.1.5.5.7.3.1");
        Assert.InRange(leaf.NotAfter.ToUniversalTime() - DateTime.UtcNow, TimeSpan.FromDays(729), TimeSpan.FromDays(731));
        Assert.Equal(notAfter, new DateTimeOffset(leaf.NotAfter.ToUniversalTime()));
        foreach (var name in names) Assert.True(leaf.MatchesHostname(name), name);
        Assert.False(leaf.MatchesHostname("db.other.neon.gitberth.internal"));
        // Trusted through the CA alone, as Node trusts it with NODE_EXTRA_CA_CERTS.
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(X509Certificate2.CreateFromPem(certificates.AuthorityPem()));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.True(chain.Build(leaf), string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));
        // Each certificate has a key of its own, and never the CA's.
        var (_, otherKey, _) = certificates.Issue(names);
        Assert.NotEqual(keyPem, otherKey);
        Assert.NotEqual(File.ReadAllText(certificates.KeyFile), keyPem);
    }
}

/// <summary>
/// The Docker engine as the stand-in's tests need it, behind the docker CLI's arguments: Gitberth's own container and
/// image, Postgres servers on networks, the stand-ins docker run makes (from their own arguments), start, rm and ps.
/// </summary>
internal sealed class StandInDocker
{
    public const string OwnImage = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public Dictionary<string, JsonObject> Containers { get; } = new(StringComparer.Ordinal);
    public List<IReadOnlyList<string>> Commands { get; } = [];
    public List<(IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Environment)> Runs { get; } = [];

    /// <summary>The environment each command was given (by its place in <see cref="Commands"/>): a docker exec's values.</summary>
    public Dictionary<int, IReadOnlyDictionary<string, string>?> Environments { get; } = [];

    /// <summary>A command's answer before anything else's, when it gives one (a run Docker refuses, say).</summary>
    public Func<IReadOnlyList<string>, ProcessResult?>? Answers { get; set; }

    public StandInDocker() => Containers["postgres"] = Server("postgres");

    public static JsonObject Server(string name, string network = "gitberth", string image = "postgres:18") => new()
    {
        ["Id"] = "id-" + name,
        ["Name"] = "/" + name,
        ["Image"] = "sha256:" + new string('b', 64),
        ["Config"] = new JsonObject
        {
            ["Image"] = image,
            ["Env"] = new JsonArray("POSTGRES_PASSWORD=serverpass"),
            ["Labels"] = new JsonObject(),
            ["ExposedPorts"] = new JsonObject { ["5432/tcp"] = new JsonObject() },
        },
        ["State"] = new JsonObject { ["Status"] = "running", ["Running"] = true },
        ["HostConfig"] = new JsonObject { ["NetworkMode"] = network },
        ["NetworkSettings"] = new JsonObject
        {
            ["Networks"] = new JsonObject { [network] = new JsonObject { ["Aliases"] = new JsonArray(name, "0123456789ab"), ["IPAddress"] = "172.18.0.5" } },
        },
    };

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
    {
        lock (this)
        {
            Commands.Add(a);
            Environments[Commands.Count - 1] = options?.Environment;
            if (Answers?.Invoke(a) is { } answer) return Task.FromResult(answer);
            return Task.FromResult(Answer(a, options));
        }
    }

    private static ProcessResult Ok(string output = "") => new(0, output, "");

    private ProcessResult Answer(IReadOnlyList<string> args, ProcessOptions? options)
    {
        var a = args.ToArray();
        switch (a)
        {
            case ["container", "inspect", "--format", "{{.Image}}", "gitberth"]:
                return Ok(OwnImage + "\n");
            case ["container", "inspect", .. var names]:
                // By name or by ID, as Docker takes either.
                var found = names.Select(n => Containers.TryGetValue(n, out var byName) ? byName : Containers.Values.FirstOrDefault(c => c["Id"]!.GetValue<string>() == n))
                    .OfType<JsonObject>().Select(c => c.ToJsonString()).ToList();
                return new ProcessResult(found.Count == names.Length ? 0 : 1, "[" + string.Join(",", found) + "]", found.Count == names.Length ? "" : "Error: No such container");
            case ["image", "inspect", "--format", _, _]:
                return Ok("""{"/data":{}}""");
            case ["info", ..]:
                return Ok("json-file\n");
            case ["run", ..]:
                Runs.Add((a, options?.Environment));
                var made = Made(a);
                Containers[Value(a, "--name")!] = made;
                return Ok("id\n");
            case ["start", var name]:
                Containers[name]["State"]!["Running"] = true;
                return Ok();
            case ["rm", "-f", var gone]:
                Containers.Remove(gone);
                return Ok();
            case ["ps", "-aq", "--filter", var filter]:
                // label=key=value, or label=key for any value.
                var parts = filter["label=".Length..].Split('=', 2);
                var (key, value) = (parts[0], parts.Length > 1 ? parts[1] : null);
                return Ok(string.Join('\n', Containers.Values.Where(c => c["Config"]!["Labels"]![key]?.GetValue<string>() is { } v && (value is null || v == value))
                    .Select(c => c["Id"]!.GetValue<string>())));
            default:
                return new ProcessResult(1, "", "unknown command " + string.Join(' ', a));
        }
    }

    // The container a docker run makes, as inspect then shows it.
    private static JsonObject Made(IReadOnlyList<string> a)
    {
        var labels = new JsonObject();
        var aliases = new JsonArray();
        for (var i = 0; i < a.Count - 1; i++)
        {
            if (a[i] == "--label") labels[a[i + 1].Split('=', 2)[0]] = a[i + 1].Split('=', 2)[1];
            if (a[i] == "--network-alias") aliases.Add(a[i + 1]);
        }
        // The image follows --entrypoint's value, or (a run without one) ends the command.
        var image = a.ToList().IndexOf("--entrypoint") is var at and >= 0 ? a[at + 2] : a[^1];
        return new JsonObject
        {
            ["Id"] = "id-" + Guid.NewGuid().ToString("N")[..8],
            ["Name"] = "/" + Value(a, "--name"),
            ["Image"] = image,
            ["Created"] = DateTime.UtcNow.ToString("o"),
            ["Config"] = new JsonObject { ["Image"] = image, ["Labels"] = labels, ["User"] = Value(a, "--user") },
            ["State"] = new JsonObject { ["Status"] = "running", ["Running"] = true, ["ExitCode"] = 0 },
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = Value(a, "--network") },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { [Value(a, "--network")!] = new JsonObject { ["Aliases"] = aliases } } },
        };
    }

    private static string? Value(IReadOnlyList<string> a, string flag) => a.ToList().IndexOf(flag) is var i and >= 0 ? a[i + 1] : null;

    /// <summary>How many commands so far match.</summary>
    public int Count(Func<IReadOnlyList<string>, bool> match)
    {
        lock (this) return Commands.Count(match);
    }

    /// <summary>A stand-in's label, as Docker has it now.</summary>
    public string? Label(string container, string label) => Containers[container]["Config"]!["Labels"]![label]?.GetValue<string>();

    /// <summary>Sets a stand-in's label, as if it had been made another way (an older image, an older certificate).</summary>
    public void SetLabel(string container, string label, string value) => Containers[container]["Config"]!["Labels"]![label] = value;
}

/// <summary>Making, finding and tidying the stand-ins, and what a database's URL becomes through one.</summary>
public sealed class NeonStandInServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-neonsvc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitberthOptions _options;
    private readonly Factory _db;
    private readonly StandInDocker _docker = new();
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly HeldTime _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly LogLines<NeonStandIn> _log = new();
    private readonly NeonStandIn _standIn;
    private readonly int _shopId;

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private sealed class HeldTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public NeonStandInServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new GitberthOptions { DataDir = _dir, OwnContainer = "gitberth" };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            db.Apps.Add(shop);
            db.SaveChanges();
            _shopId = shop.Id;
        }
        _standIn = Make(_options);
    }

    private NeonStandIn Make(GitberthOptions options)
    {
        var cli = new DockerCli(options) { Runner = _docker.RunAsync };
        return new NeonStandIn(cli, options, new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), new NeonCertificates(options, _time), _log, _db, _time);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<int> AddDatabaseAsync(string server = "postgres", string name = "shop")
    {
        await using var db = _db.CreateDbContext();
        var row = new ManagedDatabase
        {
            AppId = _shopId, Kind = DatabaseKind.Postgres, Server = server, Name = name, Role = name, Variable = "DATABASE_URL",
            ProtectedPassword = _protector.Protect("Pw4" + name),
        };
        db.ManagedDatabases.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<string?> MarkAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == NeonStandIn.MarkKey(id)))?.Value;
    }

    private const string Container = "gitberth-neon-postgres";

    [Fact]
    public async Task A_database_copied_for_neons_driver_gets_its_servers_stand_in_made_as_gitberths_helper()
    {
        var id = await AddDatabaseAsync();

        var use = await _standIn.EnsureAsync("postgres", "shop", "shop");

        // What the move's database step gets back.
        Assert.Equal(("postgres", "shop", "shop", Container), (use.Server, use.Database, use.Role, use.Container));
        Assert.Equal(("db.postgres.neon.gitberth.internal", "db-pooler.postgres.neon.gitberth.internal", "api.postgres.neon.gitberth.internal"),
            (use.Host, use.PooledHost, use.ApiHost));
        Assert.Equal([new KeyValuePair<string, string>("NODE_EXTRA_CA_CERTS", "/etc/gitberth/neon-ca.pem")], use.Variables);
        Assert.Equal(new Workbench.ConfigFileInput("/etc/gitberth/neon-ca.pem", use.CaPem, false, "0644", null), use.CaFile);
        Assert.Null(Workbench.ConfigFiles.PathProblem(use.CaFile.Path));
        Assert.Equal(File.ReadAllText(Path.Combine(_dir, "neon", "ca.crt")), use.CaPem);
        Assert.Equal("postgres://shop:p%40ss%20w%2Frd@db.postgres.neon.gitberth.internal:5432/shop", use.Url("p@ss w/rd"));
        Assert.Equal("postgres://shop:pw@db-pooler.postgres.neon.gitberth.internal:5432/shop", use.Url("pw", pooled: true));
        Assert.Equal(use.PooledHost, use.HostLike("postgres://u:p@ep-x-pooler.us-east-2.aws.neon.tech/neondb?sslmode=require"));
        Assert.Equal(use.Host, use.HostLike("ep-x.us-east-2.aws.neon.tech"));

        // The container: exactly this docker run, Gitberth's own image by its ID, its certificate and key in docker's
        // environment only (named on the command line, never written there).
        var (args, environment) = Assert.Single(_docker.Runs);
        var until = _docker.Label(Container, NeonStandIn.UntilLabel)!;
        Assert.Equal(
        [
            "run", "-d", "--name", Container,
            "--label", "gitberth.helper=neon", "--label", "gitberth.neon-server=postgres", "--label", "gitberth.neon-backend=postgres:5432",
            "--label", $"gitberth.neon-image={StandInDocker.OwnImage}", "--label", $"gitberth.neon-until={until}",
            "--label", $"gitberth.neon-made={_time.Now.ToUnixTimeSeconds()}",
            "--restart", "unless-stopped", "--pull", "never",
            "--network", "gitberth",
            "--network-alias", "db.postgres.neon.gitberth.internal", "--network-alias", "db-pooler.postgres.neon.gitberth.internal",
            "--network-alias", "api.postgres.neon.gitberth.internal",
            "--user", "65534:65534", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--sysctl", "net.ipv4.ip_unprivileged_port_start=0", "--memory", "512m", "--cpus", Docker.HelperCpus.Of(1), "--pids-limit", "256",
            "--tmpfs", "/tmp:size=16m", "--tmpfs", "/data:size=1m",
            "-e", "GITBERTH_NEON_BACKEND=postgres:5432", "-e", "GITBERTH_NEON_CERT", "-e", "GITBERTH_NEON_KEY",
            "-e", "ASPNETCORE_HTTP_PORTS=", "-e", "ASPNETCORE_URLS=", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0", "-e", "DOTNET_gcServer=0",
            "--log-opt", "max-size=10m", "--log-opt", "max-file=3",
            "--entrypoint", "dotnet", StandInDocker.OwnImage, "Gitberth.dll", "--neon-standin",
        ], args);
        // Nothing published on the host.
        Assert.DoesNotContain(args, a => a is "-p" or "--publish" or "-P" or "--publish-all");
        Assert.InRange(DateTimeOffset.FromUnixTimeSeconds(long.Parse(until, System.Globalization.CultureInfo.InvariantCulture)) - _time.Now,
            TimeSpan.FromDays(729), TimeSpan.FromDays(731));
        using var certificate = X509Certificate2.CreateFromPem(environment!["GITBERTH_NEON_CERT"], environment["GITBERTH_NEON_KEY"]);
        Assert.Equal(NeonStandIn.NamesOf("postgres"), Assert.Single(certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()).EnumerateDnsNames().ToList());
        // The CA's key never goes into the stand-in.
        var caKey = File.ReadAllText(Path.Combine(_dir, "neon", "ca.key"));
        Assert.NotEqual(caKey, environment["GITBERTH_NEON_KEY"]);
        Assert.DoesNotContain(_docker.Commands, c => c.Any(a => a.Contains("PRIVATE KEY", StringComparison.Ordinal)));
        Assert.DoesNotContain(environment.Values, v => v.Contains(caKey.Trim(), StringComparison.Ordinal));

        // The database goes through it from now on; its own variable is the stand-in's URL at every deploy.
        Assert.Equal("direct", await MarkAsync(id));
        await using (var db = _db.CreateDbContext())
            Assert.Equal("db.postgres.neon.gitberth.internal", await _standIn.HostForAsync(await db.ManagedDatabases.SingleAsync(d => d.Id == id)));
        Assert.Contains(_log.All, l => l.Contains("Made gitberth-neon-postgres, the Neon stand-in for postgres (postgres:5432)", StringComparison.Ordinal));
        Assert.Equal(NeonStandIn.What, HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = NeonStandIn.HelperKind }));
    }

    [Fact]
    public async Task Asked_again_the_stand_in_that_is_right_stays_and_one_that_stopped_is_started()
    {
        var id = await AddDatabaseAsync();
        var first = await _standIn.EnsureAsync("postgres", "shop", "shop");
        var made = _docker.Containers[Container]["Id"]!.GetValue<string>();

        var again = await _standIn.EnsureAsync("postgres", "shop", "shop", pooled: true);
        Assert.Single(_docker.Runs);
        Assert.Equal(made, _docker.Containers[Container]["Id"]!.GetValue<string>());
        Assert.Equal(first.CaPem, again.CaPem);
        // The database's own variable now takes the pooled-looking name.
        Assert.Equal("pooled", await MarkAsync(id));

        _docker.Containers[Container]["State"]!["Running"] = false;
        await _standIn.EnsureAsync("postgres", "shop", "shop");
        Assert.Contains(_docker.Commands, c => c is ["start", Container]);
        Assert.Single(_docker.Runs);
    }

    [Fact]
    public async Task A_stand_in_on_an_older_image_another_server_address_or_near_its_certificates_end_is_made_again()
    {
        await AddDatabaseAsync();
        await _standIn.EnsureAsync("postgres", "shop", "shop");

        // Gitberth was updated: its image is another one.
        _docker.SetLabel(Container, NeonStandIn.ImageLabel, "sha256:" + new string('c', 64));
        _docker.Containers[Container]["Image"] = "sha256:" + new string('c', 64);
        await _standIn.EnsureAsync("postgres", "shop", "shop");
        Assert.Equal(2, _docker.Runs.Count);
        Assert.Contains(_docker.Commands, c => c is ["rm", "-f", Container]);

        // Its certificate ends within 60 days.
        _time.Now += TimeSpan.FromDays(700);
        await _standIn.EnsureAsync("postgres", "shop", "shop");
        Assert.Equal(3, _docker.Runs.Count);

        // The server answers under an alias of its own now.
        _docker.Containers["postgres"]["NetworkSettings"]!["Networks"]!["gitberth"]!["Aliases"] = new JsonArray("postgres", "pg-main");
        await _standIn.EnsureAsync("postgres", "shop", "shop");
        Assert.Equal(4, _docker.Runs.Count);
        Assert.Equal("pg-main:5432", _docker.Label(Container, NeonStandIn.BackendLabel));
    }

    [Fact]
    public async Task What_isnt_gitberths_stand_in_or_cant_be_one_is_said_and_left_alone()
    {
        // A container of someone else's by that name: never removed.
        _docker.Containers[Container] = StandInDocker.Server(Container);
        var taken = await Assert.ThrowsAsync<NeonStandInException>(() => _standIn.EnsureAsync("postgres", "shop", "shop"));
        Assert.Equal("There's a container called gitberth-neon-postgres that isn't Gitberth's Neon stand-in: Gitberth leaves it alone.", taken.Message);
        Assert.DoesNotContain(_docker.Commands, c => c is ["rm", ..]);
        _docker.Containers.Remove(Container);

        Assert.Equal("There's no Postgres server called nowhere.", (await Assert.ThrowsAsync<NeonStandInException>(() => _standIn.EnsureAsync("nowhere", "shop", "shop"))).Message);
        _docker.Containers["redis"] = StandInDocker.Server("redis", image: "redis:8");
        Assert.Equal("redis isn't a Postgres server.", (await Assert.ThrowsAsync<NeonStandInException>(() => _standIn.EnsureAsync("redis", "shop", "shop"))).Message);
        _docker.Containers["lonely"] = StandInDocker.Server("lonely", network: "bridge");
        Assert.Equal("lonely isn't on Gitberth's network (gitberth), so its stand-in couldn't reach it.",
            (await Assert.ThrowsAsync<NeonStandInException>(() => _standIn.EnsureAsync("lonely", "shop", "shop"))).Message);

        // Docker refuses the run: what it made goes, and the reason is said.
        _docker.Answers = a => a is ["run", ..] ? new ProcessResult(125, "", "docker: Error response from daemon: Conflict.\nRun 'docker run --help' for more information") : null;
        Assert.Equal("gitberth-neon-postgres couldn't be made (docker: Error response from daemon: Conflict).",
            (await Assert.ThrowsAsync<NeonStandInException>(() => _standIn.EnsureAsync("postgres", "shop", "shop"))).Message);
        Assert.Contains(_docker.Commands, c => c is ["rm", "-f", Container]);
        _docker.Answers = null;

        // Outside a container there's no image of Gitberth's own to run.
        var outside = Make(new GitberthOptions { DataDir = _dir });
        Assert.Equal("The Neon stand-in runs Gitberth's own image, and Gitberth isn't running in a container here.",
            (await Assert.ThrowsAsync<NeonStandInException>(() => outside.EnsureAsync("postgres", "shop", "shop"))).Message);
    }

    [Fact]
    public async Task A_database_through_the_stand_in_gets_its_url_at_every_deploy_and_one_that_isnt_keeps_the_servers()
    {
        var through = await AddDatabaseAsync(name: "shop");
        var plain = await AddDatabaseAsync(name: "blog");
        var engine = TestEngines.Home(cli: new DockerCli(_options) { Runner = _docker.RunAsync });
        var settings = new SettingsService(_db, _protector);
        var servers = new DatabaseServers(engine, settings, _options, NullLogger<DatabaseServers>.Instance);
        var service = new DatabaseService(_db, engine, _protector, servers, _options, NullLogger<DatabaseService>.Instance, neon: _standIn);
        await settings.SetAsync(NeonStandIn.MarkKey(through), "pooled");

        var values = (await service.ValuesAsync(_shopId)).ToDictionary(v => v.Value.Contains("/shop", StringComparison.Ordinal) ? "shop" : "blog", v => v.Value);
        Assert.Equal("postgres://shop:Pw4shop@db-pooler.postgres.neon.gitberth.internal:5432/shop", values["shop"]);
        Assert.Equal("postgres://blog:Pw4blog@postgres:5432/blog", values["blog"]);
        Assert.Equal(values["shop"], await service.ConnectionStringAsync(_shopId, through));

        await settings.SetAsync(NeonStandIn.MarkKey(through), "direct");
        Assert.Equal("postgres://shop:Pw4shop@db.postgres.neon.gitberth.internal:5432/shop", await service.ConnectionStringAsync(_shopId, through));
        Assert.Equal("postgres://blog:Pw4blog@postgres:5432/blog", await service.ConnectionStringAsync(_shopId, plain));
    }

    [Fact]
    public async Task A_database_taken_off_its_app_no_longer_goes_through_the_stand_in()
    {
        var host = new PostgresHost();
        var engine = TestEngines.Home(cli: new DockerCli(_options) { Runner = host.RunAsync });
        var settings = new SettingsService(_db, _protector);
        var service = new DatabaseService(_db, engine, _protector, new DatabaseServers(engine, settings, _options, NullLogger<DatabaseServers>.Instance), _options,
            NullLogger<DatabaseService>.Instance, neon: _standIn);
        var added = await service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        Assert.True(added.Ok, added.Message);
        var id = added.DatabaseId!.Value;
        await settings.SetAsync(NeonStandIn.MarkKey(id), "direct");
        Assert.Contains("@db.postgres.neon.gitberth.internal:5432/", await service.ConnectionStringAsync(_shopId, id), StringComparison.Ordinal);

        var removed = await service.RemoveAsync(_shopId, id, deleteData: false);

        Assert.True(removed.Ok, removed.Message);
        Assert.Null(await MarkAsync(id));
    }

    [Fact]
    public async Task The_keeper_removes_only_its_own_stand_ins_that_no_database_goes_through_and_makes_again_one_that_a_database_needs()
    {
        var shop = await AddDatabaseAsync();
        await _standIn.EnsureAsync("postgres", "shop", "shop");
        // A second server, whose database went: its stand-in, made two hours ago.
        _docker.Containers["analytics"] = StandInDocker.Server("analytics");
        var gone = await AddDatabaseAsync(server: "analytics", name: "stats");
        await _standIn.EnsureAsync("analytics", "stats", "stats");
        await using (var db = _db.CreateDbContext())
        {
            db.ManagedDatabases.Remove(await db.ManagedDatabases.SingleAsync(d => d.Id == gone));
            await db.SaveChangesAsync();
        }
        // A third one made a minute ago, whose database isn't marked yet: kept a while.
        _docker.Containers["fresh"] = StandInDocker.Server("fresh");
        _time.Now += TimeSpan.FromHours(2);
        await _standIn.EnsureAsync("fresh", "early", "early");
        _time.Now += TimeSpan.FromMinutes(1);
        // Someone else's container with a name like a stand-in's, and no label of Gitberth's.
        _docker.Containers["gitberth-neon-mine"] = StandInDocker.Server("gitberth-neon-mine");

        await _standIn.TidyAsync();

        Assert.False(_docker.Containers.ContainsKey("gitberth-neon-analytics"));
        Assert.True(_docker.Containers.ContainsKey(Container));
        Assert.True(_docker.Containers.ContainsKey("gitberth-neon-fresh"));
        Assert.True(_docker.Containers.ContainsKey("gitberth-neon-mine"));
        Assert.DoesNotContain(_docker.Commands, c => c is ["rm", "-f", "gitberth-neon-mine" or Container or "gitberth-neon-fresh"]);
        Assert.Null(await MarkAsync(gone));
        Assert.Equal("direct", await MarkAsync(shop));
        Assert.Contains(_log.All, l => l.Contains("Removed gitberth-neon-analytics: no app's database goes through it any more", StringComparison.Ordinal));

        // Past its grace, the unmarked one goes too; a stand-in a database needs that someone removed is made again.
        _time.Now += TimeSpan.FromHours(1);
        _docker.Containers.Remove(Container);
        var runs = _docker.Runs.Count;
        await _standIn.TidyAsync();
        Assert.False(_docker.Containers.ContainsKey("gitberth-neon-fresh"));
        Assert.True(_docker.Containers.ContainsKey(Container));
        Assert.Equal(runs + 1, _docker.Runs.Count);

        // Its server gone, the stand-in goes with it at once.
        _docker.Containers.Remove("postgres");
        await _standIn.TidyAsync();
        Assert.False(_docker.Containers.ContainsKey(Container));
        Assert.Contains(_log.All, l => l.Contains("Removed gitberth-neon-postgres: its Postgres server postgres is gone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_keeper_looks_soon_after_start_and_then_on_its_own_pace()
    {
        var keeper = new NeonStandInKeeper(_standIn, NullLogger<NeonStandInKeeper>.Instance) { FirstAfter = TimeSpan.Zero, Every = TimeSpan.FromMilliseconds(20) };
        await keeper.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => _docker.Count(c => c is ["ps", ..]) >= 2, "the keeper's second look");
        await keeper.StopAsync(CancellationToken.None);
    }
}
