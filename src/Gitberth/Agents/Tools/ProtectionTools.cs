using System.ComponentModel;
using Gitberth.Data;
using Gitberth.Protection;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>
/// An app's password protection, as its Network tab's Protection card shows and changes it: where it applies, the
/// password, share links and the bypass secret. Reading it never gives the password, the secret or a share link's address;
/// changing it, making a link or reading the secret takes Admin access.
/// </summary>
[McpServerToolType]
public sealed class ProtectionTools(AgentContext ctx, ProtectionService protection)
{
    [McpServerTool(Name = "get_app_protection", Title = "Get an app's protection", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Who may open the app's domains, as its Network tab's Protection card shows it: off, a password Gitberth's edge asks for, or Cloudflare Access; " +
        "where it applies (production and previews, previews only, production only); how long a visitor stays signed in; whether it has a bypass secret; " +
        "the addresses it protects; and its share links (who made each, when, until when it lets anyone in, when it was last used). " +
        "Never the password, the secret or a link's address.")]
    public async Task<object> GetAppProtection(
        [Description("The app: its key, name or number.")] string app,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        return Shape(view);
    }

    [McpServerTool(Name = "set_app_protection", Title = "Set an app's protection", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Sets who may open the app's domains, as Save protection on its Network tab does: mode off, password (Gitberth's edge asks visitors for it; " +
        "nothing to set up outside Gitberth) or access (Cloudflare Access, an emailed code; needs Settings › Domains › Protection). applies is all (production " +
        "and previews), previews or production; an app that isn't deployed from a repo has only production. A new password signs every visitor out; leave it " +
        "out to keep the one the app has. Choosing one mode turns the other off. A protected domain always goes through Gitberth's edge.")]
    public async Task<object> SetAppProtection(
        [Description("The app: its key, name or number.")] string app,
        [Description("off, password or access.")] string mode,
        [Description("all (production and previews, the default), previews or production.")] string? applies = null,
        [Description("A new password, at least 8 characters. Leave it out to keep the app's.")] string? password = null,
        [Description("How long a visitor stays signed in, in days (1 to 365). Default 30.")] int? days = null,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        var chosen = mode?.Trim().ToLowerInvariant() switch
        {
            "off" => ProtectionMode.Off,
            "password" => ProtectionMode.Password,
            "access" or "cloudflare" or "cloudflare access" => ProtectionMode.Access,
            _ => throw new ToolError("mode is off, password or access."),
        };
        var scope = chosen == ProtectionMode.Off ? PasswordScope.Off : applies?.Trim().ToLowerInvariant() switch
        {
            null or "" => view.HasPreviews ? PasswordScope.All : PasswordScope.Production,
            "all" or "both" => view.HasPreviews ? PasswordScope.All : throw new ToolError($"{view.Name} has no previews: applies is production."),
            "previews" => view.HasPreviews ? PasswordScope.Previews : throw new ToolError($"{view.Name} has no previews: applies is production."),
            "production" => PasswordScope.Production,
            _ => throw new ToolError("applies is all, previews or production."),
        };
        var said = await protection.ChooseAsync(view.AppId, chosen, scope, string.IsNullOrEmpty(password) ? null : password, chosen == ProtectionMode.Password ? days : null, ct);
        var after = await protection.GetAsync(view.AppId, ct) ?? view;
        if (said is not null && after.Mode != chosen) throw ToolError.Conflict(said);
        return new { protection = Shape(after), note = said };
    }

    [McpServerTool(Name = "make_share_link", Title = "Make a share link", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Makes a share link for a password-protected app, as Make a share link on its Network tab does: an address with a token (?_vercel_share=…) that " +
        "lets whoever opens it in without the password, then goes on to the same address without the token. It works until it's revoked, or for the days given.")]
    public async Task<object> MakeShareLink(
        [Description("The app: its key, name or number.")] string app,
        [Description("One of its protected addresses (a domain, or a preview's). Default: its main one.")] string? host = null,
        [Description("How many days it lets anyone in (1 to 365). Leave it out for until it's revoked.")] int? days = null,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        if (days is int d && d is < 1 or > 365) throw new ToolError("days is 1 to 365.");
        var (url, error) = await protection.MakeShareLinkAsync(view.AppId, host, days is int n ? TimeSpan.FromDays(n) : null, ct);
        if (error is not null) throw ToolError.Conflict(error);
        return new { app = view.Name, url, lets_in_until = days is int x ? DateTime.UtcNow.AddDays(x).ToString("yyyy-MM-dd HH:mm 'UTC'") : "until it's revoked" };
    }

    [McpServerTool(Name = "revoke_share_link", Title = "Revoke a share link", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Revokes one of the app's share links, by its id (get_app_protection lists them): it lets nobody in any more, and whoever came in with it is signed out.")]
    public async Task<object> RevokeShareLink(
        [Description("The app: its key, name or number.")] string app,
        [Description("The share link's id.")] int link,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        if (await protection.RevokeShareLinkAsync(view.AppId, link, ct) is { } error) throw ToolError.NotFound(error);
        return new { app = view.Name, link, revoked = true };
    }

    [McpServerTool(Name = "get_bypass_secret", Title = "Get an app's bypass secret", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.SeeSecrets)]
    [Description("The app's bypass secret for automation: a request with it in the x-vercel-protection-bypass header (or x-gitberth-protection-bypass) gets past the " +
        "password; add x-vercel-set-bypass-cookie: true (or samesitenone) to get the visitor's cookie too. Null when it has none: make_bypass_secret makes one.")]
    public async Task<object> GetBypassSecret(
        [Description("The app: its key, name or number.")] string app,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        return new { app = view.Name, secret = await protection.BypassAsync(view.AppId, ct), header = ProtectionService.BypassHeaders[0] };
    }

    [McpServerTool(Name = "make_bypass_secret", Title = "Make an app's bypass secret", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Makes the app's bypass secret, or makes it again: the old one stops working at once. Returns the new secret.")]
    public async Task<object> MakeBypassSecret(
        [Description("The app: its key, name or number.")] string app,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        var (secret, error) = await protection.MakeBypassAsync(view.AppId, ct);
        if (error is not null) throw ToolError.Conflict(error);
        return new { app = view.Name, secret, header = ProtectionService.BypassHeaders[0] };
    }

    private async Task<ProtectionView> ViewAsync(string app, CancellationToken ct)
    {
        var found = await ctx.AppAsync(app, ct);
        if (found.Summary.AppId is not int id || await protection.GetAsync(id, ct) is not { } view)
            throw ToolError.NotFound($"{found.Summary.Title} isn't one of Gitberth's apps yet: protection is for an app Gitberth keeps.");
        if (found.Row?.IsPreview == true) throw ToolError.Conflict($"{found.Summary.Title} is a preview: it follows its app's protection.");
        return view;
    }

    private static object Shape(ProtectionView view) => new
    {
        app = view.Name,
        mode = view.Mode switch { ProtectionMode.Password => "password", ProtectionMode.Access => "access", _ => "off" },
        applies = view.Mode == ProtectionMode.Off ? null : view.Applies switch { PasswordScope.All => "all", PasswordScope.Previews => "previews", _ => "production" },
        has_password = view.HasPassword,
        signed_in_days = view.Days,
        has_bypass_secret = view.HasBypass,
        protected_addresses = view.Mode == ProtectionMode.Password ? view.Hosts : [],
        share_links = view.Links.Select(l => new
        {
            id = l.Id, host = l.Host, made = l.CreatedAt, made_by = l.CreatedBy, lets_in_until = l.ExpiresAt, revoked = l.RevokedAt,
            last_used = l.LastUsedAt, uses = l.Uses, alive = l.AliveAt(DateTime.UtcNow),
        }).ToList(),
    };
}
