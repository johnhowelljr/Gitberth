using Gitberth.Agents;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Gitberth;

/// <summary>
/// Every endpoint Gitberth maps besides its pages and static files, in one place: each asks <see cref="Rights"/> for its act
/// (a policy, or <see cref="ChecksActAttribute"/> where it checks the sign-in itself to answer an upload plainly), takes an
/// API token (whose user's role bounds it), or is anonymous on purpose (hooks signed by their senders, the health check, the
/// status page). A unit test goes over every one, so a new endpoint can't forget.
/// </summary>
public static class GitberthEndpoints
{
    public static void Map(WebApplication app)
    {
        // GitHub's webhook (instant deploys): anonymous, signed by GitHub with Gitberth's secret instead of a sign-in or a form token.
        // Every method is mapped, so its host answers a bare status code and never shows Gitberth's pages.
        GitHubWebhookEndpoint.Map(app);
        // GitLab's project hooks (instant deploys of GitLab projects): anonymous, with the secret token Gitberth set on the hook.
        GitLabWebhookEndpoint.Map(app);
        // (builder A) Forgejo's, Gitea's and Bitbucket's webhooks: anonymous, signed with the secret Gitberth set on each host's hooks.
        GitHostWebhookEndpoint.Map(app);
        // Deploy hooks: anonymous too, the token in the path being the secret; every method and path under /hooks/deploy is mapped
        // for the same reason.
        DeployHookEndpoint.Map(app);

        // ---- builder A: whether Gitberth answers, and as which version: without signing in (an update waits for the new version's
        // answer; a health check of one's own can use it too).
        app.MapMethods("/healthz", ["GET", "HEAD"], () => Results.Json(new { status = "ok", version = AppVersion.Number, commit = AppVersion.Commit })).AllowAnonymous();

        // The status page on the LAN, without signing in, while it's on (a bare 404 while it's off).
        app.MapMethods("/status", ["GET", "HEAD"], (HttpContext context, Gitberth.Public.PublicPages pages) => pages.StatusAsync(context, json: false)).AllowAnonymous();
        app.MapMethods("/status.json", ["GET", "HEAD"], (HttpContext context, Gitberth.Public.PublicPages pages) => pages.StatusAsync(context, json: true)).AllowAnonymous();
        // A domain's down page as its visitors would see it, for the Domains card (signed in only).
        app.MapGet("/down-page/preview", (HttpContext context, Gitberth.Public.PublicPages pages, string? host) => pages.PreviewAsync(context, host))
            .RequireAuthorization(Rights.Policy(Act.See));

        // Signing out: anyone signed in, with the page's form token.
        app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery, Gitberth.Audit.AuditLog audit) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            var who = context.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } ? name : null;
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (who is not null) Gitberth.Audit.AuditEndpoints.SignedOut(audit, who, context);
            return Results.Redirect("/login");
        }).AllowAnonymous();

        // Signing in with Google or GitHub (anonymous: the flow's state and PKCE, bound to this browser's cookie), and with a
        // passkey (anonymous, Gitberth's own pages only); adding a passkey (the signed-in person's own, with the sign-in's key).
        SignInEndpoints.Map(app);

        // Right after a password changed: the browser that changed it swaps its sign-in for one under the new password, with
        // the one-time renewal it was given. Every other browser of that user no longer counts.
        app.MapGet("/account/renew", AdminAuthService.RenewAsync).AllowAnonymous();
        // A renewal counts once and for two minutes: a used, late or unknown one only leads back to the sign-in page. A good
        // one signs this browser in under the new password, with a sign-in that lasts past closing the browser, says so in the
        // audit log, and opens the account page, which says the password changed. It's a GET because the account page sends
        // the browser there by navigating, and the renewal in its address is worth nothing once it's been used. The handler
        // (AdminAuthService.RenewAsync) is kept with the renewals it redeems, where its tests run it as this endpoint does.

        // The audit log's export: the page's filtered view as CSV or JSON Lines, for signed-in people.
        Gitberth.Audit.AuditEndpoints.Map(app);
        // Save and restore's file: the save's download, made while it's sent, and the restore's upload (signed in only).
        Gitberth.Backup.BackupEndpoints.Map(app);
        // Import data's uploaded dump, streamed to the data folder until the dialog loads it (signed in only).
        Gitberth.Databases.DumpEndpoints.Map(app);
        // The app templates' icons, for New app's gallery (signed in only).
        Gitberth.Templates.TemplateEndpoints.Map(app);
        // ---- Builder B: an uploaded folder or archive (New app's, an app's new version; and the API's, with a token).
        UploadEndpoints.Map(app);
        Gitberth.Sites.SiteEndpoints.Map(app);
        // An app's terminal (a WebSocket) and its files' downloads and uploads: signed in, each with a one-time ticket.
        Gitberth.Workbench.TerminalEndpoint.Map(app);
        Gitberth.Workbench.FileEndpoints.Map(app);
        // ---- end of builder B's endpoints.
        // [builder B, logs that last] An app's History as text, as it's filtered (signed in only).
        Gitberth.Logs.LogEndpoints.Map(app);
        // The help's pictures and the tips' catalog (signed in only).
        Gitberth.Help.HelpEndpoints.Map(app);

        // AI agents (MCP, /mcp) and scripts (/api/v1), with an API token only: never the sign-in cookie.
        app.MapGitberthAgents();
        // The command line's own reads (the `gitberth` CLI, and scripts): the token itself, and an app's variables for an environment.
        Gitberth.Agents.CliEndpoints.Map(app);
    }
}
