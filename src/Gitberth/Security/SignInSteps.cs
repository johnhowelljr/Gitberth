using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Gitberth.Security;

/// <summary>How a sign-in's first step was made, as the audit log and the pages say it.</summary>
public enum SignInWay
{
    /// <summary>A user name and password.</summary>
    Password,

    /// <summary>A passkey (WebAuthn): two steps in one, the device and its lock.</summary>
    Passkey,

    /// <summary>A linked GitHub account.</summary>
    GitHub,

    /// <summary>A linked Google account.</summary>
    Google,

    /// <summary>A one-time link from Settings › Users (an invitation, a password reset).</summary>
    Link,
}

/// <summary>What a sign-in needs after its first step.</summary>
public enum NextStep
{
    /// <summary>Nothing: it's done.</summary>
    None,

    /// <summary>A code from the authenticator app, or a recovery code.</summary>
    Code,

    /// <summary>Two-step sign-in set up first: an Owner requires it of everyone, and this user has none.</summary>
    Setup,
}

/// <summary>A sign-in waiting for its second step, held for <see cref="SignInSteps.Lifetime"/>.</summary>
public sealed class PendingSignIn(int userId, string userName, string stamp, SignInWay way, string next, NextStep step, DateTime until)
{
    public int UserId { get; } = userId;

    public string UserName { get; } = userName;

    /// <summary>The user's stamp at the first step: a password changed since ends it.</summary>
    public string Stamp { get; } = stamp;

    public SignInWay Way { get; } = way;

    /// <summary>Where the sign-in goes on to (a local address).</summary>
    public string Next { get; } = next;

    public NextStep Step { get; } = step;

    public DateTime Until { get; } = until;

    /// <summary>The key offered to set two-step sign-in up with (<see cref="NextStep.Setup"/>), the same on every try.</summary>
    public TwoStepSetup? Setup { get; init; }

    private int _failures;

    /// <summary>Codes tried so far (each taken before it's checked): the fifth wrong one ends the sign-in, and each counts toward the lock-out, as passwords do.</summary>
    public int Failures
    {
        get => Volatile.Read(ref _failures);
        set => Volatile.Write(ref _failures, value);
    }

    /// <summary>
    /// Takes one of the sign-in's tries before a code is checked, in one step: false when it has had its
    /// <see cref="SignInSteps.MaxFailures"/> (nothing is counted then).
    /// </summary>
    public bool TakeTry()
    {
        while (true)
        {
            var tried = Volatile.Read(ref _failures);
            if (tried >= SignInSteps.MaxFailures) return false;
            if (Interlocked.CompareExchange(ref _failures, tried + 1, tried) == tried) return true;
        }
    }

    /// <summary>One code of this sign-in is checked at a time (<see cref="AdminAuthService.CodeStepAsync"/>).</summary>
    internal SemaphoreSlim Checking { get; } = new(1, 1);
}

/// <summary>
/// Sign-ins between their two steps: the password (or Google, GitHub, a one-time link) was right, and a code from the app is
/// still wanted, or two-step sign-in set up first. Each is held in memory for ten minutes under a random token that only its
/// browser holds, in an HTTP-only cookie of its own (<see cref="CookieName"/>); the sign-in page reads it and asks for the
/// rest. Nothing of it is a sign-in: no page of Gitberth's opens until the second step is done.
/// </summary>
public sealed class SignInSteps
{
    /// <summary>The cookie a pending sign-in's token is kept in.</summary>
    public const string CookieName = "gitberth.step";

    /// <summary>How long the second step may take.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>Wrong codes that end a pending sign-in.</summary>
    public const int MaxFailures = 5;

    private readonly ConcurrentDictionary<string, PendingSignIn> _pending = new(StringComparer.Ordinal);

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>Holds a sign-in until its second step; the token goes to its browser's cookie.</summary>
    public string Start(UserView user, SignInWay way, string next, NextStep step, TwoStepSetup? setup = null)
    {
        var now = Now();
        foreach (var (k, p) in _pending)
            if (p.Until <= now) _pending.TryRemove(k, out _);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _pending[Hash(token)] = new PendingSignIn(user.Id, user.UserName, user.Stamp, way, next, step, now + Lifetime) { Setup = setup };
        return token;
    }

    /// <summary>The sign-in a token holds; null when it's unknown, ended or too old.</summary>
    public PendingSignIn? Find(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        return _pending.TryGetValue(Hash(token), out var p) && p.Until > Now() ? p : null;
    }

    /// <summary>Ends a pending sign-in: done, given up, or too many wrong codes.</summary>
    public void End(string? token)
    {
        if (!string.IsNullOrEmpty(token)) _pending.TryRemove(Hash(token), out _);
    }

    /// <summary>Every pending sign-in of a user ends (their two-step sign-in was reset, their password changed).</summary>
    public void EndAll(int userId)
    {
        foreach (var (k, p) in _pending)
            if (p.UserId == userId) _pending.TryRemove(k, out _);
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The browser's token, from its cookie.</summary>
    public static string? TokenOf(HttpContext context) => context.Request.Cookies[CookieName];

    /// <summary>Gives the browser a pending sign-in's token: HTTP-only, for the sign-in page, and gone with the browser.</summary>
    public static void Give(HttpContext context, string token) =>
        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, Path = "/login", MaxAge = Lifetime, IsEssential = true,
        });

    /// <summary>Takes the token back from the browser.</summary>
    public static void Forget(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/login", Secure = context.Request.IsHttps, HttpOnly = true, SameSite = SameSiteMode.Lax });
}
