using System.Security.Cryptography;
using System.Text;
using Gitberth.Data;
using Gitberth.Services;

namespace Gitberth.Protection;

/// <summary>
/// Gitberth's own key for password protection (<see cref="SettingKeys.ProtectionKey"/>, 32 random bytes, made the first
/// time it's needed and kept with the other secrets): the visitors' cookies are signed with one key taken from it, and the
/// edge proves its checks are its own with another (<see cref="EdgeKeyAsync"/>), which only the edge's configuration has.
/// </summary>
public sealed class ProtectionKeys(SettingsService settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _master;

    /// <summary>The key the cookies are signed with.</summary>
    public async Task<byte[]> CookieKeyAsync(CancellationToken ct = default) => HMACSHA256.HashData(await MasterAsync(ct), Encoding.ASCII.GetBytes("cookies"));

    /// <summary>
    /// The key a guard's cookies (and its uptime check's pass) are signed with: a fork's preview's guards have one of their
    /// own (<see cref="ProtectionCookie.ForkGuard"/>), every other guard the one above.
    /// </summary>
    public async Task<byte[]> CookieKeyAsync(string guard, CancellationToken ct = default) =>
        ProtectionCookie.ParseGuard(guard) is { Kind: GuardKind.Fork }
            ? HMACSHA256.HashData(await MasterAsync(ct), Encoding.ASCII.GetBytes("cookies|forks"))
            : await CookieKeyAsync(ct);

    /// <summary>
    /// What the edge sends with each request to Gitberth's protection (X-Gitberth-Edge): a request without it is refused, so
    /// nobody else can ask Gitberth to check a password with an address of their choosing.
    /// </summary>
    public async Task<string> EdgeKeyAsync(CancellationToken ct = default) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(await MasterAsync(ct), Encoding.ASCII.GetBytes("edge")))[..40];

    private async Task<byte[]> MasterAsync(CancellationToken ct)
    {
        if (_master is { } known) return known;
        await _gate.WaitAsync(ct);
        try
        {
            if (_master is { } again) return again;
            byte[]? master = null;
            if (await settings.GetSecretAsync(SettingKeys.ProtectionKey, ct) is { Length: > 0 } saved)
            {
                try
                {
                    master = Convert.FromBase64String(saved);
                }
                catch (FormatException)
                {
                }
            }
            if (master is not { Length: 32 })
            {
                master = RandomNumberGenerator.GetBytes(32);
                await settings.SetSecretAsync(SettingKeys.ProtectionKey, Convert.ToBase64String(master), ct);
            }
            return _master = master;
        }
        finally
        {
            _gate.Release();
        }
    }
}
