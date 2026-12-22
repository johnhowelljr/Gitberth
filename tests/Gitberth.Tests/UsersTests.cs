using System.Security.Claims;
using Gitberth.Agents;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// More than one person: the admin from before users becomes the first Owner (still signed in), each user's own stamp,
/// one-time invitation and reset links, removal ending sign-ins and tokens, tokens bounded by their user, and the audit
/// log naming the user. What each role may do is <see cref="RightsTests"/>'.
/// </summary>
public sealed class UsersTests : IDisposable
{
    private const string First = "first-password-1234";

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly SettingsService _settings;
    private readonly AuditLog _audit = new();
    private DateTime _now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    public UsersTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = _db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider()));
    }

    public void Dispose() => _connection.Dispose();

    private async Task<(AdminAuthService Auth, UserAccounts Users)> StartAsync()
    {
        var users = new UserAccounts(_db, _audit) { Now = () => _now };
        var auth = new AdminAuthService(_settings, new GitberthOptions { DataDir = Path.GetTempPath(), InitialAdminPassword = First }, new LoginThrottle(),
            NullLogger<AdminAuthService>.Instance, _audit, users) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        return (auth, users);
    }

    private static Who As(UserView user) => new(user.Id, user.UserName, user.Role);

    // Someone comes in through an invitation as the role given, made by the first Owner.
    private static async Task<UserView> JoinAsync(UserAccounts users, string name, UserRole role, string password = "their-password-123")
    {
        var owner = users.FirstOwner!;
        var link = await users.InviteAsync(role, null, As(owner));
        var (user, error) = await users.UseLinkAsync(link.Path![UserAccounts.LinkPath.Length..], name, null, null, password, "10.1.1.5");
        Assert.Null(error);
        return user!;
    }

    [Fact]
    public void The_migration_makes_the_admin_the_first_owner_with_the_same_password_and_stamp_and_their_tokens()
    {
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var before = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(before)) db.GetService<IMigrator>().Migrate("20261221175655_Firewall");
        var hash = AdminPassword.Hash(First);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                INSERT INTO Settings (Key, Value) VALUES ('admin.passwordHash', '{hash}'), ('admin.stamp', 'STAMP1');
                INSERT INTO ApiTokens (Name, Access, TokenHash, Prefix, CreatedAt) VALUES ('ci', 'Operate', 'h1', 'p1', '2026-12-01 10:00:00');
                """;
            command.ExecuteNonQuery();
        }
        using (var db = new GitberthDb(before))
        {
            db.Database.Migrate();
            var owner = db.Users.Single();
            Assert.Equal(("admin", "admin", UserRole.Owner, hash, "STAMP1"), (owner.UserName, owner.NormalizedName, owner.Role, owner.PasswordHash, owner.Stamp));
            Assert.Equal(owner.Id, db.ApiTokens.Single().UserId);
            Assert.Empty(db.Settings.Where(s => s.Key == "admin.passwordHash" || s.Key == "admin.stamp"));
        }
        _ = options;
    }

    [Fact]
    public async Task After_the_upgrade_the_admin_is_still_signed_in_and_signs_in_as_before()
    {
        // A database whose admin wasn't moved (made by EnsureCreated, as a straggler would be): the start does it.
        var hash = AdminPassword.Hash(First);
        await _settings.SetAsync(SettingKeys.AdminPasswordHash, hash);
        await _settings.SetAsync(SettingKeys.AdminStamp, "STAMP1");
        var (auth, users) = await StartAsync();

        var owner = Assert.Single(users.All);
        Assert.Equal(("admin", UserRole.Owner, "STAMP1"), (owner.UserName, owner.Role, owner.Stamp));
        Assert.Null(await _settings.GetAsync(SettingKeys.AdminPasswordHash));
        // A cookie from before users: the admin's name and the stamp, no id. Nobody is signed out by the upgrade.
        Assert.True(await auth.IsCurrentAsync(AdminAuthService.Principal("STAMP1")));
        Assert.False(await auth.IsCurrentAsync(AdminAuthService.Principal("OLDER")));
        Assert.Equal(new Who(owner.Id, "admin", UserRole.Owner), Rights.WhoOf(AdminAuthService.Principal("STAMP1"), users));
        Assert.True((await auth.ValidateAsync("admin", First, "10.1.1.5")).Ok);
        Assert.True((await auth.ValidateAsync("ADMIN", First, "10.1.1.5")).Ok);
    }

    [Fact]
    public async Task A_password_change_signs_out_only_that_users_browsers()
    {
        var (auth, users) = await StartAsync();
        var dana = await JoinAsync(users, "dana", UserRole.Developer);
        var ownerSignIn = await auth.PrincipalAsync(users.FirstOwner!.Id);
        var danaSignIn = await auth.PrincipalAsync(dana.Id);
        Assert.True(await auth.IsCurrentAsync(danaSignIn));

        var change = await auth.ChangePasswordAsync(dana.Id, "their-password-123", "a-new-password-456");

        Assert.Null(change.Error);
        Assert.False(await auth.IsCurrentAsync(danaSignIn));
        Assert.True(await auth.IsCurrentAsync(ownerSignIn));
        // dana's browser that changed it is signed back in once, as dana.
        var renewed = auth.RedeemRenewal(change.Renewal);
        Assert.Equal("dana", renewed!.Identity!.Name);
        Assert.True(await auth.IsCurrentAsync(renewed));
        Assert.Null((await auth.CheckAsync("dana", "their-password-123", "10.1.1.5")).User);
        Assert.Equal(dana.Id, (await auth.CheckAsync("dana", "a-new-password-456", "10.1.1.5")).User?.Id);
    }

    [Fact]
    public async Task An_invitation_lets_one_person_in_once_within_24_hours_with_its_role()
    {
        var (_, users) = await StartAsync();
        var owner = As(users.FirstOwner!);
        var made = await users.InviteAsync(UserRole.Viewer, "sam@example.com", owner);
        var token = made.Path![UserAccounts.LinkPath.Length..];
        Assert.Equal((UserLinkKind.Invite, UserRole.Viewer), (made.Link!.Kind, made.Link.Role));
        Assert.NotNull(await users.OpenLinkAsync(token));
        Assert.Null(await users.OpenLinkAsync(token + "x"));

        Assert.Equal("Use at least 10 characters.", (await users.UseLinkAsync(token, "sam", null, null, "short", null)).Error);
        Assert.Equal("Use letters, digits, dots, dashes and underscores, starting with a letter or digit.",
            (await users.UseLinkAsync(token, "-sam", null, null, "a-good-password", null)).Error);
        Assert.Equal("Someone is called Admin already. Pick another user name.", (await users.UseLinkAsync(token, "Admin", null, null, "a-good-password", null)).Error);
        var (sam, error) = await users.UseLinkAsync(token, "sam", "Sam W", "sam@example.com", "a-good-password", "10.1.1.9");
        Assert.Null(error);
        Assert.Equal(("sam", "Sam W", UserRole.Viewer, "admin"), (sam!.UserName, sam.DisplayName, sam.Role, sam.CreatedBy));
        // Once: the link takes no one after that.
        Assert.Null(await users.OpenLinkAsync(token));
        Assert.StartsWith("This link doesn't work any more", (await users.UseLinkAsync(token, "sam2", null, null, "a-good-password", null)).Error);

        // 24 hours, then nothing.
        var late = await users.InviteAsync(UserRole.Developer, null, owner);
        _now += UserAccounts.LinkLifetime + TimeSpan.FromMinutes(1);
        Assert.Null(await users.OpenLinkAsync(late.Path![UserAccounts.LinkPath.Length..]));
        Assert.Equal("expired", UserAccounts.Left(late.Link!.ExpiresAt, _now));
    }

    [Fact]
    public async Task Only_owners_and_admins_invite_and_only_owners_make_or_touch_owners()
    {
        var (_, users) = await StartAsync();
        var admin = await JoinAsync(users, "ada", UserRole.Admin);
        var dev = await JoinAsync(users, "dev", UserRole.Developer);
        var owner = users.FirstOwner!;

        Assert.Equal("Developers can't manage people. An Owner or Admin can do it, or give you the Admin role.", (await users.InviteAsync(UserRole.Viewer, null, As(dev))).Error);
        Assert.Equal("Admins can't manage Owners. Only an Owner can.", (await users.InviteAsync(UserRole.Owner, null, As(admin))).Error);
        Assert.Null((await users.InviteAsync(UserRole.Admin, null, As(admin))).Error);
        Assert.Equal("Admins can't manage Owners. Only an Owner can.", await users.ChangeRoleAsync(owner.Id, UserRole.Viewer, As(admin)));
        Assert.Equal("Admins can't manage Owners. Only an Owner can.", await users.ChangeRoleAsync(dev.Id, UserRole.Owner, As(admin)));
        Assert.Equal("Admins can't manage Owners. Only an Owner can.", await users.RemoveAsync(owner.Id, As(admin)));
        Assert.Equal("Admins can't manage Owners. Only an Owner can.", (await users.ResetLinkAsync(owner.Id, As(admin))).Error);
        Assert.Null(await users.ChangeRoleAsync(dev.Id, UserRole.Viewer, As(admin)));
        Assert.Equal(UserRole.Viewer, users.Find(dev.Id)!.Role);
        // The last Owner stays one, and nobody changes their own role or removes themselves.
        Assert.Equal("You can't change your own role: another Owner or Admin can.", await users.ChangeRoleAsync(owner.Id, UserRole.Admin, As(owner)));
        Assert.Equal("You can't remove yourself: another Owner or Admin can.", await users.RemoveAsync(admin.Id, As(admin)));
        Assert.Equal("admin is the only Owner, so they stay.", await users.RemoveAsync(owner.Id, As(await JoinAsync(users, "own2", UserRole.Admin)) with { Role = UserRole.Owner }));
    }

    [Fact]
    public async Task A_reset_link_gives_a_new_password_once_and_signs_their_browsers_out()
    {
        var (auth, users) = await StartAsync();
        var dana = await JoinAsync(users, "dana", UserRole.Developer);
        var signIn = await auth.PrincipalAsync(dana.Id);
        var link = await users.ResetLinkAsync(dana.Id, As(users.FirstOwner!));
        var token = link.Path![UserAccounts.LinkPath.Length..];
        Assert.Equal((UserLinkKind.Reset, "dana"), (link.Link!.Kind, link.Link.UserName));

        var (again, error) = await users.UseLinkAsync(token, null, null, null, "the-new-password-9", "10.1.1.7");

        Assert.Null(error);
        Assert.Equal(dana.Id, again!.Id);
        Assert.False(await auth.IsCurrentAsync(signIn));
        Assert.Equal(dana.Id, (await auth.CheckAsync("dana", "the-new-password-9", "10.1.1.7")).User?.Id);
        Assert.Null(await users.OpenLinkAsync(token));
        Assert.Contains(_audit.Entries, e => e.Action == "auth.password.reset" && e.Actor.Name == "dana");
    }

    [Fact]
    public async Task Removing_someone_ends_their_sign_ins_and_their_tokens()
    {
        var (auth, users) = await StartAsync();
        var dana = await JoinAsync(users, "dana", UserRole.Developer);
        var tokens = new ApiTokens(_db, _settings, _audit);
        var made = await tokens.CreateAsync(As(dana), "dana-ci", ApiAccess.Operate, null);
        Assert.Null(made.Problem);
        var signIn = await auth.PrincipalAsync(dana.Id);
        Assert.NotNull((await tokens.CheckAsync(made.Secret)).Token);

        Assert.Null(await users.RemoveAsync(dana.Id, As(users.FirstOwner!)));

        Assert.False(await auth.IsCurrentAsync(signIn));
        Assert.Null(users.Find(dana.Id));
        Assert.Null((await tokens.CheckAsync(made.Secret)).Token);
        // Until the cookie's next check, an open page acts for nobody who may do anything.
        Assert.Equal(Who.ForGone("dana"), Rights.ActingFor(signIn, users));
        Assert.False(Rights.Allows(Rights.ActingFor(signIn, users), Act.See));
        Assert.Contains(_audit.Entries, e => e.Action == "auth.token.revoked" && e.Target == "dana-ci");
        Assert.Contains(_audit.Entries, e => e.Action == "auth.user.removed" && e.Target == "dana");
    }

    [Fact]
    public async Task A_token_never_does_more_than_its_user_may()
    {
        var (_, users) = await StartAsync();
        var viewer = await JoinAsync(users, "vic", UserRole.Viewer);
        var dev = await JoinAsync(users, "dev", UserRole.Developer);
        var tokens = new ApiTokens(_db, _settings, _audit);
        // A Viewer's tokens read only; a guest makes none.
        Assert.Equal("Viewers' tokens read only: choose Read.", (await tokens.CreateAsync(As(viewer), "vic-ci", ApiAccess.Operate, null)).Problem);
        Assert.Null((await tokens.CreateAsync(As(viewer), "vic-ci", ApiAccess.Read, null)).Problem);
        Assert.Equal("Guests can't make API tokens: sign in at Gitberth's own address for that.", (await tokens.CreateAsync(Who.ForGuest("guest 3fa94c21"), "g", ApiAccess.Read, null)).Problem);

        var deploy = ToolCatalog.Find("deploy_app")!;
        var notify = ToolCatalog.Find("set_notifications")!;
        var create = ToolCatalog.Find("create_app")!;
        var secret = ToolCatalog.Find("get_bypass_secret")!;
        // An Admin token of a Developer: apps yes, Gitberth's settings no.
        var devAdmin = new ApiCaller(1, "dev-admin", ApiAccess.Admin, AuditVia.Api, null, dev.Id, dev.UserName, dev.Role);
        Assert.True(devAdmin.May(create));
        Assert.True(devAdmin.May(deploy));
        Assert.True(devAdmin.May(secret));
        Assert.False(devAdmin.May(notify));
        Assert.Equal("The token dev-admin is dev's, a Developer: Developers can't change Gitberth's own settings. An Owner or Admin can do it, or give you the Admin role.",
            AgentEndpoints.Refusal(devAdmin, notify, _audit));
        // An Operate token of someone made a Viewer since: it reads, and deploys nothing.
        var demoted = new ApiCaller(2, "old-ops", ApiAccess.Operate, AuditVia.Mcp, null, viewer.Id, viewer.UserName, UserRole.Viewer);
        Assert.False(demoted.May(deploy));
        Assert.True(demoted.May(ToolCatalog.Find("list_apps")!));
        Assert.Contains("Viewers can't deploy, restart, start or stop apps.", AgentEndpoints.Refusal(demoted, deploy, _audit));
        // The token's own access still counts first.
        var read = new ApiCaller(3, "reader", ApiAccess.Read, AuditVia.Api, null, dev.Id, dev.UserName, dev.Role);
        Assert.StartsWith("The token reader has Read access, and deploy_app needs Operate.", AgentEndpoints.Refusal(read, deploy, null));
        // What it changes is in the audit log as the token and its user.
        Assert.Equal(new AuditActor(AuditActorKind.ApiToken, "dev-admin (dev)", AuditVia.Api, null), devAdmin.Actor);
        // Its name alone still finds its entries, as the audit page's and query_audit_log's "who" ask for them.
        _audit.Record(new AuditEntry("app.deploy.queued", "Queued a deploy.") { Actor = devAdmin.Actor });
        _audit.Record(new AuditEntry("app.deploy.queued", "Queued another.") { Actor = AuditActor.User("dev-admin", null) });
        Assert.Single((await _audit.QueryAsync(new AuditQuery { ActorKind = AuditActorKind.ApiToken, Actor = "dev-admin", ActionPrefix = "app.deploy." })).Entries);
        Assert.Single((await _audit.QueryAsync(new AuditQuery { ActorKind = AuditActorKind.ApiToken, Actor = "dev-admin (dev)", ActionPrefix = "app.deploy." })).Entries);
        Assert.Single((await _audit.QueryAsync(new AuditQuery { ActorKind = AuditActorKind.User, Actor = "dev-admin", ActionPrefix = "app.deploy." })).Entries);
        Assert.Empty((await _audit.QueryAsync(new AuditQuery { Actor = "dev-adm", ActionPrefix = "app.deploy." })).Entries);
        // Claims carry it all back.
        Assert.Equal(devAdmin, ApiCaller.From(devAdmin.ToPrincipal()));
        Assert.Equal(demoted.Who, ApiCaller.From(demoted.ToPrincipal())!.Who);
    }

    [Fact]
    public async Task Revoking_a_token_is_its_users_own_or_an_owners_or_admins()
    {
        var (_, users) = await StartAsync();
        var dev = await JoinAsync(users, "dev", UserRole.Developer);
        var other = await JoinAsync(users, "kim", UserRole.Developer);
        var tokens = new ApiTokens(_db, _settings, _audit);
        var made = (await tokens.CreateAsync(As(dev), "dev-ci", ApiAccess.Operate, null)).Token!;
        Assert.Equal(dev.Id, made.UserId);
        Assert.Equal(["dev-ci"], (await tokens.ListAsync(dev.Id)).Select(t => t.Name));
        Assert.Empty(await tokens.ListAsync(other.Id));

        Assert.Equal("Developers can't see or revoke other people's API tokens. An Owner or Admin can do it, or give you the Admin role.",
            await tokens.RevokeAsync(made.Id, As(other)));
        Assert.Null(await tokens.RevokeAsync(made.Id, As(users.FirstOwner!)));
        Assert.Equal("That token isn't in use any more.", await tokens.RevokeAsync(made.Id, As(dev)));
    }

    [Fact]
    public async Task Sign_ins_are_throttled_per_user_name_and_address_and_each_entry_names_the_user()
    {
        var (auth, users) = await StartAsync();
        await JoinAsync(users, "dana", UserRole.Developer);
        for (var i = 0; i < LoginThrottle.MaxFailures; i++) Assert.Equal("Wrong username or password.", (await auth.CheckAsync("dana", "wrong-password", "10.1.1.5")).Error);
        // dana from there is locked out, even with her password; the admin from the same address isn't, nor dana from elsewhere.
        Assert.Equal("Too many failed attempts. Try again in a few minutes.", (await auth.CheckAsync("dana", "their-password-123", "10.1.1.5")).Error);
        Assert.NotNull((await auth.CheckAsync("admin", First, "10.1.1.5")).User);
        Assert.NotNull((await auth.CheckAsync("dana", "their-password-123", "10.1.1.6")).User);

        var entries = _audit.Entries;
        Assert.Contains(entries, e => e.Action == "auth.signin.failed" && e.Actor.Name == "dana" && e.Target == "dana");
        Assert.Contains(entries, e => e.Action == "auth.signin.refused" && e.Actor.Name == "dana");
        Assert.Contains(entries, e => e.Action == "auth.signin.succeeded" && e.Actor == AuditActor.User("dana", "10.1.1.6"));
        Assert.Contains(entries, e => e.Action == "auth.user.joined" && e.Actor.Name == "dana" && e.Summary.Contains("as Developer", StringComparison.Ordinal));
        // An unknown name is never written down: it may be a password typed in the wrong field.
        await auth.CheckAsync("hunter2-password", "x", "10.1.1.8");
        Assert.Contains(_audit.Entries, e => e.Action == "auth.signin.failed" && e.Actor.Name == "unknown user" && e.Target is null);
        Assert.DoesNotContain(_audit.Entries, e => e.Summary.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_command_line_resets_a_named_users_password_or_the_first_owners()
    {
        var dir = Directory.CreateTempSubdirectory("gb-users-").FullName;
        try
        {
            var options = new GitberthOptions { DataDir = dir };
            var factory = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={options.DbPath}").Options);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var settings = new SettingsService(factory, new SecretProtector(new EphemeralDataProtectionProvider()));
            var users = new UserAccounts(factory, _audit);
            var auth = new AdminAuthService(settings, new GitberthOptions { DataDir = dir, InitialAdminPassword = First }, new LoginThrottle(),
                NullLogger<AdminAuthService>.Instance, _audit, users) { Now = () => _now };
            await auth.EnsureAdminPasswordAsync();
            var dana = await JoinAsync(users, "dana", UserRole.Developer);
            var signIn = await auth.PrincipalAsync(dana.Id);

            var output = new StringWriter();
            Assert.Equal(0, await AdminAuthService.ResetAsync(options, output, new StringWriter(), "dana"));
            var password = output.ToString().Split('\n')[0].Split(": ")[1].Trim();
            Assert.StartsWith("dana's password is now: ", output.ToString(), StringComparison.Ordinal);
            // The running Gitberth takes the mark in at its next look: dana's browsers are signed out, nobody else's.
            _now += AdminAuthService.ResetLook;
            Assert.False(await auth.IsCurrentAsync(signIn));
            Assert.NotNull((await auth.CheckAsync("dana", password, "10.1.1.5")).User);
            Assert.Contains(_audit.Entries, e => e.Action == "auth.password.reset" && e.Target == "dana");

            var unknown = new StringWriter();
            Assert.Equal(1, await AdminAuthService.ResetAsync(options, new StringWriter(), unknown, "nobody"));
            Assert.Equal("There's no user called nobody. The users are: admin, dana.", unknown.ToString().Trim());
            var owner = new StringWriter();
            Assert.Equal(0, await AdminAuthService.ResetAsync(options, owner, new StringWriter()));
            Assert.StartsWith("admin's password is now: ", owner.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task The_person_acting_is_asked_and_nobody_acting_is_let_through()
    {
        var (_, users) = await StartAsync();
        var viewer = As(await JoinAsync(users, "vic", UserRole.Viewer));
        // Gitberth's own jobs act for nobody.
        Rights.Demand(Act.Owners);
        using (Rights.Begin(viewer))
        {
            Assert.Equal("Viewers can't deploy, restart, start or stop apps. An Owner or Admin can give you the Developer role.",
                Assert.Throws<RightsException>(() => Rights.Demand(Act.Operate)).Message);
            Rights.Demand(Act.See);
            Assert.False(Rights.Permits(Act.ChangeApps));
        }
        Assert.Null(Rights.Acting);
        // A sign-in's person as Rights knows them now: a role changed counts at once.
        var cookie = AdminAuthService.Principal(viewer.UserId!.Value, "vic", "");
        Assert.Equal(UserRole.Viewer, Rights.WhoOf(cookie, users)!.Role);
        Assert.Null(await users.ChangeRoleAsync(viewer.UserId.Value, UserRole.Developer, As(users.FirstOwner!)));
        Assert.Equal(UserRole.Developer, Rights.WhoOf(cookie, users)!.Role);
        // A token's principal is never a sign-in's.
        Assert.Null(Rights.WhoOf(new ApiCaller(1, "t", ApiAccess.Admin, AuditVia.Api, null).ToPrincipal(), users));
        // A guest's sign-in: an Admin's rights, but people, tokens and an account of its own.
        var guest = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "guest 3fa94c21"), new Claim(Guests.GuestPasses.Claim, "4")],
            CookieAuthenticationDefaults.AuthenticationScheme));
        Assert.Equal(Who.ForGuest("guest 3fa94c21"), Rights.WhoOf(guest, users));
    }

    // ---- One-time links and their makers' rights (the security review of 2026-12-21) ----

    private static string TokenOf(LinkMade made) => made.Path![UserAccounts.LinkPath.Length..];

    [Fact]
    public async Task An_invitation_made_by_someone_removed_since_lets_no_one_in()
    {
        var (_, users) = await StartAsync();
        var owner = As(users.FirstOwner!);
        var ada = await JoinAsync(users, "ada", UserRole.Admin);
        // An Admin expecting to be removed invites themselves back as an Admin.
        var made = await users.InviteAsync(UserRole.Admin, "ada again", As(ada));
        Assert.Null(made.Error);
        var other = await users.InviteAsync(UserRole.Viewer, null, owner);

        Assert.Null(await users.RemoveAsync(ada.Id, owner));

        Assert.Null(await users.OpenLinkAsync(TokenOf(made)));
        Assert.StartsWith("This link doesn't work any more", (await users.UseLinkAsync(TokenOf(made), "ada2", null, null, "a-good-password", "10.1.1.9")).Error);
        Assert.Null(users.FindByName("ada2"));
        // The link is taken back, and says so in the list; another maker's link still works.
        Assert.NotNull((await users.LinksAsync()).Single(l => l.Id == made.Link!.Id).RevokedAt);
        Assert.NotNull(await users.OpenLinkAsync(TokenOf(other)));
    }

    [Fact]
    public async Task A_link_counts_only_while_its_maker_may_still_make_it()
    {
        var (_, users) = await StartAsync();
        var owner = As(users.FirstOwner!);
        var ada = await JoinAsync(users, "ada", UserRole.Admin);
        var dana = await JoinAsync(users, "dana", UserRole.Developer);
        // An Admin keeps a reset link for a Developer...
        var reset = await users.ResetLinkAsync(dana.Id, As(ada));
        Assert.Null(reset.Error);
        // ...whom an Owner makes an Owner: an Admin can't reset an Owner's password, so the link can't either.
        Assert.Null(await users.ChangeRoleAsync(dana.Id, UserRole.Owner, owner));
        Assert.Null(await users.OpenLinkAsync(TokenOf(reset)));
        Assert.StartsWith("This link doesn't work any more", (await users.UseLinkAsync(TokenOf(reset), null, null, null, "an-admins-password-1", "10.1.1.9")).Error);
        Assert.Null((await users.CheckPasswordAsync("dana", "an-admins-password-1")));

        // An Admin's invitation counts no more once its maker is a Developer.
        var invite = await users.InviteAsync(UserRole.Admin, null, As(ada));
        Assert.Null(await users.ChangeRoleAsync(ada.Id, UserRole.Developer, owner));
        Assert.Null(await users.OpenLinkAsync(TokenOf(invite)));
        Assert.NotNull((await users.LinksAsync()).Single(l => l.Id == invite.Link!.Id).RevokedAt);
    }

    // ---- Lock-outs (the security review of 2026-12-21) ----

    // Passwords sent at the same moment each passed the lock-out's check before the first failure counted.
    [Fact]
    public async Task Passwords_sent_at_the_same_moment_get_no_more_tries_than_one_after_another()
    {
        using var together = new TogetherDb();
        var users = new UserAccounts(together, _audit) { Now = () => _now };
        var auth = new AdminAuthService(_settings, new GitberthOptions { DataDir = Path.GetTempPath(), InitialAdminPassword = First }, new LoginThrottle(),
            NullLogger<AdminAuthService>.Instance, _audit, users) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        await JoinAsync(users, "dana", UserRole.Developer);

        together.Expect(20);
        var tries = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => auth.CheckAsync("dana", $"wrong-password-{i}", "10.1.1.5"))));
        together.Expect(0);

        Assert.Equal(LoginThrottle.MaxFailures, tries.Count(t => t.Error == "Wrong username or password."));
        Assert.Equal(20 - LoginThrottle.MaxFailures, tries.Count(t => t.Error == "Too many failed attempts. Try again in a few minutes."));
        // The right password from there waits too.
        Assert.Equal("Too many failed attempts. Try again in a few minutes.", (await auth.CheckAsync("dana", "their-password-123", "10.1.1.5")).Error);
    }

    // The lock-out counted each address alone: an IPv6 network has its whole /64 to try from.
    [Fact]
    public async Task An_ipv6_address_is_counted_with_its_whole_64()
    {
        var (auth, users) = await StartAsync();
        await JoinAsync(users, "dana", UserRole.Developer);
        for (var i = 1; i <= LoginThrottle.MaxFailures; i++)
            Assert.Equal("Wrong username or password.", (await auth.CheckAsync("dana", "wrong-password", $"2001:db8:1:2::{i:x}")).Error);
        Assert.Equal("Too many failed attempts. Try again in a few minutes.", (await auth.CheckAsync("dana", "their-password-123", "2001:db8:1:2:abcd::99")).Error);
        Assert.NotNull((await auth.CheckAsync("dana", "their-password-123", "2001:db8:1:3::1")).User);
    }
}
