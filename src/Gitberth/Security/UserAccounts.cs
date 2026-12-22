using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Audit;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Security;

/// <summary>A user as the pages show them: never their password's hash.</summary>
/// <param name="TwoStepSince">When they turned two-step sign-in on; null while it's off.</param>
public sealed record UserView(int Id, string UserName, string DisplayName, string? Email, UserRole Role, string Stamp, DateTime CreatedAt,
    DateTime? LastSignInAt, string? CreatedBy, DateTime? TwoStepSince = null)
{
    /// <summary>Their display name, or their user name when they gave none.</summary>
    public string Shown => DisplayName.Length > 0 ? DisplayName : UserName;
}

/// <summary>A one-time link as Settings › Users lists it: never its token, which only its maker saw, once.</summary>
public sealed record LinkView(int Id, UserLinkKind Kind, UserRole Role, int? UserId, string? UserName, string? Note, DateTime CreatedAt, DateTime ExpiresAt,
    DateTime? UsedAt, DateTime? RevokedAt, string? CreatedBy)
{
    /// <summary>Not used, not taken back, not expired: it still lets someone in.</summary>
    public bool OpenAt(DateTime now) => UsedAt is null && RevokedAt is null && ExpiresAt > now;
}

/// <summary>A link just made, with its address's path (/invite/&lt;token&gt;), shown this once; or why none was made.</summary>
public sealed record LinkMade(LinkView? Link, string? Path, string? Error);

/// <summary>
/// The people who sign in to Gitberth (Settings › Users): each with a user name, a password, a role (<see cref="Rights"/>)
/// and a stamp of their own, which changes with their password, so a change signs out only their browsers. New people come
/// in through a one-time invitation link with a role, valid 24 hours; a forgotten password gets a one-time reset link. A
/// removed user's tokens go, and their sign-ins end on their next request. Every change is in the audit log.
/// <para>
/// Everyone is kept in memory (<see cref="All"/>), read again after each change: checking a request's sign-in never touches
/// SQLite.
/// </para>
/// </summary>
public sealed class UserAccounts(IDbContextFactory<GitberthDb> dbFactory, AuditLog? audit = null)
{
    /// <summary>How long a one-time link lets someone in.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(24);

    /// <summary>Where a one-time link opens: /invite/&lt;token&gt;.</summary>
    public const string LinkPath = "/invite/";

    /// <summary>The shortest password Gitberth takes.</summary>
    public const int MinPassword = 10;

    /// <summary>The longest user name, display name and note.</summary>
    public const int MaxName = 40;

    /// <summary>The first Owner's user name, as a Gitberth from before users had its admin.</summary>
    public const string FirstOwnerName = "admin";

    private volatile IReadOnlyList<UserView> _all = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>Said after any change to the people (one invited, changed, removed): the pages that list them read again.</summary>
    public event Action? Changed;

    /// <summary>Everyone, oldest first, as last read.</summary>
    public IReadOnlyList<UserView> All => _all;

    public UserView? Find(int id) => _all.FirstOrDefault(u => u.Id == id);

    public UserView? FindByName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : _all.FirstOrDefault(u => u.UserName.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The oldest Owner: the one a reset from the command line without a name is for, and whose stamp guest passes carry.</summary>
    public UserView? FirstOwner => _all.Where(u => u.Role == UserRole.Owner).MinBy(u => u.Id);

    /// <summary>Reads everyone again.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
        _all = rows.Select(View).ToList();
    }

    /// <summary>Reads everyone again after a change made elsewhere (two-step sign-in), and says so to the pages that list them.</summary>
    internal Task ChangedAsync(CancellationToken ct = default) => ReloadAsync(ct);

    private async Task ReloadAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        Changed?.Invoke();
    }

    /// <summary>A user name in the form it's compared in.</summary>
    public static string Normalize(string name) => name.Trim().ToLowerInvariant();

    /// <summary>Why a user name can't be used, or null: 2 to 40 letters, digits, dots, dashes and underscores, starting with a letter or digit.</summary>
    public static string? NameProblem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Pick a user name: it's what you sign in with.";
        name = name.Trim();
        if (name.Length is < 2 or > MaxName) return $"Use 2 to {MaxName} characters.";
        if (!char.IsAsciiLetterOrDigit(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return "Use letters, digits, dots, dashes and underscores, starting with a letter or digit.";
        return null;
    }

    /// <summary>Why a password can't be used, or null.</summary>
    public static string? PasswordProblem(string? password) =>
        string.IsNullOrEmpty(password) || password.Length < MinPassword ? $"Use at least {MinPassword} characters." : null;

    // An email address as far as it can be told without sending one: something@somewhere.tld, on one line.
    internal static string? EmailProblem(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var e = email.Trim();
        var at = e.IndexOf('@');
        var looks = e.Length <= 200 && at > 0 && at == e.LastIndexOf('@') && !e.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && e.IndexOf('.', at) is var dot && dot > at + 1 && dot < e.Length - 1 && !e.EndsWith('.');
        return looks ? null : "That doesn't look like an email address.";
    }

    private static string? DisplayProblem(string? display) =>
        display is { Length: > 0 } d && (d.Trim().Length > MaxName || d.Any(char.IsControl)) ? $"Keep the display name to {MaxName} characters, on one line." : null;

    // ---- The first Owner ----

    /// <summary>
    /// The first Owner, made at the first start (a new Gitberth), called admin, with the password's hash given; nothing when
    /// there's anyone already. Then any token from before users becomes the first Owner's.
    /// </summary>
    public async Task EnsureOwnerAsync(string passwordHash, string stamp = "", CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (!await db.Users.AnyAsync(ct))
            {
                db.Users.Add(new GitberthUser
                {
                    UserName = FirstOwnerName, NormalizedName = FirstOwnerName, DisplayName = FirstOwnerName, Role = UserRole.Owner,
                    PasswordHash = passwordHash, Stamp = stamp, CreatedAt = Now(),
                });
                await db.SaveChangesAsync(ct);
            }
            var owner = await db.Users.AsNoTracking().Where(u => u.Role == UserRole.Owner).OrderBy(u => u.Id).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct);
            if (owner is { } id) await db.ApiTokens.Where(t => t.UserId == null).ExecuteUpdateAsync(s => s.SetProperty(t => t.UserId, id), ct).InPlainWords();
        }
        finally
        {
            _gate.Release();
        }
        await LoadAsync(ct);
    }

    /// <summary>Whether there's anyone at all.</summary>
    public async Task<bool> AnyAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AnyAsync(ct);
    }

    // ---- Passwords ----

    /// <summary>The user a name and password are, or null.</summary>
    public async Task<UserView?> CheckPasswordAsync(string? name, string? password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(password)) return null;
        var normalized = Normalize(name);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedName == normalized, ct);
        return row is not null && AdminPassword.Verify(password, row.PasswordHash) ? View(row) : null;
    }

    /// <summary>Notes a sign-in: Last sign-in on Settings › Users.</summary>
    public async Task SignedInAsync(int id, CancellationToken ct = default)
    {
        var now = Now();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSignInAt, now), ct).InPlainWords();
        _all = _all.Select(u => u.Id == id ? u with { LastSignInAt = now } : u).ToList();
    }

    /// <summary>
    /// A new password for a user, checked against their current one: a new stamp signs every browser of theirs out (the caller
    /// signs this one back in). Null when it changed, else why not.
    /// </summary>
    public async Task<(string? Error, string? Stamp)> ChangePasswordAsync(int userId, string? current, string? next, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null || string.IsNullOrEmpty(current) || !AdminPassword.Verify(current, row.PasswordHash))
        {
            audit?.Record(new AuditEntry("auth.password.changed", $"Didn't change {row?.UserName ?? "a user"}'s password: the current password was wrong.")
            {
                Outcome = AuditOutcome.Failed, Target = row?.UserName,
            });
            return ("The current password is wrong.", null);
        }
        if (PasswordProblem(next) is { } problem) return (problem, null);
        row.PasswordHash = AdminPassword.Hash(next!);
        row.Stamp = NewStamp();
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.password.changed", $"Changed {row.UserName}'s password: every other browser of theirs is signed out.") { Target = row.UserName });
        await ReloadAsync(ct);
        return (null, row.Stamp);
    }

    /// <summary>A password set without the current one (the command line's reset): a new stamp signs every browser of theirs out.</summary>
    internal static async Task SetPasswordAsync(GitberthDb db, GitberthUser row, string password, CancellationToken ct = default)
    {
        row.PasswordHash = AdminPassword.Hash(password);
        row.Stamp = NewStamp();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A user's own display name and email (their account page).</summary>
    public async Task<string?> UpdateProfileAsync(int userId, string? displayName, string? email, CancellationToken ct = default)
    {
        if ((DisplayProblem(displayName) ?? EmailProblem(email)) is { } problem) return problem;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return "There's no such user any more.";
        var display = string.IsNullOrWhiteSpace(displayName) ? row.UserName : displayName.Trim();
        var mail = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        var changes = new List<AuditChange>();
        if (display != row.DisplayName) changes.Add(new AuditChange("Display name", row.DisplayName, display));
        if (mail != row.Email) changes.Add(new AuditChange("Email", row.Email, mail));
        if (changes.Count == 0) return null;
        row.DisplayName = display;
        row.Email = mail;
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.user.changed", $"Changed {row.UserName}'s account: {string.Join(" and ", changes.Select(c => c.Field.ToLowerInvariant()))}.")
        {
            Target = row.UserName, Changes = changes,
        });
        await ReloadAsync(ct);
        return null;
    }

    // ---- One-time links ----

    /// <summary>A link's token: 32 random bytes, base64url.</summary>
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>An invitation with a role: a one-time link, valid 24 hours, that lets someone pick a user name and password.</summary>
    public async Task<LinkMade> InviteAsync(UserRole role, string? note, Who? by, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(role)) return new LinkMade(null, null, "Choose Owner, Admin, Developer or Viewer.");
        if (!Rights.Allows(by, Act.Users)) return new LinkMade(null, null, Rights.Refusal(by, Act.Users));
        if (role == UserRole.Owner && !Rights.Allows(by, Act.Owners)) return new LinkMade(null, null, Rights.Refusal(by, Act.Owners));
        if (note is { Length: > 0 } n && (n.Trim().Length > 100 || n.Any(char.IsControl))) return new LinkMade(null, null, "Keep the note to 100 characters, on one line.");
        var token = NewToken();
        var now = Now();
        var row = new UserLink
        {
            Kind = UserLinkKind.Invite, TokenHash = Hash(token), Role = role, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = now, ExpiresAt = now + LinkLifetime, CreatedBy = by?.Name, CreatedById = by?.UserId,
        };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.UserLinks.Add(row);
            await db.SaveChangesAsync(ct);
        }
        audit?.Record(new AuditEntry("auth.user.invited", $"Made an invitation as {role}{(row.Note is { } said ? $" for {said}" : "")}: it lets one person in, until {row.ExpiresAt:yyyy-MM-dd HH:mm} UTC.")
        {
            Target = row.Note ?? role.ToString(), Changes = [new AuditChange("Role", null, role.ToString())],
        });
        Changed?.Invoke();
        return new LinkMade(LinkOf(row, null), LinkPath + token, null);
    }

    /// <summary>A password reset for a user: a one-time link, valid 24 hours, that lets them pick a new password.</summary>
    public async Task<LinkMade> ResetLinkAsync(int userId, Who? by, CancellationToken ct = default)
    {
        var user = Find(userId);
        if (user is null) return new LinkMade(null, null, "There's no such user any more.");
        if (!Rights.Allows(by, Act.Users)) return new LinkMade(null, null, Rights.Refusal(by, Act.Users));
        if (user.Role == UserRole.Owner && by?.UserId != userId && !Rights.Allows(by, Act.Owners)) return new LinkMade(null, null, Rights.Refusal(by, Act.Owners));
        var token = NewToken();
        var now = Now();
        var row = new UserLink
        {
            Kind = UserLinkKind.Reset, TokenHash = Hash(token), Role = user.Role, UserId = userId, CreatedAt = now, ExpiresAt = now + LinkLifetime, CreatedBy = by?.Name,
            CreatedById = by?.UserId,
        };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.UserLinks.Add(row);
            await db.SaveChangesAsync(ct);
        }
        audit?.Record(new AuditEntry("auth.user.reset-link", $"Made a password reset link for {user.UserName}: it lets them pick a new password once, until {row.ExpiresAt:yyyy-MM-dd HH:mm} UTC.")
        {
            Target = user.UserName,
        });
        Changed?.Invoke();
        return new LinkMade(LinkOf(row, user.UserName), LinkPath + token, null);
    }

    /// <summary>The links still open, and those used, expired or taken back in the last week, newest first.</summary>
    public async Task<IReadOnlyList<LinkView>> LinksAsync(CancellationToken ct = default)
    {
        var since = Now() - TimeSpan.FromDays(7);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.UserLinks.AsNoTracking().Where(l => l.ExpiresAt > since).OrderByDescending(l => l.Id).ToListAsync(ct);
        return rows.Select(l => LinkOf(l, l.UserId is { } id ? Find(id)?.UserName : null)).ToList();
    }

    /// <summary>Takes back a link that's still open: it lets no one in from now on.</summary>
    public async Task<string?> RevokeLinkAsync(int id, Who? by, CancellationToken ct = default)
    {
        if (!Rights.Allows(by, Act.Users)) return Rights.Refusal(by, Act.Users);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserLinks.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (row is null || row.UsedAt is not null || row.RevokedAt is not null) return "That link isn't open any more.";
        if (row.Role == UserRole.Owner && !Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        row.RevokedAt = Now();
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.user.link-revoked", $"Took back {(row.Kind == UserLinkKind.Invite ? $"an invitation as {row.Role}" : "a password reset link")}: it lets no one in now.")
        {
            Target = row.Note ?? (row.UserId is { } u ? Find(u)?.UserName : null) ?? row.Role.ToString(),
        });
        Changed?.Invoke();
        return null;
    }

    /// <summary>The open link a token is for; null when it's unknown, used, taken back or expired.</summary>
    public async Task<LinkView?> OpenLinkAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return null;
        var hash = Hash(token.Trim());
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserLinks.AsNoTracking().FirstOrDefaultAsync(l => l.TokenHash == hash, ct);
        if (row is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.TokenHash), Encoding.ASCII.GetBytes(hash))) return null;
        var link = LinkOf(row, row.UserId is { } id ? Find(id)?.UserName : null);
        return link.OpenAt(Now()) && (row.Kind == UserLinkKind.Invite || row.UserId is { } u && Find(u) is not null) && MakerMayStill(row) ? link : null;
    }

    /// <summary>
    /// Whether the person who made a link may still make it, as they are now: still here, still managing people, and managing
    /// Owners when the link is for one (an invitation as an Owner, or a reset of someone who's an Owner now, unless it's their
    /// own). A link outlives no one's rights: an Admin removed since can't come back through an invitation they made, nor take
    /// over someone made an Owner since through a reset link (the security review of 2026-12-21).
    /// </summary>
    private bool MakerMayStill(UserLink row)
    {
        if (row.CreatedById is not { } makerId || Find(makerId) is not { } maker) return false;
        var who = new Who(maker.Id, maker.UserName, maker.Role);
        if (!Rights.Allows(who, Act.Users)) return false;
        var forOwner = row.Kind == UserLinkKind.Invite
            ? row.Role == UserRole.Owner
            : row.UserId is { } target && target != maker.Id && Find(target)?.Role == UserRole.Owner;
        return !forOwner || Rights.Allows(who, Act.Owners);
    }

    // Takes back the open links a person made, and the resets for them (their removal, a new role): the audit log says so.
    private async Task<int> TakeBackLinksAsync(GitberthDb db, GitberthUser row, string why, CancellationToken ct)
    {
        var now = Now();
        var open = await db.UserLinks.Where(l => (l.CreatedById == row.Id || (l.Kind == UserLinkKind.Reset && l.UserId == row.Id))
            && l.UsedAt == null && l.RevokedAt == null && l.ExpiresAt > now).ToListAsync(ct);
        foreach (var link in open) link.RevokedAt = now;
        if (open.Count > 0)
            audit?.Record(new AuditEntry("auth.user.link-revoked",
                $"Took back {(open.Count == 1 ? "a one-time link" : $"{open.Count} one-time links")} {row.UserName} made or that reset their password, with {why}: {(open.Count == 1 ? "it lets" : "they let")} no one in now.")
            {
                Target = row.UserName,
            });
        return open.Count;
    }

    /// <summary>
    /// Uses a one-time link, once: an invitation makes the user with the name and password picked (and its role); a reset sets
    /// the user's new password, with a new stamp that signs every browser of theirs out. The user, or why not.
    /// </summary>
    public async Task<(UserView? User, string? Error)> UseLinkAsync(string? token, string? userName, string? displayName, string? email, string? password,
        string? from, CancellationToken ct = default)
    {
        if (PasswordProblem(password) is { } weak) return (null, weak);
        await _gate.WaitAsync(ct);
        try
        {
            var open = await OpenLinkAsync(token, ct);
            if (open is null) return (null, "This link doesn't work any more: it was used, taken back, or its 24 hours are up. Ask for a new one.");
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var link = await db.UserLinks.FirstAsync(l => l.Id == open.Id, ct);
            var now = Now();
            GitberthUser row;
            if (link.Kind == UserLinkKind.Invite)
            {
                if ((NameProblem(userName) ?? DisplayProblem(displayName) ?? EmailProblem(email)) is { } problem) return (null, problem);
                var normalized = Normalize(userName!);
                if (await db.Users.AnyAsync(u => u.NormalizedName == normalized, ct)) return (null, $"Someone is called {userName!.Trim()} already. Pick another user name.");
                row = new GitberthUser
                {
                    UserName = userName!.Trim(), NormalizedName = normalized, DisplayName = string.IsNullOrWhiteSpace(displayName) ? userName.Trim() : displayName.Trim(),
                    Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(), Role = link.Role, PasswordHash = AdminPassword.Hash(password!),
                    CreatedAt = now, LastSignInAt = now, CreatedBy = link.CreatedBy,
                };
                db.Users.Add(row);
            }
            else
            {
                row = await db.Users.FirstAsync(u => u.Id == link.UserId, ct);
                row.PasswordHash = AdminPassword.Hash(password!);
                row.Stamp = NewStamp();
                row.LastSignInAt = now;
            }
            // A reset is how an account someone took is taken back: the passkeys and linked accounts they may have added go
            // with the old password, or they'd still sign in with them (the security review of 2026-12-21).
            var ways = link.Kind == UserLinkKind.Reset ? await DropOtherWaysAsync(db, row.Id, ct) : default;
            link.UsedAt = now;
            await db.SaveChangesAsync(ct);
            var actor = AuditActor.User(row.UserName, from);
            audit?.Record(link.Kind == UserLinkKind.Invite
                ? new AuditEntry("auth.user.joined", $"{row.UserName} came in through an invitation from {link.CreatedBy ?? "someone"}, as {row.Role}.")
                {
                    Actor = actor, Target = row.UserName, Changes = [new AuditChange("Role", null, row.Role.ToString())],
                }
                : new AuditEntry("auth.password.reset", $"{row.UserName} picked a new password through a reset link: every browser of theirs signed in before is signed out{OtherWaysWords(ways)}.")
                {
                    Actor = actor, Target = row.UserName,
                });
            await ReloadAsync(ct);
            return (View(row), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A user's passkeys and linked Google and GitHub accounts, removed (not saved yet): a password reset takes them, an
    /// Owner's or Admin's reset link and the command line's alike. How many of each went.
    /// </summary>
    internal static async Task<(int Passkeys, int Linked)> DropOtherWaysAsync(GitberthDb db, int userId, CancellationToken ct = default)
    {
        var passkeys = await db.UserPasskeys.Where(k => k.UserId == userId).ToListAsync(ct);
        var linked = await db.UserLogins.Where(l => l.UserId == userId).ToListAsync(ct);
        db.UserPasskeys.RemoveRange(passkeys);
        db.UserLogins.RemoveRange(linked);
        return (passkeys.Count, linked.Count);
    }

    /// <summary>"2 passkeys and linked Google or GitHub account": what a reset took; "" for nothing.</summary>
    internal static string OtherWaysList((int Passkeys, int Linked) ways)
    {
        var parts = new List<string>();
        if (ways.Passkeys > 0) parts.Add(ways.Passkeys == 1 ? "passkey" : $"{ways.Passkeys} passkeys");
        if (ways.Linked > 0) parts.Add(ways.Linked == 1 ? "linked Google or GitHub account" : $"{ways.Linked} linked Google and GitHub accounts");
        return string.Join(" and ", parts);
    }

    /// <summary>", and their passkey went with the old password": what a reset took, for the audit log; "" for nothing.</summary>
    internal static string OtherWaysWords((int Passkeys, int Linked) ways) =>
        OtherWaysList(ways) is { Length: > 0 } list ? $", and their {list} went with the old password" : "";

    // ---- People ----

    /// <summary>A user's new role. An Admin can't change an Owner or make one; the last Owner stays one.</summary>
    public async Task<string?> ChangeRoleAsync(int userId, UserRole role, Who? by, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(role)) return "Choose Owner, Admin, Developer or Viewer.";
        var user = Find(userId);
        if (user is null) return "There's no such user any more.";
        if (!Rights.Allows(by, Act.Users)) return Rights.Refusal(by, Act.Users);
        if ((user.Role == UserRole.Owner || role == UserRole.Owner) && !Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        if (user.Role == role) return null;
        if (by?.UserId == userId) return "You can't change your own role: another Owner or Admin can.";
        if (user.Role == UserRole.Owner && _all.Count(u => u.Role == UserRole.Owner) == 1) return $"{user.UserName} is the only Owner: make someone else an Owner first.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return "There's no such user any more.";
        var was = row.Role;
        row.Role = role;
        // The links they made were made with their old role's rights, and a reset for them was made for their old role.
        await TakeBackLinksAsync(db, row, "their new role", ct);
        await db.SaveChangesAsync(ct);
        audit?.Record(new AuditEntry("auth.user.role", $"Made {row.UserName} {(role is UserRole.Owner or UserRole.Admin ? "an" : "a")} {role} (was {was}).")
        {
            Target = row.UserName, Changes = [new AuditChange("Role", was.ToString(), role.ToString())],
        });
        await ReloadAsync(ct);
        return null;
    }

    /// <summary>
    /// Removes a user: their API tokens go (each in the audit log), and every sign-in of theirs ends on its next request (an
    /// open page within seconds). Nobody removes themselves or the last Owner; an Admin removes no Owner.
    /// </summary>
    public async Task<string?> RemoveAsync(int userId, Who? by, CancellationToken ct = default)
    {
        var user = Find(userId);
        if (user is null) return "There's no such user any more.";
        if (!Rights.Allows(by, Act.Users)) return Rights.Refusal(by, Act.Users);
        if (user.Role == UserRole.Owner && !Rights.Allows(by, Act.Owners)) return Rights.Refusal(by, Act.Owners);
        if (by?.UserId == userId) return "You can't remove yourself: another Owner or Admin can.";
        if (user.Role == UserRole.Owner && _all.Count(u => u.Role == UserRole.Owner) == 1) return $"{user.UserName} is the only Owner, so they stay.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return "There's no such user any more.";
        var tokens = await db.ApiTokens.Where(t => t.UserId == userId).ToListAsync(ct);
        db.ApiTokens.RemoveRange(tokens);
        await TakeBackLinksAsync(db, row, "their removal", ct);
        db.Users.Remove(row);
        await db.SaveChangesAsync(ct);
        foreach (var t in tokens.Where(t => t.RevokedAt is null))
            audit?.Record(new AuditEntry("auth.token.revoked", $"Removed the token {t.Name} ({t.Access} access) with {row.UserName}: requests with it are refused from now on.")
            {
                Target = t.Name, Changes = [new AuditChange("Access", t.Access.ToString(), null)],
            });
        audit?.Record(new AuditEntry("auth.user.removed", $"Removed {row.UserName} ({row.Role}): their sign-ins end, and their {tokens.Count} API token{(tokens.Count == 1 ? "" : "s")} went with them.")
        {
            Target = row.UserName, Changes = [new AuditChange("Role", row.Role.ToString(), null)],
        });
        await ReloadAsync(ct);
        return null;
    }

    private static UserView View(GitberthUser u) =>
        new(u.Id, u.UserName, u.DisplayName, u.Email, u.Role, u.Stamp, u.CreatedAt, u.LastSignInAt, u.CreatedBy, u.TwoStepSince);

    private static LinkView LinkOf(UserLink l, string? userName) =>
        new(l.Id, l.Kind, l.Role, l.UserId, userName, l.Note, l.CreatedAt, l.ExpiresAt, l.UsedAt, l.RevokedAt, l.CreatedBy);

    /// <summary>"in 23 hours", "in 40 minutes": how long a link has left, as the list says it.</summary>
    public static string Left(DateTime until, DateTime now)
    {
        var left = until - now;
        if (left <= TimeSpan.Zero) return "expired";
        return left.TotalHours >= 1
            ? $"{(int)left.TotalHours} hour{((int)left.TotalHours == 1 ? "" : "s")} left"
            : $"{Math.Max(1, (int)left.TotalMinutes).ToString(CultureInfo.InvariantCulture)} minute{((int)left.TotalMinutes <= 1 ? "" : "s")} left";
    }

    /// <summary>
    /// For every request after authentication: the person a sign-in stands for is the one acting (<see cref="Rights.Acting"/>),
    /// so what the request's services change is asked of their role. A token's request is its user's (set by the API's own
    /// middleware).
    /// </summary>
    public static async Task Middleware(HttpContext context, RequestDelegate next)
    {
        var users = context.RequestServices.GetService<UserAccounts>();
        // Not the UI's live connection: it lasts as long as the page, and everything it carries is set per click by the
        // circuit (Audit.AuditCircuitHandler), as their role is then; a value set here would outlive a change of role.
        if (!context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase) && Rights.ActingFor(context.User, users) is { } who)
        {
            using (Rights.Begin(who))
                await next(context);
            return;
        }
        await next(context);
    }
}
