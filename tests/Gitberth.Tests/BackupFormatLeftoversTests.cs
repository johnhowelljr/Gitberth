using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// The backup file's edges: a header from a newer Gitberth or a damaged one, a part compressed in a way this one doesn't
/// know, a sealed key that unseals to something that isn't a key, and the streams a part is written and read through, which
/// refuse everything but reading (or writing) once, forwards, asynchronously.
/// </summary>
public sealed class BackupFormatLeftoversTests
{
    private const string Passphrase = "correct horse battery staple";

    private static byte[] Random(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static BackupFileException Refused(Action read) => Assert.Throws<BackupFileException>(read);

    [Fact]
    public void A_header_from_a_newer_gitberth_or_with_another_cipher_or_cut_short_is_refused_with_its_reason()
    {
        var plain = BackupHeader.New(1000, 4096).ToBytes();

        var newer = plain.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(newer.AsSpan(8), BackupFormat.Newest + 1);
        var tooNew = Refused(() => BackupHeader.Needed(newer, out _));
        Assert.Equal((UploadProblem.TooNew, "This backup was made by a newer Gitberth. Update Gitberth, then restore it."), (tooNew.Problem, tooNew.Message));

        var zero = plain.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(zero.AsSpan(8), 0);
        Assert.Equal(UploadProblem.NotABackup, Refused(() => BackupHeader.Parse(zero)).Problem);

        var otherKdf = plain.ToArray();
        otherKdf[10] = 9;
        var kdf = Refused(() => BackupHeader.Parse(otherKdf));
        Assert.Equal((UploadProblem.TooNew, "This backup is encrypted in a way this Gitberth doesn't know. Update Gitberth, then restore it."), (kdf.Problem, kdf.Message));

        // Formats 2 and 3: its key blobs cut short, or a key mode this Gitberth doesn't know.
        var pair = SealedKeys.Make(Passphrase, iterations: 1000);
        using var key = BackupKey.ForNewFile(pair, 4096);
        var sealedHeader = key.Header.ToBytes();
        var cut = Refused(() => BackupHeader.Parse(sealedHeader.AsSpan(0, BackupFormat.SealedFixedBytes + 3)));
        Assert.Equal((UploadProblem.Damaged, "This backup's header is damaged."), (cut.Problem, cut.Message));
        var otherMode = sealedHeader.ToArray();
        otherMode[43] = 9;
        Assert.Equal(UploadProblem.TooNew, Refused(() => BackupHeader.Parse(otherMode)).Problem);
    }

    [Fact]
    public void A_sealed_key_that_opens_to_something_that_isnt_a_private_key_or_a_plain_header_is_damage()
    {
        var plain = BackupHeader.New(1000, 4096);
        Assert.Equal(UploadProblem.Damaged, Refused(() => SealedKeys.FileKey(plain, Passphrase)).Problem);

        // The private key sealed as Gitberth seals it (the passphrase opens it), but what it holds isn't PKCS #8.
        var pair = SealedKeys.Make(Passphrase, iterations: 1000);
        using var key = BackupKey.ForNewFile(pair, 4096);
        var id = Convert.FromHexString(pair.Id);
        var salt = Convert.FromBase64String(pair.Salt);
        var kek = BackupFormat.DeriveKey(Passphrase, salt, pair.Iterations);
        var junk = Encoding.ASCII.GetBytes("not a private key at all");
        var sealedJunk = new byte[12 + junk.Length + 16];
        RandomNumberGenerator.Fill(sealedJunk.AsSpan(0, 12));
        using (var aes = new AesGcm(kek, 16))
            aes.Encrypt(sealedJunk.AsSpan(0, 12), junk, sealedJunk.AsSpan(12, junk.Length), sealedJunk.AsSpan(12 + junk.Length), [.. Encoding.ASCII.GetBytes("gitberth sealed backup key v1"), .. id]);
        var forged = new BackupHeader
        {
            Version = BackupFormat.Sealed, Iterations = key.Header.Iterations, Salt = salt, ChunkSize = key.Header.ChunkSize, NoncePrefix = key.Header.NoncePrefix,
            KeyId = id, SealedPrivateKey = sealedJunk, EphemeralPublicKey = key.Header.EphemeralPublicKey, WrappedKey = key.Header.WrappedKey,
        };

        var damaged = Refused(() => SealedKeys.FileKey(forged, Passphrase));
        Assert.Equal((UploadProblem.Damaged, BackupReader.DamagedMessage), (damaged.Problem, damaged.Message));
    }

    [Fact]
    public async Task A_part_compressed_in_a_way_this_gitberth_doesnt_know_is_refused()
    {
        using var key = BackupKey.ForNewFile(Passphrase, 1000, 4096);
        var output = new MemoryStream();
        using (var writer = new BackupWriter(output, key))
        {
            // A part's header as a newer writer would make it: kind, name "x", codec 7, length 0.
            await writer.PlainAsync(new byte[] { (byte)BackupPartKind.Manifest, 0, 1, (byte)'x', 7, 0, 0, 0, 0, 0, 0, 0, 0 }, default);
            await writer.FinishAsync(default);
        }

        using var reader = await BackupReader.OpenAsync(new MemoryStream(output.ToArray()), Passphrase);
        var refused = await Assert.ThrowsAsync<BackupFileException>(() => reader.NextPartAsync());
        Assert.Equal((UploadProblem.TooNew, "This backup holds data compressed in a way this Gitberth doesn't know. Update Gitberth, then restore it."), (refused.Problem, refused.Message));
    }

    [Fact]
    public async Task A_parts_streams_take_asynchronous_writes_and_reads_once_forwards_and_refuse_the_rest()
    {
        using var key = BackupKey.ForNewFile(Passphrase, 1000, 4096);
        var output = new MemoryStream();
        var noise = Random(BackupFormat.ProbeBytes + 10, 3);
        var more = Random(300, 4);
        Stream? frames = null;
        using (var writer = new BackupWriter(output, key))
        {
            await writer.WritePartAsync(BackupPartKind.Volume, "volume/noise", noise.Length + more.Length, async (sink, ct) =>
            {
                Assert.False(sink.CanRead);
                Assert.False(sink.CanSeek);
                Assert.Throws<NotSupportedException>(() => sink.Length);
                Assert.Throws<NotSupportedException>(() => sink.Position);
                Assert.Throws<NotSupportedException>(() => sink.Position = 0);
                Assert.Equal("A backup part is written asynchronously.", Assert.Throws<NotSupportedException>(() => sink.Write(more, 0, 1)).Message);
                Assert.Throws<NotSupportedException>(() => sink.Read(new byte[1], 0, 1));
                Assert.Throws<NotSupportedException>(() => sink.Seek(0, SeekOrigin.Begin));
                Assert.Throws<NotSupportedException>(() => sink.SetLength(0));
                sink.Flush();
                await sink.FlushAsync(ct);
                // Its first MiB doesn't shrink (noise), so the part is stored: its frames take the rest as it is.
                await sink.WriteAsync(noise, 0, noise.Length, ct);
                frames = (Stream)sink.GetType().GetField("_frames", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sink)!;
                Assert.False(frames.CanRead);
                Assert.False(frames.CanSeek);
                Assert.Throws<NotSupportedException>(() => frames.Length);
                Assert.Throws<NotSupportedException>(() => frames.Position);
                Assert.Throws<NotSupportedException>(() => frames.Position = 0);
                Assert.Equal("A backup part is written asynchronously.", Assert.Throws<NotSupportedException>(() => frames.Write(more, 0, 1)).Message);
                Assert.Throws<NotSupportedException>(() => frames.Read(new byte[1], 0, 1));
                Assert.Throws<NotSupportedException>(() => frames.Seek(0, SeekOrigin.Begin));
                Assert.Throws<NotSupportedException>(() => frames.SetLength(0));
                frames.Flush();
                await frames.FlushAsync(ct);
                await frames.WriteAsync(more, 0, more.Length, ct);
            }, default);
            // Once the part is over, what still comes (a compressor's last bytes) is dropped without a word.
            frames!.Write(more, 0, 1);
            Assert.Equal(BackupCodec.Stored, writer.Codecs["volume/noise"]);
            await writer.FinishAsync(default);
        }

        using var reader = await BackupReader.OpenAsync(new MemoryStream(output.ToArray()), Passphrase);
        var part = (await reader.NextPartAsync())!;
        var content = part.Content;
        Assert.True(content.CanRead);
        Assert.False(content.CanSeek);
        Assert.False(content.CanWrite);
        Assert.Throws<NotSupportedException>(() => content.Length);
        Assert.Throws<NotSupportedException>(() => content.Position);
        Assert.Throws<NotSupportedException>(() => content.Position = 0);
        Assert.Throws<NotSupportedException>(() => content.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => content.SetLength(0));
        Assert.Throws<NotSupportedException>(() => content.Write(new byte[1], 0, 1));
        content.Flush();
        var read = new MemoryStream();
        var buffer = new byte[1000];
        var n = await content.ReadAsync(buffer, 0, buffer.Length, default);
        read.Write(buffer, 0, n);
        while ((n = content.Read(buffer, 0, buffer.Length)) > 0) read.Write(buffer, 0, n);
        Assert.Equal([.. noise, .. more], read.ToArray());
        Assert.Null(await reader.NextPartAsync());
    }

    [Fact]
    public async Task A_file_read_at_a_fixed_length_gives_zeros_for_what_it_lost_and_moves_only_forwards()
    {
        var shrunk = new FixedLengthStream(new MemoryStream([1, 2, 3]), 6);
        Assert.True(shrunk.CanRead);
        Assert.True(shrunk.CanSeek);
        Assert.False(shrunk.CanWrite);
        Assert.Equal(6, shrunk.Length);
        var buffer = new byte[4];
        Assert.Equal(3, await shrunk.ReadAsync(buffer, 0, 4, default));
        Assert.Equal(3, shrunk.Seek(0, SeekOrigin.Current));
        shrunk.Position = 3;
        Assert.Throws<NotSupportedException>(() => shrunk.Position = 0);
        // The file lost three bytes since it was measured: they're read as zeros.
        Assert.Equal(3, await shrunk.ReadAsync(buffer.AsMemory(0, 4)));
        Assert.Equal(new byte[] { 0, 0, 0 }, buffer[..3]);
        Assert.Equal(0, await shrunk.ReadAsync(buffer.AsMemory()));
        Assert.Equal(6, shrunk.Seek(0, SeekOrigin.End));

        var sync = new FixedLengthStream(new MemoryStream([1, 2, 3, 4, 5]), 4);
        var bytes = new byte[8];
        Assert.Equal(4, sync.Read(bytes, 0, 8));
        Assert.Equal(0, sync.Read(bytes, 0, 8));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes[..4]);
        var lost = new FixedLengthStream(new MemoryStream([9]), 3);
        Assert.Equal(1, lost.Read(bytes, 0, 8));
        Assert.Equal(2, lost.Read(bytes, 0, 8));
        Assert.Equal(new byte[] { 0, 0 }, bytes[..2]);
        lost.Flush();
        Assert.Throws<NotSupportedException>(() => lost.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => lost.SetLength(1));
        Assert.Throws<NotSupportedException>(() => lost.Write(bytes, 0, 1));
    }

    [Fact]
    public void A_save_runs_from_when_its_claimed_until_its_done()
    {
        using var key = BackupKey.ForNewFile(Passphrase, 1000, 4096);
        var job = new SaveJob("job-1", new BackupChoice(new HashSet<string>(), false), key, "gitberth.gbak", DateTime.UtcNow.AddMinutes(5));

        Assert.False(job.Running);
        Assert.True(job.TryClaim());
        Assert.True(job.Running);
        Assert.False(job.TryClaim());
    }
}
