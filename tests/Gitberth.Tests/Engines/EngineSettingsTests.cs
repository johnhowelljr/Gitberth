using System.Net;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Settings › Engines' Proxmox servers over a stand-in server, on a database migrated as Gitberth migrates its own: the
/// registry reading the Engines rows (an engine per server, kept while its row stays the same), and the settings service:
/// a server added in two steps, saved only once its picks are checked there, changed, tested and removed, each change in
/// the audit log and never its secret.
/// </summary>
public sealed class EngineSettingsTests : IDisposable
{
    private const string Certificate = "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99";

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly ProxmoxStandIn _server = new();
    private readonly AuditLog _audit = new();
    private readonly EngineRegistry _registry;
    private readonly EngineSettings _settings;
    private readonly List<string> _certificatesRead = [];

    public EngineSettingsTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        // Every migration, the Engines table's among them, as Gitberth runs them at start.
        using (var db = _db.CreateDbContext()) db.Database.Migrate();
        _registry = new EngineRegistry(Home(), _db, _protector) { Handler = _ => _server };
        _settings = new EngineSettings(_db, _protector, _registry, _audit)
        {
            Handler = _ => _server,
            ReadCertificate = (address, _) =>
            {
                _certificatesRead.Add(address);
                return Task.FromResult(new ProxmoxCertificate(Certificate, "CN=pve.test", "CN=Proxmox Virtual Environment", new DateTime(2027, 12, 18, 10, 38, 19, DateTimeKind.Utc)));
            },
        };
    }

    public void Dispose()
    {
        _registry.Dispose();
        _connection.Dispose();
    }

    private static HomeEngine Home()
    {
        var api = new DockerApi("unix:///var/run/docker.sock", new HttpClientHandler());
        return new HomeEngine(api, new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }), new DockerEngine(api));
    }

    private static EngineInput Input(string? id = null, string name = "Rack", string address = "pve.test", string secret = ProxmoxStandIn.Secret,
        string node = "pve", string templates = "local", string disks = "local-lvm", string bridge = "vmbr0", int from = 9000, int to = 9099) =>
        new(id, name, address, ProxmoxStandIn.TokenId, secret, ProxmoxStandIn.Fingerprint, node, templates, disks, bridge, from, to);

    private EngineDefinition Row(string id)
    {
        using var db = _db.CreateDbContext();
        return db.Engines.AsNoTracking().Single(e => e.Id == id);
    }

    [Fact]
    public async Task Adding_starts_with_the_certificate_the_address_shows()
    {
        var read = await _settings.ReadCertificateAsync(" https://pve.test/ ");

        Assert.True(read.Ok);
        Assert.Equal("pve.test:8006", read.Address);
        Assert.Equal(Certificate, read.Certificate?.Fingerprint);
        Assert.StartsWith("pve.test:8006 shows a certificate with this fingerprint.", read.Message);
        Assert.Equal(["pve.test:8006"], _certificatesRead);

        var wrong = await _settings.ReadCertificateAsync("not an address");
        Assert.False(wrong.Ok);
        Assert.Null(wrong.Address);
        Assert.Equal("Give the server's address, such as proxmox.lan or proxmox.lan:8443.", wrong.Message);
    }

    [Fact]
    public async Task A_certificate_that_cant_be_read_says_why()
    {
        var settings = new EngineSettings(_db, _protector, _registry, _audit)
        {
            ReadCertificate = (address, _) => Task.FromException<ProxmoxCertificate>(new EngineException(0, $"Couldn't read the certificate of {address}: Connection refused")),
        };

        var read = await settings.ReadCertificateAsync("pve.test:8443");

        Assert.False(read.Ok);
        Assert.Equal("pve.test:8443", read.Address);
        Assert.Null(read.Certificate);
        Assert.Equal("Couldn't read the certificate of pve.test:8443: Connection refused", read.Message);
    }

    [Fact]
    public async Task The_second_step_checks_the_token_and_offers_each_nodes_storages_and_bridges()
    {
        _server.Storages.Add(new() { ["storage"] = "old", ["type"] = "dir", ["content"] = "vztmpl,rootdir", ["active"] = 0, ["enabled"] = 1 });
        _server.Nodes.Add(new() { ["node"] = "away", ["status"] = "offline", ["maxcpu"] = 8, ["maxmem"] = 1L });

        var check = await _settings.CheckAsync(Input());

        Assert.True(check.Ok);
        Assert.Equal("Signed in to Proxmox VE 9.3.1 at pve.test:8006.", check.Message);
        Assert.Equal("9.3.1", check.Version);
        Assert.Equal(["away", "pve"], check.Nodes.Select(n => n.Name));
        var away = check.Nodes[0];
        Assert.False(away.Online);
        Assert.Empty(away.TemplateStorages);
        var pve = check.Nodes[1];
        Assert.Equal((true, 20, 33_396_486_144L), (pve.Online, pve.Cpus, pve.MemoryBytes));
        Assert.Equal(["local"], pve.TemplateStorages);
        Assert.Equal(["local-lvm"], pve.DiskStorages);
        Assert.Equal(["vmbr0"], pve.Bridges);
        Assert.All(_server.Authorizations, a => Assert.Equal($"PVEAPIToken={ProxmoxStandIn.TokenId}={ProxmoxStandIn.Secret}", a));
        Assert.Empty(_audit.Entries);
    }

    [Theory]
    [InlineData("pve:99999", ProxmoxStandIn.TokenId, ProxmoxStandIn.Fingerprint, "s", "Give the server's address, such as proxmox.lan or proxmox.lan:8443.")]
    [InlineData("pve.test", "root@pam", ProxmoxStandIn.Fingerprint, "s", "Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.")]
    [InlineData("pve.test", "@pam!x", ProxmoxStandIn.Fingerprint, "s", "Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.")]
    [InlineData("pve.test", "root@!x", ProxmoxStandIn.Fingerprint, "s", "Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.")]
    [InlineData("pve.test", "root@pam!", ProxmoxStandIn.Fingerprint, "s", "Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.")]
    [InlineData("pve.test", "root!x@pam", ProxmoxStandIn.Fingerprint, "s", "Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.")]
    [InlineData("pve.test", ProxmoxStandIn.TokenId, "AB:CD", "s", "Give the certificate's SHA-256 fingerprint (32 pairs of hex digits, AB:CD:…).")]
    [InlineData("pve.test", ProxmoxStandIn.TokenId, ProxmoxStandIn.Fingerprint, " ", "Give the API token's secret.")]
    public async Task The_second_step_says_what_isnt_right_before_asking_the_server(string address, string tokenId, string fingerprint, string secret, string problem)
    {
        var check = await _settings.CheckAsync(new EngineInput(null, "Rack", address, tokenId, secret, fingerprint));

        Assert.False(check.Ok);
        Assert.Equal(problem, check.Message);
        Assert.Empty(check.Nodes);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task A_token_the_server_refuses_says_so()
    {
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "authentication failure", Content = new StringContent("") };

        var check = await _settings.CheckAsync(Input(secret: "wrong"));

        Assert.False(check.Ok);
        Assert.Equal("Proxmox at pve.test:8006 refused the API token (authentication failure): check its ID and secret.", check.Message);
    }

    [Fact]
    public async Task Saving_adds_the_server_with_its_secret_encrypted_and_its_engine_ready()
    {
        var saved = await _settings.SaveAsync(Input(address: "https://pve.test:8006/"));

        Assert.True(saved.Ok, saved.Message);
        Assert.Equal(("pve-1", "Added Rack."), (saved.Id, saved.Message));
        var row = Row("pve-1");
        Assert.Equal((EngineKind.ProxmoxLxc, "Rack", "pve.test:8006", ProxmoxStandIn.TokenId, ProxmoxStandIn.Fingerprint, "pve", "local", "local-lvm", "vmbr0", 9000, 9099),
            (row.Kind, row.Name, row.Address, row.TokenId, row.Fingerprint, row.Node, row.TemplateStorage, row.DiskStorage, row.Bridge, row.VmidFrom, row.VmidTo));
        Assert.NotEqual(ProxmoxStandIn.Secret, row.ProtectedTokenSecret);
        Assert.Equal(ProxmoxStandIn.Secret, _protector.Unprotect(row.ProtectedTokenSecret));

        var engine = Assert.IsType<ProxmoxEngine>(_registry.Get("pve-1"));
        Assert.Equal("Rack", engine.Name);
        Assert.Equal("9.3.1", await engine.Api.EngineVersionAsync());

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("settings.engine.added", AuditOutcome.Succeeded, "Rack"), (entry.Action, entry.Outcome, entry.Target));
        Assert.Equal("Added the Proxmox server Rack (pve.test:8006, node pve), signed in with the token gitberth@pve!engine.", entry.Summary);
        Assert.Contains(entry.Changes, c => c is { Field: "Container numbers", From: null, To: "9000-9099" });
        Assert.Equal(9, entry.Changes.Count);
        NeverTheSecret();

        Assert.Equal("pve-2", (await _settings.SaveAsync(Input(name: "Second", address: "pve.test:8443"))).Id);
        Assert.Equal(["Rack", "Second"], (await _settings.ListAsync()).Select(e => e.Name));
    }

    [Fact]
    public async Task A_server_saved_without_a_name_is_named_for_its_host()
    {
        Assert.True((await _settings.SaveAsync(Input(name: " "))).Ok);
        Assert.True((await _settings.SaveAsync(Input(name: "", address: "[fe80::1]"))).Ok);

        Assert.Equal(["Proxmox fe80::1", "Proxmox pve.test"], (await _settings.ListAsync()).Select(e => e.Name));
    }

    [Theory]
    [InlineData(99, 200, "Give the container numbers Gitberth's own containers take as a range from 100 to 999999999, such as 9000-9099 (not 99-200).")]
    [InlineData(9000, 1_000_000_000, "Give the container numbers Gitberth's own containers take as a range from 100 to 999999999, such as 9000-9099 (not 9000-1000000000).")]
    [InlineData(9100, 9099, "Give the container numbers Gitberth's own containers take as a range from 100 to 999999999, such as 9000-9099 (not 9100-9099).")]
    public async Task Saving_refuses_container_numbers_proxmox_wont_take(int from, int to, string problem)
    {
        var saved = await _settings.SaveAsync(Input(from: from, to: to));

        Assert.False(saved.Ok);
        Assert.Equal(problem, saved.Message);
        Assert.Empty(_server.Calls);
    }

    [Theory]
    [InlineData("", "local", "local-lvm", "vmbr0")]
    [InlineData("pve", " ", "local-lvm", "vmbr0")]
    [InlineData("pve", "local", "", "vmbr0")]
    [InlineData("pve", "local", "local-lvm", "")]
    public async Task Saving_needs_every_pick(string node, string templates, string disks, string bridge)
    {
        var saved = await _settings.SaveAsync(Input(node: node, templates: templates, disks: disks, bridge: bridge));

        Assert.Equal((false, "Pick the node, the storages for templates and disks, and the bridge."), (saved.Ok, saved.Message));
    }

    [Theory]
    [InlineData("nope", "local", "local-lvm", "vmbr0", "There's no node nope on the server.")]
    [InlineData("pve", "local-lvm", "local-lvm", "vmbr0", "local-lvm on pve can't hold container templates.")]
    [InlineData("pve", "local", "local", "vmbr0", "local on pve can't hold container disks.")]
    [InlineData("pve", "local", "local-lvm", "vmbr9", "There's no bridge vmbr9 on pve.")]
    public async Task Saving_refuses_picks_the_server_doesnt_offer_and_says_so_in_the_audit_log(string node, string templates, string disks, string bridge, string why)
    {
        var saved = await _settings.SaveAsync(Input(node: node, templates: templates, disks: disks, bridge: bridge));

        Assert.False(saved.Ok);
        Assert.Equal($"Nothing was saved: {why}", saved.Message);
        Assert.Empty(await _settings.ListAsync());
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("settings.engine.added", AuditOutcome.Failed), (entry.Action, entry.Outcome));
        Assert.Equal($"Didn't save the Proxmox server Rack (pve.test:8006): {why.TrimEnd('.')}.", entry.Summary);
        NeverTheSecret();
    }

    [Fact]
    public async Task Saving_refuses_a_node_thats_offline_and_a_server_that_refuses_the_token()
    {
        _server.Nodes[0]["status"] = "offline";
        Assert.Equal("Nothing was saved: The node pve isn't online.", (await _settings.SaveAsync(Input())).Message);

        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "No ticket", Content = new StringContent("") };
        Assert.Equal("Nothing was saved: Proxmox at pve.test:8006 refused the API token (No ticket): check its ID and secret.",
            (await _settings.SaveAsync(Input())).Message);
        Assert.Equal(2, _audit.Entries.Count(e => e.Outcome == AuditOutcome.Failed));
    }

    [Fact]
    public async Task Saving_refuses_a_second_server_at_the_same_address_and_one_removed_meanwhile()
    {
        await _settings.SaveAsync(Input());

        Assert.Equal("There's a server at pve.test:8006 already: change that one.", (await _settings.SaveAsync(Input(name: "Again", address: "pve.test:8006"))).Message);
        Assert.Equal("That server was removed meanwhile. Add it again.", (await _settings.SaveAsync(Input(id: "pve-9"))).Message);
        Assert.Equal("Give the server's address, such as proxmox.lan or proxmox.lan:8443.", (await _settings.SaveAsync(Input(address: ""))).Message);
    }

    [Fact]
    public async Task Changing_a_server_keeps_its_secret_unless_a_new_one_is_given()
    {
        await _settings.SaveAsync(Input());
        var kept = Row("pve-1").ProtectedTokenSecret;
        var before = _registry.Get("pve-1");

        var saved = await _settings.SaveAsync(Input(id: "pve-1", name: "Rack two", secret: "", from: 9100, to: 9199));

        Assert.True(saved.Ok, saved.Message);
        Assert.Equal("Saved Rack two.", saved.Message);
        Assert.Equal(kept, Row("pve-1").ProtectedTokenSecret);
        Assert.Equal((9100, 9199), (Row("pve-1").VmidFrom, Row("pve-1").VmidTo));
        var changed = _audit.Entries[^1];
        Assert.Equal(("settings.engine.changed", "Changed the Proxmox server Rack two (pve.test:8006)."), (changed.Action, changed.Summary));
        Assert.Equal([new AuditChange("Name", "Rack", "Rack two"), new AuditChange("Container numbers", "9000-9099", "9100-9199")], changed.Changes);
        // Its engine is made again, with what changed.
        Assert.NotSame(before, _registry.Get("pve-1"));
        Assert.Equal("Rack two", _registry.Get("pve-1")?.Name);

        await _settings.SaveAsync(Input(id: "pve-1", name: "Rack two", secret: "0c1d2e3f-new", from: 9100, to: 9199));
        Assert.Equal("0c1d2e3f-new", _protector.Unprotect(Row("pve-1").ProtectedTokenSecret));
        Assert.Equal("Changed the Proxmox server Rack two (pve.test:8006), with a new token secret.", _audit.Entries[^1].Summary);
        Assert.Empty(_audit.Entries[^1].Changes);
        NeverTheSecret("0c1d2e3f-new");
    }

    [Fact]
    public async Task A_saved_secret_is_only_ever_sent_to_the_address_it_was_saved_for()
    {
        await _settings.SaveAsync(Input());
        _server.Authorities.Clear();
        _server.Authorizations.Clear();
        const string Again = "Give the API token's secret again: a saved one is only ever sent to the address it was saved for.";

        Assert.Equal(Again, (await _settings.CheckAsync(Input(id: "pve-1", address: "elsewhere.test", secret: ""))).Message);
        Assert.Equal(Again, (await _settings.SaveAsync(Input(id: "pve-1", address: "elsewhere.test", secret: ""))).Message);
        // Nothing went anywhere, and the server is as it was.
        Assert.Empty(_server.Authorities);
        Assert.Empty(_server.Authorizations);
        Assert.Equal("pve.test:8006", Row("pve-1").Address);

        // Given again with the new address, it's saved there.
        var moved = await _settings.SaveAsync(Input(id: "pve-1", address: "elsewhere.test"));
        Assert.True(moved.Ok, moved.Message);
        Assert.Equal("elsewhere.test:8006", Row("pve-1").Address);
        Assert.All(_server.Authorities, a => Assert.Equal("elsewhere.test:8006", a));
    }

    [Fact]
    public async Task A_saved_secret_that_cant_be_read_must_be_given_again()
    {
        await _settings.SaveAsync(Input());
        await using (var db = _db.CreateDbContext())
            await db.Engines.ExecuteUpdateAsync(s => s.SetProperty(e => e.ProtectedTokenSecret, "made with keys that are gone"));

        Assert.True((await _settings.ListAsync()).Single().NeedsToken);
        Assert.Equal("Give the API token's secret again: the saved one can't be read any more.", (await _settings.CheckAsync(Input(id: "pve-1", secret: ""))).Message);
        Assert.Equal("Give the API token's secret again: the saved one can't be read any more.", (await _settings.CheckAsync(Input(id: "pve-404", secret: ""))).Message);
    }

    [Fact]
    public async Task A_test_signs_in_and_counts_the_containers()
    {
        await _settings.SaveAsync(Input());
        _server.App(101, "shop");
        _server.System(102, "files");

        var tested = await _settings.TestAsync("pve-1");

        Assert.Equal((true, "Rack answers: Proxmox VE 9.3.1, with 2 containers.", "9.3.1", 2), (tested.Ok, tested.Message, tested.Version, tested.Containers));
        var entry = _audit.Entries[^1];
        Assert.Equal(("settings.engine.tested", AuditOutcome.Succeeded, "Rack answers: Proxmox VE 9.3.1, with 2 containers."), (entry.Action, entry.Outcome, entry.Summary));

        _server.Guests.Remove(102);
        Assert.Equal("Rack answers: Proxmox VE 9.3.1, with 1 container.", (await _settings.TestAsync("pve-1")).Message);
    }

    [Fact]
    public async Task A_test_says_what_isnt_right()
    {
        await _settings.SaveAsync(Input());

        _server.Nodes[0]["status"] = "offline";
        Assert.Equal((false, "Rack answers (Proxmox VE 9.3.1), but its node pve isn't online."), Said(await _settings.TestAsync("pve-1")));
        _server.Nodes[0]["node"] = "renamed";
        Assert.Equal((false, "Rack answers (Proxmox VE 9.3.1), but its node pve isn't there any more."), Said(await _settings.TestAsync("pve-1")));
        _server.Answer = (_, _) => ProxmoxStandIn.Fail(HttpStatusCode.ServiceUnavailable, "Service Unavailable");
        Assert.Equal((false, "Rack didn't answer as it should: Service Unavailable"), Said(await _settings.TestAsync("pve-1")));
        Assert.Equal(3, _audit.Entries.Count(e => e is { Action: "settings.engine.tested", Outcome: AuditOutcome.Failed }));

        var entries = _audit.Entries.Count;
        Assert.Equal((false, "That server was removed meanwhile."), Said(await _settings.TestAsync("pve-9")));
        Assert.Equal(entries, _audit.Entries.Count);

        static (bool, string) Said(EngineTested t) => (t.Ok, t.Message);
    }

    [Fact]
    public async Task Removing_a_server_lets_its_engine_go()
    {
        await _settings.SaveAsync(Input());
        Assert.NotNull(_registry.Get("pve-1"));

        Assert.True(await _settings.RemoveAsync("pve-1"));

        Assert.Null(_registry.Get("pve-1"));
        Assert.Empty(await _settings.ListAsync());
        var entry = _audit.Entries[^1];
        Assert.Equal(("settings.engine.removed", "Removed the Proxmox server Rack (pve.test:8006): its containers stay on it, and Gitberth no longer shows them."),
            (entry.Action, entry.Summary));
        Assert.False(await _settings.RemoveAsync("pve-1"));
    }

    [Fact]
    public async Task A_server_gitberths_apps_run_on_isnt_removed_until_they_go()
    {
        await _settings.SaveAsync(Input());
        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "Shop", Slug = "shop", EngineId = "pve-1" });
            db.Apps.Add(new AppDefinition { Name = "Blog", Slug = "blog", EngineId = "pve-1" });
            db.Apps.Add(new AppDefinition { Name = "Here", Slug = "here" });
            await db.SaveChangesAsync();
        }
        var entries = _audit.Entries.Count;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _settings.RemoveAsync("pve-1"));

        Assert.Equal("Blog and Shop run on Rack: delete them first, or Gitberth couldn't reach them any more.", refused.Message);
        // Said up front too, in the same words (M6a3: Settings › Engines offers no Remove that would be refused).
        Assert.Equal(refused.Message, await _settings.WhyNotRemoveAsync("pve-1"));
        Assert.Null(await _settings.WhyNotRemoveAsync("pve-9"));
        Assert.Equal("A, B, C and 2 more run on Rack: delete them first, or Gitberth couldn't reach them any more.",
            EngineSettings.AppsThere("Rack", ["E", "D", "C", "B", "A"]));
        Assert.NotNull(_registry.Get("pve-1"));
        Assert.Equal(entries, _audit.Entries.Count);
        await using (var db = _db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Slug == "blog").ExecuteDeleteAsync();
            Assert.Equal("Shop runs on Rack: delete it first, or Gitberth couldn't reach it any more.",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => _settings.RemoveAsync("pve-1"))).Message);
            await db.Apps.Where(a => a.Slug == "shop").ExecuteDeleteAsync();
        }
        Assert.True(await _settings.RemoveAsync("pve-1"));
    }

    [Fact]
    public async Task A_server_gitberths_apps_run_on_keeps_what_finds_their_containers_there()
    {
        await _settings.SaveAsync(Input());
        var install = await Gitberth.Deploy.InstallIds.GetAsync(_db);
        int shopId;
        await using (var db = _db.CreateDbContext())
        {
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", EngineId = "pve-1" };
            db.Apps.Add(shop);
            await db.SaveChangesAsync();
            shopId = shop.Id;
        }
        _server.App(9001, "gb-shop", notes: ServerAgents.Notes(shopId, "shop", install));
        _server.App(9050, "gb-shop--prev", running: false, notes: ServerAgents.Notes(shopId, "shop", install));
        // Another node, and another storage for templates, both there to pick.
        _server.Nodes.Add(new System.Text.Json.Nodes.JsonObject { ["node"] = "pve2", ["status"] = "online", ["maxcpu"] = 8, ["maxmem"] = 8_000_000_000L, ["uptime"] = 1 });
        _server.Storages.Add(new System.Text.Json.Nodes.JsonObject { ["storage"] = "nas", ["type"] = "nfs", ["content"] = "vztmpl,backup", ["active"] = 1, ["enabled"] = 1 });

        var refused = new List<string>();
        foreach (var input in new[]
        {
            Input(id: "pve-1", secret: "", node: "pve2"),
            Input(id: "pve-1", secret: "", templates: "nas"),
            Input(id: "pve-1", secret: "", from: 9100, to: 9199),
            Input(id: "pve-1", secret: "", from: 9000, to: 9049),
            Input(id: "pve-1", address: "elsewhere.test") with { Fingerprint = Certificate },
        })
        {
            var saved = await _settings.SaveAsync(input);
            Assert.False(saved.Ok, $"{input}: {saved.Message}");
            refused.Add(saved.Message);
        }

        Assert.Equal(
        [
            "Nothing was saved: Shop runs on Rack, so its node can't change: Gitberth would lose its containers there. Keep pve, or delete Shop first.",
            "Nothing was saved: Shop runs on Rack, so its storage for templates can't change: Gitberth would lose its templates there. Keep local, or delete Shop first.",
            "Nothing was saved: Shop runs on Rack in containers 9001 and 9050, which 9100-9199 leaves out: keep them in its container numbers, or delete Shop first.",
            "Nothing was saved: Shop runs on Rack in container 9050, which 9000-9049 leaves out: keep it in its container numbers, or delete Shop first.",
            "Nothing was saved: Shop runs on Rack, so its address can only change to the same server's (the certificate it was added with): another server hasn't got its containers. Keep pve.test:8006, or delete Shop first.",
        ], refused);
        var row = Row("pve-1");
        Assert.Equal(("pve", "local", 9000, 9099, "pve.test:8006"), (row.Node, row.TemplateStorage, row.VmidFrom, row.VmidTo, row.Address));

        // What keeps them is saved: another name, a range that still has them, the same server at another address.
        Assert.True((await _settings.SaveAsync(Input(id: "pve-1", name: "Rack two", secret: "", from: 9001, to: 9050))).Ok);
        Assert.True((await _settings.SaveAsync(Input(id: "pve-1", name: "Rack two", address: "elsewhere.test", from: 9001, to: 9050))).Ok);
        Assert.Equal(("elsewhere.test:8006", 9001, 9050), (Row("pve-1").Address, Row("pve-1").VmidFrom, Row("pve-1").VmidTo));
    }

    [Fact]
    public async Task A_refused_change_of_a_saved_server_says_so_in_the_audit_log()
    {
        await _settings.SaveAsync(Input());

        var saved = await _settings.SaveAsync(Input(id: "pve-1", secret: "", bridge: "vmbr9"));

        Assert.Equal((false, "Nothing was saved: There's no bridge vmbr9 on pve."), (saved.Ok, saved.Message));
        var entry = _audit.Entries[^1];
        Assert.Equal(("settings.engine.changed", AuditOutcome.Failed), (entry.Action, entry.Outcome));
        Assert.Equal("vmbr0", Row("pve-1").Bridge);
    }

    [Fact]
    public async Task Without_an_audit_log_it_does_all_the_same()
    {
        var settings = new EngineSettings(_db, _protector, _registry) { Handler = _ => _server };

        Assert.False((await settings.SaveAsync(Input(bridge: "vmbr9"))).Ok);
        Assert.True((await settings.SaveAsync(Input())).Ok);
        Assert.True((await settings.SaveAsync(Input(id: "pve-1", name: "Renamed", secret: ""))).Ok);
        Assert.True((await settings.TestAsync("pve-1")).Ok);
        Assert.True(await settings.RemoveAsync("pve-1"));
        Assert.Empty(_audit.Entries);
    }

    [Theory]
    [InlineData(new string[0], "pve-1")]
    [InlineData(new[] { "pve-1" }, "pve-2")]
    [InlineData(new[] { "pve-3", "pve-1", "other", "pve-x" }, "pve-4")]
    public void The_next_servers_id_is_one_past_the_highest(string[] taken, string next)
    {
        Assert.Equal(next, EngineSettings.NextId(taken));
    }

    // No entry anywhere holds the token's secret.
    private void NeverTheSecret(string secret = ProxmoxStandIn.Secret)
    {
        foreach (var entry in _audit.Entries)
        {
            Assert.DoesNotContain(secret, entry.Summary);
            Assert.DoesNotContain(entry.Changes, c => (c.From ?? "").Contains(secret, StringComparison.Ordinal) || (c.To ?? "").Contains(secret, StringComparison.Ordinal));
        }
    }
}
