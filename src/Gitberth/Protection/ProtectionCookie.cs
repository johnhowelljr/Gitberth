using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Protection;

/// <summary>
/// The cookie a visitor gets once they're past an app's (or a site's) password: on the app's own host, HttpOnly, Secure
/// when the visit is https, SameSite=Lax (None when a script asked for it with x-vercel-set-bypass-cookie: samesitenone).
/// Its value says what it lets in, under which password version and until when, signed with Gitberth's own key
/// (HMAC-SHA256): v1.&lt;guard&gt;.&lt;version&gt;.&lt;expires&gt;.&lt;signature&gt;. The signature covers the host it was
/// given on too, so the cookie lets nobody in anywhere else (one a preview's code saw doesn't open production: the security
/// review of 2026-12-21). A new password (its version goes up) makes every cookie from before stop working; so does the end
/// of its time. Nothing else about the visitor is in it.
/// </summary>
public static class ProtectionCookie
{
    /// <summary>The cookie's name.</summary>
    public const string Name = "_gitberth_protection";

    private const string Format = "v1";

    /// <summary>
    /// A cookie's value for this guard (a12 for app 12's password, s5 for site 5's, f17 for fork preview 17's), password
    /// version and end, on this host; one a share link gave names the link too (a12-l7), so revoking the link ends it. Only
    /// the signature can't be made without the key.
    /// </summary>
    public static string Make(byte[] key, string guard, int version, DateTimeOffset expires, string host, int? link = null)
    {
        var body = Body(Holder(guard, link), version, expires.ToUnixTimeSeconds());
        return body + "." + Signature(key, body, host);
    }

    /// <summary>
    /// Whether a cookie's value lets a visitor past this guard on this host now: made for it there, under its current
    /// password version, not past its end, and signed with the key (compared in constant time). Anything else, or nothing,
    /// doesn't. <paramref name="link"/> is the share link it came from, when it came from one: that link must still be alive too.
    /// </summary>
    public static bool Verify(byte[] key, string? value, string guard, int version, DateTimeOffset now, string? host, out int? link)
    {
        link = null;
        if (string.IsNullOrEmpty(value) || value.Length > 256 || string.IsNullOrEmpty(host)) return false;
        var parts = value.Split('.');
        if (parts.Length != 5 || parts[0] != Format) return false;
        int? from = null;
        if (parts[1] != guard)
        {
            var prefix = guard + "-l";
            if (!parts[1].StartsWith(prefix, StringComparison.Ordinal) || parts[1].Length == prefix.Length || parts[1][prefix.Length] == '0'
                || !int.TryParse(parts[1][prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return false;
            from = id;
        }
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v != version) return false;
        if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expires) || expires <= now.ToUnixTimeSeconds()) return false;
        var expected = Encoding.ASCII.GetBytes(Signature(key, Body(parts[1], version, expires), host));
        var given = Encoding.ASCII.GetBytes(parts[4]);
        if (!CryptographicOperations.FixedTimeEquals(expected, given)) return false;
        link = from;
        return true;
    }

    private static string Holder(string guard, int? link) => link is int l ? $"{guard}-l{l.ToString(CultureInfo.InvariantCulture)}" : guard;

    /// <summary>The Set-Cookie header's value for a cookie that ends at <paramref name="expires"/>.</summary>
    /// <param name="secure">The visit is https: the cookie is only ever sent over https.</param>
    /// <param name="sameSiteNone">For a page in another site's frame (x-vercel-set-bypass-cookie: samesitenone): SameSite=None, which needs Secure.</param>
    public static string Header(string value, DateTimeOffset expires, DateTimeOffset now, bool secure, bool sameSiteNone = false)
    {
        var maxAge = Math.Max(0, (long)(expires - now).TotalSeconds);
        var sb = new StringBuilder();
        sb.Append(Name).Append('=').Append(value).Append("; Path=/; Max-Age=").Append(maxAge.ToString(CultureInfo.InvariantCulture))
            .Append("; Expires=").Append(expires.UtcDateTime.ToString("R", CultureInfo.InvariantCulture)).Append("; HttpOnly");
        sb.Append(sameSiteNone ? "; SameSite=None; Secure" : "; SameSite=Lax" + (secure ? "; Secure" : ""));
        return sb.ToString();
    }

    /// <summary>The guard's name for an app's password (a12) and a site's (s5): in a cookie, and in the edge's configuration.</summary>
    public static string AppGuard(int appId) => "a" + appId.ToString(CultureInfo.InvariantCulture);

    public static string SiteGuard(int siteId) => "s" + siteId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The guard of a pull request from a fork's preview (f17 for preview 17): its app's password, but a guard of its own,
    /// so nothing given there (a cookie, the uptime check's pass) opens the app's other addresses, and the app's bypass
    /// secret doesn't open it (a fork's code could send the secret on).
    /// </summary>
    public static string ForkGuard(int previewId) => "f" + previewId.ToString(CultureInfo.InvariantCulture);

    /// <summary>What a guard names: an app's, a site's or a fork's preview's ID; null for anything that isn't one.</summary>
    public static (GuardKind Kind, int Id)? ParseGuard(string? guard)
    {
        if (guard is not { Length: >= 2 and <= 12 }) return null;
        GuardKind? kind = guard[0] switch { 'a' => GuardKind.App, 's' => GuardKind.Site, 'f' => GuardKind.Fork, _ => null };
        if (kind is null) return null;
        var digits = guard[1..];
        if (digits[0] == '0' || !digits.All(char.IsAsciiDigit) || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return null;
        return (kind.Value, id);
    }

    /// <summary>A host as the edge sends it ($host): lower case, without a dot at the end.</summary>
    public static string HostOf(string? host) => (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    private static string Body(string guard, int version, long expires) =>
        $"{Format}.{guard}.{version.ToString(CultureInfo.InvariantCulture)}.{expires.ToString(CultureInfo.InvariantCulture)}";

    private static string Signature(byte[] key, string body, string? host) =>
        Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("gitberth-protection|" + body + "|" + HostOf(host)))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>What a guard is for: an app's password, a site of files' password, or a pull request from a fork's preview.</summary>
public enum GuardKind { App, Site, Fork }

/// <summary>
/// Password tries, counted per address (the visitor's, as Cloudflare saw it; an IPv6 address by its /64, which one visitor
/// usually has whole): <see cref="Tries"/> in <see cref="Window"/> and that address gets no more tries until the window is
/// over, whichever app or site it tries. A try is counted as it's taken, before the password is checked, so many sent at
/// once get no more than that; the right password takes its try back. Each guard also takes no more than
/// <see cref="GuardTries"/> tries a minute from every address together (the security review of 2026-12-21).
/// </summary>
public sealed class ProtectionThrottle(TimeProvider? time = null)
{
    /// <summary>Password tries an address may take in a window.</summary>
    public const int Tries = 10;

    /// <summary>How long the count lasts, from the first try.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>Password tries one guard takes a minute, from every address together.</summary>
    public const int GuardTries = 30;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (int Tries, DateTime Since)> _tries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Tries, DateTime Since)> _guards = new(StringComparer.Ordinal);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// What an address is counted as: an IPv6 address by its first 64 bits (2001:db8:1:2::/64), an IPv4 address written
    /// as IPv6 (::ffff:198.51.100.7) as itself, anything else as it is.
    /// </summary>
    public static string KeyOf(string address)
    {
        if (!System.Net.IPAddress.TryParse(address.Trim().Trim('[', ']'), out var ip)) return address;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// Takes a try for the address, before its password is checked: null when it may try (the try is counted now), else
    /// how long it must wait.
    /// </summary>
    public TimeSpan? Take(string address)
    {
        var key = KeyOf(address);
        lock (_tries)
        {
            var now = Now;
            // A long list of addresses from long ago goes: only the current windows matter.
            if (_tries.Count > 10_000)
                foreach (var old in _tries.Where(w => w.Value.Since + Window <= now).Select(w => w.Key).ToList()) _tries.Remove(old);
            if (_tries.TryGetValue(key, out var s) && s.Since + Window > now)
            {
                if (s.Tries >= Tries) return s.Since + Window - now;
                _tries[key] = (s.Tries + 1, s.Since);
            }
            else
            {
                _tries[key] = (1, now);
            }
            return null;
        }
    }

    /// <summary>A try that doesn't count after all: the right password, or one that was never checked.</summary>
    public void Undo(string address)
    {
        var key = KeyOf(address);
        lock (_tries)
        {
            if (!_tries.TryGetValue(key, out var s)) return;
            if (s.Tries <= 1) _tries.Remove(key);
            else _tries[key] = (s.Tries - 1, s.Since);
        }
    }

    /// <summary>How long the address must wait before it may try again; null when it may now.</summary>
    public TimeSpan? Wait(string address)
    {
        var key = KeyOf(address);
        lock (_tries)
        {
            if (!_tries.TryGetValue(key, out var s)) return null;
            var left = s.Since + Window - Now;
            if (left <= TimeSpan.Zero)
            {
                _tries.Remove(key);
                return null;
            }
            return s.Tries >= Tries ? left : null;
        }
    }

    /// <summary>Takes one of the guard's tries this minute: null when it has one, else how long until it has.</summary>
    public TimeSpan? TakeGuard(string guard)
    {
        lock (_guards)
        {
            var now = Now;
            if (_guards.Count > 2000)
                foreach (var old in _guards.Where(g => g.Value.Since + TimeSpan.FromMinutes(1) <= now).Select(g => g.Key).ToList()) _guards.Remove(old);
            if (_guards.TryGetValue(guard, out var s) && s.Since + TimeSpan.FromMinutes(1) > now)
            {
                if (s.Tries >= GuardTries) return s.Since + TimeSpan.FromMinutes(1) - now;
                _guards[guard] = (s.Tries + 1, s.Since);
            }
            else
            {
                _guards[guard] = (1, now);
            }
            return null;
        }
    }
}
