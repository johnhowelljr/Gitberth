using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// One-off commands in a container of their own, through Docker's Engine API: one that runs and fails with its output,
/// one whose start Docker refuses for want of a shell, one that runs past its time, one like a container that's gone or
/// there; and the release commands of a Compose app's deploy and of an image change, when they can't run or don't finish.
/// </summary>
public sealed class OneOffLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-oneoff-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitberthOptions _options;

    public OneOffLeftoversTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new GitberthOptions { DataDir = _dir };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static readonly JsonObject Body = JsonNode.Parse("""
        {"Image":"api:1","Env":["A=1"],"HostConfig":{"NetworkMode":"gitberth","RestartPolicy":{"Name":"unless-stopped"}},
         "NetworkingConfig":{"EndpointsConfig":{"gitberth":{"Aliases":["api"]}}}}
        """)!.AsObject();

    private (OneOffRunner Runner, EngineAnswers Engine, LogLines<OneOffRunner> Log) Runner(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> engine,
        Func<IReadOnlyList<string>, ProcessOptions?, CancellationToken, Task<ProcessResult>>? cli = null)
    {
        var answers = new EngineAnswers(engine);
        var docker = new DockerCli(_options) { Runner = cli ?? ((_, _, _) => Task.FromResult(new ProcessResult(0, "", ""))) };
        var log = new LogLines<OneOffRunner>();
        return (new OneOffRunner(TestEngines.Home(api: answers.Api(), cli: docker), _options, log), answers, log);
    }

    [Fact]
    public async Task A_one_off_container_runs_its_command_with_what_it_prints_and_is_removed_even_when_docker_wont()
    {
        var (runner, engine, log) = Runner((_, path, _) => Task.FromResult(path switch
        {
            "/containers/create" => EngineAnswers.Json("""{"Id":"c1"}""", HttpStatusCode.Created),
            _ when path.EndsWith("/wait", StringComparison.Ordinal) => EngineAnswers.Json("""{"StatusCode":3}"""),
            _ when path.EndsWith("/start", StringComparison.Ordinal) => EngineAnswers.NoContent(),
            _ => EngineAnswers.Error(HttpStatusCode.InternalServerError, "removal of container is already in progress"),
        }), (args, options, _) =>
        {
            if (args[0] == "logs") options!.OnLine!("migrating 3 tables");
            return Task.FromResult(new ProcessResult(0, "", ""));
        });

        var result = await runner.RunBodyAsync(Body, "npm run migrate", TimeSpan.FromMinutes(1), OutputMask.None, null, default);

        Assert.Equal((CommandRunStatus.Failed, (int?)3, "migrating 3 tables\n"), (result.Status, result.ExitCode, result.Output));
        Assert.Contains(engine.Calls, c => c.StartsWith("DELETE /containers/", StringComparison.Ordinal));
        Assert.True(log.Has("Couldn't remove the helper"));
    }

    [Fact]
    public async Task A_one_off_whose_start_docker_refuses_for_want_of_a_shell_says_so_and_one_past_its_time_is_stopped()
    {
        var (noShell, _, _) = Runner((_, path, _) => Task.FromResult(path switch
        {
            "/containers/create" => EngineAnswers.Json("""{"Id":"c1"}""", HttpStatusCode.Created),
            _ when path.EndsWith("/start", StringComparison.Ordinal) =>
                EngineAnswers.Error(HttpStatusCode.BadRequest, "failed to create task: exec: \"/bin/sh\": stat /bin/sh: no such file or directory"),
            _ => EngineAnswers.NoContent(),
        }));
        var refused = await noShell.RunBodyAsync(Body, "true", TimeSpan.FromMinutes(1), OutputMask.None, null, default);
        Assert.Equal("There's no shell (/bin/sh) in the image, so a command can't run in it.", refused.Error);

        var (slow, _, _) = Runner(async (_, path, ct) =>
        {
            if (path.EndsWith("/wait", StringComparison.Ordinal)) await Task.Delay(Timeout.Infinite, ct);
            return path == "/containers/create" ? EngineAnswers.Json("""{"Id":"c1"}""", HttpStatusCode.Created) : EngineAnswers.NoContent();
        }, async (args, _, ct) =>
        {
            if (args[0] == "logs") await Task.Delay(Timeout.Infinite, ct);
            return new ProcessResult(0, "", "");
        });
        var late = await slow.RunBodyAsync(Body, "sleep 999", TimeSpan.FromMilliseconds(200), OutputMask.None, null, default);
        Assert.Equal((CommandRunStatus.TimedOut, "It didn't finish within 0 seconds, so it was stopped."), (late.Status, late.Error));
    }

    [Fact]
    public async Task A_one_off_like_a_container_thats_gone_says_so_and_one_like_a_running_one_takes_its_image()
    {
        var created = new List<JsonObject>();
        var (runner, _, _) = Runner(async (request, path, _) =>
        {
            if (path == "/containers/gb-gone/json") return EngineAnswers.Error(HttpStatusCode.NotFound, "No such container: gb-gone");
            if (path == "/containers/gb-api/json")
                return EngineAnswers.Json("""
                    {"Id":"abc","Name":"/gb-api","Image":"sha256:0123456789abcdef","Config":{"Image":"api:1","Env":["A=1"]},
                     "HostConfig":{"NetworkMode":"gitberth"},"NetworkSettings":{"Networks":{"gitberth":{"Aliases":["api"]}}},"Mounts":[]}
                    """);
            if (path == "/containers/create")
            {
                created.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject());
                return EngineAnswers.Json("""{"Id":"c1"}""", HttpStatusCode.Created);
            }
            return path.EndsWith("/wait", StringComparison.Ordinal) ? EngineAnswers.Json("""{"StatusCode":0}""") : EngineAnswers.NoContent();
        });

        var gone = await runner.RunLikeAsync("gb-gone", null, "true", TimeSpan.FromMinutes(1), OutputMask.None, null, default);
        Assert.Equal("gb-gone has no container now, so there's nothing to run it like.", gone.Error);
        var like = await runner.RunLikeAsync("gb-api", null, "true", TimeSpan.FromMinutes(1), OutputMask.None, null, default);
        Assert.True(like.Ok, like.Error);
        Assert.Equal("sha256:0123456789abcdef", (string?)Assert.Single(created)["Image"]);
    }

    [Fact]
    public async Task An_exec_the_cli_gives_up_on_is_timed_out_a_run_with_no_shell_says_so_and_a_helper_that_wont_go_is_logged()
    {
        var (exec, _, _) = Runner((_, _, _) => Task.FromResult(EngineAnswers.NoContent()), (_, _, _) => throw new OperationCanceledException());
        var timedOut = await exec.ExecAsync("gb-api", "sleep 999", TimeSpan.FromMinutes(1), OutputMask.None, null, default);
        Assert.Equal("It didn't finish within 1 minute. The image has no timeout command, so it may still be running in gb-api.", timedOut.Error);

        var log = new LogLines<OneOffRunner>();
        var cli = new DockerCli(_options)
        {
            Runner = (args, _, _) => Task.FromResult(args[0] switch
            {
                "run" => new ProcessResult(126, "", "docker: Error response from daemon: failed to create task: exec: \"/bin/sh\": executable file not found in $PATH"),
                _ => new ProcessResult(1, "", "Error response from daemon: permission denied"),
            }),
        };
        var runner = new OneOffRunner(TestEngines.Home(cli: cli), _options, log);
        var spec = ContainerSpecFactory.For(new AppDefinition { Name = "api", Slug = "api" }, "gitberth/api:abc1234", [], "gitberth", ports: [], restartPolicy: "no", bridge: true);
        var noShell = await runner.RunSpecAsync(spec, "true", TimeSpan.FromMinutes(1), null, default);
        Assert.Equal((CommandRunStatus.Failed, "There's no shell (/bin/sh) in the image, so a command can't run in it."), (noShell.Status, noShell.Error));
        await runner.RemoveAsync("gitberth-command-1");
        Assert.True(log.Has("Couldn't remove the helper gitberth-command-1: Error response from daemon: permission denied"));
    }

    // ---- release commands ----

    private DeployLog Log(out string path)
    {
        path = Path.Combine(_dir, $"deploy-{Guid.NewGuid():N}.log");
        return new DeployLog(path, new LiveLogHub().Open(1), []);
    }

    [Fact]
    public async Task A_compose_apps_release_command_runs_in_a_one_off_of_its_service_and_says_how_it_ended()
    {
        using var rig = new AppsRig();
        var exit = 0;
        var compose = new DockerCli(_options)
        {
            Runner = (args, _, _) => args.Contains("compose")
                ? exit == 99 ? throw new OperationCanceledException() : Task.FromResult(new ProcessResult(exit, exit == 2 ? "/bin/sh: not found" : "", exit == -1 ? "docker compose isn't installed" : ""))
                : Task.FromResult(new ProcessResult(0, "", "")),
        };
        var release = new ReleaseCommands(rig.Db, new OneOffRunner(TestEngines.Home(cli: compose), _options, NullLogger<OneOffRunner>.Instance), NullLogger<ReleaseCommands>.Instance,
            new Lazy<Apps.AppCatalog>(() => rig.Catalog));
        var composer = new ComposeRunner(TestEngines.Home(cli: compose), _options, NullLogger<ComposeRunner>.Instance);
        var app = new AppDefinition { Name = "shop", Slug = "shop", ComposeFile = "compose.yaml", WebService = "web", ReleaseCommand = "rake db:migrate", CurrentImage = "x" };

        using (var log = Log(out var path))
            await release.RunForComposeAsync(app, composer, "compose.yaml", _dir, log, default, noDeps: true);

        foreach (var (code, said) in new[]
        {
            (2, "The release command couldn't run: There's no shell (/bin/sh) in the image, so a command can't run in it. So shop keeps running its current version."),
            (-1, "The release command couldn't run: docker compose isn't installed. So shop keeps running its current version."),
            (99, "The release command didn't finish within 10 minutes, so shop keeps running its current version."),
        })
        {
            exit = code;
            using var log = Log(out _);
            Assert.Equal(said, (await Assert.ThrowsAsync<DeployException>(() => release.RunForComposeAsync(app, composer, "compose.yaml", _dir, log, default))).Message);
        }

        using (var log = Log(out _))
            await Assert.ThrowsAsync<DeployException>(() => release.RunForComposeAsync(new AppDefinition { Name = "x", ReleaseCommand = "true" }, composer, "c.yaml", _dir, log, default));
        Assert.Equal("web", ReleaseCommands.ServiceOf(app));
    }

    [Fact]
    public async Task An_image_changes_release_command_that_docker_cant_run_or_that_runs_too_long_changes_nothing()
    {
        using var rig = new AppsRig();
        await using (var db = await rig.Db.CreateDbContextAsync())
        {
            db.Apps.Add(new AppDefinition { Name = "pg", Slug = "pg", Source = AppSource.Registry, Container = "gb-pg", ImageRef = "postgres:18", ReleaseCommand = "psql -c 'select 1'" });
            await db.SaveChangesAsync();
        }
        var unreachable = true;
        var engine = new EngineAnswers((_, path, _) =>
        {
            if (unreachable) throw new HttpRequestException("Cannot connect to the Docker daemon");
            if (path.EndsWith("/wait", StringComparison.Ordinal)) throw new TaskCanceledException();
            return Task.FromResult(path == "/containers/create" ? EngineAnswers.Json("""{"Id":"c1"}""", HttpStatusCode.Created) : EngineAnswers.NoContent());
        });
        var cli = new DockerCli(_options) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(0, "", "")) };
        var release = new ReleaseCommands(rig.Db, new OneOffRunner(TestEngines.Home(api: engine.Api(), cli: cli), _options, NullLogger<OneOffRunner>.Instance), NullLogger<ReleaseCommands>.Instance,
            new Lazy<Apps.AppCatalog>(() => rig.Catalog));

        Assert.Equal("Nothing changed: its release command couldn't run (Cannot connect to the Docker daemon).", await release.BeforeImageChangeAsync("gb-pg", Body, default));
        unreachable = false;
        Assert.Equal("Nothing changed: its release command didn't finish within 10 minutes.", await release.BeforeImageChangeAsync("gb-pg", Body, default));
    }
}
