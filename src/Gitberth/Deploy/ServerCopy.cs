using System.Globalization;
using System.IO.Pipelines;
using Gitberth.Backup;
using Gitberth.Engines;

namespace Gitberth.Deploy;

/// <summary>
/// A copy of production's Postgres database into a preview's own on a server, as this host makes one (pg_dump's custom
/// format into pg_restore, whose objects the preview's role owns), through the two database containers' agents: pg_dump
/// runs in production's container, pg_restore in the preview's, and the dump streams from one to the other through
/// Gitberth, never kept. Each one's password reaches only its own container, in its environment; neither is on a command
/// line. What pg_restore went on past is a warning; nothing copied at all is an error.
/// </summary>
public static class ServerCopy
{
    /// <summary>Who a command connects as in its own container: the user, the database, and the password (for its environment).</summary>
    public sealed record Login(string User, string Database, string Password);

    /// <summary>How a copy went: whether it worked, what pg_restore went on past, and why it didn't.</summary>
    public sealed record Result(bool Ok, IReadOnlyList<string> Warnings, string? Error);

    /// <summary>The dump, as production's container runs it.</summary>
    public static IReadOnlyList<string> Dump(Login source) => ["pg_dump", "-U", source.User, "-d", source.Database, "-Fc", "--no-owner", "--no-privileges"];

    /// <summary>The load, as the preview's container runs it: the objects its role's.</summary>
    public static IReadOnlyList<string> Load(Login target) =>
        ["pg_restore", "-U", target.User, "-d", target.Database, "--no-owner", "--no-privileges", "--role=" + target.User];

    public static Task<Result> CopyAsync(IEngineDeploys deploys, ServerAppRef from, int fromVmid, Login source, ServerAppRef to, int toVmid, Login target,
        CancellationToken ct) =>
        CopyAsync((sink, token) => deploys.ExecAsync(from, fromVmid, Dump(source), Env(source.Password), null, sink, token), "production's container",
            deploys, to, toVmid, target, ct);

    /// <summary>
    /// The same, from any pg_dump (<paramref name="dump"/> writes it into the stream it's given: a move's runs in this host's
    /// Postgres server), said as from <paramref name="where"/> when it fails.
    /// </summary>
    public static async Task<Result> CopyAsync(Func<Stream, CancellationToken, Task<ExecResult>> dump, string where, IEngineDeploys deploys, ServerAppRef to,
        int toVmid, Login target, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dumping = Task.Run(async () =>
        {
            try
            {
                return await dump(pipe.Writer.AsStream(leaveOpen: true), stop.Token);
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
            }
        }, CancellationToken.None);
        ExecResult? loaded = null;
        Exception? loadFailed = null;
        try
        {
            loaded = await deploys.ExecAsync(to, toVmid, Load(target), Env(target.Password), pipe.Reader.AsStream(leaveOpen: true), Stream.Null, stop.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            loadFailed = ex;
            // The dump stops too: nothing reads it any more.
            await stop.CancelAsync();
        }
        finally
        {
            // A load that ended early never leaves the dump waiting on a pipe no one reads.
            await pipe.Reader.CompleteAsync();
        }
        ExecResult? dumped = null;
        Exception? dumpFailed = null;
        try
        {
            dumped = await dumping;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            dumpFailed = ex;
        }
        ct.ThrowIfCancellationRequested();
        if (loadFailed is not null) return new Result(false, [], loadFailed.Message);
        if (dumpFailed is not null) return new Result(false, [], $"pg_dump in {where} failed: {dumpFailed.Message}");
        if (dumped is { Ok: false } d)
            return new Result(false, [], $"pg_dump in {where} failed: {FirstLine(d.StdErr) ?? $"exit code {d.ExitCode.ToString(CultureInfo.InvariantCulture)}"}");
        if (loaded is { Ok: true }) return new Result(true, [], null);
        var lines = (loaded?.StdErr ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // pg_restore went on past some statements: the rest is there.
        if (lines.Any(l => l.Contains("errors ignored on restore", StringComparison.OrdinalIgnoreCase)))
            return new Result(true, [.. lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(5)], null);
        return new Result(false, [], FirstLine(loaded?.StdErr) ?? $"pg_restore failed (exit code {loaded?.ExitCode.ToString(CultureInfo.InvariantCulture)}).");
    }

    private static Dictionary<string, string>? Env(string password) => password.Length > 0 ? new() { ["PGPASSWORD"] = password } : null;

    private static string? FirstLine(string? text) => text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}
