using System.Globalization;
using System.IO.Pipelines;
using System.Text.Json.Nodes;

namespace Gitberth.Backup;

/// <summary>
/// A folder's files (a volume's, a host folder's) read out of a helper of Gitberth's own image and written into one, as a
/// tar whose entries start with the folder's name (v/…), each file's owner, mode and times as they are. Where the engine's
/// archive calls keep them (<see cref="Engines.EngineCan.ArchiveKeepsOwners"/>: Docker) they do it, on a helper that's made
/// and never started. Elsewhere (Podman: its archive gives every file the container's own user, and writes what goes
/// through a mount of a container that isn't running beside the mount, where it's lost with the container) the helper is
/// started with nothing running in it but sleep, and GNU tar in it reads or writes the folder through exec, as root, with
/// owners by number: the same tar either way, so a backup saved on one engine restores on the other.
/// </summary>
public static class VolumeFiles
{
    /// <summary>A helper's body made to run until it's removed, with nothing in it but sleep (its image would start Gitberth).</summary>
    public static JsonObject Running(JsonObject body)
    {
        body["Entrypoint"] = new JsonArray("sleep");
        body["Cmd"] = new JsonArray("infinity");
        return body;
    }

    /// <summary>
    /// The folder <paramref name="at"/> of the running helper as a tar whose entries start with its name (v/…), as tar reads
    /// it: streamed as it comes. A tar that fails ends the stream with an <see cref="IOException"/> that says why; one that
    /// says a file changed while it was read (exit code 1: a running user's) has still read it all. Disposing it stops tar,
    /// then <paramref name="whenDone"/> runs (the helper's removal, say).
    /// </summary>
    public static Stream TarOut(IBackupEngine engine, string helper, string at, CancellationToken ct, Func<ValueTask>? whenDone = null)
    {
        var (parent, name) = Split(at);
        var pipe = new Pipe();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = Task.Run(async () =>
        {
            Exception? failed = null;
            try
            {
                await using var output = pipe.Writer.AsStream(leaveOpen: true);
                var result = await engine.ExecAsync(helper, ["tar", "--numeric-owner", "-C", parent, "-cf", "-", name], null, null, output, stop.Token);
                if (result.ExitCode is not (0 or 1))
                    failed = new IOException($"Reading {at} failed: tar ended with exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}{Said(result.StdErr)}");
            }
            catch (Exception ex)
            {
                failed = ex;
            }
            await pipe.Writer.CompleteAsync(failed);
        }, CancellationToken.None);
        return new TarStream(pipe.Reader.AsStream(), stop, run, whenDone);
    }

    /// <summary>
    /// The tar (entries starting with the folder's name, as <see cref="TarOut"/> and Docker's archive give them) written at
    /// <paramref name="parent"/> of the running helper by tar, as root: owners, modes and times as the tar has them, the
    /// folder's own too.
    /// </summary>
    public static async Task TarInAsync(IBackupEngine engine, string helper, string parent, Stream tar, CancellationToken ct)
    {
        var result = await engine.ExecAsync(helper, ["tar", "--numeric-owner", "--same-owner", "--same-permissions", "-C", parent, "-xf", "-"], null, tar, null, ct);
        if (result.ExitCode != 0)
            throw new IOException($"Writing the files at {parent} failed: tar ended with exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}{Said(result.StdErr)}");
    }

    /// <summary>A path's folder and its own name: /v is / and v; /move/data is /move and data.</summary>
    public static (string Parent, string Name) Split(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        if (slash < 0 || slash == trimmed.Length - 1) throw new ArgumentException($"Not a folder's path: {path}", nameof(path));
        return (slash == 0 ? "/" : trimmed[..slash], trimmed[(slash + 1)..]);
    }

    private static string Said(string stderr) => stderr.Trim() is { Length: > 0 } said ? $": {said}" : ".";

    // The tar's stream: its end is tar's (with its error, if any); disposed, tar is stopped and waited for, then what's left
    // to do is done.
    private sealed class TarStream(Stream inner, CancellationTokenSource stop, Task run, Func<ValueTask>? whenDone) : Stream
    {
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try
            {
                await stop.CancelAsync();
                await inner.DisposeAsync();
                try
                {
                    await run;
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                {
                }
            }
            finally
            {
                stop.Dispose();
                if (whenDone is not null) await whenDone();
            }
            await base.DisposeAsync();
        }
    }
}
