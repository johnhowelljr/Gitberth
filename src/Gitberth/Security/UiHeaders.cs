namespace Gitberth.Security;

/// <summary>
/// What every response of Gitberth's tells the browser (the security review of 2026-12-17). Never in a frame
/// (X-Frame-Options DENY, CSP frame-ancestors 'none'): a browser sends Gitberth's sign-in along with a page that's the same
/// site to it (an app on another port of Gitberth's host: a cookie goes to every port; a site under a guest pass's domain),
/// so such a page could frame Gitberth's UI under buttons of its own and have the admin click Gitberth's. And no address of
/// Gitberth's in the Referer of what it links to (same-origin): a site a guest opens doesn't learn the pass's address. A
/// response that sets a policy of its own (a public page, a guest pass's prompt, a picture) replaces these with it.
/// </summary>
public static class UiHeaders
{
    public static Task Middleware(HttpContext context, RequestDelegate next)
    {
        Set(context.Response.Headers, always: true);
        // And again as the answer starts, for what took them away on the way (the error page clears every header).
        context.Response.OnStarting(() =>
        {
            Set(context.Response.Headers, always: false);
            return Task.CompletedTask;
        });
        return next(context);
    }

    private static void Set(IHeaderDictionary headers, bool always)
    {
        if (always || !headers.ContainsKey("X-Frame-Options")) headers.XFrameOptions = "DENY";
        if (always || !headers.ContainsKey("Content-Security-Policy")) headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        if (always || !headers.ContainsKey("Referrer-Policy")) headers["Referrer-Policy"] = "same-origin";
    }

    /// <summary>
    /// An upload whose form doesn't read (a field name past the reader's limit, a boundary cut short) is answered 400, not
    /// with the error page: a page could have Gitberth answer that, on its own, into a frame (the verification of the
    /// security fixes, 2026-12-18).
    /// </summary>
    public static async Task MalformedUploads(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (InvalidDataException) when (!context.Response.HasStarted
            && (context.Request.ContentType ?? "").StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("The upload's form couldn't be read. Reload the page and try again.", context.RequestAborted);
        }
    }
}
