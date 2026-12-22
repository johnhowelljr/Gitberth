using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Databases;

/// <summary>Where a KV token leads: an app's Redis on Gitberth's network, its password, and whether the token only reads.</summary>
public sealed record KvBackend(string Host, int Port, string Password, bool ReadOnly)
{
    /// <summary>The Redis it reaches, without the token's kind: connections to it are shared by both of its tokens.</summary>
    public string Address => $"{Host}:{Port}";
}

/// <summary>
/// The KV stand-in's tokens file (/data/kv/tokens.json, which Gitberth writes and the stand-in reads): for each token, an ID
/// made from it (never the token), the Redis it reaches, whether it only reads, and that Redis's password sealed with a key
/// made from the token (AES-GCM). The file alone opens nothing: only a request that brings the token finds its entry and
/// can unseal the password. The tokens themselves are kept by Gitberth only, as its other secrets are.
/// </summary>
public static class KvTokens
{
    /// <summary>The file's name in its folder.</summary>
    public const string FileName = "tokens.json";

    /// <summary>An entry of the file, as it's read: the password stays sealed until a token opens it.</summary>
    public sealed record Entry(string Host, int Port, bool ReadOnly, byte[] Nonce, byte[] Sealed);

    private static readonly byte[] IdInfo = "gitberth kv token id"u8.ToArray();
    private static readonly byte[] KeyInfo = "gitberth kv password key"u8.ToArray();

    /// <summary>A new token: 44 letters and digits after its kind, safe in a header, a URL and a shell.</summary>
    public static string NewToken(bool readOnly) =>
        (readOnly ? "gbkvro_" : "gbkv_") + RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789", 44);

    /// <summary>The ID a token is found by in the file: 16 bytes made from it, as hex.</summary>
    public static string Id(string token) =>
        Convert.ToHexStringLower(HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(token), 16, info: IdInfo));

    private static byte[] Key(string token) => HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(token), 32, info: KeyInfo);

    /// <summary>The file's bytes for these tokens and where each leads.</summary>
    public static byte[] Write(IEnumerable<(string Token, KvBackend Backend)> entries)
    {
        var list = new JsonArray();
        foreach (var (token, backend) in entries)
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(backend.Password);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(Key(token), 16)) aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(Id(token)));
            list.Add(new JsonObject
            {
                ["id"] = Id(token),
                ["host"] = backend.Host,
                ["port"] = backend.Port,
                ["ro"] = backend.ReadOnly,
                ["nonce"] = Convert.ToBase64String(nonce),
                ["sealed"] = Convert.ToBase64String([.. cipher, .. tag]),
            });
        }
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["v"] = 1, ["tokens"] = list });
    }

    /// <summary>The file's entries by ID; entries it can't read are left out.</summary>
    /// <exception cref="JsonException">It isn't the tokens file's JSON.</exception>
    public static Dictionary<string, Entry> Read(ReadOnlySpan<byte> json)
    {
        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("The tokens file isn't a JSON object.");
        if (root["tokens"] is not JsonArray tokens) return map;
        foreach (var node in tokens.OfType<JsonObject>())
        {
            try
            {
                if (node["id"]?.GetValue<string>() is not { Length: > 0 } id || node["host"]?.GetValue<string>() is not { Length: > 0 } host) continue;
                map[id] = new Entry(host, node["port"]?.GetValue<int>() ?? DatabaseService.RedisPort, node["ro"]?.GetValue<bool>() == true,
                    Convert.FromBase64String(node["nonce"]?.GetValue<string>() ?? ""), Convert.FromBase64String(node["sealed"]?.GetValue<string>() ?? ""));
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                // An entry it can't read leads nowhere.
            }
        }
        return map;
    }

    /// <summary>Where the token leads, its password unsealed; null when the file has no entry for it, or it doesn't open it.</summary>
    public static KvBackend? Open(IReadOnlyDictionary<string, Entry> entries, string token)
    {
        if (token.Length == 0 || !entries.TryGetValue(Id(token), out var entry) || entry.Sealed.Length < 16 || entry.Nonce.Length != 12) return null;
        var cipher = entry.Sealed.AsSpan(0, entry.Sealed.Length - 16);
        var tag = entry.Sealed.AsSpan(entry.Sealed.Length - 16);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(Key(token), 16);
            aes.Decrypt(entry.Nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(Id(token)));
        }
        catch (CryptographicException)
        {
            return null;
        }
        return new KvBackend(entry.Host, entry.Port, Encoding.UTF8.GetString(plain), entry.ReadOnly);
    }
}
