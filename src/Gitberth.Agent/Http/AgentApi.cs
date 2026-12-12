using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Gitberth.Agent;

/// <summary>
/// The agent's API: Docker's Engine API for the one container it runs in, as Gitberth's own Docker client calls it
/// (Docker/DockerApi*.cs), and nothing more. Every call needs the container's key (Authorization: Bearer), else 401 with
/// Docker's {"message"}. GET /version (unversioned) and /_ping; every other path comes after /v1.NN/, which is taken off.
/// {any} is any container name: there's only this one.
/// <list type="bullet">
/// <item>GET containers/{any}/logs: the app's output in Docker's frames (tail, since, until, timestamps, follow until the app
/// ends or the client goes).</item>
/// <item>POST containers/{any}/exec, POST exec/{id}/start (the hijack), POST exec/{id}/resize, GET exec/{id}/json.</item>
/// <item>GET, HEAD and PUT containers/{any}/archive: a tar out of the container, or into it. GET with pause=1 (Gitberth's own)
/// pauses the app for exactly that copy (<paramref name="pauseApp"/>), as Docker pauses a container for a save.</item>
/// <item>GET gitberth/health: the image's health check as Docker's State.Health; starting while it isn't running yet (the
/// deploy's release command runs, or the app hasn't started), as Docker says of a container that has one; 404 only when
/// the image has none.</item>
/// <item>GET gitberth/release?from=N: the deploy's release command in this start of the container, and what it printed from
/// byte N on (Gitberth's own, not Docker's); state none when it runs none.</item>
/// <item>POST gitberth/start: a restore's held container (run --hold) has its data back, and its app may start (Gitberth's
/// own); 404 where nothing is held to let go of.</item>
/// </list>
/// Anything else is 404 in Docker's shape: what Docker would answer about a container (inspect, list, stats, start, stop,
/// events) is the engine's to answer, from Proxmox.
/// </summary>
/// <param name="checks">Whether run.json has a health check: until its monitor runs (<paramref name="health"/> says none yet), it's starting.</param>
/// <param name="pauseApp">Stops (true) or continues (false) the app's processes; none: a copy never pauses anything.</param>
/// <param name="letStart">Lets a held app start (its data is back); none: nothing is held here.</param>
internal sealed partial class AgentApi(AgentKey? key, LogStore logs, ExecTable execs, IExecLauncher launcher, Func<HealthMonitor?> health, ContainerArchive archive,
    Func<ReleaseRun?>? release = null, bool checks = false, Func<bool, bool>? pauseApp = null, Action? letStart = null)
{
    /// <summary>How long a connection may wait for its next request.</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(2);

    /// <summary>How long a write may wait for a client that doesn't read (a follow nobody reads).</summary>
    public static readonly TimeSpan SendWait = TimeSpan.FromMinutes(1);

    /// <summary>How often a follow waiting for the app's next line looks whether its client is still there.</summary>
    public static readonly TimeSpan FollowWatch = TimeSpan.FromSeconds(1);

    private readonly object _followGate = new();
    private int _follows;

    /// <summary>The most a request's JSON body may be.</summary>
    public const int MaxJson = 1024 * 1024;

    [GeneratedRegex(@"^/v[0-9]+(\.[0-9]+)?(?=/)")]
    private static partial Regex VersionPrefix();

    /// <summary>Serves the connection's requests one after another until it closes, or a request takes it over.</summary>
    public void Serve(HttpConnection connection)
    {
        connection.Socket.SendTimeout = (int)SendWait.TotalMilliseconds;
        try
        {
            while (true)
            {
                connection.Socket.ReceiveTimeout = (int)Idle.TotalMilliseconds;
                HttpRequest? request;
                try
                {
                    request = connection.ReadRequest();
                }
                catch (BadRequestException ex)
                {
                    HttpResponse.Error(connection, ex.Status, ex.Message, keepAlive: false);
                    return;
                }
                if (request is null) return;
                connection.Socket.ReceiveTimeout = (int)TimeSpan.FromSeconds(30).TotalMilliseconds;
                bool keep;
                var before = connection.Written;
                try
                {
                    keep = Handle(connection, request);
                }
                catch (BadRequestException ex)
                {
                    HttpResponse.Error(connection, ex.Status, ex.Message, keepAlive: false);
                    return;
                }
                catch (Exception ex) when (ex is not SocketException && connection.Written == before)
                {
                    // Nothing answered yet (a file the archive couldn't write, a bug): Docker's 500, and the connection goes.
                    AgentThreads.Say($"{request.Method} {request.Path} failed: {ex.GetType().Name}: {ex.Message}");
                    HttpResponse.Error(connection, 500, ex.Message, keepAlive: false);
                    return;
                }
                if (!keep || !request.KeepAlive || !request.Body.Drain(MaxJson)) return;
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            // The client went.
        }
    }

    /// <summary>One request answered; false when the connection is done with (taken over, or not to be used again).</summary>
    internal bool Handle(HttpConnection connection, HttpRequest request)
    {
        if (key is null || !key.Accepts(request.Header("Authorization")))
        {
            // Its body read past first (a small one), so the client reads the answer rather than a reset connection.
            var drained = request.Body.Drain(MaxJson);
            HttpResponse.Error(connection, 401, "Gitberth's agent refused the call: its key was missing or wrong (Authorization: Bearer).", keepAlive: drained);
            return drained;
        }
        var path = VersionPrefix().Replace(request.Path, "").Trim('/');
        var parts = path.Split('/');
        var keepAlive = request.KeepAlive;
        try
        {
            switch (request.Method, parts)
            {
                case ("GET", ["version"]):
                    HttpResponse.Json(connection, 200, Version(), AgentJson.Default.VersionAnswer, keepAlive);
                    return true;
                case ("GET" or "HEAD", ["_ping"]):
                    HttpResponse.Send(connection, 200, "text/plain; charset=utf-8", "OK"u8, keepAlive,
                        [("Cache-Control", "no-cache, no-store, must-revalidate"), ("Pragma", "no-cache")], headOnly: request.Method == "HEAD");
                    return true;
                case ("GET", ["containers", _, "logs"]):
                    return Logs(connection, request);
                case ("POST", ["containers", _, "exec"]):
                    return CreateExec(connection, request);
                case ("POST", ["exec", var id, "start"]):
                    return StartExec(connection, request, id);
                case ("POST", ["exec", var id, "resize"]):
                    return Resize(connection, request, id);
                case ("GET", ["exec", var id, "json"]):
                    return InspectExec(connection, request, id);
                case ("GET" or "HEAD", ["containers", _, "archive"]):
                    return GetArchive(connection, request);
                case ("PUT", ["containers", _, "archive"]):
                    return PutArchive(connection, request);
                case ("GET", ["gitberth", "health"]):
                    if (health() is { } monitor)
                    {
                        HttpResponse.Json(connection, 200, monitor.Answer(), AgentJson.Default.HealthAnswer, keepAlive);
                        return true;
                    }
                    // Its check runs once the app has started: until then (its release command runs first) it's starting, never
                    // "none", which Gitberth would take for an image without one.
                    if (checks)
                    {
                        HttpResponse.Json(connection, 200, new HealthAnswer(HealthMonitor.Starting, 0, []), AgentJson.Default.HealthAnswer, keepAlive);
                        return true;
                    }
                    HttpResponse.Error(connection, 404, "The image has no health check.", keepAlive);
                    return true;
                case ("POST", ["gitberth", "start"]):
                    if (!request.Body.Drain(MaxJson)) return false;
                    if (letStart is null)
                    {
                        HttpResponse.Error(connection, 404, "Nothing is held here: the app starts by itself.", keepAlive);
                        return true;
                    }
                    letStart();
                    HttpResponse.Send(connection, 200, "", [], keepAlive);
                    return true;
                case ("GET", ["gitberth", "release"]):
                    var from = long.TryParse(request.Query.GetValueOrDefault("from"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var f) ? f : 0;
                    HttpResponse.Json(connection, 200, release?.Invoke()?.Answer(from) ?? new ReleaseAnswer("none", null, null, null, 0, 0, [], false),
                        AgentJson.Default.ReleaseAnswer, keepAlive);
                    return true;
                default:
                    HttpResponse.Error(connection, 404, parts is ["containers" or "images" or "networks" or "volumes" or "exec" or "info" or "events" or "system" or "build", ..]
                        ? $"Gitberth's agent doesn't answer {request.Method} /{path}: the engine does."
                        : "page not found", keepAlive);
                    return true;
            }
        }
        catch (ArchiveException ex)
        {
            // What's left of a tar cut off is read past (up to a point), so the client reads why.
            request.Body.Drain(64L * 1024 * 1024);
            HttpResponse.Error(connection, ex.Status, ex.Message, keepAlive: false);
            return false;
        }
        catch (JsonException ex)
        {
            request.Body.Drain(MaxJson);
            HttpResponse.Error(connection, 400, $"The request's JSON can't be read: {ex.Message}", keepAlive: false);
            return false;
        }
    }

    private static VersionAnswer Version()
    {
        var kernel = "";
        try
        {
            kernel = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "amd64";
        var details = new Dictionary<string, string>
        {
            ["ApiVersion"] = AgentInfo.ApiVersion, ["MinAPIVersion"] = AgentInfo.MinApiVersion, ["Os"] = "linux", ["Arch"] = arch, ["KernelVersion"] = kernel,
        };
        return new VersionAnswer(new PlatformAnswer("Gitberth agent"), [new ComponentAnswer("Gitberth agent", AgentInfo.Version, details)],
            AgentInfo.Version, AgentInfo.ApiVersion, AgentInfo.MinApiVersion, "linux", arch, kernel, "", "", "");
    }

    // ---- Logs ----

    private bool Logs(HttpConnection connection, HttpRequest request)
    {
        var (query, problem) = LogQuery.From(request.Query);
        if (query is null)
        {
            HttpResponse.Error(connection, 400, problem!, request.KeepAlive);
            return true;
        }
        // As Docker does: a follow whose until has passed gives what's kept and ends.
        using var snapshot = logs.Snapshot(query.Follow && !query.Over(LogRecord.Nanos(DateTime.UtcNow)));
        var following = snapshot.Follow is not null;
        if (following) Following(+1);
        try
        {
            var body = HttpResponse.Stream(connection, 200, "application/vnd.docker.multiplexed-stream");
            using (var buffered = new BufferedStream(body, 64 * 1024))
            {
                foreach (var record in query.Select(snapshot.Kept())) query.WriteFrame(buffered, record);
                buffered.Flush();
                if (snapshot.Follow is { } follow && !Follow(connection, query, follow, buffered)) return false;
            }
            body.Complete();
            return true;
        }
        finally
        {
            if (following) Following(-1);
        }
    }

    // The records as they come, until the app ends (the store closes: true), or until the query's until has passed (a line
    // after it, or the clock: true, as Docker ends such a follow). False when the follow is cut off: its client went, which
    // is looked for while the app is quiet (Docker's server notices a client's end too), or it fell too far behind (it
    // reads again from its last line).
    private static bool Follow(HttpConnection connection, LogQuery query, ChannelReader<LogRecord> follow, Stream to)
    {
        var next = follow.WaitToReadAsync().AsTask();
        while (true)
        {
            if (!Settled(next, FollowWatch))
            {
                if (query.Over(LogRecord.Nanos(DateTime.UtcNow))) return true;
                if (ClientGone(connection.Socket)) return false;
                continue;
            }
            try
            {
                if (!next.GetAwaiter().GetResult()) return true;
            }
            catch (Exception ex) when (ex is TimeoutException or ChannelClosedException)
            {
                return false;
            }
            while (follow.TryRead(out var record))
            {
                if (query.Over(record.Time))
                {
                    to.Flush();
                    return true;
                }
                if (query.Wants(record)) query.WriteFrame(to, record);
            }
            to.Flush();
            next = follow.WaitToReadAsync().AsTask();
        }
    }

    // Whether the task ended, well or not, within the wait.
    private static bool Settled(Task task, TimeSpan wait)
    {
        try
        {
            return task.Wait(wait);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    // A client that closed its side, or whose connection broke (its host gone: the keepalive probes went unanswered),
    // reads as ready with nothing to read.
    private static bool ClientGone(Socket socket)
    {
        try
        {
            return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>How many follows of the logs are under way.</summary>
    public int Follows
    {
        get
        {
            lock (_followGate) return _follows;
        }
    }

    private void Following(int change)
    {
        lock (_followGate)
        {
            _follows += change;
            if (_follows == 0) Monitor.PulseAll(_followGate);
        }
    }

    /// <summary>
    /// Waits, up to <paramref name="most"/>, until no follow is under way. Once the app has ended (the store is closed),
    /// each brings what the app wrote last and its answer's end, which the agent's own end would cut off. False when some
    /// were still going.
    /// </summary>
    public bool WaitForFollows(TimeSpan most)
    {
        var until = Environment.TickCount64 + (long)most.TotalMilliseconds;
        lock (_followGate)
        {
            while (_follows > 0)
            {
                var left = until - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(_followGate, (int)left);
            }
        }
        return true;
    }

    // ---- Exec ----

    private bool CreateExec(HttpConnection connection, HttpRequest request)
    {
        var body = JsonSerializer.Deserialize(request.Body.ReadAll(MaxJson), AgentJson.Default.ExecCreateBody);
        if (body?.Cmd is not { Count: > 0 } cmd)
        {
            HttpResponse.Error(connection, 400, "No exec command specified", request.KeepAlive);
            return true;
        }
        var (rows, cols) = Size(body.ConsoleSize);
        var exec = execs.Add(new ExecConfig(cmd, body.Env, body.User, body.WorkingDir, body.Tty, body.AttachStdin, body.AttachStdout, body.AttachStderr, rows, cols));
        if (exec is null)
        {
            HttpResponse.Error(connection, 503, $"Too many commands are running in this container ({ExecTable.MaxEntries}).", request.KeepAlive);
            return true;
        }
        HttpResponse.Json(connection, 201, new IdAnswer(exec.Id), AgentJson.Default.IdAnswer, request.KeepAlive);
        return true;
    }

    private bool StartExec(HttpConnection connection, HttpRequest request, string id)
    {
        var body = request.Body.Done ? new ExecStartBody() : JsonSerializer.Deserialize(request.Body.ReadAll(MaxJson), AgentJson.Default.ExecStartBody) ?? new ExecStartBody();
        if (execs.Get(id) is not { } exec)
        {
            HttpResponse.Error(connection, 404, $"No such exec instance: {id}", request.KeepAlive);
            return true;
        }
        if (!exec.TryStart())
        {
            HttpResponse.Error(connection, 409, $"Exec {id} has already been started", request.KeepAlive);
            return true;
        }
        if (body.ConsoleSize is { Count: 2 } && Size(body.ConsoleSize) is var size) exec.Size ??= size;
        if (body.Detach)
        {
            StartDetached(exec);
            HttpResponse.Send(connection, 200, "", [], request.KeepAlive);
            return true;
        }
        ExecSession.Run(connection, exec, launcher, request.WantsUpgrade, () => execs.Now);
        return false;
    }

    // Run with nothing attached; its end kept for GET exec/{id}/json.
    private void StartDetached(ExecInstance exec)
    {
        var config = exec.Config with { AttachStdin = false, AttachStdout = false, AttachStderr = false };
        if (exec.Size is { } size) config = config with { Rows = size.Rows, Cols = size.Cols };
        try
        {
            var process = launcher.Start(config);
            exec.Begin(process);
            process.Exited.ContinueWith(t =>
            {
                exec.Finish(t.Result, execs.Now);
                process.Dispose();
            }, TaskScheduler.Default);
        }
        catch (SpawnException ex)
        {
            exec.Finish(ex.ExitCode, execs.Now);
        }
        catch (UserException)
        {
            exec.Finish(126, execs.Now);
        }
    }

    private bool Resize(HttpConnection connection, HttpRequest request, string id)
    {
        if (execs.Get(id) is not { } exec)
        {
            HttpResponse.Error(connection, 404, $"No such exec instance: {id}", request.KeepAlive);
            return true;
        }
        var rows = int.TryParse(request.Query.GetValueOrDefault("h"), out var h) ? h : 0;
        var cols = int.TryParse(request.Query.GetValueOrDefault("w"), out var w) ? w : 0;
        if (rows <= 0 || cols <= 0)
        {
            HttpResponse.Error(connection, 400, "h and w must be positive", request.KeepAlive);
            return true;
        }
        exec.Size = (rows, cols);
        exec.Process?.Resize(rows, cols);
        HttpResponse.Send(connection, 200, "", [], request.KeepAlive);
        return true;
    }

    private bool InspectExec(HttpConnection connection, HttpRequest request, string id)
    {
        if (execs.Get(id) is not { } exec)
        {
            HttpResponse.Error(connection, 404, $"No such exec instance: {id}", request.KeepAlive);
            return true;
        }
        var c = exec.Config;
        var answer = new ExecInspectAnswer(exec.Id, exec.Running, exec.Running ? null : exec.ExitCode,
            new ExecProcessConfig(c.Tty, c.Cmd[0], [.. c.Cmd.Skip(1)], false, c.User ?? ""),
            c.AttachStdin, c.AttachStderr, c.AttachStdout, false, "", "", exec.Pid);
        HttpResponse.Json(connection, 200, answer, AgentJson.Default.ExecInspectAnswer, request.KeepAlive);
        return true;
    }

    // ConsoleSize is [rows, cols]; Docker's terminal is 24 by 80 without one.
    private static (int Rows, int Cols) Size(List<int>? size) =>
        size is [var rows, var cols] && rows > 0 && cols > 0 ? (rows, cols) : (24, 80);

    // ---- Archive ----

    private bool GetArchive(HttpConnection connection, HttpRequest request)
    {
        var path = request.Query.GetValueOrDefault("path") ?? "";
        var resolved = archive.Locate(path);
        (string, string)[] stat = [("X-Docker-Container-Path-Stat", ContainerArchive.PathStat(resolved))];
        if (request.Method == "HEAD")
        {
            HttpResponse.Send(connection, 200, "", [], request.KeepAlive, stat);
            return true;
        }
        var body = HttpResponse.Stream(connection, 200, "application/x-tar", stat);
        // A save's copy: the app is paused for exactly it, and goes on whatever happens (a client gone midway included).
        var paused = request.Query.GetValueOrDefault("pause") is "1" or "true" && pauseApp?.Invoke(true) == true;
        try
        {
            using (var buffered = new BufferedStream(body, 64 * 1024)) archive.Write(buffered, resolved);
        }
        finally
        {
            if (paused) pauseApp!(false);
        }
        body.Complete();
        return true;
    }

    private bool PutArchive(HttpConnection connection, HttpRequest request)
    {
        var path = request.Query.GetValueOrDefault("path") ?? "";
        var noOverwrite = request.Query.GetValueOrDefault("noOverwriteDirNonDir") is "1" or "true" or "True";
        if (path.Length == 0) throw new ArchiveException(400, "path is required");
        connection.Socket.ReceiveTimeout = (int)TimeSpan.FromMinutes(5).TotalMilliseconds;
        archive.Extract(request.Body, path, noOverwrite);
        if (!request.Body.Drain(long.MaxValue)) return false;
        HttpResponse.Send(connection, 200, "", [], request.KeepAlive);
        return true;
    }
}
