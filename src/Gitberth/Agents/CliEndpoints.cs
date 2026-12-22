using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Agents;

/// <summary>
/// What the <c>gitberth</c> command line (src/Gitberth.Cli) reads besides the tools, for any script too:
/// <list type="bullet">
/// <item>GET /api/v1/whoami: the token's own name, access and expiry, its user and their role, and Gitberth's version and address (any token).</item>
/// <item>GET /api/v1/apps/{name}/env?environment=production|preview|&lt;environment&gt;: an app's variables as a deploy of that environment
/// gets them (its own, then the shared ones that reach it), each secret one by name only (Read). With &amp;secrets=true,
/// the secret ones' values too: Admin only, never a Read or Operate token's nor a Viewer's (403, in the audit log), and every such read is
/// in the audit log under the token's name, with the variables' names and never their values.</item>
/// </list>
/// They aren't tools, so an AI agent over MCP is never handed a secret value by them.
/// </summary>
public static class CliEndpoints
{
    public const string WhoAmIPath = AgentPaths.ApiV1 + "/whoami";

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup(AgentPaths.ApiV1).RequireAuthorization(ApiTokenHandler.Policy).DisableAntiforgery();
        api.MapGet("/whoami", WhoAmIAsync);
        api.MapGet("/apps/{name}/env", EnvAsync);
    }

    private static async Task WhoAmIAsync(HttpContext context, AgentContext agents, ApiTokens tokens)
    {
        var ct = context.RequestAborted;
        // Never null here: the group's policy lets only a good token's principal in (see UploadEndpoints.ApiAsync).
        var caller = ApiCaller.From(context.User)!;
        var token = (await tokens.ListAsync(ct)).FirstOrDefault(t => t.Id == caller.TokenId);
        await WriteAsync(context, new
        {
            token = caller.Name,
            access = caller.Access.ToString(),
            user = caller.UserName,
            role = caller.UserName is null ? null : caller.Role.ToString(),
            expires_at = token?.ExpiresAt,
            version = AppVersion.Number,
            address = await agents.RootAsync(ct),
        });
    }

    /// <summary>One variable as the env endpoint gives it: its value null when it's secret and the values weren't asked for (or allowed).</summary>
    internal sealed record EnvLine(string Name, string? Value, bool Secret, bool BuildTime, string From);

    private static async Task EnvAsync(HttpContext context, string name, AgentContext agents, IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector,
        AuditLog audit, ToolDenials denials)
    {
        var ct = context.RequestAborted;
        var caller = ApiCaller.From(context.User)!;
        // production, preview, or one of the app's environments that last (staging) by its name.
        var asked = context.Request.Query["environment"].ToString().Trim().ToLowerInvariant();
        var environment = asked switch
        {
            "" or "production" => "production",
            "preview" or "previews" => "preview",
            _ when Previews.EnvironmentNames.Problem(asked) is null => asked,
            _ => null,
        };
        if (environment is null)
        {
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The environment is production, preview, or the name of one of the app's environments (staging).");
            return;
        }
        var secrets = context.Request.Query["secrets"].ToString() is "true" or "1";
        // The values Gitberth keeps secret go to an Admin token alone, as everything an Admin token can do already reaches
        // them (a new app's container sees the host); a Read or Operate token's refusal is in the audit log.
        if (secrets && !caller.May(ApiAccess.Admin, Security.Act.SeeSecrets))
        {
            var message = caller.May(ApiAccess.Admin)
                ? $"The token {caller.Name} is {caller.UserName}'s: {Security.Rights.Refusal(caller.Who, Security.Act.SeeSecrets)}"
                : $"The token {caller.Name} has {caller.Access} access, and reading secret variables' values needs Admin. " +
                "A person can make a token with Admin access in Gitberth's Settings › AI agents and API.";
            if (denials.ShouldRecord(caller.TokenId, "env secrets") is int unrecorded)
                audit.Record(new AuditEntry("auth.token.denied", $"Refused the secret variables of {name} to the token {caller.Name}: it has {caller.Access} access, and it needs Admin."
                    + (unrecorded > 0 ? $" It was refused {unrecorded} more time{(unrecorded == 1 ? "" : "s")} since the last entry about it, not recorded one by one." : ""))
                {
                    Actor = caller.Actor, Outcome = AuditOutcome.Denied, Target = "env secrets",
                });
            await AgentPaths.WriteErrorAsync(context, StatusCodes.Status403Forbidden, message);
            return;
        }
        AppView view;
        try
        {
            view = await agents.AppAsync(name, ct);
        }
        catch (ToolError e)
        {
            await AgentPaths.WriteErrorAsync(context, e.Status, e.Message);
            return;
        }
        List<EnvLine> lines;
        try
        {
            lines = await LinesAsync(context.RequestServices, view, environment switch
            {
                "production" => EnvTarget.Production,
                "preview" => EnvTarget.Preview,
                _ => EnvTarget.For(environment),
            }, dbFactory, protector, ct);
        }
        catch (ToolError e)
        {
            await AgentPaths.WriteErrorAsync(context, e.Status, e.Message);
            return;
        }
        var title = view.Summary.Title;
        if (secrets)
        {
            var given = lines.Where(l => l.Secret).Select(l => l.Name).Distinct(StringComparer.Ordinal).ToList();
            audit.Record(new AuditEntry("app.env.secrets.read", given.Count == 0
                ? $"Read {title}'s variables for {environment} with their secret values (it has none) to the token {caller.Name}."
                : $"Gave the values of {given.Count} secret variable{(given.Count == 1 ? "" : "s")} of {title} for {environment} to the token {caller.Name}: {string.Join(", ", given)}.")
            {
                Actor = caller.Actor, AppId = view.Summary.AppId, AppName = title, Container = view.Summary.Key, Target = environment,
            });
        }
        else
        {
            lines = lines.Select(l => l.Secret ? l with { Value = null } : l).ToList();
        }
        await WriteAsync(context, new
        {
            app = title,
            key = view.Summary.Key,
            environment,
            secrets,
            variables = lines.Select(l => new
            {
                name = l.Name, value = l.Value, secret = l.Secret ? true : (bool?)null, build_time = l.BuildTime ? true : (bool?)null, from = l.From,
            }).ToList(),
        });
    }

    /// <summary>
    /// The app's variables for production or previews, with every value (the caller drops the secret ones' when they weren't
    /// asked for): a Git, upload or Compose app's as its deploy takes them (its own, a Production or Preview value winning
    /// over an All one, empty ones not set; then the shared variables that reach it, less the names it sets itself), and any
    /// other app's from its container (its own variables, not its image's).
    /// </summary>
    internal static Task<List<EnvLine>> LinesAsync(IServiceProvider services, AppView view, bool preview, IDbContextFactory<GitberthDb> dbFactory,
        SecretProtector protector, CancellationToken ct) =>
        LinesAsync(services, view, EnvTarget.Of(preview), dbFactory, protector, ct);

    /// <summary>The same for a deploy of <paramref name="target"/>: production's, a preview's, or one environment's (staging).</summary>
    internal static async Task<List<EnvLine>> LinesAsync(IServiceProvider services, AppView view, EnvTarget target, IDbContextFactory<GitberthDb> dbFactory,
        SecretProtector protector, CancellationToken ct)
    {
        var title = view.Summary.Title;
        var preview = target.NotProduction;
        if (view.Row is { Deployed: true } row)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // An environment's own row takes its app's variables for it; a preview's, its app's for previews.
            var info = row.IsPreview ? await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == row.Id, ct) : null;
            if (info is { IsEnvironment: true, Environment: { } own1 } && !target.Owns(EnvScope.Environment, own1))
                throw ToolError.Conflict($"{title} is the {own1} environment: it takes its app's variables for {own1}. Ask for the {own1} environment, or name its app.");
            if (row.IsPreview && info is not { IsEnvironment: true } && target.Scope != EnvScope.Preview)
                throw ToolError.Conflict($"{title} is a preview: it takes its app's variables for previews. Ask for the preview environment, or name its app.");
            if (preview && !row.IsPreview && row.Source != AppSource.Git)
                throw ToolError.Conflict($"{title} isn't deployed from a repo, so it has no {(target.Scope == EnvScope.Environment ? "environments" : "previews")}: leave the environment at production.");
            if (target.Scope == EnvScope.Environment && !row.IsPreview
                && !await db.Previews.AsNoTracking().AnyAsync(p => p.ParentAppId == row.Id && p.Kind == PreviewKind.Environment && p.Environment == target.Environment, ct))
                throw ToolError.NotFound($"{title} has no environment called {target.Environment}.");
            var owner = await db.Apps.AsNoTracking().Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == (row.ParentAppId ?? row.Id), ct)
                ?? throw ToolError.NotFound($"There's no app called {title} any more.");
            var own = EnvScopes.ForDeploy(owner.EnvVars, target)
                .Select(v => (Var: v, Value: protector.TryUnprotect(v.ProtectedValue)))
                .Where(x => x.Value.Length > 0)
                .Select(x => new EnvLine(x.Var.Key, x.Value, x.Var.IsSecret || Masking.IsSecret(x.Var.Key, x.Value), x.Var.BuildTime, "app"))
                .ToList();
            var lines = new List<EnvLine>(own);
            if (services.GetService<SharedVariables.SharedStore>() is { } shared)
            {
                var taken = (await shared.ForDeployAsync(owner.Id, target, own.Select(l => l.Name).ToHashSet(StringComparer.Ordinal), ct)).Values;
                lines.AddRange(taken.Select(s => new EnvLine(s.Key, s.Value, s.IsSecret, s.BuildTime, "shared")));
            }
            return lines;
        }
        if (preview) throw ToolError.Conflict($"{title} isn't deployed from a repo, so it has no previews: leave the environment at production.");
        var settings = services.GetService<AppSettingsService>()
            ?? throw ToolError.Conflict($"{title}'s variables can't be read here.");
        SettingsView? loaded;
        try
        {
            loaded = await settings.LoadAsync(view.Summary.Key, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ToolError)
        {
            throw ToolError.Conflict($"{title}'s variables couldn't be read: {ex.Message.TrimEnd('.')}.");
        }
        if (loaded is null) throw ToolError.NotFound($"There's no app called {title} any more.");
        var secretKeys = loaded.Options.SecretKeys;
        return loaded.Container.Env.Where(e => !e.FromImage)
            .Select(e => new EnvLine(e.Key, e.Value, e.Secret || Masking.IsSecret(e.Key, e.Value, secretKeys), e.BuildTime, "app"))
            .ToList();
    }

    private static async Task WriteAsync(HttpContext context, object value)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(ToolJson.Write(value), context.RequestAborted);
    }
}
