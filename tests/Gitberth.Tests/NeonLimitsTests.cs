using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Gitberth.Backup;
using Gitberth.Databases;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The stand-in's limits run alone, after the tests that run side by side: they measure what the process allocates, and
/// they go through the stand-in's one gate for /sql.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NeonAlone
{
    public const string Name = "Neon stand-in, alone";
}

/// <summary>
/// What a request can cost the stand-in, which runs in 512 MiB in front of every Neon-driver app on its server: nothing is
/// read before the client has signed in, nothing more than Neon's own limits is taken, a few /sql requests run at once, and
/// an answer is written from Postgres's bytes up to Neon's 10 MiB, never built whole first.
/// </summary>
[Collection(NeonAlone.Name)]
public sealed class NeonStandInLimitsTests
{
    private const int TenMiB = 10 * 1024 * 1024;

    // Counts what's read from it.
    private sealed class Watched(byte[] bytes) : MemoryStream(bytes)
    {
        public int Reads;

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref Reads);
            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }
    }

    private static string Url(FakePostgres postgres, string? password = null) =>
        $"postgresql://shop:{Uri.EscapeDataString(password ?? postgres.Password)}@db.postgres.neon.gitberth.internal/shop?sslmode=require";

    // A POST /sql as the driver sends it.
    private static DefaultHttpContext Post(string connectionString, Stream body, long? declared)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/sql";
        context.Request.Headers[NeonSql.ConnectionStringHeader] = connectionString;
        context.Request.Headers[NeonSql.ArrayModeHeader] = "true";
        context.Request.Headers[NeonSql.RawTextHeader] = "true";
        context.Request.Body = body;
        context.Request.ContentLength = declared;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static DefaultHttpContext Post(string connectionString, string json) =>
        Post(connectionString, new MemoryStream(Encoding.UTF8.GetBytes(json)), Encoding.UTF8.GetByteCount(json));

    private static (int Status, JsonElement Json) Answer(DefaultHttpContext context) =>
        (context.Response.StatusCode, JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray()).RootElement);

    private static NeonLogin Login(FakePostgres postgres) => NeonSql.Login(Url(postgres)).Login!;

    [Fact]
    public async Task A_client_that_doesnt_sign_in_never_gets_its_body_read()
    {
        await using var postgres = new FakePostgres();
        var body = new Watched(Encoding.UTF8.GetBytes("""{"query":"SELECT id, name FROM items"}"""));
        var context = Post(Url(postgres, "wrong"), body, body.Length);

        await NeonStandInServer.HandleAsync(context, postgres.Backend, NullLogger.Instance);

        var (status, json) = Answer(context);
        Assert.Equal((400, "28P01"), (status, json.GetProperty("code").GetString()));
        Assert.Equal(0, body.Reads);
    }

    [Fact]
    public async Task A_body_said_to_be_over_neons_10_MiB_is_refused_before_anything_is_read_or_signed_in()
    {
        await using var postgres = new FakePostgres();
        var body = new Watched(Encoding.UTF8.GetBytes("""{"query":"SELECT 1"}"""));
        var context = Post(Url(postgres), body, TenMiB + 1L);

        await NeonStandInServer.HandleAsync(context, postgres.Backend, NullLogger.Instance);

        var (status, json) = Answer(context);
        Assert.Equal((413, $"request is too large (max is {TenMiB} bytes)"), (status, json.GetProperty("message").GetString()));
        Assert.Equal(0, body.Reads);
        Assert.Empty(postgres.Startups);
    }

    [Fact]
    public async Task A_statement_with_more_parameters_than_postgres_takes_gets_neons_error_not_a_crash()
    {
        await using var postgres = new FakePostgres();
        var json = """{"query":"SELECT 1","params":[""" + string.Join(',', Enumerable.Repeat("1", 32_768)) + "]}";
        var context = Post(Url(postgres), json);

        await NeonStandInServer.HandleAsync(context, postgres.Backend, NullLogger.Instance);

        var (status, answer) = Answer(context);
        Assert.Equal((400, "54000"), (status, answer.GetProperty("code").GetString()));
        Assert.Equal("a statement takes 32767 parameters at most", answer.GetProperty("message").GetString());
        // One with as many as Postgres takes still runs.
        Assert.NotNull(NeonSql.Body(Encoding.UTF8.GetBytes("""{"query":"SELECT 1","params":[""" + string.Join(',', Enumerable.Repeat("1", 32_767)) + "]}")).Request);
    }

    [Fact]
    public void A_request_with_more_values_than_the_stand_in_takes_is_refused_before_any_is_made_a_string()
    {
        // Ten statements of 25,000 parameters each: each one Postgres takes, but 250,000 values in all.
        var statement = """{"query":"SELECT 1","params":[""" + string.Join(',', Enumerable.Repeat("1", 25_000)) + "]}";
        var json = """{"queries":[""" + string.Join(',', Enumerable.Repeat(statement, 10)) + "]}";

        var (request, problem, code) = NeonSql.Body(Encoding.UTF8.GetBytes(json));

        Assert.Null(request);
        Assert.Equal(($"the request has more than {NeonSql.MaxValues} values", "54000"), (problem, code));
    }

    [Fact]
    public async Task No_more_than_four_requests_are_read_run_and_answered_at_once()
    {
        await using var postgres = new FakePostgres();
        var contexts = Enumerable.Range(0, 6).Select(_ => Post(Url(postgres), """{"query":"SELECT hold"}""")).ToList();

        var all = contexts.Select(c => Task.Run(() => NeonStandInServer.HandleAsync(c, postgres.Backend, NullLogger.Instance))).ToList();
        await Eventually.UntilAsync(() => postgres.MostHeld >= NeonStandInServer.SqlAtOnce, "four queries under way");
        // The other two wait their turn: given time, none of them reaches Postgres.
        await Task.Delay(500);
        Assert.Equal(NeonStandInServer.SqlAtOnce, postgres.MostHeld);
        Assert.Equal(4, NeonStandInServer.SqlAtOnce);

        postgres.Release.SetResult();
        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(contexts, c => Assert.Equal(200, c.Response.StatusCode));
        Assert.Equal(NeonStandInServer.SqlAtOnce, NeonStandInServer.SqlGate.CurrentCount);
    }

    [Fact]
    public async Task A_large_answer_is_written_from_postgres_bytes_without_a_string_for_each_value()
    {
        // About 6 MiB of rows of twenty one-letter values: 1.2 million values.
        const int rows = 60_000;
        await using var postgres = new FakePostgres { Big = FakePostgres.Answer(20, rows, "x"u8.ToArray()) };
        var request = NeonSql.Body("""{"query":"SELECT big"}"""u8.ToArray()).Request!;
        // Once, for the code to be there before it's measured.
        await NeonSql.RunAsync(postgres.Backend, Login(postgres), NeonSql.Body("""{"query":"SELECT id, name FROM items"}"""u8.ToArray()).Request!,
            NeonSql.Options(n => n == NeonSql.ArrayModeHeader ? "true" : null).Options!, CancellationToken.None);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var answer = await NeonSql.RunAsync(postgres.Backend, Login(postgres), request, NeonSql.Options(n => n == NeonSql.ArrayModeHeader ? "true" : null).Options!,
            CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(200, answer.Status);
        var json = answer.Json;
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(rows, doc.RootElement.GetProperty("rows").GetArrayLength());
            Assert.Equal(rows, doc.RootElement.GetProperty("rowCount").GetInt32());
        }
        // Little more than the answer itself: never a .NET string for each value, nor the answer built twice.
        Assert.True(allocated < 2 * json.Length + 4 * 1024 * 1024, $"{allocated:N0} bytes allocated for an answer of {json.Length:N0}");
    }

    [Fact]
    public async Task An_answer_whose_json_passes_neons_10_MiB_stops_there_with_neons_error()
    {
        // About 3 MiB of rows whose every byte JSON writes as six (\u0001): 18 MiB of JSON if it were all made.
        var value = new byte[100];
        Array.Fill(value, (byte)1);
        await using var postgres = new FakePostgres { Big = FakePostgres.Answer(20, 1_500, value) };
        var request = NeonSql.Body("""{"query":"SELECT big"}"""u8.ToArray()).Request!;
        var options = NeonSql.Options(n => n == NeonSql.ArrayModeHeader ? "true" : null).Options!;
        await NeonSql.RunAsync(postgres.Backend, Login(postgres), NeonSql.Body("""{"query":"SELECT id, name FROM items"}"""u8.ToArray()).Request!, options, CancellationToken.None);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var answer = await NeonSql.RunAsync(postgres.Backend, Login(postgres), request, options, CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(507, answer.Status);
        using (var doc = JsonDocument.Parse(answer.Json))
            Assert.Equal($"response is too large (max is {TenMiB} bytes)", doc.RootElement.GetProperty("message").GetString());
        // It stopped at the limit: never the whole 18 MiB, nor a string for each value.
        Assert.True(allocated < TenMiB + 6 * 1024 * 1024, $"{allocated:N0} bytes allocated");
    }

    [Fact]
    public async Task On_5432_a_connection_past_the_limit_is_closed_at_once()
    {
        await using var postgres = new FakePostgres();
        using var authority = new NeonCertificates(new GitberthOptions { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-neonlim-" + Guid.NewGuid().ToString("N")[..8]) })
            .Authority();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var accepting = NeonStandInServer.AcceptAsync(listener, postgres.Backend, authority, NullLogger.Instance, 2, stop.Token);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clients = new List<TcpClient>();
        try
        {
            // Two take both places; they say nothing yet, and stay.
            for (var i = 0; i < 2; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                clients.Add(c);
            }
            // The third is taken after them (the listener takes them in turn), and closed at once: its read ends, with nothing.
            var third = new TcpClient();
            clients.Add(third);
            await third.ConnectAsync(IPAddress.Loopback, port);
            var read = third.GetStream().ReadAsync(new byte[1]).AsTask();
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Fail("the third connection was kept");
            }
            catch (IOException)
            {
                // Closed with a reset: as good as closed.
            }
            Assert.True(read.IsFaulted || read.Result == 0);
            // The first two are still open: nothing came from them, and nothing ended them.
            Assert.True(clients[0].Connected && clients[1].Connected);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            foreach (var c in clients) c.Dispose();
            try
            {
                await accepting.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public void Kestrel_takes_a_bounded_number_of_connections_and_websockets()
    {
        var k = new KestrelServerOptions();

        NeonStandInServer.Limit(k);

        Assert.Equal((512L, 256L, (long?)TenMiB, false),
            (k.Limits.MaxConcurrentConnections, k.Limits.MaxConcurrentUpgradedConnections, k.Limits.MaxRequestBodySize, k.AddServerHeader));
    }
}

/// <summary>The local CA vouches for the stand-ins' names alone, and comes back with Gitberth's data from a backup.</summary>
public sealed class NeonAuthorityLimitsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-neonca-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // A server certificate the CA signs for any names or addresses, as one with its key could make.
    private static X509Certificate2 Signed(X509Certificate2 authority, string? dns = null, IPAddress? address = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + (dns ?? address!.ToString())), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        if (dns is not null) san.AddDnsName(dns);
        if (address is not null) san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build(false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        var now = DateTimeOffset.UtcNow;
        return request.Create(authority, now.AddMinutes(-5), now.AddDays(30), RandomNumberGenerator.GetBytes(16).Select((b, i) => i == 0 ? (byte)(b & 0x7F) : b).ToArray());
    }

    private static (bool Ok, X509ChainStatusFlags Status) Trusted(X509Certificate2 authority, X509Certificate2 leaf)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(X509Certificate2.CreateFromPem(authority.ExportCertificatePem()));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        var ok = chain.Build(leaf);
        return (ok, chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status));
    }

    [Fact]
    public void The_ca_vouches_only_for_names_under_the_stand_ins_domain_and_for_no_address()
    {
        var certificates = new NeonCertificates(new GitberthOptions { DataDir = _dir });
        var authority = certificates.Authority();

        // Its key, taken, still can't make a certificate any app would take for another site or an address.
        using var stripe = Signed(authority, dns: "api.stripe.com");
        var (stripeOk, stripeStatus) = Trusted(authority, stripe);
        Assert.False(stripeOk);
        Assert.True(stripeStatus.HasFlag(X509ChainStatusFlags.HasNotPermittedNameConstraint), stripeStatus.ToString());
        using var address = Signed(authority, address: IPAddress.Parse("10.1.1.80"));
        Assert.False(Trusted(authority, address).Ok);
        using var address6 = Signed(authority, address: IPAddress.Parse("fd00::1"));
        Assert.False(Trusted(authority, address6).Ok);
        // The stand-ins' own names, and any under its domain, still are.
        var (pem, key, _) = certificates.Issue(NeonStandIn.NamesOf("postgres"));
        using var own = X509Certificate2.CreateFromPem(pem, key);
        Assert.Equal((true, X509ChainStatusFlags.NoError), Trusted(authority, own));
        using var other = Signed(authority, dns: "db.another-server.neon.gitberth.internal");
        Assert.True(Trusted(authority, other).Ok);

        // The constraint is marked critical, so a client that doesn't know it refuses the CA rather than ignore it.
        var constraint = Assert.Single(authority.Extensions.Cast<X509Extension>(), e => e.Oid?.Value == "2.5.29.30");
        Assert.True(constraint.Critical);
        // Ten years: as long as a private root usually lives; the stand-ins' own certificates are renewed long before.
        Assert.InRange(authority.NotAfter - authority.NotBefore, TimeSpan.FromDays(3650), TimeSpan.FromDays(3655));
    }

    [Fact]
    public async Task The_ca_is_saved_with_gitberths_data_and_a_restore_puts_the_same_one_back()
    {
        using var old = new BackupHost();
        old.Files("old-machine");
        var made = new NeonCertificates(old.Options);
        var pem = made.AuthorityPem();
        var key = File.ReadAllText(made.KeyFile);
        var service = old.Backup();
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), false), BackupHost.Passphrase);
        var file = new MemoryStream();
        await service.WriteAsync(service.Claim(ticket.Id)!, file, default);

        using var host = new BackupHost();
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file.ToArray()), default);
        await restore.StartAsync(BackupHost.Passphrase);
        await restore.PhaseOne;
        // The backup held it: staged with the rest of Gitberth's data.
        Assert.True(File.Exists(Path.Combine(host.Paths.Staged, "neon", "ca.key")), string.Join(" | ", restore.LogLines(0)));
        host.CloseDatabase();
        Assert.NotNull(RestoreBoot.SwapStaged(host.Options));

        // The same CA, never a new one: the apps' copies of its certificate still match.
        var back = new NeonCertificates(host.Options);
        Assert.Equal(pem, back.AuthorityPem());
        Assert.Equal(key, File.ReadAllText(back.KeyFile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(back.KeyFile));
    }
}
