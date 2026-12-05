using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Images;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>Tests that change the process's environment (DOCKER_HOST): they run alone, never beside another test.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironment
{
    public const string Name = "Process environment";
}

/// <summary>
/// The updater around its edges: Gitberth's container gone, a leftover of an earlier try, an old Gitberth or a new one that
/// won't go, a new one that never answers, Docker that can't say what it made or whether it ran, the copy that can't all be
/// put back, the old one slow to answer again; and its entry, run as the updater container runs it, against Docker on a
/// loopback port.
/// </summary>
[Collection(ProcessEnvironment.Name)]
public sealed class UpdaterLeftoversTests
{
    private const string OldId = "0ld0123456789abcdef";
    private const string NewId = "new0123456789abcdef";

    private static GitberthUpdatePlan Plan(bool compose = false, int port = 8080, string network = "gitberth_default") => new()
    {
        Container = OldId, Name = "gitberth", Image = "ghcr.io/example/gitberth:1.10.0", From = "1.9.0", To = "1.10.0",
        CopyVolume = "gitberth-data-before-1.9.0", Network = network, Port = port,
        ComposeImage = compose ? "ghcr.io/example/gitberth:1.10.0" : null, ComposeOld = compose ? "ghcr.io/example/gitberth:1.9.0" : null, By = "admin",
    };

    private static JsonObject Old(string ip = "172.18.0.2", string network = "gitberth_default") => JsonNode.Parse("""
        {"Id":"@ID@","Name":"/gitberth","Image":"sha256:01d","State":{"Running":true,"ExitCode":0,"StartedAt":"2026-11-27T03:00:00Z"},
         "Config":{"Hostname":"0ld012345678","Image":"ghcr.io/example/gitberth:1.9.0","Env":["ASPNETCORE_HTTP_PORTS=8080"],"Labels":{}},
         "HostConfig":{"NetworkMode":"@NET@","RestartPolicy":{"Name":"unless-stopped"}},
         "NetworkSettings":{"Networks":{"@NET@":{"IPAddress":"@IP@","Aliases":["gitberth"]}}}}
        """.Replace("@ID@", OldId).Replace("@NET@", network).Replace("@IP@", ip))!.AsObject();

    /// <summary>Docker as the updater sees it, each call's behaviour the test's to say.</summary>
    private sealed class Script : IUpdaterDocker
    {
        public Dictionary<string, JsonObject> Containers { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];
        public Func<string, Exception?> InspectFails { get; set; } = _ => null;
        public Func<string, Exception?> StopFails { get; set; } = _ => null;
        public Func<string, Exception?> RemoveFails { get; set; } = _ => null;
        public Exception? CreateFails { get; set; }
        public Func<string, Exception?> StartFails { get; set; } = _ => null;
        public bool NewRuns { get; set; } = true;
        public byte[] Logs { get; set; } = [];

        private JsonObject? Find(string idOrName) =>
            Containers.TryGetValue(idOrName, out var c) ? c : Containers.Values.FirstOrDefault(c => (string?)c["Name"] == "/" + idOrName);

        public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct) =>
            InspectFails(idOrName) is { } e ? Task.FromException<JsonObject?>(e) : Task.FromResult(Find(idOrName)?.DeepClone().AsObject());

        public Task<JsonObject?> InspectImageAsync(string idOrName, CancellationToken ct) =>
            Task.FromResult<JsonObject?>(JsonNode.Parse("""{"Config":{"Env":["ASPNETCORE_HTTP_PORTS=8080"]}}""")!.AsObject());

        public Task StopContainerAsync(string idOrName, int timeoutSeconds, CancellationToken ct)
        {
            Calls.Add("stop " + idOrName);
            if (StopFails(idOrName) is { } e) return Task.FromException(e);
            if (Find(idOrName) is { } c) c["State"]!["Running"] = false;
            return Task.CompletedTask;
        }

        public Task RenameContainerAsync(string idOrName, string name, CancellationToken ct)
        {
            Calls.Add($"rename {idOrName} {name}");
            Find(idOrName)!["Name"] = "/" + name;
            return Task.CompletedTask;
        }

        public Task<string> CreateContainerAsync(string name, JsonObject body, CancellationToken ct)
        {
            Calls.Add("create " + name);
            if (CreateFails is { } e) return Task.FromException<string>(e);
            Containers[NewId] = new JsonObject
            {
                ["Id"] = NewId, ["Name"] = "/" + name,
                ["State"] = new JsonObject { ["Running"] = false, ["ExitCode"] = 0, ["StartedAt"] = "0001-01-01T00:00:00Z" },
                ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { ["gitberth_default"] = new JsonObject { ["IPAddress"] = "172.18.0.9" } } },
            };
            return Task.FromResult(NewId);
        }

        public Task StartContainerAsync(string idOrName, CancellationToken ct)
        {
            Calls.Add("start " + idOrName);
            if (StartFails(idOrName) is { } e) return Task.FromException(e);
            var c = Find(idOrName)!;
            var isNew = (string?)c["Id"] == NewId;
            c["State"] = new JsonObject { ["Running"] = !isNew || NewRuns, ["ExitCode"] = isNew && !NewRuns ? 3 : 0, ["StartedAt"] = "2026-11-28T03:00:00Z" };
            return Task.CompletedTask;
        }

        public Task RemoveContainerAsync(string idOrName, bool force, CancellationToken ct)
        {
            Calls.Add("remove " + idOrName);
            if (RemoveFails(idOrName) is { } e) return Task.FromException(e);
            if (Find(idOrName) is { } c) Containers.Remove((string)c["Id"]!);
            return Task.CompletedTask;
        }

        public Task<byte[]> ContainerLogsAsync(string idOrName, int tail, CancellationToken ct) => Task.FromResult(Logs);
    }

    private static GitberthUpdater Updater(Script docker, Func<string, int, string?> answers, StringWriter log, Func<string?>? restore = null,
        Action? compose = null, TimeSpan? within = null) =>
        new(docker, (url, _) => Task.FromResult(answers(url, docker.Calls.Count)), _ => Task.FromResult(restore?.Invoke()), (_, _, _) =>
        {
            compose?.Invoke();
            return Task.CompletedTask;
        }, log)
        {
            AnswerWithin = within ?? TimeSpan.FromSeconds(5), AskEvery = TimeSpan.FromMilliseconds(10),
        };

    [Fact]
    public async Task Gitberths_container_gone_changes_nothing()
    {
        var docker = new Script();
        var result = await Updater(docker, (_, _) => null, new StringWriter()).RunAsync(Plan(), default);

        Assert.Equal((false, "Gitberth's container wasn't there any more, so nothing was changed."), (result.Ok, result.Why));
        Assert.Empty(docker.Calls);
    }

    [Fact]
    public async Task An_update_that_works_though_a_leftover_was_in_the_way_the_old_one_wont_go_and_composes_env_cant_be_written()
    {
        var docker = new Script();
        docker.Containers[OldId] = Old();
        // A container left as gitberth-before-1.9.0 by an earlier try.
        docker.Containers["leftover"] = new JsonObject { ["Id"] = "leftover", ["Name"] = "/gitberth-before-1.9.0", ["State"] = new JsonObject { ["Running"] = false } };
        docker.RemoveFails = id => id == OldId ? new DockerApiException(409, "removal of container is already in progress") : null;
        var log = new StringWriter();
        var asked = 0;

        var result = await Updater(docker, (url, _) => url.Contains("172.18.0.9", StringComparison.Ordinal) && ++asked > 1 ? "1.10.0" : null, log,
            compose: () => throw new IOException("Read-only file system")).RunAsync(Plan(compose: true), default);

        Assert.True(result.Ok, result.Why);
        Assert.Contains("remove gitberth-before-1.9.0", docker.Calls);
        Assert.True(asked > 1);
        var said = log.ToString();
        Assert.Contains("The old Gitberth (gitberth-before-1.9.0) couldn't be removed: removal of container is already in progress. Remove it by hand when you like.", said);
        Assert.Contains("Compose's .env couldn't be updated: Read-only file system. Set GITBERTH_IMAGE=ghcr.io/example/gitberth:1.10.0 in it, or docker compose up goes back.", said);
    }

    [Fact]
    public async Task A_new_version_that_never_answers_is_taken_out_even_when_it_wont_stop_or_go_and_the_copy_wont_all_come_back()
    {
        var docker = new Script();
        docker.Containers[OldId] = Old(ip: "");
        docker.StopFails = id => id == NewId ? new DockerApiException(500, "cannot stop container") : null;
        docker.RemoveFails = id => id == NewId ? new DockerApiException(500, "cannot remove container") : null;
        var log = new StringWriter();

        var result = await Updater(docker, (_, _) => null, log, restore: () => "keys: cp: can't create '/data/keys': Permission denied",
            within: TimeSpan.FromMilliseconds(100)).RunAsync(Plan(), default);

        Assert.False(result.Ok);
        Assert.Equal("It didn't answer within 0 minutes. Its databases and keys couldn't all be put back from their copy: keys: cp: can't create '/data/keys': Permission denied.", result.Why);
        var said = log.ToString();
        Assert.Contains("Stopping 1.10.0: cannot stop container", said);
        Assert.Contains("Removing 1.10.0: cannot remove container", said);
        // The old one has no address to be asked at: it doesn't answer within the wait either.
        Assert.Contains("1.9.0 doesn't answer yet: It didn't answer within 0 minutes.", said);
        Assert.Equal("gitberth", ((string)docker.Containers[OldId]["Name"]!).TrimStart('/'));
    }

    [Fact]
    public async Task A_create_whose_answer_was_lost_and_a_start_docker_cant_report_on_still_put_the_old_one_back()
    {
        // The create fails, and Docker can't say what's under the new one's name: nothing ran, the data is as it was.
        var lost = new Script();
        lost.Containers[OldId] = Old();
        lost.CreateFails = new HttpRequestException("The connection was reset.");
        lost.InspectFails = name => name == "gitberth" ? new HttpRequestException("Docker isn't answering.") : null;
        var log = new StringWriter();
        var result = await Updater(lost, (url, _) => url.Contains("172.18.0.2", StringComparison.Ordinal) ? "1.9.0" : null, log).RunAsync(Plan(), default);
        Assert.False(result.Ok);
        Assert.Contains("Looking for gitberth: Docker isn't answering.", log.ToString());
        Assert.Contains("1.10.0 never ran, so Gitberth's data is as 1.9.0 left it.", log.ToString());

        // The start fails, and whether it ran can't be read: it's taken as having run, and the copy is put back.
        var unsure = new Script();
        unsure.Containers[OldId] = Old();
        unsure.StartFails = id => id == NewId ? new DockerApiException(500, "driver failed programming external connectivity") : null;
        var restored = 0;
        unsure.InspectFails = id => id == NewId ? new HttpRequestException("Docker isn't answering.") : null;
        var said = new StringWriter();
        var back = await Updater(unsure, (url, _) => url.Contains("172.18.0.2", StringComparison.Ordinal) ? "1.9.0" : null, said, restore: () =>
        {
            restored++;
            return null;
        }).RunAsync(Plan(), default);
        Assert.False(back.Ok);
        Assert.Equal(1, restored);
        Assert.Contains($"Reading whether {NewId} ran: Docker isn't answering.", said.ToString());
        Assert.Contains("1.9.0 answers again.", said.ToString());
    }

    [Fact]
    public void The_last_line_of_dockers_framed_logs()
    {
        byte[] Frame(byte stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return [stream, 0, 0, 0, (byte)(bytes.Length >> 24), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
        }

        Assert.Equal("Unhandled exception: the database is locked", GitberthUpdater.LastLine([.. Frame(1, "Starting Gitberth 1.10.0\n"), .. Frame(2, "Unhandled exception: the database is locked\n")]));
        Assert.Null(GitberthUpdater.LastLine([]));
    }

    // ---- the entry, as the updater container runs it ----

    [Fact]
    public async Task A_plan_that_cant_be_read_is_a_failed_update_written_next_to_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-updater-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var planPath = Path.Combine(dir, "plan.json");
            await File.WriteAllTextAsync(planPath, "{not a plan");

            Assert.Equal(1, await UpdateGitberthRunner.RunAsync(planPath));

            var result = JsonSerializer.Deserialize<GitberthUpdateResult>(await File.ReadAllTextAsync(Path.Combine(dir, "result.json")), GitberthUpdateState.Json)!;
            Assert.Equal((false, "The updater failed: The update's plan couldn't be read."), (result.Ok, result.Why));
            Assert.Contains("The updater failed:", await File.ReadAllTextAsync(Path.Combine(dir, "updater.log")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task The_entry_updates_through_dockers_api_and_writes_how_it_went()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-updater-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var calls = new List<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var docker = builder.Build();
        var port = 0;
        var created = false;
        var healthz = 0;
        docker.Run(async context =>
        {
            var path = context.Request.Path.Value ?? "";
            lock (calls) calls.Add($"{context.Request.Method} {path}");
            var at = path.IndexOf("/containers/", StringComparison.Ordinal) is var c and >= 0 ? path[c..] : path.IndexOf("/images/", StringComparison.Ordinal) is var i and >= 0 ? path[i..] : path;
            async Task Json(string json, int status = 200)
            {
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(json);
            }
            switch (context.Request.Method, at)
            {
                case ("GET", "/version"):
                    await Json("""{"ApiVersion":"1.47","Version":"28.0.0"}""");
                    break;
                case ("GET", "/healthz"):
                    // Still starting: not what /healthz says yet, then its version.
                    await Json(Interlocked.Increment(ref healthz) == 1 ? "starting…" : """{"version":"1.10.0"}""");
                    break;
                case ("GET", "/containers/" + OldId + "/json"):
                    await Json(Old("127.0.0.1").ToJsonString());
                    break;
                case ("GET", "/containers/" + NewId + "/json"):
                    await Json("""{"Id":"@ID@","Name":"/gitberth","State":{"Running":@RUN@,"StartedAt":"2026-11-28T03:00:00Z"},"NetworkSettings":{"Networks":{"gitberth_default":{"IPAddress":"127.0.0.1"}}}}"""
                        .Replace("@ID@", NewId).Replace("@RUN@", created ? "true" : "false"));
                    break;
                case ("GET", _) when at.StartsWith("/images/", StringComparison.Ordinal):
                    await Json("""{"Config":{"Env":["ASPNETCORE_HTTP_PORTS=8080"]}}""");
                    break;
                case ("GET", _):
                    await Json("""{"message":"No such container"}""", 404);
                    break;
                case ("POST", "/containers/create"):
                    await Json($$"""{"Id":"{{NewId}}","Warnings":[]}""", 201);
                    break;
                case ("POST", _):
                    if (at.EndsWith("/start", StringComparison.Ordinal)) created = true;
                    context.Response.StatusCode = 204;
                    break;
                default:
                    context.Response.StatusCode = 204;
                    break;
            }
        });
        await docker.StartAsync();
        port = new Uri(docker.Urls.First()).Port;
        var before = Environment.GetEnvironmentVariable("DOCKER_HOST");
        Environment.SetEnvironmentVariable("DOCKER_HOST", $"tcp://127.0.0.1:{port}");
        try
        {
            var planPath = Path.Combine(dir, "plan.json");
            await File.WriteAllTextAsync(planPath, Plan(port: port).ToJson());

            var exit = await UpdateGitberthRunner.RunAsync(planPath);

            var result = JsonSerializer.Deserialize<GitberthUpdateResult>(await File.ReadAllTextAsync(Path.Combine(dir, "result.json")), GitberthUpdateState.Json)!;
            Assert.True(result.Ok, result.Why + " | " + string.Join(", ", calls));
            Assert.Equal(0, exit);
            Assert.Contains(calls, c => c.EndsWith($"/containers/{OldId}", StringComparison.Ordinal) && c.StartsWith("DELETE", StringComparison.Ordinal));
            Assert.Contains("Updated to 1.10.0.", await File.ReadAllTextAsync(Path.Combine(dir, "updater.log")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOCKER_HOST", before);
            await docker.StopAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_updaters_log_goes_to_both_writers_whatever_is_written()
    {
        var tee = typeof(UpdateGitberthRunner).GetNestedType("TeeWriter", BindingFlags.NonPublic)!;
        var a = new StringWriter();
        var b = new StringWriter();
        var writer = (TextWriter)Activator.CreateInstance(tee, a, b)!;

        writer.Write('x');
        writer.WriteLine("line");

        Assert.Equal(Encoding.UTF8, writer.Encoding);
        Assert.Equal(("x" + "line" + Environment.NewLine, "x" + "line" + Environment.NewLine), (a.ToString(), b.ToString()));
    }

    // Only where there's no /data (a test machine, never a Gitberth host) and no Compose folder: the steps then touch nothing.
    [Fact]
    public async Task The_updaters_own_data_steps_say_why_without_a_data_folder_and_leave_a_compose_env_that_isnt_there()
    {
        if (!OperatingSystem.IsLinux() || Directory.Exists("/data") || Directory.Exists("/compose")) return;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;

        var said = await (Task<string?>)typeof(UpdateGitberthRunner).GetMethod("RestoreDataAsync", flags)!.Invoke(null, [CancellationToken.None])!;
        await (Task)typeof(UpdateGitberthRunner).GetMethod("ComposeEnvAsync", flags)!.Invoke(null,
            [UpdateGitberthRules.PublishedImage + ":1.9.0", UpdateGitberthRules.PublishedImage + ":1.10.0", CancellationToken.None])!;

        Assert.Equal("The data folder couldn't be opened, so nothing was put back.", said);
        Assert.False(Directory.Exists("/compose"));
    }
}
