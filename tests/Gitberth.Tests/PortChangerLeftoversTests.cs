using System.Reflection;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The change engine where the other tests leave it: its words for each kind of change, plans Docker or the image can't
/// answer for, a database's image of an unknown major version, a change the journal won't take, a create Docker refuses
/// at each step, and the watcher that follows a change's first start. Against the engine kept in memory.
/// </summary>
public sealed class PortChangerLeftoversTests
{
    /// <summary>The journal in memory, which a test can make refuse a new row or a change to one.</summary>
    private sealed class ShakyJournal : IChangeJournal
    {
        public MemoryJournal Inner { get; } = new();
        public bool FailAdd { get; set; }
        public bool FailUpdate { get; set; }
        /// <summary>What reading the changes that aren't over throws; null: they're read.</summary>
        public Exception? ReadFails { get; set; }
        public int Reads => Volatile.Read(ref _reads);
        private int _reads;

        public Task<ContainerChange> AddAsync(ContainerChange change, CancellationToken ct) =>
            FailAdd ? throw new InvalidOperationException("database is locked") : Inner.AddAsync(change, ct);

        public Task UpdateAsync(ContainerChange change, CancellationToken ct) =>
            FailUpdate ? throw new InvalidOperationException("disk I/O error") : Inner.UpdateAsync(change, ct);

        public Task<IReadOnlyList<ContainerChange>> UnfinishedAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return ReadFails is { } fails ? Task.FromException<IReadOnlyList<ContainerChange>>(fails) : Inner.UnfinishedAsync(ct);
        }

        public Task<ContainerChange?> LatestAsync(string container, CancellationToken ct) => Inner.LatestAsync(container, ct);
        public Task DismissNoticeAsync(int id, CancellationToken ct) => Inner.DismissNoticeAsync(id, ct);
        public Task<ContainerChange?> WithContainerAsync(string containerId, CancellationToken ct) => Inner.WithContainerAsync(containerId, ct);
    }

    /// <summary>The engine in memory, with the volumes Docker keeps and an image read that can fail.</summary>
    private sealed class ShakyEngine(FakeEngine inner) : IContainerEngine
    {
        public Dictionary<string, JsonObject> VolumeInfo { get; } = new(StringComparer.Ordinal);

        /// <summary>A test's own answer to an image's read, by its name; null lets the engine answer.</summary>
        public Func<string, Task<JsonObject?>?>? ImageRead { get; set; }

        public Task<EngineVersion> VersionAsync(CancellationToken ct) => inner.VersionAsync(ct);
        public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct) => inner.InspectContainerAsync(idOrName, ct);
        public Task<JsonObject?> InspectImageAsync(string nameOrId, CancellationToken ct) => ImageRead?.Invoke(nameOrId) ?? inner.InspectImageAsync(nameOrId, ct);
        public Task<JsonArray> ListContainersAsync(CancellationToken ct) => inner.ListContainersAsync(ct);
        public Task<JsonArray> ListNetworksAsync(CancellationToken ct) => inner.ListNetworksAsync(ct);
        public Task<string> CreateAsync(string name, JsonObject body, CancellationToken ct) => inner.CreateAsync(name, body, ct);
        public Task UpdateRestartPolicyAsync(string id, JsonObject policy, CancellationToken ct) => inner.UpdateRestartPolicyAsync(id, policy, ct);
        public Task<JsonObject> UpdateAsync(string id, JsonObject resources, CancellationToken ct) => inner.UpdateAsync(id, resources, ct);
        public Task<ulong?> MemoryUsageAsync(string id, CancellationToken ct) => inner.MemoryUsageAsync(id, ct);
        public Task<EngineHost?> HostAsync(CancellationToken ct) => inner.HostAsync(ct);
        public Task StopAsync(string id, int timeoutSeconds, CancellationToken ct) => inner.StopAsync(id, timeoutSeconds, ct);
        public Task RenameAsync(string id, string name, CancellationToken ct) => inner.RenameAsync(id, name, ct);
        public Task StartAsync(string id, CancellationToken ct) => inner.StartAsync(id, ct);
        public Task<int> WaitAsync(string id, CancellationToken ct) => inner.WaitAsync(id, ct);
        public Task<byte[]> LogsAsync(string id, int tail, CancellationToken ct) => inner.LogsAsync(id, tail, ct);
        public Task<JsonArray> ChangesAsync(string id, CancellationToken ct) => inner.ChangesAsync(id, ct);
        public Task RemoveAsync(string id, bool force, CancellationToken ct) => inner.RemoveAsync(id, force, ct);
        public Task<JsonObject?> InspectVolumeAsync(string name, CancellationToken ct) => Task.FromResult(VolumeInfo.GetValueOrDefault(name));
        public Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct) => inner.CreateNetworkAsync(body, ct);
        public Task RemoveNetworkAsync(string idOrName, CancellationToken ct) => inner.RemoveNetworkAsync(idOrName, ct);
    }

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

    private sealed class FakeProbe : IHealthProbe
    {
        public Func<string, int, string, string?> Answer { get; set; } = (_, _, _) => null;

        public Task<string?> CheckAsync(string host, int port, string path, CancellationToken ct) => Task.FromResult(Answer(host, port, path));
    }

    private readonly FakeClock _clock = new();
    private readonly FakeEngine _engine;
    private readonly ShakyEngine _shaky;
    private readonly FakeHost _host;
    private readonly ShakyJournal _journal = new();
    private readonly ContainerLocks _locks = new();
    private readonly FakeProbe _probe = new();
    private readonly Lines<PortChanger> _log = new();

    public PortChangerLeftoversTests()
    {
        _engine = new FakeEngine(_clock) { OnCreate = b => b.Listens = [5432] };
        _shaky = new ShakyEngine(_engine);
        _host = new FakeHost(_engine);
        _engine.Images["postgres:18"] = DockerFixtures.Json("image-postgres.json").AsObject();
        _engine.Images["alpine:3.20"] = ContainerSettingsJsonTests.Image("sha256:" + new string('a', 64), new JsonObject
        {
            ["Env"] = new JsonArray("PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"),
            ["Cmd"] = new JsonArray("/bin/sh"),
        });
    }

    private PortChanger Changer()
    {
        PortChanger? changer = null;
        var updater = new ContainerUpdater(TestEngines.Home(recreate: _shaky), _locks, new Lazy<PortChanger>(() => changer!), null!, NullLogger<ContainerUpdater>.Instance);
        changer = new PortChanger(TestEngines.Home(recreate: _shaky), _journal, _locks, _host, _host, _host, _host, _host, new GitberthOptions { DataDir = Path.GetTempPath() },
            _log, _clock, updater, _probe);
        return changer;
    }

    private FakeEngine.Box Postgres(bool running = true, Action<JsonObject>? change = null)
    {
        var inspect = DockerFixtures.Inspect("postgres");
        inspect["HostConfig"]!["NetworkMode"] = "gitberth";
        if (running)
        {
            inspect["State"]!["Running"] = true;
            inspect["State"]!["Status"] = "running";
            inspect["State"]!["ExitCode"] = 0;
            inspect["State"]!["StartedAt"] = "2026-11-01T10:00:00Z";
        }
        change?.Invoke(inspect);
        var box = _engine.Add(inspect);
        box.Listens = [5432];
        return box;
    }

    private async Task<ContainerEditRequest> EditAsync(string container, Func<ContainerSettings, ContainerSettings> change, ChangeKind kind = ChangeKind.Settings)
    {
        var inspect = (await _engine.InspectContainerAsync(container, default))!;
        var loaded = ContainerSettingsJson.Read(inspect, await _engine.InspectImageAsync((string)inspect["Image"]!, default));
        return new ContainerEditRequest { ContainerId = _engine.Get(container).Id, Loaded = loaded, Wanted = change(loaded), Kind = kind };
    }

    private static ContainerSettings WithEnv(ContainerSettings s, string key, string value) =>
        s with { Env = [.. s.Env.Where(e => e.Key != key), new EnvSetting(key, value)] };

    private static object? Private(string method, params object?[] args) =>
        typeof(PortChanger).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);

    [Fact]
    public void Each_kind_of_change_has_its_own_words_and_a_refusal_names_the_one_port_it_could_be()
    {
        Assert.Equal(["An update of postgres", "A rollback of postgres", "Creating postgres"],
            new[] { ChangeKind.Update, ChangeKind.Rollback, ChangeKind.Create }.Select(k => PortChanger.On(k, "postgres")));
        Assert.Equal(["update", "rollback", "creation"], new[] { ChangeKind.Update, ChangeKind.Rollback, ChangeKind.Create }.Select(PortChanger.Noun));
        Assert.Equal(["Changing the ports of postgres", "Changing postgres's settings", "Updating postgres", "Rolling postgres back", "Creating postgres"],
            new[] { ChangeKind.Ports, ChangeKind.Settings, ChangeKind.Update, ChangeKind.Rollback, ChangeKind.Create }.Select(k => (string)Private("Doing", k, "postgres")!));
        Assert.Equal(["updated postgres", "rolled postgres back"],
            new[] { ChangeKind.Update, ChangeKind.Rollback }.Select(k => (string)Private("Changed", k, "postgres")!));
        // A restart policy the journal can't read is no restart at all.
        Assert.Equal("""{"Name":"no"}""", ((JsonObject)Private("Policy", "{not json")!).ToJsonString());
        // Docker's refusal names no port: with one port asked for, it's that one.
        Assert.Equal(5432, PortChanger.PortIn("driver failed programming external connectivity: address already in use", [5432]));
    }

    [Fact]
    public async Task Plans_say_what_docker_or_the_image_cant_answer_and_what_a_change_of_network_or_memory_costs()
    {
        var box = Postgres();
        var changer = Changer();
        var request = await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/London"));

        // Docker doesn't answer, or the container is gone.
        _engine.Fail = (call, target) => call == "inspect" && target == "postgres" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Couldn't read postgres from Docker (context deadline exceeded).", (await changer.PlanAsync("postgres", request)).Blocked);
        _engine.Fail = null;
        Assert.Equal("There's no container called nothing-here.", (await changer.PlanAsync("nothing-here", request)).Blocked);

        // A network that's gone is left out.
        box.Endpoints["media"] = new JsonObject();
        Assert.Contains("Its network media no longer exists, so the new container leaves it out.", (await changer.PlanAsync("postgres", request)).Impact);

        // More memory in use than the new limit, and a move onto the host's network with a published port.
        var published = Postgres(change: i =>
        {
            i["Name"] = "/pg-two";
            i["Id"] = new string('b', 64);
            i["HostConfig"]!["PortBindings"] = JsonNode.Parse("""{"5432/tcp":[{"HostIp":"","HostPort":"5440"}]}""");
        });
        _engine.MemoryInUse["pg-two"] = 3UL << 30;
        var plan = await changer.PlanAsync("pg-two", await EditAsync("pg-two", s => s with { NetworkMode = "host", Resources = s.Resources with { MemoryBytes = 1L << 30 } }));
        Assert.Contains(plan.Impact, i => i.StartsWith("It leaves gitberth", StringComparison.Ordinal));
        Assert.Contains(plan.Impact, i => i.StartsWith("Its published ports go: on the host's network", StringComparison.Ordinal));
        Assert.Contains(plan.Impact, i => i.Contains("1 GiB", StringComparison.Ordinal));
        Assert.NotNull(published);
    }

    [Fact]
    public async Task A_databases_image_whose_major_version_cant_be_told_is_refused_and_one_on_its_volumes_isnt()
    {
        // postgres runs an image that says no major version, from a tag that says none either.
        static JsonObject Image(string id, params string[] tags) => new()
        {
            ["Id"] = id, ["RepoTags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]),
            ["Config"] = new JsonObject { ["Env"] = new JsonArray("PGDATA=/var/lib/postgresql/data"), ["Volumes"] = new JsonObject { ["/var/lib/postgresql/data"] = new JsonObject() } },
        };
        var runs = "sha256:" + new string('1', 64);
        _engine.Images["postgres:latest"] = Image(runs, "postgres:latest");
        _engine.Images["postgres:custom"] = Image("sha256:" + new string('2', 64), "postgres:custom");
        _engine.Images["postgres:18.2"] = Image("sha256:" + new string('3', 64), "postgres:18.2");
        Postgres(change: i =>
        {
            i["Image"] = runs;
            i["Config"]!["Image"] = "postgres:latest";
        });
        var changer = Changer();

        Assert.StartsWith("Gitberth can't tell which major version of", (await changer.PlanAsync("postgres", await EditAsync("postgres", s => s with { Image = "postgres:18.2" }))).Blocked);

        // Its tag says 18 by another name: the new tag must say it too.
        _engine.Images["postgres:latest"]["RepoTags"] = new JsonArray("postgres:latest", "postgres:18.1");
        Assert.StartsWith("postgres:custom may be another major version of", (await changer.PlanAsync("postgres", await EditAsync("postgres", s => s with { Image = "postgres:custom" }))).Blocked);

        // The same major version, on a volume moved with it: where the data is, is what the new mounts say.
        var moved = await changer.PlanAsync("postgres", await EditAsync("postgres", s => s with
        {
            Image = "postgres:18.2",
            Mounts = [new MountSetting(MountKind.Volume, "postgres-data", "/srv/pg")],
        }));
        Assert.StartsWith("postgres:18.2 keeps its data in /var/lib/postgresql/data, which none of postgres's volumes holds", moved.Blocked);
    }

    [Fact]
    public async Task An_image_that_cant_be_read_is_refused_by_the_plan_and_one_gone_since_by_the_change()
    {
        // sample-index runs an image this host can't describe: nothing can be moved to another image.
        var sample = DockerFixtures.Inspect("sample-index");
        sample["State"]!["Running"] = true;
        sample["State"]!["Status"] = "running";
        _engine.Add(sample).Listens = [80];
        var changer = Changer();
        Assert.Equal("Docker couldn't say what the image sample-index runs supplies, so its settings can't be moved to another image.",
            (await changer.PlanAsync("sample-index", await EditAsync("sample-index", s => s with { Image = "alpine:3.20" }))).Blocked);

        // postgres onto alpine: planned, then the image goes before the change, or Docker stops answering for it.
        Postgres();
        _engine.Images["postgres:18.9"] = (JsonObject)_engine.Images["postgres:18"].DeepClone();
        _engine.Images["postgres:18.9"]["Id"] = "sha256:" + new string('9', 64);
        var plan = await changer.PlanAsync("postgres", await EditAsync("postgres", s => s with { Image = "postgres:18.9" }));
        Assert.True(plan.CanApply, plan.Blocked);
        // The change looks again (the image's first read), then reads the image it's recreated on (its second).
        Func<string, Task<JsonObject?>?> Second(Func<Task<JsonObject?>> answer)
        {
            var reads = 0;
            return name => name == "postgres:18.9" && ++reads == 2 ? answer() : null;
        }
        _shaky.ImageRead = Second(() => Task.FromException<JsonObject?>(new EngineException(500, "context deadline exceeded")));
        Assert.Equal("Nothing changed. Couldn't read postgres from Docker (context deadline exceeded).", (await changer.ApplyAsync(plan)).Message);
        _shaky.ImageRead = Second(() => Task.FromResult<JsonObject?>(null));
        Assert.Equal("Nothing changed: postgres:18.9 isn't on this host any more.", (await changer.ApplyAsync(plan)).Message);
        _shaky.ImageRead = null;
    }

    [Fact]
    public async Task A_change_docker_the_probe_or_the_journal_refuses_changes_nothing_or_waits_for_the_owner()
    {
        Postgres();
        var changer = Changer();
        var plan = await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/London")));
        Assert.True(plan.CanApply, plan.Blocked);

        // Docker doesn't answer the look again.
        _engine.Fail = (call, target) => call == "inspect" && target == "postgres" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Nothing changed. Couldn't read postgres from Docker (context deadline exceeded).", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = null;

        // The probe of a new host port breaks.
        var ports = await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5433)]);
        _host.Probe = _ => throw new InvalidOperationException("the probe's helper went away");
        Assert.StartsWith("Nothing changed. Couldn't work out the change to postgres", (await changer.ApplyAsync(ports)).Message);
        _host.Probe = null;

        // The journal won't take the change's row: it doesn't begin.
        _journal.FailAdd = true;
        Assert.Equal("Nothing changed: Gitberth couldn't write the change down (database is locked).", (await changer.ApplyAsync(plan)).Message);
        Assert.True(_log.Has("Writing down the change on postgres failed"));
        _journal.FailAdd = false;

        // It takes the row but none of its steps: the change stops halfway, and the job says it failed.
        _journal.FailUpdate = true;
        var job = changer.Start(plan);
        var result = await job.Completion;
        Assert.Equal((PortChangeOutcome.NeedsDecision, "Changing postgres's settings failed: disk I/O error"), (result.Outcome, result.Message));
        Assert.True(_log.Has("Changing postgres's settings stopped halfway"));
        _journal.FailUpdate = false;
    }

    [Fact]
    public async Task A_change_that_passes_says_a_restart_policy_docker_refused_and_a_follower_that_breaks_is_only_logged()
    {
        var old = Postgres();
        var changer = Changer();
        changer.Ended += _ => throw new InvalidOperationException("the page that followed it is gone");
        // The new postgres's restart policy is the one update refused: the old one's is turned off first.
        var updates = 0;
        _engine.Fail = (call, target) => call == "update" && target == "postgres" && ++updates == 2 ? new EngineException(500, "cannot update a restarting container") : null;

        var result = await changer.ApplyAsync(await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/London"))));

        Assert.Equal(PortChangeOutcome.Done, result.Outcome);
        Assert.Contains("Its restart policy couldn't be set to unless-stopped (cannot update a restarting container); set it when you like.", result.Message);
        Assert.True(_log.Has("Following the end of the change on postgres failed"));
        Assert.NotEqual(old.Id, _engine.Get("postgres").Id);
    }

    [Fact]
    public async Task A_new_container_docker_cant_read_or_that_stops_at_its_health_url_puts_the_original_back()
    {
        var old = Postgres();
        string? made = null;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            made = b.Id;
        };
        var changer = Changer();
        _engine.Fail = (call, target) => call == "inspect" && target == made ? new EngineException(500, "context deadline exceeded") : null;

        var unread = await changer.ApplyAsync(await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/London"))));

        // Its check fails, and so does putting the original back: both stay for the owner.
        Assert.Equal(PortChangeOutcome.NeedsDecision, unread.Outcome);
        Assert.StartsWith("The new postgres failed, and the old one (postgres_old_", unread.Message);
        Assert.Contains("wasn't put back, because Docker didn't answer (context deadline exceeded)", unread.Message);
        _engine.Fail = null;
        Assert.Equal(PortChangeOutcome.RolledBack, (await changer.PutOriginalBackAsync("postgres")).Outcome);
        Assert.Equal(old.Id, _engine.Get("postgres").Id);

        // Its health URL doesn't answer, and it stops meanwhile.
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            b.ExitsAfter = TimeSpan.FromSeconds(20);
        };
        changer.StableFor = TimeSpan.FromSeconds(1);
        _probe.Answer = (_, _, _) => "http://postgres:5432/health answered HTTP 503";
        var request = await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/Paris")) with { HealthPath = "/health", WebPort = 5432 };
        var stopped = await changer.ApplyAsync(await changer.PlanAsync("postgres", request));
        Assert.StartsWith("The new postgres stopped while its health URL was checked (exit code 1).", stopped.Message);
    }

    [Fact]
    public async Task A_swap_docker_wont_finish_or_undo_waits_for_the_owner_and_a_slow_original_is_waited_for()
    {
        var old = Postgres();
        var changer = Changer();
        // The new container won't take the name, and the original won't take it back.
        _engine.Fail = (call, target) => call == "rename" && target == "postgres" ? new EngineException(500, "name is reserved") : null;
        var stuck = await changer.ApplyAsync(await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/London"))));
        Assert.Equal(PortChangeOutcome.NeedsDecision, stuck.Outcome);
        Assert.StartsWith("Couldn't give the new container the name postgres (name is reserved). The old postgres (postgres_old_", stuck.Message);
        // The owner's choices: Docker won't let the original have its name back, then doesn't answer at all.
        var putBack = await changer.PutOriginalBackAsync("postgres");
        Assert.Equal(PortChangeOutcome.NeedsDecision, putBack.Outcome);
        Assert.Contains("couldn't take its name back", putBack.Message);
        _engine.Fail = (call, target) => call == "inspect" && target == old.Id ? new EngineException(500, "context deadline exceeded") : null;
        Assert.StartsWith("Couldn't put the original postgres back: Docker didn't answer", (await changer.PutOriginalBackAsync("postgres")).Message);
        // Keeping the new one: it won't start.
        _engine.Fail = (call, _) => call == "start" ? new EngineException(500, "OCI runtime create failed") : null;
        Assert.StartsWith("Couldn't keep the new postgres: ", (await changer.KeepNewAsync("postgres")).Message);
        _engine.Fail = null;
        Assert.Equal(PortChangeOutcome.RolledBack, (await changer.PutOriginalBackAsync("postgres")).Outcome);

        // A new container slow to answer, whose first read Docker misses: it's waited for, and kept.
        string? made = null;
        var missed = false;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            b.ListenAfter = TimeSpan.FromSeconds(3);
            made = b.Id;
        };
        _engine.Fail = (call, target) =>
        {
            if (call != "inspect" || target != made || missed) return null;
            missed = true;
            return new EngineException(500, "context deadline exceeded");
        };
        Assert.Equal(PortChangeOutcome.Done, (await changer.ApplyAsync(await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "UTC"))))).Outcome);
        Assert.True(missed);
        _engine.Fail = null;

        // One that can't be read once its health URL answers: both are kept, and the original is put back by hand.
        var unreadable = false;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            made = b.Id;
        };
        _probe.Answer = (_, _, _) =>
        {
            unreadable = true;
            return null;
        };
        _engine.Fail = (call, target) => call == "inspect" && target == made && unreadable ? new EngineException(500, "context deadline exceeded") : null;
        var request = await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/Berlin")) with { HealthPath = "/health", WebPort = 5432 };
        var unread = await changer.ApplyAsync(await changer.PlanAsync("postgres", request));
        Assert.Equal(PortChangeOutcome.NeedsDecision, unread.Outcome);
        _engine.Fail = null;
        _probe.Answer = (_, _, _) => null;
        Assert.Equal(PortChangeOutcome.RolledBack, (await changer.PutOriginalBackAsync("postgres")).Outcome);

        // A new container that dies: the original comes back, takes a moment to answer again, and its log can't be read.
        var original = _engine.Get("postgres");
        original.ListenAfter = TimeSpan.Zero;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            b.ExitsAfter = TimeSpan.FromSeconds(1);
            original.ListenAfter = TimeSpan.FromSeconds(20);
        };
        _engine.Fail = (call, _) => call == "logs" ? new EngineException(500, "log driver doesn't read") : null;
        var failed = await changer.ApplyAsync(await changer.PlanAsync("postgres", await EditAsync("postgres", s => WithEnv(s, "TZ", "Europe/Paris"))));
        Assert.Equal(PortChangeOutcome.RolledBack, failed.Outcome);
        Assert.Null(failed.LastOutput);
        _engine.Fail = null;

        // A new container Docker started without the port it was asked to publish.
        original.ListenAfter = TimeSpan.Zero;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            b.HostConfig["PortBindings"] = new JsonObject();
        };
        var unpublished = await changer.ApplyAsync(await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5432)]));
        Assert.Equal(PortChangeOutcome.RolledBack, unpublished.Outcome);
        Assert.StartsWith("postgres didn't start with port 5432 published.", unpublished.Message);

        // A live change Docker can't be asked about again.
        var live = await changer.PlanAsync("postgres", await EditAsync("postgres", s => s with { Resources = s.Resources with { MemoryBytes = 1L << 30 } }));
        Assert.True(live.LiveOnly, live.Blocked);
        _engine.Fail = (call, target) => call == "inspect" && target == "postgres" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Nothing changed. Couldn't read postgres from Docker (context deadline exceeded).", (await changer.ApplyAsync(live)).Message);
        _engine.Fail = null;
    }

    // A running postgres's port change, cut short at a call as Gitberth stopping there would.
    private async Task<FakeEngine.Box> InterruptedAsync(string call, string target, bool afterItRan, bool running = true)
    {
        var old = Postgres(running);
        _engine.Hang = (call, target, afterItRan);
        var changer = Changer();
        _ = changer.ApplyAsync(await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5432)]));
        await _engine.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _engine.Hang = null;
        return old;
    }

    private PortChanger Restarted()
    {
        PortChanger? changer = null;
        var updater = new ContainerUpdater(TestEngines.Home(recreate: _shaky), new ContainerLocks(), new Lazy<PortChanger>(() => changer!), null!, NullLogger<ContainerUpdater>.Instance);
        return changer = new PortChanger(TestEngines.Home(recreate: _shaky), _journal, new ContainerLocks(), _host, _host, _host, _host, _host, new GitberthOptions { DataDir = Path.GetTempPath() },
            _log, _clock, updater, _probe);
    }

    [Fact]
    public async Task A_change_finished_after_a_restart_says_what_docker_refused_and_waits_when_both_run()
    {
        var old = await InterruptedAsync("start", "postgres", afterItRan: true);
        // The new one's restart policy and the original's removal are refused (the original's as gone: nothing to say).
        _engine.Fail = (call, target) => call == "update" ? new EngineException(500, "cannot update")
            : call == "remove" && target == old.Name ? new EngineException(404, "No such container") : null;
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Equal(ChangeOutcome.Done, row.Outcome);
        Assert.Contains("Its restart policy couldn't be set to unless-stopped (cannot update); set it when you like.", row.Notice);
        _engine.Fail = null;
    }

    [Fact]
    public async Task A_finish_after_a_restart_waits_for_the_owner_when_both_run_or_the_original_wont_go()
    {
        var old = await InterruptedAsync("start", "postgres", afterItRan: true);
        await _engine.StartAsync(old.Id, default);
        await Restarted().RecoverAsync();
        Assert.Equal(ChangeOutcome.NeedsDecision, _journal.Inner.Rows.Single().Outcome);
    }

    [Fact]
    public async Task A_finish_after_a_restart_names_an_original_docker_wont_remove()
    {
        var old = await InterruptedAsync("start", "postgres", afterItRan: true);
        _engine.Fail = (call, target) => call == "remove" && target == old.Name ? new EngineException(500, "removal already in progress") : null;
        await Restarted().RecoverAsync();
        Assert.Contains($"The original, {old.Name}, couldn't be removed (removal already in progress).", _journal.Inner.Rows.Single().Notice);
    }

    [Fact]
    public async Task A_restore_after_a_restart_that_docker_cant_finish_waits_for_the_owner()
    {
        // Stopped while the original stopped: put back, but the original won't start, and then Docker can't name it.
        var old = await InterruptedAsync("stop", "postgres", afterItRan: true);
        var refused = false;
        _engine.Fail = (call, target) =>
        {
            if (call == "start" && target == "postgres")
            {
                refused = true;
                return new EngineException(500, "OCI runtime create failed");
            }
            return call == "inspect" && target == old.Id && refused ? new EngineException(500, "context deadline exceeded") : null;
        };
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Equal(ChangeOutcome.NeedsDecision, row.Outcome);
        Assert.StartsWith($"Gitberth restarted while it recreated postgres, and the original ({PortChanger.OldNameFor("postgres", old.Id)}) didn't start again", row.Error);
        _engine.Fail = null;
    }

    [Theory]
    [InlineData(0, "wasn't put back, because the new one's restart policy couldn't be turned off")]
    [InlineData(1, "wasn't put back, because the new one didn't stop")]
    [InlineData(2, "Its restart policy couldn't be put back")]
    [InlineData(3, "couldn't take its name back")]
    public async Task A_restore_after_a_restart_says_which_of_its_steps_docker_refused(int step, string says)
    {
        // Cut short once the new container had the name: put back, with Docker refusing one of its steps.
        await InterruptedAsync("rename", "postgres", afterItRan: true);
        var updates = 0;
        _engine.Fail = (call, target) => (step, call) switch
        {
            (0, "update") => new EngineException(500, "busy"),
            (1, "stop") when target == "postgres" => new EngineException(500, "busy"),
            (2, "update") when ++updates == 2 => new EngineException(500, "busy"),
            (3, "rename") when target.StartsWith("postgres_new_", StringComparison.Ordinal) => new EngineException(409, "Conflict. The container name is already in use"),
            _ => null,
        };
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Contains(says, (row.Error ?? "") + (row.Notice ?? ""));
        _engine.Fail = null;
    }

    [Fact]
    public async Task A_change_cut_short_before_the_stop_tidies_up_and_says_what_wouldnt_go()
    {
        var old = await InterruptedAsync("update", "postgres", afterItRan: true);
        _engine.Fail = (call, target) => call == "remove" ? new EngineException(500, "removal already in progress")
            : call == "update" && target == "postgres" ? new EngineException(500, "cannot update") : null;
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Equal(ChangeOutcome.NothingChanged, row.Outcome);
        Assert.Contains("couldn't be removed (removal already in progress)", row.Notice);
        Assert.Contains("Its restart policy couldn't be put back (cannot update)", row.Notice);
        Assert.Equal(old.Id, _engine.Get("postgres").Id);
        _engine.Fail = null;
    }

    [Fact]
    public async Task A_change_waiting_for_a_first_start_follows_a_new_container_thats_gone_renamed_or_unreadable()
    {
        var old = Postgres(running: false);
        string? made = null;
        _engine.OnCreate = b =>
        {
            b.Listens = [5432];
            made = b.Id;
        };
        var changer = Changer();
        Assert.Equal(PortChangeOutcome.WaitsForStart, (await changer.ApplyAsync(await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5432)]))).Outcome);

        // Docker can't be read: the timer's look is only logged, a start's check says nothing, and a start is held up.
        _engine.Fail = (call, target) => call == "inspect" && target == made ? new EngineException(500, "context deadline exceeded") : null;
        await changer.CheckWaitingAsync();
        Assert.True(_log.Has("Couldn't look at postgres's first start since its port change"));
        _engine.Fail = (call, target) => call == "inspect" && target == old.Id ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Null(await changer.ContainerStartedAsync("postgres"));
        Assert.True(_log.Has("Couldn't check postgres's start after its port change"));
        _engine.Fail = (call, target) => call == "inspect" && target == "postgres" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Couldn't check postgres with Docker (context deadline exceeded).", await changer.WhyNotStartAsync("postgres"));

        // The new container renamed and started outside Gitberth: it isn't the one the change made.
        _engine.Fail = null;
        await _engine.RenameAsync(made!, "pg-elsewhere", default);
        await _engine.StartAsync(made!, default);
        var notOurs = await changer.ContainerStartedAsync("postgres");
        Assert.Equal(PortChangeOutcome.NeedsDecision, notOurs!.Outcome);
        Assert.Equal("The container now called postgres isn't the one its port change made.", notOurs.Message);
    }

    private static JsonObject Renamed(JsonObject inspect, string name)
    {
        inspect["Name"] = "/" + name;
        inspect["Id"] = new string('c', 64);
        return inspect;
    }

    [Fact]
    public async Task A_change_waiting_for_a_first_start_whose_new_container_is_gone_keeps_the_original_alone()
    {
        Postgres(running: false);
        string? made = null;
        _engine.OnCreate = b => made = b.Id;
        var changer = Changer();
        await changer.ApplyAsync(await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5432)]));
        // Docker says it's gone.
        _engine.Fail = (call, target) => call == "inspect" && target == made ? new EngineException(404, "No such container") : null;
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Equal(ChangeOutcome.NeedsDecision, row.Outcome);
        Assert.StartsWith("The new postgres is gone; the original is kept as postgres_old_", row.Error);
        Assert.Contains("Only postgres_old_", row.Notice);
        _engine.Fail = null;
    }

    [Fact]
    public async Task A_rollback_cut_short_puts_the_original_back_started_only_when_it_ran()
    {
        var old = Postgres(running: false);
        // The new container never ran.
        var temp = Postgres(running: false, i =>
        {
            Renamed(i, PortChanger.TempNameFor("postgres", "0ebf31bbcd07aaaa"));
            i["State"]!["StartedAt"] = "0001-01-01T00:00:00Z";
        });
        await _journal.Inner.AddAsync(new ContainerChange
        {
            ContainerName = "postgres", Summary = "published 5432/tcp on the LAN", OldId = old.Id, OldName = PortChanger.OldNameFor("postgres", old.Id),
            TempName = temp.Name, NewId = temp.Id, WasRunning = false, OldRestartPolicy = """{"Name":"unless-stopped","MaximumRetryCount":0}""",
            Step = ChangeStep.RollingBack,
        }, default);
        await Restarted().RecoverAsync();
        Assert.Equal(ChangeOutcome.RolledBack, _journal.Inner.Rows.Single().Outcome);
        Assert.Equal((old.Id, false), (_engine.Get("postgres").Id, _engine.Get("postgres").Running));
    }

    [Fact]
    public async Task Gone_containers_leave_a_decision_with_neither_kept()
    {
        var old = await InterruptedAsync("start", "postgres", afterItRan: true);
        foreach (var box in _engine.Boxes.ToList()) await _engine.RemoveAsync(box.Id, true, default);
        await Restarted().RecoverAsync();
        var row = _journal.Inner.Rows.Single();
        Assert.Equal(ChangeOutcome.NeedsDecision, row.Outcome);
        Assert.EndsWith("Neither container is left.", row.Notice);
        Assert.NotNull(old);
    }

    /// <summary>An Engine API nobody calls: the watcher's starts come from the test.</summary>
    private sealed class NoEngine : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing here asks Docker for its events.");
    }

    [Fact]
    public async Task The_watcher_follows_a_first_start_says_what_came_of_it_and_only_logs_a_look_that_breaks()
    {
        Postgres(running: false);
        var changer = Changer();
        await changer.ApplyAsync(await changer.PlanAsync("postgres", [new PortRule(5432, "tcp", PortAccess.Lan, 5432)]));
        using var api = new DockerApi("unix:///var/run/docker.sock", new NoEngine());
        var events = new ContainerEventWatcher(TestEngines.Home(api: api), new StatsStore(new GitberthOptions { DataDir = Path.GetTempPath() }), NullLogger<ContainerEventWatcher>.Instance);
        var log = new Lines<PortChangeWatcher>();
        var watcher = new PortChangeWatcher(changer, events, log);
        await watcher.StartAsync(default);
        var listening = typeof(ContainerEventWatcher).GetField(nameof(ContainerEventWatcher.Started), BindingFlags.NonPublic | BindingFlags.Instance)!;
        await Eventually.UntilAsync(() => listening.GetValue(events) is not null, "the watcher listens for starts");
        var at = DateTime.UtcNow;
        void Start() => events.Heard(new ContainerEvent(at = at.AddSeconds(1), _engine.Get("postgres").Id, "postgres", "start"), at);

        // The journal can't be read: only logged. A look Gitberth's stopping ends: nothing to say.
        _journal.ReadFails = new InvalidOperationException("no such table: ContainerChanges");
        Start();
        await Eventually.UntilAsync(() => log.Has("Checking the start of postgres after its port change failed"), "the broken look is logged");
        _journal.ReadFails = new OperationCanceledException();
        var reads = _journal.Reads;
        Start();
        await Eventually.UntilAsync(() => _journal.Reads > reads, "the start is looked at");
        _journal.ReadFails = null;

        // Started: its checks pass, and the change is done.
        await _engine.StartAsync("postgres", default);
        Start();
        await Eventually.UntilAsync(() => log.Has("postgres started after its port change"), "the start's result is logged");
        await watcher.StopAsync(default);
    }

    [Fact]
    public async Task The_watchers_timed_look_that_fails_is_logged_and_it_goes_on_until_gitberth_stops()
    {
        using var api = new DockerApi("unix:///var/run/docker.sock", new NoEngine());
        var events = new ContainerEventWatcher(TestEngines.Home(api: api), new StatsStore(new GitberthOptions { DataDir = Path.GetTempPath() }), NullLogger<ContainerEventWatcher>.Instance);
        var log = new Lines<PortChangeWatcher>();
        var watcher = new PortChangeWatcher(Changer(), events, log) { LookEvery = TimeSpan.FromMilliseconds(20) };
        _journal.ReadFails = new InvalidOperationException("no such table: ContainerChanges");

        await watcher.StartAsync(default);
        await Eventually.UntilAsync(() => log.Has("Looking at the port changes that wait for a start failed"), "the failed look is logged");
        await watcher.StopAsync(default);
        Assert.True(watcher.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task An_image_change_whose_release_command_cant_run_changes_nothing()
    {
        // An app of a registry's image, on CT 101's sample-index, with a release command; Docker won't make its one-off container.
        await using var page = new PageRig();
        await page.Rig.AddAsync(new Gitberth.Data.AppDefinition
        {
            Name = "Shop", Slug = "shop", Source = AppSource.Registry, Container = "sample-index", ReleaseCommand = "bin/migrate", CurrentImage = "nginx:stable-alpine",
        });
        var inspect = page.Rig.Engine.Inspect("sample-index");
        page.Rig.Engine.Images[(string)inspect["Image"]!] = ContainerSettingsJsonTests.Image((string)inspect["Image"]!, new JsonObject { ["Cmd"] = new JsonArray("nginx") });
        page.Rig.Engine.Images["nginx:1.29"] = ContainerSettingsJsonTests.Image("sha256:" + new string('7', 64), new JsonObject { ["Cmd"] = new JsonArray("nginx") });
        var changer = page.Services.GetRequiredService<PortChanger>();
        var loaded = ContainerSettingsJson.Read(inspect, page.Rig.Engine.Images[(string)inspect["Image"]!]);
        var plan = await changer.PlanAsync("sample-index", new ContainerEditRequest
        {
            ContainerId = (string)inspect["Id"]!, Loaded = loaded, Wanted = loaded with { Image = "nginx:1.29" },
        });
        Assert.True(plan.CanApply, plan.Blocked);

        var result = await changer.ApplyAsync(plan);

        Assert.Equal(PortChangeOutcome.NothingChanged, result.Outcome);
        Assert.StartsWith("Nothing changed: its release command couldn't run (Docker refused the container to run it in", result.Message);
    }

    [Fact]
    public async Task A_create_docker_refuses_at_any_step_makes_nothing_and_says_why()
    {
        var changer = Changer();
        NewContainerRequest Request(string name, bool start = true, params MountSetting[] mounts) => new()
        {
            Name = name,
            Start = start,
            Settings = new ContainerSettings
            {
                Image = "alpine:3.20", Command = ["httpd", "-f"], Ports = start ? [new PortRule(80, "tcp", PortAccess.Lan, 9300)] : [], Mounts = mounts,
                Restart = new RestartSetting("unless-stopped"),
            },
            Networks = [new NetworkJoin("gitberth", [name])],
        };

        // Docker doesn't answer the look.
        _engine.Fail = (call, target) => call == "inspect" && target == "gb-web" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Couldn't read gb-web from Docker (context deadline exceeded).", (await changer.PlanCreateAsync(Request("gb-web"))).Blocked);
        _engine.Fail = null;
        var plan = await changer.PlanCreateAsync(Request("gb-web"));
        _engine.Fail = (call, target) => call == "inspect" && target == "gb-web" ? new EngineException(500, "context deadline exceeded") : null;
        Assert.Equal("Nothing was created. Couldn't read gb-web from Docker (context deadline exceeded).", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = null;

        // A volume left by an app that was here before: named with its age, and a database's refused unless its data is wanted.
        _shaky.VolumeInfo["gb-web-data"] = new JsonObject { ["CreatedAt"] = _clock.GetUtcNow().AddMinutes(-20).ToString("O") };
        _shaky.VolumeInfo["gb-web-cache"] = new JsonObject { ["CreatedAt"] = _clock.GetUtcNow().AddHours(-5).ToString("O") };
        _shaky.VolumeInfo["gb-web-logs"] = new JsonObject { ["CreatedAt"] = _clock.GetUtcNow().AddDays(-3).ToString("O") };
        var left = await changer.PlanCreateAsync(Request("gb-web", true, new MountSetting(MountKind.Volume, "gb-web-data", "/data"),
            new MountSetting(MountKind.Volume, "gb-web-cache", "/cache"), new MountSetting(MountKind.Volume, "gb-web-logs", "/logs")));
        Assert.Contains("The volume gb-web-data (made less than an hour ago) is left from an app that was here before: gb-web uses it as it is, with its data.", left.Impact);
        Assert.Contains(left.Impact, i => i.StartsWith("The volume gb-web-cache (made 5 h ago)", StringComparison.Ordinal));
        Assert.Contains(left.Impact, i => i.StartsWith("The volume gb-web-logs (made 3 days ago)", StringComparison.Ordinal));
        var database = Request("gb-pg", true, new MountSetting(MountKind.Volume, "gb-web-data", "/var/lib/postgresql/data")) is var r
            ? r with { Settings = r.Settings with { Image = "postgres:18", Command = null } } : null;
        Assert.StartsWith("The volume gb-web-data (made less than an hour ago) is left from an app that was here before, and holds its data",
            (await changer.PlanCreateAsync(database!)).Blocked);

        // The probe breaks.
        _host.Probe = _ => throw new InvalidOperationException("the probe's helper went away");
        Assert.Equal("Port 9300 is taken (the probe's helper went away). Nothing was created.", (await changer.ApplyAsync(plan)).Message);
        _host.Probe = null;

        // Docker refuses the create, or its answer is lost and the one it made won't go.
        _engine.Fail = (call, _) => call == "create" ? new EngineException(500, "no space left on device") : null;
        Assert.Equal("Nothing was created: Docker refused it (no space left on device).", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = (call, _) => call == "create" ? new EngineException(409, "Conflict. The container name \"/gb-web\" is already in use") : null;
        Assert.Equal("Nothing was created: another container is already called gb-web.", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = (call, _) => call == "remove" ? new EngineException(500, "removal already in progress") : null;
        _engine.FailAfter = (call, _) => call == "create" ? new EngineException(0, "The response ended prematurely.") : null;
        Assert.Equal("Nothing was created: Docker refused it (The response ended prematurely.). The container Docker may have made couldn't be removed "
            + "(removal already in progress): remove gb-web when you like.", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = null;
        _engine.FailAfter = null;
        await _engine.RemoveAsync("gb-web", true, default);
        // Its answer lost, and Docker doesn't say what it made.
        var made = false;
        _engine.FailAfter = (call, _) =>
        {
            if (call != "create") return null;
            made = true;
            return new EngineException(0, "The response ended prematurely.");
        };
        _engine.Fail = (call, target) => call == "inspect" && target == "gb-web" && made ? new EngineException(500, "context deadline exceeded") : null;
        Assert.EndsWith("Docker didn't say whether it made gb-web (context deadline exceeded).", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = null;
        _engine.FailAfter = null;
        await _engine.RemoveAsync("gb-web", true, default);

        // It won't start.
        _engine.Fail = (call, _) => call == "start" ? new EngineException(500, "OCI runtime create failed: exec: \"httpd\": not found") : null;
        Assert.StartsWith("gb-web didn't start (OCI runtime create failed", (await changer.ApplyAsync(plan)).Message);
        _engine.Fail = null;

        // It runs, but its restart policy is refused; one not started gets its policy alone, refused too.
        _engine.OnCreate = b => b.Listens = [80];
        _engine.Fail = (call, _) => call == "update" ? new EngineException(500, "cannot update") : null;
        Assert.EndsWith("Its restart policy couldn't be set to unless-stopped (cannot update); set it when you like.", (await changer.ApplyAsync(plan)).Message);
        Assert.Equal("gb-idle is created, not started. Its restart policy couldn't be set (cannot update); set it when you like.",
            (await changer.ApplyAsync(await changer.PlanCreateAsync(Request("gb-idle", start: false)))).Message);
        _engine.Fail = null;
        Assert.Equal("gb-quiet is created, not started.", (await changer.ApplyAsync(await changer.PlanCreateAsync(Request("gb-quiet", start: false)))).Message);
    }
}
