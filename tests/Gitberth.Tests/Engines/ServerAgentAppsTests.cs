using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Workbench;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Gitberth's own app on a server, as its screens and services reach it through its agent: the keys from the database
/// (an app's own, for a container whose labels say it's that app's on that very server); the app in the Apps list and on
/// its page as itself, once, with its server's CPU and memory, never also one of the server's own containers (another
/// Gitberth's container of the same kind stays the server's); its terminal, Files and logs that last through its server,
/// never this host's Docker; and the owner's own containers there without any of it.
/// </summary>
public sealed class ServerAgentAppsTests : IAsyncLifetime
{
    private const string Lan = "10.1.1.80";
    private const string Other = "11111111-2222-3333-4444-555555555555";

    private readonly AppsRig _rig = new();
    private readonly AgentStandIn _agent = new();
    private string _install = "";
    private int _shopId;
    private string _data = "";

    public async Task InitializeAsync()
    {
        _rig.AgentClient = _agent.ClientFor;
        await _rig.AddServerAsync();
        _install = await InstallIds.GetAsync(_rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key), LanMac = "BC:24:11:DA:90:01",
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true });
        _shopId = await _rig.AddAsync(shop);
        // Its container there, running with its volume; another Gitberth's container; the owner's own.
        var guest = _rig.Proxmox.App(9001, "gb-shop", notes: ServerAgents.Notes(_shopId, "shop", _install));
        guest.Config["mp0"] = "local-lvm:vm-9001-disk-1,mp=/data,size=8G";
        _rig.Proxmox.App(9002, "gb-cart", notes: ServerAgents.Notes(_shopId, "cart", Other));
        _rig.Proxmox.App(101, "web", notes: EngineAppsTests.ShopNotes);
        _data = _agent.Mount("/data");
        await File.WriteAllTextAsync(Path.Combine(_data, "note.txt"), "hello\n");
    }

    public Task DisposeAsync()
    {
        _agent.Dispose();
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private IEngine Server => _rig.Engines.Get("pve-1")!;

    private async Task<IReadOnlyDictionary<string, string>> LabelsAsync(string name) =>
        (await Server.Api.ListContainersAsync()).Single(c => c.Name == name).Labels;

    // ---- The keys ----

    [Fact]
    public async Task An_agents_key_is_its_apps_own_for_a_container_of_that_app_on_that_very_server_and_read_again_when_asked()
    {
        var clock = new HeldClock();
        var keys = new AgentKeys(_rig.Db, _rig.Protector, clock);
        var shop = await LabelsAsync("gb-shop");

        Assert.Equal(_install, await keys.InstallIdAsync());
        Assert.Equal(AgentStandIn.Key, await keys.KeyAsync("pve-1", shop));
        // Not on another server, not another Gitberth's, not the owner's own, not an app that isn't there.
        Assert.Null(await keys.KeyAsync("pve-2", shop));
        Assert.Null(await keys.KeyAsync("pve-1", await LabelsAsync("gb-cart")));
        Assert.Null(await keys.KeyAsync("pve-1", await LabelsAsync("web")));
        Assert.Null(await keys.KeyAsync("pve-1", ServerNames.LabelsOf(new ServerAppRef(4040, "gone", _install))));

        // A key made again (the encryption keys lost): the one kept until it's read afresh, or a while has gone by.
        const string Made = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedAgentKey, _rig.Protector.Protect(Made)));
        Assert.Equal(AgentStandIn.Key, await keys.KeyAsync("pve-1", shop));
        Assert.Equal(Made, await keys.KeyAsync("pve-1", shop, fresh: true));
        // One that can't be read any more: no key.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedAgentKey, "not-a-protected-value"));
        Assert.Equal(Made, await keys.KeyAsync("pve-1", shop));
        clock.Advance(AgentKeys.Keep + TimeSpan.FromSeconds(1));
        Assert.Null(await keys.KeyAsync("pve-1", shop));

        // A Gitberth that has never deployed to a server has no install ID, and makes none to answer.
        using var bare = new AppsRig();
        var none = new AgentKeys(bare.Db, bare.Protector);
        Assert.Null(await none.InstallIdAsync());
        Assert.Null(await none.KeyAsync("pve-1", shop));
        await using (var db = bare.Db.CreateDbContext())
            Assert.False(await db.Settings.AnyAsync(s => s.Key == Gitberth.Services.SettingKeys.InstallId));
    }

    // ---- The catalogue ----

    [Fact]
    public async Task A_server_apps_container_is_that_app_once_with_its_servers_readings_and_another_gitberths_stays_the_servers_own()
    {
        // A home container under the app's name: never taken for it, nor listed under its key.
        _rig.Engine.AddLike("postgres", "gb-shop");
        await _rig.Store.AddPointsAsync([("pve-1~gb-shop", new Gitberth.Health.StatsPoint(DateTime.UtcNow.AddSeconds(-5), 12.5, 10, 20, 41_943_040))]);
        await _rig.Stats.RestoreAsync(default);
        await _rig.Stats.SampleEnginesAsync(default);

        var list = await _rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);

        var keys = list.Apps.Select(a => a.Key).ToList();
        Assert.Single(keys, k => k == "gb-shop");
        Assert.DoesNotContain("pve-1~gb-shop", keys);
        Assert.Contains("pve-1~gb-cart", keys);
        Assert.Contains("pve-1~web", keys);
        var shop = list.Apps.Single(a => a.Key == "gb-shop");
        var id = (await Server.Api.ListAllAsync()).Single(c => c.Name == "gb-shop").Id;
        Assert.Equal((_shopId, "Shop", "gb-shop", AppSource.Git, AppState.Running, id), (shop.AppId, shop.Title, shop.Container, shop.Source, shop.State, shop.ContainerId));
        Assert.Equal(new AppEngine("pve-1", "Rack", EngineKind.ProxmoxLxc, ProxmoxEngine.Capabilities | ProxmoxEngine.AgentCapabilities), shop.Engine);
        Assert.True(shop.OnServer);
        Assert.Equal(("apps/gb-shop", "pve-1~gb-shop"), (shop.Href, shop.ReadingsKey));
        Assert.Equal((41_943_040UL, 12.5), (shop.MemoryBytes, shop.CpuPercent));
        Assert.Equal("http://10.1.1.21:8080", Assert.Single(shop.Chips).Value);
        Assert.Equal("gitberth/shop:1a2b3c4", shop.Image);
        // Logs, a terminal and files: its agent's. The server's own containers have none of them.
        Assert.True(TerminalSessions.Offered(shop));
        foreach (var theirs in new[] { "pve-1~gb-cart", "pve-1~web" })
        {
            var other = list.Apps.Single(a => a.Key == theirs);
            Assert.Equal(ProxmoxEngine.Capabilities, other.Engine!.Can);
            Assert.False(TerminalSessions.Offered(other));
            Assert.False(other.OnServer);
        }
        // The lists that don't show the servers' own containers show the app all the same, from its server.
        Assert.Equal(AppState.Running, (await _rig.Catalog.ListAsync(Lan)).Apps.Single(a => a.Key == "gb-shop").State);

        // Its page: its row, its container inspected through its server, with what the server knows of it.
        var view = await _rig.Catalog.GetAsync("gb-shop", Lan, otherEngines: true);
        Assert.NotNull(view);
        Assert.Equal(_shopId, view.Row!.Id);
        Assert.Equal("/data", ContainerPorts.Str(Assert.Single(view.Inspect!["Mounts"]!.AsArray()), "Destination"));
        Assert.Equal("https://pve.test:8006/#v1:0:=lxc%2F9001", view.OnEngine!.ConsoleUrl);
        Assert.Contains(view.OnEngine.Facts, f => f is { Label: "VMID", Value: "9001" });
        Assert.Null(view.OnEngine.Problem);
        Assert.NotNull(view.Details);
        // Its container never shows as the server's own, nor under the server's key.
        Assert.Null(await _rig.Catalog.GetAsync("pve-1~gb-shop", Lan, otherEngines: true));
        Assert.NotNull(await _rig.Catalog.GetAsync("pve-1~gb-cart", Lan, otherEngines: true));
        // Nothing of it was asked of this host's Docker by its name.
        Assert.DoesNotContain(_rig.Engine.Requests, r => r.Contains("/containers/gb-shop/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_app_whose_server_cant_be_read_or_isnt_there_is_unknown_never_missing()
    {
        _rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? Proxmox.ProxmoxStandIn.Fail(System.Net.HttpStatusCode.Unauthorized, "authentication failure")
            : null;

        var shop = (await _rig.Catalog.ListAsync(Lan)).Apps.Single(a => a.Key == "gb-shop");

        Assert.Equal((AppState.Unknown, "Unknown", (string?)null), (shop.State, shop.StateText, shop.ContainerId));
        Assert.Equal(("pve-1", ProxmoxEngine.Capabilities), (shop.Engine!.Id, shop.Engine.Can));
        Assert.False(TerminalSessions.Offered(shop));
        var view = await _rig.Catalog.GetAsync("gb-shop", Lan, otherEngines: true);
        Assert.NotNull(view!.OnEngine!.Problem);

        // Its server gone from Settings › Engines: still its row, its server named by its ID.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Engines.ExecuteDeleteAsync();
        await _rig.Engines.LoadAsync();
        var gone = (await _rig.Catalog.ListAsync(Lan)).Apps.Single(a => a.Key == "gb-shop");
        Assert.Equal((AppState.Unknown, "pve-1", EngineCan.None), (gone.State, gone.Engine!.Name, gone.Engine.Can));
    }

    // ---- The terminal ----

    /// <summary>The page's end of the terminal's socket: what it types and says, and what it was sent.</summary>
    private sealed class Page : WebSocket
    {
        private readonly Channel<(WebSocketMessageType Type, byte[] Bytes)> _incoming = Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
        private readonly List<(WebSocketMessageType Type, string Text)> _sent = [];
        private WebSocketState _state = WebSocketState.Open;

        public List<(WebSocketMessageType Type, string Text)> Sent
        {
            get
            {
                lock (_sent) return [.. _sent];
            }
        }

        public void Type(string text) => _incoming.Writer.TryWrite((WebSocketMessageType.Binary, Encoding.UTF8.GetBytes(text)));
        public void Say(string json) => _incoming.Writer.TryWrite((WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json)));
        public void Close() => _incoming.Writer.TryWrite((WebSocketMessageType.Close, []));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            _state = _state == WebSocketState.CloseReceived ? WebSocketState.Closed : WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var (type, bytes) = await _incoming.Reader.ReadAsync(ct);
            if (type == WebSocketMessageType.Close)
            {
                _state = _state == WebSocketState.CloseSent ? WebSocketState.Closed : WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "closed");
            }
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, type, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
        {
            lock (_sent) _sent.Add((messageType, Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_server_apps_terminal_opens_through_its_server_as_root_and_never_through_this_hosts_docker()
    {
        // bash, as the probe finds it; then a shell that says back what's typed.
        _agent.Run = (c, stdin, stdout, _) =>
        {
            if (c.Cmd is ["/bin/sh", "-c", TerminalSessions.ShellProbe])
            {
                stdout.Write("/bin/bash\n"u8);
                return 0;
            }
            var one = new byte[1];
            while (stdin.Read(one) > 0) stdout.Write(one);
            return 0;
        };
        var tickets = new WorkbenchTickets();
        var terminals = new TerminalSessions(_rig.Engines, _rig.Catalog, tickets, _rig.Activity, NullLogger<TerminalSessions>.Instance);
        var issued = await terminals.IssueAsync("gb-shop", null, root: true, 80, 24, "admin");
        Assert.Null(issued.Problem);
        var ticket = tickets.Take(issued.Ticket, TicketKind.Terminal, "admin")!;
        Assert.Equal(("gb-shop", "pve-1"), (ticket.Container, ((TerminalDetails)ticket.Details).EngineId));

        var page = new Page();
        var run = terminals.RunAsync(page, ticket, "10.1.1.50", CancellationToken.None);
        page.Type("hi");
        await Eventually.UntilAsync(() => string.Concat(page.Sent.Where(m => m.Type == WebSocketMessageType.Binary).Select(m => m.Text)).Contains("hi", StringComparison.Ordinal),
            "what was typed to come back");
        page.Say("""{"type":"resize","cols":120,"rows":40}""");
        await Eventually.UntilAsync(() => ((Agent.ScriptedProcess)_agent.Launcher.Processes[^1]).Sizes.Contains((40, 120)), "the resize to reach the shell");
        page.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        var shell = _agent.Launcher.Started.Single(c => c.Tty);
        Assert.Equal(["/bin/bash"], shell.Cmd);
        Assert.Equal("0", shell.User);
        Assert.DoesNotContain(_rig.Engine.Requests, r => r.Contains("/exec", StringComparison.Ordinal));
        // Its Activity says it, under the app's own name.
        await using (var db = _rig.Db.CreateDbContext())
            Assert.Contains(await db.Activity.Where(a => a.AppId == _shopId).Select(a => a.Text).ToListAsync(), t => t.StartsWith("Terminal opened by admin from 10.1.1.50: /bin/bash, as root.", StringComparison.Ordinal));

        // A ticket of a server that isn't in Settings › Engines any more: said, and nothing opened.
        var stale = ticket with { Details = (TerminalDetails)ticket.Details with { EngineId = "pve-9" } };
        var refused = new Page();
        await terminals.RunAsync(refused, stale, null, CancellationToken.None);
        Assert.Equal("Shop runs on a server that isn't in Settings › Engines any more, so it has no terminal now.",
            (string?)System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(refused.Sent).Text)!["message"]);
    }

    [Fact]
    public async Task A_server_apps_terminal_reaches_its_own_container_when_another_on_its_server_has_its_name()
    {
        // Another Gitberth's app of the same name there: the server's list numbers both (gb-shop-9001, gb-shop-9003).
        _rig.Proxmox.App(9003, "gb-shop", notes: ServerAgents.Notes(_shopId, "shop", Other));
        _agent.Run = (c, stdin, stdout, _) =>
        {
            if (c.Cmd is ["/bin/sh", "-c", TerminalSessions.ShellProbe])
            {
                stdout.Write("/bin/sh\n"u8);
                return 0;
            }
            var one = new byte[1];
            while (stdin.Read(one) > 0) stdout.Write(one);
            return 0;
        };
        var tickets = new WorkbenchTickets();
        var terminals = new TerminalSessions(_rig.Engines, _rig.Catalog, tickets, _rig.Activity, NullLogger<TerminalSessions>.Instance);
        var issued = await terminals.IssueAsync("gb-shop", null, root: false, 80, 24, "admin");
        Assert.Null(issued.Problem);
        var ticket = tickets.Take(issued.Ticket, TicketKind.Terminal, "admin")!;
        // The ticket names the container as its app does, for the audit log and its Activity.
        Assert.Equal("gb-shop", ticket.Container);

        var page = new Page();
        var run = terminals.RunAsync(page, ticket, null, CancellationToken.None);
        page.Type("hi");
        bool Echoed() => string.Concat(page.Sent.Where(m => m.Type == WebSocketMessageType.Binary).Select(m => m.Text)).Contains("hi", StringComparison.Ordinal);
        await Eventually.UntilAsync(() => Echoed() || run.IsCompleted || page.Sent.Any(m => m.Type == WebSocketMessageType.Text), "what was typed to come back");
        Assert.DoesNotContain(page.Sent, m => m.Type == WebSocketMessageType.Text);
        Assert.False(run.IsFaulted, run.Exception?.ToString());
        Assert.True(Echoed());
        page.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["/bin/sh"], _agent.Launcher.Started.Single(c => c.Tty).Cmd);
    }

    // ---- Files ----

    [Fact]
    public async Task A_server_apps_files_are_its_agents_to_give_as_root_with_the_helpers_own_words()
    {
        await using var files = new AppFiles(_rig.Engines, new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance), _rig.Options,
            NullLogger<AppFiles>.Instance);
        var mount = Assert.Single(AppFiles.MountsOf(await Server.Api.InspectContainerAsync("gb-shop"), null, "pve-1"));
        Assert.Equal(new FileMount("local-lvm:vm-9001-disk-1", "local-lvm:vm-9001-disk-1", "/data", false, "pve-1"), mount);
        var of = new FilesOf("Shop", _shopId, "gb-shop", mount);

        var listed = await files.ListAsync("gb-shop", mount, "");
        Assert.Null(listed.Problem);
        Assert.Equal("note.txt", Assert.Single(listed.Entries).Name);
        Assert.Equal(("hello\n", (string?)null), await files.ReadTextAsync("gb-shop", mount, "note.txt"));
        Assert.True((await files.WriteAsync(of, "", "new.txt", new MemoryStream("made"u8.ToArray()))).Ok);
        Assert.Equal("made", await File.ReadAllTextAsync(Path.Combine(_data, "new.txt")));
        Assert.True((await files.MakeFolderAsync(of, "", "sub")).Ok);
        Assert.True((await files.RenameAsync(of, "", "new.txt", "renamed.txt")).Ok);
        Assert.True((await files.DeleteAsync(of, "", "renamed.txt")).Ok);
        Assert.Equal(["sub", "note.txt"], (await files.ListAsync("gb-shop", mount, "")).Entries.Select(e => e.Name));
        using (var tarball = new MemoryStream())
        {
            Assert.Null(await files.DownloadAsync(of, "", folder: true, tarball));
            tarball.Position = 0;
            using var gzip = new GZipStream(tarball, CompressionMode.Decompress);
            using var reader = new System.Formats.Tar.TarReader(gzip);
            var names = new List<string>();
            while (reader.GetNextEntry() is { } entry) names.Add(entry.Name);
            Assert.Contains("./note.txt", names);
        }
        // The helper scripts' own words for what went wrong.
        Assert.Equal("nope isn't there any more: the folder was changed meanwhile.", (await files.ListAsync("gb-shop", mount, "nope")).Problem);
        Assert.Equal("sub is a folder there: a file can't take its place.", (await files.WriteAsync(of, "", "sub", new MemoryStream("x"u8.ToArray()))).Message);
        Assert.Equal("There's something called sub there already.", (await files.MakeFolderAsync(of, "", "sub")).Message);

        // Each one the agent's own files command in the app's container, as root: reads read-only, changes read-write.
        var commands = _agent.Launcher.Started.Select(c => (c.User, string.Join(' ', c.Cmd.Take(5)))).ToList();
        Assert.All(commands, c => Assert.Equal("0", c.User));
        Assert.Contains(("0", "/.gitberth/gitberth-agent files list /data ro"), commands);
        Assert.Contains(("0", "/.gitberth/gitberth-agent files write /data rw"), commands);
        Assert.Contains(("0", "/.gitberth/gitberth-agent files delete /data rw"), commands);
        // No helper on this host: its Docker was never asked to make one, nor to run anything.
        Assert.DoesNotContain(_rig.Engine.Requests, r => r.Contains("/containers/create", StringComparison.Ordinal) || r.Contains("/exec", StringComparison.Ordinal));

        // A mount on a server that isn't in Settings › Engines any more: said, nothing run.
        var started = _agent.Launcher.Started.Count;
        Assert.Equal("Gitberth couldn't open /data: the server its app runs on isn't in Settings › Engines any more.",
            (await files.ListAsync("gb-shop", mount with { EngineId = "pve-9" }, "")).Problem);
        Assert.Equal(started, _agent.Launcher.Started.Count);
    }

    // ---- The logs that last ----

    [Fact]
    public async Task A_server_apps_logs_are_kept_through_its_server_under_its_own_key_and_the_owners_containers_arent_followed()
    {
        _agent.Wrote("ready", DateTime.UtcNow.AddSeconds(-2));
        var settings = new LogSettings(_rig.Settings);
        var collector = new LogCollector(_rig.Engines, new Gitberth.Logs.LogStore(_rig.Options), settings,
            new LogShipper(settings, _rig.Http, NullLogger<LogShipper>.Instance), NullLogger<LogCollector>.Instance);
        var id = (await Server.Api.ListAllAsync()).Single(c => c.Name == "gb-shop").Id;

        await collector.LookAsync(CancellationToken.None);

        var queued = new List<PendingLine>();
        await Eventually.UntilAsync(() =>
        {
            queued.AddRange(Queued(collector));
            return queued.Any(l => l.Text == "ready");
        }, "the server app's line to be kept");
        var ready = queued.Single(l => l.Text == "ready");
        Assert.Equal(("app:shop", "shop", id), (ready.Source.Key, ready.Source.App, ready.ContainerId));
        // Its first line: the marker of where its kept output starts (it's older than the hour read back).
        Assert.Contains(queued, l => l is { Stream: LogStreamKind.Marker, Source.Key: "app:shop" } && l.ContainerId == id);
        // Only Gitberth's own app's container there: the owner's own and another Gitberth's are never followed.
        Assert.Single(_agent.Addresses.Distinct());
        Assert.DoesNotContain(queued, l => l.Source.Key.Contains("web", StringComparison.Ordinal) || l.Source.Key.Contains("cart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_container_that_has_started_without_its_address_yet_is_waited_for_quietly_and_followed_once_it_has_one()
    {
        _agent.Wrote("ready", DateTime.UtcNow.AddSeconds(-2));
        var settings = new LogSettings(_rig.Settings);
        var logger = new ListLogger<LogCollector>();
        var collector = new LogCollector(_rig.Engines, new Gitberth.Logs.LogStore(_rig.Options), settings,
            new LogShipper(settings, _rig.Http, NullLogger<LogShipper>.Instance), logger);
        // It has just started: Proxmox doesn't have its address on the LAN yet.
        var address = _rig.Proxmox.Guests[9001].Address;
        _rig.Proxmox.Guests[9001].Address = null;

        await collector.LookAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => !Followers(collector), "the first try to end");

        // Nothing said while it starts, and it's looked at again at the next look (not in five minutes).
        Assert.DoesNotContain(logger.Lines, l => l.Level >= LogLevel.Information);
        _rig.Proxmox.Guests[9001].Address = address;
        await collector.LookAsync(CancellationToken.None);
        var queued = new List<PendingLine>();
        await Eventually.UntilAsync(() =>
        {
            queued.AddRange(Queued(collector));
            return queued.Any(l => l.Text == "ready");
        }, "the server app's line to be kept once it has its address");
        Assert.DoesNotContain(logger.Lines, l => l.Level >= LogLevel.Information);
    }

    // Whether the collector follows any container now.
    private static bool Followers(LogCollector collector) =>
        ((System.Collections.ICollection)typeof(LogCollector).GetField("_followers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(collector)!).Count > 0;

    /// <summary>A logger that keeps what it's told.</summary>
    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines) return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }

    private static List<PendingLine> Queued(LogCollector collector)
    {
        var field = typeof(LogCollector).GetField("_queue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var reader = ((Channel<PendingLine>)field.GetValue(collector)!).Reader;
        var list = new List<PendingLine>();
        while (reader.TryRead(out var line)) list.Add(line);
        return list;
    }

    [Fact]
    public void A_server_containers_lines_go_by_its_apps_slug_and_its_history_finds_them()
    {
        var labels = ServerNames.LabelsOf(new ServerAppRef(_shopId, "shop", _install));
        Assert.Equal(new LogSource("app:shop", "shop", "gb-shop"), LogSources.For("gb-shop", labels));
        var row = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1" };
        Assert.Equal(["app:shop", "ctr:gb-shop"], LogSources.KeysFor(row, "gb-shop", labels));
        // Without its slug: the container itself, never another app's by its number.
        labels.Remove(ServerNames.SlugLabel);
        Assert.Equal(new LogSource("ctr:gb-shop", "gb-shop", "gb-shop"), LogSources.For("gb-shop", labels));
    }
}
