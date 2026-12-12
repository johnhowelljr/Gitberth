using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Postgres server Gitberth sets up, as it waits for it: the creation says it's initializing (never done) until the server
/// takes connections; a question Docker never answers is given up after a short while and asked again; a server whose
/// container stopped while it set itself up isn't waited for; and a sign-in check that never ends is said, not waited on.
/// </summary>
public sealed partial class DatabaseServiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // The servers' service on a docker CLI the test answers first (the host's answers the rest).
    private DatabaseServers ServersWith(Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>?> first, TimeSpan? askWait = null,
        TimeSpan? readyWait = null, Lazy<ImageService>? images = null, Lazy<AppCreator>? creator = null) =>
        new(TestEngines.Home(cli: new DockerCli(_options) { Runner = (args, options, ct) => first(args, ct) ?? _host.RunAsync(args, options, ct) }),
            new SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance, images, creator, _audit)
        {
            ReadyPoll = TimeSpan.FromMilliseconds(5),
            ReadyWait = readyWait ?? TimeSpan.FromMinutes(3),
            AskWait = askWait ?? TimeSpan.FromSeconds(30),
        };

    private static bool PgIsReady(IReadOnlyList<string> args) => args is ["exec", "postgres", "pg_isready", ..];

    [Fact]
    public async Task A_server_being_set_up_is_initializing_while_it_waits_to_take_connections_and_done_only_once_it_does()
    {
        // postgres:18 pulled into Docker's images in memory, then made through the create's own steps (its engine says it runs).
        var engine = new ImageKit.Engine();
        engine.Pulls["docker.io/library/postgres:18"] = (["""{"status":"Status: Downloaded newer image for postgres:18"}"""],
            () => engine.Add(ImageKit.Image(ImageKit.Id('5'), ["postgres:18"], ["postgres@" + ImageKit.Digest('5')], exposed: ["5432/tcp"],
                volumes: ["/var/lib/postgresql"])));
        var images = new ImageService(engine, new RegistryService(_db, _protector, engine), _options, new ImageKit.NoHttp(), NullLogger<ImageService>.Instance, _db)
        {
            ReadDisk = () => ImageKit.Plenty,
        };
        var creator = new AppCreator(new ImageKit.CreateSteps(), images, _options, NullLogger<AppCreator>.Instance);
        // Its first start: it takes no connections until the test says so.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takes = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var servers = ServersWith((args, ct) =>
        {
            if (!PgIsReady(args)) return null;
            asked.TrySetResult();
            return takes.Task.WaitAsync(ct);
        }, images: new Lazy<ImageService>(() => images), creator: new Lazy<AppCreator>(() => creator));

        var creation = servers.Create();
        await asked.Task.WaitAsync(Limit);

        // Its app is made and runs, but the server doesn't take connections yet: what create_postgres_server reports, and the
        // pages, is that it's initializing, never that it's done.
        Assert.Equal("Initializing", creation.Phase);
        Assert.False(creation.Completion.IsCompleted);

        takes.SetResult(new ProcessResult(0, "", ""));
        var result = await creation.Completion.WaitAsync(Limit);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(("Done", "postgres"), (creation.Phase, result.Key));
        Assert.Equal("postgres", await new SettingsService(_db, _protector).GetAsync(SettingKeys.DatabasesDefaultServer));
    }

    [Fact]
    public async Task A_question_docker_never_answers_is_given_up_after_a_short_wait_and_asked_again()
    {
        var asked = 0;
        var servers = ServersWith((args, ct) => !PgIsReady(args) ? null : Answer(ct), askWait: TimeSpan.FromMilliseconds(100));

        // The engine hangs on the first one, until the docker CLI is stopped; the next one is answered.
        async Task<ProcessResult> Answer(CancellationToken ct)
        {
            if (Interlocked.Increment(ref asked) == 1) await Task.Delay(Timeout.Infinite, ct);
            return new ProcessResult(0, "", "");
        }

        await servers.ReadyAsync("postgres").WaitAsync(Limit);

        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task A_server_whose_container_stopped_while_it_set_itself_up_isnt_waited_for()
    {
        // Its first start failed: the container exited, so docker exec is refused, and it never will take connections.
        _host.Containers.Clear();
        _host.Containers.Add(PostgresHost.Server("postgres", running: false));
        var asked = new List<string>();
        var servers = ServersWith((args, _) =>
        {
            lock (asked) asked.Add(string.Join(' ', args.Take(3)));
            return PgIsReady(args) ? Task.FromResult(new ProcessResult(1, "", "Error response from daemon: container postgres is not running")) : null;
        }, readyWait: TimeSpan.FromMinutes(10));

        await servers.ReadyAsync("postgres").WaitAsync(Limit);

        // Asked once, looked at once, and no more: not for the ten minutes it would wait for one that's running.
        Assert.Equal(["exec postgres pg_isready", "container inspect postgres"], asked);
    }

    [Fact]
    public async Task A_sign_in_check_that_never_ends_is_given_up_and_said_as_the_servers_problem()
    {
        // psql in the server's container never answers (a server that took the connection and hangs): the page that lists
        // the servers isn't held up for good.
        var servers = ServersWith((args, ct) => args is ["exec", ..] && args.Contains("psql") ? Hang(ct) : null, askWait: TimeSpan.FromMilliseconds(100));

        static async Task<ProcessResult> Hang(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ProcessResult(0, "", "");
        }

        var postgres = Assert.Single(await servers.ListAsync().WaitAsync(Limit));

        Assert.False(postgres.Usable);
        Assert.Equal("Gitberth couldn't sign in to it as postgres (it didn't answer within 0.1 seconds).", postgres.Problem);
    }
}
