using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Security;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The registry with the Engines table behind it: the home engine first, then an engine for each server by name, read at
/// start and again after each change; an engine kept while its row stays the same, made again when it changes, let go when
/// it goes; and every app still on the home engine.
/// </summary>
public sealed class EngineRegistryLoadTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly ProxmoxStandIn _server = new();
    private readonly HomeEngine _home;
    private readonly EngineRegistry _registry;
    private int _changed;

    public EngineRegistryLoadTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var db = _db.CreateDbContext()) db.Database.Migrate();
        var api = new DockerApi("unix:///var/run/docker.sock", new HttpClientHandler());
        _home = new HomeEngine(api, new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }), new DockerEngine(api));
        _registry = new EngineRegistry(_home, _db, _protector) { Handler = _ => _server };
        _registry.Changed += () => _changed++;
    }

    public void Dispose()
    {
        _registry.Dispose();
        _connection.Dispose();
    }

    private async Task AddAsync(string id, string name, string? protectedSecret = null, EngineKind kind = EngineKind.ProxmoxLxc)
    {
        await using var db = _db.CreateDbContext();
        var row = ProxmoxStandIn.Row(id, name);
        row.Kind = kind;
        row.ProtectedTokenSecret = protectedSecret ?? _protector.Protect(ProxmoxStandIn.Secret);
        db.Engines.Add(row);
        await db.SaveChangesAsync();
    }

    private async Task ChangeAsync(string id, Action<EngineDefinition> change)
    {
        await using var db = _db.CreateDbContext();
        change(await db.Engines.SingleAsync(e => e.Id == id));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task It_reads_every_server_after_the_home_engine_by_name()
    {
        await AddAsync("pve-2", "Zed");
        await AddAsync("pve-1", "alpha");
        await AddAsync("pve-3", "alpha");

        await _registry.LoadAsync();

        Assert.Equal(["home", "pve-1", "pve-3", "pve-2"], _registry.All.Select(e => e.Id));
        Assert.Same(_home, _registry.All[0]);
        var zed = Assert.IsType<ProxmoxEngine>(_registry.Get("pve-2"));
        Assert.Equal(("Zed", EngineKind.ProxmoxLxc), (zed.Name, zed.Kind));
        Assert.Equal("9.3.1", await zed.Api.EngineVersionAsync());
        Assert.Contains($"PVEAPIToken={ProxmoxStandIn.TokenId}={ProxmoxStandIn.Secret}", _server.Authorizations);
        Assert.Same(_home, _registry.Get("home"));
        Assert.Null(_registry.Get("pve-9"));
        Assert.Same(_home, _registry.For(new AppDefinition { Name = "shop", Slug = "shop" }));
        Assert.Equal(1, _changed);
    }

    [Fact]
    public async Task An_app_on_a_server_is_on_its_engine_and_never_taken_for_one_of_this_hosts()
    {
        await AddAsync("pve-1", "Rack");
        await _registry.LoadAsync();

        var server = _registry.For(new AppDefinition { Name = "Shop", Slug = "shop", EngineId = "pve-1" });

        Assert.Same(_registry.Get("pve-1"), server);
        Assert.NotNull(server.Deploys);
        Assert.Null(((IEngine)_home).Deploys);
        Assert.Same(_home, _registry.For(new AppDefinition { Name = "Here", Slug = "here" }));
        // Gone from Settings, or naming this host's engine as a server: never this host's.
        var gone = Assert.Throws<EngineMissingException>(() => _registry.For(new AppDefinition { Name = "Blog", Slug = "blog", EngineId = "pve-9" }));
        Assert.Equal(("Blog runs on a server that isn't in Settings › Engines any more (pve-9). Add it again to reach the app.", "pve-9"), (gone.Message, gone.EngineId));
        Assert.Throws<EngineMissingException>(() => _registry.For(new AppDefinition { Name = "Odd", Slug = "odd", EngineId = "home" }));
    }

    [Fact]
    public async Task An_engine_stays_while_its_row_does_and_is_made_again_when_it_changes()
    {
        await AddAsync("pve-1", "One");
        await AddAsync("pve-2", "Two");
        await _registry.LoadAsync();
        var one = _registry.Get("pve-1");
        var two = (ProxmoxEngine)_registry.Get("pve-2")!;

        await _registry.LoadAsync();
        Assert.Same(one, _registry.Get("pve-1"));
        Assert.Equal(1, _changed);

        await ChangeAsync("pve-2", r => r.Bridge = "vmbr1");
        await _registry.LoadAsync();

        Assert.Same(one, _registry.Get("pve-1"));
        Assert.NotSame(two, _registry.Get("pve-2"));
        Assert.Equal("vmbr1", ((ProxmoxEngine)_registry.Get("pve-2")!).Server.Bridge);
        Assert.Equal(2, _changed);
        // The one let go doesn't call its server any more.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => two.Client.VersionAsync());
    }

    [Fact]
    public async Task A_server_that_goes_takes_its_engine_with_it()
    {
        await AddAsync("pve-1", "One");
        await _registry.LoadAsync();
        var one = (ProxmoxEngine)_registry.Get("pve-1")!;
        await using (var db = _db.CreateDbContext())
            await db.Engines.ExecuteDeleteAsync();

        await _registry.LoadAsync();

        Assert.Same(_home, Assert.Single(_registry.All));
        Assert.Equal(2, _changed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => one.Client.VersionAsync());
    }

    [Fact]
    public async Task A_server_whose_token_cant_be_read_still_has_its_engine_which_says_so()
    {
        await AddAsync("pve-1", "One", protectedSecret: "made with keys that are gone");

        await _registry.LoadAsync();

        var refused = await Assert.ThrowsAsync<DockerApiException>(() => _registry.Get("pve-1")!.Api.EngineVersionAsync());
        Assert.Equal((401, "There's no API token to sign in to Proxmox at pve.test:8006 with: give it again in Settings › Engines."), (refused.Status, refused.Message));
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task Without_its_keys_every_server_needs_its_token_again()
    {
        await AddAsync("pve-1", "One");
        using var registry = new EngineRegistry(_home, _db) { Handler = _ => _server };

        await registry.LoadAsync();

        Assert.Equal(401, (await Assert.ThrowsAsync<DockerApiException>(() => registry.Get("pve-1")!.Api.EngineVersionAsync())).Status);
    }

    [Fact]
    public async Task A_token_that_cant_be_read_is_logged()
    {
        await AddAsync("pve-1", "One", protectedSecret: "made with keys that are gone");
        using var registry = new EngineRegistry(_home, _db, _protector, Microsoft.Extensions.Logging.Abstractions.NullLogger<EngineRegistry>.Instance) { Handler = _ => _server };

        await registry.LoadAsync();

        Assert.NotNull(registry.Get("pve-1"));
    }

    [Fact]
    public async Task A_handler_that_fails_keeps_neither_the_others_nor_the_engines_from_it()
    {
        await AddAsync("pve-1", "One");
        using var registry = new EngineRegistry(_home, _db, _protector, Microsoft.Extensions.Logging.Abstractions.NullLogger<EngineRegistry>.Instance)
        {
            Handler = _ => _server,
        };
        using var quiet = new EngineRegistry(_home, _db, _protector) { Handler = _ => _server };
        var told = 0;
        registry.Changed += () => throw new InvalidOperationException("A page that went away.");
        registry.Changed += () => told++;
        quiet.Changed += () => throw new InvalidOperationException("A page that went away.");

        await registry.LoadAsync();
        await quiet.LoadAsync();

        Assert.Equal(1, told);
        Assert.NotNull(registry.Get("pve-1"));
        Assert.NotNull(quiet.Get("pve-1"));
    }

    [Fact]
    public async Task Only_proxmox_servers_rows_are_read_as_servers()
    {
        await AddAsync("docker-1", "A Docker row", kind: EngineKind.Docker);

        await _registry.LoadAsync();

        Assert.Same(_home, Assert.Single(_registry.All));
        Assert.Equal(0, _changed);
    }

    [Fact]
    public async Task Without_its_table_it_holds_the_home_engine_alone()
    {
        using var registry = new EngineRegistry(_home);

        await registry.LoadAsync();

        Assert.Same(_home, Assert.Single(registry.All));
    }
}
