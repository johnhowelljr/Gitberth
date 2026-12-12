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

            // M6d2: a restore's Replace sets them aside (stopped, out of the app's face, called --aside, not started at boot,
            // their volumes kept), then brings them back as they were: the one that ran runs again, at its address, its file there.
            var all = await deploys.ContainersAsync(app);
            foreach (var c in all) await deploys.SetAsideAsync(app, c.Vmid, 10);
            Assert.Empty(await deploys.ContainersAsync(app));
            var aside = await deploys.ContainersAsync(app with { Member = ServerNames.Aside });
            Assert.Equal(all.Select(c => c.Vmid).Order(), aside.Select(c => c.Vmid).Order());
            Assert.All(aside, c => Assert.Equal((ServerNames.Member(app.Slug, ServerNames.Aside), false), (c.Name, c.Running)));
            Assert.Equal(2, aside.Single(c => c.Vmid == now.Vmid).Volumes.Count);
            Assert.False((await rig.Raw.ConfigAsync(rig.Where.Node, now.Vmid)).OnBoot);
            foreach (var c in aside)
            {
                var (back, ran) = await deploys.BringBackAsync(app, c.Vmid);
                if (ran) await deploys.StartAsync(app, back.Vmid);
            }
            byName = (await deploys.ContainersAsync(app)).ToDictionary(c => c.Name);
            Assert.Equal(["gb-" + app.Slug, "gb-" + app.Slug + "--prev"], byName.Keys.Order(StringComparer.Ordinal));
            Assert.Equal((now.Vmid, true), (byName[ServerNames.Current(app.Slug)].Vmid, byName[ServerNames.Current(app.Slug)].Running));
            Assert.True((await rig.Raw.ConfigAsync(rig.Where.Node, now.Vmid)).OnBoot);
            Assert.False(byName[ServerNames.Current(app.Slug)].Labels.ContainsKey(ServerNames.AsideLabel));
            for (var i = 0; i < 180 && await deploys.AddressAsync(app, now.Vmid) != address; i++) await Task.Delay(500);
            Assert.Equal(address, await deploys.AddressAsync(app, now.Vmid));
            Assert.Equal("hello two", await AnsweredAsync(address));
            using (var agent = DockerApi.ForAgent(address, key))
                Assert.Equal((0, "kept by the contract\n"), await ExecAsync(agent, "cat /data/note"));
            report.Add($"set aside and brought back at {clock.Elapsed.TotalSeconds:0.0} s");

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

    // ---- M6a1: a release command in the new container, and logs since and until ----

    // The new container's release command, as a deploy follows it through its agent: null once it worked, else why not.
    private static async Task<string?> ReleaseEndedAsync(string address, string key, TimeSpan wait, List<string> said)
    {
        using var agent = DockerApi.ForAgent(address, key);
        var until = DateTime.UtcNow + wait;
        long from = 0;
        while (DateTime.UtcNow < until)
        {
            JsonNode? state = null;
            try
            {
                state = JsonNode.Parse(await agent.SendAsync(HttpMethod.Get, $"gitberth/release?from={from}", timeout: TimeSpan.FromSeconds(5)));
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TaskCanceledException or IOException)
            {
            }
            if (state is not null)
            {
                said.Add(Encoding.UTF8.GetString(Convert.FromBase64String((string?)state["Output"] ?? "")));
                from = (long?)state["Next"] ?? from;
                switch ((string?)state["State"])
                {
                    case "succeeded" or "ran": return null;
                    case "running": break;
                    default: return $"The release command ended {state["State"]} (exit code {state["ExitCode"]}).";
                }
            }
            await Task.Delay(300);
        }
        return "The release command didn't end in time.";
    }

    // Gitberth's check of a new container that runs a release command first: its address, its agent, the release's end, its app.
    private Func<ServerContainer, CancellationToken, Task<ServerCheck>> ReleaseCheck(IEngineDeploys deploys, ServerAppRef app, string key, List<string> said) => async (c, ct) =>
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        string? address = null;
        while (DateTime.UtcNow < until && (address = await deploys.AddressAsync(app, c.Vmid, ct)) is null) await Task.Delay(200, ct);
        if (address is null) return new ServerCheck("It got no address.");
        if (await ReleaseEndedAsync(address, key, TimeSpan.FromSeconds(90), said) is { } failed) return new ServerCheck(failed);
        return await AnsweredAsync(address) is { } answer && answer.StartsWith("hello", StringComparison.Ordinal)
            ? new ServerCheck(null, DateTime.UtcNow) : new ServerCheck($"Its app didn't answer at {address}:8080.");
    };

    [ContractFact]
    public async Task Runs_a_release_command_in_the_new_container_before_its_app_and_puts_the_old_one_back_when_it_fails()
    {
        var app = new ServerAppRef(11, $"gbc-{_run}r", Guid.NewGuid().ToString("D"));
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var keys = new KeysStandIn(app.InstallId);
        using var engine = rig.EngineWith(keys);
        keys.Apps[app.AppId] = (engine.Id, key);
        var deploys = engine.Deploys;
        var succeeded = new HashSet<int>();
        var swap = new ServerSwap(deploys, app, (id, _) => Task.FromResult(succeeded.Contains(id)), s => _said.Add("==> " + s), l => _said.Add(l));
        var report = new List<string>();
        var clock = Stopwatch.StartNew();
        var mac = ServerNames.DrawMac();
        var name = ServerNames.Current(app.Slug);
        var released = new List<string>();
        try
        {
            string id;
            await using (var file = File.OpenRead(Image!)) id = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            var template = await deploys.ShipAsync(app, Image!, ServerNames.TemplateFile(app, id));

            // Its first deploy runs the release command (run.json's, for deploy 1) before its app: in its volume, as the app's.
            var first = await swap.RunAsync(Spec(app, template, mac, key, 1, "GREETING=one") with { ReleaseFor = 1 }, [new NewVolume("/data", false, 1)], 10,
                ReleaseCheck(deploys, app, key, released));
            Assert.True(first.Ok, first.Error + "\n" + string.Join("\n", _said));
            succeeded.Add(1);
            var current = Assert.Single(await deploys.ContainersAsync(app));
            Assert.Equal($"{ProxmoxDeploys.AgentEntrypoint} --release 1", (await rig.Raw.ConfigAsync(rig.Where.Node, current.Vmid)).Entrypoint);
            Assert.Contains("release for one", string.Concat(released));
            var address = (await deploys.AddressAsync(app, current.Vmid))!;
            Assert.Equal("hello one", await AnsweredAsync(address));
            using (var agent = DockerApi.ForAgent(address, key))
                Assert.Equal((0, "one\n"), await ExecAsync(agent, "cat /data/released"));
            report.Add($"release: first deploy's release ran and its app answers at {clock.Elapsed.TotalSeconds:0.0} s");

            // Its logs since and until, through the engine's command face (its agent there).
            var api = engine.Api;
            await Eventually.UntilAsync(async () => (await api.ListContainersAsync()).Any(c => c.Name == name && c.Running), $"the engine to list {name} running", TimeSpan.FromSeconds(60));
            var cli = engine.Cli;
            var all = await Eventually.UntilAsync(async () => (await cli.LogsAsync(name, new LogsQuery(Since: "10m", Timestamps: true))) is { Ok: true } r
                && r.StdOut.Contains("greeting one", StringComparison.Ordinal) ? r.StdOut : null, "its app's first line since 10 minutes ago", TimeSpan.FromSeconds(30));
            Assert.DoesNotContain("release for one", all);
            // Until ten minutes ago, and since an hour from now: nothing; until an hour from now (an RFC 3339 time): its lines.
            Assert.Equal("", (await cli.LogsAsync(name, new LogsQuery(Until: "10m"))).StdOut);
            string Later(int minutes) => DateTime.UtcNow.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal("", (await cli.LogsAsync(name, new LogsQuery(Since: Later(60)))).StdOut);
            Assert.Contains("greeting one", (await cli.LogsAsync(name, new LogsQuery(Since: "10m", Until: Later(60)))).StdOut);
            report.Add($"logs since and until at {clock.Elapsed.TotalSeconds:0.0} s");

            // A second deploy whose release command fails: the deploy puts the first container back, with its volume and address.
            var second = await swap.RunAsync(Spec(app, template, mac, key, 2, "GREETING=two", "SAMPLE_RELEASE_FAIL=1") with { ReleaseFor = 2 }, [new NewVolume("/data", false, 1)], 10,
                ReleaseCheck(deploys, app, key, released));
            Assert.False(second.Ok);
            Assert.True(second.RolledBack, second.Error + "\n" + string.Join("\n", _said));
            Assert.Equal("The release command ended failed (exit code 4).", second.Error);
            Assert.Contains("release failing", string.Concat(released));
            var byName = (await deploys.ContainersAsync(app)).ToDictionary(c => c.Name);
            Assert.Equal((current.Vmid, true), (byName[name].Vmid, byName[name].Running));
            Assert.Equal("/data", Assert.Single(byName[name].Volumes).Path);
            Assert.Equal(address, await deploys.AddressAsync(app, current.Vmid));
            Assert.Equal("hello one", await AnsweredAsync(address));
            using (var agent = DockerApi.ForAgent(address, key))
            {
                // The failed release wrote nothing to the volume, and the old container's release didn't run again on its start.
                Assert.Equal((0, "one\n"), await ExecAsync(agent, "cat /data/released"));
                Assert.Equal("ran", (string?)JsonNode.Parse(await agent.SendAsync(HttpMethod.Get, "gitberth/release"))!["State"]);
            }
            report.Add($"release: a failed release put the old container back at {clock.Elapsed.TotalSeconds:0.0} s: {second.Error}");

            var gone = await swap.RemoveAsync();
            report.Add("release: removed: " + string.Join("; ", gone));
            Assert.Empty(await deploys.ContainersAsync(app));
        }
        finally
        {
            try
            {
                if ((await deploys.ContainersAsync(app)).Count > 0 || (await deploys.TemplatesAsync(app)).Count > 0) await swap.RemoveAsync();
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException)
            {
                report.Add("release: cleanup failed (the sweep takes what's left): " + ex.Message);
            }
            if (ReportFile is { } path) await File.AppendAllLinesAsync(path, [.. report, "--- what the release printed:", .. released.Where(s => s.Length > 0), "--- what the swap said:", .. _said]);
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
            await using (var files = new AppFiles(engines, new SelfContainer(new DockerCli(options), options, NullLogger<SelfContainer>.Instance), options,
                NullLogger<AppFiles>.Instance))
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

            // The look at the apps on servers reads it from its agent alone (M6a2): healthy, with when it started; then its
            // check failing (the sample's fails while /tmp/sick is there), unhealthy once its retries are spent; then passing again.
            var containerId = (await api.ListContainersAsync()).Single(c => c.Name == name).Id;
            var read = await engine.HealthAsync(containerId);
            Assert.Equal("healthy", read?.Status);
            Assert.NotNull(read!.StartedAt);
            Assert.True(DateTime.UtcNow - read.StartedAt.Value < TimeSpan.FromMinutes(10), $"It started at {read.StartedAt:O}.");
            Assert.Equal(0, (await ExecOnAsync(api, name, "touch /tmp/sick")).Code);
            await Eventually.UntilAsync(async () => (await engine.HealthAsync(containerId))?.Status == "unhealthy", "its health check to say unhealthy", TimeSpan.FromSeconds(60));
            Assert.Equal(0, (await ExecOnAsync(api, name, "rm -f /tmp/sick")).Code);
            await Eventually.UntilAsync(async () => (await engine.HealthAsync(containerId))?.Status == "healthy", "its health check to pass again", TimeSpan.FromSeconds(60));
            report.Add($"faces: health read from the agent alone, healthy, unhealthy, healthy again at {clock.Elapsed.TotalSeconds:0.0} s");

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

    /// <summary>The variable with the path of postgres:18's image archive with the agent layer (M6b); without it the database case says so and passes.</summary>
    public const string PostgresImageVariable = "GITBERTH_CONTRACT_PROXMOX_POSTGRES";

    private static string? PostgresImage => Environment.GetEnvironmentVariable(PostgresImageVariable)?.Trim() is { Length: > 0 } path && File.Exists(path) ? path : null;

    [ContractFact]
    public async Task A_database_of_its_own_runs_from_the_postgres_image_with_the_agent_answers_at_its_address_and_keeps_its_data_across_a_restart()
    {
        // M6b: an app's own Postgres on its server, as a deploy makes it (DeployPipeline.Databases.cs): its own face (the app's
        // IDs and the member postgres), shipped, made with its user, password and database in its environment and a new volume
        // at the image's data path, its template deleted once it's made, started; a client reaching it at its address; its
        // data kept across a restart; then destroyed with its volume.
        if (PostgresImage is null)
        {
            if (ReportFile is { } skipped) await File.AppendAllLinesAsync(skipped, [$"database case not run: set {PostgresImageVariable}"]);
            return;
        }
        var deploys = rig.Proxmox.Deploys;
        var app = new ServerAppRef(9, $"gbc-{_run}", Guid.NewGuid().ToString("D"), Member: "postgres");
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var report = new List<string>();
        var clock = Stopwatch.StartNew();
        try
        {
            string id;
            await using (var file = File.OpenRead(PostgresImage)) id = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            var name = ServerNames.TemplateFile(app, id);
            Assert.StartsWith($"gitberth-gbc-{_run}--postgres-", name, StringComparison.Ordinal);
            var template = await deploys.ShipAsync(app, PostgresImage, name);
            report.Add($"database: shipped {new FileInfo(PostgresImage).Length} bytes as {name} at {clock.Elapsed.TotalSeconds:0.0} s");
            var spec = new ServerContainerSpec(ServerNames.Member(app.Slug, "postgres"), template, ServerNames.DrawMac(),
                ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/usr/lib/postgresql/18/bin", "LANG=en_US.utf8", "PGDATA=/var/lib/postgresql/18/docker",
                    "POSTGRES_USER=gbc", $"POSTGRES_PASSWORD={password}", "POSTGRES_DB=gbc", $"{ServerImages.AgentKeyName}={key}"],
                new Dictionary<string, string> { ["gbcontract"] = _run }, [(5432, "tcp")], "gbc-postgres-agent:1", 2, 512, 1,
                [new NewVolume("/var/lib/postgresql", false, 1)], [ProxmoxContractTests.Rig.Tag], $"Made by Gitberth's Proxmox contract (run {_run}); removed when it ends.");
            var made = await deploys.CreateAsync(app, spec);
            await deploys.DeleteTemplateAsync(app, template);
            Assert.Empty(await deploys.TemplatesAsync(app));
            Assert.Equal((ServerNames.Member(app.Slug, "postgres"), "/var/lib/postgresql"), (made.Name, Assert.Single(made.Volumes).Path));
            Assert.Equal("postgres", made.Labels[ServerNames.MemberLabel]);
            // The app's own face never sees it.
            Assert.Empty(await deploys.ContainersAsync(app with { Member = null }));
            await deploys.StartAsync(app, made.Vmid);
            await deploys.RenameAsync(app, made.Vmid, made.Name, startsAtBoot: true);

            async Task<string> AddressAsync()
            {
                string? found = null;
                await Eventually.UntilAsync(async () => (found = await deploys.AddressAsync(app, made.Vmid)) is not null, "the database's container to have an address", TimeSpan.FromSeconds(90));
                return found!;
            }
            async Task<(int Code, string Output)> PsqlAsync(string address, string sql)
            {
                using var agent = DockerApi.ForAgent(address, key);
                (int Code, string Output) last = (-1, "");
                await Eventually.UntilAsync(async () =>
                {
                    try
                    {
                        last = await ExecAsync(agent, $"PGPASSWORD={password} psql -h {address} -U gbc -d gbc -tAc \"{sql}\" 2>&1");
                    }
                    catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TaskCanceledException)
                    {
                        last = (-1, ex.Message);
                    }
                    return last.Code == 0;
                }, "Postgres to take a client at its address", TimeSpan.FromSeconds(120));
                return last;
            }
            var address = await AddressAsync();
            report.Add($"database: container {made.Vmid} at {address} at {clock.Elapsed.TotalSeconds:0.0} s");
            // A client on the LAN reaches its port at its address.
            await Eventually.UntilAsync(async () =>
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                try
                {
                    await tcp.ConnectAsync(address, 5432).WaitAsync(TimeSpan.FromSeconds(2));
                    return true;
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException)
                {
                    return false;
                }
            }, "Postgres to open port 5432 at its address", TimeSpan.FromSeconds(120));
            // Signed in with its password over the network, at that address: a table and a row.
            var (code, output) = await PsqlAsync(address, "create table kept(x int); insert into kept values (42); select x from kept");
            // psql says what each statement did (CREATE TABLE, INSERT 0 1), then the row.
            Assert.Equal((0, "42"), (code, output.Trim().Split('\n')[^1].Trim()));
            report.Add($"database: answered with its password at {clock.Elapsed.TotalSeconds:0.0} s");

            // A restart (as the server's reboot would): its data is still there.
            await deploys.StopAsync(app, made.Vmid, 30);
            Assert.False(await deploys.RunningAsync(app, made.Vmid));
            await deploys.StartAsync(app, made.Vmid);
            var again = await AddressAsync();
            var (code2, output2) = await PsqlAsync(again, "select x from kept");
            Assert.Equal((0, "42"), (code2, output2.Trim().Split('\n')[^1].Trim()));
            report.Add($"database: data kept across a restart (at {again}) at {clock.Elapsed.TotalSeconds:0.0} s");

            // Removed with its data: nothing of it is left there.
            await deploys.DestroyAsync(app, made.Vmid, withVolumes: true);
            Assert.Empty(await deploys.ContainersAsync(app));
            var disks = await rig.Raw.ContentAsync(rig.Where.Node, rig.Where.Disks);
            Assert.DoesNotContain(disks, d => d.Contains($":vm-{made.Vmid.ToString(CultureInfo.InvariantCulture)}-", StringComparison.Ordinal));
            report.Add($"database: removed at {clock.Elapsed.TotalSeconds:0.0} s");
        }
        finally
        {
            try
            {
                foreach (var c in await deploys.ContainersAsync(app)) await deploys.DestroyAsync(app, c.Vmid, withVolumes: true);
                foreach (var t in await deploys.TemplatesAsync(app)) await deploys.DeleteTemplateAsync(app, t);
            }
            catch (Exception ex) when (ex is EngineException or HttpRequestException)
            {
                report.Add("database cleanup failed (the sweep takes what's left): " + ex.Message);
            }
            if (ReportFile is { } path) await File.AppendAllLinesAsync(path, report);
        }
    }

    [ContractFact]
    public async Task The_clean_up_deletes_this_installs_leftover_templates_and_never_another_installs_or_any_other()
    {
        // M6a2: a deleted app's template of this install (its server couldn't be reached at the deletion); another install's
        // of the same kind of name; and a template that isn't Gitberth's at all. Only the first goes.
        var (node, storage, _) = rig.Where;
        var install = Guid.NewGuid().ToString("D");
        var leftover = ServerNames.TemplateFile(new ServerAppRef(0, $"gbc-{_run}l", install), "sha256:" + new string('a', 64));
        var another = ServerNames.TemplateFile(new ServerAppRef(0, $"gbc-{_run}o", Guid.NewGuid().ToString("D")), "sha256:" + new string('b', 64));
        var plain = $"gbcontract-{_run}.tar";
        var archive = Path.Combine(Path.GetTempPath(), $"gbc-{_run}-template.tar");
        await using (var file = File.Create(archive))
        await using (var tar = new System.Formats.Tar.TarWriter(file))
            await tar.WriteEntryAsync(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "hello.txt") { DataStream = new MemoryStream("gbc"u8.ToArray()) });
        using var db = new ImageKit.Db();
        try
        {
            foreach (var name in new[] { leftover, another, plain }) await rig.Raw.UploadAsync(node, storage, "vztmpl", name, archive);
            var before = await rig.Raw.ContentAsync(node, storage, "vztmpl");
            Assert.Contains(before, v => v.EndsWith("/" + leftover, StringComparison.Ordinal));
            // This install as its database keeps it, with no app on the server.
            await using (var c = db.CreateDbContext())
            {
                c.Settings.Add(new Gitberth.Data.Setting { Key = Gitberth.Services.SettingKeys.InstallId, Value = install });
                await c.SaveChangesAsync();
            }
            var engines = new EngineSet(TestEngines.Docker().Home, rig.Proxmox);
            var locks = new AppLocks();
            var cleanup = new Gitberth.Disk.ServerTemplates(db, engines, new ServerApps(db, engines, ImageKit.Protector(), locks), locks,
                NullLogger<Gitberth.Disk.ServerTemplates>.Instance);

            var (removed, problem) = await cleanup.CleanAsync();

            Assert.Null(problem);
            Assert.Equal([$"{rig.Proxmox.Name}: {leftover}"], removed);
            var after = await rig.Raw.ContentAsync(node, storage, "vztmpl");
            Assert.Equal(before.Where(v => !v.EndsWith("/" + leftover, StringComparison.Ordinal)).Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal));
        }
        finally
        {
            foreach (var volume in (await rig.Raw.ContentAsync(node, storage, "vztmpl")).Where(v => v.EndsWith("/" + leftover, StringComparison.Ordinal)
                         || v.EndsWith("/" + another, StringComparison.Ordinal) || v.EndsWith("/" + plain, StringComparison.Ordinal)))
                await rig.Raw.DeleteContentAsync(node, storage, volume);
            File.Delete(archive);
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
