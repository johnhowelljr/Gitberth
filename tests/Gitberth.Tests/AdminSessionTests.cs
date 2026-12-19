using System.Security.Claims;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Changing the admin password signs every other browser out: each sign-in carries the password's stamp, a cookie with an
/// older one is refused on its next request, and the browser that changed it is signed back in once, at once. The stamp
/// is read from the database once and then kept.
/// </summary>
public sealed class AdminSessionTests : IDisposable
{
    private const string First = "first-password-1234";
    private const string Second = "second-password-5678";

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SettingsService _settings;
    private DateTime _now = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

    public AdminSessionTests()
    {
        _connection.Open();
        var db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var context = db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(db, new SecretProtector(new EphemeralDataProtectionProvider()));
    }

    public void Dispose() => _connection.Dispose();

    // A new one is Gitberth after a restart: it reads the stamp the last one saved.
    private async Task<AdminAuthService> AuthAsync()
    {
        var auth = new AdminAuthService(_settings, new GitberthOptions { DataDir = Path.GetTempPath(), InitialAdminPassword = First }, new LoginThrottle(),
            NullLogger<AdminAuthService>.Instance) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        return auth;
    }

    // A cookie made before sign-ins carried a stamp.
    private static ClaimsPrincipal Unstamped() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, AdminAuthService.UserName)], CookieAuthenticationDefaults.AuthenticationScheme));

    [Fact]
    public async Task Changing_the_password_signs_every_other_browser_out_and_this_one_back_in()
    {
        var auth = await AuthAsync();
        var phone = await auth.PrincipalAsync();
        // Sign-ins from before stamps go on counting until the password first changes, so an upgrade signs no one out.
        Assert.True(await auth.IsCurrentAsync(Unstamped()));
        Assert.True(await auth.IsCurrentAsync(phone));

        var change = await auth.ChangePasswordAsync(First, Second);

        Assert.Null(change.Error);
        Assert.False(await auth.IsCurrentAsync(phone));
        Assert.False(await auth.IsCurrentAsync(Unstamped()));
        // The browser that changed it gets one new sign-in, once.
        var laptop = auth.RedeemRenewal(change.Renewal);
        Assert.NotNull(laptop);
        Assert.True(await auth.IsCurrentAsync(laptop));
        Assert.Null(auth.RedeemRenewal(change.Renewal));
        Assert.Null(auth.RedeemRenewal("not-a-renewal"));
        Assert.Null(auth.RedeemRenewal(null));
        // A new sign-in is under the new password; after a restart the old ones still don't count.
        Assert.True(await auth.IsCurrentAsync(await auth.PrincipalAsync()));
        var restarted = await AuthAsync();
        Assert.False(await restarted.IsCurrentAsync(phone));
        Assert.True(await restarted.IsCurrentAsync(laptop));
        Assert.True((await restarted.ValidateAsync("admin", Second, "client")).Ok);
    }

    [Fact]
    public async Task A_refused_change_signs_no_one_out()
    {
        var auth = await AuthAsync();
        var phone = await auth.PrincipalAsync();

        var wrong = await auth.ChangePasswordAsync("wrong-password-0000", Second);
        Assert.Equal(("The current password is wrong.", (string?)null), (wrong.Error, wrong.Renewal));
        Assert.Equal("Use at least 10 characters.", (await auth.ChangePasswordAsync(First, "short")).Error);

        Assert.True(await auth.IsCurrentAsync(phone));
        Assert.Null(await _settings.GetAsync(SettingKeys.AdminStamp));
    }

    [Fact]
    public async Task A_renewal_lasts_two_minutes_and_never_outlives_a_later_change()
    {
        var auth = await AuthAsync();
        var late = await auth.ChangePasswordAsync(First, Second);
        _now += AdminAuthService.RenewalLifetime + TimeSpan.FromSeconds(1);
        Assert.Null(auth.RedeemRenewal(late.Renewal));

        // Changed again before the first renewal was used: that one stands for the password it was made for.
        var first = await auth.ChangePasswordAsync(Second, First);
        var second = await auth.ChangePasswordAsync(First, Second);
        Assert.False(await auth.IsCurrentAsync(auth.RedeemRenewal(first.Renewal)!));
        Assert.True(await auth.IsCurrentAsync(auth.RedeemRenewal(second.Renewal)!));
    }

    [Fact]
    public async Task The_stamp_is_read_from_the_database_once()
    {
        var auth = await AuthAsync();
        await auth.ChangePasswordAsync(First, Second);
        var stamp = await auth.StampAsync();

        // Every request checks it, so it's never read again: a value written behind its back isn't seen.
        await _settings.SetAsync(SettingKeys.AdminStamp, "written-elsewhere");

        Assert.Equal(stamp, await auth.StampAsync());
        Assert.Equal(32, stamp.Length);
    }

    // A request from a browser at this address.
    private static DefaultHttpContext From(string address, IServiceProvider? services = null) => new()
    {
        RequestServices = services!, Connection = { RemoteIpAddress = System.Net.IPAddress.Parse(address) },
    };

    private static ServiceProvider Cookies(AdminAuthService auth)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(auth);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => o.Cookie.Name = "gitberth.auth");
        return services.BuildServiceProvider();
    }

    // The cookie check on a request from this address: the sign-in it lets through (null when refused), and the cookie it sets.
    private static async Task<(ClaimsPrincipal? Principal, string SetCookie)> CheckAsync(IServiceProvider provider, ClaimsPrincipal user, string address)
    {
        var http = From(address, provider);
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(),
            new AuthenticationTicket(user, CookieAuthenticationDefaults.AuthenticationScheme));
        await AdminAuthService.ValidateCookieAsync(context);
        return (context.Principal, http.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task The_cookie_check_refuses_an_old_sign_in_and_removes_its_cookie()
    {
        var auth = await AuthAsync();
        var phone = AdminAuthService.Keyed(AdminAuthService.Tie(await auth.PrincipalAsync(), From("10.1.1.50"))).User;
        await using var provider = Cookies(auth);

        var before = await CheckAsync(provider, phone, "10.1.1.50");
        Assert.Same(phone, before.Principal);
        Assert.Equal("", before.SetCookie);

        var change = await auth.ChangePasswordAsync(First, Second);
        var after = await CheckAsync(provider, phone, "10.1.1.50");

        Assert.Null(after.Principal);
        Assert.StartsWith("gitberth.auth=;", after.SetCookie);
        var renewed = AdminAuthService.Keyed(AdminAuthService.Tie(auth.RedeemRenewal(change.Renewal)!, From("10.1.1.50"))).User;
        Assert.Same(renewed, (await CheckAsync(provider, renewed, "10.1.1.50")).Principal);
    }

    [Fact]
    public async Task A_sign_in_counts_only_from_the_address_it_was_made_from()
    {
        // The browser sends Gitberth's cookie to every port of its host, so an app published there (a compromised one, a
        // pull request's preview) gets it when it's opened; replayed from the app's container, it would be the admin's (the
        // security review, 2026-12-17). A sign-in is tied to the address it's made from, and refused from any other.
        var auth = await AuthAsync();
        await using var provider = Cookies(auth);
        var pc = AdminAuthService.Keyed(AdminAuthService.Tie(await auth.PrincipalAsync(), From("10.1.1.50"))).User;
        Assert.Equal("10.1.1.50", pc.FindFirst(AdminAuthService.AddressClaim)?.Value);

        Assert.Same(pc, (await CheckAsync(provider, pc, "10.1.1.50")).Principal);
        Assert.Same(pc, (await CheckAsync(provider, pc, "::ffff:10.1.1.50")).Principal);
        // From an app's container, or another machine: refused, and its cookie removed.
        var copied = await CheckAsync(provider, pc, "172.21.0.9");
        Assert.Null(copied.Principal);
        Assert.StartsWith("gitberth.auth=;", copied.SetCookie);
        Assert.Null((await CheckAsync(provider, pc, "10.1.1.80")).Principal);

        // A cookie from before sign-ins were tied to an address is refused: one more sign-in after the update. So is one
        // tied but made before sign-ins had keys (LiveKey): its browser holds none.
        Assert.Null((await CheckAsync(provider, await auth.PrincipalAsync(), "10.1.1.50")).Principal);
        Assert.Null((await CheckAsync(provider, AdminAuthService.Tie(await auth.PrincipalAsync(), From("10.1.1.50")), "10.1.1.50")).Principal);

        // An IPv6 one by its /64: a device's privacy addresses change, its network's prefix doesn't.
        var laptop = AdminAuthService.Keyed(AdminAuthService.Tie(await auth.PrincipalAsync(), From("2001:db8:1:2::a1"))).User;
        Assert.Same(laptop, (await CheckAsync(provider, laptop, "2001:db8:1:2:9c3e::77")).Principal);
        Assert.Null((await CheckAsync(provider, laptop, "2001:db8:1:3::a1")).Principal);

        // A guest's sign-in isn't tied: its cookie is the pass address's own (no app gets it), and a phone changes address,
        // which would end a one-time key's sign-in for good.
        var guest = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "guest 3fa94c21"), new Claim(Guests.GuestPasses.Claim, "4")],
            CookieAuthenticationDefaults.AuthenticationScheme));
        Assert.True(AdminAuthService.FromItsAddress(guest, From("198.51.100.7")));
        Assert.True(AdminAuthService.FromItsAddress(guest, From("203.0.113.40")));
    }

    [Fact]
    public async Task The_renewal_address_signs_the_browser_that_changed_the_password_back_in_once()
    {
        var auth = await AuthAsync();
        var services = new ServiceCollection().AddLogging().AddSingleton(auth);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => o.Cookie.Name = "gitberth.auth");
        await using var provider = services.BuildServiceProvider();
        var audit = new Gitberth.Audit.AuditLog();
        var change = await auth.ChangePasswordAsync(First, Second);

        // /account/renew?renewal=…, as the endpoint runs it: where it sends the browser (through the hand-off page, which puts
        // the sign-in's key in the browser's storage, with it), and the cookie it sets.
        string? handedKey = null, cacheControl = null;
        async Task<(string Location, string SetCookie)> OpenAsync(string? renewal)
        {
            var http = From("10.1.1.50", provider);
            var result = await AdminAuthService.RenewAsync(http, auth, audit, renewal);
            if (result is RedirectHttpResult redirect) return (redirect.Url, http.Response.Headers.SetCookie.ToString());
            var page = Assert.IsType<ContentHttpResult>(result);
            Assert.Equal("text/html; charset=utf-8", page.ContentType);
            string Data(string name) => System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(page.ResponseContent!, $"data-{name}=\"([^\"]*)\"").Groups[1].Value);
            Assert.Contains("<script src=\"js/key.js\"></script>", page.ResponseContent, StringComparison.Ordinal);
            handedKey = Data("key");
            cacheControl = http.Response.Headers.CacheControl.ToString();
            return (Data("next"), http.Response.Headers.SetCookie.ToString());
        }

        var (location, cookie) = await OpenAsync(change.Renewal);
        Assert.Equal("/settings?password=changed#password", location);
        Assert.Equal("no-store", cacheControl);
        // A sign-in that lasts past closing the browser, under the new password, tied to the browser's address.
        Assert.StartsWith("gitberth.auth=", cookie, StringComparison.Ordinal);
        Assert.Contains("expires=", cookie, StringComparison.OrdinalIgnoreCase);
        var ticket = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat.Unprotect(cookie["gitberth.auth=".Length..].Split(';')[0]);
        Assert.Equal("10.1.1.50", ticket?.Principal.FindFirst(AdminAuthService.AddressClaim)?.Value);
        // Keyed: the key the page hands the browser is the cookie's, which holds only its hash.
        Assert.True(AdminAuthService.KeyMatches(ticket!.Principal, handedKey));
        Assert.DoesNotContain(handedKey!, cookie, StringComparison.Ordinal);
        Assert.Contains(audit.Entries, e => e.Action == "auth.renewed" && e.Summary.StartsWith("admin was signed in again after changing the password", StringComparison.Ordinal));
        // Once: again, or with no renewal, it only leads to the sign-in page.
        Assert.Equal(("/login", ""), await OpenAsync(change.Renewal));
        Assert.Equal(("/login", ""), await OpenAsync(null));
        Assert.Single(audit.Entries, e => e.Action == "auth.renewed");
    }
}
