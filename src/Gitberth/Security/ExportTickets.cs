using Gitberth.Workbench;

namespace Gitberth.Security;

/// <summary>
/// The audit log's and the apps' logs' downloads, each with a one-time ticket from the page it's clicked on (good once,
/// within 30 seconds, for the one signed in), as an app's files' downloads are. The page's live connection needs the
/// sign-in's key (<see cref="LiveKey"/>), so a copy of the cookie alone downloads nothing.
/// </summary>
public static class ExportTickets
{
    public const string Parameter = "ticket";

    /// <summary>Who a ticket given on a page is for: the one signed in, as the audit log names them.</summary>
    public static string User => Audit.AuditScope.Current is { Kind: Audit.AuditActorKind.User } actor ? actor.Name : AdminAuthService.UserName;

    /// <summary>A download's address (relative, as the pages' are) with a ticket of its own for <paramref name="user"/>.</summary>
    public static string For(WorkbenchTickets tickets, string user, string url)
    {
        var path = "/" + url.Split('?', 2)[0].TrimStart('/');
        return url + (url.Contains('?') ? "&" : "?") + Parameter + "=" + Uri.EscapeDataString(tickets.Issue(TicketKind.Export, user, "", "", path));
    }

    /// <summary>Whether a download of <paramref name="path"/> comes with its own ticket: refused, and said, when it doesn't.</summary>
    public static async Task<bool> AllowsAsync(HttpContext context, WorkbenchTickets tickets, string path)
    {
        if (context.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } user }
            && tickets.Take(context.Request.Query[Parameter], TicketKind.Export, user) is { Details: string bound } && bound == path)
            return true;
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("That download's link was for one use, within 30 seconds: download it again from its page.", context.RequestAborted);
        return false;
    }
}
