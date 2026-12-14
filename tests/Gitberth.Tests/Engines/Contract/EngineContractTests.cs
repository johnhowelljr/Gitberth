using System.Formats.Tar;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Network;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Gitberth.Tests.Engines.Contract;

/// <summary>
/// A test of the engine contract: skipped unless its class's engine is named (<see cref="IContractClass.NotRun"/>), and on
/// an engine that can't do what it <see cref="Needs"/>.
/// </summary>
[XunitTestCaseDiscoverer("Gitberth.Tests.Engines.Contract.ContractFactDiscoverer", "Gitberth.Tests")]
public sealed class ContractFactAttribute : FactAttribute
{
    /// <summary>The variable that names the home engine, in DOCKER_HOST form: unix:///var/run/docker.sock, tcp://10.1.1.80:2375.</summary>
    public const string Variable = "GITBERTH_CONTRACT_ENDPOINT";

    /// <summary>What the engine must be able to do for the test to run on it.</summary>
    public EngineCan Needs { get; set; }

    /// <summary>The home engine's address the variable gives; null when it isn't set.</summary>
    public static string? Endpoint => Environment.GetEnvironmentVariable(Variable)?.Trim() is { Length: > 0 } endpoint ? endpoint : null;
}

/// <summary>What a contract class says of its engine before any test runs, for <see cref="ContractFactDiscoverer"/>.</summary>
public interface IContractClass
{
    /// <summary>Why the class's tests don't run here (its engine isn't named); null when they do.</summary>
    static abstract string? NotRun { get; }

    /// <summary>What its engine can do: a test that needs more is skipped on it.</summary>
    static abstract EngineCan Can { get; }
}

/// <summary>A [ContractFact]'s test case, skipped as <see cref="ContractTestCase"/> says.</summary>
public sealed class ContractFactDiscoverer(IMessageSink diagnosticMessageSink) : IXunitTestCaseDiscoverer
{
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute) =>
        [new ContractTestCase(diagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod)];
}

/// <summary>
/// A contract test as its class runs it: skipped when the class's engine isn't named, and when the engine can't do what the
/// test needs (its <see cref="ContractFactAttribute.Needs"/> against the class's <see cref="IContractClass.Can"/>).
/// </summary>
public sealed class ContractTestCase : XunitTestCase
{
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public ContractTestCase()
    {
    }

    public ContractTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay, TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod) : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    protected override string? GetSkipReason(IAttributeInfo factAttribute) =>
        base.GetSkipReason(factAttribute)
        ?? SkipReasonFor(TestMethod.TestClass.Class.ToRuntimeType(), factAttribute.GetNamedArgument<EngineCan>(nameof(ContractFactAttribute.Needs)));

    /// <summary>Why a test that needs <paramref name="needs"/> doesn't run in <paramref name="type"/>; null when it does.</summary>
    internal static string? SkipReasonFor(Type type, EngineCan needs)
    {
        if (type.GetProperty(nameof(IContractClass.NotRun), BindingFlags.Public | BindingFlags.Static) is not { } notRun
            || type.GetProperty(nameof(IContractClass.Can), BindingFlags.Public | BindingFlags.Static) is not { } can)
            return $"{type.Name} doesn't say which engine it runs against ({nameof(IContractClass)}).";
        if (notRun.GetValue(null) is string why) return why;
        var missing = needs & ~(EngineCan)can.GetValue(null)!;
        return missing == EngineCan.None ? null : $"Its engine can't do what this needs ({missing}).";
    }
}

/// <summary>A container a test looks at: its ID, its name, and the run whose gbcontract label it has.</summary>
public sealed record ContractContainer(string Id, string Name, string Run);

/// <summary>
/// The engine a contract class runs against (its class fixture), made once when the class's engine is named. On an engine
/// that makes containers, busybox:1.37 is pulled through its API when the engine hasn't got it, and removed again at the end
/// when this run pulled it; on one that can't, the rig makes a container of its own outside the engine's faces
/// (<see cref="Subject"/>) for the tests that only look at one.
/// </summary>
public abstract class ContractEngine : IAsyncLifetime
{
    /// <summary>The image every contract container runs.</summary>
    public const string Busybox = "busybox:1.37";

    private IEngine? _engine;
    private bool _pulled;

    /// <summary>The engine under test.</summary>
    public IEngine Engine => _engine ?? throw new InvalidOperationException("The engine isn't named: there's no engine to test.");

    /// <summary>The rig's own container, for an engine that can't make one: null otherwise.</summary>
    public virtual ContractContainer? Subject => null;

    /// <summary>
    /// Whether the tests make their own containers through the engine's faces, from Docker's create body (Recreate): an
    /// engine that makes containers that way; else they look at the rig's own (<see cref="Subject"/>).
    /// </summary>
    public virtual bool MakesContainers => Engine.Can.HasFlag(EngineCan.Creates);

    /// <summary>Where the engine is, from its variable; null when it isn't named, and nothing is made.</summary>
    protected virtual string? Target => ContractFactAttribute.Endpoint;

    /// <summary>The engine at <paramref name="target"/>, made as Gitberth makes it.</summary>
    protected abstract Task<IEngine> MakeAsync(string target);

    /// <summary>What the tests need on the engine before they run: busybox, on an engine that makes containers.</summary>
    protected virtual async Task PrepareAsync()
    {
        if (await Engine.Api.InspectImageAsync(Busybox) is not null) return;
        await Engine.Api.PullImageAsync("busybox", "1.37", null);
        _pulled = true;
    }

    /// <summary>Takes away what <see cref="PrepareAsync"/> made.</summary>
    protected virtual async Task CleanUpAsync()
    {
        try
        {
            if (_pulled) await Engine.Api.RemoveImageAsync(Busybox);
        }
        catch (DockerApiException)
        {
            // Still in use, by a container something else made: it stays.
        }
    }

    /// <summary>Lets go of what <see cref="MakeAsync"/> made, once the class's tests are done.</summary>
    protected virtual void Release()
    {
    }

    public async Task InitializeAsync()
    {
        if (Target is not { } target) return;
        _engine = await MakeAsync(target);
        await PrepareAsync();
    }

    public async Task DisposeAsync()
    {
        if (_engine is null) return;
        try
        {
            await CleanUpAsync();
        }
        finally
        {
            Release();
        }
    }
}

/// <summary>
/// The engine contract: what every engine must do, through the faces Gitberth reaches it by (an <see cref="IEngine"/>'s
/// Api, Cli and Recreate) and nothing else. Each engine runs it from a class of its own (<see cref="HomeEngineContractTests"/>,
/// <see cref="ProxmoxContractTests"/>) against a real engine, which the class's variables name; a test of something the
/// engine can't do (<see cref="EngineCan"/>) is skipped on it. Everything a test makes is named gbcontract-&lt;run&gt;-…, its
/// volumes too, and goes when the test ends, whatever happened. The tests that only look at a container use one of their
/// own where the engine makes containers, and the rig's where it doesn't.
/// </summary>
public abstract class EngineContractTests(ContractEngine rig) : IAsyncLifetime
{
    private const string Prefix = "gbcontract-";

    // What a contract container runs unless a test says otherwise.
    private static readonly string[] Sleep = ["sleep", "300"];

    // A container that stops as soon as it's asked to: a shell as the first process ignores SIGTERM unless it traps it.
    private static readonly string[] StopsWhenAsked = ["sh", "-c", "trap 'exit 0' TERM; while :; do sleep 1; done"];

    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _containers = [];
    private readonly List<string> _volumes = [];

    /// <summary>The kind of engine the class runs against.</summary>
    protected abstract EngineKind Kind { get; }

    private IEngine Engine => rig.Engine;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (rig.MakesContainers)
            foreach (var name in _containers)
            {
                try
                {
                    await Engine.Recreate.RemoveAsync(name, force: true, default);
                }
                catch (EngineException ex) when (ex.NotFound)
                {
                }
            }
        if (Engine.Can.HasFlag(EngineCan.SharedVolumes))
            foreach (var volume in _volumes) await Engine.Api.RemoveVolumeAsync(volume);
    }

    [ContractFact]
    public async Task Says_its_version_and_kind()
    {
        var version = await Engine.Recreate.VersionAsync(default);

        Assert.NotEmpty(version.Version);
        Assert.True(version.AtLeast(1, 44), $"API {version.ApiVersion}: changing containers needs 1.44 or later.");
        Assert.Equal(version.Version, await Engine.Api.EngineVersionAsync());
        Assert.Equal(version.ApiVersion, (await Engine.Api.ApiVersionAsync()).ToString(2));
        await Eventually.UntilAsync(() => Engine.Kind == Kind, $"the engine to say it's {Kind}");
        Assert.NotEmpty(Engine.Id);
        Assert.NotEmpty(Engine.Name);
        var info = await Engine.Cli.GetInfoAsync();
        Assert.Null(info.Error);
        Assert.Equal(version.Version, info.ServerVersion);
    }

    [ContractFact]
    public async Task Lists_and_inspects_a_container_by_its_id_a_short_id_and_its_name()
    {
        var c = await RunningAsync("listed");

        var row = Assert.Single(await Engine.Api.ListAllAsync(), x => x.Id == c.Id);
        Assert.Equal((c.Name, "running", c.Run), (row.Name, row.State, row.Labels.GetValueOrDefault("gbcontract")));
        Assert.Contains(await Engine.Api.ListRunningAsync(), x => x.Id == c.Id);
        Assert.Contains(await Engine.Api.ListContainersAsync(), x => x.Id == c.Id && x.Running && x.Name == c.Name);
        Assert.Contains(await Engine.Recreate.ListContainersAsync(default), x => Str(x, "Id") == c.Id);
        Assert.Contains(await Engine.Containers.ListAsync(TimeSpan.Zero), x => x.Id == c.Id);
        var (listed, error) = await Engine.Cli.ListContainersAsync(managedOnly: false);
        Assert.Null(error);
        Assert.Equal(c.Id, Assert.Single(listed, x => x.Name == c.Name).Id);

        foreach (var key in new[] { c.Id, c.Id[..12], c.Name })
        {
            var inspect = await InspectAsync(key);
            Assert.Equal((c.Id, c.Name, true), (Str(inspect, "Id"), Str(inspect, "Name").TrimStart('/'), Running(inspect)));
            Assert.Equal(c.Run, Str(inspect["Config"]?["Labels"], "gbcontract"));
        }
        Assert.Equal(c.Id, Str(await Engine.Recreate.InspectContainerAsync(c.Id, default), "Id"));
        var details = Assert.Single(await Engine.Cli.InspectContainersAsync([c.Name]));
        Assert.Equal((c.Id, true), (details.Id, details.Running));
        Assert.True(await Engine.Cli.ContainerExistsAsync(c.Name));
        Assert.NotNull(await Engine.Cli.StartedAtAsync(c.Name));
    }

    [ContractFact]
    public async Task Stops_starts_and_restarts_a_container_through_its_faces()
    {
        var c = await RunningAsync("power", command: StopsWhenAsked);

        Assert.True((await Engine.Cli.StopAsync(c.Name, 5)).Ok);
        Assert.False((await Engine.Cli.InspectStateAsync(c.Name))?.Running);
        Assert.False(Running(await InspectAsync(c.Id)));
        // One that isn't running stops without complaint, and one that runs starts without complaint.
        await Engine.Api.StopContainerAsync(c.Id, 5);
        Assert.True((await Engine.Cli.StartAsync(c.Name)).Ok);
        Assert.True(Running(await InspectAsync(c.Id)));
        await Engine.Api.StartContainerAsync(c.Id);

        var before = StartedAt(await InspectAsync(c.Id));
        Assert.True((await Engine.Cli.RestartAsync(c.Name)).Ok);
        var restarted = await InspectAsync(c.Id);
        Assert.True(Running(restarted));
        Assert.True(StartedAt(restarted) > before, $"It started at {before:O}, and again at {StartedAt(restarted):O}.");
        Assert.NotNull(await Engine.Cli.StartedAtAsync(c.Name));

        await Engine.Api.StopContainerAsync(c.Id, 5);
        Assert.False(Running(await InspectAsync(c.Id)));
    }

    [ContractFact(Needs = EngineCan.OwnLanAddress)]
    public async Task Its_ports_are_published_on_its_own_address()
    {
        // Its app listens on 8080 (where the rig made it, its notes say so).
        var c = await RunningAsync("ported", new JsonObject { ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() } });

        var inspect = await Eventually.UntilAsync(async () => await InspectAsync(c.Id) is var i && Str(i["NetworkSettings"], "IPAddress").Length > 0 ? i : null,
            "an address of its own");
        var address = Str(inspect["NetworkSettings"], "IPAddress");
        var published = Assert.IsType<JsonArray>(inspect["NetworkSettings"]?["Ports"]?["8080/tcp"]);
        Assert.Contains(published, p => Str(p, "HostIp") == address && Str(p, "HostPort") == "8080");
        Assert.Contains((await Engine.Api.ListContainersAsync()).Single(x => x.Id == c.Id).Ports, p => p.Ip == address && p is { PrivatePort: 8080, PublicPort: 8080 });
        var (listed, _) = await Engine.Cli.ListContainersAsync(managedOnly: false);
        Assert.Contains(DockerCli.ParsePortBindings(Assert.Single(listed, x => x.Name == c.Name).Ports), p => p.HostIp == address && p is { HostPort: 8080, ContainerPort: 8080 });
    }

    [ContractFact(Needs = EngineCan.Creates)]
    public async Task Creates_starts_inspects_stops_and_removes_a_container()
    {
        var name = Name("life");

        var id = await CreateAsync(name);
        var made = await InspectAsync(name);
        Assert.Equal(id, Str(made, "Id"));
        Assert.Equal(name, Str(made, "Name").TrimStart('/'));
        // The image it was made from; an engine may write its name in full (Podman: docker.io/library/busybox:1.37).
        Assert.Equal(ImageReference.Parse(ContractEngine.Busybox)!.Canonical, ImageReference.Parse(Str(made["Config"], "Image"))?.Canonical);
        Assert.Equal(new[] { "sleep", "300" }, Strings(made["Config"]?["Cmd"]));
        Assert.False(Running(made));

        await Engine.Recreate.StartAsync(id, default);
        Assert.True(Running(await InspectAsync(id)));
        Assert.True((await Engine.Cli.InspectStateAsync(name))?.Running);

        await Engine.Recreate.StopAsync(id, 1, default);
        Assert.False(Running(await InspectAsync(id)));

        await Engine.Recreate.RemoveAsync(id, force: false, default);
        Assert.Null(await Engine.Api.InspectContainerAsync(id));
        Assert.Null(await Engine.Api.InspectContainerAsync(name));
    }

    [ContractFact(Needs = EngineCan.Creates)]
    public async Task Its_environment_shows_in_inspect()
    {
        var name = Name("env");

        await CreateAsync(name, new JsonObject { ["Env"] = new JsonArray("GBCONTRACT_GREETING=hello there", "GBCONTRACT_EMPTY=") });

        var env = Strings((await InspectAsync(name))["Config"]?["Env"]);
        Assert.Contains("GBCONTRACT_GREETING=hello there", env);
        Assert.Contains("GBCONTRACT_EMPTY=", env);
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.PublishHostPorts)]
    public async Task A_published_port_shows_in_inspect()
    {
        var name = Name("port");

        // Published on a host port the engine picks.
        var id = await RunAsync(name, new JsonObject
        {
            ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
            ["HostConfig"] = new JsonObject
            {
                ["PortBindings"] = new JsonObject { ["8080/tcp"] = new JsonArray(new JsonObject { ["HostPort"] = "" }) },
            },
        });

        var inspect = await InspectAsync(id);
        Assert.NotNull(inspect["HostConfig"]?["PortBindings"]?["8080/tcp"]);
        var published = Assert.IsType<JsonArray>(inspect["NetworkSettings"]?["Ports"]?["8080/tcp"]);
        Assert.Contains(published, p => int.TryParse(Str(p, "HostPort"), out var port) && port > 0);
        var (listed, error) = await Engine.Cli.ListContainersAsync(managedOnly: false);
        Assert.Null(error);
        var row = Assert.Single(listed, c => c.Name == name);
        Assert.Contains(DockerCli.ParsePortBindings(row.Ports), p => p.ContainerPort == 8080 && p.Protocol == "tcp" && p.HostPort > 0);
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.ExecAndFiles)]
    public async Task Exec_gives_its_output_and_exit_code()
    {
        var name = Name("exec");
        await RunAsync(name);

        using var stdout = new MemoryStream();
        var ran = await Engine.Api.ExecAsync(name, ["sh", "-c", "echo \"$GBCONTRACT_WORD\"; echo trouble >&2; exit 3"],
            new Dictionary<string, string> { ["GBCONTRACT_WORD"] = "hello" }, null, stdout);
        Assert.Equal(3, ran.ExitCode);
        Assert.Equal("hello\n", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.Equal("trouble", ran.StdErr);

        // What it's fed comes back.
        using var echoed = new MemoryStream();
        var fed = await Engine.Api.ExecAsync(name, ["cat"], null, new MemoryStream("fed through stdin"u8.ToArray()), echoed);
        Assert.Equal(0, fed.ExitCode);
        Assert.Equal("fed through stdin", Encoding.UTF8.GetString(echoed.ToArray()));

        var cli = await Engine.Cli.ExecAsync(name, ["sh", "-c", "echo from the cli; exit 4"]);
        Assert.Equal(4, cli.ExitCode);
        Assert.Equal("from the cli", cli.StdOut.Trim());
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.Logs)]
    public async Task Its_logs_tail_gives_what_it_printed()
    {
        var name = Name("logs");
        var id = await RunAsync(name, command: ["sh", "-c", "echo gbcontract-out; echo gbcontract-err >&2; exec sleep 300"]);

        var said = await Eventually.UntilAsync(async () =>
            LogStream.Text(await Engine.Api.ContainerLogsAsync(id, 10), tty: false) is var text && text.Contains("gbcontract-out", StringComparison.Ordinal) && text.Contains("gbcontract-err", StringComparison.Ordinal) ? text : null,
            "both lines in its logs");
        Assert.Equal(new[] { "gbcontract-err", "gbcontract-out" }, Lines(said));
        Assert.Equal(new[] { "gbcontract-err", "gbcontract-out" }, Lines(LogStream.Text(await Engine.Recreate.LogsAsync(id, 10, default), tty: false)));
        var cli = await Engine.Cli.LogsTailAsync(name, 10);
        Assert.Equal(0, cli.ExitCode);
        Assert.Equal(new[] { "gbcontract-err", "gbcontract-out" }, Lines(cli.StdOut + "\n" + cli.StdErr));
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.ExecAndFiles)]
    public async Task A_file_put_into_it_comes_back_out()
    {
        var name = Name("files");
        await RunAsync(name);
        const string text = "kept by the contract\nline two\n";

        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "gbcontract.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            });
        tar.Position = 0;
        await Engine.Api.PutArchiveAsync(name, "/tmp", tar);

        await using (var back = await Engine.Api.GetArchiveAsync(name, "/tmp/gbcontract.txt"))
        {
            using var reader = new TarReader(back, leaveOpen: true);
            var entry = await reader.GetNextEntryAsync(copyData: true);
            Assert.NotNull(entry);
            Assert.Equal("gbcontract.txt", entry.Name);
            using var content = new StreamReader(entry.DataStream!, Encoding.UTF8);
            Assert.Equal(text, await content.ReadToEndAsync());
        }
        var (catted, output) = await ExecAsync(name, "cat /tmp/gbcontract.txt");
        Assert.Equal(0, catted.ExitCode);
        Assert.Equal(text, output);
    }

    [ContractFact]
    public async Task Gives_a_stats_reading_while_it_runs()
    {
        var c = await RunningAsync("stats");

        var reading = await Eventually.UntilAsync(async () => await Engine.Api.GetStatsAsync(c.Id) is { MemoryBytes: > 0 } r ? r : null, "a reading of its memory");
        Assert.True(reading.MemoryLimit >= reading.MemoryBytes, $"{reading.MemoryBytes} bytes used of {reading.MemoryLimit}");
        Assert.True(await Engine.Recreate.MemoryUsageAsync(c.Id, default) > 0);
    }

    [ContractFact]
    public async Task Tells_of_its_start_as_an_event()
    {
        var c = await StoppedAsync("events");

        // Followed from before the start: an engine that polls tells only what changes once it follows (one that keeps its
        // events tells those since then first, and its clock may be a little behind).
        using var limit = new CancellationTokenSource(Eventually.Limit);
        var started = FirstAsync(Engine.Api.StreamEventsAsync(DateTime.UtcNow.AddSeconds(-30), limit.Token), e => e.Action == "start" && (e.Id == c.Id || e.Name == c.Name));
        await Eventually.UntilAsync(() => Engine.Containers.Following || started.IsCompleted, "its events to be followed");
        await Engine.Recreate.StartAsync(c.Id, default);

        var e = await started;
        Assert.NotNull(e);
        Assert.Equal(c.Id, e.Id);
        Assert.Equal(c.Name, e.Name);
    }

    [ContractFact(Needs = EngineCan.Creates)]
    public async Task Renames_a_container()
    {
        var before = Name("before");
        var after = Name("after");
        var id = await CreateAsync(before);

        await Engine.Recreate.RenameAsync(id, after, default);

        Assert.Equal(id, Str(await InspectAsync(after), "Id"));
        Assert.Null(await Engine.Api.InspectContainerAsync(before));
        Assert.True(await Engine.Cli.ContainerExistsAsync(after));
        Assert.False(await Engine.Cli.ContainerExistsAsync(before));
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.LiveUpdate)]
    public async Task Changes_its_restart_policy()
    {
        var name = Name("policy");
        var id = await RunAsync(name);

        await Engine.Recreate.UpdateRestartPolicyAsync(id, new JsonObject { ["Name"] = "unless-stopped" }, default);
        Assert.Equal("unless-stopped", Str((await InspectAsync(id))["HostConfig"]?["RestartPolicy"], "Name"));

        await Engine.Recreate.UpdateRestartPolicyAsync(id, new JsonObject { ["Name"] = "on-failure", ["MaximumRetryCount"] = 3 }, default);
        var policy = (await InspectAsync(id))["HostConfig"]?["RestartPolicy"];
        Assert.Equal("on-failure", Str(policy, "Name"));
        Assert.Equal(3, policy?["MaximumRetryCount"]?.GetValue<int>());
        Assert.Equal("on-failure:3", Assert.Single(await Engine.Cli.InspectContainersAsync([name])).RestartPolicy);
        Assert.True(Running(await InspectAsync(id)));
    }

    [ContractFact(Needs = EngineCan.Creates | EngineCan.SharedVolumes | EngineCan.ExecAndFiles)]
    public async Task A_named_volume_outlasts_the_container_that_wrote_to_it()
    {
        var volume = Volume("data");
        await Engine.Api.CreateVolumeAsync(new JsonObject { ["Name"] = volume, ["Labels"] = new JsonObject { ["gbcontract"] = _run } });
        var mounted = new JsonObject
        {
            ["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = volume, ["Target"] = "/data" }),
            },
        };

        // A writes to it, and goes.
        var a = Name("a");
        var aId = await RunAsync(a, mounted);
        Assert.Equal(0, (await ExecAsync(a, "echo kept > /data/note")).Ran.ExitCode);
        await Engine.Recreate.RemoveAsync(aId, force: true, default);
        Assert.Null(await Engine.Api.InspectContainerAsync(a));
        Assert.Contains(await Engine.Api.ListVolumesAsync(), v => Str(v, "Name") == volume);

        // B, in its place, reads it.
        var b = Name("b");
        await RunAsync(b, mounted);
        var (read, output) = await ExecAsync(b, "cat /data/note");
        Assert.Equal(0, read.ExitCode);
        Assert.Equal("kept\n", output);
    }

    [ContractFact]
    public async Task A_container_that_isnt_there_inspects_as_null()
    {
        var missing = Name("missing");

        Assert.Null(await Engine.Api.InspectContainerAsync(missing));
        Assert.Null(await Engine.Recreate.InspectContainerAsync(missing, default));
        Assert.Null(await Engine.Cli.InspectStateAsync(missing));
        Assert.False(await Engine.Cli.ContainerExistsAsync(missing));
    }

    [ContractFact(Needs = EngineCan.Creates)]
    public async Task A_name_another_container_has_is_a_conflict()
    {
        var name = Name("taken");
        await CreateAsync(name);

        var refused = await Assert.ThrowsAsync<EngineException>(() => CreateAsync(name));

        Assert.True(refused.Conflict, $"{refused.Status}: {refused.Message}");
    }

    // A container's name for this run, removed when the test ends.
    private string Name(string what)
    {
        var name = $"{Prefix}{_run}-{what}";
        _containers.Add(name);
        return name;
    }

    // A volume's name for this run, removed when the test ends.
    private string Volume(string what)
    {
        var name = $"{Prefix}{_run}-{what}";
        _volumes.Add(name);
        return name;
    }

    // busybox, running `sleep 300` unless told otherwise, made (not started): what <paramref name="settings"/> sets replaces the rest.
    private async Task<string> CreateAsync(string name, JsonObject? settings = null, IReadOnlyList<string>? command = null)
    {
        var body = new JsonObject
        {
            ["Image"] = ContractEngine.Busybox,
            ["Cmd"] = new JsonArray([.. (command ?? Sleep).Select(c => (JsonNode?)c)]),
            ["Labels"] = new JsonObject { ["gbcontract"] = _run },
            ["HostConfig"] = new JsonObject(),
        };
        foreach (var (key, value) in settings ?? []) body[key] = value?.DeepClone();
        return await Engine.Recreate.CreateAsync(name, body, default);
    }

    // As CreateAsync, then started.
    private async Task<string> RunAsync(string name, JsonObject? settings = null, IReadOnlyList<string>? command = null)
    {
        var id = await CreateAsync(name, settings, command);
        await Engine.Recreate.StartAsync(id, default);
        return id;
    }

    // A running container for a test that only looks at one: its own where the engine makes containers (as CreateAsync
    // makes them), else the rig's, started.
    private async Task<ContractContainer> RunningAsync(string what, JsonObject? settings = null, IReadOnlyList<string>? command = null)
    {
        if (rig.MakesContainers)
        {
            var name = Name(what);
            return new ContractContainer(await RunAsync(name, settings, command), name, _run);
        }
        var subject = RigsOwn();
        await Engine.Recreate.StartAsync(subject.Id, default);
        return subject;
    }

    // A stopped container, as RunningAsync's: made and not started, or the rig's, stopped.
    private async Task<ContractContainer> StoppedAsync(string what)
    {
        if (rig.MakesContainers)
        {
            var name = Name(what);
            return new ContractContainer(await CreateAsync(name), name, _run);
        }
        var subject = RigsOwn();
        await Engine.Recreate.StopAsync(subject.Id, 1, default);
        return subject;
    }

    private ContractContainer RigsOwn() =>
        rig.Subject ?? throw new InvalidOperationException("The engine can't make containers, and its rig made none of its own for the tests to look at.");

    // The first of the events that's wanted, read in the background; null when none came before the stream ended.
    private static Task<ContainerEvent?> FirstAsync(IAsyncEnumerable<ContainerEvent> events, Func<ContainerEvent, bool> wanted) => Task.Run(async () =>
    {
        try
        {
            await foreach (var e in events)
                if (wanted(e)) return e;
        }
        catch (OperationCanceledException)
        {
        }
        return (ContainerEvent?)null;
    });

    // A shell command run in the container, with what it printed on stdout.
    private async Task<(ExecResult Ran, string Output)> ExecAsync(string container, string script)
    {
        using var stdout = new MemoryStream();
        var ran = await Engine.Api.ExecAsync(container, ["sh", "-c", script], null, null, stdout);
        return (ran, Encoding.UTF8.GetString(stdout.ToArray()));
    }

    private async Task<JsonObject> InspectAsync(string idOrName) =>
        await Engine.Api.InspectContainerAsync(idOrName) ?? throw new InvalidOperationException($"There's no container {idOrName}.");

    private static bool Running(JsonObject inspect) => inspect["State"]?["Running"]?.GetValue<bool>() == true;

    // When it last started, as its inspect says (RFC 3339, to the nanosecond on Docker).
    private static DateTime StartedAt(JsonObject inspect) =>
        DateTimeOffset.TryParse(Str(inspect["State"], "StartedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? at.UtcDateTime
            : DateTime.MinValue;

    private static string Str(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")] : [];

    // The text's lines, sorted: what a container printed on stdout and stderr comes in either order.
    private static List<string> Lines(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal)];
}
