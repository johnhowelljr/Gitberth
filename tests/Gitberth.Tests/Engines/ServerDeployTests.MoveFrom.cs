using System.Text;
using Gitberth.Audit;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Moving an app from its server back to this host, or onto another server (M6e2, <see cref="ServerMove"/>): once this host has
/// room for its data, it's stopped on its server and its data read there through its agents while its app doesn't run (its
/// container held), then it's made where it goes with its data in place before it starts; only once that works is its row
/// switched and what it had on its server removed. A failure before the switch leaves it on its server, started again as it
/// was, and nothing of it where it was going.
/// </summary>
public sealed partial class ServerDeployTests
{
    /// <summary>A server's deploys face whose agents answer a move's reads: each path's files, and a database's dump.</summary>
    private sealed class Answering(IEngineDeploys inner) : IEngineDeploys
    {
        public List<string> Reads { get; } = [];

        /// <summary>Whether the app runs there now (its container running, its app not held): it takes a write whenever it does once its data's first copy began.</summary>
        public Func<bool>? AppRuns { get; init; }

        /// <summary>The app's container as each read finds it, written after the read.</summary>
        public Func<string>? State { get; init; }

        /// <summary>A read that fails, with this.</summary>
        public string? ReadFails { get; init; }

        /// <summary>The writes the app took after its data's first copy began: not in what was copied, so lost.</summary>
        public List<string> Writes { get; } = [];

        private bool _copied;

        // The app takes a write here if it runs, once a copy of its data has begun.
        private void Wrote(string when)
        {
            if (_copied && AppRuns?.Invoke() == true) lock (Writes) Writes.Add(when);
        }

        public string Name => inner.Name;
        public string? EnvProblem(string name, string value) => inner.EnvProblem(name, value);
        public Task<string?> WhyNotAppsAsync(CancellationToken ct = default) => inner.WhyNotAppsAsync(ct);
        public Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default) => inner.ShipAsync(app, archive, fileName, ct);
        public Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default) => inner.TemplatesAsync(app, ct);
        public Task<IReadOnlyList<string>> InstallTemplatesAsync(string installId, CancellationToken ct = default) => inner.InstallTemplatesAsync(installId, ct);
        public Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default) => inner.DeleteTemplateAsync(app, template, ct);
        public Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default) => inner.ContainersAsync(app, ct);
        public Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default) => inner.CreateAsync(app, spec, ct);
        public Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => inner.StartAsync(app, vmid, ct);
        public Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default)
        {
            if (app.Member is null) Wrote("before its stop");
            return inner.StopAsync(app, vmid, timeoutSeconds, ct);
        }

        public Task<bool> HoldAsync(ServerAppRef app, int vmid, int? heldFor, CancellationToken ct = default) => inner.HoldAsync(app, vmid, heldFor, ct);
        public Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default) => inner.MoveVolumeAsync(app, from, key, to, ct);
        public Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default) => inner.AddVolumesAsync(app, vmid, volumes, ct);
        public Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default) => inner.RenameAsync(app, vmid, name, startsAtBoot, ct);
        public Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default) => inner.DestroyAsync(app, vmid, withVolumes, ct);
        public Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => inner.AddressAsync(app, vmid, ct);
        public Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default) => inner.RunningAsync(app, vmid, ct);

        public Task<Stream> ReadFilesAsync(ServerAppRef app, int vmid, string path, bool pauseApp, CancellationToken ct = default)
        {
            Wrote($"before the copy of {path}");
            _copied = true;
            if (ReadFails is { } why) throw new InvalidOperationException(why);
            lock (Reads) Reads.Add($"read {app.Member ?? "app"} {path}{(pauseApp ? " paused" : "")}{(State is null ? "" : ": " + State())}");
            return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes($"tar of {path} on {inner.Name}")));
        }

        /// <summary>The sizes measured, before anything is read: a volume's du (2 MiB), a Postgres's size (5 MiB).</summary>
        public List<string> Sizes { get; } = [];

        public async Task<ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
            Stream? stdout, CancellationToken ct = default)
        {
            if (command[0] is "du" or "psql")
            {
                lock (Sizes) Sizes.Add($"{command[0]} {app.Member ?? "app"} {command[^1]}");
                if (stdout is not null) await stdout.WriteAsync(Encoding.UTF8.GetBytes(command[0] == "du" ? $"2048\t{command[^1]}\n" : "5242880\n"), ct);
                return new ExecResult(0, "");
            }
            Wrote($"before {command[0]}");
            _copied = true;
            lock (Reads) Reads.Add($"exec {app.Member ?? "app"} {command[0]}");
            if (stdout is not null) await stdout.WriteAsync("the dump"u8.ToArray(), ct);
            return new ExecResult(0, "");
        }
    }

    // The fixture's app on its server (an image app, or the Git app it is), deployed there; moved by a move whose agents there answer.
    private async Task<(ServerMove Move, MoveHere Here, AuditLog Audit, Func<Answering?> Agents)> OnServerMoverAsync(Fill? fill = null, bool image = true)
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        if (image)
            await ChangeAppAsync(a =>
            {
                a.Source = Gitberth.Apps.AppSource.Registry;
                a.ImageRef = "acme/shop:2";
                a.CurrentImage = "acme/shop:2";
            });
        var (move, here, audit) = Mover(fill);
        here.Container = null;
        Answering? agents = null;
        move.Agents = d => agents = new Answering(d);
        move.FreePort = (_, _, _) => Task.FromResult<int?>(8085);
        return (move, here, audit, () => agents);
    }

    [Fact]
    public async Task A_move_from_its_server_to_this_host_fills_volumes_here_from_its_data_there_makes_it_here_and_only_then_switches_it_and_removes_it_there()
    {
        var (move, here, audit, agents) = await OnServerMoverAsync();
        var plan = await move.PlanAsync(_appId);
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        Assert.Equal(("home", "this host", "Rack"), (plan.ServerId, plan.Server, plan.From));
        Assert.Contains(plan.Happens, h => h.Contains("It's reached at this host's address again, on port 8085", StringComparison.Ordinal));

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "home", id));

        var app = await AppAsync();
        Assert.Null(app.EngineId);
        var web = Assert.Single(app.Ports);
        Assert.Equal((8085, PortAccess.Lan), (web.HostPort, web.Access));
        Assert.Equal("gb-shop-data", Assert.Single(app.Volumes).Source);
        // Read there with the app paused for the copy; its volume filled here before its container was made from its settings.
        Assert.Equal(["read app /data paused"], agents()!.Reads);
        Assert.Equal("tar of /data on Rack", Encoding.UTF8.GetString(here.Volumes["gb-shop-data"]));
        Assert.Equal(["fill gb-shop-data /data", "pull acme/shop:2", "create gb-shop"], here.Calls);
        var made = Assert.Single(here.Created);
        Assert.Equal("gb-shop-data", made.Settings.Mounts.Single(m => m.Target == "/data").Source);
        Assert.Equal(8085, Assert.Single(made.Settings.Ports).HostPort);
        Assert.Equal("hello there", made.Settings.Env.Single(e => e.Key == "GREETING").Value);
        // Nothing of it is left on its server, nor of its data in the move's folder.
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(_options.WorkDir, $"move-{id}")));
        await using var db = _db.CreateDbContext();
        Assert.Equal(DeployStatus.Succeeded, (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).Status);
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains("Moving Shop from Rack to this host: it's down while its data is copied", log, StringComparison.Ordinal);
        Assert.Contains("Moved Shop from Rack to this host. It's at port 8085 of this host now.", log, StringComparison.Ordinal);
        Assert.DoesNotContain("tar of", log, StringComparison.Ordinal);
        Assert.Equal(AuditOutcome.Succeeded, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
        Assert.False(move.IsMoving(_appId));
    }

    [Fact]
    public async Task A_move_to_this_host_that_fails_before_the_switch_leaves_it_on_its_server_started_again_and_nothing_of_it_here()
    {
        var (move, here, audit, _) = await OnServerMoverAsync();
        here.CreateFails = "gb-shop didn't start here: it exited at once.";
        var was = _server.Guests.Values.Single(g => g.Hostname == "gb-shop").Vmid;

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "home", id));

        var app = await AppAsync();
        Assert.Equal("pve-1", app.EngineId);
        Assert.Equal("data", Assert.Single(app.Volumes).Source);
        // Stopped there for the move, started again as it was: its app runs at once again, never held.
        Assert.True(_server.Guests[was].Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, _server.Guests[was].Config["entrypoint"]!.GetValue<string>());
        Assert.Contains("remove gb-shop", here.Calls);
        Assert.Contains("remove volume gb-shop-data", here.Calls);
        Assert.Empty(here.Volumes);
        await using var db = _db.CreateDbContext();
        var dep = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Contains("it exited at once", dep.Error, StringComparison.Ordinal);
        Assert.Equal(AuditOutcome.Failed, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
        Assert.False(Directory.Exists(Path.Combine(_options.WorkDir, $"move-{id}")));
        Assert.False(move.IsMoving(_appId));
    }

    [Fact]
    public async Task A_move_to_this_host_with_a_postgres_and_no_postgres_server_here_is_refused_before_anything_happens()
    {
        var (move, here, _, agents) = await OnServerMoverAsync();
        await using (var db = _db.CreateDbContext())
        {
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = _appId, Kind = DatabaseKind.Postgres, Server = "gb-shop--postgres", Name = "shop", Role = "shop",
                ProtectedPassword = _protector.Protect("role-secret"), Variable = "DATABASE_URL", Created = true,
            });
            await db.SaveChangesAsync();
        }
        var plan = await move.PlanAsync(_appId, "home");
        Assert.False(plan.CanMove);
        Assert.Contains(plan.Refused, r => r.StartsWith("There's no Postgres server on this host that Gitberth can use for its database", StringComparison.Ordinal)
            && r.Contains("create one in Settings › Databases", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => move.StartAsync(_appId, "home"));
        Assert.Empty(here.Calls);
        Assert.Null(agents());
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
    }

    [Fact]
    public async Task A_move_from_its_server_stops_it_there_before_any_copy_and_reads_its_files_held_so_no_write_after_a_copy_is_lost()
    {
        var (move, here, _, _) = await OnServerMoverAsync();
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        string Line() => guest.Config["entrypoint"]!.GetValue<string>();
        Answering? agents = null;
        // Its app takes a write whenever it runs there (its container running, not held) once a copy of its data has begun.
        move.Agents = d => agents = new Answering(d)
        {
            AppRuns = () => guest.Running && !Line().Contains("--hold", StringComparison.Ordinal),
            State = () => $"{(guest.Running ? "running" : "stopped")}, {Line()}",
        };

        var plan = await move.PlanAsync(_appId);
        Assert.Contains(plan.Happens, h => h.StartsWith("Shop is down while its data is copied: it's stopped on Rack first (cleanly), its data is read there while its app doesn't run, then it's made here",
            StringComparison.Ordinal));

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "home", id));

        Assert.Empty(agents!.Writes);
        // Read while its container ran held for the move: its agent answered, its app didn't run.
        Assert.Equal([$"read app /data paused: running, {ProxmoxDeploys.HeldEntrypoint(id)}"], agents.Reads);
        Assert.Equal("tar of /data on Rack", Encoding.UTF8.GetString(here.Volumes["gb-shop-data"]));
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.True(log.IndexOf("Stopping it on Rack (gb-shop), cleanly", StringComparison.Ordinal) < log.IndexOf("Reading its data on Rack", StringComparison.Ordinal));
        Assert.Contains("It's started again held: Gitberth's agent in it answers, so its files can be read, and its app doesn't run.", log, StringComparison.Ordinal);
        Assert.DoesNotContain("paused for each copy", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_from_its_server_without_room_for_its_data_on_this_host_is_refused_before_anything_stops()
    {
        var (move, here, _, agents) = await OnServerMoverAsync();
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        move.FreeHere = () => 512L << 20;

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "home", id));

        // Measured through its agent while it ran; nothing read, nothing stopped, nothing made here.
        Assert.Equal(["du app /data"], agents()!.Sizes);
        Assert.Empty(agents()!.Reads);
        Assert.True(guest.Running);
        Assert.DoesNotContain("--hold", guest.Config["entrypoint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(here.Calls);
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        await using var db = _db.CreateDbContext();
        Assert.Equal("Its data on Rack takes about 2 MB, and the move keeps it on this host's disk until it's done: this host has 512 MB free, "
            + "and the move needs 1.0 GB with room to spare. Make room on this host, then move it.", (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).Error);

        // With room, it goes on and says what it measured.
        move.FreeHere = () => 4L << 30;
        var again = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "home", again));
        Assert.Contains("Its data takes about 2 MB on Rack; this host has 4.0 GB free for it.", await File.ReadAllTextAsync(DeployPaths.LogFile(_options, again)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_from_its_server_that_fails_while_its_container_is_held_lets_it_go_and_starts_its_app_there_again()
    {
        var (move, here, _, _) = await OnServerMoverAsync();
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        move.Agents = d => new Answering(d) { ReadFails = "the copy broke off" };

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "home", id));

        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        Assert.True(guest.Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, guest.Config["entrypoint"]!.GetValue<string>());
        Assert.Empty(here.Volumes);
        await using var db = _db.CreateDbContext();
        Assert.Contains("the copy broke off", (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_from_its_server_cut_short_while_it_was_held_there_has_it_run_its_app_there_again_at_gitberths_start()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        var (move, _, _) = Mover();
        // As a restart left it: held for the move's copy, its agent's hold over.
        guest.Config["entrypoint"] = ProxmoxDeploys.HeldEntrypoint(41);
        guest.Status = "stopped";
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("home", []));

        var said = await move.SettleCutShortAsync();

        Assert.Contains("Shop, stopped on Rack by a move that didn't finish, runs there again.", said);
        Assert.True(guest.Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, guest.Config["entrypoint"]!.GetValue<string>());
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
    }

    [Fact]
    public async Task A_save_that_stops_everything_stops_a_server_app_there_first_holds_it_for_its_files_and_starts_it_again_after()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var app = await AppAsync();
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        string Line() => guest.Config["entrypoint"]!.GetValue<string>();
        var before = _server.Calls.Count;

        var hold = await _servers.HoldForSaveAsync(app, guest.Vmid, files: true);

        // Stopped cleanly first, then started held: its agent answers for its files, its app doesn't run.
        Assert.NotNull(hold);
        Assert.True(guest.Running);
        Assert.Matches(@"^/\.gitberth/gitberth-agent run --dir /\.gitberth/held-[0-9]+ --hold$", Line());
        var calls = _server.Calls.Skip(before).ToList();
        var stop = calls.IndexOf($"POST nodes/pve/lxc/{guest.Vmid}/status/shutdown");
        Assert.InRange(stop, 0, calls.IndexOf($"POST nodes/pve/lxc/{guest.Vmid}/status/start"));
        // The keeper leaves it alone meanwhile: the save has its lock.
        Assert.True((await _servers.StartAsync(app)).Busy);

        await hold!.DisposeAsync();

        Assert.True(guest.Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, Line());
        Assert.False((await _servers.StartAsync(app)).Busy);
        // Something else has it (a deploy, a move): not stopped for the save.
        using (await _locks.AcquireAsync(_appId))
            Assert.Null(await _servers.HoldForSaveAsync(app, guest.Vmid, files: true));
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, Line());
    }

    [Fact]
    public async Task A_start_of_a_server_app_that_a_cut_short_copy_left_held_lets_go_of_the_hold_so_its_app_runs()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        guest.Config["entrypoint"] = ProxmoxDeploys.HeldEntrypoint(12);
        guest.Status = "stopped";

        var (busy, error) = await _servers.StartAsync(await AppAsync());

        Assert.Equal((false, null), (busy, error));
        Assert.True(guest.Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, guest.Config["entrypoint"]!.GetValue<string>());
    }

    [Fact]
    public async Task What_a_move_cut_short_by_a_restart_left_on_a_server_goes_at_gitberths_start_and_the_app_stays_where_it_was()
    {
        // A move to the server that a restart cut short: its containers there, the app's row still on this host.
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        await OnThisHostAsync();
        var (move, here, _) = Mover();
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("pve-1", []));
        Directory.CreateDirectory(Path.Combine(_options.WorkDir, "move-77"));

        var said = await move.SettleCutShortAsync();

        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        Assert.Contains(said, s => s.Contains("made by a move of Shop that didn't finish, went", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(_options.WorkDir, "move-77")));
        Assert.Null((await AppAsync()).EngineId);
        // Nothing of the app's own here was touched, and the note is gone: a second start clears nothing.
        Assert.Empty(here.Calls);
        Assert.Empty(await move.SettleCutShortAsync());
    }

    [Fact]
    public async Task A_move_from_a_server_cut_short_leaves_only_what_it_made_here_to_go_at_the_start_and_the_app_stays_on_its_server()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var (move, here, _) = Mover();
        here.Volumes["gb-shop-data"] = [1, 2, 3];
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("home", []));

        var said = await move.SettleCutShortAsync();

        Assert.Contains("remove volume gb-shop-data", here.Calls);
        Assert.Contains(said, s => s.StartsWith("The volume gb-shop-data, made here by a move of Shop that didn't finish, went.", StringComparison.Ordinal));
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        Assert.Contains(_server.Guests.Values, g => g.Hostname == "gb-shop");
    }

    [Fact]
    public async Task A_restore_onto_this_host_puts_what_was_saved_on_a_server_into_volumes_here_and_makes_it_here()
    {
        // As a restore writes it: on this host, its settings as they were on its server.
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
            a.CurrentImage = "acme/shop:2";
        });
        var (move, here, _) = Mover();
        here.Container = null;
        move.FreePort = (_, _, _) => Task.FromResult<int?>(8086);
        var dir = Directory.CreateTempSubdirectory("gb-restore-here-").FullName;
        File.WriteAllText(Path.Combine(dir, "part0.tar"), "saved files of /data");

        var said = await move.RestoreHereAsync(_appId, new ServerMove.Staged([("/data", Path.Combine(dir, "part0.tar"))], null, null), "what was saved on Rack");

        Assert.StartsWith("Made on this host with its data (deploy #", said, StringComparison.Ordinal);
        Assert.EndsWith(", on port 8086 of this host.", said, StringComparison.Ordinal);
        Assert.Equal("saved files of /data", Encoding.UTF8.GetString(here.Volumes["gb-shop-data"]));
        Assert.Equal(["fill gb-shop-data /data", "pull acme/shop:2", "create gb-shop"], here.Calls);
        var app = await AppAsync();
        Assert.Equal((null, 8086, "gb-shop-data"), (app.EngineId, Assert.Single(app.Ports).HostPort, Assert.Single(app.Volumes).Source));

        // One that doesn't start here leaves nothing of it here, and says so.
        await ChangeAppAsync(a => a.Volumes.Single().Source = "data");
        here.Calls.Clear();
        here.CreateFails = "gb-shop didn't start here: it exited at once.";
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            move.RestoreHereAsync(_appId, new ServerMove.Staged([("/data", Path.Combine(dir, "part0.tar"))], null, null), "what was saved on Rack"));
        Assert.Contains("it exited at once", failed.Message, StringComparison.Ordinal);
        Assert.Contains("remove gb-shop", here.Calls);
        Assert.Contains("remove volume gb-shop-data", here.Calls);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task A_move_between_two_servers_reads_its_data_on_the_old_one_puts_it_into_the_new_ones_held_container_with_its_own_network_card()
    {
        var shelf = new ProxmoxStandIn();
        using var second = new ProxmoxEngine(ProxmoxServer.Of(ProxmoxStandIn.Row("pve-2", "Shelf")), shelf.Api()) { PollEvery = TimeSpan.FromMilliseconds(1) };
        ((ProxmoxDeploys)second.Deploys).LeftoverWaits = [];
        ((EngineSet)_engines).Set(_engine, second);
        var fill = new Fill();
        var (move, here, audit, agents) = await OnServerMoverAsync(fill, image: false);
        var mac = (await AppAsync()).LanMac;

        var plan = await move.PlanAsync(_appId, "pve-2");
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        Assert.Equal(["this host", "Shelf"], plan.Servers.Select(s => s.Name));
        Assert.Contains(plan.Happens, h => h.Contains("Its network card stays its own, so Shelf's DHCP may give it the address it has now", StringComparison.Ordinal));
        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "pve-2", id));

        var app = await AppAsync();
        Assert.Equal(("pve-2", mac), (app.EngineId, app.LanMac));
        var made = shelf.Guests.Values.Single(g => g.Hostname == "gb-shop");
        Assert.Contains(mac!, made.Config["net0"]!.ToString(), StringComparison.OrdinalIgnoreCase);
        // Read on the old one (paused for the copy), put into the new one's held container before its app started.
        Assert.Equal(["read app /data paused"], agents()!.Reads);
        Assert.Equal((null, made.Vmid), (Assert.Single(fill.Calls).Member, fill.Calls[0].Vmid));
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        Assert.Empty(here.Calls);
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains($"Moved Shop from Rack to Shelf. It's at {made.Address} now.", log, StringComparison.Ordinal);
        Assert.Equal(AuditOutcome.Succeeded, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
    }

    [Fact]
    public async Task The_same_server_under_another_name_is_refused_as_where_it_goes_and_nothing_of_it_is_touched()
    {
        using var again = new ProxmoxEngine(ProxmoxServer.Of(ProxmoxStandIn.Row("pve-2", "Rack again")), _server.Api()) { PollEvery = TimeSpan.FromMilliseconds(1) };
        ((EngineSet)_engines).Set(_engine, again);
        var (move, _, _, agents) = await OnServerMoverAsync(image: false);

        var plan = await move.PlanAsync(_appId, "pve-2");

        Assert.False(plan.CanMove);
        Assert.Contains("Rack again is Rack itself, under another name in Settings › Engines: Shop runs there already.", plan.Refused);
        Assert.Null(agents());
        Assert.Contains(_server.Guests.Values, g => g.Hostname == "gb-shop" && g.Running);
    }

    [Fact]
    public async Task A_move_between_two_servers_that_fails_before_the_switch_leaves_it_on_the_old_one_started_again_and_nothing_on_the_new_one()
    {
        var shelf = new ProxmoxStandIn();
        using var second = new ProxmoxEngine(ProxmoxServer.Of(ProxmoxStandIn.Row("pve-2", "Shelf")), shelf.Api()) { PollEvery = TimeSpan.FromMilliseconds(1) };
        ((ProxmoxDeploys)second.Deploys).LeftoverWaits = [];
        ((EngineSet)_engines).Set(_engine, second);
        var (move, _, audit, _) = await OnServerMoverAsync(new Fill(fails: "the copy broke off"), image: false);
        var was = _server.Guests.Values.Single(g => g.Hostname == "gb-shop").Vmid;

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-2", id));

        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        Assert.True(_server.Guests[was].Running);
        Assert.DoesNotContain(shelf.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        await using var db = _db.CreateDbContext();
        var dep = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Contains("the copy broke off", dep.Error, StringComparison.Ordinal);
        Assert.Equal(AuditOutcome.Failed, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
    }
}
