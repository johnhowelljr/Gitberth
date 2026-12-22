namespace Gitberth.Data;

/// <summary>
/// A site: a name under the sites domain (my-site, for my-site.example.net), answered by Gitberth's edge through one
/// catch-all route, so a new one needs nothing in Cloudflare. It serves files (a version of an uploaded folder Gitberth
/// keeps) or, with <see cref="AppId"/>, an app's web port.
/// </summary>
public class SiteDefinition
{
    public int Id { get; set; }

    /// <summary>The name under the sites domain: lowercase letters, digits and hyphens (a DNS label). One site has it.</summary>
    public string Name { get; set; } = "";

    /// <summary>The app the name goes to; null for a site of files. An app has one name at most, and it goes with the app.</summary>
    public int? AppId { get; set; }

    /// <summary>
    /// The sites' domain it's under (example.net, for my-site.example.net): one of those in Settings › Sites. Null, or one
    /// the sites aren't under any more, is the default one. A name is one site's across every domain.
    /// </summary>
    public string? Domain { get; set; }

    /// <summary>The version a site of files serves; null before its first one is in place.</summary>
    public int? CurrentVersionId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When it last changed: a new version, a roll back, a new name.</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When a site of files was last visited, as Gitberth's edge saw it (read every minute); null before its first visit,
    /// and for an app's name. With its last change, it's what its time to live counts idle time from.
    /// </summary>
    public DateTime? VisitedAt { get; set; }

    /// <summary>
    /// A site of files' password (its page › Password), hashed as the admin password is: Gitberth's edge asks visitors for
    /// it first. Null: open to anyone. An app's name follows its app's protection instead.
    /// </summary>
    public string? PasswordHash { get; set; }

    /// <summary>Goes up with each new password: every visitor signed in under an earlier one is signed out.</summary>
    public int PasswordVersion { get; set; }

    public List<SiteVersion> Versions { get; set; } = [];
}

/// <summary>A version of a site's files: what one upload held, as Gitberth packed it (/data/sites/&lt;site&gt;/&lt;sha&gt;.tar).</summary>
public class SiteVersion
{
    public int Id { get; set; }
    public int SiteId { get; set; }

    /// <summary>The SHA-256 of its packed files: the kept tar's name, and what tells two versions apart.</summary>
    public string Sha { get; set; } = "";

    /// <summary>What was uploaded: site.zip, or a folder's name.</summary>
    public string FileName { get; set; } = "";

    /// <summary>The bytes of its files.</summary>
    public long Size { get; set; }

    public int Files { get; set; }

    /// <summary>Who uploaded it: the person signed in, or the API token's name.</summary>
    public string? By { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
