namespace Gitberth.Data;

/// <summary>
/// What a person may do in Gitberth (Security.Rights decides it, in one place). Kept by name, so names are only ever added.
/// </summary>
public enum UserRole
{
    /// <summary>Everything, people and Gitberth's own settings included.</summary>
    Owner,

    /// <summary>Everything but managing Owners.</summary>
    Admin,

    /// <summary>Apps: deploy, operate, variables, logs, terminal, their domains. No Gitberth settings, people, backups or others' tokens.</summary>
    Developer,

    /// <summary>Reads everything but secrets. Changes nothing, no terminal.</summary>
    Viewer,
}

/// <summary>
/// A person who signs in to Gitberth: a user name and a password, a role, and a stamp of their own that changes with their
/// password (a change signs out only their browsers). The admin of a Gitberth from before users is the first one, an Owner
/// called admin, with the same password and stamp.
/// </summary>
public class GitberthUser
{
    public int Id { get; set; }

    /// <summary>What they sign in with: letters, digits, dots, dashes and underscores, unique whatever its case.</summary>
    public string UserName { get; set; } = "";

    /// <summary><see cref="UserName"/> in lower case: what makes it unique.</summary>
    public string NormalizedName { get; set; } = "";

    /// <summary>How the pages name them; their user name when they gave none.</summary>
    public string DisplayName { get; set; } = "";

    public string? Email { get; set; }

    public UserRole Role { get; set; } = UserRole.Viewer;

    /// <summary>The password's PBKDF2 hash (Security.AdminPassword).</summary>
    public string PasswordHash { get; set; } = "";

    /// <summary>Changes with the password: a sign-in made under another stamp is signed out. "" until the first change.</summary>
    public string Stamp { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastSignInAt { get; set; }

    /// <summary>Who invited them (a user name); null for the first Owner.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>Two-step sign-in's secret (a TOTP key, RFC 6238), encrypted (Security.SecretProtector); null while it's off.</summary>
    public string? TwoStepSecret { get; set; }

    /// <summary>When two-step sign-in was turned on; null while it's off.</summary>
    public DateTime? TwoStepSince { get; set; }

    /// <summary>The last 30-second step a code was taken for: no code of that step or an earlier one is taken again.</summary>
    public long TwoStepLastStep { get; set; }
}

/// <summary>
/// One of a user's ten recovery codes for two-step sign-in (Security.TwoStep): shown once when they're made, kept only as
/// a SHA-256, and each signs in once in place of a code from the phone.
/// </summary>
public class UserRecoveryCode
{
    public int Id { get; set; }

    public int UserId { get; set; }

    /// <summary>SHA-256 of the code (without its dash, lower case), as lowercase hex.</summary>
    public string CodeHash { get; set; } = "";

    /// <summary>When it signed someone in; it takes no one after that.</summary>
    public DateTime? UsedAt { get; set; }
}

/// <summary>
/// A passkey a user added (WebAuthn): the authenticator's credential and its public key, for signing in without a password
/// (Security.Passkeys). Its private half never leaves the user's device or password manager.
/// </summary>
public class UserPasskey
{
    public int Id { get; set; }

    public int UserId { get; set; }

    /// <summary>The credential's ID, base64url: unique.</summary>
    public string CredentialId { get; set; } = "";

    /// <summary>The credential's public key (COSE), as the authenticator gave it.</summary>
    public byte[] PublicKey { get; set; } = [];

    /// <summary>The authenticator's signature counter at the last sign-in (0 for those that keep none).</summary>
    public long SignCount { get; set; }

    /// <summary>How the browser reaches the authenticator (internal, hybrid, usb...), comma-separated; null when it didn't say.</summary>
    public string? Transports { get; set; }

    /// <summary>What the user called it ("Laptop"), for the list.</summary>
    public string Name { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }

    public bool IsUserVerified { get; set; }

    public bool IsBackupEligible { get; set; }

    public bool IsBackedUp { get; set; }

    /// <summary>The attestation object the passkey was added with (kept as WebAuthn's handler gives it back).</summary>
    public byte[] AttestationObject { get; set; } = [];

    /// <summary>The client data the passkey was added with.</summary>
    public byte[] ClientDataJson { get; set; } = [];
}

/// <summary>
/// A user's account at Google or GitHub, linked on their own page, that signs them in after (Security.OAuthSignIn): by the
/// provider's own ID for the account, never by an email address.
/// </summary>
public class UserLogin
{
    public int Id { get; set; }

    public int UserId { get; set; }

    /// <summary>"github" or "google".</summary>
    public string Provider { get; set; } = "";

    /// <summary>The provider's ID for the account (GitHub's numeric user ID, Google's sub): what's matched at a sign-in.</summary>
    public string Subject { get; set; } = "";

    /// <summary>How the account is named there (a GitHub login, a Google email address), for the page.</summary>
    public string? Name { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }
}

/// <summary>What a one-time link is for.</summary>
public enum UserLinkKind
{
    /// <summary>Lets someone new pick a user name and password, and come in with the link's role.</summary>
    Invite,

    /// <summary>Lets one user pick a new password.</summary>
    Reset,
}

/// <summary>
/// A one-time link (/invite/&lt;token&gt;): an invitation with a role, or a password reset for one user. Valid 24 hours and
/// once; Gitberth keeps only its token's SHA-256.
/// </summary>
public class UserLink
{
    public int Id { get; set; }

    public UserLinkKind Kind { get; set; }

    /// <summary>SHA-256 of the link's token, as lowercase hex.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>The role an invitation gives.</summary>
    public UserRole Role { get; set; } = UserRole.Viewer;

    /// <summary>The user a reset is for.</summary>
    public int? UserId { get; set; }

    /// <summary>A note for the list: who it's for, as the inviter typed it (an email address or a name).</summary>
    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    /// <summary>When it was used (it takes no one after that); null while it's open.</summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>When it was taken back before it was used.</summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>Who made it (a user name).</summary>
    public string? CreatedBy { get; set; }

    /// <summary>
    /// Who made it, by their user id: a link counts only while they're still here and may still make it (the security review
    /// of 2026-12-21). Null for none (it counts for no one).
    /// </summary>
    public int? CreatedById { get; set; }
}
