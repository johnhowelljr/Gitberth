using System.Text.Json.Nodes;

namespace Gitberth.Tests;

/// <summary>
/// Late answers the other tests don't meet: a network made although its answer was lost, an update Docker hasn't made yet
/// when it's first checked on, a rename whose old name is still another container's, and a check Docker is too busy to
/// answer at first.
/// </summary>
public sealed partial class DockerLateChangeTests
{
    [Fact]
    public async Task A_network_made_while_its_answer_was_lost_counts_once_it_is_there()
    {
        var engine = new SlowEngine { Container = Container(Now(60)) };
        using var api = Api(engine);
        var create = api.CreateNetworkAsync(new JsonObject { ["Name"] = "web", ["Driver"] = "bridge" });
        await DoneWhileCheckedOnAsync(engine, 0, () => engine.Container!["NetworkSettings"]!["Networks"]!["web"] = new JsonObject());
        Assert.Equal("6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e", await create);
    }

    [Fact]
    public async Task An_update_checked_on_before_docker_made_it_is_checked_again_and_a_busy_check_is_asked_again()
    {
        var engine = new SlowEngine { Container = Container(Now(60)), BusyReads = 2 };
        using var api = Api(engine);
        var changes = engine.Changes;
        var update = api.UpdateContainerAsync(Id, new JsonObject { ["Memory"] = 536870912L });
        // The first checks find Docker too busy, then the old limit; it's there once Docker has made it.
        await Eventually.UntilAsync(() => engine.Calls.Count(c => c.StartsWith("GET /v1.56/containers/", StringComparison.Ordinal)) >= 3, "a check of the old limit");
        await DoneWhileCheckedOnAsync(engine, changes, () => engine.Container!["HostConfig"]!["Memory"] = 536870912L);
        Assert.Empty((JsonArray)(await update)["Warnings"]!);
    }

    [Fact]
    public async Task A_rename_whose_old_name_still_answers_is_a_timeout()
    {
        // The new name answers, but with another container's ID, and the old name is still there.
        var engine = new SlowEngine { Container = Container(Now(60)) };
        using var api = Api(engine, settleSeconds: 0.4);
        await Assert.ThrowsAsync<TimeoutException>(() => api.RenameContainerAsync("web-next-container", "web-next"));
    }
}
