using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Workbench;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines.Contract;

/// <summary>
/// Gitberth's deploys on the Proxmox test server, through the engine's deploys face and the swap Gitberth runs
/// (<see cref="ServerSwap"/>), on a container with Gitberth's agent: the image shipped as a template; the app's first
/// container made, set up and started; its agent answering at the container's own address with the app's key (and
/// refusing another); its app answering on its port; a file written into its volume through the agent; a swap to a new
/// container that keeps the address and the file, the old one stopped; a swap whose new container fails its check, put
/// back; and the app's removal, which leaves nothing on the server. The downtime of the swap is measured from outside, by
/// asking the app every 100 ms. Then, on another app's container, through the engine's own faces as Gitberth's screens and
/// services reach it (the engine with the keys of Gitberth's agents, never the agent's client directly): its logs (their
/// end, and followed), a command with its output and exit code, a terminal (an echo, then a resize), the Files operations
/// through AppFiles on its volume, and its health check in its inspect; and nothing of it on the rig's own container.
/// <para>
/// The image is the sample app with the agent layer Gitberth adds (alpine and a shell script answering HTTP on 8080),
/// built and saved elsewhere and named by GITBERTH_CONTRACT_PROXMOX_IMAGE; what was measured goes to the file
/// GITBERTH_CONTRACT_PROXMOX_REPORT names. Everything is made in the rig's numbers, tagged gitberth-test, its slug and
/// template starting with gbc-/gitberth-gbc-, with 1 GiB disks, and goes at the end whatever happened.
/// </para>
/// </summary>
[Collection(ProxmoxServer.Name)]
public sealed class ProxmoxDeployContractTests(ProxmoxContractTests.Rig rig) : IClassFixture<ProxmoxContractTests.Rig>, IContractClass
{
    public static string? NotRun => ProxmoxContractTests.NotRun ?? (Image is null
        ? $"Runs Gitberth's deploys on the Proxmox test server: set {ImageVariable} to the sample app's image archive (docker save) to run them."
        : null);

    public static EngineCan Can => ProxmoxEngine.Capabilities;

    /// <summary>The variable with the path of the sample app's image archive.</summary>
    public const string ImageVariable = "GITBERTH_CONTRACT_PROXMOX_IMAGE";

    private static string? Image => Environment.GetEnvironmentVariable(ImageVariable)?.Trim() is { Length: > 0 } path ? path : null;

    private static string? ReportFile => Environment.GetEnvironmentVariable("GITBERTH_CONTRACT_PROXMOX_REPORT")?.Trim() is { Length: > 0 } path ? path : null;

    private readonly string _run = Guid.NewGuid().ToString("N")[..6];
    private readonly List<string> _said = [];

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = TimeSpan.FromSeconds(2) };

    // The app's container, as a deploy of it would make it: the sample image, its environment (the agent's key last), port
    // 8080, a small disk.
    private ServerContainerSpec Spec(ServerAppRef app, string template, string mac, string key, int deployment, params string[] env) =>
        new(ServerNames.Next(app.Slug), template, mac, ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", .. env, $"{ServerImages.AgentKeyName}={key}"],
            new Dictionary<string, string>
            {
                [ServerNames.DeploymentLabel] = deployment.ToString(CultureInfo.InvariantCulture), [ServerNames.TemplateLabel] = template, ["gbcontract"] = _run,
            },
            [(8080, "tcp")], "gbc-sample-agent:1", 1, 128, 1, [], [ProxmoxContractTests.Rig.Tag], $"Made by Gitberth's Proxmox contract (run {_run}); removed when it ends.");

    // What the app answers on its port at an address; null when it doesn't.
    private static async Task<string?> AnswerAsync(string address)
    {
        try
        {
            return await Http.GetStringAsync($"http://{address}:8080/");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    // What the app answers within a few seconds: the sample's server (nc, one connection at a time) has short gaps
    // between two connections, which a single ask can fall into.
    private static async Task<string?> AnsweredAsync(string address)
    {
        for (var i = 0; i < 25; i++)
        {
            if (await AnswerAsync(address) is { } said) return said;
            await Task.Delay(200);
        }
        return null;
    }

    // Gitberth's check of a new container, as a deploy's: its address, its agent answering with the key, its app answering.
    private Func<ServerContainer, CancellationToken, Task<ServerCheck>> Check(IEngineDeploys deploys, ServerAppRef app, string key, TimeSpan wait) => async (c, ct) =>
    {
        var until = DateTime.UtcNow + wait;
        string? address = null;
        while (DateTime.UtcNow < until && (address = await deploys.AddressAsync(app, c.Vmid, ct)) is null) await Task.Delay(200, ct);
        if (address is null) return new ServerCheck("It got no address.");
        using var agent = DockerApi.ForAgent(address, key);
        while (DateTime.UtcNow < until)
        {
            try
            {
                if ((await agent.SendAsync(HttpMethod.Get, "_ping", timeout: TimeSpan.FromSeconds(2), ct: ct)).Trim() == "OK") break;
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TaskCanceledException or IOException)
            {
            }
            await Task.Delay(200, ct);
        }
        while (DateTime.UtcNow < until)
        {
            if (await AnswerAsync(address) is { } said && said.StartsWith("hello", StringComparison.Ordinal)) return new ServerCheck(null, DateTime.UtcNow);
            await Task.Delay(100, ct);
        }
        return new ServerCheck($"Its app didn't answer at {address}:8080 within {wait.TotalSeconds:0} seconds.");
    };

    private static async Task<(int Code, string Output)> ExecAsync(DockerApi agent, string script)
    {
        using var stdout = new MemoryStream();
        var ran = await agent.ExecAsync("app", ["sh", "-c", script], null, null, stdout);
        return (ran.ExitCode, Encoding.UTF8.GetString(stdout.ToArray()));
    }

    [ContractFact]
    public async Task Deploys_an_app_with_the_agent_swaps_it_keeping_its_address_and_data_puts_a_failed_one_back_and_removes_it()
    {
        var deploys = rig.Proxmox.Deploys;
        var app = new ServerAppRef(9, $"gbc-{_run}", Guid.NewGuid().ToString("D"));
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var mac = ServerNames.DrawMac();
        var succeeded = new HashSet<int>();
        var swap = new ServerSwap(deploys, app, (id, _) => Task.FromResult(succeeded.Contains(id)), s => _said.Add("==> " + s), l => _said.Add(l));
        var report = new List<string>();
        var clock = Stopwatch.StartNew();
        try
        {
            // Shipped: the archive as one of the app's templates, under the name of its image's content.
            string id;
            await using (var file = File.OpenRead(Image!)) id = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            var name = ServerNames.TemplateFile(app, id);
            var template = await deploys.ShipAsync(app, Image!, name);
            Assert.Equal($"{rig.Where.Templates}:vztmpl/{name}", template);
            Assert.Equal([template], await deploys.TemplatesAsync(app));
            report.Add($"shipped {new FileInfo(Image!).Length} bytes as {name} at {clock.Elapsed.TotalSeconds:0.0} s");

            // Its first container: made with a new volume, started, checked; it starts at boot once it works.
            var first = await swap.RunAsync(Spec(app, template, mac, key, 1, "GREETING=one"), [new NewVolume("/data", false, 1)], 10,
                Check(deploys, app, key, TimeSpan.FromSeconds(90)));
            Assert.True(first.Ok, first.Error + "\n" + string.Join("\n", _said));
            succeeded.Add(1);
            var current = Assert.Single(await deploys.ContainersAsync(app));
            Assert.Equal((ServerNames.Current(app.Slug), true, "/data"), (current.Name, current.Running, Assert.Single(current.Volumes).Path));
            var config = await rig.Raw.ConfigAsync(rig.Where.Node, current.Vmid);
            Assert.Equal((ProxmoxDeploys.AgentEntrypoint, true), (config.Entrypoint, config.OnBoot));
            Assert.Contains($"GREETING=one", config.Env);
            Assert.Contains(ProxmoxContractTests.Rig.Tag, config.Tags);
            // The agent's layer makes it run as root, from /, its clean shutdown a SIGPWR the agent turns into the app's stop signal.
            Assert.Equal("SIGPWR", (await rig.Raw.GetAsync($"nodes/{rig.Where.Node}/lxc/{current.Vmid}/config"))!["lxc"]!.AsArray()
                .Select(p => p!.AsArray()).Where(p => (string)p[0]! == "lxc.signal.halt").Select(p => (string)p[1]!).Single());
            var address = (await deploys.AddressAsync(app, current.Vmid))!;
            report.Add($"first container {current.Vmid} at {address} at {clock.Elapsed.TotalSeconds:0.0} s");

            // Its agent answers with the app's key, at the container's own address, and refuses another key.
            using (var agent = DockerApi.ForAgent(address, key))
            {
                Assert.Equal("OK", (await agent.SendAsync(HttpMethod.Get, "_ping")).Trim());
                Assert.Equal("hello one", await AnsweredAsync(address));
                // A file written into its volume, through the agent.
                Assert.Equal(0, (await ExecAsync(agent, "echo kept by the contract > /data/note")).Code);
                Assert.Equal((0, "kept by the contract\n"), await ExecAsync(agent, "cat /data/note"));
            }
            using (var stranger = DockerApi.ForAgent(address, new string('0', 64)))
                Assert.Equal(401, (await Assert.ThrowsAsync<DockerApiException>(() => stranger.SendAsync(HttpMethod.Get, "_ping"))).Status);

            // A swap to a new container, asked every 100 ms from outside meanwhile: the same address, the file still there.
            using var asking = new CancellationTokenSource();
            var answers = new List<(TimeSpan At, bool Ok)>();
            var poll = Task.Run(async () =>
            {
                var watch = Stopwatch.StartNew();
                while (!asking.IsCancellationRequested)
                {
                    var ok = await AnswerAsync(address) is not null;
                    lock (answers) answers.Add((watch.Elapsed, ok));
                    try
                    {
                        await Task.Delay(100, asking.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            });
            int Answered()
            {
                lock (answers) return answers.Count(a => a.Ok);
            }
            await Eventually.UntilAsync(() => Answered() >= 5, "the app to answer the asks before the swap");
            // The app got a second volume since its first deploy: the new container gets it new, beside the one it moves.
            NewVolume[] volumes = [new("/data", false, 1), new("/uploads", false, 1)];
            var second = await swap.RunAsync(Spec(app, template, mac, key, 2, "GREETING=two"), volumes, 10, Check(deploys, app, key, TimeSpan.FromSeconds(90)));
            var answeredBy = Answered();
            await Eventually.UntilAsync(() => Answered() >= answeredBy + 5, "the app to answer the asks after the swap");
            await asking.CancelAsync();
            await poll;
            Assert.True(second.Ok, second.Error + "\n" + string.Join("\n", _said));
            succeeded.Add(2);
            var byName = (await deploys.ContainersAsync(app)).ToDictionary(c => c.Name);
            var now = byName[ServerNames.Current(app.Slug)];
            var before = byName[ServerNames.Previous(app.Slug)];
            Assert.Equal((current.Vmid, false), (before.Vmid, before.Running));
            Assert.Empty(before.Volumes);
            Assert.Equal(["/data", "/uploads"], now.Volumes.Select(v => v.Path).Order(StringComparer.Ordinal));
            Assert.Equal(address, await deploys.AddressAsync(app, now.Vmid));
            Assert.Equal("hello two", await AnsweredAsync(address));
            using (var agent = DockerApi.ForAgent(address, key))
                Assert.Equal((0, "kept by the contract\n"), await ExecAsync(agent, "cat /data/note"));
            List<(TimeSpan At, bool Ok)> seen;
            lock (answers) seen = [.. answers];
            var gaps = seen.Select((a, i) => (a, i)).Where(x => x.a.Ok).Select(x => x.a.At).ToList();
            var outage = gaps.Zip(gaps.Skip(1), (a, b) => b - a).DefaultIfEmpty(TimeSpan.Zero).Max();
            report.Add($"swap to {now.Vmid}: down for {outage.TotalSeconds:0.0} s as seen from outside ({seen.Count(a => !a.Ok)} of {seen.Count} asks unanswered); the swap said {second.Downtime?.TotalSeconds:0.0} s");
            Assert.True(seen.Count(a => a.Ok) > 0 && outage < TimeSpan.FromSeconds(30), $"The app was down for {outage.TotalSeconds:0.0} s.");

            // A swap whose new container fails its check: put back, the same address, the file there.
            var third = await swap.RunAsync(Spec(app, template, mac, key, 3, "GREETING=three", "SAMPLE_FAIL=1"), volumes, 10, Check(deploys, app, key, TimeSpan.FromSeconds(20)));
            Assert.False(third.Ok);
            Assert.True(third.RolledBack, third.Error + "\n" + string.Join("\n", _said));
            byName = (await deploys.ContainersAsync(app)).ToDictionary(c => c.Name);
            Assert.Equal(["gb-" + app.Slug, "gb-" + app.Slug + "--prev"], byName.Keys.Order(StringComparer.Ordinal));
            Assert.Equal((now.Vmid, true), (byName[ServerNames.Current(app.Slug)].Vmid, byName[ServerNames.Current(app.Slug)].Running));
            Assert.Equal(address, await deploys.AddressAsync(app, now.Vmid));
            Assert.Equal("hello two", await AnsweredAsync(address));
            using (var agent = DockerApi.ForAgent(address, key))
                Assert.Equal((0, "kept by the contract\n"), await ExecAsync(agent, "cat /data/note"));
            report.Add($"failed swap put back at {clock.Elapsed.TotalSeconds:0.0} s: {third.Error}");

            // Removed: nothing of it is left there, its containers, their disks and its template.
            var vmids = (await deploys.ContainersAsync(app)).Select(c => c.Vmid).ToList();
            var gone = await swap.RemoveAsync();
            report.Add("removed: " + string.Join("; ", gone));
            Assert.Empty(await deploys.ContainersAsync(app));
            Assert.Empty(await deploys.TemplatesAsync(app));
            var disks = await rig.Raw.ContentAsync(rig.Where.Node, rig.Where.Disks);
            Assert.DoesNotContain(disks, d => vmids.Any(v => d.Contains($":vm-{v.ToString(CultureInfo.InvariantCulture)}-", StringComparison.Ordinal)));
            report.Add($"done at {clock.Elapsed.TotalSeconds:0.0} s");
        }
        finally
        {
            try
            {
                if ((await deploys.ContainersAsync(app)).Count > 0 || (await deploys.TemplatesAsync(app)).Count > 0) await swap.RemoveAsync();
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException)
            {
                report.Add("cleanup failed (the sweep takes what's left): " + ex.Message);
            }
            if (ReportFile is { } path) await File.AppendAllLinesAsync(path, [.. report, "--- what the swap said:", .. _said]);
        }
    }

    // A command in a container through an engine's API (its agent's, for a container Gitberth made): its exit code and output.
    private static async Task<(int Code, string Output)> ExecOnAsync(IDockerApi api, string container, string script)
    {
        using var stdout = new MemoryStream();
        var ran = await api.ExecAsync(container, ["sh", "-c", script], null, null, stdout, user: "0");
        return (ran.ExitCode, Encoding.UTF8.GetString(stdout.ToArray()));
    }

    // Reads a terminal's output until it has said <paramref name="text"/>; what it said so far.
    private static async Task<string> ReadUntilAsync(Stream terminal, string text, StringBuilder said)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var buffer = new byte[4096];
        while (!said.ToString().Contains(text, StringComparison.Ordinal))
        {
            var n = await terminal.ReadAsync(buffer, limit.Token);
            if (n == 0) throw new IOException($"The terminal ended before it said {text}: {said}");
            said.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        return said.ToString();
    }

    // Reads a log follow until one of its lines is as wanted.
    private static async Task UntilLineAsync(Stream body, LogFrames frames, List<RawLine> lines, Func<RawLine, bool> wanted, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var buffer = new byte[4096];
        while (!lines.Any(wanted))
        {
            var n = await body.ReadAsync(buffer, limit.Token);
            if (n == 0) throw new IOException($"The follow ended before {what}.");
            frames.Push(buffer.AsSpan(0, n), lines);
        }
    }

    [ContractFact]
    public async Task Gives_a_deployed_containers_logs_commands_terminal_files_and_health_through_the_engines_own_faces()
    {
        var app = new ServerAppRef(10, $"gbc-{_run}f", Guid.NewGuid().ToString("D"));
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var keys = new KeysStandIn(app.InstallId);
        // The engine as the registry makes it, with the keys of Gitberth's agents: the app's own, for its containers.
        using var engine = rig.EngineWith(keys);
        keys.Apps[app.AppId] = (engine.Id, key);
        var deploys = engine.Deploys;
        var swap = new ServerSwap(deploys, app, (_, _) => Task.FromResult(true), s => _said.Add("==> " + s), l => _said.Add(l));
        var report = new List<string>();
        var clock = Stopwatch.StartNew();
        var name = ServerNames.Current(app.Slug);
        try
        {
            string id;
            await using (var file = File.OpenRead(Image!)) id = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            var template = await deploys.ShipAsync(app, Image!, ServerNames.TemplateFile(app, id));
            var made = await swap.RunAsync(Spec(app, template, ServerNames.DrawMac(), key, 1, "GREETING=faces"), [new NewVolume("/data", false, 1)], 10,
                Check(deploys, app, key, TimeSpan.FromSeconds(90)));
            Assert.True(made.Ok, made.Error + "\n" + string.Join("\n", _said));
            report.Add($"faces: {name} deployed and answering at {clock.Elapsed.TotalSeconds:0.0} s");
            var api = engine.Api;

            // Listed through the engine, with what its agent gives it.
            var labels = await Eventually.UntilAsync(async () => (await api.ListContainersAsync()).FirstOrDefault(c => c.Name == name && c.Running)?.Labels,
                $"the engine to list {name} running", TimeSpan.FromSeconds(60));
            Assert.Equal(ProxmoxEngine.Capabilities | ProxmoxEngine.AgentCapabilities, await engine.CanForAsync(labels));

            // Its logs: their end; then followed, with a line its app writes meanwhile coming as it's written.
            var tail = await Eventually.UntilAsync(async () => LogStream.Text(await api.ContainerLogsAsync(name, 20), tty: false) is var text
                && text.Contains("greeting faces", StringComparison.Ordinal) ? text : null, "its app's first line", TimeSpan.FromSeconds(30));
            Assert.Contains("sample: started as 0 in /srv/sample, greeting faces", tail);
            using (var follow = await api.FollowLogsAsync(name, DateTime.UtcNow.AddMinutes(-10)))
            {
                await using var body = await follow.Content.ReadAsStreamAsync();
                var frames = new LogFrames(tty: false);
                var lines = new List<RawLine>();
                await UntilLineAsync(body, frames, lines, l => l.Text.Contains("greeting faces", StringComparison.Ordinal), "the app's first line");
                Assert.Equal(0, (await ExecOnAsync(api, name, "echo followed by the contract > /proc/$(pgrep -f sample/app.sh | head -1)/fd/1")).Code);
                await UntilLineAsync(body, frames, lines, l => l.Text == "followed by the contract", "the line the app wrote while it was followed");
            }
            report.Add($"faces: logs tail and follow at {clock.Elapsed.TotalSeconds:0.0} s");

            // A command: its output, what it said on stderr and its exit code, as root.
            using (var output = new MemoryStream())
            {
                var ran = await api.ExecAsync(name, ["sh", "-c", "id -u; echo trouble >&2; exit 3"], null, null, output, user: "0");
                Assert.Equal((3, "trouble", "0\n"), (ran.ExitCode, ran.StdErr, Encoding.UTF8.GetString(output.ToArray())));
            }

            // A terminal: what's typed is answered, its size changes, and its exit code is said, by the exec ID the engine gave it.
            var terminal = await api.OpenTerminalAsync(name, ["/bin/sh"], "0", 80, 24);
            await using (terminal)
            {
                var said = new StringBuilder();
                await terminal.Stream.WriteAsync(Encoding.ASCII.GetBytes("echo gbc-$((6*7))\n"));
                await ReadUntilAsync(terminal.Stream, "gbc-42", said);
                await api.ResizeTerminalAsync(terminal.Id, 100, 30);
                await terminal.Stream.WriteAsync(Encoding.ASCII.GetBytes("stty size\n"));
                await ReadUntilAsync(terminal.Stream, "30 100", said);
                await terminal.Stream.WriteAsync(Encoding.ASCII.GetBytes("exit 5\n"));
                await Eventually.UntilAsync(async () => await api.ExecExitCodeAsync(terminal.Id) == 5, "the shell's exit code", TimeSpan.FromSeconds(20));
            }
            report.Add($"faces: exec and a terminal at {clock.Elapsed.TotalSeconds:0.0} s");

            // Its files, through AppFiles, on its volume: its agent's own files command, as root.
            var engines = new EngineSet(TestEngines.Docker().Home, engine);
            var options = new GitberthOptions { DataDir = Path.GetTempPath() };
            await using (var files = new AppFiles(engines.Home.Api, new SelfContainer(new DockerCli(options), options, NullLogger<SelfContainer>.Instance), options,
                NullLogger<AppFiles>.Instance, engines: engines))
            {
                var inspected = await api.InspectContainerAsync(name);
                var mounts = AppFiles.MountsOf(inspected, null, engine.Id);
                Assert.True(mounts.Count == 1, $"Its inspect's mounts: {inspected?["Mounts"]?.ToJsonString()}");
                var mount = mounts[0];
                Assert.Equal(("/data", false, engine.Id), (mount.Target, mount.ReadOnly, mount.EngineId));
                var of = new FilesOf(app.Slug, app.AppId, name, mount);
                Assert.True((await files.WriteAsync(of, "", "hello.txt", new MemoryStream("from the contract"u8.ToArray()))).Ok);
                Assert.Equal(("from the contract", (string?)null), await files.ReadTextAsync(name, mount, "hello.txt"));
                Assert.True((await files.MakeFolderAsync(of, "", "sub")).Ok);
                Assert.True((await files.RenameAsync(of, "", "hello.txt", "renamed.txt")).Ok);
                var listed = await files.ListAsync(name, mount, "");
                Assert.Null(listed.Problem);
                Assert.Contains(listed.Entries, e => e is { Name: "sub", Type: FileType.Folder });
                Assert.Contains(listed.Entries, e => e is { Name: "renamed.txt", Type: FileType.File, Size: 17 });
                Assert.True((await files.DeleteAsync(of, "", "renamed.txt")).Ok);
                Assert.DoesNotContain((await files.ListAsync(name, mount, "")).Entries, e => e.Name == "renamed.txt");
                Assert.Equal("missing isn't there any more: the folder was changed meanwhile.", (await files.ListAsync(name, mount, "missing")).Problem);
                // What the app sees there: the folder Files made.
                Assert.Equal((0, "sub\n"), await ExecOnAsync(api, name, "ls /data | grep -x sub"));
            }
            report.Add($"faces: files at {clock.Elapsed.TotalSeconds:0.0} s");

            // Its health: its image's health check, as Docker's inspect says it, through both faces.
            var health = await Eventually.UntilAsync(async () => (await api.InspectContainerAsync(name))?["State"]?["Health"] is JsonObject h && (string?)h["Status"] == "healthy" ? h : null,
                "its health check to say healthy", TimeSpan.FromSeconds(30));
            Assert.Equal(0, (int)health["FailingStreak"]!);
            Assert.Equal("healthy", (await engine.Cli.InspectStateAsync(name))!.Health);

            // The rig's own container, which has no agent: none of it, and nothing of a health check.
            if (rig.Subject is { } subject)
            {
                Assert.EndsWith("isn't available on Proxmox LXC yet.", (await Assert.ThrowsAsync<NotSupportedException>(() => api.ContainerLogsAsync(subject.Name, 5))).Message);
                Assert.Null((await api.InspectContainerAsync(subject.Name))?["State"]?["Health"]);
                Assert.Equal(ProxmoxEngine.Capabilities, await engine.CanForAsync((await api.ListContainersAsync()).Single(c => c.Name == subject.Name).Labels));
            }
            report.Add($"faces: health at {clock.Elapsed.TotalSeconds:0.0} s");

            var gone = await swap.RemoveAsync();
            report.Add("faces: removed: " + string.Join("; ", gone));
            Assert.Empty(await deploys.ContainersAsync(app));
            Assert.Empty(await deploys.TemplatesAsync(app));
        }
        finally
        {
            try
            {
                if ((await deploys.ContainersAsync(app)).Count > 0 || (await deploys.TemplatesAsync(app)).Count > 0) await swap.RemoveAsync();
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException)
            {
                report.Add("faces: cleanup failed (the sweep takes what's left): " + ex.Message);
            }
            if (ReportFile is { } path) await File.AppendAllLinesAsync(path, [.. report, "--- what the swap said:", .. _said]);
        }
    }
}

/// <summary>
/// The Proxmox test server's contract classes, run one after another, never side by side: each rig and each deploy picks
/// free numbers in the same range on the same server.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ProxmoxServer
{
    public const string Name = "The Proxmox test server";
}
