using System.Net;
using Gitberth.Agent;
using Gitberth.Docker;

namespace Gitberth.Tests.Agent;

/// <summary>
/// A restore's new container (run --hold): its app waits until Gitberth has put its data back and written hold-done in the
/// agent's folder, a stop or the hold's limit ending the wait without it; and a save's copy (GET archive with pause=1) pauses
/// the app for exactly the copy.
/// </summary>
public sealed class AgentHoldTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string _dir = Directory.CreateTempSubdirectory("gbagent-hold-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Holds_until_hold_done_is_written_then_lets_the_app_start_and_at_once_once_it_is_there()
    {
        using var stopped = new ManualResetEventSlim();
        Assert.False(Hold.Released(_dir));
        var waiting = Task.Run(() => Hold.Until(_dir, stopped, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(10)));
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted);

        await File.WriteAllTextAsync(Path.Combine(_dir, Hold.DoneFile), "restored\n");

        Assert.Equal(Hold.Outcome.Released, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        // A later start of the same container finds it there.
        Assert.True(Hold.Released(_dir));
        Assert.Equal(Hold.Outcome.Released, Hold.Until(_dir, stopped, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_stop_or_the_limit_ends_the_hold_without_the_app()
    {
        using var stopped = new ManualResetEventSlim();
        Assert.Equal(Hold.Outcome.TimedOut, Hold.Until(_dir, stopped, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5)));
        stopped.Set();
        Assert.Equal(Hold.Outcome.Stopped, Hold.Until(_dir, stopped, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(5)));
        Assert.False(Hold.Released(_dir));
    }

    [Fact]
    public async Task Post_start_lets_a_held_app_start_by_writing_hold_done_and_is_a_404_where_nothing_is_held()
    {
        using var logs = LogStore.Open(Path.Combine(_dir, "logs"));
        var agent = Path.Combine(_dir, "agent");
        AgentApi Api(Action? letStart) => new(new AgentKey(Key), logs, new ExecTable(), new ScriptedLauncher(c => new ScriptedProcess(c, (_, _, _) => 0)), () => null,
            new ContainerArchive(agent), letStart: letStart);

        using (var held = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), Api(() => Hold.MarkDone(agent))))
        {
            held.Start();
            using var client = DockerApi.ForAgent("127.0.0.1", Key, held.Port);
            Assert.False(Hold.Released(agent));
            await client.SendAsync(HttpMethod.Post, "gitberth/start");
            Assert.True(Hold.Released(agent));
            // Without the key, nothing.
            using var stranger = DockerApi.ForAgent("127.0.0.1", "not-" + Key, held.Port);
            Assert.Equal(401, (await Assert.ThrowsAsync<DockerApiException>(() => stranger.SendAsync(HttpMethod.Post, "gitberth/start"))).Status);
        }

        using var plain = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), Api(null));
        plain.Start();
        using var other = DockerApi.ForAgent("127.0.0.1", Key, plain.Port);
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => other.SendAsync(HttpMethod.Post, "gitberth/start"))).Status);
    }

    [Fact]
    public async Task A_copy_with_pause_stops_the_app_for_exactly_the_copy_and_one_without_never_does()
    {
        if (!OperatingSystem.IsLinux()) return;
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "note.txt"), "kept\n");
        var calls = new List<bool>();
        using var logs = LogStore.Open(Path.Combine(_dir, "logs"));
        var api = new AgentApi(new AgentKey(Key), logs, new ExecTable(), new ScriptedLauncher(c => new ScriptedProcess(c, (_, _, _) => 0)), () => null,
            new ContainerArchive(Path.Combine(_dir, "agent")), pauseApp: stop =>
            {
                lock (calls) calls.Add(stop);
                return true;
            });
        using var server = new AgentServer(new IPEndPoint(IPAddress.Loopback, 0), api);
        server.Start();
        using var client = DockerApi.ForAgent("127.0.0.1", Key, server.Port);

        await using (var plain = await client.GetArchiveAsync("app", data))
            await plain.CopyToAsync(Stream.Null);
        Assert.Empty(calls);

        using var copy = new MemoryStream();
        await using (var paused = await client.GetArchiveAsync("app", data, pauseApp: true))
            await paused.CopyToAsync(copy);
        Assert.True(copy.Length > 0);
        Assert.Equal([true, false], calls);
    }
}
