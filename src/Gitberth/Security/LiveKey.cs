namespace Gitberth.Security;

/// <summary>
/// The sign-in's key (<see cref="AdminAuthService.Keyed"/>) required where a page's work is done: on the UI's live
/// connection (/_blazor's negotiate, its WebSocket and its long polling), and on a backup file's upload. A request there
/// signed in as the admin, without the key its cookie was given with, is answered 401 before anything else sees it. The
/// browser sends Gitberth's cookie to an app published on another port of its host, never the storage the key is in: an
/// app that copies the cookie, even from the browser's own address (through a forwarder on the same machine: Docker
/// Desktop, WSL's port forwarding, a local proxy), gets no page that works (the security review of 2026-12-17). A page's
/// GET carries no key: it shows nothing of the admin's until its live connection runs. A guest's sign-in has none (its
/// cookie is the pass address's own, which no app gets).
/// </summary>
public static class LiveKey
{
    /// <summary>The header a page's own requests (a backup's upload) send the key in.</summary>
    public const string Header = "X-Gitberth-Key";

    /// <summary>Where the key is required.</summary>
    internal static bool Needs(PathString path) =>
        path.Equals(LiveConnectionOrigin.Path, StringComparison.OrdinalIgnoreCase)
        || path.Equals(LiveConnectionOrigin.Path + "/negotiate", StringComparison.OrdinalIgnoreCase)
        || path.Equals(Backup.BackupEndpoints.UploadPath, StringComparison.OrdinalIgnoreCase)
        // A new passkey signs its maker in without a password from then on: never on a copied cookie alone.
        || path.Equals(SignInEndpoints.AddOptionsPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(SignInEndpoints.AddPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The key a request comes with: <see cref="Header"/>, or SignalR's for the live connection (its negotiate's
    /// Authorization: Bearer, its WebSocket's access_token, as a browser's WebSocket takes no header of its own).
    /// </summary>
    internal static string? Presented(HttpRequest request)
    {
        if (request.Headers[Header].ToString() is { Length: > 0 } header) return header;
        if (request.Headers.Authorization.ToString() is { } bearer && bearer.StartsWith("Bearer ", StringComparison.Ordinal)) return bearer["Bearer ".Length..].Trim();
        return request.Query["access_token"].ToString() is { Length: > 0 } token ? token : null;
    }

    public static async Task Middleware(HttpContext context, RequestDelegate next)
    {
        if (Needs(context.Request.Path) && context.User.Identity?.IsAuthenticated == true && !Guests.GuestPasses.IsGuest(context.User)
            && !AdminAuthService.KeyMatches(context.User, Presented(context.Request)))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("This browser doesn't hold this sign-in's key: sign in to Gitberth again here.", context.RequestAborted);
            return;
        }
        await next(context);
    }
}
