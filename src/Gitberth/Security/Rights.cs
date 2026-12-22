using System.Security.Claims;
using Gitberth.Data;
using Microsoft.AspNetCore.Authorization;

namespace Gitberth.Security;

/// <summary>What can be done in Gitberth, as <see cref="Rights"/> decides it for each role. Kept by name: only ever added.</summary>
public enum Act
{
    /// <summary>Read anything but secrets: apps, logs, deploys, domains, uptime, the audit log, settings.</summary>
    See,

    /// <summary>Secret values: variables', databases' passwords, bypass secrets.</summary>
    SeeSecrets,

    /// <summary>Deploy, restart, start, stop, roll back, cancel, promote, updates, cron jobs.</summary>
    Operate,

    /// <summary>Create, change and remove apps: their settings, variables, domains, databases, previews, environments, protection.</summary>
    ChangeApps,

    /// <summary>An app's terminal and its files.</summary>
    Terminal,

    /// <summary>Gitberth's own settings (the Settings page): its servers, shared variables, notifications, guest passes.</summary>
    Settings,

    /// <summary>Save and restore, and automatic backups.</summary>
    Backups,

    /// <summary>Every person's API tokens: see them and revoke them.</summary>
    AllTokens,

    /// <summary>People: invite, change a role, reset a password, remove (Admins and below).</summary>
    Users,

    /// <summary>The same for Owners: make one, change one, reset one's password, remove one.</summary>
    Owners,

    /// <summary>One's own display name, email and password.</summary>
    OwnAccount,

    /// <summary>One's own API tokens.</summary>
    OwnTokens,

    /// <summary>
    /// The host itself: give a container access to it (a host folder, a volume a container with that access uses,
    /// privileged mode, devices, GPUs, capabilities, the host's or another container's network or namespaces, security
    /// options, sysctls), or change what runs in a container that has it, open its terminal or its files. Whoever may do
    /// this can take over the host and Gitberth (<see cref="HostReach"/>).
    /// </summary>
    Host,
}

/// <summary>Who acts: a user (by id, user name and role), or a guest signed in with a pass.</summary>
/// <param name="UserId">The user's id; null for a guest.</param>
/// <param name="Name">The user name, or "guest 3fa94c21".</param>
/// <param name="Gone">A sign-in whose user isn't here any more (removed): it may do nothing at all.</param>
public sealed record Who(int? UserId, string Name, UserRole Role, bool Guest = false, bool Gone = false)
{
    /// <summary>A guest with a pass: an Admin's rights but people, tokens, guest passes and an account of their own (their current rights).</summary>
    public static Who ForGuest(string name) => new(null, name, UserRole.Admin, Guest: true);

    /// <summary>A sign-in of a user who was removed: until it ends (on its next request, or within seconds on an open page), it may do nothing.</summary>
    public static Who ForGone(string name) => new(null, name, UserRole.Viewer, Gone: true);

    /// <summary>"Viewers", "Developers", "Admins", "Owners", or "Guests".</summary>
    public string Plural => Guest ? "Guests" : Rights.RolePlural(Role);
}

/// <summary>Thrown where a person may not do what they asked: its message says why, plainly.</summary>
public sealed class RightsException(string message) : InvalidOperationException(message);

/// <summary>
/// The one place that decides what each role may do (<see cref="Allows(Who?, Act)"/>). Everything else asks it: each page
/// (an authorization policy per act, <see cref="Policy"/>), each endpoint, each agent tool and API token
/// (<see cref="Agents.ApiCaller"/>), and the services' changes, through the person acting now (<see cref="Acting"/>, set by
/// the UI's circuit and the token's request). Background jobs act for nobody, and aren't asked.
/// </summary>
public static class Rights
{
    /// <summary>The claim a sign-in's cookie carries the user's id in.</summary>
    public const string UserIdClaim = "gitberth.uid";

    /// <summary>Whether <paramref name="who"/> may do <paramref name="act"/>. Nobody (null) may do nothing.</summary>
    public static bool Allows(Who? who, Act act) =>
        who is not null && !who.Gone && (who.Guest ? GuestAllows(act) : Allows(who.Role, act));

    /// <summary>Each role's rights.</summary>
    public static bool Allows(UserRole role, Act act) => role switch
    {
        UserRole.Owner => true,
        UserRole.Admin => act != Act.Owners,
        UserRole.Developer => act is Act.See or Act.SeeSecrets or Act.Operate or Act.ChangeApps or Act.Terminal or Act.OwnAccount or Act.OwnTokens,
        UserRole.Viewer => act is Act.See or Act.OwnAccount or Act.OwnTokens,
        _ => false,
    };

    // A guest pass keeps the rights it always had: the admin's, but people, tokens, an account of its own and the host (a
    // token, a new user or a container that reaches the host would outlast the pass; the password is changed from Gitberth's
    // own address only).
    private static bool GuestAllows(Act act) =>
        act is not (Act.Users or Act.Owners or Act.AllTokens or Act.OwnTokens or Act.OwnAccount or Act.Host) && Allows(UserRole.Admin, act);

    /// <summary>The sentence a refusal says: who may not, what, and who can change that.</summary>
    public static string Refusal(Who? who, Act act)
    {
        if (who is null) return "Sign in first.";
        if (who.Gone) return $"{who.Name} isn't one of Gitberth's users any more.";
        var doing = act switch
        {
            Act.See => "see this",
            Act.SeeSecrets => "see secret values",
            Act.Operate => "deploy, restart, start or stop apps",
            Act.ChangeApps => "change apps",
            Act.Terminal => "open an app's terminal or files",
            Act.Settings => "change Gitberth's own settings",
            Act.Backups => "save or restore Gitberth",
            Act.AllTokens => "see or revoke other people's API tokens",
            Act.Users => "manage people",
            Act.Owners => "manage Owners",
            Act.OwnAccount => "change an account",
            Act.Host => "give an app access to the host, or change one that has it",
            _ => "make API tokens",
        };
        if (who.Guest) return $"Guests can't {doing}: sign in at Gitberth's own address for that.";
        var ask = act switch
        {
            Act.Owners => "Only an Owner can.",
            Act.Settings or Act.Backups or Act.AllTokens or Act.Users or Act.Host => "An Owner or Admin can do it, or give you the Admin role.",
            _ => "An Owner or Admin can give you the Developer role.",
        };
        return $"{RolePlural(who.Role)} can't {doing}. {ask}";
    }

    /// <summary>"Viewers", "Developers", "Admins", "Owners".</summary>
    public static string RolePlural(UserRole role) => role + "s";

    /// <summary>What each role may do, in one line, as Settings › Users says it.</summary>
    public static string RoleHelp(UserRole role) => role switch
    {
        UserRole.Owner => "Everything, people, restoring everything and Gitberth's own settings included.",
        UserRole.Admin => "Everything but managing Owners and restoring everything. Can give apps access to the host, so trust them with the server.",
        UserRole.Developer => "Apps: deploy, operate, variables, logs, terminal and their domains. No access to the host, Gitberth settings, people, backups or other people's tokens.",
        _ => "Sees everything but secrets. Changes nothing, and no terminal.",
    };

    // ---- The person acting now ----

    private static readonly AsyncLocal<Who?> acting = new();

    /// <summary>The person the running code acts for: set by the UI's circuit and a token's request; null for Gitberth's own jobs.</summary>
    public static Who? Acting => acting.Value;

    /// <summary>Makes <paramref name="who"/> the person acting until the returned scope is disposed.</summary>
    public static IDisposable Begin(Who? who)
    {
        var previous = acting.Value;
        acting.Value = who;
        return new Restore(previous);
    }

    /// <summary>
    /// Refuses <paramref name="act"/> to the person acting now (<see cref="Acting"/>), with the sentence that says why. Code that
    /// acts for nobody (a background job, a test) is let through: who started it was asked when they did.
    /// </summary>
    /// <exception cref="RightsException">They may not.</exception>
    public static void Demand(Act act)
    {
        if (acting.Value is { } who && !Allows(who, act)) throw new RightsException(Refusal(who, act));
    }

    /// <summary>Whether the person acting now may do <paramref name="act"/> (anyone may, when nobody acts).</summary>
    public static bool Permits(Act act) => acting.Value is not { } who || Allows(who, act);

    private sealed class Restore(Who? previous) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            acting.Value = previous;
        }
    }

    // ---- Pages and endpoints: one policy per act ----

    /// <summary>The authorization policy of an act: a page's [Authorize(Policy = …)], an endpoint's RequireAuthorization.</summary>
    public static string Policy(Act act) => "act:" + act;

    /// <summary>The act a policy stands for; null for any other policy.</summary>
    public static Act? ActOf(string? policy) =>
        policy is not null && policy.StartsWith("act:", StringComparison.Ordinal) && Enum.TryParse<Act>(policy[4..], out var act) && Enum.IsDefined(act) ? act : null;

    /// <summary>
    /// A policy per act, each asking <see cref="Allows(Who?, Act)"/> about the signed-in person (the cookie's); the default
    /// policy (a bare [Authorize] or RequireAuthorization()) is <see cref="Act.See"/>'s.
    /// </summary>
    public static void AddPolicies(AuthorizationOptions options)
    {
        foreach (var act in Enum.GetValues<Act>())
            options.AddPolicy(Policy(act), PolicyFor(act));
        options.DefaultPolicy = PolicyFor(Act.See);
    }

    // The sign-in is the default scheme's (the cookie's), as a bare [Authorize] reads it.
    private static AuthorizationPolicy PolicyFor(Act act) => new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser().AddRequirements(new ActRequirement(act)).Build();

    /// <summary>The policies and the handler that asks Rights for them: Program.cs's, and an endpoint test's.</summary>
    public static IServiceCollection AddGitberthRights(this IServiceCollection services)
    {
        services.AddAuthorization(AddPolicies);
        services.AddSingleton<IAuthorizationHandler, ActHandler>();
        return services;
    }

    /// <summary>
    /// The person acting for a sign-in: <see cref="WhoOf"/>, or, for a signed-in user who isn't here any more, one who may do
    /// nothing (<see cref="Who.ForGone"/>). Null when nobody's signed in, or no people are known (older tests).
    /// </summary>
    public static Who? ActingFor(ClaimsPrincipal? user, UserAccounts? users) =>
        WhoOf(user, users) ?? (users is not null && user?.Identity is { IsAuthenticated: true } identity && identity.AuthenticationType != Agents.ApiTokenHandler.SchemeName
            ? Who.ForGone(identity.Name ?? "someone") : null);

    /// <summary>
    /// The act a page needs, from its [Authorize(Policy = …)]: a bare [Authorize] is <see cref="Act.See"/>'s, an [AllowAnonymous]
    /// page needs none (null). What the pages' table test and the "no access" page read.
    /// </summary>
    public static Act? PageAct(Type page)
    {
        var attributes = page.GetCustomAttributes(inherit: true);
        if (attributes.OfType<AllowAnonymousAttribute>().Any()) return null;
        var authorize = attributes.OfType<AuthorizeAttribute>().ToList();
        return authorize.Select(a => ActOf(a.Policy)).Where(a => a is not null).Max() ?? (authorize.Count > 0 ? Act.See : null);
    }

    /// <summary>The policies' names as constants, for pages' [Authorize(Policy = …)].</summary>
    public static class Policies
    {
        public const string See = "act:See";
        public const string ChangeApps = "act:ChangeApps";
        public const string Settings = "act:Settings";
        public const string OwnAccount = "act:OwnAccount";
    }

    /// <summary>
    /// For an endpoint that checks the sign-in itself (<see cref="ChecksActAttribute"/>): why the request's signed-in person may
    /// not do <paramref name="act"/>, or null when they may.
    /// </summary>
    public static string? RefusalFor(HttpContext context, Act act)
    {
        // Gitberth always knows its people; an endpoint's own test without them has its one admin, as before users.
        if (context.RequestServices.GetService<UserAccounts>() is not { } users) return null;
        var who = ActingFor(context.User, users);
        return Allows(who, act) ? null : Refusal(who, act);
    }

    /// <summary>The person a sign-in stands for, as <paramref name="users"/> knows them now (their role as it is, not as it was).</summary>
    public static Who? WhoOf(ClaimsPrincipal? user, UserAccounts? users)
    {
        if (user?.Identity is not { IsAuthenticated: true } identity || identity.AuthenticationType == Agents.ApiTokenHandler.SchemeName) return null;
        if (Guests.GuestPasses.IsGuest(user)) return Who.ForGuest(identity.Name ?? "guest");
        if (users is null) return null;
        var found = int.TryParse(user.FindFirstValue(UserIdClaim), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? users.Find(id)
            // A sign-in from before users carries the admin's name alone.
            : users.FindByName(identity.Name);
        return found is null ? null : new Who(found.Id, found.UserName, found.Role);
    }
}

/// <summary>
/// Marks an endpoint that checks the sign-in itself, to answer a page's upload or a WebSocket with a plain status rather than
/// the sign-in page, and asks <see cref="Rights.RefusalFor"/> for this act there.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class ChecksActAttribute(Act act) : Attribute
{
    public Act Act { get; } = act;
}

/// <summary>An act a page or an endpoint needs (<see cref="Rights.Policy"/>).</summary>
public sealed class ActRequirement(Act act) : IAuthorizationRequirement
{
    public Act Act { get; } = act;
}

/// <summary>
/// Asks <see cref="Rights"/> whether the signed-in person may do a page's or an endpoint's act. Gitberth always knows its
/// people; an endpoint's own test without them has one admin, who may do everything, as before users.
/// </summary>
public sealed class ActHandler(UserAccounts? users = null) : AuthorizationHandler<ActRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ActRequirement requirement)
    {
        if (users is null ? context.User.Identity?.IsAuthenticated == true : Rights.Allows(Rights.WhoOf(context.User, users), requirement.Act))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
