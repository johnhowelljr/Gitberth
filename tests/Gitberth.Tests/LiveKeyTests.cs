using System.Security.Claims;
using System.Text;
using Gitberth.Security;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>
/// The sign-in's key (AdminAuthService.Keyed, LiveKey): the browser sends Gitberth's cookie to every port of its host, never
/// the storage of Gitberth's own address the key is in. A copy of the cookie alone (an app's, from the browser's own address
/// through a forwarder on the same machine) opens no live connection, uploads no backup and downloads no export (the
/// security review of 2026-12-17).
/// </summary>
public class LiveKeyTests
{
    private static ClaimsPrincipal Signed(string name = "admin") => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], CookieAuthenticationDefaults.AuthenticationScheme));

    private static readonly ClaimsPrincipal Guest = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "guest 3fa94c21"), new Claim(Guests.GuestPasses.Claim, "4")],
        CookieAuthenticationDefaults.AuthenticationScheme));

    private static async Task<(int Status, bool WentOn, string Said)> SendAsync(string path, ClaimsPrincipal? user, Action<HttpRequest>? with = null)
    {
        var context = new DefaultHttpContext { User = user ?? new ClaimsPrincipal(new ClaimsIdentity()) };
        var question = path.IndexOf('?', StringComparison.Ordinal);
        context.Request.Path = question < 0 ? path : path[..question];
        if (question >= 0) context.Request.QueryString = new QueryString(path[question..]);
        with?.Invoke(context.Request);
        context.Response.Body = new MemoryStream();
        var wentOn = false;
        await LiveKey.Middleware(context, _ =>
        {
            wentOn = true;
            return Task.CompletedTask;
        });
        return (context.Response.StatusCode, wentOn, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public void A_sign_ins_cookie_holds_its_keys_hash_and_name_never_the_key()
    {
        var (user, key, id) = AdminAuthService.Keyed(Signed());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", key);
        Assert.Matches("^[0-9a-f]{16}$", id);
        var hash = user.FindFirst(AdminAuthService.KeyClaim)!.Value;
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.DoesNotContain(user.Claims, c => c.Value.Contains(key, StringComparison.Ordinal));
        Assert.Equal(id, user.FindFirst(AdminAuthService.KeyIdClaim)!.Value);
        Assert.True(AdminAuthService.KeyMatches(user, key));
        Assert.False(AdminAuthService.KeyMatches(user, key[..^1]));
        Assert.False(AdminAuthService.KeyMatches(user, ""));
        Assert.False(AdminAuthService.KeyMatches(user, null));
        Assert.False(AdminAuthService.KeyMatches(user, new string('a', 201)));
        Assert.False(AdminAuthService.KeyMatches(Signed(), key));
        // Keyed again (a sign-in after the password changed): one key, the new one; the old one opens nothing.
        var (again, newer, _) = AdminAuthService.Keyed(user);
        Assert.Single(again.FindAll(AdminAuthService.KeyClaim));
        Assert.Single(again.FindAll(AdminAuthService.KeyIdClaim));
        Assert.True(AdminAuthService.KeyMatches(again, newer));
        Assert.False(AdminAuthService.KeyMatches(again, key));
    }

    [Fact]
    public async Task The_live_connection_and_a_backups_upload_need_the_sign_ins_key()
    {
        var (admin, key, _) = AdminAuthService.Keyed(Signed());
        const string refused = "This browser doesn't hold this sign-in's key: sign in to Gitberth again here.";
        // The cookie alone: its negotiate, its WebSocket, its long polling, a backup's upload. A key that isn't its own.
        Assert.Equal((401, false, refused), await SendAsync("/_blazor/negotiate?negotiateVersion=1", admin));
        Assert.Equal((401, false, refused), await SendAsync("/_blazor?id=Qx2u", admin));
        Assert.Equal((401, false, refused), await SendAsync("/backup/upload", admin));
        Assert.Equal((401, false, refused), await SendAsync("/_blazor/negotiate", admin, r => r.Headers.Authorization = "Bearer " + key[..^1] + "x"));
        Assert.Equal((401, false, refused), await SendAsync("/_blazor?id=Qx2u&access_token=" + Uri.EscapeDataString(AdminAuthService.Keyed(Signed()).Key), admin));

        // With it: as SignalR sends it (a negotiate's Authorization, a WebSocket's access_token), or a page's own header.
        Assert.Equal((200, true, ""), await SendAsync("/_blazor/negotiate?negotiateVersion=1", admin, r => r.Headers.Authorization = "Bearer " + key));
        Assert.Equal((200, true, ""), await SendAsync("/_blazor?id=Qx2u&access_token=" + Uri.EscapeDataString(key), admin));
        Assert.Equal((200, true, ""), await SendAsync("/backup/upload", admin, r => r.Headers[LiveKey.Header] = key));

        // No one signed in (a page that sends the browser to the sign-in page), a guest (its cookie is the pass address's
        // own, which no app gets), Blazor's own files and its farewell, and every other address: as before.
        Assert.Equal((200, true, ""), await SendAsync("/_blazor/negotiate", null));
        Assert.Equal((200, true, ""), await SendAsync("/_blazor/negotiate", Guest));
        Assert.Equal((200, true, ""), await SendAsync("/_blazor/initializers", admin));
        Assert.Equal((200, true, ""), await SendAsync("/_blazor/disconnect", admin));
        Assert.Equal((200, true, ""), await SendAsync("/settings", admin));
    }

    [Fact]
    public void Gitberth_checks_the_key_before_the_live_connection_is_mapped_and_after_the_sign_in_is_read()
    {
        var program = File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "Program.cs")).ReplaceLineEndings("\n");
        var check = program.IndexOf("\napp.Use(Gitberth.Security.LiveKey.Middleware);\n", StringComparison.Ordinal);
        Assert.InRange(check, program.IndexOf("app.UseAuthentication();", StringComparison.Ordinal), program.IndexOf("app.MapRazorComponents<App>()", StringComparison.Ordinal));
        Assert.Contains("app.MapPost(UploadPath, UploadAsync);", File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "Backup", "BackupEndpoints.cs")),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_on_the_sign_in_page_hands_over_its_key_before_it_goes_on_to_its_return_address()
    {
        // ASP.NET's cookie redirects a sign-in made on its sign-in page to the page's ReturnUrl by itself: the hand-off page
        // (with the sign-in's key) was never seen, and the page it went to sent the browser back to sign in, for ever (the
        // whole restore's sign-in, 2026-12-18). Gitberth's cookie leaves that to the hand-off page.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(AdminAuthService.ConfigureCookie);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.MapPost("/login", async (HttpContext c) =>
        {
            var (user, key, id) = AdminAuthService.Keyed(Signed());
            await c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, user, new Microsoft.AspNetCore.Authentication.AuthenticationProperties { IsPersistent = true });
            return Results.Text($"the hand-off page, {id}");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        var response = await client.PostAsync("/login?ReturnUrl=%2Frestoring", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("the hand-off page, ", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(response.Headers.Location);
        Assert.StartsWith("gitberth.auth=", response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("gitberth.auth=", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_export_needs_a_ticket_from_its_page_once_within_30_seconds()
    {
        var clock = new Clock { Now = DateTimeOffset.Parse("2026-12-18T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture) };
        var tickets = new WorkbenchTickets(clock);
        async Task<(bool Allowed, int Status)> GetAsync(string url, ClaimsPrincipal user)
        {
            var context = new DefaultHttpContext { User = user };
            var question = url.IndexOf('?', StringComparison.Ordinal);
            context.Request.Path = "/" + url[..question];
            context.Request.QueryString = new QueryString(url[question..]);
            context.Response.Body = new MemoryStream();
            var allowed = await ExportTickets.AllowsAsync(context, tickets, context.Request.Path);
            return (allowed, context.Response.StatusCode);
        }

        var url = ExportTickets.For(tickets, "admin", "audit/export?format=csv&range=all");
        Assert.Matches("^audit/export\\?format=csv&range=all&ticket=[A-Za-z0-9_-]{43}$", url);
        // Once, for the one it was given to, at the address it was given for.
        Assert.Equal((false, 403), await GetAsync(url.Replace("audit/export", "logs/export", StringComparison.Ordinal), Signed()));
        url = ExportTickets.For(tickets, "admin", "audit/export?format=csv&range=all");
        Assert.Equal((false, 403), await GetAsync(url, Signed("guest 3fa94c21")));
        url = ExportTickets.For(tickets, "admin", "audit/export?format=csv&range=all");
        Assert.Equal((true, 200), await GetAsync(url, Signed()));
        Assert.Equal((false, 403), await GetAsync(url, Signed()));
        // Without one, or a late one, it's refused: a copy of the cookie gets none (only the page's live connection gives them).
        Assert.Equal((false, 403), await GetAsync("audit/export?format=csv&range=all", Signed()));
        var late = ExportTickets.For(tickets, "admin", "logs/export?key=gb-site");
        clock.Now += TimeSpan.FromSeconds(31);
        Assert.Equal((false, 403), await GetAsync(late, Signed()));
        Assert.Equal((false, 403), await GetAsync(ExportTickets.For(tickets, "admin", "logs/export?key=gb-site"), new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_exports_and_the_upload_are_ticketed_and_keyed_where_they_are_mapped_and_clicked()
    {
        // Each export's endpoint takes its ticket first; each button that downloads one asks its page for a ticket.
        foreach (var file in new[] { Path.Combine("Audit", "AuditFilter.cs"), Path.Combine("Logs", "LogEndpoints.cs") })
            Assert.Contains("if (!await Security.ExportTickets.AllowsAsync(context, tickets, ExportPath)) return;",
                File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", file)), StringComparison.Ordinal);
        foreach (var page in new[] { Path.Combine("Pages", "AuditLog.razor"), Path.Combine("Shared", "AuditLogSection.razor"), Path.Combine("Shared", "LogHistory.razor") })
        {
            var text = File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "Components", page));
            Assert.DoesNotContain("Href=\"@AuditEndpoints.ExportUrl", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Href=\"@ExportUrl\"", text, StringComparison.Ordinal);
            Assert.Contains("ExportTickets.For(Tickets, Gitberth.Security.ExportTickets.User, url)", text, StringComparison.Ordinal);
        }
        // The page's own upload sends the key, and every page starts Blazor with it.
        var js = File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "wwwroot", "js", "gitberth.js"));
        Assert.Contains("xhr.setRequestHeader('X-Gitberth-Key', window.gitberth.liveKey?.() ?? '');", js, StringComparison.Ordinal);
        var app = File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "Components", "App.razor"));
        Assert.Contains("_framework/blazor.web.js\"]\" autostart=\"false\"", app, StringComparison.Ordinal);
        Assert.Contains("accessTokenFactory: () => g.liveKey()", File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "wwwroot", "js", "key.js")), StringComparison.Ordinal);
    }
}
