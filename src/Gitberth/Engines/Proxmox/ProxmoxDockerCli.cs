using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Logs;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// A Proxmox server's command face, shaped like the docker CLI (<see cref="IDockerCli"/>): its versions, the containers
/// (docker ps, inspect with their health, state), and start, stop and restart, each answered as the docker command would.
/// In a container Gitberth made there for one of its apps, its agent answers docker logs and docker exec too. A command it
/// can't run yet fails, saying it isn't available on Proxmox LXC yet; a question about what it doesn't have (images,
/// volumes, names on a network) has the answer a failed command gives.
/// </summary>
internal sealed class ProxmoxDockerCli(ProxmoxEngine engine) : IDockerCli
{
    /// <summary>The bridge Gitberth's containers join there.</summary>
    public string Network => engine.Server.Bridge;

    public Task<IReadOnlyList<string>> GetLogOptionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// docker logs, through the container's agent (<see cref="LogsAsync"/>); no other docker command runs there: only the
    /// command's name is said, since its arguments can hold secrets.
    /// </summary>
    public Task<ProcessResult> RunAsync(IEnumerable<string> args, ProcessOptions? processOptions = null, CancellationToken ct = default)
    {
        var list = args.ToList();
        return list is ["logs", ..] ? LogsAsync(list, processOptions, ct) : Task.FromResult(ProxmoxEngine.NotYetRun($"docker {list.FirstOrDefault() ?? ""}".TrimEnd()));
    }

    /// <summary>
    /// docker logs [-f|--follow] [-t|--timestamps] [-n|--tail N|all] &lt;container&gt;, as the command answers it, through the
    /// container's agent: each line (stamped as Docker stamps them, with --timestamps) to the options' OnLine as it comes,
    /// stdout's lines in its stdout and stderr's in its stderr, until the container's app ends (with --follow) or the lines
    /// are given. A container without the agent can't give its logs (not available yet), and one that isn't there is the
    /// command's own failure.
    /// </summary>
    private async Task<ProcessResult> LogsAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
    {
        var (follow, timestamps, tail, container) = (false, false, "all", (string?)null);
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "-f" or "--follow") follow = true;
            else if (arg is "-t" or "--timestamps") timestamps = true;
            else if (arg is "-n" or "--tail" && i + 1 < args.Count) tail = args[++i];
            else if (arg.StartsWith("--tail=", StringComparison.Ordinal)) tail = arg["--tail=".Length..];
            else if (arg.StartsWith('-')) return new ProcessResult(1, "", $"docker logs {arg} isn't available on Proxmox LXC yet.");
            else container = arg;
        }
        if (container is null) return new ProcessResult(1, "", "\"docker logs\" requires exactly 1 argument.");
        if (tail != "all" && (!int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var lines) || lines < 0))
            return new ProcessResult(1, "", $"invalid value for \"tail\": {tail}");
        var query = $"stdout=1&stderr=1&timestamps=1&tail={Uri.EscapeDataString(tail)}{(follow ? "&follow=1" : "")}";
        var max = options?.MaxCapture ?? 4 * 1024 * 1024;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        try
        {
            using var response = await engine.ViaAgentAsync(container, "Reading a container's logs", a => a.Api.LogsAsync(a.Name, query, ct), null, ct);
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var frames = new LogFrames(tty: false);
            var buffer = new byte[64 * 1024];
            var read = new List<RawLine>();
            int n;
            while ((n = await body.ReadAsync(buffer, ct)) > 0)
            {
                frames.Push(buffer.AsSpan(0, n), read);
                Say(read);
            }
            frames.Flush(read);
            Say(read);
            return new ProcessResult(0, stdout.ToString(), stderr.ToString());
        }
        catch (Exception ex) when (ex is EngineException or DockerApiException or HttpRequestException or IOException or NotSupportedException or TimeoutException)
        {
            return new ProcessResult(1, stdout.ToString(), ex is DockerApiException or EngineException ? $"Error response from daemon: {ex.Message}" : ex.Message);
        }

        // Each line as the command prints it, to OnLine and to its stream's part of the result (its end, up to the most kept).
        void Say(List<RawLine> read)
        {
            foreach (var line in read)
            {
                var text = timestamps ? line.Time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'00Z '", CultureInfo.InvariantCulture) + line.Text : line.Text;
                options?.OnLine?.Invoke(text);
                var into = line.Stream == LogStreamKind.Stderr ? stderr : stdout;
                into.Append(text).Append('\n');
                if (into.Length > max) into.Remove(0, into.Length - max);
            }
            read.Clear();
        }
    }

    /// <summary>docker exec, through the container's agent: its exit code, its stdout and stderr (their end, up to <paramref name="maxCapture"/>).</summary>
    public async Task<ProcessResult> ExecAsync(string container, IReadOnlyList<string> command, string? stdin = null,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default, int maxCapture = 1024 * 1024)
    {
        using var stdout = new MemoryStream();
        try
        {
            var ran = await engine.ViaAgentAsync(container, "Running a command in a container", a => a.Api.ExecAsync(a.Name, command, environment,
                stdin is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(stdin)), stdout, ct), () => stdout.Length == 0, ct);
            var text = Encoding.UTF8.GetString(stdout.ToArray());
            return new ProcessResult(ran.ExitCode, text.Length > maxCapture ? text[^maxCapture..] : text, ran.StdErr);
        }
        catch (NotSupportedException ex)
        {
            return new ProcessResult(1, "", ex.Message);
        }
        catch (Exception ex) when (ex is EngineException or DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            return new ProcessResult(1, "", $"Error response from daemon: {ex.Message}");
        }
    }

    /// <summary>Nothing it does makes events of its own to expect: its events are polled.</summary>
    public IDisposable Expect(string type, IReadOnlyCollection<string> actions, params string[] subjects) => NoLease.Instance;

    public Task<DockerInfo> GetInfoAsync(TimeSpan maxAge, CancellationToken ct = default) => GetInfoAsync(ct);

    /// <summary>Proxmox VE's version as the server's, with no CLI of its own; what kept it from being read, when something did.</summary>
    public async Task<DockerInfo> GetInfoAsync(CancellationToken ct = default)
    {
        try
        {
            return new DockerInfo((await engine.VersionAsync(ct)).Version, null, null);
        }
        catch (EngineException ex)
        {
            return new DockerInfo(null, null, ex.Message);
        }
    }

    public Task EnsureNetworkAsync(CancellationToken ct = default) => Task.FromException(ProxmoxEngine.NotYet("Making Gitberth's network"));

    public Task<string?> ConnectToNetworkAsync(string container, CancellationToken ct = default) =>
        Task.FromResult<string?>(ProxmoxEngine.NotYet("Joining a container to Gitberth's network").Message);

    public Task<Version?> ServerApiVersionAsync(CancellationToken ct = default) => Task.FromResult<Version?>(DockerApi.NewestApi);

    /// <summary>No names are answered on its bridge yet.</summary>
    public Task<List<(string Host, string Ip)>> NetworkHostsAsync(CancellationToken ct = default) => Task.FromResult(new List<(string Host, string Ip)>());

    /// <summary>docker ps -a: every container (Gitberth's own only, with <paramref name="managedOnly"/>), or why it couldn't.</summary>
    public async Task<(List<ContainerSummary> Containers, string? Error)> ListContainersAsync(bool managedOnly, CancellationToken ct = default)
    {
        try
        {
            var listed = await engine.ListAsync(ct);
            var now = engine.Now;
            var list = listed.OrderBy(c => c.Vmid)
                .Select(c => new ContainerSummary(c.Name, ProxmoxShapes.State(c), ProxmoxShapes.StatusText(c, now), ProxmoxShapes.Image(c),
                    ProxmoxShapes.PortsText(c), ProxmoxShapes.Labels(c.Notes, c.Tags, c.Node, c.Vmid), ProxmoxShapes.Command(c).Split(' ', 2)[0], c.Id))
                .Where(c => !managedOnly || c.Labels.GetValueOrDefault("gitberth.managed") == "true")
                .ToList();
            return (list, null);
        }
        catch (EngineException ex)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>
    /// The named containers in full, read live, with their health where Gitberth's agent says one; ones that aren't there
    /// are left out, and none when they can't be read.
    /// </summary>
    public async Task<List<ContainerDetails>> InspectContainersAsync(IReadOnlyCollection<string> names, CancellationToken ct = default)
    {
        if (names.Count == 0) return [];
        try
        {
            var found = await engine.FindAsync(names, ct);
            var inspects = new JsonArray();
            foreach (var c in found) inspects.Add(await engine.InspectOfAsync(c, ct));
            return DockerCli.ParseContainerDetails(inspects.ToJsonString());
        }
        catch (EngineException)
        {
            return [];
        }
    }

    /// <summary>Its state, with its health where Gitberth's agent says one (its image's HEALTHCHECK).</summary>
    public async Task<ContainerState?> InspectStateAsync(string name, CancellationToken ct = default)
    {
        if (await FindOrNullAsync(name, ct) is not { } c) return null;
        var health = await engine.HealthAsync(c, ct) is { } h && h["Status"] is JsonValue v && v.TryGetValue<string>(out var status) && status.Length > 0 ? status : null;
        return new ContainerState(c.Running, ProxmoxShapes.State(c), 0, 0, health, false);
    }

    /// <summary>When it started, to the second, while it runs.</summary>
    public async Task<DateTime?> StartedAtAsync(string name, CancellationToken ct = default) =>
        await FindOrNullAsync(name, ct) is { Running: true, StartedAt: { } at } ? new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc) : null;

    public async Task<bool> ContainerExistsAsync(string name, CancellationToken ct = default) => await FindOrNullAsync(name, ct) is not null;

    // The container, or null when it isn't there or can't be read: as the docker command's failure reads.
    private async Task<ProxmoxContainer?> FindOrNullAsync(string name, CancellationToken ct)
    {
        try
        {
            return await engine.FindAsync(name, ct);
        }
        catch (EngineException)
        {
            return null;
        }
    }

    public Task<bool> ImageExistsAsync(string image, CancellationToken ct = default) => Task.FromResult(false);

    public Task<string?> ImageLabelAsync(string image, string label, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task<IReadOnlyDictionary<string, string>> ImageLabelsAsync(string image, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    public Task<IReadOnlyList<string>> ImageVolumesAsync(string image, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<ProcessResult> UpdateRestartPolicyAsync(string name, string policy, CancellationToken ct = default) =>
        Task.FromResult(ProxmoxEngine.NotYetRun("Changing a container's restart policy"));

    public Task<string?> AddNetworkAliasAsync(string container, string alias, CancellationToken ct = default) =>
        Task.FromResult<string?>(ProxmoxEngine.NotYet("Giving a container a name on a network").Message);

    /// <summary>docker start.</summary>
    public Task<ProcessResult> StartAsync(string name, CancellationToken ct = default) => PowerAsync(name, c => engine.StartAsync(c, ct), ct);

    /// <summary>docker stop: its stop signal, then stopped at once after <paramref name="timeoutSeconds"/>.</summary>
    public Task<ProcessResult> StopAsync(string name, int timeoutSeconds = 20, CancellationToken ct = default) =>
        PowerAsync(name, c => engine.StopAsync(c, timeoutSeconds, ct), ct);

    /// <summary>docker restart, stopped at once 20 s into the stop.</summary>
    public Task<ProcessResult> RestartAsync(string name, CancellationToken ct = default) => PowerAsync(name, c => engine.RestartAsync(c, 20, ct), ct);

    /// <summary>docker stop for a container Gitberth didn't deploy: 60 s for a database's image, else 20 (it says no stop timeout of its own).</summary>
    public Task<ProcessResult> StopStandaloneAsync(string name, Func<string, bool> isDatabase, CancellationToken ct = default) =>
        PowerAsync(name, c => engine.StopAsync(c, DockerCli.StandaloneStopSeconds(null, isDatabase(ProxmoxShapes.Image(c))), ct), ct);

    /// <summary>docker restart for a container Gitberth didn't deploy, with the stop <see cref="StopStandaloneAsync"/> gives it.</summary>
    public Task<ProcessResult> RestartStandaloneAsync(string name, Func<string, bool> isDatabase, CancellationToken ct = default) =>
        PowerAsync(name, c => engine.RestartAsync(c, DockerCli.StandaloneStopSeconds(null, isDatabase(ProxmoxShapes.Image(c))), ct), ct);

    // A start, stop or restart as the docker command answers it: the name on stdout when it's done, else why not.
    private async Task<ProcessResult> PowerAsync(string name, Func<ProxmoxContainer, Task> act, CancellationToken ct)
    {
        try
        {
            if (await engine.FindAsync(name, ct) is not { } c) return new ProcessResult(1, "", $"Error response from daemon: No such container: {name}");
            await act(c);
            return new ProcessResult(0, name + "\n", "");
        }
        catch (EngineException ex)
        {
            return new ProcessResult(1, "", ex.Message);
        }
    }

    /// <summary>It has no stop timeout of its own; its image, as Gitberth shows it.</summary>
    public async Task<(int? StopTimeout, string Image)> StopSettingsAsync(string name, CancellationToken ct = default) =>
        await FindOrNullAsync(name, ct) is { } c ? (null, ProxmoxShapes.Image(c)) : (null, "");

    public Task<ProcessResult> RemoveAsync(string name, CancellationToken ct = default) => Task.FromResult(ProxmoxEngine.NotYetRun("Removing a container"));

    public Task<ProcessResult> RenameAsync(string from, string to, CancellationToken ct = default) => Task.FromResult(ProxmoxEngine.NotYetRun("Renaming a container"));

    /// <summary>docker logs --tail: through the container's agent (<see cref="LogsAsync"/>).</summary>
    public Task<ProcessResult> LogsTailAsync(string name, int lines, CancellationToken ct = default) =>
        RunAsync(["logs", "--tail", lines.ToString(CultureInfo.InvariantCulture), name], null, ct);

    public Task<List<string>> ListImageTagsAsync(string repository, CancellationToken ct = default) => Task.FromResult(new List<string>());

    public Task<List<string>> ListImageTagsUnderAsync(string prefix, CancellationToken ct = default) => Task.FromResult(new List<string>());

    public Task<string?> ImageIdAsync(string reference, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>No container is made from an image of Gitberth's there yet.</summary>
    public Task<List<string>> ContainersOfImageAsync(string imageId, CancellationToken ct = default) => Task.FromResult(new List<string>());

    public Task<ProcessResult> RemoveImageAsync(string image, CancellationToken ct = default) => Task.FromResult(ProxmoxEngine.NotYetRun("Removing an image"));

    public Task<ProcessResult> PruneDanglingImagesAsync(string slug, CancellationToken ct = default) =>
        Task.FromResult(ProxmoxEngine.NotYetRun("Clearing an app's old images"));

    public Task<ProcessResult> RemoveVolumeAsync(string name, CancellationToken ct = default) => Task.FromResult(ProxmoxEngine.NotYetRun("Removing a volume"));

    /// <summary>Volumes can't be asked about there yet.</summary>
    public Task<IReadOnlySet<string>?> VolumeNamesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlySet<string>?>(null);

    /// <summary>Files can't be read from its containers yet.</summary>
    public Task<string?> ReadContainerFileAsync(string container, string path, CancellationToken ct = default) => Task.FromResult<string?>(null);

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();

        public void Dispose()
        {
        }
    }
}
