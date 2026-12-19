using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Backup;

/// <summary>
/// The key pair automatic backups are sealed to, as Gitberth keeps it (Settings, in clear: none of it opens a file, and
/// none of it makes one that opens): its ID, its public key, and its private key sealed with the owner's passphrase
/// (PBKDF2 of this salt and iterations, then AES-256-GCM), with its mark key since 2026-12-17. Gitberth never has the
/// passphrase after the pair is made, so it can make a file but never open one.
/// </summary>
/// <param name="Id">The pair's ID in hex: the first <see cref="BackupFormat.KeyIdBytes"/> bytes of SHA-256 of its public key.</param>
/// <param name="PublicKey">Its public key (SubjectPublicKeyInfo, P-256), base64.</param>
/// <param name="SealedPrivateKey">
/// Its private key (PKCS #8) sealed with the passphrase (nonce, ciphertext and tag, base64); for a pair that marks,
/// <see cref="SealedKeys.NotHere"/>, which an older Gitberth can't read, so its runs fail where they'd have written files
/// no Gitberth restores (its sealed keys are in <paramref name="SealedWithMark"/>).
/// </param>
/// <param name="Salt">PBKDF2's salt for the passphrase, base64.</param>
/// <param name="Marks">
/// Its files are format 3, their chunks keyed with its mark key too, which Gitberth keeps in a file of its own beside its
/// data, never in Settings or a backup: the public key alone no longer makes a file that opens. A pair from before has none.
/// </param>
/// <param name="SealedWithMark">A pair that marks: its private key and mark key, sealed with the passphrase, base64.</param>
public sealed record SealedKeyPair(string Id, string PublicKey, string SealedPrivateKey, string Salt, int Iterations, DateTime MadeAt, bool Marks = false,
    string? SealedWithMark = null)
{
    /// <summary>The ID as the owner sees it next to each file: its first 8 hex digits.</summary>
    public string ShortId => SealedKeys.ShortId(Convert.FromHexString(Id));

    /// <summary>What the passphrase unseals, as each file's header carries it: the private key, and the mark key with it.</summary>
    internal string Sealed => Marks && SealedWithMark is { Length: > 0 } both ? both : SealedPrivateKey;

    /// <summary>The mark key of a pair just made, until it's kept in its file: never saved with the pair.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? Mark { get; init; }
}

/// <summary>
/// Format 2's keys (<see cref="BackupFormat"/>): a key pair made once from the owner's passphrase, and each file's own
/// random key, wrapped for that pair with ECDH-ES (a new ephemeral key per file) and HKDF-SHA256. Opening a file takes its
/// passphrase: it unseals the private key, which unwraps the file's key.
/// </summary>
public static class SealedKeys
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    // What the sealed private key and a file's wrapped key are bound to, besides their key pair or header. A pair that marks
    // seals its private key with its mark key, under v2.
    private static readonly byte[] SealedFor = Encoding.ASCII.GetBytes("gitberth sealed backup key v1");
    private static readonly byte[] SealedWithMark = Encoding.ASCII.GetBytes("gitberth sealed backup key v2");
    private static readonly byte[] WrapInfo = Encoding.ASCII.GetBytes("gitberth backup file key v2");
    private static readonly byte[] MarkInfo = Encoding.ASCII.GetBytes("gitberth backup file key v3");

    /// <summary>A mark key's length: 32 random bytes.</summary>
    public const int MarkBytes = 32;

    /// <summary>A marking pair's SealedPrivateKey: not base64, so an older Gitberth fails to read it, and says so.</summary>
    public const string NotHere = "(sealed with its mark: this Gitberth is older than the key)";

    /// <summary>What a pair that marks says of a file sealed to it without its mark: someone else made it.</summary>
    public const string Unmarked =
        "This file opens with your passphrase, but Gitberth didn't make it: the automatic backups it makes with this key are marked, and this one isn't. Someone with a copy of Gitberth's settings made it, so it isn't restored.";

    /// <summary>"3f9c2ab1": a key pair's ID as the owner sees it.</summary>
    public static string ShortId(ReadOnlySpan<byte> id) => Convert.ToHexStringLower(id)[..Math.Min(8, id.Length * 2)];

    /// <summary>
    /// A new key pair for <paramref name="passphrase"/> (12 characters at least): the private key sealed with it, never
    /// kept in clear. Takes a moment on purpose (PBKDF2).
    /// </summary>
    /// <exception cref="ArgumentException">The passphrase is too short.</exception>
    public static SealedKeyPair Make(string passphrase, int iterations = BackupFormat.DefaultIterations, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < BackupFormat.MinPassphrase)
            throw new ArgumentException($"The passphrase needs {BackupFormat.MinPassphrase} characters at least.", nameof(passphrase));
        using var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = pair.ExportSubjectPublicKeyInfo();
        var id = IdOf(publicKey);
        var salt = RandomNumberGenerator.GetBytes(BackupFormat.SaltBytes);
        var secret = pair.ExportPkcs8PrivateKey();
        var mark = RandomNumberGenerator.GetBytes(MarkBytes);
        // The private key and the mark key, sealed together: [u16 private key's length][private key][mark key].
        var both = new byte[2 + secret.Length + MarkBytes];
        BinaryPrimitives.WriteUInt16BigEndian(both, (ushort)secret.Length);
        secret.CopyTo(both, 2);
        mark.CopyTo(both, 2 + secret.Length);
        var kek = BackupFormat.DeriveKey(passphrase, salt, iterations);
        try
        {
            return new SealedKeyPair(Convert.ToHexStringLower(id), Convert.ToBase64String(publicKey), NotHere,
                Convert.ToBase64String(salt), iterations, now ?? DateTime.UtcNow, Marks: true, SealedWithMark: Convert.ToBase64String(Seal(kek, both, BoundWithMark(id)))) { Mark = mark };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(both);
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>Whether the passphrase opens the pair (the private key unseals): to check it before something relies on it.</summary>
    public static bool Opens(SealedKeyPair pair, string passphrase)
    {
        try
        {
            var (secret, mark) = Unseal(Convert.FromBase64String(pair.Sealed), Convert.FromBase64String(pair.Salt), pair.Iterations,
                Convert.FromHexString(pair.Id), passphrase);
            CryptographicOperations.ZeroMemory(secret);
            if (mark is not null) CryptographicOperations.ZeroMemory(mark);
            return true;
        }
        catch (BackupFileException)
        {
            return false;
        }
    }

    /// <summary>
    /// A new file's header and its chunks' key: a random key, wrapped for the pair (no passphrase needed); for a pair that
    /// marks, format 3, its chunks keyed with <paramref name="mark"/> too.
    /// </summary>
    internal static (BackupHeader Header, byte[] Key) NewFile(SealedKeyPair pair, byte[]? mark, int chunkSize)
    {
        if (pair.Marks && mark is not { Length: MarkBytes })
            throw new InvalidOperationException("The mark key of automatic backups is missing (Gitberth keeps it beside its data, never in a backup): set the passphrase for automatic backups again.");
        var id = Convert.FromHexString(pair.Id);
        var recipient = Convert.FromBase64String(pair.PublicKey);
        if (!IdOf(recipient).AsSpan().SequenceEqual(id)) throw new CryptographicException("The key pair's ID isn't its public key's.");
        var fileKey = RandomNumberGenerator.GetBytes(BackupFormat.KeyBytes);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephemeralPublic = ephemeral.ExportSubjectPublicKeyInfo();
        using var them = ECDiffieHellman.Create();
        them.ImportSubjectPublicKeyInfo(recipient, out _);
        var shared = ephemeral.DeriveRawSecretAgreement(them.PublicKey);
        var draft = new BackupHeader
        {
            Version = pair.Marks ? BackupFormat.Marked : BackupFormat.Sealed,
            Iterations = pair.Iterations,
            Salt = Convert.FromBase64String(pair.Salt),
            ChunkSize = chunkSize,
            NoncePrefix = RandomNumberGenerator.GetBytes(BackupFormat.NoncePrefixBytes),
            KeyId = id,
            SealedPrivateKey = Convert.FromBase64String(pair.Sealed),
            EphemeralPublicKey = ephemeralPublic,
            WrappedKey = [],
        };
        var wrapKey = WrapKey(shared, ephemeralPublic, recipient);
        try
        {
            var header = new BackupHeader
            {
                Version = draft.Version, Iterations = draft.Iterations, Salt = draft.Salt, ChunkSize = draft.ChunkSize, NoncePrefix = draft.NoncePrefix,
                KeyId = draft.KeyId, SealedPrivateKey = draft.SealedPrivateKey, EphemeralPublicKey = draft.EphemeralPublicKey,
                // Bound to the header's fixed part: its chunk size, nonce prefix, salt and key ID can't be swapped.
                WrappedKey = Seal(wrapKey, fileKey, draft.FixedBytes()),
            };
            return (header, pair.Marks ? Marked(fileKey, mark!, header) : fileKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    /// <summary>
    /// A format 2 or 3 file's key from its passphrase, and a format 3 file's mark key (the caller zeroes both). A passphrase
    /// that doesn't unseal the private key is WrongPassphrase; a header whose parts don't belong together (a changed byte)
    /// is Damaged; a format 2 file sealed to a pair that marks is Forged.
    /// </summary>
    internal static (byte[] Key, byte[]? Mark) FileKey(BackupHeader header, string passphrase)
    {
        if (!BackupFormat.IsSealed(header.Version) || header.KeyId is not { } id || header.SealedPrivateKey is not { } sealedKey
            || header.EphemeralPublicKey is not { } ephemeralPublic || header.WrappedKey is not { } wrapped)
            throw BackupReader.Damaged();
        var (secret, mark) = Unseal(sealedKey, header.Salt, header.Iterations, id, passphrase);
        try
        {
            // A pair that marks makes format 3 alone: one of its files that isn't is someone else's, made with its public key.
            if (mark is not null && header.Version != BackupFormat.Marked) throw new BackupFileException(UploadProblem.Forged, Unmarked);
            if (mark is null && header.Version == BackupFormat.Marked) throw BackupReader.Damaged();
            using var mine = ECDiffieHellman.Create();
            byte[] recipient;
            try
            {
                mine.ImportPkcs8PrivateKey(secret, out _);
                recipient = mine.ExportSubjectPublicKeyInfo();
            }
            catch (CryptographicException)
            {
                throw BackupReader.Damaged();
            }
            if (!IdOf(recipient).AsSpan().SequenceEqual(id)) throw BackupReader.Damaged();
            using var them = ECDiffieHellman.Create();
            try
            {
                them.ImportSubjectPublicKeyInfo(ephemeralPublic, out _);
            }
            catch (CryptographicException)
            {
                throw BackupReader.Damaged();
            }
            var shared = mine.DeriveRawSecretAgreement(them.PublicKey);
            var wrapKey = WrapKey(shared, ephemeralPublic, recipient);
            try
            {
                var fileKey = Open(wrapKey, wrapped, header.FixedBytes()) ?? throw BackupReader.Damaged();
                if (mark is null) return (fileKey, null);
                // A chunk made without the mark key doesn't open under this: someone else's file is damaged from its first.
                var key = Marked(fileKey, mark, header);
                CryptographicOperations.ZeroMemory(fileKey);
                return (key, mark.ToArray());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(shared);
                CryptographicOperations.ZeroMemory(wrapKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (mark is not null) CryptographicOperations.ZeroMemory(mark);
        }
    }

    /// <summary>
    /// Keeps a pair's mark key in its file (<see cref="BackupPaths.MarkKey"/>): the pair's ID, then the mark key; written
    /// whole (beside it, then moved), and readable by its owner alone.
    /// </summary>
    internal static void WriteMark(string path, string pairId, byte[] mark)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        File.Delete(part);
        var write = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) write.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(part, write))
        {
            file.Write(Convert.FromHexString(pairId));
            file.Write(mark);
        }
        File.Move(part, path, overwrite: true);
    }

    /// <summary>
    /// The pair's mark key from its file; null when the file is missing, or holds another pair's (Gitberth's settings came
    /// back from a backup with an older pair, say): its files are then never made with a mark key that isn't theirs.
    /// </summary>
    internal static byte[]? ReadMark(string path, string pairId)
    {
        var id = Convert.FromHexString(pairId);
        var content = new byte[id.Length + MarkBytes];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read);
            if (file.Length != content.Length) return null;
            file.ReadExactly(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var mark = content.AsSpan(0, id.Length).SequenceEqual(id) ? content[id.Length..] : null;
        CryptographicOperations.ZeroMemory(content);
        return mark;
    }

    // A format 3 file's chunks' key: HKDF of its random key, salted with the pair's mark key, bound to its header's fixed part.
    private static byte[] Marked(byte[] fileKey, byte[] mark, BackupHeader header) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, BackupFormat.KeyBytes, mark, [.. MarkInfo, .. header.FixedBytes()]);

    // The private key, and the mark key of a pair that marks (null for one from before), as the passphrase unseals them.
    private static (byte[] Secret, byte[]? Mark) Unseal(byte[] sealedKey, byte[] salt, int iterations, byte[] id, string passphrase)
    {
        var kek = BackupFormat.DeriveKey(passphrase, salt, iterations);
        try
        {
            if (Open(kek, sealedKey, BoundWithMark(id)) is { } both)
            {
                try
                {
                    var length = both.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(both) : -1;
                    if (length < 1 || both.Length != 2 + length + MarkBytes) throw BackupReader.Damaged();
                    return (both[2..(2 + length)], both[(2 + length)..]);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(both);
                }
            }
            return (Open(kek, sealedKey, Bound(id)) ?? throw new BackupFileException(UploadProblem.WrongPassphrase, BackupReader.WrongPassphraseMessage), null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static byte[] IdOf(byte[] publicKey) => SHA256.HashData(publicKey)[..BackupFormat.KeyIdBytes];

    private static byte[] Bound(byte[] id) => [.. SealedFor, .. id];

    private static byte[] BoundWithMark(byte[] id) => [.. SealedWithMark, .. id];

    // HKDF-SHA256 of the ECDH secret, salted with both public keys: the wrapping key for one file.
    private static byte[] WrapKey(byte[] shared, byte[] ephemeralPublic, byte[] recipient) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, BackupFormat.KeyBytes, [.. ephemeralPublic, .. recipient], WrapInfo);

    // AES-256-GCM: nonce, ciphertext, tag.
    private static byte[] Seal(byte[] key, byte[] plain, byte[] aad)
    {
        var output = new byte[NonceBytes + plain.Length + TagBytes];
        RandomNumberGenerator.Fill(output.AsSpan(0, NonceBytes));
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(output.AsSpan(0, NonceBytes), plain, output.AsSpan(NonceBytes, plain.Length), output.AsSpan(NonceBytes + plain.Length), aad);
        return output;
    }

    // Null when the tag doesn't match: the wrong key, or a changed byte.
    private static byte[]? Open(byte[] key, byte[] sealedBytes, byte[] aad)
    {
        if (sealedBytes.Length < NonceBytes + TagBytes) return null;
        var length = sealedBytes.Length - NonceBytes - TagBytes;
        var plain = new byte[length];
        using var aes = new AesGcm(key, TagBytes);
        try
        {
            aes.Decrypt(sealedBytes.AsSpan(0, NonceBytes), sealedBytes.AsSpan(NonceBytes, length), sealedBytes.AsSpan(NonceBytes + length), plain, aad);
            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plain);
            return null;
        }
    }
}
