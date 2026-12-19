using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Gitberth.Domains;
using Gitberth.Guests;
using Gitberth.Public;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Guest passes: a random address under the sites' domain and a 256-hex-character key, kept only as its hash; the right
/// key signs a guest in (once for a one-time pass), three wrong ones end the pass; a pass ends when it's revoked or its
/// time is up. Its address, as the tunnel brings it (the marker host), is a key prompt, then Gitberth for that guest only.
/// </summary>
public sealed class GuestPassesTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig : IDisposable
    {
        public AppsRig Apps { get; } = new();
        public Audit.AuditLog Audit { get; } = new();
        public Clock Clock { get; } = new();
        public GuestPasses Passes { get; }

        public Rig() => Passes = new GuestPasses(Apps.Db, Apps.Domains, NullLogger<GuestPasses>.Instance, Audit, Clock);

        public Task DomainAsync() => Apps.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");

        public void Dispose() => Apps.Dispose();
    }

    private static string Wrong(string key) => (key[0] == 'a' ? "b" : "a") + key[1..];

    // ---- The service ----

    [Fact]
    public async Task Without_the_sites_domain_no_pass_is_made()
    {
        using var rig = new Rig();
        var (made, why) = await rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Hour, "admin");
        Assert.Null(made);
        Assert.StartsWith("Guest passes need the sites' domain", why);
    }

    [Fact]
    public async Task A_pass_has_a_random_address_and_a_key_kept_only_as_its_hash()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var (made, why) = await rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Hour, "admin");
        Assert.Null(why);
        var pass = made!.Pass;
        Assert.Matches("^[0-9a-f]{256}$", made.Key);
        Assert.Matches("^[0-9a-f]{8}$", pass.Label);
        Assert.Equal($"https://{pass.Label}.example.net", pass.Address);
        Assert.Equal(rig.Clock.Now.UtcDateTime.AddHours(1), pass.ClosesAt);
        await using (var db = await rig.Apps.Db.CreateDbContextAsync())
        {
            var row = await db.GuestPasses.SingleAsync();
            Assert.Equal(GuestPasses.Hash(made.Key), row.KeyHash);
            Assert.Equal(made.Key[^4..], row.KeyEnd);
            Assert.DoesNotContain(made.Key[..32], string.Join("|", row.Label, row.Domain, row.KeyHash, row.KeyEnd, row.CreatedBy));
        }
        var other = (await rig.Passes.CreateAsync(oneTime: true, GuestOpenFor.Always, "admin")).Made!;
        Assert.NotEqual(pass.Label, other.Pass.Label);
        Assert.NotEqual(made.Key, other.Key);
        Assert.Null(other.Pass.ClosesAt);
        Assert.Contains(rig.Audit.Entries, e => e.Action == "guest.create" && e.Summary.Contains(pass.Address, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_right_key_signs_a_guest_in_and_the_third_wrong_one_ends_the_pass()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var made = (await rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Day, "admin")).Made!;
        var label = made.Pass.Label;
        Assert.Equal(GuestKeyResult.SignedIn, (await rig.Passes.TryKeyAsync(label, made.Key, "203.0.113.9")).Result);
        Assert.Equal(GuestKeyResult.SignedIn, (await rig.Passes.TryKeyAsync(label, " " + made.Key.ToUpperInvariant() + "\n", null)).Result);
        int? ended = null;
        rig.Passes.Ended += id => ended = id;

        var first = await rig.Passes.TryKeyAsync(label, Wrong(made.Key), "203.0.113.9");
        Assert.Equal((GuestKeyResult.Wrong, 2), (first.Result, first.Pass!.TriesLeft));
        var second = await rig.Passes.TryKeyAsync(label, "", null);
        Assert.Equal((GuestKeyResult.Wrong, 1), (second.Result, second.Pass!.TriesLeft));
        Assert.Equal(GuestKeyResult.Ended, (await rig.Passes.TryKeyAsync(label, "not a key", "203.0.113.9")).Result);
        Assert.Equal(made.Pass.Id, ended);
        Assert.Null(await rig.Passes.LiveAsync(label));
        // Ended: even the right key signs no one in.
        Assert.Equal(GuestKeyResult.Ended, (await rig.Passes.TryKeyAsync(label, made.Key, null)).Result);
        var listed = Assert.Single(await rig.Passes.ListAsync());
        Assert.Equal(("three wrong keys", 2), (listed.EndReason, listed.SignIns));
        var audit = rig.Audit.Entries;
        Assert.Equal(2, audit.Count(e => e.Action == "guest.signin"));
        Assert.Contains(audit, e => e.Action == "guest.wrongkey" && e.Summary.Contains("from 203.0.113.9: 2 more and it ends", StringComparison.Ordinal));
        Assert.Contains(audit, e => e.Action == "guest.end" && e.Summary.Contains("three wrong keys", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_one_time_key_signs_in_once_and_a_second_try_with_it_isnt_a_wrong_key()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var made = (await rig.Passes.CreateAsync(oneTime: true, GuestOpenFor.Hour, "admin")).Made!;
        Assert.Equal(GuestKeyResult.SignedIn, (await rig.Passes.TryKeyAsync(made.Pass.Label, made.Key, null)).Result);
        var again = await rig.Passes.TryKeyAsync(made.Pass.Label, made.Key, null);
        Assert.Equal(GuestKeyResult.UsedUp, again.Result);
        Assert.Equal(0, again.Pass!.WrongKeys);
        // The guest it signed in keeps going until the pass ends.
        Assert.NotNull(await rig.Passes.LiveAsync(made.Pass.Label));
        Assert.True(again.Pass.UsedUp);
    }

    [Fact]
    public async Task A_pass_ends_when_its_time_is_up_or_it_is_revoked_and_a_guest_with_it_is_signed_out()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var soon = (await rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.HalfHour, "admin")).Made!;
        var always = (await rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Always, "admin")).Made!;
        var guest = GuestPasses.Principal(soon.Pass, "stamp");
        Assert.True(GuestPasses.IsGuest(guest));
        Assert.Equal(soon.Pass.Id, GuestPasses.PassIdOf(guest));
        Assert.True(await rig.Passes.AllowsAsync(guest));
        Assert.True(await rig.Passes.AllowsAsync(AdminAuthService.Principal("stamp")));

        rig.Clock.Now += TimeSpan.FromMinutes(31);
        Assert.Null(await rig.Passes.LiveAsync(soon.Pass.Label));
        Assert.False(await rig.Passes.AllowsAsync(guest));
        var ended = new List<int>();
        rig.Passes.Ended += ended.Add;
        Assert.Equal(1, await rig.Passes.ExpireAsync());
        Assert.Equal([soon.Pass.Id], ended);
        Assert.Contains(await rig.Passes.ListAsync(), p => p.Id == soon.Pass.Id && p.EndReason == "its time was up");
        Assert.Equal(0, await rig.Passes.ExpireAsync());

        // Always open: until it's revoked.
        rig.Clock.Now += TimeSpan.FromDays(400);
        Assert.NotNull(await rig.Passes.LiveAsync(always.Pass.Label));
        Assert.Null(await rig.Passes.RevokeAsync(always.Pass.Id));
        Assert.Equal([soon.Pass.Id, always.Pass.Id], ended);
        Assert.Null(await rig.Passes.LiveAsync(always.Pass.Label));
        Assert.Contains(rig.Audit.Entries, e => e.Action == "guest.revoke");
        // Ended over 30 days ago: off the list.
        rig.Clock.Now += TimeSpan.FromDays(31);
        await rig.Passes.ExpireAsync();
        Assert.Empty(await rig.Passes.ListAsync());
    }

    // ---- Its address, through the tunnel ----

    [Fact]
    public void A_pass_has_a_marker_host_of_its_own()
    {
        Assert.Equal("g-3fa94c21.guest.gitberth.invalid", MarkerHosts.Guest("3fa94c21"));
        Assert.Equal(new Marker(MarkerKind.Guest, null, "3fa94c21"), MarkerHosts.Parse("G-3FA94C21.guest.gitberth.invalid:443"));
        Assert.True(MarkerHosts.IsMarker(MarkerHosts.Guest("3fa94c21")));
        Assert.Null(MarkerHosts.Parse("g-3fa94c2.guest.gitberth.invalid"));
        Assert.Null(MarkerHosts.Parse("g-3fa94c21x.guest.gitberth.invalid"));
        Assert.Null(MarkerHosts.Parse("g-zzzzzzzz.guest.gitberth.invalid"));
    }

    [Fact]
    public void Each_pass_alive_gets_a_route_ahead_of_the_wildcard_and_an_ended_ones_goes()
    {
        var current = (JsonArray)JsonNode.Parse("""[{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""")!;
        var plan = TunnelRoutes.PlanGuests(current, [("3fa94c21.example.net", MarkerHosts.Guest("3fa94c21"))], "http://localhost:8080");
        Assert.Equal("""[{"hostname":"3fa94c21.example.net","service":"http://localhost:8080","originRequest":{"httpHostHeader":"g-3fa94c21.guest.gitberth.invalid"}},{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""",
            plan.Ingress.ToJsonString());
        Assert.Equal("Routed https://3fa94c21.example.net to Gitberth, for a guest pass", Assert.Single(plan.Notes).Text);
        Assert.False(TunnelRoutes.PlanGuests(plan.Ingress, [("3fa94c21.example.net", MarkerHosts.Guest("3fa94c21"))], "http://localhost:8080").Changed);
        // Ended: its route goes, and nothing else does.
        var gone = TunnelRoutes.PlanGuests(plan.Ingress, [], "http://localhost:8080");
        Assert.Equal(current.ToJsonString(), gone.Ingress.ToJsonString());
        Assert.Equal("Removed the route of the guest pass at 3fa94c21.example.net: it ended", Assert.Single(gone.Notes).Text);
        // cloudflared can't reach Gitberth: no route would work, so none stays.
        Assert.Equal(current.ToJsonString(), TunnelRoutes.PlanGuests(plan.Ingress, [("3fa94c21.example.net", MarkerHosts.Guest("3fa94c21"))], null).Ingress.ToJsonString());
    }

    // The gate, as Program.cs has it: every response's headers, the public pages' middleware, then sign-ins, and Gitberth's
    // pages behind them.
    private sealed class Gate : IAsyncDisposable
    {
        public Rig Rig { get; } = new();
        private WebApplication _app = default!;
        private HttpClient _client = default!;

        public static async Task<Gate> StartAsync()
        {
            var gate = new Gate();
            await gate.Rig.DomainAsync();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(gate.Rig.Passes);
            builder.Services.AddSingleton(gate.Rig.Apps.Settings);
            builder.Services.AddSingleton(gate.Rig.Apps.Options);
            builder.Services.AddSingleton<LoginThrottle>();
            builder.Services.AddSingleton<AdminAuthService>();
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
            {
                o.LoginPath = "/login";
                o.Cookie.Name = "gitberth.auth";
                o.Events.OnValidatePrincipal = AdminAuthService.ValidateCookieAsync;
            });
            builder.Services.AddAuthorization();
            gate._app = builder.Build();
            gate._app.Use(UiHeaders.Middleware);
            gate._app.Use(PublicPages.Middleware);
            gate._app.UseAuthentication();
            gate._app.UseAuthorization();
            gate._app.MapGet("/", (HttpContext c) => Results.Text($"UI {c.User.Identity?.Name} at {c.Request.Scheme}://{c.Request.Host}")).RequireAuthorization();
            gate._app.MapGet("/api/v1/tools", () => Results.Text("API"));
            gate._app.MapPost("/admin-sign-in", async (HttpContext c, AdminAuthService auth) =>
                await c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, await auth.PrincipalAsync()));
            await gate._app.StartAsync();
            gate._client = gate._app.GetTestClient();
            return gate;
        }

        public async Task<(HttpResponseMessage Response, string Body)> SendAsync(string host, HttpMethod method, string path, string? cookie = null, string? key = null,
            string? origin = null)
        {
            using var request = new HttpRequestMessage(method, $"http://{host}{path}");
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (origin is not null) request.Headers.Add("Origin", origin);
            if (key is not null) request.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("key", key)]);
            var response = await _client.SendAsync(request);
            return (response, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        }

        public static string? CookieOf(HttpResponseMessage response) =>
            response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith("gitberth.auth=", StringComparison.Ordinal)) : null;

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            Rig.Dispose();
        }
    }

    [Fact]
    public async Task A_pass_address_asks_for_the_key_then_lets_that_guest_in_and_nothing_else()
    {
        await using var gate = await Gate.StartAsync();
        var made = (await gate.Rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Hour, "admin")).Made!;
        var host = MarkerHosts.Guest(made.Pass.Label);

        // Not signed in: the key prompt, whatever the path, and never the UI or the admin's sign-in.
        var (prompt, page) = await gate.SendAsync(host, HttpMethod.Get, "/apps/anything");
        Assert.Equal(HttpStatusCode.OK, prompt.StatusCode);
        Assert.Contains("Sign in with a guest pass", page);
        Assert.Contains(made.Pass.Host, page);
        Assert.Contains("no-store", prompt.Headers.CacheControl!.ToString());
        Assert.Contains("frame-ancestors 'none'", string.Join(" ", prompt.Headers.GetValues("Content-Security-Policy")));
        Assert.DoesNotContain("UI ", page);
        Assert.Equal(HttpStatusCode.NotFound, (await gate.SendAsync(host, HttpMethod.Post, "/admin-sign-in")).Response.StatusCode);

        // A wrong key: said, and counted.
        var (wrong, said) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: Wrong(made.Key));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("2 more wrong keys end the pass.", said);
        Assert.Null(Gate.CookieOf(wrong));

        // The right key: signed in, back at the address's root, under its own name.
        var (right, _) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: made.Key);
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Equal("/", right.Headers.Location!.OriginalString);
        var cookie = Gate.CookieOf(right)!;
        var (home, ui) = await gate.SendAsync(host, HttpMethod.Get, "/", cookie);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal($"UI guest {made.Pass.Label} at https://{made.Pass.Host}", ui);
        // Never in another site's frame, and no Referer with the pass's address to a site the guest opens from it.
        Assert.Equal(("DENY", "frame-ancestors 'none'", "same-origin"), (string.Join(",", home.Headers.GetValues("X-Frame-Options")),
            string.Join(",", home.Headers.GetValues("Content-Security-Policy")), string.Join(",", home.Headers.GetValues("Referrer-Policy"))));
        // Not the API, and not the sign-in page.
        Assert.Equal(HttpStatusCode.NotFound, (await gate.SendAsync(host, HttpMethod.Get, "/api/v1/tools", cookie)).Response.StatusCode);
        var login = (await gate.SendAsync(host, HttpMethod.Get, "/login", cookie)).Response;
        Assert.Equal(("/", HttpStatusCode.Redirect), (login.Headers.Location!.OriginalString, login.StatusCode));

        // The admin's own sign-in doesn't open a pass's address: still the prompt.
        var admin = Gate.CookieOf((await gate.SendAsync("gitberth.lan", HttpMethod.Post, "/admin-sign-in")).Response)!;
        Assert.Contains("Sign in with a guest pass", (await gate.SendAsync(host, HttpMethod.Get, "/", admin)).Body);

        // Revoked: the guest's sign-in no longer counts, and the address says so.
        Assert.Null(await gate.Rig.Passes.RevokeAsync(made.Pass.Id));
        var (after, ended) = await gate.SendAsync(host, HttpMethod.Get, "/", cookie);
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
        Assert.Contains("This guest pass doesn't work", ended);
    }

    [Fact]
    public async Task A_key_sent_from_another_sites_page_isnt_tried_so_a_page_that_learned_the_address_cant_end_the_pass()
    {
        await using var gate = await Gate.StartAsync();
        var made = (await gate.Rig.Passes.CreateAsync(oneTime: false, GuestOpenFor.Day, "admin")).Made!;
        var host = MarkerHosts.Guest(made.Pass.Label);
        var own = $"https://{made.Pass.Host}";

        // The prompt's own form sends its address as the Origin (a no-referrer page's would say "null").
        var (prompt, _) = await gate.SendAsync(host, HttpMethod.Get, "/");
        Assert.Equal("same-origin", string.Join(",", prompt.Headers.GetValues("Referrer-Policy")));

        // An app's page on another port of Gitberth's host, a site under the pass's domain, an opaque origin: three wrong
        // keys from each, none tried.
        foreach (var origin in new[] { "https://evil.example.net", "http://10.1.1.80:3002", "null" })
            for (var i = 0; i < 3; i++)
            {
                var (refused, said) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: "nope", origin: origin);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Contains("This key wasn't tried", said);
            }

        // The pass has all its tries: a wrong key from its own page is the first, and the right one signs in.
        var (wrong, counted) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: "nope", origin: own);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("2 more wrong keys end the pass.", counted);
        var (right, _) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: made.Key, origin: own);
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.NotNull(Gate.CookieOf(right));
    }

    [Fact]
    public async Task Three_wrong_keys_end_the_pass_and_a_one_time_key_takes_one_guest()
    {
        await using var gate = await Gate.StartAsync();
        var made = (await gate.Rig.Passes.CreateAsync(oneTime: true, GuestOpenFor.Day, "admin")).Made!;
        var host = MarkerHosts.Guest(made.Pass.Label);
        var first = Gate.CookieOf((await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: made.Key)).Response);
        Assert.NotNull(first);
        var (again, used) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: made.Key);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        Assert.Contains("This key was used already", used);
        // The guest it signed in is still in.
        Assert.StartsWith("UI guest", (await gate.SendAsync(host, HttpMethod.Get, "/", first)).Body);

        // Three wrong keys: the pass ends, and its guest with it.
        await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: "nope");
        Assert.Contains("One more wrong key ends the pass.", (await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: "nope")).Body);
        var (third, gone) = await gate.SendAsync(host, HttpMethod.Post, GuestGate.KeyPath, key: "nope");
        Assert.Equal(HttpStatusCode.NotFound, third.StatusCode);
        Assert.Contains("doesn't work any more", gone);
        Assert.Contains("This guest pass doesn't work", (await gate.SendAsync(host, HttpMethod.Get, "/", first)).Body);
        // A name nobody has a pass for.
        Assert.Equal(HttpStatusCode.NotFound, (await gate.SendAsync(MarkerHosts.Guest("00000000"), HttpMethod.Get, "/")).Response.StatusCode);
    }
}
