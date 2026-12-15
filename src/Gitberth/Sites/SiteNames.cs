using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Sites;

/// <summary>
/// A site's name: one label of a host name (my-site, for my-site.example.net), so lowercase letters, digits and hyphens, at
/// most 63 of them, with a letter or digit at each end. Suggested from what was uploaded (My Site.zip is my-site), with a
/// short random tag when that one is taken.
/// </summary>
public static partial class SiteNames
{
    /// <summary>The most characters a name has: a DNS label's.</summary>
    public const int MaxLength = 63;

    /// <summary>Names a site never has: www is a domain's own other name.</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.Ordinal) { "www" };

    /// <summary>Why a name can't be a site's, or null when it can.</summary>
    public static string? Problem(string? name) =>
        string.IsNullOrEmpty(name) ? "Enter a name, like my-site."
        : name.Length > MaxLength ? $"A site's name is {MaxLength} characters at most."
        : !Label().IsMatch(name) ? $"\"{name}\" can't be a site's name: use lowercase letters, digits and hyphens, with a letter or digit at each end, like my-site."
        : Reserved.Contains(name) ? $"{name} is kept for the domain itself, so a site can't have it."
        : null;

    /// <summary>A name as typed, made lowercase and trimmed (my-site.example.net counts as my-site when that's the domain).</summary>
    public static string Normalize(string? input, string? domain = null)
    {
        var name = (input ?? "").Trim().ToLowerInvariant();
        if (name.StartsWith("https://", StringComparison.Ordinal)) name = name[8..];
        else if (name.StartsWith("http://", StringComparison.Ordinal)) name = name[7..];
        name = name.TrimEnd('/');
        if (domain is { Length: > 0 } d && name.EndsWith("." + d, StringComparison.Ordinal)) name = name[..^(d.Length + 1)];
        return name;
    }

    /// <summary>
    /// A name from what was uploaded: "My Site.zip" is my-site, "docs_v2" is docs-v2. Accents go, anything else that can't be
    /// in a name becomes a hyphen, and it's cut to fit. "site" when nothing's left.
    /// </summary>
    public static string Suggest(string? uploaded)
    {
        var stem = Sources.UploadArchives.NameOf(uploaded ?? "");
        var plain = stem.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(plain.Length);
        foreach (var c in plain)
        {
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(c);
            sb.Append(lower is >= 'a' and <= 'z' or >= '0' and <= '9' ? lower : '-');
        }
        var name = Hyphens().Replace(sb.ToString(), "-").Trim('-');
        if (name.Length > MaxLength - 5) name = name[..(MaxLength - 5)].TrimEnd('-');
        return name.Length == 0 || Reserved.Contains(name) ? "site" : name;
    }

    /// <summary>The name with a short random tag (my-site-x7k2), for when the name itself is taken.</summary>
    public static string Tagged(string name)
    {
        const string letters = "abcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> tag = stackalloc char[4];
        for (var i = 0; i < tag.Length; i++) tag[i] = letters[RandomNumberGenerator.GetInt32(letters.Length)];
        var stem = name.Length > MaxLength - 5 ? name[..(MaxLength - 5)].TrimEnd('-') : name;
        return $"{stem}-{tag}";
    }

    /// <summary>A site's address: https://my-site.example.net.</summary>
    public static string Address(string name, string domain) => $"https://{name}.{domain}";

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex Label();

    [GeneratedRegex("-{2,}")]
    private static partial Regex Hyphens();
}
