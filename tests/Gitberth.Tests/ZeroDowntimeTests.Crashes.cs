using Gitberth.Data;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// A new version that crashes, and that Docker has already started again when the deploy looks: its state says that it runs
/// and that it ended with 0, as every start clears both. How it really ended is in the engine's events.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    private const string NewId = "3f9c2a1d5e6b7c8d9e0f";

    // The new version's state once Docker started it again, and what the events say it ended with.
    private void RestartedAfter(params string[] events) => _docker.Before = a => a switch
    {
        ["container", "inspect", "gb-web_next" or "gb-web"] when _docker.Find(a[^1]) is { Image: "gitberth/web:2" } =>
            new ProcessResult(0, $$"""[{"Id":"{{NewId}}","State":{"Running":true,"Status":"running","ExitCode":0,"OOMKilled":false},"RestartCount":1}]""", ""),
        ["events", ..] when a.Contains($"container={NewId}") => new ProcessResult(0, string.Join('\n', events), ""),
        _ => null,
    };

    private static string Event(string action, string? exitCode = null) =>
        "{\"Type\":\"container\",\"Action\":\"" + action + "\",\"Actor\":{\"ID\":\"" + NewId + "\",\"Attributes\":{" + (exitCode is null ? "" : "\"exitCode\":\"" + exitCode + "\",")
        + "\"image\":\"gitberth/web:2\",\"name\":\"gb-web_next\"}},\"time\":1798494370,\"timeNano\":1798494370842074634}";

    [Fact]
    public async Task A_crash_that_docker_restarted_is_said_with_the_code_it_ended_with()
    {
        RestartedAfter(Event("die", "139"));

        var (dep, _) = await RedeployAsync();

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.StartsWith("The new container exited (code 139).", dep.Error);
    }

    [Fact]
    public async Task A_program_docker_stopped_for_its_memory_and_restarted_ran_out_of_memory()
    {
        RestartedAfter(Event("oom"), Event("die", "137"));

        var (dep, _) = await RedeployAsync();

        Assert.StartsWith("The new container ran out of memory.", dep.Error);
    }

    [Fact]
    public async Task Without_the_events_its_state_is_all_there_is()
    {
        RestartedAfter("not an event");

        var (dep, _) = await RedeployAsync();

        Assert.StartsWith("The new container exited (code 0).", dep.Error);
    }
}
