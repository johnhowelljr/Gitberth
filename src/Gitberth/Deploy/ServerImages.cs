using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Docker;

namespace Gitberth.Deploy;

/// <summary>Where Gitberth's agent is: the file it adds to every image it ships to a server.</summary>
public interface IAgentFiles
{
    /// <summary>The agent for a platform (linux/amd64); null when this Gitberth has none for it.</summary>
    string? PathFor(string platform);
}

/// <summary>
/// The agents Gitberth's own image carries: /app/agent/&lt;os&gt;-&lt;arch&gt;/gitberth-agent (under AppContext.BaseDirectory),
/// which its Dockerfile's agent stage publishes where it can (an amd64 builder publishes linux-amd64).
/// </summary>
public sealed class AgentFiles : IAgentFiles
{
    public string? PathFor(string platform)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "agent", platform.Replace('/', '-'), "gitberth-agent");
        return File.Exists(path) ? path : null;
    }
}

/// <summary>An image as `docker image inspect` describes it: its ID, platform and size, and the settings a container takes from it.</summary>
/// <param name="Config">Its Config: Entrypoint, Cmd, Env, WorkingDir, User, StopSignal, Healthcheck, ExposedPorts, Labels…</param>
public sealed record ImageInspect(string Id, string Os, string Architecture, long Size, JsonObject Config)
{
    /// <summary>Its environment, NAME=value each, in its order.</summary>
    public IReadOnlyList<string> Env => Config["Env"] is JsonArray env ? [.. env.Select(e => e is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

    /// <summary>The first image `docker image inspect` printed; null when it printed none, or nothing readable.</summary>
    public static ImageInspect? Parse(string json)
    {
        try
        {
            if ((JsonNode.Parse(json) is JsonArray list ? list.FirstOrDefault() : null) is not JsonObject image) return null;
            return new ImageInspect(Str(image, "Id"), Str(image, "Os"), Str(image, "Architecture"),
                image["Size"] is JsonValue size && size.TryGetValue<long>(out var bytes) ? bytes : 0, image["Config"] as JsonObject ?? []);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}

/// <summary>
/// The image an app runs on a server, made from the one it runs on this host: the same, with Gitberth's agent added in one
/// layer as its first process. The layer's Dockerfile is Gitberth's own, two lines and what Proxmox reads from an image:
/// <code>
/// FROM &lt;image&gt;
/// COPY gitberth-agent run.json /.gitberth/
/// USER root
/// WORKDIR /
/// STOPSIGNAL SIGPWR
/// ENTRYPOINT ["/.gitberth/gitberth-agent", "run"]
/// CMD []
/// </code>
/// Proxmox makes a container's first process, user (lxc.init.uid), folder and stop signal (lxc.signal.halt) from the
/// image's: the agent runs as root, from /, and a clean shutdown sends it SIGPWR, which it turns into the image's own stop
/// signal for the app. The image's own command, folder, user, stop signal and health check (with the app's own settings
/// over them, as docker run would put them) go in run.json, which the agent starts the app from.
/// </summary>
public static class ServerImages
{
    /// <summary>The one platform a Proxmox server runs Gitberth's images on.</summary>
    public const string Platform = "linux/amd64";

    /// <summary>Where the layered image is tagged on this host's engine while it's saved: gitberth-server/&lt;slug&gt;:&lt;deploy&gt;.</summary>
    public const string Repository = "gitberth-server";

    /// <summary>What a deploy says when this Gitberth has no agent to add.</summary>
    public const string NoAgent = "This Gitberth has no agent for Proxmox servers: it comes in Gitberth's image.";

    /// <summary>The layer's Dockerfile, over <paramref name="image"/>.</summary>
    public static string Dockerfile(string image) =>
        $"FROM {image}\nCOPY gitberth-agent run.json /.gitberth/\nUSER root\nWORKDIR /\nSTOPSIGNAL SIGPWR\nENTRYPOINT [\"/.gitberth/gitberth-agent\", \"run\"]\nCMD []\n";

    /// <summary>Why an image can't run on a server, in one sentence; null when it can (linux/amd64, with a command).</summary>
    public static string? Problem(string image, ImageInspect facts)
    {
        var platform = $"{(facts.Os.Length > 0 ? facts.Os : "?")}/{(facts.Architecture.Length > 0 ? facts.Architecture : "?")}";
        if (platform != Platform) return $"{image} is built for {platform}, and a Proxmox server runs {Platform} images only.";
        return null;
    }

    /// <summary>
    /// run.json: how the agent starts the app, in Docker's image Config shape (Entrypoint, Cmd, WorkingDir, User, StopSignal,
    /// Healthcheck), from the image's Config with the app's own settings over it, as docker run would put them: its own
    /// entrypoint drops the image's command; a Railpack image's command of several words goes as one, through its bash -c;
    /// a health check of its own keeps what it doesn't set from the image's, and "none" turns the image's off.
    /// </summary>
    public static JsonObject RunSpec(JsonObject config, GitExtras? x, bool railpack)
    {
        List<string>? entrypoint = x?.Entrypoint is { } own ? [.. own] : Strings(config["Entrypoint"]);
        List<string>? cmd = x?.Command is { } command ? railpack && x.Entrypoint is null && command.Count > 1 ? [ContainerSpec.ShellJoin(command)] : [.. command]
            : x?.Entrypoint is not null ? null
            : Strings(config["Cmd"]);
        var spec = new JsonObject
        {
            ["Entrypoint"] = entrypoint is { Count: > 0 } e ? new JsonArray([.. e.Select(w => (JsonNode?)w)]) : null,
            ["Cmd"] = cmd is { Count: > 0 } c ? new JsonArray([.. c.Select(w => (JsonNode?)w)]) : null,
            ["WorkingDir"] = x?.WorkingDir ?? Str(config["WorkingDir"]),
            ["User"] = x?.User ?? Str(config["User"]),
            ["StopSignal"] = x?.StopSignal ?? Str(config["StopSignal"]),
            ["Healthcheck"] = Health(config["Healthcheck"] as JsonObject, x?.Health),
        };
        return spec;
    }

    /// <summary>Whether run.json gives the agent a command to start: an entrypoint or a command.</summary>
    public static bool HasCommand(JsonObject spec) => spec["Entrypoint"] is JsonArray { Count: > 0 } || spec["Cmd"] is JsonArray { Count: > 0 };

    // The image's health check with the app's over it, field by field, as Docker merges them; none for none.
    private static JsonObject? Health(JsonObject? image, GitHealth? own)
    {
        if (own is { Mode: HealthMode.Disabled }) return new JsonObject { ["Test"] = new JsonArray("NONE") };
        var merged = image?.DeepClone() as JsonObject ?? [];
        if (own is { Mode: HealthMode.Custom } h)
        {
            if (h.Test is { Count: > 0 } test) merged["Test"] = new JsonArray([.. test.Select(t => (JsonNode?)t)]);
            if (h.Interval is { } interval) merged["Interval"] = Nanos(interval);
            if (h.Timeout is { } timeout) merged["Timeout"] = Nanos(timeout);
            if (h.Retries is { } retries) merged["Retries"] = retries;
            if (h.StartPeriod is { } start) merged["StartPeriod"] = Nanos(start);
            if (h.StartInterval is { } every) merged["StartInterval"] = Nanos(every);
        }
        return merged.Count == 0 ? null : merged;
    }

    private static long Nanos(TimeSpan span) => span.Ticks * 100;

    private static List<string>? Strings(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")] : null;

    private static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>
    /// The environment a server's container gets, NAME=value each: the image's own, with the deploy's values over them by
    /// name (in the image's order, then the new ones in the deploy's), then the agent's key.
    /// </summary>
    public static List<string> Env(IReadOnlyList<string> image, IReadOnlyList<EnvValue> deploy, string agentKey)
    {
        var values = new List<(string Key, string Value)>();
        foreach (var pair in image)
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            if (key == AgentKeyName) continue;
            values.Add((key, eq < 0 ? "" : pair[(eq + 1)..]));
        }
        foreach (var e in deploy.Where(e => e.Key != AgentKeyName))
        {
            var at = values.FindIndex(v => v.Key == e.Key);
            if (at >= 0) values[at] = (e.Key, e.Value);
            else values.Add((e.Key, e.Value));
        }
        values.Add((AgentKeyName, agentKey));
        return [.. values.Select(v => $"{v.Key}={v.Value}")];
    }

    /// <summary>The variable the agent takes its key from (and wipes, so the app never sees it).</summary>
    public const string AgentKeyName = "GITBERTH_AGENT_KEY";

    /// <summary>
    /// The size of a container's own disk for an image of <paramref name="imageBytes"/>: twice the image and 1 GiB more, at
    /// least 2 GiB, in whole GiB. On a thin storage it costs only what's written.
    /// </summary>
    public static int RootGiB(long imageBytes) =>
        Math.Max(2, (int)Math.Ceiling(2.0 * Math.Max(0, imageBytes) / (1L << 30)) + 1);

    /// <summary>A size for the log: "5.6 MB".</summary>
    public static string Megabytes(long bytes) => (bytes / 1e6).ToString(bytes < 10_000_000 ? "0.0" : "0", CultureInfo.InvariantCulture) + " MB";
}
