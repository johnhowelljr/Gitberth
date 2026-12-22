using System.Security.Cryptography;
using System.Text;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Net.Codecrete.QrCodeGenerator;

namespace Gitberth.Security;

/// <summary>A key to set two-step sign-in up with, before it's confirmed: its QR code's address and the key to type instead.</summary>
/// <param name="Key">The key in base32, as an app takes it.</param>
/// <param name="Address">The otpauth:// address the QR code holds.</param>
public sealed record TwoStepSetup(string Key, string Address)
{
    /// <summary>The QR code as an SVG drawing (<see cref="TwoStep.QrSvg"/>).</summary>
    public string Svg => TwoStep.QrSvg(Address);
}

/// <summary>What a code at sign-in was: right or not, and whether it was one of the recovery codes (how many are left then).</summary>
public sealed record TwoStepCheck(bool Ok, bool Recovery = false, int RecoveryLeft = 0, string? Error = null);

/// <summary>
/// Two-step sign-in: after the password (or Google or GitHub), a six-digit code from an authenticator app (<see cref="Totp"/>),
/// whose key is kept encrypted. Turned on with a QR code and a first code; then ten recovery codes, shown once and kept as
/// SHA-256 hashes, each of which signs in once in place of a code. A code that signed in once never signs in again. An Owner
/// can require it of everyone (<see cref="RequiredAsync"/>): whoever has none sets it up at their next sign-in. A lost phone:
/// a recovery code, an Owner or Admin's reset (<see cref="ResetAsync"/>), or the command line's
/// <c>--reset-password &lt;user&gt; --two-step-off</c>. Every change is in the audit log.
/// </summary>
public sealed class TwoStep(IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector, SettingsService settings, UserAccounts users, AuditLog? audit = null)
{
    /// <summary>How many recovery codes a user gets at a time.</summary>
    public const int RecoveryCount = 10;

    /// <summary>The name authenticator apps list the key under (with the user name).</summary>
    public const string Issuer = "Gitberth";

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    // ---- Required of everyone ----

    /// <summary>Whether everyone signs in in two steps (an Owner's choice in Settings › Sign-in).</summary>
    public async Task<bool> RequiredAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.TwoStepRequired, ct) == "true";

    /// <summary>Requires two steps of everyone, or no longer: an Owner's alone. Null when it's done, else why not.</summary>
    public async Task<string?> SetRequiredAsync(bool on, Who? by, CancellationToken ct = default)
    {
        if (!Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        if (await RequiredAsync(ct) == on) return null;
        await settings.SetAsync(SettingKeys.TwoStepRequired, on ? "true" : null, ct);
        audit?.Record(new AuditEntry("auth.twostep.required", on
            ? "Required two-step sign-in of everyone: whoever hasn't set it up does so at their next sign-in."
            : "Stopped requiring two-step sign-in of everyone: each person chooses on their account page.")
        {
            Target = "everyone", Changes = [new AuditChange("Two-step sign-in required", on ? "No" : "Yes", on ? "Yes" : "No")],
        });
        return null;
    }

    // ---- Setting it up ----

    /// <summary>A new key for <paramref name="userName"/>, with its QR code's address. Nothing is kept until it's confirmed.</summary>
    public static TwoStepSetup NewSetup(string userName)
    {
        var key = Totp.NewKey();
        return new TwoStepSetup(key, Totp.Address(Issuer, userName, key));
    }

    /// <summary>
    /// Turns two-step sign-in on with a key and the first code the app shows for it, which proves the app holds the key:
    /// the key is kept encrypted, and ten new recovery codes are made, returned this once. Or why not.
    /// </summary>
    public async Task<(IReadOnlyList<string>? Codes, string? Error)> TurnOnAsync(int userId, string key, string? code, string? from, CancellationToken ct = default)
    {
        var bytes = Totp.FromBase32(key);
        if (bytes is null) return (null, "That key isn't one Gitberth made: start again.");
        if (Totp.Clean(code) is null) return (null, $"Type the {Totp.Digits}-digit code your app shows for Gitberth.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return (null, "There's no such user any more.");
        if (row.TwoStepSince is not null) return (null, "Two-step sign-in is on already.");
        if (Totp.Match(bytes, code, Now(), 0) is not { } step)
            return (null, "That code isn't right for this key. Check that your phone's clock is set automatically, and type the code it shows now.");
        row.TwoStepSecret = protector.Protect(key);
        row.TwoStepSince = Now();
        row.TwoStepLastStep = step;
        var codes = Replace(db, userId);
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.twostep.on", $"Turned two-step sign-in on for {row.UserName}, with {RecoveryCount} new recovery codes.")
        {
            Actor = Actor(row.UserName, from), Target = row.UserName, Changes = [new AuditChange("Two-step sign-in", "Off", "On")],
        });
        await users.ChangedAsync(ct);
        return (codes, null);
    }

    /// <summary>Turns a user's own two-step sign-in off, with a code from their app or a recovery code. Null when it's off, else why not.</summary>
    public async Task<string?> TurnOffAsync(int userId, string? code, string? from, CancellationToken ct = default)
    {
        var check = await CheckAsync(userId, code, from, ct);
        if (!check.Ok) return check.Error;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return "There's no such user any more.";
        await OffAsync(db, row, ct);
        audit?.Record(new AuditEntry("auth.twostep.off", $"Turned two-step sign-in off for {row.UserName}: their recovery codes went with it.")
        {
            Actor = Actor(row.UserName, from), Target = row.UserName, Changes = [new AuditChange("Two-step sign-in", "On", "Off")],
        });
        await users.ChangedAsync(ct);
        return null;
    }

    /// <summary>
    /// An Owner or Admin turns someone's two-step sign-in off (a lost phone): they sign in with their password alone next time,
    /// and set it up again (at once, when it's required of everyone). An Admin resets no Owner; nobody resets their own here.
    /// </summary>
    public async Task<string?> ResetAsync(int userId, Who? by, CancellationToken ct = default)
    {
        var user = users.Find(userId);
        if (user is null) return "There's no such user any more.";
        if (!Rights.Allows(by, Act.Users)) return Rights.Refusal(by, Act.Users);
        if (user.Role == UserRole.Owner && !Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        if (by?.UserId == userId) return "Turn your own two-step sign-in off on your account page.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return "There's no such user any more.";
        if (row.TwoStepSince is null) return $"{row.UserName} doesn't use two-step sign-in.";
        await OffAsync(db, row, ct);
        audit?.Record(new AuditEntry("auth.twostep.reset", $"Reset {row.UserName}'s two-step sign-in: they sign in with their password alone until they set it up again.")
        {
            Target = row.UserName, Changes = [new AuditChange("Two-step sign-in", "On", "Off")],
        });
        await users.ChangedAsync(ct);
        return null;
    }

    /// <summary>Ten new recovery codes for a user, with a code from their app: the old ones stop working. Returned this once.</summary>
    public async Task<(IReadOnlyList<string>? Codes, string? Error)> NewCodesAsync(int userId, string? code, string? from, CancellationToken ct = default)
    {
        var check = await CheckAsync(userId, code, from, ct);
        if (!check.Ok) return (null, check.Error);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return (null, "There's no such user any more.");
        var codes = Replace(db, userId);
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.recovery.new", $"Made {RecoveryCount} new recovery codes for {row.UserName}: the old ones no longer work.")
        {
            Actor = Actor(row.UserName, from), Target = row.UserName,
        });
        return (codes, null);
    }

    /// <summary>The recovery codes a user has left.</summary>
    public async Task<int> RecoveryLeftAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.UserRecoveryCodes.CountAsync(c => c.UserId == userId && c.UsedAt == null, ct);
    }

    /// <summary>
    /// A code at sign-in, or to change two-step sign-in: the six digits the app shows now (not one that signed in before), or
    /// one of the recovery codes, which then never works again (the audit log says so, with how many are left).
    /// </summary>
    public async Task<TwoStepCheck> CheckAsync(int userId, string? code, string? from, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row?.TwoStepSince is null || row.TwoStepSecret is null) return new TwoStepCheck(false, Error: "Two-step sign-in isn't on for this account.");
        if (Totp.Clean(code) is not null)
        {
            var key = Totp.FromBase32(protector.TryUnprotect(row.TwoStepSecret));
            if (key is null) return new TwoStepCheck(false, Error: "Gitberth can't read this account's two-step key any more (its keys were lost): use a recovery code, or ask an Owner or Admin to reset it.");
            if (Totp.Match(key, code, Now(), row.TwoStepLastStep) is not { } step)
                return new TwoStepCheck(false, Error: "That code isn't right, or it was used already. Type the code your app shows now.");
            // The step is taken only once, even by two sign-ins at the same moment: the update counts it.
            var taken = await db.Users.Where(u => u.Id == userId && u.TwoStepLastStep < step)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.TwoStepLastStep, step), ct).InPlainWords();
            return taken == 1 ? new TwoStepCheck(true) : new TwoStepCheck(false, Error: "That code was used already. Wait for the next one.");
        }
        if (CleanRecovery(code) is not { } recovery) return new TwoStepCheck(false, Error: $"Type the {Totp.Digits}-digit code your app shows, or one of your recovery codes.");
        var hash = Hash(recovery);
        var match = await db.UserRecoveryCodes.FirstOrDefaultAsync(c => c.UserId == userId && c.CodeHash == hash && c.UsedAt == null, ct);
        if (match is null) return new TwoStepCheck(false, Error: "That recovery code isn't right, or it was used already.");
        var now = Now();
        var used = await db.UserRecoveryCodes.Where(c => c.Id == match.Id && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct).InPlainWords();
        if (used != 1) return new TwoStepCheck(false, Error: "That recovery code was used already.");
        var left = await db.UserRecoveryCodes.CountAsync(c => c.UserId == userId && c.UsedAt == null, ct);
        audit?.Record(new AuditEntry("auth.recovery.used", $"{row.UserName} used a recovery code: {left} left{(left == 0 ? ". Make new ones on the account page" : "")}.")
        {
            Actor = Actor(row.UserName, from), Target = row.UserName,
        });
        return new TwoStepCheck(true, Recovery: true, RecoveryLeft: left);
    }

    /// <summary>Two-step sign-in off on a user's row (and their recovery codes gone), saved: the account page's, an Owner's reset, the command line's.</summary>
    internal static async Task OffAsync(GitberthDb db, GitberthUser row, CancellationToken ct = default)
    {
        row.TwoStepSecret = null;
        row.TwoStepSince = null;
        row.TwoStepLastStep = 0;
        db.UserRecoveryCodes.RemoveRange(await db.UserRecoveryCodes.Where(c => c.UserId == row.Id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    // Ten new codes in place of a user's old ones (not saved yet): their hashes go in, the codes come back.
    private static List<string> Replace(GitberthDb db, int userId)
    {
        db.UserRecoveryCodes.RemoveRange(db.UserRecoveryCodes.Where(c => c.UserId == userId));
        var codes = Enumerable.Range(0, RecoveryCount).Select(_ => NewRecoveryCode()).ToList();
        foreach (var code in codes) db.UserRecoveryCodes.Add(new UserRecoveryCode { UserId = userId, CodeHash = Hash(CleanRecovery(code)!) });
        return codes;
    }

    // Letters and digits that can't be read as one another (no 0/o, 1/l/i).
    private const string RecoveryAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>A recovery code: ten random letters and digits (about 49 bits), shown as two groups of five.</summary>
    internal static string NewRecoveryCode()
    {
        var chars = new char[10];
        for (var i = 0; i < chars.Length; i++) chars[i] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
        return new string(chars, 0, 5) + "-" + new string(chars, 5, 5);
    }

    /// <summary>A recovery code as typed, without its dash and spaces, in lower case: ten letters and digits, or null.</summary>
    internal static string? CleanRecovery(string? code)
    {
        if (code is null) return null;
        var s = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToLowerInvariant).ToArray());
        return s.Length == 10 && s.All(c => RecoveryAlphabet.Contains(c)) ? s : null;
    }

    private static string Hash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    private static AuditActor? Actor(string name, string? from) => from is null ? null : AuditActor.User(name, from is "" or "unknown" ? null : from);

    /// <summary>
    /// A QR code as an SVG drawing, made here (no outside service sees the key): medium error correction, a quiet zone of
    /// four modules, black on white whatever the theme, as phones read it best.
    /// </summary>
    public static string QrSvg(string text)
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        const int border = 4;
        var size = qr.Size + border * 2;
        var path = new StringBuilder();
        for (var y = 0; y < qr.Size; y++)
            for (var x = 0; x < qr.Size; x++)
                if (qr.GetModule(x, y)) path.Append('M').Append(x + border).Append(',').Append(y + border).Append("h1v1h-1z");
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {size} {size}\" shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"QR code for your authenticator app\">"
            + $"<rect width=\"{size}\" height=\"{size}\" fill=\"#fff\"/><path d=\"{path}\" fill=\"#000\"/></svg>";
    }
}
