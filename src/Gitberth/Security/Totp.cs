using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Security;

/// <summary>
/// The codes of two-step sign-in, as authenticator apps make them: TOTP (RFC 6238) with HMAC-SHA1, six digits and a new code
/// every 30 seconds, from a key the app read from a QR code (an otpauth:// address, <see cref="Address"/>). The math alone:
/// <see cref="TwoStep"/> keeps the keys and decides what a sign-in takes.
/// </summary>
public static class Totp
{
    /// <summary>The digits of a code.</summary>
    public const int Digits = 6;

    /// <summary>How long one code lasts.</summary>
    public const int StepSeconds = 30;

    /// <summary>The 30-second step a moment falls in: seconds since 1970 over 30.</summary>
    public static long StepOf(DateTime utc) => (long)Math.Floor((utc.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds / StepSeconds);

    /// <summary>The code of <paramref name="step"/> for a key: HOTP (RFC 4226) of the step's counter, with SHA-1 unless told otherwise.</summary>
    public static string Code(ReadOnlySpan<byte> key, long step, int digits = Digits, string hash = "SHA1")
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var mac = hash switch
        {
            "SHA256" => HMACSHA256.HashData(key, counter),
            "SHA512" => HMACSHA512.HashData(key, counter),
            _ => HMACSHA1.HashData(key, counter),
        };
        var offset = mac[^1] & 0x0f;
        var binary = ((mac[offset] & 0x7f) << 24) | (mac[offset + 1] << 16) | (mac[offset + 2] << 8) | mac[offset + 3];
        var modulo = 1;
        for (var i = 0; i < digits; i++) modulo *= 10;
        return (binary % modulo).ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    /// <summary>A code as typed, without spaces: six digits, or null when it isn't one.</summary>
    public static string? Clean(string? code)
    {
        if (code is null) return null;
        var digits = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return digits.Length == Digits && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    /// <summary>
    /// The step a code is right for: now's, or one step either side of it (a phone's clock may be off by some seconds), and
    /// only one after <paramref name="lastStep"/>, so a code that signed in once never signs in again. Null when it isn't
    /// right. Compared in fixed time.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> key, string? code, DateTime now, long lastStep)
    {
        if (Clean(code) is not { } typed) return null;
        var step = StepOf(now);
        long? found = null;
        foreach (var s in (ReadOnlySpan<long>)[step - 1, step, step + 1])
            if (s > lastStep && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, s)), Encoding.ASCII.GetBytes(typed))) found ??= s;
        return found;
    }

    /// <summary>A new key: 20 random bytes (160 bits, as RFC 4226 advises), in base32 as apps take it.</summary>
    public static string NewKey() => Base32(RandomNumberGenerator.GetBytes(20));

    /// <summary>
    /// The address an authenticator app reads from the QR code: otpauth://totp/Issuer:account?secret=…&amp;issuer=…, with the
    /// algorithm, digits and period said outright.
    /// </summary>
    public static string Address(string issuer, string account, string key) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    /// <summary>A key in groups of four, as a person types it into an app.</summary>
    public static string Grouped(string key) => string.Join(' ', key.Chunk(4).Select(c => new string(c)));

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Base32 (RFC 4648) without padding.</summary>
    public static string Base32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>Base32 back to bytes, whatever its case, spaces and padding; null when it isn't base32.</summary>
    public static byte[]? FromBase32(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var raw in text)
        {
            if (char.IsWhiteSpace(raw) || raw == '=') continue;
            var index = Alphabet.IndexOf(char.ToUpperInvariant(raw));
            if (index < 0) return null;
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xff));
                bits -= 8;
            }
        }
        return output.Count == 0 ? null : output.ToArray();
    }
}
