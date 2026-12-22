using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Diagnostics;

namespace Gitberth.Protection;

/// <summary>
/// What Gitberth answers its edge about password protection, at the marker host <see cref="Public.MarkerHosts.Protect"/>
/// (only the edge's configuration sends it, with the key only that configuration has: <see cref="EdgeHeader"/>). The edge
/// says which guard it asks about (<see cref="GuardHeader"/>), the visitor's address as Cloudflare gave it, the scheme and
/// the address asked for:
/// <list type="bullet">
/// <item><c>/check</c>: before every request (nginx's auth_request, its answer kept a few seconds): 200 lets it through,
/// 401 sends the visitor the page;</item>
/// <item><c>/page</c>: the password page, answered 401;</item>
/// <item><c>/form</c>: the page's form (<see cref="ProtectionPage.FormPath"/> on the protected address): the right
/// password sets the cookie and goes on to where the visitor was going;</item>
/// <item><c>/share</c>: an address opened with a share link's token: the cookie, and the same address without it.</item>
/// </list>
/// </summary>
public static class ProtectionGate
{
    /// <summary>The edge's key, on every request it makes here.</summary>
    public const string EdgeHeader = "X-Gitberth-Edge";

    /// <summary>The guard the request is about (a12, s5), from the edge's configuration, never from the visitor.</summary>
    public const string GuardHeader = "X-Gitberth-Guard";

    /// <summary>The visitor's address (Cloudflare's CF-Connecting-IP, else the connection's), the scheme and the address asked for.</summary>
    public const string IpHeader = "X-Gitberth-Ip";

    /// <summary>
    /// Who connected to the edge ($remote_addr): the visitor's address in <see cref="IpHeader"/> counts only when that's
    /// cloudflared (<see cref="TunnelPeers"/>), else this one does.
    /// </summary>
    public const string PeerHeader = "X-Gitberth-Peer";

    public const string ProtoHeader = "X-Gitberth-Proto";

    public const string UriHeader = "X-Gitberth-Uri";

    /// <summary>The host the visitor asked for, as the gate's server matched it ($host): a cookie and a share link are for one host.</summary>
    public const string HostHeader = "X-Gitberth-Host";

    public static async Task AnswerAsync(HttpContext context)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } pages) pages.Enabled = false;
        var request = context.Request;
        var ct = context.RequestAborted;
        var keys = context.RequestServices.GetRequiredService<ProtectionKeys>();
        var given = request.Headers[EdgeHeader].ToString();
        var edgeKey = await keys.EdgeKeyAsync(ct);
        if (given.Length == 0 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(edgeKey)))
        {
            Bare(context, StatusCodes.Status403Forbidden);
            return;
        }
        var guard = request.Headers[GuardHeader].ToString();
        if (ProtectionCookie.ParseGuard(guard) is null)
        {
            Bare(context, StatusCodes.Status404NotFound);
            return;
        }
        var service = context.RequestServices.GetRequiredService<ProtectionService>();
        var secure = string.Equals(request.Headers[ProtoHeader].ToString(), "https", StringComparison.OrdinalIgnoreCase);
        var uri = request.Headers[UriHeader].ToString();
        var host = request.Headers[HostHeader].ToString();
        switch (request.Path.Value ?? "")
        {
            case "/check":
            {
                var bypass = ProtectionService.BypassHeaders.Select(h => request.Headers[h].ToString()).FirstOrDefault(v => v.Length > 0);
                var answer = await service.CheckAsync(guard, host, request.Cookies[ProtectionCookie.Name], bypass, request.Headers[ProtectionService.SetCookieHeader].ToString(), secure, ct);
                if (answer.SetCookie is { } cookie) context.Response.Headers.SetCookie = cookie;
                Bare(context, answer.Pass ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized);
                return;
            }
            case "/page":
                await PageAsync(context, await service.NameAsync(guard, ct), null, uri, StatusCodes.Status401Unauthorized);
                return;
            case "/form":
                await FormAsync(context, service, guard, host, secure);
                return;
            case "/share":
            {
                var (token, rest) = ShareToken(uri);
                var cookie = await service.UseShareAsync(guard, host, token, secure, ct);
                if (cookie is null)
                {
                    await PageAsync(context, await service.NameAsync(guard, ct), ProtectionPage.ShareWords, rest, StatusCodes.Status401Unauthorized);
                    return;
                }
                context.Response.Headers.SetCookie = cookie;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = ProtectionPage.Next(rest);
                return;
            }
            default:
                Bare(context, StatusCodes.Status404NotFound);
                return;
        }
    }

    // The page's form: GET shows the page; POST tries the password, from the page's own address only.
    private static async Task FormAsync(HttpContext context, ProtectionService service, string guard, string host, bool secure)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (!HttpMethods.IsPost(request.Method))
        {
            await PageAsync(context, await service.NameAsync(guard, ct), null, "/", StatusCodes.Status200OK);
            return;
        }
        string? password = null, next = null;
        if (request.HasFormContentType && (request.ContentLength ?? 0) <= 16 * 1024)
        {
            var form = await request.ReadFormAsync(ct);
            password = form["password"].ToString();
            next = form["next"].ToString();
        }
        // A password sent from another site's page isn't tried: it would count against the visitor's address.
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != "null" && !string.Equals(origin, $"https://{host}", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(origin, $"http://{host}", StringComparison.OrdinalIgnoreCase))
        {
            await PageAsync(context, await service.NameAsync(guard, ct), "This password wasn't tried: it was sent from another site's page.", next, StatusCodes.Status403Forbidden);
            return;
        }
        var address = await service.VisitorAsync(request.Headers[IpHeader].ToString(), request.Headers[PeerHeader].ToString(), ct);
        var answer = await service.TryPasswordAsync(guard, host, password, address, secure, ct);
        switch (answer.Result)
        {
            case PasswordResult.SignedIn:
                context.Response.Headers.SetCookie = answer.SetCookie;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.StatusCode = StatusCodes.Status303SeeOther;
                context.Response.Headers.Location = ProtectionPage.Next(next);
                return;
            case PasswordResult.Wrong:
                await PageAsync(context, answer.Name, ProtectionPage.WrongWords, next, StatusCodes.Status401Unauthorized);
                return;
            case PasswordResult.Throttled:
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling(answer.Wait!.Value.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await PageAsync(context, answer.Name, ProtectionPage.ThrottledWords(answer.Wait.Value), next, StatusCodes.Status429TooManyRequests);
                return;
            case PasswordResult.Busy:
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling((answer.Wait ?? TimeSpan.FromSeconds(10)).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await PageAsync(context, answer.Name, ProtectionPage.BusyWords, next, StatusCodes.Status429TooManyRequests);
                return;
            default:
                Bare(context, StatusCodes.Status404NotFound);
                return;
        }
    }

    /// <summary>
    /// A share link's token from the address asked for (Vercel's _vercel_share or Gitberth's _gitberth_share), and the
    /// address without it, the rest of its query kept in order.
    /// </summary>
    internal static (string? Token, string Without) ShareToken(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return (null, "/");
        var q = uri.IndexOf('?');
        if (q < 0) return (null, uri);
        string? token = null;
        var kept = new List<string>();
        foreach (var part in uri[(q + 1)..].Split('&'))
        {
            var eq = part.IndexOf('=');
            var name = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            if (ProtectionService.ShareParameters.Contains(name, StringComparer.Ordinal))
            {
                token ??= eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                continue;
            }
            if (part.Length > 0) kept.Add(part);
        }
        return (token, uri[..q] + (kept.Count > 0 ? "?" + string.Join('&', kept) : ""));
    }

    private static async Task PageAsync(HttpContext context, string? name, string? problem, string? next, int status)
    {
        if (name is null)
        {
            Bare(context, StatusCodes.Status404NotFound);
            return;
        }
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        response.Headers["Referrer-Policy"] = "same-origin";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        var bytes = Encoding.UTF8.GetBytes(ProtectionPage.Html(name, problem, next ?? "/"));
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsHead(context.Request.Method)) return;
        await response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private static void Bare(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        context.Response.ContentLength = 0;
    }
}
