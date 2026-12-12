using System.Globalization;
using System.Net;
using Gitberth.Agent;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Tests.Agent;
using Gitberth.Workbench;
using LogRecord = Gitberth.Agent.LogRecord;
using LogStore = Gitberth.Agent.LogStore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Gitberth's agent in this process, on a loopback port, as the agent in a server's container answers Gitberth: its own API
/// (src/Gitberth.Agent) with the container's key, its log, its commands as the test scripts them (each start written down,
/// with its user), its files operations (the agent's own files command, over a folder of the test's for each mount path),
/// and its health check when the test gives one. An engine's client for any address reaches it here
/// (<see cref="ClientFor"/>), so no test ever dials the LAN.
/// </summary>
internal sealed class AgentStandIn : IDisposable
{
    /// <summary>The app's key, as ServerApps makes one: 64 hex digits.</summary>
    public const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _dir = Directory.CreateTempSubdirectory("gbagent-standin-").FullName;
    private readonly ExecTable _execs = new();

    /// <param name="at">Where it listens: a port of its own on 127.0.0.1 unless a test gives one (an address of the loopback's own at the agents' port).</param>
    public AgentStandIn(string key = Key, IPEndPoint? at = null)
    {
        Logs = LogStore.Open(Path.Combine(_dir, "logs"));
        Launcher = new ScriptedLauncher(c => new ScriptedProcess(c, (i, o, e) => Body(c, i, o, e)));
        Server = new AgentServer(at ?? new IPEndPoint(IPAddress.Loopback, 0), new AgentApi(new AgentKey(key), Logs, _execs, Launcher, () => Health,
            new ContainerArchive(Path.Combine(_dir, "agent"))));
        Server.Start();
    }

    /// <summary>The app's output, as the agent keeps it.</summary>
    public LogStore Logs { get; }

    /// <summary>Every command started, with its config (its command, user, terminal…).</summary>
    public ScriptedLauncher Launcher { get; }

    public AgentServer Server { get; }

    /// <summary>The image's health check, when the test gives the container one.</summary>
    public HealthMonitor? Health { get; set; }

    /// <summary>The folder each mount path stands for, for the agent's files command.</summary>
    public Dictionary<string, string> Mounts { get; } = new(StringComparer.Ordinal);

    /// <summary>What a command that isn't a files one does, with its stdin, stdout and stderr: its exit code (0 by default).</summary>
    public Func<ExecConfig, Stream, Stream, Stream, int> Run { get; set; } = (_, _, _, _) => 0;

    /// <summary>The addresses the engine made clients for, in order.</summary>
    public List<string> Addresses { get; } = [];

    /// <summary>A folder of the test's, as the mount at <paramref name="path"/> (/data) in the container.</summary>
    public string Mount(string path)
    {
        var folder = Path.Combine(_dir, "mounts", Mounts.Count.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        Mounts[path] = folder;
        return folder;
    }

    /// <summary>A line the app wrote, on stdout (1) or stderr (2), at <paramref name="at"/>.</summary>
    public void Wrote(string line, DateTime at, byte stream = 1) => Logs.Append(stream, LogRecord.Nanos(at), System.Text.Encoding.UTF8.GetBytes(line + "\n"));

    /// <summary>An engine's client of the agent at an address: whatever the address, this agent (written down).</summary>
    public DockerApi ClientFor(string address, string key)
    {
        lock (Addresses) Addresses.Add(address);
        return DockerApi.ForAgent("127.0.0.1", key, Server.Port);
    }

    // A files command runs the agent's own operation over the test's folder for its mount; anything else is the test's.
    private int Body(ExecConfig c, Stream stdin, Stream stdout, Stream stderr)
    {
        var cmd = c.Cmd;
        if (cmd.Count >= 5 && cmd[0] == AppFiles.AgentPath && cmd[1] == "files" && Mounts.TryGetValue(cmd[3], out var folder))
            return FilesCommand.Run([cmd[2], folder, .. cmd.Skip(4)], stdin, stdout, stderr);
        return Run(c, stdin, stdout, stderr);
    }

    public void Dispose()
    {
        Server.Dispose();
        Logs.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>
/// The keys of Gitberth's agents as a test has them: this install's ID, and each app's server and key; every ask written
/// down (whether it read afresh), never the key.
/// </summary>
internal sealed class KeysStandIn(string install) : IAgentKeys
{
    public string Install { get; } = install;

    /// <summary>Each app's server and key, by its ID.</summary>
    public Dictionary<int, (string EngineId, string Key)> Apps { get; } = [];

    /// <summary>Each ask for a key: the app's ID, and whether it read afresh.</summary>
    public List<(int App, bool Fresh)> Asked { get; } = [];

    public Task<string?> InstallIdAsync(CancellationToken ct = default) => Task.FromResult<string?>(Install);

    public Task<string?> KeyAsync(string engineId, IReadOnlyDictionary<string, string> labels, bool fresh = false, CancellationToken ct = default)
    {
        if (ServerNames.AppOf(labels, Install) is not int id) return Task.FromResult<string?>(null);
        lock (Asked) Asked.Add((id, fresh));
        return Task.FromResult(Apps.TryGetValue(id, out var app) && app.EngineId == engineId ? app.Key : null);
    }
}

/// <summary>Containers as Gitberth's deploys leave them on a server, for the agent's tests.</summary>
internal static class ServerAgents
{
    /// <summary>This test install's ID.</summary>
    public const string Install = "3f2a9c1d-5b6e-4c7d-8e9f-0a1b2c3d4e5f";

    /// <summary>The notes a deploy writes on an app's container: its image, its labels (its install's and app's) and its ports.</summary>
    public static string Notes(int appId, string slug, string install = Install, int port = 8080, string image = "gitberth/shop:1a2b3c4") =>
        ProxmoxNotes.Write($"{slug}, deployed by Gitberth.", image, new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(appId, slug, install)))
        {
            [ServerNames.DeploymentLabel] = "4",
        }, [(port, "tcp")]);
}
