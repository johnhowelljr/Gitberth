using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Audit;
using Gitberth.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Gitberth.Security;

/// <summary>A passkey as the account page lists it: never its key.</summary>
public sealed record PasskeyView(int Id, string Name, DateTime CreatedAt, DateTime? LastUsedAt, bool Synced);

/// <summary>A user as WebAuthn's handler sees them: their id (the passkey's user handle), user name and display name.</summary>
public sealed class PasskeyUser(int id, string userName, string displayName)
{
    public int Id { get; } = id;

    public string UserName { get; } = userName;

    public string DisplayName { get; } = displayName;

    internal static PasskeyUser Of(UserView u) => new(u.Id, u.UserName, u.Shown);
}

/// <summary>
/// Passkeys (WebAuthn): a user adds one on their account page, and signs in with it after, without a password and without a
/// second step (the device and its lock, a fingerprint or PIN, are two steps in one). The ceremonies are ASP.NET Core's own
/// (<see cref="PasskeyHandler{TUser}"/>, part of .NET): the challenge, the origin, the relying party (the host the browser sees),
/// the signature and the counter are checked there; Gitberth keeps the public keys (<see cref="UserPasskey"/>) and each
/// ceremony's state for five minutes, in memory. Browsers offer passkeys only on https or localhost: the pages say so
/// elsewhere. Adding and removing one is in the audit log.
/// </summary>
public sealed class Passkeys(IDbContextFactory<GitberthDb> dbFactory, UserAccounts users, IServiceProvider services, AuditLog? audit = null)
{
    /// <summary>How long a ceremony's options stay good.</summary>
    public static readonly TimeSpan CeremonyLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The most passkeys one user keeps.</summary>
    public const int MaxPerUser = 20;

    /// <summary>The longest name of a passkey.</summary>
    public const int MaxName = 40;

    private readonly ConcurrentDictionary<string, (string State, int? UserId, DateTime Until)> _ceremonies = new(StringComparer.Ordinal);

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>The handler's options: the user verified by the device (a fingerprint or PIN), and a passkey the device keeps (to sign in without a name).</summary>
    internal IdentityPasskeyOptions Options { get; } = new()
    {
        UserVerificationRequirement = "required",
        ResidentKeyRequirement = "required",
    };

    private PasskeyHandler<PasskeyUser> Handler()
    {
        var manager = new UserManager<PasskeyUser>(new PasskeyStore(dbFactory, users), Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
            new PasswordHasher<PasskeyUser>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), services,
            NullLogger<UserManager<PasskeyUser>>.Instance);
        return new PasskeyHandler<PasskeyUser>(manager, Microsoft.Extensions.Options.Options.Create(Options));
    }

    // ---- The account page's list ----

    /// <summary>A user's passkeys, oldest first.</summary>
    public async Task<IReadOnlyList<PasskeyView>> ListAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.UserPasskeys.AsNoTracking().Where(k => k.UserId == userId).OrderBy(k => k.Id)
            .Select(k => new PasskeyView(k.Id, k.Name, k.CreatedAt, k.LastUsedAt, k.IsBackedUp)).ToListAsync(ct);
    }

    /// <summary>How many passkeys each user has, for Settings › Users.</summary>
    public async Task<IReadOnlyDictionary<int, int>> CountsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.UserPasskeys.AsNoTracking().GroupBy(k => k.UserId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
    }

    /// <summary>Removes one of the signed-in person's own passkeys: null when it's gone, else why not.</summary>
    public async Task<string?> RemoveAsync(int userId, int passkeyId, Who? by, CancellationToken ct = default)
    {
        if (by?.UserId != userId || !Rights.Allows(by, Act.OwnAccount)) return Rights.Allows(by, Act.OwnAccount) ? "That passkey isn't yours." : Rights.Refusal(by, Act.OwnAccount);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserPasskeys.FirstOrDefaultAsync(k => k.Id == passkeyId && k.UserId == userId, ct);
        if (row is null) return "That passkey isn't there any more.";
        db.UserPasskeys.Remove(row);
        await db.SaveChangesAsync(ct);
        var name = users.Find(userId)?.UserName ?? by.Name;
        audit?.Record(new AuditEntry("auth.passkey.removed", $"Removed {name}'s passkey {row.Name}: it signs no one in from now on.") { Target = name });
        return null;
    }

    // ---- Adding one (the account page) ----

    /// <summary>The options for the browser's navigator.credentials.create(), and the ceremony they're for.</summary>
    public async Task<(string Ceremony, string OptionsJson)> CreationOptionsAsync(UserView user, HttpContext context)
    {
        var result = await Handler().MakeCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = user.Id.ToString(CultureInfo.InvariantCulture), Name = user.UserName, DisplayName = user.Shown,
        }, context);
        return (Hold(result.AttestationState ?? "", user.Id), result.CreationOptionsJson);
    }

    /// <summary>
    /// The browser's new credential, checked against its ceremony (the challenge, the origin, the host): kept with a name. The
    /// passkey, or why not.
    /// </summary>
    public async Task<(PasskeyView? Passkey, string? Error)> AddAsync(UserView user, string? ceremony, string credentialJson, string? name, HttpContext context)
    {
        if (Take(ceremony) is not { } held || held.UserId != user.Id) return (null, "That took too long, or came from another page: add the passkey again.");
        var label = string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim();
        if (label.Length > MaxName || label.Any(char.IsControl)) return (null, $"Keep the passkey's name to {MaxName} characters, on one line.");
        await using (var db = await dbFactory.CreateDbContextAsync(context.RequestAborted))
            if (await db.UserPasskeys.CountAsync(k => k.UserId == user.Id, context.RequestAborted) >= MaxPerUser)
                return (null, $"You have {MaxPerUser} passkeys already: remove one first.");
        PasskeyAttestationResult result;
        try
        {
            result = await Handler().PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = context, CredentialJson = credentialJson, AttestationState = held.State });
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            return (null, "The browser's answer couldn't be read: add the passkey again.");
        }
        if (!result.Succeeded) return (null, $"The passkey wasn't added: {Plain(result.Failure?.Message)}");
        var info = result.Passkey!;
        var id = WebEncoders(info.CredentialId);
        await using (var db = await dbFactory.CreateDbContextAsync(context.RequestAborted))
        {
            if (await db.UserPasskeys.AnyAsync(k => k.CredentialId == id, context.RequestAborted)) return (null, "That passkey was added already.");
            var row = Row(user.Id, info, label, Now());
            db.UserPasskeys.Add(row);
            await db.SaveChangesAsync(context.RequestAborted);
            audit?.Record(new AuditEntry("auth.passkey.added", $"Added a passkey for {user.UserName}: {label}. It signs them in without a password.")
            {
                Actor = AuditActor.User(user.UserName, AuditCircuitHandler.ClientIp(context)), Target = user.UserName,
            });
            return (new PasskeyView(row.Id, row.Name, row.CreatedAt, null, row.IsBackedUp), null);
        }
    }

    // ---- Signing in with one (the sign-in page) ----

    /// <summary>The options for the browser's navigator.credentials.get(): any passkey of Gitberth's the device keeps.</summary>
    public async Task<(string Ceremony, string OptionsJson)> RequestOptionsAsync(HttpContext context)
    {
        var result = await Handler().MakeRequestOptionsAsync(null, context);
        return (Hold(result.AssertionState ?? "", null), result.RequestOptionsJson);
    }

    /// <summary>
    /// The browser's signature, checked against its ceremony and the passkey's public key: the user it signs in (their
    /// passkey's counter and last use noted), or why not.
    /// </summary>
    public async Task<(UserView? User, string? Error)> VerifyAsync(string? ceremony, string credentialJson, HttpContext context)
    {
        if (Take(ceremony) is not { } held || held.UserId is not null) return (null, "That took too long: try the passkey again.");
        PasskeyAssertionResult<PasskeyUser> result;
        try
        {
            result = await Handler().PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = context, CredentialJson = credentialJson, AssertionState = held.State });
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            return (null, "The browser's answer couldn't be read: try the passkey again.");
        }
        if (!result.Succeeded || result.User is null) return (null, $"That passkey didn't sign anyone in: {Plain(result.Failure?.Message)}");
        var user = users.Find(result.User.Id);
        if (user is null) return (null, "That passkey's user isn't here any more.");
        var id = WebEncoders(result.Passkey!.CredentialId);
        var now = Now();
        await using var db = await dbFactory.CreateDbContextAsync(context.RequestAborted);
        await db.UserPasskeys.Where(k => k.CredentialId == id && k.UserId == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(k => k.SignCount, (long)result.Passkey.SignCount)
            .SetProperty(k => k.IsBackedUp, result.Passkey.IsBackedUp)
            .SetProperty(k => k.IsUserVerified, result.Passkey.IsUserVerified)
            .SetProperty(k => k.LastUsedAt, now), context.RequestAborted).InPlainWords();
        return (user, null);
    }

    // A ceremony's state, held under a random id the page sends back; for a user (adding) or for nobody yet (signing in).
    private string Hold(string state, int? userId)
    {
        var now = Now();
        foreach (var (k, c) in _ceremonies)
            if (c.Until <= now) _ceremonies.TryRemove(k, out _);
        var id = WebEncoders(RandomNumberGenerator.GetBytes(24));
        _ceremonies[id] = (state, userId, now + CeremonyLifetime);
        return id;
    }

    // A ceremony's state, once: a second answer to the same options is refused.
    private (string State, int? UserId)? Take(string? ceremony) =>
        ceremony is { Length: > 0 and <= 100 } && _ceremonies.TryRemove(ceremony, out var c) && c.Until > Now() ? (c.State, c.UserId) : null;

    internal static string WebEncoders(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromWeb(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    // The handler's reason, as one plain sentence.
    private static string Plain(string? message) =>
        string.IsNullOrWhiteSpace(message) ? "the browser's answer didn't check out." : message.Trim().TrimEnd('.') + ".";

    internal static UserPasskey Row(int userId, UserPasskeyInfo info, string name, DateTime now) => new()
    {
        UserId = userId, CredentialId = WebEncoders(info.CredentialId), PublicKey = info.PublicKey, SignCount = info.SignCount,
        Transports = info.Transports is { Length: > 0 } t ? string.Join(',', t) : null, Name = name, CreatedAt = now,
        IsUserVerified = info.IsUserVerified, IsBackupEligible = info.IsBackupEligible, IsBackedUp = info.IsBackedUp,
        AttestationObject = info.AttestationObject, ClientDataJson = info.ClientDataJson,
    };

    internal static UserPasskeyInfo Info(UserPasskey k) =>
        new(FromWeb(k.CredentialId), k.PublicKey, new DateTimeOffset(DateTime.SpecifyKind(k.CreatedAt, DateTimeKind.Utc)), (uint)Math.Clamp(k.SignCount, 0, uint.MaxValue),
            k.Transports?.Split(',', StringSplitOptions.RemoveEmptyEntries), k.IsUserVerified, k.IsBackupEligible, k.IsBackedUp, k.AttestationObject, k.ClientDataJson)
        {
            Name = k.Name,
        };
}

/// <summary>
/// The store WebAuthn's handler reads passkeys from: <see cref="UserPasskey"/> rows, by user and by credential. The users
/// themselves are <see cref="UserAccounts"/>' (nothing here makes or changes one).
/// </summary>
internal sealed class PasskeyStore(IDbContextFactory<GitberthDb> dbFactory, UserAccounts users) : IUserPasskeyStore<PasskeyUser>
{
    public Task<string> GetUserIdAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult(user.Id.ToString(CultureInfo.InvariantCulture));

    public Task<string?> GetUserNameAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult<string?>(user.UserName);

    public Task SetUserNameAsync(PasskeyUser user, string? userName, CancellationToken ct) => Task.CompletedTask;

    public Task<string?> GetNormalizedUserNameAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult<string?>(user.UserName.ToUpperInvariant());

    public Task SetNormalizedUserNameAsync(PasskeyUser user, string? normalizedName, CancellationToken ct) => Task.CompletedTask;

    public Task<IdentityResult> CreateAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);

    public Task<IdentityResult> UpdateAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);

    public Task<IdentityResult> DeleteAsync(PasskeyUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);

    public Task<PasskeyUser?> FindByIdAsync(string userId, CancellationToken ct) =>
        Task.FromResult(int.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && users.Find(id) is { } u ? PasskeyUser.Of(u) : null);

    public Task<PasskeyUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) =>
        Task.FromResult(users.FindByName(normalizedUserName) is { } u ? PasskeyUser.Of(u) : null);

    public async Task AddOrUpdatePasskeyAsync(PasskeyUser user, UserPasskeyInfo passkey, CancellationToken ct)
    {
        // Passkeys.AddAsync and VerifyAsync keep the rows themselves (with their names and Gitberth's clock).
        await Task.CompletedTask;
    }

    public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(PasskeyUser user, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.UserPasskeys.AsNoTracking().Where(k => k.UserId == user.Id).ToListAsync(ct);
        return rows.Select(Passkeys.Info).ToList();
    }

    public async Task<PasskeyUser?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken ct)
    {
        var id = Passkeys.WebEncoders(credentialId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var userId = await db.UserPasskeys.AsNoTracking().Where(k => k.CredentialId == id).Select(k => (int?)k.UserId).FirstOrDefaultAsync(ct);
        return userId is { } u && users.Find(u) is { } found ? PasskeyUser.Of(found) : null;
    }

    public async Task<UserPasskeyInfo?> FindPasskeyAsync(PasskeyUser user, byte[] credentialId, CancellationToken ct)
    {
        var id = Passkeys.WebEncoders(credentialId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserPasskeys.AsNoTracking().FirstOrDefaultAsync(k => k.UserId == user.Id && k.CredentialId == id, ct);
        return row is null ? null : Passkeys.Info(row);
    }

    public Task RemovePasskeyAsync(PasskeyUser user, byte[] credentialId, CancellationToken ct) => Task.CompletedTask;

    public void Dispose()
    {
    }
}
