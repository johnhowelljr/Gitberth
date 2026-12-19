using System.Security.Cryptography;
using System.Text;
using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// Automatic backups marked as Gitberth's own (format 3, the security review of 2026-12-17): a backup's copy of Gitberth's
/// settings holds the key pair's public key and sealed private key, which made a format 2 file that opened with the owner's
/// passphrase; the mark key, kept beside Gitberth's data and never in a backup, now goes into every file's key. A file made
/// without it is refused, a key pair from before goes on making and opening format 2 files (a restore of one says where it
/// may have come from), and the mark key comes back with a whole restore of an automatic backup.
/// </summary>
public sealed class MarkedBackupTests
{
    private const string Passphrase = "correct horse battery staple";
    private const int Iterations = 1000;

    private static readonly byte[] Content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 400).Select(i => $"INSERT INTO orders VALUES ({i}, 'row');\n")));

    // A file sealed to the pair as a run makes it, with this mark key (else the one a pair just made carries).
    private static async Task<byte[]> FileAsync(SealedKeyPair pair, byte[]? mark = null)
    {
        using var key = BackupKey.ForNewFile(pair, 4096, mark);
        var output = new MemoryStream();
        using (var writer = new BackupWriter(output, key))
        {
            await writer.WritePartAsync(BackupPartKind.Dump, "dump/db", Content.Length, new MemoryStream(Content), default);
            await writer.FinishAsync(default);
        }
        return output.ToArray();
    }

    private static async Task<byte[]> ReadAsync(byte[] file, string passphrase)
    {
        using var reader = await BackupReader.OpenAsync(new MemoryStream(file), passphrase);
        var part = await reader.NextPartAsync();
        var content = new MemoryStream();
        await part!.Content.CopyToAsync(content);
        Assert.Null(await reader.NextPartAsync());
        return content.ToArray();
    }

    private static async Task<ushort> VersionAsync(byte[] file) => (await BackupReader.ReadHeaderAsync(new MemoryStream(file))).Header.Version;

    private static async Task<UploadProblem> RefusedAsync(byte[] file, string passphrase = Passphrase) =>
        (await Assert.ThrowsAsync<BackupFileException>(() => ReadAsync(file, passphrase))).Problem;

    /// <summary>A key pair as Gitberth made one before it marked its files: its private key alone, sealed under v1.</summary>
    internal static SealedKeyPair Legacy(string passphrase = Passphrase)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = ecdh.ExportSubjectPublicKeyInfo();
        var id = SHA256.HashData(publicKey)[..BackupFormat.KeyIdBytes];
        var salt = RandomNumberGenerator.GetBytes(BackupFormat.SaltBytes);
        var secret = ecdh.ExportPkcs8PrivateKey();
        var sealedKey = Sealed(BackupFormat.DeriveKey(passphrase, salt, Iterations), secret, [.. "gitberth sealed backup key v1"u8, .. id]);
        return new SealedKeyPair(Convert.ToHexStringLower(id), Convert.ToBase64String(publicKey), Convert.ToBase64String(sealedKey), Convert.ToBase64String(salt),
            Iterations, new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc));
    }

    // AES-256-GCM as Gitberth seals a key: nonce, ciphertext, tag.
    private static byte[] Sealed(byte[] key, byte[] plain, byte[] boundTo)
    {
        var result = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(12, plain.Length), result.AsSpan(12 + plain.Length), boundTo);
        return result;
    }

    // ---- the files ----

    [Fact]
    public async Task A_file_made_from_a_copy_of_Gitberths_settings_doesnt_open_with_the_passphrase()
    {
        var pair = SealedKeys.Make(Passphrase, Iterations);
        Assert.True(pair.Marks);
        var genuine = await FileAsync(pair);
        Assert.Equal(BackupFormat.Marked, await VersionAsync(genuine));
        Assert.Equal(Content, await ReadAsync(genuine, Passphrase));
        Assert.Equal(UploadProblem.WrongPassphrase, await RefusedAsync(genuine, "not the passphrase at all"));
        Assert.True(SealedKeys.Opens(pair, Passphrase));
        Assert.False(SealedKeys.Opens(pair, Passphrase + "!"));

        // What a backup's copy of the settings gives away: the pair, never its mark key; and Gitberth makes nothing without it.
        var settings = new AutoBackupConfig { Key = pair }.ToJson();
        var stolen = AutoBackupConfig.Parse(settings).Key!;
        Assert.True(stolen.Marks);
        Assert.Null(stolen.Mark);
        Assert.DoesNotContain(Convert.ToBase64String(pair.Mark!), settings, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(pair.Mark!), settings, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => BackupKey.ForNewFile(stolen));
        Assert.Throws<InvalidOperationException>(() => BackupKey.ForNewFile(stolen, mark: new byte[16]));

        // A pair that marks keeps its sealed keys apart: what an older Gitberth reads as the sealed key isn't one, so its runs
        // fail where they'd write files no Gitberth restores.
        Assert.Throws<FormatException>(() => Convert.FromBase64String(stolen.SealedPrivateKey));

        // Made from it as Gitberth made files before (format 2), the pair's sealed keys in its header: it opens, but it's no
        // file Gitberth made with this pair.
        var unmarked = await FileAsync(stolen with { Marks = false, SealedPrivateKey = stolen.SealedWithMark! });
        Assert.Equal(BackupFormat.Sealed, await VersionAsync(unmarked));
        var forged = await Assert.ThrowsAsync<BackupFileException>(() => ReadAsync(unmarked, Passphrase));
        Assert.Equal((UploadProblem.Forged, SealedKeys.Unmarked), (forged.Problem, forged.Message));

        // Made as format 3, with a mark key of its own: damaged from its first chunk.
        var guessed = await FileAsync(stolen, RandomNumberGenerator.GetBytes(SealedKeys.MarkBytes));
        Assert.Equal(BackupFormat.Marked, await VersionAsync(guessed));
        Assert.Equal(UploadProblem.Damaged, await RefusedAsync(guessed));
    }

    [Fact]
    public async Task A_key_pair_from_before_goes_on_making_format_2_files_that_open_and_never_a_format_3_one()
    {
        var legacy = Legacy();
        Assert.False(legacy.Marks);
        Assert.True(SealedKeys.Opens(legacy, Passphrase));
        Assert.False(SealedKeys.Opens(legacy, "not the passphrase at all"));
        var file = await FileAsync(legacy);
        Assert.Equal(BackupFormat.Sealed, await VersionAsync(file));
        Assert.Equal(Content, await ReadAsync(file, Passphrase));
        Assert.Equal(legacy.ShortId, AutoBackups.KeyIdOf(file[..64]));

        // A format 3 header over its private key alone: Gitberth never makes one, so it's damage.
        Assert.Equal(UploadProblem.Damaged, await RefusedAsync(await FileAsync(legacy with { Marks = true }, RandomNumberGenerator.GetBytes(SealedKeys.MarkBytes))));
    }

    [Fact]
    public void A_sealed_key_whose_mark_key_isnt_whole_is_damage()
    {
        // A pair's blob as Gitberth seals one that marks (v2), holding a private key's length that doesn't add up.
        var pair = SealedKeys.Make(Passphrase, Iterations);
        using var key = BackupKey.ForNewFile(pair, 4096);
        var id = Convert.FromHexString(pair.Id);
        var salt = Convert.FromBase64String(pair.Salt);
        var kek = BackupFormat.DeriveKey(Passphrase, salt, pair.Iterations);
        foreach (var inside in new[] { new byte[] { 0 }, new byte[] { 0, 0, 1, 2, 3 }, new byte[] { 0, 3, 1, 2, 3 } })
        {
            var header = new BackupHeader
            {
                Version = BackupFormat.Marked, Iterations = key.Header.Iterations, Salt = salt, ChunkSize = key.Header.ChunkSize, NoncePrefix = key.Header.NoncePrefix,
                KeyId = id, SealedPrivateKey = Sealed(kek, inside, [.. "gitberth sealed backup key v2"u8, .. id]), EphemeralPublicKey = key.Header.EphemeralPublicKey,
                WrappedKey = key.Header.WrappedKey,
            };
            var damaged = Assert.Throws<BackupFileException>(() => SealedKeys.FileKey(header, Passphrase));
            Assert.Equal((UploadProblem.Damaged, BackupReader.DamagedMessage), (damaged.Problem, damaged.Message));
        }
    }

    // ---- the mark key's file ----

    [Fact]
    public async Task Setting_the_passphrase_keeps_the_mark_key_beside_the_data_for_its_owner_alone_and_out_of_the_settings_and_the_backups()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        var pair = (await rig.Auto.ConfigAsync()).Key!;
        Assert.True(pair.Marks);
        var path = rig.Host.Paths.MarkKey;
        Assert.Equal(Path.Combine(rig.Host.Options.DataDir, "backup-mark.key"), path);
        var kept = File.ReadAllBytes(path);
        Assert.Equal(BackupFormat.KeyIdBytes + SealedKeys.MarkBytes, kept.Length);
        Assert.Equal(Convert.FromHexString(pair.Id), kept[..BackupFormat.KeyIdBytes]);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.False(File.Exists(path + ".part"));
        var settings = await rig.Settings.GetAsync(AutoBackups.ConfigKey);
        Assert.DoesNotContain(Convert.ToBase64String(kept[BackupFormat.KeyIdBytes..]), settings!, StringComparison.Ordinal);
        Assert.False((await rig.Auto.StatusAsync()).MarkMissing);

        // A run makes a marked file, which opens with the passphrase and holds Gitberth's data but not the mark key's file.
        var run = await rig.Auto.RunAsync(manual: true, default);
        Assert.True(run.Ok, run.Problem);
        var file = rig.Destination.Files[run.File!];
        Assert.Equal(BackupFormat.Marked, await VersionAsync(file));
        var names = (await BackupReader.VerifyAsync(new MemoryStream(file), Passphrase)).Select(p => p.Name).ToList();
        Assert.Contains("data/gitberth.db", names);
        Assert.DoesNotContain(names, n => n.Contains("mark", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_its_mark_key_a_run_stops_before_the_destination_until_the_passphrase_is_set_again()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        var path = rig.Host.Paths.MarkKey;
        var kept = File.ReadAllBytes(path);

        // Gone; another key pair's; not a mark key's file at all; a folder in its place.
        Action[] lost =
        [
            () => File.Delete(path),
            () => File.WriteAllBytes(path, [.. new byte[BackupFormat.KeyIdBytes], .. kept[BackupFormat.KeyIdBytes..]]),
            () => File.WriteAllBytes(path, kept[..^1]),
            () => { File.Delete(path); Directory.CreateDirectory(path); },
        ];
        foreach (var lose in lost)
        {
            lose();
            Assert.True((await rig.Auto.StatusAsync()).MarkMissing);
            var run = await rig.Auto.RunAsync(manual: true, default);
            Assert.False(run.Ok);
            Assert.Equal(AutoBackups.MarkMissingProblem, run.Problem);
            Assert.Empty(rig.Destination.Files);
            if (Directory.Exists(path)) Directory.Delete(path);
        }

        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        Assert.False((await rig.Auto.StatusAsync()).MarkMissing);
        var again = await rig.Auto.RunAsync(manual: true, default);
        Assert.True(again.Ok, again.Problem);
        Assert.NotEmpty(await BackupReader.VerifyAsync(new MemoryStream(rig.Destination.Files[again.File!]), Passphrase));
    }

    // ---- restoring ----

    [Fact]
    public async Task A_restore_of_a_key_pair_from_befores_file_says_where_it_may_have_come_from()
    {
        using var rig = new AutoRig();
        await rig.Settings.SetAsync(AutoBackups.ConfigKey, new AutoBackupConfig { Key = Legacy(), Folder = "/mnt/backups" }.ToJson());
        using var started = new AutoRig(rig);
        Assert.False((await started.Auto.StatusAsync()).MarkMissing);
        var run = await started.Auto.RunAsync(manual: true, default);
        Assert.True(run.Ok, run.Problem);
        var file = started.Destination.Files[run.File!];
        Assert.Equal(BackupFormat.Sealed, await VersionAsync(file));

        using var host = new BackupHost();
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        var check = await restore.CheckAsync(Passphrase);
        Assert.Equal(UploadProblem.None, check.Problem);
        Assert.Equal(new RestoreWarning(RestoreWarningKind.Unmarked, RestoreService.UnmarkedWarning, Blocks: false), check.Summary!.Warnings[0]);

        // Restored, whole or picked, only once the owner says it's theirs; a file uploaded again is asked about again.
        Assert.Equal(RestoreService.UnmarkedRefused, (await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync(Passphrase))).Message);
        Assert.Equal(RestoreService.UnmarkedRefused, (await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync(Passphrase, []))).Message);
        restore.TrustUnmarked();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        Assert.Equal(RestoreService.UnmarkedRefused, (await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync(Passphrase))).Message);
        restore.TrustUnmarked();
        await restore.StartAsync(Passphrase);
        await restore.PhaseOne;
        Assert.Equal(0, restore.Status()!.Failed);
    }

    [Fact]
    public async Task An_old_key_is_replaced_only_with_another_passphrase_and_the_dashboard_says_so_until_it_is()
    {
        using var rig = new AutoRig();
        await rig.Settings.SetAsync(AutoBackups.ConfigKey, new AutoBackupConfig { Key = Legacy(), Folder = "/mnt/backups" }.ToJson());
        using var started = new AutoRig(rig);
        await started.Auto.LookAsync(default);
        var item = Assert.Single(started.Board.Items, i => i.Key == AutoBackups.UnmarkedItemKey);
        Assert.Equal(("Automatic backups aren't marked as Gitberth's", "settings#auto-backup"), (item.Title, item.Href));

        // The old passphrase seals no new key: a copy of the old one could still make a file it opens.
        Assert.Equal(AutoBackups.SamePassphrase, (await Assert.ThrowsAsync<ArgumentException>(() => started.Auto.SetPassphraseAsync(Passphrase, Passphrase))).Message);
        Assert.False((await started.Auto.ConfigAsync()).Key!.Marks);
        await started.Auto.SetPassphraseAsync("another long passphrase", "another long passphrase");
        Assert.True((await started.Auto.ConfigAsync()).Key!.Marks);
        await started.Auto.LookAsync(default);
        Assert.DoesNotContain(started.Board.Items, i => i.Key == AutoBackups.UnmarkedItemKey);
        // A key that marks may be set again with its own passphrase.
        await started.Auto.SetPassphraseAsync("another long passphrase", "another long passphrase");
    }

    [Fact]
    public async Task The_updaters_copies_of_gitberths_data_are_never_saved()
    {
        using var host = new BackupHost();
        host.Engine.AddVolume("gitberth-data-before-1.17.0", "an old gitberth.db and keys");
        host.Engine.Volumes["gitberth-data-before-1.17.0"]["Labels"] = new System.Text.Json.Nodes.JsonObject { [Gitberth.Docker.HostScanHelper.Label] = "update" };
        host.Engine.AddVolume("photos", "an app's");
        var items = await host.Backup().ItemsAsync();
        Assert.DoesNotContain(items, i => i.Id == "volume:gitberth-data-before-1.17.0");
        Assert.Contains(items, i => i.Id == "volume:photos");
    }

    [Fact]
    public async Task A_whole_restore_of_a_marked_backup_puts_its_mark_key_back_so_automatic_backups_go_on()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        var run = await rig.Auto.RunAsync(manual: true, default);
        Assert.True(run.Ok, run.Problem);
        var file = rig.Destination.Files[run.File!];
        var kept = File.ReadAllBytes(rig.Host.Paths.MarkKey);

        // A fresh install, with a key pair of its own already.
        using var host = new BackupHost();
        File.WriteAllBytes(host.Paths.MarkKey, [9, 9, 9]);
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        var check = await restore.CheckAsync(Passphrase);
        Assert.Equal(UploadProblem.None, check.Problem);
        Assert.DoesNotContain(check.Summary!.Warnings, w => w.Kind == RestoreWarningKind.Unmarked);
        Assert.True(check.Everything);
        await restore.StartAsync(Passphrase);
        await restore.PhaseOne;
        Assert.Equal(0, restore.Status()!.Failed);
        var staged = Path.Combine(host.Paths.Staged, BackupPaths.MarkFile);
        Assert.Equal(kept, File.ReadAllBytes(staged));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(staged));

        // At the next start: the restored settings' key pair has its mark key, and the fresh install's is put aside.
        host.CloseDatabase();
        Assert.NotNull(RestoreBoot.SwapStaged(host.Options));
        Assert.Equal(kept, File.ReadAllBytes(host.Paths.MarkKey));
        Assert.Equal([9, 9, 9], File.ReadAllBytes(Path.Combine(host.Paths.Before, BackupPaths.MarkFile)));
        Assert.Null(SealedKeys.ReadMark(Path.Combine(host.Paths.Before, BackupPaths.MarkFile), (await rig.Auto.ConfigAsync()).Key!.Id));
        Assert.Equal(kept[BackupFormat.KeyIdBytes..], SealedKeys.ReadMark(host.Paths.MarkKey, (await rig.Auto.ConfigAsync()).Key!.Id));
    }
}
