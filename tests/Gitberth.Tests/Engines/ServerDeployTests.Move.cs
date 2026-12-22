using System.Text.Json.Nodes;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Network;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Moving an app from this host onto a server (M6e1, <see cref="ServerMove"/>): one run under the app's lock, whose deploy
/// (the pipeline's, with the app as it is to run there) makes its container held and has the move's data put in before its
/// app starts; only once that works is the app's row switched and what it had here removed. A move that fails before the
/// switch leaves it here, started again as it was, and nothing of it on the server. What a server can't carry, or a stopped
/// app, is refused before anything happens.
/// </summary>
public sealed partial class ServerDeployTests
{
    /// <summary>This host as a move sees it: the app's container, what's stopped, started and removed.</summary>
    private sealed class MoveHere : IMoveHere
    {
        public List<string> Calls { get; } = [];

        /// <summary>This host's engine, as the move asks it.</summary>
        public Gitberth.Engines.EngineKind Kind { get; set; } = Gitberth.Engines.EngineKind.Docker;

        public Task<Gitberth.Engines.EngineKind> KindAsync(CancellationToken ct) => Task.FromResult(Kind);
        public JsonObject? Container { get; set; } = new()
        {
            ["Image"] = "sha256:" + new string('2', 64),
            ["State"] = new JsonObject { ["Running"] = true },
            ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Name"] = "gb-shop-data", ["Destination"] = "/data" }),
        };

        private void Did(string call)
        {
            lock (Calls) Calls.Add(call);
        }

        /// <summary>The other containers here, by name (a Redis a move left).</summary>
        public Dictionary<string, JsonObject> Others { get; } = new(StringComparer.Ordinal);

        public Task<JsonObject?> InspectAsync(string container, CancellationToken ct) =>
            Task.FromResult((container == "gb-shop" ? Container : Others.GetValueOrDefault(container))?.DeepClone() as JsonObject);

        public Task<JsonObject?> InspectImageAsync(string image, CancellationToken ct) => Task.FromResult<JsonObject?>(null);

        public Task<bool> RunningAsync(string container, CancellationToken ct) => Task.FromResult(true);

        public Task StopAsync(string container, int seconds, CancellationToken ct)
        {
            Did("stop " + container);
            return Task.CompletedTask;
        }

        /// <summary>What a start here says, by container: null when it started (it may throw instead).</summary>
        public Func<string, string?> Starts { get; set; } = _ => null;

        public Task<string?> StartAsync(string container, CancellationToken ct)
        {
            Did("start " + container);
            return Task.FromResult(Starts(container));
        }

        /// <summary>What a tag does on this host (the test's own images).</summary>
        public Action<string, string> Tagged { get; set; } = (_, _) => { };

        public Task<string?> TagAsync(string image, string name, CancellationToken ct)
        {
            Did($"tag {image[..19]} {name}");
            Tagged(image, name);
            return Task.FromResult<string?>(null);
        }

        public Task<Stream> FilesAsync(string container, string path, CancellationToken ct)
        {
            Did($"read {container} {path}");
            return Task.FromResult<Stream>(new MemoryStream(new byte[1024]));
        }

        public Task<Gitberth.Backup.ExecResult> ExecAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdout, CancellationToken ct) =>
            throw new InvalidOperationException("no database here");

        public Task<string?> RemoveAsync(string container, CancellationToken ct)
        {
            Did("remove " + container);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> RemoveVolumeAsync(string volume, CancellationToken ct)
        {
            Did("remove volume " + volume);
            lock (Calls) Volumes.Remove(volume);
            return Task.FromResult<string?>(null);
        }

        /// <summary>The volumes this host has, with the bytes put into each (a move from a server fills them).</summary>
        public Dictionary<string, byte[]> Volumes { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<string>> MovedVolumesAsync(string slug, CancellationToken ct)
        {
            lock (Calls) return Task.FromResult<IReadOnlyList<string>>([.. Volumes.Keys]);
        }

        public Task<bool> VolumeExistsAsync(string volume, CancellationToken ct)
        {
            lock (Calls) return Task.FromResult(Volumes.ContainsKey(volume));
        }

        public async Task FillVolumeAsync(string volume, string slug, string path, Stream tar, int deploymentId, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await tar.CopyToAsync(copy, ct);
            Did($"fill {volume} {path}");
            lock (Calls) Volumes[volume] = copy.ToArray();
        }

        /// <summary>What a load into a container here was given on its input, by container.</summary>
        public Dictionary<string, byte[]> Loaded { get; } = new(StringComparer.Ordinal);

        public async Task<Gitberth.Backup.ExecResult> LoadAsync(string container, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream stdin, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await stdin.CopyToAsync(copy, ct);
            Did($"load {container} {command[0]}");
            lock (Calls) Loaded[container] = copy.ToArray();
            return new Gitberth.Backup.ExecResult(0, "");
        }

        public Task<string?> PullAsync(string image, CancellationToken ct)
        {
            Did("pull " + image);
            return Task.FromResult<string?>(null);
        }

        /// <summary>Why making a container here fails; null: it works.</summary>
        public string? CreateFails { get; set; }

        /// <summary>The containers made here from their settings.</summary>
        public List<Gitberth.Apps.NewContainerRequest> Created { get; } = [];

        /// <summary>Told of each container made here, as it's made.</summary>
        public Action<string>? Made { get; set; }

        public Task<string?> CreateAsync(Gitberth.Apps.NewContainerRequest request, CancellationToken ct)
        {
            Did("create " + request.Name);
            Made?.Invoke(request.Name);
            lock (Calls) Created.Add(request);
            return Task.FromResult(CreateFails);
        }
    }

    private (ServerMove Move, MoveHere Here, AuditLog Audit) Mover(Fill? fill = null, Gitberth.Apps.ActivityLog? activity = null, Gitberth.Domains.DomainService? domains = null)
    {
        var audit = new AuditLog();
        var here = new MoveHere();
        here.Tagged = (image, name) => _home.Images[name] = _home.Images[image];
        var move = new ServerMove(_db, _engines, _pipeline, _servers, _locks, _protector, new LiveLogHub(), _options, NullLogger<ServerMove>.Instance,
            _databases, activity: activity, audit: audit, domains: domains) { Here = here, Fill = f => fill ?? f, FreeHere = () => 1L << 40 };
        return (move, here, audit);
    }

    // The fixture's app as a Git app on this host, deployed here.
    private Task OnThisHostAsync() => ChangeAppAsync(a =>
    {
        a.EngineId = null;
        a.CurrentImage = "gitberth/shop:2";
    });

    private async Task<int> MoveDeploymentAsync()
    {
        await using var db = _db.CreateDbContext();
        var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual, ImageTag = "gitberth/shop:2" };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return dep.Id;
    }

    [Fact]
    public async Task A_move_makes_its_container_held_puts_its_data_in_and_only_once_it_works_switches_it_and_removes_what_it_had_here()
    {
        await OnThisHostAsync();
        var fill = new Fill();
        var (move, here, audit) = Mover(fill);
        var plan = await move.PlanAsync(_appId);
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        Assert.Contains(plan.Happens, h => h.Contains("is down while its data is copied", StringComparison.Ordinal));
        Assert.Contains(plan.Happens, h => h.Contains("its own address on your LAN", StringComparison.Ordinal));

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "pve-1", id));

        var app = await AppAsync();
        Assert.Equal("pve-1", app.EngineId);
        Assert.Equal("gitberth/shop:2", app.CurrentImage);
        var made = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        // Held until its data was in, and its data put in once.
        Assert.Equal($"{Gitberth.Engines.Proxmox.ProxmoxDeploys.AgentEntrypoint} --hold", _server.Forms.First(f => f.Call == $"PUT nodes/pve/lxc/{made.Vmid}/config").Form["entrypoint"]);
        Assert.Equal((null, made.Vmid), (Assert.Single(fill.Calls).Member, fill.Calls[0].Vmid));
        // Stopped here first; removed here only after the switch, its volume too; never started here again.
        Assert.Equal(["stop gb-shop", "remove gb-shop", "remove volume gb-shop-data"], here.Calls);
        await using var db = _db.CreateDbContext();
        Assert.Equal(DeployStatus.Succeeded, (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).Status);
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains("Moving Shop from this host to Rack: it's down while its data is copied", log, StringComparison.Ordinal);
        Assert.Contains("Moved Shop from this host to Rack.", log, StringComparison.Ordinal);
        var entry = Assert.Single(audit.Entries, e => e.Action == "app.moved");
        Assert.Equal(AuditOutcome.Succeeded, entry.Outcome);
        Assert.False(move.IsMoving(_appId));
    }

    [Fact]
    public async Task A_move_that_fails_before_the_switch_leaves_the_app_here_started_again_and_nothing_of_it_on_the_server()
    {
        await OnThisHostAsync();
        var (move, here, audit) = Mover(new Fill(fails: "the copy broke off"));

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-1", id));

        var app = await AppAsync();
        Assert.Null(app.EngineId);
        Assert.Equal("gitberth/shop:2", app.CurrentImage);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        Assert.Equal(["stop gb-shop", "start gb-shop"], here.Calls);
        await using var db = _db.CreateDbContext();
        var dep = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Contains("the copy broke off", dep.Error, StringComparison.Ordinal);
        Assert.Equal(AuditOutcome.Failed, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
        Assert.False(move.IsMoving(_appId));
    }

    [Fact]
    public async Task An_image_apps_settings_are_read_from_its_container_here_and_go_to_its_row_at_the_switch()
    {
        var id64 = new string('2', 64);
        _home.Images["sha256:" + id64] = HomeDocker.Image("sha256:" + id64);
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
            a.EnvVars.Clear();
            a.Volumes.Clear();
            a.Ports.Clear();
            a.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true, Access = PortAccess.Lan, HostPort = 8082 });
            a.MemoryLimitMb = null;
            a.CpuLimit = null;
        });
        var (move, here, _) = Mover(new Fill());
        // As Docker has it here: its own host name (the ID's start of the container it was recreated from), the json-file log
        // driver, a port of this host, a volume.
        here.Container = JsonNode.Parse("""
            {"Id":"ID64","Image":"sha256:ID64","Name":"/gb-shop","State":{"Running":true},
             "Config":{"Hostname":"ID12","Image":"acme/shop:2","Env":["GREETING=hello there","PATH=/usr/bin"],"ExposedPorts":{"8080/tcp":{}},"Labels":{}},
             "HostConfig":{"LogConfig":{"Type":"json-file","Config":{}},"RestartPolicy":{"Name":"unless-stopped"},"PortBindings":{"8080/tcp":[{"HostIp":"","HostPort":"8082"}]},
               "NetworkMode":"gitberth","Mounts":[{"Type":"volume","Source":"gb-shop-data","Target":"/data"}]},
             "Mounts":[{"Type":"volume","Name":"gb-shop-data","Destination":"/data","RW":true}],
             "NetworkSettings":{"Networks":{"gitberth":{}}}}
            """.Replace("ID64", id64, StringComparison.Ordinal).Replace("ID12", "0f1e2d3c4b5a", StringComparison.Ordinal))!.AsObject();

        var plan = await move.PlanAsync(_appId);
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        Assert.Contains(plan.Happens, h => h.Contains("(port 8082 of this host) stops answering", StringComparison.Ordinal));
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        Assert.True(await move.RunAsync(_appId, "pve-1", id));

        var app = await AppAsync();
        // Its tag names another image now (none here), so the one it runs went by a name of its own: what its row runs there.
        Assert.Equal(("pve-1", "acme/shop:2", "gitberth/shop:moved"), (app.EngineId, app.ImageRef, app.CurrentImage));
        Assert.Contains("tag sha256:" + new string('2', 12) + " gitberth/shop:moved", here.Calls);
        var port = Assert.Single(app.Ports);
        Assert.Equal((8080, PortAccess.Internal, (int?)null, true), (port.ContainerPort, port.Access, port.HostPort, port.IsWeb));
        Assert.Equal("/data", Assert.Single(app.Volumes).Target);
        Assert.Equal("hello there", _protector.TryUnprotect(Assert.Single(app.EnvVars, v => v.Key == "GREETING").ProtectedValue));
        Assert.Contains("remove volume gb-shop-data", here.Calls);
    }

    [Fact]
    public async Task On_Podman_its_own_process_limit_and_shared_memory_size_dont_keep_an_image_app_here_but_the_apps_own_do()
    {
        var id64 = new string('2', 64);
        _home.Images["sha256:" + id64] = HomeDocker.Image("sha256:" + id64);
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
            a.EnvVars.Clear();
            a.Volumes.Clear();
            a.Ports.Clear();
            a.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true, Access = PortAccess.Lan, HostPort = 8082 });
        });
        var (move, here, _) = Mover(new Fill());
        const string podmans = """[{"Name":"RLIMIT_NOFILE","Hard":1048576,"Soft":1048576},{"Name":"RLIMIT_NPROC","Hard":1048576,"Soft":1048576}]""";
        JsonObject Container(long pids, long shm, string ulimits = "[]") => JsonNode.Parse("""
            {"Id":"ID64","Image":"sha256:ID64","Name":"/gb-shop","State":{"Running":true},
             "Config":{"Hostname":"0f1e2d3c4b5a","Image":"acme/shop:2","Env":[],"ExposedPorts":{"8080/tcp":{}},"Labels":{}},
             "HostConfig":{"RestartPolicy":{"Name":"unless-stopped"},"PortBindings":{"8080/tcp":[{"HostIp":"","HostPort":"8082"}]},
               "NetworkMode":"gitberth","PidsLimit":PIDS,"ShmSize":SHM,"Ulimits":ULIMITS},
             "Mounts":[],"NetworkSettings":{"Networks":{"gitberth":{}}}}
            """.Replace("ID64", id64, StringComparison.Ordinal).Replace("PIDS", pids.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("SHM", shm.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal).Replace("ULIMITS", ulimits, StringComparison.Ordinal))!.AsObject();

        // Podman 6.2.1 gives a container that asked for none a process limit of 2048, 65536000 bytes of shared memory, and open
        // files and processes at 1048576.
        here.Kind = Gitberth.Engines.EngineKind.Podman;
        here.Container = Container(2048, 65_536_000, podmans);
        var plan = await move.PlanAsync(_appId);
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        // Ones the app was given, on Podman, keep it here, said.
        here.Container = Container(512, 65_536_000, """[{"Name":"RLIMIT_NOFILE","Hard":4096,"Soft":4096}]""");
        var own = (await move.PlanAsync(_appId)).Refused;
        Assert.Contains("Shop has a process limit, which Rack can't run yet: clear it in its Settings, then move it.", own);
        Assert.Contains("Shop has ulimits, which Rack can't run yet: clear it in its Settings, then move it.", own);
        // On Docker a process limit of 2048 is one someone set (Docker gives none), and 65536000 bytes a shared memory size.
        here.Kind = Gitberth.Engines.EngineKind.Docker;
        here.Container = Container(2048, 65_536_000);
        var docker = (await move.PlanAsync(_appId)).Refused;
        Assert.Contains("Shop has a process limit, which Rack can't run yet: clear it in its Settings, then move it.", docker);
        Assert.Contains("Shop has a shared memory size, which Rack can't run yet: clear it in its Settings, then move it.", docker);
    }

    [Fact]
    public async Task What_keeps_an_app_here_is_said_before_anything_happens_and_the_move_isnt_started()
    {
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.CurrentImage = "gitberth/shop:2";
            a.DesiredState = DesiredState.Stopped;
        });
        var (move, here, _) = Mover();
        var plan = await move.PlanAsync(_appId);
        Assert.False(plan.CanMove);
        Assert.Contains("Shop is stopped: start it first, so the move can check that it works there.", plan.Refused);
        await Assert.ThrowsAsync<InvalidOperationException>(() => move.StartAsync(_appId, "pve-1"));
        Assert.Empty(here.Calls);

        // An app on a server isn't moved to the server it's on (it moves back here, or to another server).
        await ChangeAppAsync(a =>
        {
            a.EngineId = "pve-1";
            a.DesiredState = DesiredState.Running;
        });
        Assert.Contains("Shop runs on Rack already.", (await move.PlanAsync(_appId, "pve-1")).Refused);
    }

    [Fact]
    public async Task An_app_with_environments_isnt_moved_until_they_go_since_they_dont_come_back_by_themselves()
    {
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.CurrentImage = "gitberth/shop:2";
        });
        await using (var db = _db.CreateDbContext())
        {
            var env = new AppDefinition { Name = "Shop · staging", Slug = "shop-staging", Owner = "acme", Repo = "shop", Branch = "staging", ParentAppId = _appId };
            db.Apps.Add(env);
            await db.SaveChangesAsync();
            db.Previews.Add(new PreviewInfo { AppId = env.Id, ParentAppId = _appId, Kind = PreviewKind.Environment, Branch = "staging", Ref = "refs/heads/staging", Environment = "staging" });
            await db.SaveChangesAsync();
        }
        var (move, _, _) = Mover();
        Assert.Contains("Shop has environments (staging): remove them first, then move it, and add them again after. They don't move with it.",
            (await move.PlanAsync(_appId)).Refused);
    }

    [Fact]
    public async Task A_deploy_finishes_what_a_restore_that_didnt_finish_set_aside_before_its_databases_and_its_swap()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var app = await AppAsync();
        var was = _server.Guests.Values.Single(g => g.Hostname == "gb-shop").Vmid;
        Assert.Single(await _servers.SetAsideAsync(app));

        var (dep, log) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("A restore that didn't finish had set containers aside, and nothing of the app works without them", log, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop--aside");
        // What came back was swapped for the new one, as any running container is: its volume moved, the container kept as the one before.
        Assert.Equal("gb-shop--prev", _server.Guests[was].Hostname);
    }

    [Fact]
    public async Task The_apps_lock_is_held_by_the_move_and_passes_inside_it_only()
    {
        using (await _locks.AcquireAsync(_appId))
        {
            Assert.Null(await _locks.TryAcquireAsync(_appId));
            using (_locks.Inside(_appId))
            {
                using var again = await _locks.TryAcquireAsync(_appId);
                Assert.NotNull(again);
                // A flow of its own (one that doesn't come from this one) still finds it held.
                Task<IDisposable?> other;
                using (ExecutionContext.SuppressFlow()) other = Task.Run(() => _locks.TryAcquireAsync(_appId));
                Assert.Null(await other);
            }
            Assert.Null(await _locks.TryAcquireAsync(_appId));
        }
    }
}
