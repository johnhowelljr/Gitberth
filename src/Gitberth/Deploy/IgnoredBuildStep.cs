using System.Formats.Tar;
using System.Text.Json.Nodes;
using Gitberth.Detection;
using Gitberth.Docker;

namespace Gitberth.Deploy;

/// <summary>One run of the ignored build step, as it's asked: the command, the checkout, the app's folder in it and the variables.</summary>
public sealed record IgnoreRun(string Command, string Checkout, string AppDir, IReadOnlyList<EnvValue> Env);

/// <summary>How the ignored build step ended: skip the commit, or build it (and why, when it didn't say so itself).</summary>
/// <param name="ExitCode">Its exit code, when it ended by itself.</param>
/// <param name="Why">Why it's built without the command's say: it ran too long, or couldn't run.</param>
public sealed record IgnoreResult(bool Skip, int? ExitCode, string? Why = null);

/// <summary>
/// Vercel's Ignored Build Step, for any Git app: before an automatic deploy of a new commit, a command (vercel.json's
/// ignoreCommand, else the app's setting) runs in a throwaway container from the commit's checkout. Exit 0 skips the
/// commit; any other exit builds it, and so does one that runs past <see cref="Timeout"/> or can't run at all. As on
/// Vercel it runs in the app's folder, with the commit's last commits (<see cref="Depth"/>) and the commit the app runs
/// (VERCEL_GIT_PREVIOUS_SHA), Vercel's variables and the app's for that environment. The container is sandboxed like a
/// build's steps: Docker's default bridge (the internet, none of Gitberth's names), no privileges to gain, and limits.
/// </summary>
public sealed class IgnoredBuildStep(Engines.HomeEngine home, ILogger<IgnoredBuildStep> logger)
{
    /// <summary>
    /// What it runs in: Node 24 on Debian (node:24-bookworm), which has git, bash and curl too (npx turbo-ignore and
    /// nx-ignore work), pinned by its index's digest (amd64 and arm64): pulled and run as node@digest.
    /// </summary>
    public const string ImageName = "node:24-bookworm";

    /// <summary>The digest of <see cref="ImageName"/>'s index it's pinned to.</summary>
    public const string Digest = "sha256:94e2ee3f505eff24c7ce2b866a6df9285f9652c42c9beefd1070ec3effc13e1f";

    /// <summary>The image as it's pulled and run.</summary>
    public const string Image = "node@" + Digest;

    /// <summary>The longest it may run: past it, the commit is built.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>How many commits the checkout has, as Vercel's clone (git clone --depth=10): enough for git diff HEAD^ HEAD.</summary>
    public const int Depth = 10;

    /// <summary>Where the repo is in the container, as on Vercel's build machines.</summary>
    public const string RepoPath = "/vercel/path0";

    /// <summary>The helper label's value on its container.</summary>
    public const string HelperKind = "ignore-step";

    /// <summary>The most lines of its output the deploy log takes; the rest are counted.</summary>
    public const int MaxLines = 200;

    /// <summary>A skipped commit's reason, as the deploy says it.</summary>
    public const string SkipReason = "The ignored build step said to skip it (exit 0)";

    /// <summary>Plays a run in place of its container, in tests: what it prints goes to the line callback it's given.</summary>
    internal Func<IgnoreRun, Action<string>, CancellationToken, Task<IgnoreResult>>? Runner { get; init; }

    /// <summary>The command a commit is asked with: vercel.json's ignoreCommand wins over the app's setting, as on Vercel. Null: none.</summary>
    public static (string Command, bool FromRepo)? CommandFor(VercelGit repo, Apps.BuildSettings settings) =>
        repo.IgnoreCommand is { } own ? (own, true) : settings.Normalized().IgnoreCommand is { } set ? (set, false) : null;

    /// <summary>
    /// Its variables: the app's for this environment (<paramref name="appEnv"/>: a fork's preview's has no secrets in it),
    /// then Vercel's where the app sets none of the same name: VERCEL=1, CI=1, VERCEL_ENV, VERCEL_GIT_COMMIT_REF and the
    /// rest, and VERCEL_GIT_PREVIOUS_SHA, the commit the app runs.
    /// </summary>
    public static List<EnvValue> Env(DeployFacts facts, string? previousSha, IReadOnlyList<EnvValue> appEnv)
    {
        var vercel = new List<EnvValue> { new("VERCEL", "1", false), new("CI", "1", false) };
        // Vercel's own names only: no framework copies, no Auth.js address, which the command has no use for.
        vercel.AddRange(VercelEnv.For(facts with { Traits = AppTraits.None }).Where(v => v.Key.StartsWith("VERCEL_", StringComparison.Ordinal)));
        if (previousSha is { Length: > 0 }) vercel.Add(new EnvValue("VERCEL_GIT_PREVIOUS_SHA", previousSha, false));
        return VercelEnv.AddTo(appEnv, vercel);
    }

    /// <summary>
    /// POST containers/create for one run: the command through bash -c in the app's folder of the repo, its variables, the
    /// helper label, Docker's default bridge, no new privileges and no capabilities, memory and process limits.
    /// </summary>
    internal static JsonObject CreateBody(string command, string appDir, IReadOnlyList<EnvValue> env)
    {
        var dir = appDir.Trim('/') is { Length: > 0 } sub ? $"{RepoPath}/{sub}" : RepoPath;
        var envList = new JsonArray();
        foreach (var e in env) envList.Add($"{e.Key}={e.Value}");
        return new JsonObject
        {
            ["Image"] = Image,
            ["Entrypoint"] = new JsonArray("/bin/bash", "-c"),
            ["Cmd"] = new JsonArray(command),
            ["WorkingDir"] = dir,
            ["Env"] = envList,
            ["Tty"] = false,
            ["OpenStdin"] = false,
            ["Labels"] = new JsonObject { [HostScanHelper.Label] = HelperKind },
            ["HostConfig"] = new JsonObject
            {
                ["NetworkMode"] = "bridge",
                ["RestartPolicy"] = new JsonObject { ["Name"] = "no" },
                ["SecurityOpt"] = new JsonArray("no-new-privileges"),
                ["CapDrop"] = new JsonArray("ALL"),
                ["Memory"] = 1024L * 1024 * 1024,
                ["PidsLimit"] = 512,
                ["AutoRemove"] = false,
            },
        };
    }

    /// <summary>
    /// The checkout as a tar under vercel/path0/ (its .git too), owned by root with its files' modes, so git in the
    /// container takes the repo as its own; a symbolic link stays one.
    /// </summary>
    internal static void WriteTar(string checkout, Stream into)
    {
        using var writer = new TarWriter(into, TarEntryFormat.Pax, leaveOpen: true);
        var root = RepoPath.TrimStart('/');
        foreach (var dir in new[] { "vercel", root }) writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, dir + "/") { Mode = Dir, Uid = 0, Gid = 0 });
        var pending = new Stack<string>();
        pending.Push(checkout);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                var name = root + "/" + Path.GetRelativePath(checkout, path).Replace('\\', '/');
                var info = new FileInfo(path);
                if (info.LinkTarget is { } target)
                {
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target, Uid = 0, Gid = 0, Mode = Dir });
                }
                else if (Directory.Exists(path))
                {
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name + "/") { Mode = Dir, Uid = 0, Gid = 0 });
                    pending.Push(path);
                }
                else
                {
                    using var data = File.OpenRead(path);
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data, Mode = ModeOf(path), Uid = 0, Gid = 0 });
                }
            }
        }
    }

    private const UnixFileMode Dir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    // A file's mode as git checked it out (its executable bit, for ./ignore.sh), else 644.
    private static UnixFileMode ModeOf(string path)
    {
        const UnixFileMode plain = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        if (OperatingSystem.IsWindows()) return plain;
        try
        {
            return File.GetUnixFileMode(path) & (UnixFileMode)0x1FF;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return plain;
        }
    }

    /// <summary>
    /// Runs <paramref name="command"/> against <paramref name="checkout"/> (the repo's root, its history fetched), with
    /// what it prints going to <paramref name="onLine"/>. The image is pulled first when this host doesn't have it, which
    /// isn't counted in its time.
    /// </summary>
    public async Task<IgnoreResult> RunAsync(string command, string checkout, string appDir, IReadOnlyList<EnvValue> env, Action<string> onLine, CancellationToken ct)
    {
        if (Runner is not null) return await Runner(new IgnoreRun(command, checkout, appDir, env), onLine, ct);
        var api = home.Api;
        try
        {
            if (await api.InspectImageAsync(Image, ct) is null)
            {
                onLine($"Pulling {ImageName} to run it in (once; its time isn't counted)");
                await foreach (var _ in api.PullAsync("node", Digest, null, null, ct)) { }
                if (await api.InspectImageAsync(Image, ct) is null) return new IgnoreResult(false, null, $"{ImageName} couldn't be pulled");
            }
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            return new IgnoreResult(false, null, $"{ImageName} couldn't be pulled ({ex.Message.TrimEnd('.')})");
        }

        var name = HostScanHelper.NewName(HelperKind);
        var tar = Path.Combine(Path.GetTempPath(), name + ".tar");
        try
        {
            await using (var file = File.Create(tar)) WriteTar(checkout, file);
            try
            {
                await api.CreateContainerAsync(name, CreateBody(command, appDir, env), ct);
                await using var stream = File.OpenRead(tar);
                await api.PutArchiveAsync(name, "/", stream, ct);
            }
            catch (DockerApiException ex)
            {
                return new IgnoreResult(false, null, $"Docker refused the container to run it in ({ex.Message.TrimEnd('.')})");
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Timeout);
            var lines = 0;
            void Line(string line)
            {
                if (++lines <= MaxLines) onLine(line);
            }
            try
            {
                await api.StartContainerAsync(name, limit.Token);
                var follow = home.Cli.LogsAsync(name, new LogsQuery(Follow: true), new ProcessOptions { OnLine = Line, MaxCapture = 1024 }, limit.Token);
                var exit = await api.WaitContainerAsync(name, limit.Token);
                await Quietly(follow);
                if (lines > MaxLines) onLine($"… and {lines - MaxLines} more lines");
                return new IgnoreResult(exit == 0, exit);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new IgnoreResult(false, null, $"it ran longer than {(int)Timeout.TotalSeconds} seconds, so it was stopped");
            }
            catch (DockerApiException ex)
            {
                return new IgnoreResult(false, null, $"its container didn't start ({ex.Message.TrimEnd('.')})");
            }
        }
        catch (IOException ex)
        {
            return new IgnoreResult(false, null, $"the checkout couldn't be copied into its container ({ex.Message.TrimEnd('.')})");
        }
        finally
        {
            try
            {
                await api.RemoveContainerAsync(name, force: true, CancellationToken.None);
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException or InvalidOperationException)
            {
                logger.LogDebug(ex, "Couldn't remove the ignored build step's container {Helper}", name);
            }
            try
            {
                File.Delete(tar);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
        }
    }
}
