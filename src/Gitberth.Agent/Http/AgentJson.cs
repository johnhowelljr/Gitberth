using System.Text.Json.Serialization;

namespace Gitberth.Agent;

/// <summary>What the agent says of itself: its version, and the Engine API version it speaks.</summary>
internal static class AgentInfo
{
    /// <summary>The Engine API version the agent answers as (Docker 27's): Gitberth changes containers from 1.44 on.</summary>
    public const string ApiVersion = "1.47";

    /// <summary>The oldest version it takes, as Docker 27 says.</summary>
    public const string MinApiVersion = "1.24";

    public static string Version { get; } = typeof(AgentInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

/// <summary>Docker's error answer.</summary>
internal sealed record ErrorAnswer([property: JsonPropertyName("message")] string Message);

/// <summary>GET /version, in Docker's shape.</summary>
internal sealed record VersionAnswer(
    PlatformAnswer Platform,
    List<ComponentAnswer> Components,
    string Version,
    string ApiVersion,
    string MinAPIVersion,
    string Os,
    string Arch,
    string KernelVersion,
    string GitCommit,
    string GoVersion,
    string BuildTime);

internal sealed record PlatformAnswer(string Name);

internal sealed record ComponentAnswer(string Name, string Version, Dictionary<string, string> Details);

/// <summary>POST containers/{id}/exec's body (the parts the agent uses).</summary>
internal sealed class ExecCreateBody
{
    public bool AttachStdin { get; set; }
    public bool AttachStdout { get; set; }
    public bool AttachStderr { get; set; }
    public bool Tty { get; set; }
    public List<int>? ConsoleSize { get; set; }
    public List<string>? Env { get; set; }
    public List<string>? Cmd { get; set; }
    public string? User { get; set; }
    public string? WorkingDir { get; set; }
    public bool Privileged { get; set; }
}

/// <summary>POST exec/{id}/start's body.</summary>
internal sealed class ExecStartBody
{
    public bool Detach { get; set; }
    public bool Tty { get; set; }
    public List<int>? ConsoleSize { get; set; }
}

internal sealed record IdAnswer(string Id);

/// <summary>GET exec/{id}/json, in Docker's shape.</summary>
internal sealed record ExecInspectAnswer(
    string ID,
    bool Running,
    int? ExitCode,
    ExecProcessConfig ProcessConfig,
    bool OpenStdin,
    bool OpenStderr,
    bool OpenStdout,
    bool CanRemove,
    string ContainerID,
    string DetachKeys,
    int Pid);

internal sealed record ExecProcessConfig(
    [property: JsonPropertyName("tty")] bool Tty,
    [property: JsonPropertyName("entrypoint")] string Entrypoint,
    [property: JsonPropertyName("arguments")] List<string> Arguments,
    [property: JsonPropertyName("privileged")] bool Privileged,
    [property: JsonPropertyName("user")] string User);

/// <summary>GET /gitberth/health: Docker's State.Health.</summary>
internal sealed record HealthAnswer(string Status, int FailingStreak, List<HealthLogAnswer> Log);

internal sealed record HealthLogAnswer(string Start, string End, int ExitCode, string Output);

/// <summary>
/// GET /gitberth/release: the deploy's release command in this start of the container (Gitberth's, not Docker's). State is
/// none, running, succeeded, failed, timedout or ran (at an earlier start); Output is what it printed from byte From to
/// byte Next (base64), Dropped when some of what was asked for isn't kept any more.
/// </summary>
internal sealed record ReleaseAnswer(string State, int? Deployment, int? ExitCode, string? Error, long From, long Next, byte[] Output, bool Dropped);

/// <summary>The X-Docker-Container-Path-Stat header of an archive's answer (base64 JSON, Go's FileMode bits).</summary>
internal sealed record PathStatAnswer(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("mode")] uint Mode,
    [property: JsonPropertyName("mtime")] string Mtime,
    [property: JsonPropertyName("linkTarget")] string LinkTarget);

/// <summary>Every JSON shape the agent reads or writes: source-generated, so nothing is reflected over at run time.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(RunSpec))]
[JsonSerializable(typeof(ErrorAnswer))]
[JsonSerializable(typeof(VersionAnswer))]
[JsonSerializable(typeof(ExecCreateBody))]
[JsonSerializable(typeof(ExecStartBody))]
[JsonSerializable(typeof(IdAnswer))]
[JsonSerializable(typeof(ExecInspectAnswer))]
[JsonSerializable(typeof(HealthAnswer))]
[JsonSerializable(typeof(ReleaseAnswer))]
[JsonSerializable(typeof(PathStatAnswer))]
internal sealed partial class AgentJson : JsonSerializerContext;
