using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Images;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Update now and the look that runs it, against Docker's Engine API answered call by call: a pull that works, an image
/// whose version is asked of the image itself (or says another one), a container of Gitberth's own that's gone by then,
/// helpers and old copies that won't go, the updater watched until it's gone without a result; Docker not answering; the
/// look by itself in the window; the job's start (a plan left without a result, a look that fails); a result that can't be
/// read.
/// </summary>
public sealed class UpdateGitberthLeftoversTests : IDisposable
{
    private const string Own = "0ld0123456789ab";
    private const string Pull = UpdateGitberthRules.PublishedImage + ":1.10.0";

    private readonly AutoRig _rig = new();
    private readonly LogLines<UpdateGitberth> _log = new();
    private readonly EngineAnswers _docker;
    private readonly List<string> _said = [];

    // What Docker does, by the test's choice: Gitberth's own container (or not), the version the new image says, and its
    // answers to the updater's inspects.
    private string _own = "here";
    private string _version = "1.10.0";
    private bool _pullFails;
    private bool _versionHelperGoes;
    private int _updaterLooks;

    public UpdateGitberthLeftoversTests() => _docker = new EngineAnswers(AnswerAsync);

    public void Dispose()
    {
        _docker.Dispose();
        _rig.Dispose();
    }

    private sealed class Utc(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private UpdateGitberth Service(SettingsService? settings = null, TimeProvider? time = null)
    {
        var options = new GitberthOptions { DataDir = _rig.Host.Options.DataDir, RunningInContainer = true, OwnContainer = Own };
        return new UpdateGitberth(settings ?? _rig.Settings, new ImageKit.NoHttp(), TestEngines.Home(api: _docker.Api()), options, _rig.Notifier, _rig.Host.Db, _rig.Backup, _rig.Auto, _rig.Host.Gate,
            _rig.Restore, _log, _rig.Audit, time ?? _rig.Clock)
        {
            Latest = _ => Task.FromResult<GitberthRelease?>(new GitberthRelease("1.10.0", "v1.10.0", null, null, null, null)), Version = "1.9.0",
        };
    }

    private JsonObject OwnContainer() => new()
    {
        ["Id"] = Own + "cdef0123456789", ["Name"] = "/gitberth", ["Image"] = "sha256:" + new string('1', 64),
        ["Config"] = new JsonObject { ["Image"] = UpdateGitberthRules.PublishedImage + ":latest", ["Env"] = new JsonArray("ASPNETCORE_HTTP_PORTS=8080"), ["Labels"] = new JsonObject() },
        ["HostConfig"] = new JsonObject { ["NetworkMode"] = "bridge" },
        ["Mounts"] = new JsonArray(
            new JsonObject { ["Type"] = "volume", ["Name"] = "gitberth_gitberth-data", ["Destination"] = _rig.Host.Options.DataDir },
            new JsonObject { ["Type"] = "bind", ["Source"] = "/var/run/docker.sock", ["Destination"] = "/var/run/docker.sock" }),
        ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { ["bridge"] = new JsonObject() } },
    };

    private static JsonObject Copy(string version, string made) => new()
    {
        ["Name"] = UpdateGitberthRules.CopyName(version),
        ["Labels"] = new JsonObject { ["gitberth.helper"] = UpdateGitberthRules.HelperKind, ["gitberth.made"] = made },
    };

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        await Task.Yield();
        var method = request.Method.Method;
        lock (_said) _said.Add($"{method} {path}");
        if (path == $"/containers/{Own}/json")
        {
            switch (_own)
            {
                case "down":
                    return EngineAnswers.Error(HttpStatusCode.InternalServerError, "Cannot connect to the Docker daemon");
                case "vanishing":
                    _own = "gone";
                    return EngineAnswers.Json(OwnContainer().ToJsonString());
                case "gone":
                    return EngineAnswers.Error(HttpStatusCode.NotFound, "No such container: " + Own);
                default:
                    return EngineAnswers.Json(OwnContainer().ToJsonString());
            }
        }
        if (path == "/images/create")
            return _pullFails
                ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "Get \"https://ghcr.io/v2/\": dial tcp: i/o timeout")
                : EngineAnswers.Json("{\"status\":\"Status: Downloaded newer image for " + Pull + "\"}\n");
        if (path.StartsWith("/images/", StringComparison.Ordinal) && path.EndsWith("/json", StringComparison.Ordinal))
        {
            return EngineAnswers.Json(new JsonObject { ["Id"] = "sha256:" + new string('2', 64), ["Config"] = new JsonObject { ["Labels"] = new JsonObject() } }.ToJsonString());
        }
        if (path.StartsWith("/images/", StringComparison.Ordinal) && path.EndsWith("/tag", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.Created);
        if (path == "/containers/create")
            return EngineAnswers.Json("{\"Id\":\"" + new string('c', 64) + "\"}", HttpStatusCode.Created);
        if (path.EndsWith("/start", StringComparison.Ordinal))
            return EngineAnswers.NoContent();
        if (path.EndsWith("/wait", StringComparison.Ordinal))
            return EngineAnswers.Json("{\"StatusCode\":0}");
        if (path.EndsWith("/logs", StringComparison.Ordinal))
        {
            // Docker's frames: stdout, then the version the image prints.
            var line = Encoding.UTF8.GetBytes(_version + "\n");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 0, 0, 0, 0, 0, 0, (byte)line.Length, .. line]) };
        }
        if (method == "DELETE" && path.StartsWith("/containers/gitberth-helper-version-", StringComparison.Ordinal) && _versionHelperGoes)
            return EngineAnswers.NoContent();
        if (method == "DELETE" && path.StartsWith("/containers/", StringComparison.Ordinal))
            return EngineAnswers.Error(HttpStatusCode.InternalServerError, "removal of container is already in progress");
        if (path.StartsWith("/containers/gitberth-updater-", StringComparison.Ordinal))
            return ++_updaterLooks == 1
                ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "Docker is busy")
                : EngineAnswers.Error(HttpStatusCode.NotFound, "No such container");
        if (path.StartsWith("/containers/", StringComparison.Ordinal) && path.EndsWith("/json", StringComparison.Ordinal))
            return EngineAnswers.Json("{\"Id\":\"" + new string('c', 64) + "\",\"Created\":\"2000-01-01T00:00:00Z\"}");
        if (path == "/volumes/create")
        {
            // The snapshots' folder can't be removed once the copy is made (Linux).
            if (OperatingSystem.IsLinux()) Undeletable.Plant(Path.Combine(_rig.Host.Options.DataDir, "update", "snap"));
            return EngineAnswers.Json("{}", HttpStatusCode.Created);
        }
        if (path == "/volumes")
            return EngineAnswers.Json(new JsonObject
            {
                ["Volumes"] = new JsonArray(Copy("1.6.0", "2026-10-01T00:00:00Z"), Copy("1.7.0", "2026-10-06T00:00:00Z"), Copy("1.8.0", "2026-10-10T00:00:00Z"),
                    Copy("1.9.0", "2026-11-27T03:00:00Z")),
            }.ToJsonString());
        if (method == "DELETE" && path == "/volumes/" + UpdateGitberthRules.CopyName("1.7.0"))
            return EngineAnswers.Error(HttpStatusCode.Conflict, "volume is in use");
        if (method == "DELETE" && path == "/volumes/" + UpdateGitberthRules.CopyName("1.9.0"))
            return EngineAnswers.Error(HttpStatusCode.Conflict, "volume is in use");
        if (method == "DELETE" && path.StartsWith("/volumes/", StringComparison.Ordinal))
            return EngineAnswers.NoContent();
        return EngineAnswers.Error(HttpStatusCode.NotImplemented, $"{method} {path} isn't answered here");
    }

    [Fact]
    public async Task Update_now_pulls_asks_the_image_its_version_copies_the_data_starts_the_updater_and_watches_it_go()
    {
        var service = Service();
        await service.CheckAsync();

        // Docker isn't answering: it can't replace itself now.
        _own = "down";
        Assert.Equal("Docker doesn't answer, so Gitberth can't replace itself now.", (await service.StatusAsync()).CantUpdate);

        // Its own container is gone by the time the update starts.
        _own = "vanishing";
        Assert.Equal("The update didn't start: Gitberth's own container isn't there.", await service.UpdateNowAsync());
        Assert.Equal("Update", Assert.Single((await StatusAfterAsync(service, "here")).Steps).Title);

        // The image has no version label, and says another version when it's asked.
        (_version, _versionHelperGoes) = ("1.9.5", true);
        Assert.StartsWith($"The update didn't start: {Pull} says it's version 1.9.5, not 1.10.0", await service.UpdateNowAsync());

        // It says the right one (and the helper that asked it won't go): then all the way to the updater.
        (_version, _versionHelperGoes) = ("1.10.0", false);
        Assert.Null(await service.UpdateNowAsync());
        var steps = (await service.StatusAsync()).Steps;
        Assert.Equal("Pulled.", steps[0].Note);
        Assert.Equal("It's 1.10.0.", steps[1].Note);
        Assert.Contains(_docker.Calls, c => c.StartsWith("POST /images/", StringComparison.Ordinal) && c.EndsWith("/tag", StringComparison.Ordinal));
        Assert.True(_log.Has("Couldn't remove gitberth-helper-version-"));
        Assert.True(_log.Has("Couldn't remove gitberth-helper-update-"));
        Assert.True(_log.Has("The old copy gitberth-data-before-1.7.0 of Gitberth's databases and keys stays: volume is in use"));
        Assert.Contains("DELETE /volumes/" + UpdateGitberthRules.CopyName("1.6.0"), _docker.Calls);

        // The updater goes without a result: this Gitberth says it stopped before it changed anything.
        await Eventually.UntilAsync(async () => await service.StatusAsync() is { Updating: false, State.LastResult.Ok: false }, "the updater's end to be noticed");
        Assert.Equal("The updater stopped before it changed anything.", (await service.StatusAsync()).State.LastResult!.Why);
        if (OperatingSystem.IsLinux()) Undeletable.Clear(Path.Combine(_rig.Host.Options.DataDir, "update", "snap"));
    }

    private async Task<GitberthUpdateStatus> StatusAfterAsync(UpdateGitberth service, string own)
    {
        _own = own;
        return await service.StatusAsync();
    }

    [Fact]
    public async Task The_look_updates_by_itself_in_the_window_and_says_why_it_doesnt_when_it_cant()
    {
        _pullFails = true;
        var service = Service(time: new Utc(new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.Zero)));
        await service.SetPolicyAsync(GitberthUpdatePolicy.Auto);

        await service.LookAsync(default);

        Assert.True(_log.Has("Gitberth doesn't update itself now: The update didn't start: Pulling " + Pull + " failed"));
    }

    [Fact]
    public async Task The_job_tidies_a_plan_left_without_a_result_and_logs_a_look_that_fails()
    {
        var dir = Path.Combine(_rig.Host.Options.DataDir, "update");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "plan.json"), "{}");
        using var broken = new ImageKit.Db();
        await using (var db = broken.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Settings RENAME TO SettingsGone");
        var service = Service(new SettingsService(broken, ImageKit.Protector()));
        service.FirstLook = TimeSpan.FromMilliseconds(10);
        service.Tick = TimeSpan.FromMilliseconds(10);
        service.ResultWithin = TimeSpan.Zero;

        await service.StartAsync(default);
        await Eventually.UntilAsync(() => _log.All.Count(l => l.Contains("Looking for a new version of Gitberth failed", StringComparison.Ordinal)) >= 2, "two looks to fail");
        await service.StopAsync(default);

        Assert.True(_log.Has("An update of Gitberth left its plan without saying how it ended"));
        Assert.False(File.Exists(Path.Combine(dir, "plan.json")));
    }

    [Fact]
    public async Task A_result_that_cant_be_read_is_none_and_goes()
    {
        var dir = Path.Combine(_rig.Host.Options.DataDir, "update");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "result.json"), "{ not json");

        Assert.False(await Service().ReadResultAsync(default));
        Assert.False(File.Exists(Path.Combine(dir, "result.json")));
    }
}
