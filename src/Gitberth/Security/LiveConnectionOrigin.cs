namespace Gitberth.Security;

/// <summary>
/// The UI's live connection (/_blazor: its negotiate, its WebSocket, its long polling) refused to other sites' pages: a
/// request whose Origin isn't Gitberth's own address (<see cref="Workbench.TerminalEndpoint.SameOrigin"/>, the terminal's
/// rule) is answered 403 before SignalR sees it. A browser sends Gitberth's sign-in cookie along with a page of another
/// site that's the same site to it (an app on another port of Gitberth's host: a cookie goes to every port; a site under a
/// guest pass's domain), so without this such a page could open a circuit as the one signed in and drive the UI. A
/// request without an Origin goes on (a same-origin GET, or no browser's): its cookie is the sign-in's own check.
/// </summary>
public static class LiveConnectionOrigin
{
    public const string Path = "/_blazor";

    public static async Task Middleware(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase)
            && context.Request.Headers.Origin.Count > 0 && !Workbench.TerminalEndpoint.SameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Refused: Gitberth's pages connect from Gitberth's own address only.", context.RequestAborted);
            return;
        }
        await next(context);
    }
}
