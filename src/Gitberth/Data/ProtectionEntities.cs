namespace Gitberth.Data;

/// <summary>
/// Where an app's password protection applies, as Vercel offers it: off, its production domains and its previews'
/// domains, its previews' only, or its production domains only.
/// </summary>
public enum PasswordScope { Off, All, Previews, Production }

public partial class AppDefinition
{
    /// <summary>
    /// Password protection (Network tab › Protection): where Gitberth's edge asks visitors for the app's password before
    /// they reach it. A preview follows its parent's. Off unless chosen.
    /// </summary>
    public PasswordScope PasswordScope { get; set; }

    /// <summary>The password, hashed as the admin password is (PBKDF2-SHA256); null before one is set.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    /// Goes up with each new password (and with "Sign everyone out"): a visitor's cookie names the version it was made
    /// under, so every cookie from before stops working.
    /// </summary>
    public int PasswordVersion { get; set; }

    /// <summary>How long a visitor stays signed in, in days (1 to 365); null: 30.</summary>
    public int? PasswordDays { get; set; }

    /// <summary>
    /// The secret scripts and test runs send in x-vercel-protection-bypass (or x-gitberth-protection-bypass) to get past
    /// the password, encrypted with SecretProtector; null before one is made.
    /// </summary>
    public string? BypassSecret { get; set; }
}

/// <summary>
/// A share link: an address of a password-protected app with a token (?_vercel_share=…) that lets whoever opens it in
/// without the password. Opening it sets the visitor's cookie and sends them on to the same address without the token.
/// </summary>
public class ShareLink
{
    public int Id { get; set; }

    /// <summary>The app whose password it stands in for (a preview's link is its parent's).</summary>
    public int AppId { get; set; }

    /// <summary>The token's SHA-256, as lowercase hex: how an opened link is found.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>The token, encrypted with SecretProtector, so the link can be copied again.</summary>
    public string TokenProtected { get; set; } = "";

    /// <summary>The address the link opens (app.example.com, or a preview's domain).</summary>
    public string Host { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Who made it: the person signed in, or the API token's name.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>When it stops letting anyone in; null: until it's revoked.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>When it was revoked; null while it isn't.</summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>When it last let someone in, and how many times it has.</summary>
    public DateTime? LastUsedAt { get; set; }

    public int Uses { get; set; }
}
