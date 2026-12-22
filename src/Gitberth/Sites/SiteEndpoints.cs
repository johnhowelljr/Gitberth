using Gitberth.Agents;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Sources;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace Gitberth.Sites;

/// <summary>
/// The sites, for scripts (an API token, as Bearer):
/// <list type="bullet">
/// <item>GET /api/v1/sites (?search=, ?page=): the sites, a page at a time (Read).</item>
/// <item>GET /api/v1/sites/{name}: one, with its versions (Read).</item>
/// <item>POST /api/v1/sites: a new site from the archive in <c>file</c> (curl -F file=@site.zip), named after it, or as
/// ?name= says (Operate); POST /api/v1/sites/{name}: that site's new version, or a new site with that name (Operate). Each
/// answers the site's address. An upload that's a project (a package.json, a Dockerfile…) becomes an app with the name,
/// which takes Admin, as making an app does; ?wait=true waits for its first deploy.</item>
/// <item>POST /api/v1/sites/{name}/rollback?version=ID: back to a version Gitberth keeps (Operate).</item>
/// <item>DELETE /api/v1/sites/{name}: the site and its versions, or an app's site name (the app stays) (Operate).</item>
/// </list>
/// </summary>
public static class SiteEndpoints
{
    public const string Path = AgentPaths.ApiV1 + "/sites";

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup(Path).RequireAuthorization(ApiTokenHandler.Policy).DisableAntiforgery();
        api.MapGet("", ListAsync);
        api.MapGet("/{name}", GetAsync);
        api.MapPost("", (HttpContext context, SiteService sites, UploadStore store, AgentContext agents, Audit.AuditLog audit, ToolDenials denials, ILoggerFactory loggers) =>
            UploadAsync(context, null, sites, store, agents, audit, denials, loggers));
        api.MapPost("/{name}", (HttpContext context, string name, SiteService sites, UploadStore store, AgentContext agents, Audit.AuditLog audit, ToolDenials denials,
            ILoggerFactory loggers) => UploadAsync(context, name, sites, store, agents, audit, denials, loggers));
        api.MapPost("/{name}/rollback", RollBackAsync);
        api.MapPost("/{name}/move", MoveAsync);
        api.MapDelete("/{name}", DeleteAsync);
    }

    /// <summary>The page's curl line for a site's new version (or a new site), with a placeholder for the token (never a real one).</summary>
    public static string CurlLine(string root, string? name) =>
        $"curl -X POST -H \"Authorization: Bearer $GITBERTH_TOKEN\" -F file=@site.zip {root.TrimEnd('/')}{Path}{(name is null ? "" : "/" + Uri.EscapeDataString(name))}";

    private static async Task ListAsync(HttpContext context, SiteService sites, Audit.AuditLog audit, ToolDenials denials)
    {
        if (!await MayAsync(context, ApiAccess.Read, "list the sites", audit, denials)) return;
        var page = int.TryParse(context.Request.Query["page"], out var p) ? p : 1;
        var size = int.TryParse(context.Request.Query["page_size"], out var s) ? s : SiteService.PageSize;
        // ?sort=changed|name|serves|expires and ?dir=asc|desc, as the Sites page's columns sort.
        var sort = Enum.TryParse<SiteSort>(context.Request.Query["sort"], ignoreCase: true, out var by) && Enum.IsDefined(by) ? by : SiteSort.Changed;
        var descending = context.Request.Query["dir"].ToString() is { Length: > 0 } dir ? dir == "desc" : SiteService.StartsDescending(sort);
        var found = await sites.ListAsync(context.Request.Query["search"], page, size, sort, descending, context.RequestAborted);
        var domains = await sites.DomainsAsync(context.RequestAborted);
        await WriteAsync(context, new
        {
            domain = domains.Count > 0 ? domains[0] : null,
            domains,
            total = found.Total, page = found.Page, page_size = found.PageSize,
            sites = found.Sites.Select(Json).ToList(),
        });
    }

    private static async Task GetAsync(HttpContext context, string name, SiteService sites, Audit.AuditLog audit, ToolDenials denials)
    {
        if (!await MayAsync(context, ApiAccess.Read, "read a site", audit, denials)) return;
        if (await sites.GetAsync(name, context.RequestAborted) is not { } site)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status404NotFound, $"There's no site called {name}.");
            return;
        }
        await WriteAsync(context, new
        {
            site = Json(site.Summary),
            versions = site.Versions.Select(v => VersionJson(v, v.Id == site.Summary.Current?.Id)).ToList(),
        });
    }

    private static async Task UploadAsync(HttpContext context, string? name, SiteService sites, UploadStore store, AgentContext agents, Audit.AuditLog audit,
        ToolDenials denials, ILoggerFactory loggers)
    {
        var ct = context.RequestAborted;
        if (!await MayAsync(context, ApiAccess.Operate, "an upload to the sites", audit, denials)) return;
        var caller = ApiCaller.From(context.User)!;
        using var scope = Audit.AuditScope.Begin(caller.Actor);
        var domains = await sites.DomainsAsync(ct);
        if (domains.Count == 0)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status409Conflict, "Sites have no domain yet: a person chooses one in Gitberth's Settings › Sites first.");
            return;
        }
        // ?domain=example.org puts a new site under that one of the sites' domains; a name given with one (blog.example.org) says it too.
        var domain = context.Request.Query["domain"].ToString() is { Length: > 0 } wanted ? DomainNames.Normalize(wanted) ?? wanted.Trim() : null;
        var askedName = context.Request.Query["name"].ToString() is { Length: > 0 } asked ? asked : null;
        // ?replace=3fa9.example.net, or the whole address an earlier answer gave (https://3fa9.example.net/): that site's files
        // are replaced by a new version. It's never made anew: a site that's gone (deleted, or at the end of its time to
        // live) is a 404, so a script doesn't put up a new site where it meant to replace one.
        var replace = context.Request.Query["replace"].ToString() is { Length: > 0 } replacing ? replacing : null;
        if (replace is not null)
        {
            if (name is not null || askedName is not null)
            {
                await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Give ?replace= or the site's name, not both.");
                return;
            }
            var (target, under, problem) = ReplaceTarget(replace, domains);
            if (problem is not null)
            {
                await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, problem);
                return;
            }
            if (await sites.GetAsync(target!, ct) is not { } existing || existing.Summary.Domain != under)
            {
                await AgentPaths.WriteErrorAsync(context, StatusCodes.Status404NotFound,
                    $"There's no site at {target}.{under} to replace: it may have been deleted, or gone at the end of its time to live. Leave out ?replace= to put up a new one.");
                return;
            }
            (name, domain) = (target, under);
        }
        name ??= askedName;
        if (name is not null)
        {
            var typed = SiteNames.Normalize(name);
            domain ??= domains.OrderByDescending(d => d.Length).FirstOrDefault(d => typed.EndsWith("." + d, StringComparison.Ordinal));
            name = SiteNames.Normalize(name, domain ?? domains[0]);
            if (SiteNames.Problem(name) is { } problem)
            {
                await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, problem);
                return;
            }
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
        if (UploadEndpoints.Boundary(context.Request) is not { } boundary)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Send the archive as a form upload: curl -F file=@site.zip ….");
            return;
        }
        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersLengthLimit = 16 * 1024 };
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null && UploadEndpoints.FieldName(section) != "file")
            await section.Body.CopyToAsync(Stream.Null, ct);
        if (section is null || UploadEndpoints.FileName(section) is not { } fileName)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "No file came with the upload: send it as file (curl -F file=@site.zip …).");
            return;
        }
        try
        {
            var staged = await store.ReceiveArchiveAsync(fileName, section.Body, ct);
            var put = await sites.PutAsync(staged, name, caller.May(ApiAccess.Admin), domain, replace: replace is not null, ct: ct);
            var wait = context.Request.Query["wait"].ToString() is "true" or "1";
            await WriteAsync(context, new
            {
                site = Json(put.Site),
                created = put.Created,
                unchanged = put.Unchanged,
                deployment_id = put.DeploymentId,
                deploy = wait && put.DeploymentId is int id ? await agents.WaitForDeployAsync(id, ct) : null,
                message = put.Message,
            });
        }
        catch (UploadRefusedException ex)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (SiteGoneException ex)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status404NotFound, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status409Conflict, ex.Message);
        }
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            loggers.CreateLogger("Gitberth.Sites").LogWarning(ex, "A site's upload couldn't be written");
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status507InsufficientStorage, "The upload couldn't be written here: " + ex.Message.TrimEnd('.') + ".");
        }
    }

    private static async Task RollBackAsync(HttpContext context, string name, SiteService sites, Audit.AuditLog audit, ToolDenials denials)
    {
        if (!await MayAsync(context, ApiAccess.Operate, "rolling a site back", audit, denials)) return;
        using var scope = Audit.AuditScope.Begin(ApiCaller.From(context.User)!.Actor);
        if (!int.TryParse(context.Request.Query["version"], out var version))
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Say which version: ?version=ID, as GET /api/v1/sites/{name} lists them.");
            return;
        }
        if (await sites.RollBackAsync(name, version, context.RequestAborted) is { } why)
        {
            await AgentPaths.WriteErrorAsync(context, why.StartsWith("There's no site", StringComparison.Ordinal) ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict, why);
            return;
        }
        var site = await sites.GetAsync(name, context.RequestAborted);
        await WriteAsync(context, new { site = site is null ? null : Json(site.Summary), message = $"{name} serves that version again." });
    }

    private static async Task MoveAsync(HttpContext context, string name, SiteService sites, Audit.AuditLog audit, ToolDenials denials)
    {
        if (!await MayAsync(context, ApiAccess.Operate, "moving a site", audit, denials)) return;
        using var scope = Audit.AuditScope.Begin(ApiCaller.From(context.User)!.Actor);
        if (context.Request.Query["domain"].ToString() is not { Length: > 0 } wanted)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Say where to: ?domain=example.org, one of the domains GET /api/v1/sites lists.");
            return;
        }
        if (await sites.MoveAsync(name, DomainNames.Normalize(wanted) ?? wanted.Trim(), context.RequestAborted) is { } why)
        {
            await AgentPaths.WriteErrorAsync(context, why.StartsWith("There's no site", StringComparison.Ordinal) ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict, why);
            return;
        }
        var site = await sites.GetAsync(name, context.RequestAborted);
        await WriteAsync(context, new { site = site is null ? null : Json(site.Summary), message = site?.Summary.Address is { } at ? $"{name} is at {at} now." : $"{name} moved." });
    }

    private static async Task DeleteAsync(HttpContext context, string name, SiteService sites, Audit.AuditLog audit, ToolDenials denials)
    {
        if (!await MayAsync(context, ApiAccess.Operate, "deleting a site", audit, denials)) return;
        using var scope = Audit.AuditScope.Begin(ApiCaller.From(context.User)!.Actor);
        if (await sites.DeleteAsync(name, context.RequestAborted) is { } why)
        {
            await AgentPaths.WriteErrorAsync(context, why.StartsWith("There's no site", StringComparison.Ordinal) ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict, why);
            return;
        }
        await WriteAsync(context, new { deleted = name, message = $"{name} is gone: its address doesn't answer any more." });
    }

    /// <summary>
    /// The site ?replace= names, by its host (3fa9.example.net) or its whole address (https://3fa9.example.net/...): its
    /// name and the domain it's under, which has to be one of the sites' domains; or why it can't be.
    /// </summary>
    internal static (string? Name, string? Domain, string? Problem) ReplaceTarget(string replace, IReadOnlyList<string> domains)
    {
        var host = SiteNames.Normalize(replace);
        if (host.IndexOf('/') is var slash and >= 0) host = host[..slash];
        if (host.IndexOf(':') is var colon and >= 0) host = host[..colon];
        var under = domains.OrderByDescending(d => d.Length).FirstOrDefault(d => host.EndsWith("." + d, StringComparison.Ordinal));
        if (under is null)
            return (null, null, $"{replace.Trim()} isn't an address under the sites' domains ({string.Join(", ", domains)}): give the address an earlier answer had, like https://3fa9.{domains[0]}.");
        var name = host[..^(under.Length + 1)];
        if (SiteNames.Problem(name) is not null)
            return (null, null, $"{replace.Trim()} isn't a site's address: a site is one name right under the domain, like 3fa9.{under}.");
        return (name, under, null);
    }

    // ---- JSON ----

    internal static object Json(SiteSummary s) => new
    {
        name = s.Name,
        domain = s.Domain,
        address = s.Address,
        kind = s.IsApp ? "app" : "files",
        app = s.AppId is null ? null : new { name = s.AppName, key = s.AppKey },
        version = s.Current is { } v ? VersionJson(v, current: true) : null,
        versions = s.Versions,
        created_at = s.CreatedAt,
        updated_at = s.UpdatedAt,
        visited_at = s.VisitedAt,
        expires_at = s.Expires?.At,
    };

    private static object VersionJson(SiteVersion v, bool current) => new
    {
        id = v.Id, sha = v.Sha, file = v.FileName, size = v.Size, files = v.Files, by = v.By, at = v.CreatedAt, current,
    };

    private static async Task WriteAsync(HttpContext context, object value)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(ToolJson.Write(value), context.RequestAborted);
    }

    // The token's access against what's needed; a refusal is a 403 with what's needed, recorded at most once a minute per token.
    private static async Task<bool> MayAsync(HttpContext context, ApiAccess needed, string what, Audit.AuditLog audit, ToolDenials denials)
    {
        var caller = ApiCaller.From(context.User)!;
        // Its access, and its user's role (Security.Rights): reading sites is seeing, the rest is changing them.
        var act = needed == ApiAccess.Read ? Security.Act.See : Security.Act.ChangeApps;
        if (caller.May(needed, act)) return true;
        var message = caller.May(needed)
            ? $"The token {caller.Name} is {caller.UserName}'s: {Security.Rights.Refusal(caller.Who, act)}"
            : $"The token {caller.Name} has {caller.Access} access, and {what} needs {needed}. " +
            $"A person can make a token with {needed} access in Gitberth's Settings › AI agents and API.";
        if (denials.ShouldRecord(caller.TokenId, "sites") is int unrecorded)
            audit.Record(new Audit.AuditEntry("auth.token.denied", $"Refused {what} to the token {caller.Name}: it has {caller.Access} access, and it needs {needed}."
                + (unrecorded > 0 ? $" It was refused {unrecorded} more time{(unrecorded == 1 ? "" : "s")} since the last entry about it, not recorded one by one." : ""))
            {
                Actor = caller.Actor, Outcome = Audit.AuditOutcome.Denied, Target = "sites",
            });
        await AgentPaths.WriteErrorAsync(context, StatusCodes.Status403Forbidden, message);
        return false;
    }
}
