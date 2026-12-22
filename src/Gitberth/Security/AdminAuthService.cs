using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gitberth.Security;

/// <summary>
/// Signing in to Gitberth: a user's name and password (<see cref="UserAccounts"/>), the cookie that keeps the sign-in, and the
/// command line's password reset. The first Owner's password comes from GITBERTH_ADMIN_PASSWORD at the first start, or is made
/// and written to the data folder's initial-admin-password (<see cref="InitialPasswordFile"/>), never to the log.
/// <para>
/// Each sign-in's cookie carries its user's id and their password's stamp, which changes with their password: a cookie with
/// an older stamp is refused on its next request (<see cref="ValidateCookieAsync"/>), so a password change signs every other
/// browser of that user out, and nobody else's. The browser that changed it gets a new cookie through a one-time renewal
/// (<see cref="RedeemRenewal"/>). The stamps are kept in memory (<see cref="UserAccounts.All"/>), so checking a request never
/// touches SQLite. A removed user's cookie is refused the same way.
/// </para>
/// </summary>
/// <param name="audit">Where sign-ins (good, failed and refused) and password changes are recorded; none in older tests.</param>
/// <param name="users">The people; made on the settings' database when none is given (older tests).</param>
/// <param name="twoStep">Two-step sign-in; none in older tests, where every sign-in is one step.</param>
public sealed class AdminAuthService(SettingsService settings, GitberthOptions options, LoginThrottle throttle, ILogger<AdminAuthService> logger,
    Audit.AuditLog? audit = null, UserAccounts? users = null, TwoStep? twoStep = null)
{
    /// <summary>The first Owner's user name, as a Gitberth from before users called its admin.</summary>
    public const string UserName = UserAccounts.FirstOwnerName;

    /// <summary>The claim a sign-in's cookie carries its user's password stamp in.</summary>
    public const string StampClaim = "gitberth.stamp";

    /// <summary>The claim a sign-in's cookie carries the address it was made from in (<see cref="AddressOf"/>).</summary>
    public const string AddressClaim = "gitberth.address";

    /// <summary>The claim a sign-in's cookie carries its key's SHA-256 in (<see cref="Keyed"/>).</summary>
    public const string KeyClaim = "gitberth.key";

    /// <summary>The claim with the key's name, which its pages say (not a secret): the browser's storage is checked against it.</summary>
    public const string KeyIdClaim = "gitberth.key-id";

    /// <summary>How long the browser that changed the password has to pick up its new cookie.</summary>
    internal static readonly TimeSpan RenewalLifetime = TimeSpan.FromMinutes(2);

    private readonly UserAccounts _users = users ?? new UserAccounts(settings.DbFactory, audit);

    // One-time renewals after a password change: the user and stamp each is for, and until when it counts.
    private readonly ConcurrentDictionary<string, (int UserId, string Stamp, DateTime Until)> _renewals = new(StringComparer.Ordinal);

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>The people this sign-in checks against.</summary>
    public UserAccounts Users => _users;

    /// <summary>The file in the data folder a password Gitberth made is written to, its owner's alone, until it's changed.</summary>
    public const string InitialPasswordFile = "initial-admin-password";

    /// <summary>
    /// The command line that gives a user a new password, made and printed once, for whoever can run a command in Gitberth's
    /// container: <c>docker exec gitberth dotnet Gitberth.dll --reset-password [user]</c>, the first Owner when no name is given
    /// (<see cref="ResetFromCommandLineAsync"/>).
    /// </summary>
    public const string ResetPasswordFlag = "--reset-password";

    /// <summary>The flag from before users, which still works: the first Owner's new password (<see cref="ResetPasswordFlag"/>).</summary>
    public const string ResetFlag = "--reset-admin-password";

    /// <summary>
    /// After <see cref="ResetPasswordFlag"/> [user]: the user's two-step sign-in is turned off too (a lost phone and recovery
    /// codes), so they sign in with the new password alone. Their passkeys and linked accounts go with any reset.
    /// </summary>
    public const string TwoStepOffFlag = "--two-step-off";

    /// <summary>
    /// The file in the data folder a reset from the command line leaves for the running Gitberth. It holds no secret: it
    /// only says a password and its stamp changed in the database, so the stamps kept in memory are read again (every browser
    /// of that user signed in before is signed out), lock-outs end, and the audit log records it. Looked for at most every
    /// <see cref="ResetLook"/>, and at the start.
    /// </summary>
    public const string ResetMarkFile = "admin-password-reset";

    /// <summary>How often a request may look for <see cref="ResetMarkFile"/>.</summary>
    internal static readonly TimeSpan ResetLook = TimeSpan.FromSeconds(3);

    // When the mark was last looked for (ticks), and whether a pick-up is under way.
    private long _lookedAt;
    private int _picking;

    /// <summary>
    /// At the start: the people read, and the first Owner made when there's nobody (a new Gitberth), called admin, with the
    /// password GITBERTH_ADMIN_PASSWORD gives or one Gitberth makes. A database from before users whose admin wasn't moved yet
    /// keeps its admin's password and stamp.
    /// </summary>
    public async Task EnsureAdminPasswordAsync()
    {
        // A reset from the command line while Gitberth was stopped is recorded now.
        await PickUpResetAsync(CancellationToken.None);
        if (await _users.AnyAsync())
        {
            await _users.EnsureOwnerAsync("");
            return;
        }
        if (await settings.GetAsync(SettingKeys.AdminPasswordHash) is { Length: > 0 } before)
        {
            await _users.EnsureOwnerAsync(before, await settings.GetAsync(SettingKeys.AdminStamp) ?? "");
            await settings.SetAsync(SettingKeys.AdminPasswordHash, null);
            await settings.SetAsync(SettingKeys.AdminStamp, null);
            return;
        }
        var password = options.InitialAdminPassword;
        if (password is null)
        {
            password = AdminPassword.Generate();
            // Never in the log: an API token with Read access reads Gitberth's own log as any app's. In a file of the data
            // folder that only its owner reads, which goes once the password is changed.
            var file = Path.Combine(options.DataDir, InitialPasswordFile);
            Directory.CreateDirectory(options.DataDir);
            var write = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) write.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(file, write))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteLineAsync(password);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            logger.LogWarning("No GITBERTH_ADMIN_PASSWORD was set. Gitberth made one and wrote it to {File} (`docker exec gitberth cat {Again}`): sign in as '{User}' with it, and change it on your account page.",
                file, file, UserName);
        }
        await _users.EnsureOwnerAsync(AdminPassword.Hash(password));
    }

    // The file of a password Gitberth made goes once the first Owner's password is changed: it no longer says the password.
    private void ForgetInitialPassword()
    {
        try
        {
            File.Delete(Path.Combine(options.DataDir, InitialPasswordFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't remove {File}: {Why}", InitialPasswordFile, ex.Message);
        }
    }

    /// <summary>Whether a user name and password sign in, from <paramref name="client"/>: (true, null), or (false, why not).</summary>
    public async Task<(bool Ok, string? Error)> ValidateAsync(string? user, string? password, string client)
    {
        var check = await CheckAsync(user, password, client);
        return (check.User is not null, check.Error);
    }

    /// <summary>
    /// A sign-in's check in one step: the user a name and password are, from <paramref name="client"/>, or why not. Failed
    /// attempts are counted per user name and address (and per address, at a higher bar): too many in a row lock that pair out
    /// for a while. A user who signs in in two steps isn't signed in here (<see cref="PasswordStepAsync"/> is the page's).
    /// </summary>
    public async Task<(UserView? User, string? Error)> CheckAsync(string? user, string? password, string client, CancellationToken ct = default)
    {
        var (found, error, next) = await PasswordStepAsync(user, password, client, ct);
        return next == NextStep.None ? (found, error) : (null, "This account signs in in two steps: sign in on the sign-in page.");
    }

    /// <summary>
    /// A sign-in's first step, the password: the user it is, or why not, and what's wanted next. When nothing is (no two-step
    /// sign-in), the sign-in is done and recorded here; otherwise the page asks for a code, or for two-step sign-in to be set
    /// up first (<see cref="NextAsync"/>), and <see cref="CompleteAsync"/> records it after. A right password doesn't clear the
    /// lock-out's count until the whole sign-in is done: wrong codes count toward it as wrong passwords do.
    /// </summary>
    public async Task<(UserView? User, string? Error, NextStep Next)> PasswordStepAsync(string? user, string? password, string client, CancellationToken ct = default)
    {
        await PickUpResetAsync(ct);
        // Who tried: a user, or someone with a name that isn't one (never the name itself: it may be a password typed in the
        // wrong field).
        var known = _users.FindByName(user);
        var name = known?.UserName ?? "unknown user";
        var actor = Audit.AuditActor.User(name, client is "" or "unknown" ? null : client);
        var key = LoginThrottle.Key(client, user);
        // The try is taken before the password is checked: many sent at the same moment get no more than one after another.
        if (!throttle.Take(client, key))
        {
            audit?.Record(new Audit.AuditEntry("auth.signin.refused", $"Refused a sign-in from {client}: too many failed attempts in a row.")
            {
                Actor = actor, Outcome = Audit.AuditOutcome.Denied, Target = known?.UserName,
            });
            return (null, "Too many failed attempts. Try again in a few minutes.", NextStep.None);
        }
        var found = known is null ? null : await _users.CheckPasswordAsync(user, password, ct);
        if (found is null)
        {
            // Its try counts: it was taken.
            audit?.Record(new Audit.AuditEntry("auth.signin.failed",
                $"A sign-in from {client} failed: {(known is not null ? "wrong password" : "unknown username")}.")
            {
                Actor = actor, Outcome = Audit.AuditOutcome.Failed, Target = known?.UserName,
            });
            return (null, "Wrong username or password.", NextStep.None);
        }
        // A right password gives its try back; the count before it stays until the whole sign-in is done.
        throttle.Undo(client, key);
        var current = _users.Find(found.Id) ?? found;
        var next = await NextAsync(current, SignInWay.Password, ct);
        if (next == NextStep.None) await CompleteAsync(current, SignInWay.Password, client, null, ct);
        return (_users.Find(found.Id) ?? current, null, next);
    }

    /// <summary>
    /// What a sign-in still needs after its first step: nothing after a passkey (the device and its lock are two steps); a code
    /// for a user with two-step sign-in; two-step sign-in set up first when an Owner requires it of everyone; else nothing.
    /// </summary>
    public async Task<NextStep> NextAsync(UserView user, SignInWay way, CancellationToken ct = default)
    {
        if (twoStep is null || way == SignInWay.Passkey) return NextStep.None;
        if (user.TwoStepSince is not null) return NextStep.Code;
        return await twoStep.RequiredAsync(ct) ? NextStep.Setup : NextStep.None;
    }

    /// <summary>Whether a sign-in can go on to a second step here (two-step sign-in is part of this Gitberth).</summary>
    public TwoStep? TwoStep => twoStep;

    /// <summary>
    /// A sign-in done, every step of it: the lock-out's count for the user and address cleared, Last sign-in noted, and the
    /// audit log saying how (<paramref name="second"/>: the second step's words, such as "a code from their app").
    /// </summary>
    public async Task CompleteAsync(UserView user, SignInWay way, string client, string? second = null, CancellationToken ct = default)
    {
        throttle.Succeed(client, LoginThrottle.Key(client, user.UserName));
        await _users.SignedInAsync(user.Id, ct);
        var how = way switch
        {
            SignInWay.Passkey => "with a passkey",
            SignInWay.GitHub => "with GitHub",
            SignInWay.Google => "with Google",
            SignInWay.Link => "through a one-time link",
            _ => "with their password",
        };
        audit?.Record(new Audit.AuditEntry("auth.signin.succeeded", $"{user.UserName} signed in from {client} {how}{(second is null ? "" : " and " + second)}.")
        {
            Actor = Audit.AuditActor.User(user.UserName, client is "" or "unknown" ? null : client), Target = user.UserName,
            Changes = [new Audit.AuditChange("Way", null, second is null ? WayName(way) : $"{WayName(way)} + {(second.Contains("recovery", StringComparison.Ordinal) ? "recovery code" : "code")}")],
        });
    }

    /// <summary>A way's name, as the audit log's change says it.</summary>
    public static string WayName(SignInWay way) => way switch
    {
        SignInWay.Passkey => "Passkey",
        SignInWay.GitHub => "GitHub",
        SignInWay.Google => "Google",
        SignInWay.Link => "One-time link",
        _ => "Password",
    };

    /// <summary>
    /// A wrong second step: counted toward the lock-out as a wrong password is (per user name and address), and recorded.
    /// True when it locked them out.
    /// </summary>
    public bool CodeFailed(PendingSignIn pending, string client, string why)
    {
        var key = LoginThrottle.Key(client, pending.UserName);
        throttle.Fail(client, key);
        RecordCodeFailed(pending, client, why);
        return throttle.IsLocked(client, key);
    }

    private void RecordCodeFailed(PendingSignIn pending, string client, string why) =>
        audit?.Record(new Audit.AuditEntry("auth.signin.failed", $"A sign-in of {pending.UserName} from {client} failed at its second step: {why}.")
        {
            Actor = Audit.AuditActor.User(pending.UserName, client is "" or "unknown" ? null : client), Outcome = Audit.AuditOutcome.Failed, Target = pending.UserName,
        });

    /// <summary>How long a code waits for the one before it of the same sign-in to be checked.</summary>
    internal static readonly TimeSpan CodeTurn = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A second step's code for a pending sign-in, from <paramref name="client"/>: the check when it was right; else why not,
    /// and whether the sign-in ended (too many wrong codes, or locked out). One code of a sign-in is checked at a time, and
    /// each takes its try first, from the sign-in's own five and from the lock-out of its user and address, so codes sent
    /// at the same moment get no more tries than codes sent one after another (the security review of 2026-12-21). A right
    /// code's try comes back when the sign-in is done (<see cref="CompleteAsync"/>).
    /// </summary>
    public async Task<CodeStep> CodeStepAsync(PendingSignIn pending, string? code, string client, CancellationToken ct = default)
    {
        if (twoStep is null) return new CodeStep(null, "That sign-in took too long: sign in again.", true);
        if (!await pending.Checking.WaitAsync(CodeTurn, ct)) return new CodeStep(null, "Another code for this sign-in is being checked: try again in a moment.", false);
        try
        {
            if (!pending.TakeTry()) return new CodeStep(null, "Too many wrong codes. Sign in again in a few minutes.", true);
            var key = LoginThrottle.Key(client, pending.UserName);
            if (!throttle.Take(client, key)) return new CodeStep(null, "Too many failed attempts. Try again in a few minutes.", true);
            var check = await twoStep.CheckAsync(pending.UserId, code, client, ct);
            if (check.Ok) return new CodeStep(check, null, false);
            RecordCodeFailed(pending, client, check.Error?.Contains("recovery", StringComparison.Ordinal) == true ? "a wrong recovery code" : "a wrong code");
            return throttle.IsLocked(client, key) || pending.Failures >= SignInSteps.MaxFailures
                ? new CodeStep(null, "Too many wrong codes. Sign in again in a few minutes.", true)
                : new CodeStep(null, check.Error, false);
        }
        finally
        {
            pending.Checking.Release();
        }
    }

    /// <summary>A passkey that signed no one in, recorded (the caller counts it toward the address's lock-out).</summary>
    public void PasskeyFailed(string client, string why) =>
        audit?.Record(new Audit.AuditEntry("auth.signin.failed", $"A sign-in with a passkey from {client} failed: {why.TrimEnd('.')}.")
        {
            Actor = Audit.AuditActor.User("unknown user", client is "" or "unknown" ? null : client), Outcome = Audit.AuditOutcome.Failed,
        });

    /// <summary>Whether sign-ins of a user from an address are locked out now (too many failed attempts in a row).</summary>
    public bool IsLocked(string client, string userName) => throttle.IsLocked(client, LoginThrottle.Key(client, userName));

    /// <summary>
    /// Signs a browser in as a user: the cookie under their stamp as it is now, tied to the browser's address and keyed
    /// (<see cref="Tie"/>, <see cref="Keyed"/>). The key and its name go to the browser's storage by the hand-off.
    /// </summary>
    public static async Task<(string Key, string Id)> SignInAsync(HttpContext context, UserView user)
    {
        var (principal, key, id) = Keyed(Tie(Principal(user), context));
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties { IsPersistent = true });
        context.Response.Headers.CacheControl = "no-store";
        return (key, id);
    }

    /// <summary>The first Owner's new password (<see cref="ChangePasswordAsync(int, string, string)"/>), as before users.</summary>
    public Task<PasswordChange> ChangePasswordAsync(string current, string next) =>
        _users.FirstOwner is { } owner ? ChangePasswordAsync(owner.Id, current, next) : Task.FromResult(new PasswordChange("The current password is wrong.", null));

    /// <summary>
    /// Changes a user's password and stamp, which signs every browser of theirs out on its next request. The result's renewal
    /// signs the browser that changed it back in (<see cref="RedeemRenewal"/>), once and within <see cref="RenewalLifetime"/>.
    /// </summary>
    public async Task<PasswordChange> ChangePasswordAsync(int userId, string current, string next)
    {
        var (error, stamp) = await _users.ChangePasswordAsync(userId, current, next);
        if (error is not null) return new PasswordChange(error, null);
        var now = Now();
        foreach (var (key, (_, _, until)) in _renewals)
            if (until <= now) _renewals.TryRemove(key, out _);
        var renewal = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _renewals[renewal] = (userId, stamp!, now + RenewalLifetime);
        if (_users.FirstOwner?.Id == userId) ForgetInitialPassword();
        logger.LogInformation("A password was changed: every other browser of that user is signed out.");
        return new PasswordChange(null, renewal);
    }

    /// <summary>
    /// The first Owner's stamp, which a guest pass's sign-in carries (a new password of theirs signs guests out too): kept,
    /// and read again after a reset from the command line (<see cref="ResetMarkFile"/>). "" until it's first changed.
    /// </summary>
    public async ValueTask<string> StampAsync(CancellationToken ct = default)
    {
        await LookForResetAsync(ct);
        return _users.FirstOwner?.Stamp ?? "";
    }

    private async ValueTask LookForResetAsync(CancellationToken ct)
    {
        if (Now().Ticks - Interlocked.Read(ref _lookedAt) >= ResetLook.Ticks) await PickUpResetAsync(ct);
    }

    // A reset from the command line, made while Gitberth ran or while it was stopped: the mark goes, the stamps are read
    // again, lock-outs end, and it's recorded, once.
    private async Task PickUpResetAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _lookedAt, Now().Ticks);
        var mark = Path.Combine(options.DataDir, ResetMarkFile);
        if (!File.Exists(mark) || Interlocked.CompareExchange(ref _picking, 1, 0) != 0) return;
        try
        {
            var lines = await File.ReadAllLinesAsync(mark, ct);
            var who = lines.Skip(1).FirstOrDefault()?.Trim();
            // The third line: how many passkeys and linked accounts went with the old password.
            var took = lines.Skip(2).FirstOrDefault()?.Split(' ') is [var p, var l] && int.TryParse(p, System.Globalization.CultureInfo.InvariantCulture, out var passkeys)
                && int.TryParse(l, System.Globalization.CultureInfo.InvariantCulture, out var linked) ? (passkeys, linked) : (0, 0);
            File.Delete(mark);
            // Read again and said: the pages that list people, and the terminals open for that user (they close).
            await _users.ChangedAsync(ct);
            throttle.Clear();
            var name = string.IsNullOrEmpty(who) ? _users.FirstOwner?.UserName ?? UserName : who;
            logger.LogInformation("{User}'s password was reset from the command line: every browser of theirs signed in before is signed out.", name);
            audit?.Record(new Audit.AuditEntry("auth.password.reset", $"Reset {name}'s password from the command line: every browser of theirs is signed out{UserAccounts.OtherWaysWords(took)}.")
            {
                Target = name,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't take {File} in: {Why}", ResetMarkFile, ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _picking, 0);
        }
    }

    /// <summary>
    /// <see cref="ResetPasswordFlag"/> [user] (or <see cref="ResetFlag"/>): a new password over the old one, with a new stamp,
    /// from the data folder the environment names (GITBERTH_DATA, as Gitberth reads it). Prints the password once. 0 when it's done.
    /// </summary>
    public static async Task<int> ResetFromCommandLineAsync(string? user = null, bool twoStepOff = false)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        return await ResetAsync(GitberthOptions.FromConfiguration(config, AppContext.BaseDirectory), Console.Out, Console.Error, user, twoStepOff);
    }

    /// <summary>The command line's arguments, when they ask for a reset: the user (null for the first Owner) and whether two-step goes too.</summary>
    public static (bool Reset, string? User, bool TwoStepOff) ResetArguments(string[] args) => args switch
    {
        [ResetFlag] or [ResetPasswordFlag] => (true, null, false),
        [ResetPasswordFlag, TwoStepOffFlag] => (true, null, true),
        [ResetPasswordFlag, var user] => (true, user, false),
        [ResetPasswordFlag, var user, TwoStepOffFlag] => (true, user, true),
        _ => (false, null, false),
    };

    /// <summary>
    /// The reset itself, on the given data folder, for <paramref name="user"/> (the first Owner when null); what it says goes to
    /// <paramref name="output"/> and <paramref name="error"/>.
    /// </summary>
    internal static async Task<int> ResetAsync(GitberthOptions options, TextWriter output, TextWriter error, string? user = null, bool twoStepOff = false)
    {
        if (!File.Exists(options.DbPath))
        {
            await error.WriteLineAsync($"There's no Gitberth database at {options.DbPath}. Run this in Gitberth's container: docker exec gitberth dotnet Gitberth.dll {ResetPasswordFlag} [user]");
            return 1;
        }
        try
        {
            var factory = new PooledDbContextFactory<GitberthDb>(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={options.DbPath}").Options);
            await using var db = await factory.CreateDbContextAsync();
            // Neither value is a secret that's encrypted: no key is needed to write them.
            GitberthUser? row;
            if (string.IsNullOrWhiteSpace(user))
                row = await db.Users.Where(u => u.Role == UserRole.Owner).OrderBy(u => u.Id).FirstOrDefaultAsync();
            else
            {
                var normalized = UserAccounts.Normalize(user);
                row = await db.Users.FirstOrDefaultAsync(u => u.NormalizedName == normalized);
            }
            if (row is null)
            {
                var names = await db.Users.OrderBy(u => u.Id).Select(u => u.UserName).ToListAsync();
                await error.WriteLineAsync(string.IsNullOrWhiteSpace(user)
                    ? "There's no Owner yet: start Gitberth once, and it makes one."
                    : $"There's no user called {user.Trim()}. The users are: {string.Join(", ", names)}.");
                return 1;
            }
            var password = AdminPassword.Generate();
            // Their passkeys and linked accounts go with the old password: a reset is how a taken account is taken back.
            var ways = await UserAccounts.DropOtherWaysAsync(db, row.Id);
            await UserAccounts.SetPasswordAsync(db, row, password);
            var hadTwoStep = row.TwoStepSince is not null;
            if (twoStepOff) await TwoStep.OffAsync(db, row);
            await File.WriteAllTextAsync(Path.Combine(options.DataDir, ResetMarkFile),
                DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + "\n" + row.UserName + "\n"
                + ways.Passkeys.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + ways.Linked.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
            // A password Gitberth made at its first start isn't the first Owner's password any more.
            if (row.Role == UserRole.Owner && await db.Users.Where(u => u.Role == UserRole.Owner).OrderBy(u => u.Id).Select(u => u.Id).FirstAsync() == row.Id)
                File.Delete(Path.Combine(options.DataDir, InitialPasswordFile));
            await output.WriteLineAsync($"{row.UserName}'s password is now: {password}");
            await output.WriteLineAsync($"Sign in as {row.UserName} with it, then change it on your account page. Every browser of theirs signed in before is signed out.");
            if (ways.Passkeys + ways.Linked > 0)
                await output.WriteLineAsync($"{row.UserName}'s {UserAccounts.OtherWaysList(ways)} "
                    + $"{(ways.Passkeys + ways.Linked == 1 ? "was" : "were")} removed with the old password: they add them again on their account page.");
            if (twoStepOff)
                await output.WriteLineAsync(hadTwoStep
                    ? $"{row.UserName}'s two-step sign-in is off: they sign in with the password alone, and can set it up again on their account page."
                    : $"{row.UserName} didn't use two-step sign-in.");
            else if (hadTwoStep)
                await output.WriteLineAsync($"{row.UserName} still signs in in two steps. If their phone and recovery codes are lost, add {TwoStepOffFlag} to this command.");
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await error.WriteLineAsync($"The password couldn't be reset: {ex.Message}");
            return 1;
        }
    }

    /// <summary>A sign-in as the cookie keeps it: the user's name and id, with their password's stamp it was made under.</summary>
    public static ClaimsPrincipal Principal(UserView user) => Principal(user.Id, user.UserName, user.Stamp);

    /// <summary>The same by its parts.</summary>
    public static ClaimsPrincipal Principal(int userId, string userName, string stamp) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, userName), new Claim(Rights.UserIdClaim, userId.ToString(System.Globalization.CultureInfo.InvariantCulture)), new Claim(StampClaim, stamp),
        ], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>A sign-in as a cookie from before users kept it: the admin's name and the password's stamp, no id.</summary>
    public static ClaimsPrincipal Principal(string stamp) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserName), new Claim(StampClaim, stamp)], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>A new sign-in of the first Owner under their current stamp.</summary>
    public async Task<ClaimsPrincipal> PrincipalAsync(CancellationToken ct = default)
    {
        await LookForResetAsync(ct);
        return _users.FirstOwner is { } owner ? Principal(owner) : Principal(await StampAsync(ct));
    }

    /// <summary>A new sign-in of a user under their current stamp, as the sign-in page makes it.</summary>
    public async Task<ClaimsPrincipal> PrincipalAsync(int userId, CancellationToken ct = default)
    {
        await LookForResetAsync(ct);
        return _users.Find(userId) is { } user ? Principal(user) : throw new InvalidOperationException("There's no such user any more.");
    }

    /// <summary>
    /// Whether a sign-in was made under its user's password as it is now, and the user is still here. One from before stamps
    /// counts until the first change. A guest's carries the first Owner's stamp.
    /// </summary>
    public async ValueTask<bool> IsCurrentAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (user.Identity?.IsAuthenticated != true) return false;
        await LookForResetAsync(ct);
        var stamp = user.FindFirst(StampClaim)?.Value ?? "";
        if (Guests.GuestPasses.IsGuest(user)) return stamp == (_users.FirstOwner?.Stamp ?? "");
        var who = Rights.WhoOf(user, _users);
        return who?.UserId is { } id && _users.Find(id) is { } found && found.Stamp == stamp;
    }

    /// <summary>
    /// The sign-in a renewal from <see cref="ChangePasswordAsync(int, string, string)"/> stands for, once: null when it's unknown,
    /// used or too old. It carries the stamp of the change that made it, so a later change still signs it out.
    /// </summary>
    public ClaimsPrincipal? RedeemRenewal(string? renewal) =>
        renewal is not null && _renewals.TryRemove(renewal, out var held) && held.Until > Now() && _users.Find(held.UserId) is { } user
            ? Principal(user.Id, user.UserName, held.Stamp) : null;

    /// <summary>
    /// The address a sign-in is tied to: the browser's, as <see cref="Audit.AuditCircuitHandler.ClientIp"/> reads it (the
    /// connection's on the LAN, where no header can say otherwise; Cloudflare's CF-Connecting-IP at a guest pass's address).
    /// An IPv6 address by its /64, which a device keeps while its privacy addresses change. "" when the request has none.
    /// </summary>
    public static string AddressOf(HttpContext context)
    {
        if (Audit.AuditCircuitHandler.ClientIp(context) is not { } ip || !System.Net.IPAddress.TryParse(ip, out var address)) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// A sign-in tied to the address it's made from (<see cref="AddressClaim"/>): its cookie counts from there only. The
    /// browser sends Gitberth's cookie to every port of Gitberth's host, so an app published there gets it when it's
    /// opened; replayed from anywhere else (the app's container), it's refused.
    /// </summary>
    public static ClaimsPrincipal Tie(ClaimsPrincipal user, HttpContext context)
    {
        if (user.Identity is ClaimsIdentity identity)
        {
            foreach (var old in identity.FindAll(AddressClaim).ToList()) identity.RemoveClaim(old);
            identity.AddClaim(new Claim(AddressClaim, AddressOf(context)));
        }
        return user;
    }

    /// <summary>
    /// A sign-in with a key of its own: its cookie holds the key's SHA-256, the storage of Gitberth's own address in the
    /// browser the key itself (the hand-off page puts it there, <see cref="HandOff"/>), and the UI's live connection and a
    /// backup's upload send it (<see cref="LiveKey"/>). The browser sends Gitberth's cookie to every port of its host, never
    /// that storage: an app published on another port that copies the cookie lacks the key, even when its copy comes from the
    /// browser's own address, as it does through a forwarder on the same machine (Docker Desktop, WSL's port forwarding, a
    /// local proxy), where the address tie alone doesn't stop it (the security review of 2026-12-17). Its name
    /// (<see cref="KeyIdClaim"/>) is no secret: a page says it, so a browser without that key signs in again.
    /// </summary>
    public static (ClaimsPrincipal User, string Key, string Id) Keyed(ClaimsPrincipal user)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        if (user.Identity is ClaimsIdentity identity)
        {
            foreach (var old in identity.Claims.Where(c => c.Type is KeyClaim or KeyIdClaim).ToList()) identity.RemoveClaim(old);
            identity.AddClaim(new Claim(KeyClaim, KeyHash(key)));
            identity.AddClaim(new Claim(KeyIdClaim, id));
        }
        return (user, key, id);
    }

    /// <summary>Whether a key a request came with is its sign-in's own (compared in fixed time).</summary>
    public static bool KeyMatches(ClaimsPrincipal user, string? presented) =>
        presented is { Length: > 0 and <= 200 } && user.FindFirst(KeyClaim)?.Value is { Length: 64 } hash
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(KeyHash(presented)), Encoding.ASCII.GetBytes(hash));

    private static string KeyHash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>What a browser that keeps no data for Gitberth's address is told: its sign-in can't keep its key.</summary>
    public static string StorageBlocked(string host) =>
        $"This browser keeps no site data for {host}, and signing in to Gitberth needs it: allow cookies and site data for {host} in its settings, then sign in again.";

    /// <summary>
    /// The page a sign-in's key reaches the browser on, never cached: key.js puts it in the storage of Gitberth's address,
    /// then goes on to <paramref name="next"/> (a local address); a browser that keeps nothing there is told so instead.
    /// </summary>
    internal static IResult HandOff(HttpContext context, string key, string id, string next)
    {
        context.Response.Headers.CacheControl = "no-store";
        var e = System.Text.Encodings.Web.HtmlEncoder.Default;
        return Results.Content("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><base href=\"/\"><title>Signing in · Gitberth</title></head><body>"
            + $"<div id=\"gb-signed-in\" data-key=\"{e.Encode(key)}\" data-id=\"{e.Encode(id)}\" data-next=\"{e.Encode(next)}\" hidden></div>"
            + $"<p id=\"gb-storage-blocked\" hidden>{e.Encode(StorageBlocked(context.Request.Host.Host))}</p>"
            + "<script src=\"js/key.js\"></script></body></html>", "text/html; charset=utf-8");
    }

    /// <summary>
    /// Whether a sign-in is used from the address it was made from; one made before sign-ins were tied isn't. A guest's isn't
    /// tied (its cookie is the pass address's own, which no app gets; and a phone changes address, which would end a
    /// one-time key's sign-in).
    /// </summary>
    internal static bool FromItsAddress(ClaimsPrincipal user, HttpContext context) =>
        Guests.GuestPasses.IsGuest(user) || user.FindFirst(AddressClaim)?.Value is { } made && made == AddressOf(context);

    /// <summary>
    /// The sign-in cookie: HTTP-only, 14 days from the last visit. Each request checks it (<see cref="ValidateCookieAsync"/>):
    /// a sign-in made before its user's password last changed, or of a user who was removed, is refused. A
    /// sign-in on the sign-in page isn't followed by the cookie's own redirect to its ReturnUrl: the page hands the browser
    /// the sign-in's key first (<see cref="Keyed"/>), then goes on there itself.
    /// </summary>
    public static void ConfigureCookie(CookieAuthenticationOptions o)
    {
        o.LoginPath = "/login";
        o.Cookie.Name = "gitberth.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = ValidateCookieAsync;
        o.Events.OnRedirectToReturnUrl = _ => Task.CompletedTask;
        // A page someone's role doesn't open goes to the page that says why (NoAccess); anything else is a plain 403.
        o.Events.OnRedirectToAccessDenied = context =>
        {
            if (HttpMethods.IsGet(context.Request.Method) && !Agents.AgentPaths.Contains(context.Request.Path))
                context.Response.Redirect("/no-access?page=" + Uri.EscapeDataString(context.Request.Path.Value ?? "/"));
            else context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// The cookie's check on every request: a sign-in made under an older password of its user, or of a removed user, or
    /// used from another address than the one it was made from, or made before sign-ins had keys (<see cref="Keyed"/>), is
    /// refused, and its cookie removed, so that browser lands on the sign-in page.
    /// </summary>
    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        var auth = context.HttpContext.RequestServices.GetRequiredService<AdminAuthService>();
        var guests = context.HttpContext.RequestServices.GetService<Guests.GuestPasses>();
        // A guest's sign-in also needs its pass alive (and, with no guest passes here at all, isn't taken).
        if (context.Principal is { } user && FromItsAddress(user, context.HttpContext) && (Guests.GuestPasses.IsGuest(user) || user.FindFirst(KeyClaim) is not null)
            && await auth.IsCurrentAsync(user, context.HttpContext.RequestAborted)
            && (!Guests.GuestPasses.IsGuest(user) || (guests is not null && await guests.AllowsAsync(user, context.HttpContext.RequestAborted)))) return;
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// /account/renew: the browser that just changed its user's password swaps its sign-in for one under the new password,
    /// with the renewal it was given (<see cref="RedeemRenewal"/>), and goes back to the account page. A used, late or
    /// unknown renewal leads back to the sign-in page.
    /// </summary>
    public static async Task<IResult> RenewAsync(HttpContext context, AdminAuthService auth, Audit.AuditLog audit, string? renewal)
    {
        if (auth.RedeemRenewal(renewal) is not { } user) return Results.Redirect("/login");
        var (keyed, key, id) = Keyed(Tie(user, context));
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, keyed, new AuthenticationProperties { IsPersistent = true });
        Audit.AuditEndpoints.Renewed(audit, user.Identity?.Name ?? UserName, context);
        return HandOff(context, key, id, "/account?password=changed");
    }
}

/// <summary>What a second step's code did (<see cref="AdminAuthService.CodeStepAsync"/>).</summary>
/// <param name="Check">The check, when the code was right (a recovery code says how many are left); null when it wasn't.</param>
/// <param name="Error">Why not, for the page; null when it was right.</param>
/// <param name="Ended">The pending sign-in is over: back to the first step.</param>
public sealed record CodeStep(TwoStepCheck? Check, string? Error, bool Ended);

/// <param name="Error">Why the password wasn't changed; null when it was.</param>
/// <param name="Renewal">Signs the browser that changed it back in (<see cref="AdminAuthService.RedeemRenewal"/>); null when it wasn't changed.</param>
public sealed record PasswordChange(string? Error, string? Renewal);
