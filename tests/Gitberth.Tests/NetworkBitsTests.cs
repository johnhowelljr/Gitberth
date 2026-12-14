using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The network's smaller pieces where the other tests leave them: a Custom port without its address, a format's name, an
/// Internal port's address, an app's own Redis, the health URL check, the port notes' audit without the app, the name
/// check when Docker or DNS can't say, the host scan without its image or its file, the tunnel's routes that can't be
/// read, the host-port words, live changes Docker or the journal refuse, the address book of every container, a new
/// body on the host's network, and the settings' mounts, health check, network and GPUs as Docker has them.
/// </summary>
public sealed class NetworkBitsTests
{
    /// <summary>What a service logged, by its message.</summary>
    private sealed class Lines<T> : ILogger<T>
    {
        private readonly List<string> _lines = [];

        public bool Has(string text)
        {
            lock (_lines) return _lines.Any(l => l.Contains(text, StringComparison.Ordinal));
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }

    /// <summary>The "health" client's answers.</summary>
    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private static GitberthOptions Options(bool inContainer = false, string? own = null) =>
        new() { DataDir = Path.GetTempPath(), RunningInContainer = inContainer, OwnContainer = own };

    [Fact]
    public void Words_and_addresses_the_pages_never_needed_until_now()
    {
        // A Custom port without its own address is published on every address of the host.
        var sample = DockerFixtures.Inspect("sample-index");
        var lan = Assert.Single(ContainerPorts.Rules(sample));
        Assert.Equal(new NewBinding(80, "tcp", "", 9100), Assert.Single(CloneSpec.Bindings(sample, [lan with { Access = PortAccess.Custom, HostIp = null }], "")));
        // An Internal port isn't published anywhere.
        Assert.Null(ContainerPorts.BindAddress(PortAccess.Internal, "10.1.1.80"));
        Assert.Equal(["mysql", "mongosh", "redis-cli"], new[] { ConnectionFormat.Mysql, ConnectionFormat.Mongosh, ConnectionFormat.RedisCli }.Select(ConnectionDetails.Name));

        // An app's own Redis is made and removed with the app's databases: never recreated on its own.
        var redis = (JsonObject)JsonNode.Parse("""
            {"Id":"abc","Name":"/gb-shop_redis","Config":{"Image":"redis:8","Labels":{"gitberth.app":"shop","gitberth.database":"redis","gitberth.managed":"true"}},
             "HostConfig":{"NetworkMode":"gitberth"},"State":{"Running":true}}
            """)!;
        var verdict = RecreateRules.LiveVerdict("gb-shop_redis", redis, new RecreateContext(new EngineVersion("29.0.0", "1.52"), null, [], new JsonArray(), ""));
        Assert.Equal(new RecreateVerdict(RecreateKind.DeployTemporary, "This is an app's own Redis: Gitberth makes it, and removes it, with its app's databases."), verdict);

        // The host-port words for SSH, Docker's API, a program on the host and a saved port.
        HostPortCheck Held(HostPortUser kind, string who, HostPortState state = HostPortState.Listening) =>
            new(22, "tcp", new HostPortUse(22, "tcp", "", kind, who, null, null, state), (32768, 60999));
        Assert.Equal(["SSH on the host.", "Docker's API on the host.", "A program on the host listens there."],
            new[] { Held(HostPortUser.Reserved, HostPortMap.Ssh), Held(HostPortUser.Reserved, HostPortMap.DockerApi), Held(HostPortUser.HostProgram, HostPortMap.HostProgram) }
                .Select(c => c.FieldText));
        Assert.Equal("orb, saved but not live yet", Held(HostPortUser.App, "orb", HostPortState.Saved).Holder);
        // With every port above it taken, the suggestion is the container's own port; with none spare from there, none.
        HostPortUse[] top = [new(65535, "tcp", "", HostPortUser.Container, "edge", null, 80, HostPortState.Published)];
        Assert.Equal(65535, HostPortMap.Suggest(top, (32768, 60999), 65535, "tcp", null, []));
        Assert.Null(HostPortMap.Spare(top, (32768, 60999), 65535, []));
    }

    [Fact]
    public async Task The_health_url_check_says_what_answered_and_what_didnt()
    {
        var probe = new HealthProbe(new Answering(r => r.RequestUri!.AbsolutePath switch
        {
            "/health" => new HttpResponseMessage(HttpStatusCode.OK),
            "/moved" => new HttpResponseMessage(HttpStatusCode.Found),
            "/broken" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => throw new HttpRequestException("Connection refused (orb:80)"),
        }));
        Assert.Null(await probe.CheckAsync("orb", 80, "health", default));
        Assert.Null(await probe.CheckAsync("orb", 80, "/moved", default));
        Assert.Equal("http://orb:80/broken answered HTTP 503", await probe.CheckAsync("orb", 80, "/broken", default));
        Assert.Equal("http://orb:80/gone didn't answer (Connection refused (orb:80))", await probe.CheckAsync("orb", 80, "/gone", default));
    }

    [Fact]
    public async Task Noted_ports_are_saved_and_recorded_even_when_the_app_they_belong_to_cant_be_read()
    {
        using var rig = new AppsRig();
        using var audit = new AuditLog();
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{db.Model.FindEntityType(typeof(AppDefinition))!.GetTableName()}\" RENAME TO AppsGone");
        var notes = new ContainerPortNotes(rig.Db, audit);

        await notes.SaveAsync("gb-orb", [(9229, "TCP")]);

        Assert.Equal([(9229, "tcp")], (await notes.ListAsync("gb-orb")).Select(n => (n.Port, n.Protocol)));
        var entry = Assert.Single(audit.Entries, e => e.Action == "app.ports.noted");
        Assert.Equal(("Changed the ports noted for gb-orb: noted 9229/tcp.", null, null), (entry.Summary, entry.AppId, entry.AppName));
    }

    [Fact]
    public async Task The_name_check_cant_tell_when_docker_or_dns_cant_say_and_a_connect_that_doesnt_finish_is_no()
    {
        var engine = new FakeEngine(new FakeClock());
        engine.Add(DockerFixtures.Inspect("gitberth"));
        // On gitberth with Gitberth, under a name nobody's DNS knows, and one that's an address.
        foreach (var (name, id) in new[] { ("gb-nope.invalid", new string('e', 64)), ("127.0.0.1", new string('d', 64)) })
        {
            var box = DockerFixtures.Inspect("postgres");
            box["Name"] = "/" + name;
            box["Id"] = id;
            engine.Add(box);
        }
        var options = Options(inContainer: true, own: "gitberth");

        Assert.Null(await new NameCheck(TestEngines.Home(recreate: engine), options).AnswersAsync("gb-nope.invalid", 5432, default));

        // A connect the other side never answers: the listener's queue is full, so its SYN goes unanswered.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(0);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await Eventually.UntilAsync(listener.Pending, "the first connection waits to be accepted");
        Assert.False(await new NameCheck(TestEngines.Home(recreate: engine), options) { ConnectWait = TimeSpan.FromMilliseconds(300) }.AnswersAsync("127.0.0.1", port, default));

        // Docker not answering is "can't tell" too.
        engine.Fail = (call, _) => call == "inspect" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Null(await new NameCheck(TestEngines.Home(recreate: engine), options).AnswersAsync("gb-nope.invalid", 5432, default));
    }

    [Fact]
    public async Task A_host_scan_without_gitberths_image_says_so_and_a_refresh_that_fails_is_only_logged()
    {
        var broken = false;
        var cli = new DockerCli(Options())
        {
            Runner = (_, _, _) => broken ? throw new InvalidOperationException("The engine went away.") : Task.FromResult(new ProcessResult(1, "", "Error: No such container")),
        };
        var log = new Lines<HostScanner>();
        var scanner = new HostScanner(TestEngines.Home(cli: cli), Options(inContainer: true), log) { InContainer = true, ReadFile = _ => null, KeptFor = TimeSpan.Zero };

        var scan = await scanner.GetAsync();
        Assert.Equal("Gitberth couldn't find its own container's image", scan.Error);

        // Out of date at once: the next look answers with it and reads again in the background, which fails.
        broken = true;
        Assert.Same(scan, await scanner.LatestAsync());
        await Eventually.UntilAsync(() => log.Has("Couldn't read the host's network again"), "the failed refresh is logged");

        // A /proc file that isn't there reads as nothing.
        Assert.Null(new HostScanner(TestEngines.Home(cli: cli), Options(), log).ReadFile(Path.Combine(Path.GetTempPath(), "no-such-folder-" + Guid.NewGuid().ToString("N"), "mountinfo")));
    }

    [Fact]
    public async Task A_tunnel_whose_routes_cant_be_read_leaves_the_host_ports_and_a_changes_routes_as_gitberths_own()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        const string account = "0123456789abcdef0123456789abcdef", tunnel = "11111111-2222-4333-8444-555555555555";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{account}}","t":"{{tunnel}}","s":"c2VjcmV0"}"""));
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        // Something other than Cloudflare's own refusal: the map and a change's check both go on without the tunnel's rules.
        page.Http.Answer = _ => throw new InvalidOperationException("The proxy refused the request.");

        Assert.Empty(await page.Services.GetRequiredService<IHostPortChecks>().TunnelRoutesAsync(3000, default));
        var view = await page.Services.GetRequiredService<HostPortMap>().GetViewAsync();
        Assert.DoesNotContain(view.Uses, u => u.Kind == HostPortUser.Route);
    }

    [Fact]
    public async Task A_live_change_is_refused_when_its_check_docker_or_the_update_fails_and_done_when_only_its_record_does()
    {
        using var rig = new AppsRig();
        var engine = new FakeEngine(new FakeClock());
        engine.Add(DockerFixtures.Inspect("postgres"));
        var target = new ContainerSettings { Resources = new ResourceSetting(null, null, null, null, null, null, 256) };
        HashSet<SettingField> pids = [SettingField.PidsLimit];

        var unchecked_ = new ContainerUpdater(TestEngines.Home(recreate: engine), new ContainerLocks(), new Lazy<PortChanger>(() => throw new InvalidOperationException("The journal is locked.")),
            rig.Activity, NullLogger<ContainerUpdater>.Instance);
        var refused = await unchecked_.ApplyAsync("postgres", target, pids);
        Assert.Equal((false, "Couldn't check postgres before changing it (The journal is locked.)."), (refused.Ok, refused.Message));

        var updater = new ContainerUpdater(TestEngines.Home(recreate: engine), new ContainerLocks(), new Lazy<PortChanger>(() => throw new InvalidOperationException("unused")), rig.Activity,
            NullLogger<ContainerUpdater>.Instance);
        engine.Fail = (call, _) => call == "inspect" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Couldn't read postgres from Docker (context deadline exceeded).", (await updater.ApplyToAsync("postgres", target, pids)).Message);
        engine.Fail = (call, _) => call == "update" ? new EngineException(500, "cannot update a stopped container") : null;
        Assert.Equal("Docker didn't change postgres's process limit: cannot update a stopped container", (await updater.ApplyToAsync("postgres", target, pids)).Message);

        // Done, though Activity can't take its line.
        engine.Fail = null;
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{db.Model.FindEntityType(typeof(ActivityEntry))!.GetTableName()}\"");
        var done = await updater.ApplyToAsync("postgres", target, pids);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(256, ContainerSettingsJson.Read((await engine.InspectContainerAsync("postgres", default))!, null).Resources.PidsLimit);

        // Only the live fields come to its words; any other is named as it is.
        var words = typeof(ContainerUpdater).GetMethod("Words", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Equal("Image and process limit", words.Invoke(null, [new HashSet<SettingField> { SettingField.PidsLimit, SettingField.Image }]));
    }

    [Fact]
    public async Task The_address_book_reads_every_container_and_app_at_once_and_a_paused_apps_own_address_says_so()
    {
        using var rig = new AppsRig();
        var list = await rig.Book.LoadAsync("10.1.1.80");
        Assert.NotNull(list.For("postgres"));
        Assert.Null(list.For("nothing-here"));
        Assert.Contains(3000, list.For(rig.OrbId)!.Addresses.Where(a => a.Kind == AddressKind.Lan).Select(a => a.HostPort));

        var orb = (await rig.Apps.GetAsync(rig.OrbId))!;
        var paused = new NetworkContainer(new string('a', 64), "gb-orb", "gitberth/orb:1", "sha256:1", "paused", "Up 2 hours (Paused)", "nginx",
            new Dictionary<string, string>(), [], "gitberth", [new NetworkEndpoint(LanAddresses.Network, "10.1.1.230", null, [], [], 0)]);
        var own = Assert.Single(AddressBook.ForApp(orb, paused, NetworkPortConfig.None, "10.1.1.80", domainsOn: false).Addresses, a => a.Kind == AddressKind.OwnLan);
        Assert.Equal(("http://10.1.1.230:80", false, "Paused"), (own.Text, own.Live, own.Note));
    }

    [Fact]
    public void Settings_read_and_written_the_way_docker_has_them()
    {
        // A new container on the host's network has no endpoints and publishes nothing.
        var body = ContainerSettingsJson.NewBody(new ContainerSettings { Image = "nginx:1.27", NetworkMode = "host", Ports = [new PortRule(80, "tcp", PortAccess.Lan, 8080)] },
            [new NetworkJoin("gitberth", ["web"])], "", gatewayPriority: true);
        Assert.Equal("host", (string)body["HostConfig"]!["NetworkMode"]!);
        Assert.Empty(body["NetworkingConfig"]!["EndpointsConfig"]!.AsObject());
        Assert.Empty(body["HostConfig"]!["PortBindings"]!.AsObject());

        // A health check the same as the image's, Docker's zeros aside, is the image's.
        var inspect = DockerFixtures.Inspect("postgres");
        inspect["Config"]!["Healthcheck"] = JsonNode.Parse("""{"Test":["CMD","pg_isready"],"Interval":0,"Retries":3}""");
        var image = new JsonObject { ["Config"] = new JsonObject { ["Healthcheck"] = JsonNode.Parse("""{"Test":["CMD","pg_isready"],"Retries":3}""") } };
        Assert.Equal(new HealthSetting(), ContainerSettingsJson.Read(inspect, image).Health);

        // An anonymous volume given by its path alone, a bind and a tmpfs written as --mount.
        var anonymous = new string('f', 64);
        var host = (JsonObject)JsonNode.Parse("""
            {"Binds":["/data"],"Mounts":[{"Type":"bind","Source":"/srv/conf","Target":"/etc/app","ReadOnly":true},
             {"Type":"tmpfs","Target":"/cache","TmpfsOptions":{"SizeBytes":67108864}}]}
            """)!;
        var made = new JsonArray(new JsonObject { ["Type"] = "volume", ["Name"] = anonymous, ["Destination"] = "/data", ["RW"] = false });
        Assert.Equal(
        [
            new MountSetting(MountKind.Volume, anonymous, "/data", ReadOnly: true),
            new MountSetting(MountKind.Bind, "/srv/conf", "/etc/app", ReadOnly: true),
            new MountSetting(MountKind.Tmpfs, "", "/cache", TmpfsBytes: 67108864),
        ], ContainerSettingsJson.MountsOf(host, made));

        // A tmpfs that was a --mount stays one: its size changes there, and goes with nothing left of its options.
        var write = new JsonObject { ["HostConfig"] = host.DeepClone() };
        ContainerSettingsJson.Write(write, new ContainerSettings { Mounts = [new MountSetting(MountKind.Tmpfs, "", "/cache", TmpfsBytes: 1024)] }, new HashSet<SettingField> { SettingField.Mounts });
        Assert.Equal(1024, (long)write["HostConfig"]!["Mounts"]![0]!["TmpfsOptions"]!["SizeBytes"]!);
        ContainerSettingsJson.Write(write, new ContainerSettings { Mounts = [new MountSetting(MountKind.Tmpfs, "", "/cache")] }, new HashSet<SettingField> { SettingField.Mounts });
        Assert.Null(write["HostConfig"]!["Mounts"]![0]!["TmpfsOptions"]);

        // A network named outright, and a count of GPUs.
        var moved = new JsonObject { ["HostConfig"] = new JsonObject { ["NetworkMode"] = "bridge" } };
        ContainerSettingsJson.Write(moved, new ContainerSettings { NetworkMode = "media", Gpus = "2" }, new HashSet<SettingField> { SettingField.NetworkMode, SettingField.Gpus });
        Assert.Equal("media", (string)moved["HostConfig"]!["NetworkMode"]!);
        Assert.Equal(["media"], moved["NetworkingConfig"]!["EndpointsConfig"]!.AsObject().Select(e => e.Key));
        Assert.Equal(2, (long)moved["HostConfig"]!["DeviceRequests"]![0]!["Count"]!);
    }

    [Fact]
    public async Task A_network_gets_a_name_docker_takes_and_never_one_of_its_own()
    {
        using var rig = new AppsRig();
        Assert.Equal("A network's name has letters, digits, -, _ and ., and starts with a letter or digit.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Network.CreateNetworkAsync("-media"))).Message);
        Assert.Equal("host is one of Docker's or Gitberth's own networks.", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Network.CreateNetworkAsync(" host "))).Message);
    }
}
