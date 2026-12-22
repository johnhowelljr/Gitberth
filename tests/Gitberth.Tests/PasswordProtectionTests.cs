using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Protection;
using Gitberth.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Password protection (D1): the signed cookie, wrong passwords counted per address, share links and the bypass secret,
/// the password page's words, the edge's gate for each scope (previews too), and the plan that sends a protected app's
/// domains through the edge or holds them back.
/// </summary>
public sealed class PasswordProtectionTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset At { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => At;
    }

    // ---- The cookie ----

    [Fact]
    public void A_cookie_lets_in_only_its_own_guard_under_its_version_until_its_end()
    {
        var value = ProtectionCookie.Make(Key, "a12", 3, Now.AddDays(30), "orb.example.com");
        Assert.StartsWith("v1.a12.3.", value);
        Assert.True(ProtectionCookie.Verify(Key, value, "a12", 3, Now, "orb.example.com", out var link));
        Assert.Null(link);
        // Another app's guard, a new password (its version), past its end, another key: no.
        Assert.False(ProtectionCookie.Verify(Key, value, "a13", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "s12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "a12", 4, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "a12", 3, Now.AddDays(30), "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key.Reverse().ToArray(), value, "a12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, null, "a12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, "", "a12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, "v1.a12.3", "a12", 3, Now, "orb.example.com", out _));
    }

    [Fact]
    public void A_cookie_lets_in_only_on_the_host_it_was_given_on()
    {
        // The security review of 2026-12-21: a preview's code saw the cookie its visitor signed in with, and it opened
        // production for 30 days. The signature covers the host now.
        var value = ProtectionCookie.Make(Key, "a12", 3, Now.AddDays(30), "orb-pr-3.example.com");
        Assert.True(ProtectionCookie.Verify(Key, value, "a12", 3, Now, "orb-pr-3.example.com", out _));
        Assert.True(ProtectionCookie.Verify(Key, value, "a12", 3, Now, "ORB-PR-3.example.com.", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "a12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "a12", 3, Now, "", out _));
        Assert.False(ProtectionCookie.Verify(Key, value, "a12", 3, Now, null, out _));
    }

    [Fact]
    public void A_tampered_cookie_is_refused()
    {
        var value = ProtectionCookie.Make(Key, "a12", 3, Now.AddDays(1), "orb.example.com");
        var parts = value.Split('.');
        // A later end with the old signature, another version, a changed signature.
        Assert.False(ProtectionCookie.Verify(Key, string.Join('.', parts[0], parts[1], parts[2], (long.Parse(parts[3]) + 86400).ToString(), parts[4]), "a12", 3, Now, "orb.example.com", out _));
        Assert.False(ProtectionCookie.Verify(Key, string.Join('.', parts[0], parts[1], "4", parts[3], parts[4]), "a12", 4, Now, "orb.example.com", out _));
        var sig = parts[4].ToCharArray();
        sig[0] = sig[0] == 'A' ? 'B' : 'A';
        Assert.False(ProtectionCookie.Verify(Key, string.Join('.', parts[0], parts[1], parts[2], parts[3], new string(sig)), "a12", 3, Now, "orb.example.com", out _));
        // A link's cookie claimed by changing a password cookie's holder.
        Assert.False(ProtectionCookie.Verify(Key, string.Join('.', parts[0], "a12-l7", parts[2], parts[3], parts[4]), "a12", 3, Now, "orb.example.com", out _));
    }

    [Fact]
    public void A_share_links_cookie_names_its_link()
    {
        var value = ProtectionCookie.Make(Key, "a12", 0, Now.AddDays(1), "orb.example.com", link: 7);
        Assert.StartsWith("v1.a12-l7.0.", value);
        Assert.True(ProtectionCookie.Verify(Key, value, "a12", 0, Now, "orb.example.com", out var link));
        Assert.Equal(7, link);
        Assert.False(ProtectionCookie.Verify(Key, value, "a1", 0, Now, "orb.example.com", out _));
    }

    [Fact]
    public void The_cookie_is_http_only_lax_and_secure_on_https()
    {
        var https = ProtectionCookie.Header("v", Now.AddDays(30), Now, secure: true);
        Assert.Equal("_gitberth_protection=v; Path=/; Max-Age=2592000; Expires=Wed, 20 Jan 2027 12:00:00 GMT; HttpOnly; SameSite=Lax; Secure", https);
        Assert.EndsWith("; HttpOnly; SameSite=Lax", ProtectionCookie.Header("v", Now.AddDays(1), Now, secure: false));
        // For a page in another site's frame: SameSite=None, which needs Secure.
        Assert.EndsWith("; HttpOnly; SameSite=None; Secure", ProtectionCookie.Header("v", Now.AddDays(1), Now, secure: false, sameSiteNone: true));
    }

    [Theory]
    [InlineData("a12", GuardKind.App, 12)]
    [InlineData("s5", GuardKind.Site, 5)]
    [InlineData("f17", GuardKind.Fork, 17)]
    public void A_guard_names_an_app_a_site_or_a_forks_preview(string guard, GuardKind kind, int id) => Assert.Equal((kind, id), ProtectionCookie.ParseGuard(guard));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("a0")]
    [InlineData("a012")]
    [InlineData("x12")]
    [InlineData("a-1")]
    [InlineData("a12-l3")]
    public void Anything_else_is_no_guard(string? guard) => Assert.Null(ProtectionCookie.ParseGuard(guard));

    // ---- Wrong passwords ----

    [Fact]
    public void Ten_tries_from_an_address_stop_its_tries_until_the_window_is_over()
    {
        // A try is counted as it's taken, before its password is checked (the security review of 2026-12-21: thousands sent
        // in the same moment all got past a count that grew only as each was checked).
        var clock = new Clock();
        var throttle = new ProtectionThrottle(clock);
        for (var n = 0; n < ProtectionThrottle.Tries; n++) Assert.Null(throttle.Take("198.51.100.7"));
        Assert.Equal(ProtectionThrottle.Window, throttle.Take("198.51.100.7"));
        Assert.Equal(ProtectionThrottle.Window, throttle.Wait("198.51.100.7"));
        // Another address isn't held back.
        Assert.Null(throttle.Take("203.0.113.9"));
        clock.At = Now.AddMinutes(10);
        Assert.Equal(TimeSpan.FromMinutes(5), throttle.Take("198.51.100.7"));
        clock.At = Now.AddMinutes(15);
        Assert.Null(throttle.Take("198.51.100.7"));
        // The right password takes its try back; the wrong ones before it still count.
        for (var n = 1; n < ProtectionThrottle.Tries; n++) throttle.Take("198.51.100.7");
        throttle.Undo("198.51.100.7");
        Assert.Null(throttle.Take("198.51.100.7"));
        Assert.NotNull(throttle.Take("198.51.100.7"));
    }

    [Fact]
    public void An_ipv6_address_is_counted_by_its_64()
    {
        // One visitor usually has a whole /64: a new address in it every few tries got ten more.
        var throttle = new ProtectionThrottle(new Clock());
        for (var n = 0; n < ProtectionThrottle.Tries; n++) Assert.Null(throttle.Take($"2001:db8:1:2:{n + 1:x}::1"));
        Assert.NotNull(throttle.Take("2001:db8:1:2:ffff:ffff:ffff:ffff"));
        Assert.Null(throttle.Take("2001:db8:1:3::1"));
        Assert.Equal("2001:db8:1:2::/64", ProtectionThrottle.KeyOf("2001:db8:1:2:aaaa::1"));
        Assert.Equal("198.51.100.7", ProtectionThrottle.KeyOf("::ffff:198.51.100.7"));
        Assert.Equal("unknown", ProtectionThrottle.KeyOf("unknown"));
    }

    [Fact]
    public void A_guard_takes_so_many_tries_a_minute_from_every_address_together()
    {
        var clock = new Clock();
        var throttle = new ProtectionThrottle(clock);
        for (var n = 0; n < ProtectionThrottle.GuardTries; n++) Assert.Null(throttle.TakeGuard("a12"));
        Assert.Equal(TimeSpan.FromMinutes(1), throttle.TakeGuard("a12"));
        Assert.Null(throttle.TakeGuard("a13"));
        clock.At = Now.AddMinutes(1);
        Assert.Null(throttle.TakeGuard("a12"));
    }

    [Fact]
    public async Task Cloudflareds_addresses_are_read_again_only_now_and_then()
    {
        var clock = new Clock();
        var reads = 0;
        IReadOnlySet<string> found = new HashSet<string> { "172.18.0.2" };
        var peers = new TunnelPeers(_ =>
        {
            reads++;
            return Task.FromResult(found);
        }, clock);
        Assert.True(await peers.TrustsAsync("172.18.0.2"));
        Assert.False(await peers.TrustsAsync("172.18.0.9"));
        Assert.Equal(1, reads);
        // cloudflared made again, at a new address: found at the next read, at most 15 seconds on.
        found = new HashSet<string> { "172.18.0.7" };
        Assert.False(await peers.TrustsAsync("172.18.0.7"));
        clock.At = Now.AddSeconds(15);
        Assert.True(await peers.TrustsAsync("172.18.0.7"));
        Assert.Equal(2, reads);
        Assert.False(await peers.TrustsAsync("172.18.0.2"));
        // An address is cloudflared's exactly: another in its IPv6 network's /64 (every container's there) isn't.
        var six = new TunnelPeers(_ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "fd00:1:2:3::2" }), clock);
        Assert.True(await six.TrustsAsync("fd00:1:2:3:0:0:0:2"));
        Assert.False(await six.TrustsAsync("fd00:1:2:3::9"));
        Assert.True(await peers.TrustsAsync("::ffff:172.18.0.7"));
        // The engine can't be asked: what was known stays.
        clock.At = Now.AddMinutes(2);
        var failing = new TunnelPeers(_ => throw new InvalidOperationException("no engine"), clock);
        Assert.False(await failing.TrustsAsync("172.18.0.7"));
        Assert.Equal(["172.18.0.3", "fd00::3"], DomainService.AddressesOn("""{"gitberth":{"IPAddress":"172.18.0.3","GlobalIPv6Address":"fd00::3"},"bridge":{"IPAddress":"172.17.0.5"}}""", "gitberth").Order());
        Assert.Empty(DomainService.AddressesOn("""{"bridge":{"IPAddress":"172.17.0.5"}}""", "gitberth"));
        Assert.Empty(DomainService.AddressesOn("not json", "gitberth"));
    }

    // ---- The bypass secret, share tokens in the address ----

    [Fact]
    public void Secrets_are_compared_whole_whatever_their_lengths()
    {
        Assert.True(ProtectionService.SameSecret("s3cr3t-value", "s3cr3t-value"));
        Assert.False(ProtectionService.SameSecret("s3cr3t-valu", "s3cr3t-value"));
        Assert.False(ProtectionService.SameSecret("s3cr3t-valuf", "s3cr3t-value"));
        Assert.False(ProtectionService.SameSecret("", "s3cr3t-value"));
    }

    [Theory]
    [InlineData("/p?_vercel_share=tok&y=2", "tok", "/p?y=2")]
    [InlineData("/p?a=1&_gitberth_share=tok", "tok", "/p?a=1")]
    [InlineData("/?_vercel_share=tok", "tok", "/")]
    [InlineData("/x?_vercel_share=a%2Bb&_gitberth_share=c", "a+b", "/x")]
    [InlineData("/x?q=1", null, "/x?q=1")]
    [InlineData("/x", null, "/x")]
    public void A_share_token_comes_out_of_the_address_and_the_rest_stays(string uri, string? token, string rest) =>
        Assert.Equal((token, rest), ProtectionGate.ShareToken(uri));

    // ---- The page ----

    [Fact]
    public void The_page_has_the_apps_name_a_password_field_and_nothing_about_gitberth()
    {
        var html = ProtectionPage.Html("inkwell <beta>", ProtectionPage.WrongWords, "/dash?x=1");
        Assert.Contains("<title>inkwell &lt;beta&gt;</title>", html);
        Assert.Contains("<h1>inkwell &lt;beta&gt;</h1>", html);
        Assert.Contains("This site is protected. Enter its password to continue.", html);
        Assert.Contains("<p class=\"bad\" role=\"alert\">That isn&#39;t the password. Try again.</p>", html);
        Assert.Contains("<form method=\"post\" action=\"/_gitberth/protection\">", html);
        Assert.Contains("name=\"next\" value=\"/dash?x=1\"", html);
        Assert.Contains("type=\"password\"", html);
        // Nothing about Gitberth but the form's own path on the address.
        Assert.DoesNotContain("Gitberth", html.Replace(ProtectionPage.FormPath, ""), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Gitberth", ProtectionPage.WaitHtml, StringComparison.OrdinalIgnoreCase);
        // nginx's return text: no quote or $ in it.
        Assert.DoesNotContain("'", ProtectionPage.WaitHtml);
        Assert.DoesNotContain("$", ProtectionPage.WaitHtml);
    }

    [Theory]
    [InlineData("/dash?x=1", "/dash?x=1")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("//evil.example/", "/")]
    [InlineData("/\\evil.example/", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("/_gitberth/protection", "/")]
    [InlineData("/a\nb", "/")]
    public void After_the_password_a_visitor_goes_back_to_a_path_of_this_address_only(string? next, string expected) =>
        Assert.Equal(expected, ProtectionPage.Next(next));

    [Fact]
    public void Too_many_wrong_passwords_say_how_long_to_wait()
    {
        Assert.Equal("Too many wrong passwords from your address. Wait 15 minutes, then try again.", ProtectionPage.ThrottledWords(TimeSpan.FromMinutes(15)));
        Assert.Equal("Too many wrong passwords from your address. Wait 1 minute, then try again.", ProtectionPage.ThrottledWords(TimeSpan.FromSeconds(20)));
    }

    // ---- Which domains a password guards ----

    private static AppDefinition Production(PasswordScope scope) => new() { Id = 12, Name = "inkwell", PasswordScope = scope };

    private static AppDefinition Preview() => new() { Id = 40, Name = "inkwell (pr 3)", ParentAppId = 12 };

    [Theory]
    [InlineData(PasswordScope.Off, null, null)]
    [InlineData(PasswordScope.All, "a12", "a12")]
    [InlineData(PasswordScope.Production, "a12", null)]
    [InlineData(PasswordScope.Previews, null, "a12")]
    public void The_scope_says_whose_domains_ask(PasswordScope scope, string? production, string? preview)
    {
        var parent = Production(scope);
        Assert.Equal(production, ProtectionService.GuardOf(parent, null));
        // A preview asks for its parent's password, under its parent's guard; a pull request from a fork's preview under a
        // guard of its own.
        Assert.Equal(preview, ProtectionService.GuardOf(Preview(), parent));
        Assert.Equal(preview is null ? null : "f40", ProtectionService.GuardOf(Preview(), parent, fork: true));
        Assert.Null(ProtectionService.GuardOf(Preview(), null));
    }

    // ---- The edge's gate ----

    private static readonly EdgeGuard Gate = new("gitberth:8080", "0123456789abcdef0123456789abcdef01234567");

    [Fact]
    public void A_guarded_address_gets_the_gate_in_front_and_its_own_server_behind_it()
    {
        var sites = new List<EdgeSite>
        {
            new("inkwell.example.com", null, "http://gb-inkwell:3000", null, 1, true, "a1"),
            new("harbor.example.com", null, "http://gb-harbor:3000", null, 2, true),
        };
        var config = NginxRouting.EdgeConfig(sites, guard: Gate);
        // Gitberth, found by name on its network, and the servers behind the gates.
        Assert.Contains("upstream gb_gitberth {\n    zone gb_gitberth 64k;\n    server gitberth:8080 resolve;\n    keepalive 8;\n}\n", config);
        Assert.Contains("upstream gb_gated {\n    server 127.0.0.1:8190;\n    keepalive 32;\n}\n", config);
        Assert.Contains("proxy_cache_path /var/cache/nginx/gitberth-protection levels=1:2 keys_zone=gb_protect:4m max_size=32m inactive=10m use_temp_path=off;", config);
        // The gate on port 80 for inkwell, its own server behind it; harbor as it was.
        Assert.Contains(NginxRouting.GateMarker + "\n    listen 80;\n    server_name inkwell.example.com;\n    access_log off;", config);
        Assert.Contains("server {\n    listen 127.0.0.1:8190;\n    server_name inkwell.example.com;\n    access_log /dev/stdout gb_app;", config);
        Assert.Contains("server {\n    listen 80;\n    server_name harbor.example.com;", config);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(config, "auth_request /.gitberth-check;"));
        // Every request is checked first; the page, the form and share links go to Gitberth, with the edge's key.
        Assert.Contains("    set $gb_guard \"a1\";\n", config);
        Assert.Contains("if ($arg__vercel_share != \"\") { rewrite ^ /.gitberth-share last; }", config);
        Assert.Contains("if ($arg__gitberth_share != \"\") { rewrite ^ /.gitberth-share last; }", config);
        Assert.Contains("location = /_gitberth/protection {\n        client_max_body_size 16k;\n        proxy_pass http://gb_gitberth/form;", config);
        Assert.Contains("proxy_set_header Host protect.gitberth.invalid;", config);
        Assert.Contains($"proxy_set_header X-Gitberth-Edge \"{Gate.Key}\";", config);
        Assert.Contains("proxy_set_header X-Gitberth-Ip $gb_lip;", config);
        Assert.Contains("proxy_set_header X-Gitberth-Peer $remote_addr;", config);
        Assert.Contains("proxy_cache_key \"$gb_guard|$host|$cookie__gitberth_protection|$http_x_vercel_protection_bypass|$http_x_gitberth_protection_bypass|$http_x_vercel_set_bypass_cookie\";", config);
        Assert.Contains("proxy_cache_valid 200 10s;\n        proxy_cache_valid 401 5s;", config);
        Assert.Contains("proxy_cache_use_stale error timeout updating http_500 http_502 http_503 http_504;", config);
        Assert.Contains("auth_request_set $gb_cookie $upstream_http_set_cookie;\n        add_header Set-Cookie $gb_cookie always;\n        error_page 401 /.gitberth-locked;\n        error_page 500 /.gitberth-wait;\n        proxy_pass http://gb_gated;", config);
        // The request goes on as it came: WebSockets, no buffering, the visitor's forwarded headers.
        Assert.Contains("proxy_set_header Connection $gb_connection;\n        proxy_set_header X-Forwarded-For $gb_xff;", config);
        Assert.Contains("proxy_request_buffering off;", config);
    }

    [Fact]
    public void The_app_behind_a_gate_never_gets_the_passwords_cookie_or_a_bypass_secret()
    {
        // The security review of 2026-12-21: the gate passed the visitor's Cookie header and both bypass headers on to the
        // app, whose code could send them on.
        var config = NginxRouting.EdgeConfig([new("inkwell.example.com", null, "http://gb-inkwell:3000", null, 1, true, "a1")], guard: Gate);
        var app = config[config.IndexOf("location / {\n        auth_request", StringComparison.Ordinal)..];
        app = app[..app.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Assert.Contains("proxy_set_header Cookie $gb_app_cookie;", app);
        Assert.Contains("proxy_set_header x-vercel-protection-bypass \"\";", app);
        Assert.Contains("proxy_set_header x-gitberth-protection-bypass \"\";", app);
        // Gitberth's own checks still get the visitor's cookie and the bypass headers.
        Assert.DoesNotContain("$gb_app_cookie", config[config.IndexOf("location = /.gitberth-check", StringComparison.Ordinal)..config.IndexOf("location / {", StringComparison.Ordinal)]);
        Assert.Contains(NginxRouting.GateCookieMaps, config);

        // The maps, as nginx applies them (their regexes read the same in .NET): the cookie goes wherever it is, however
        // often, and every other cookie stays.
        foreach (var (cookie, sent) in new[]
        {
            ("_gitberth_protection=v1.a1.0.9.sig", ""),
            ("_gitberth_protection=v1.a1.0.9.sig; theme=dark", "theme=dark"),
            ("theme=dark; _gitberth_protection=v1.a1.0.9.sig", "theme=dark"),
            ("theme=dark; _gitberth_protection=v1.a1.0.9.sig; lang=en", "theme=dark; lang=en"),
            ("theme=dark;_gitberth_protection=x;lang=en", "theme=dark;lang=en"),
            ("_gitberth_protection=a; _gitberth_protection=b; theme=dark; _gitberth_protection=c", "theme=dark"),
            ("x_gitberth_protection=1; theme=dark", "x_gitberth_protection=1; theme=dark"),
            ("theme=dark", "theme=dark"),
            ("_gitberth_protection=a; _gitberth_protection=b; _gitberth_protection=c; _gitberth_protection=d; theme=dark", ""),
        })
            Assert.Equal(sent, ApplyMaps(NginxRouting.GateCookieMaps, cookie));
    }

    // nginx's maps on one value, in order: each map's first matching regex (its named captures filled in), else its default.
    private static string ApplyMaps(string maps, string cookie)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["http_cookie"] = cookie };
        string last = "";
        foreach (System.Text.RegularExpressions.Match map in System.Text.RegularExpressions.Regex.Matches(maps, @"map \$(\w+) \$(\w+) \{\n(.*?)\n\}", System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            var input = values[map.Groups[1].Value];
            string? result = null;
            foreach (var line in map.Groups[3].Value.Split('\n'))
            {
                var entry = System.Text.RegularExpressions.Regex.Match(line.Trim(), "^(?:\"~(.*)\"|default) (.*);$");
                if (!entry.Success) continue;
                if (!entry.Groups[1].Success)
                {
                    result ??= Expand(entry.Groups[2].Value, values);
                    continue;
                }
                if (result is not null) continue;
                var m = System.Text.RegularExpressions.Regex.Match(input, entry.Groups[1].Value);
                if (!m.Success) continue;
                foreach (var name in m.Groups.Keys.Where(k => !int.TryParse(k, out _))) values[name] = m.Groups[name].Value;
                result = Expand(entry.Groups[2].Value, values);
            }
            values[map.Groups[2].Value] = last = result!;
        }
        return last;
    }

    private static string Expand(string value, Dictionary<string, string> values) =>
        System.Text.RegularExpressions.Regex.Replace(value.Trim('"'), @"\$\{?(\w+)\}?", m => values[m.Groups[1].Value]);

    [Fact]
    public void Without_a_guard_nothing_of_the_gate_is_written()
    {
        var config = NginxRouting.EdgeConfig([new("harbor.example.com", null, "http://gb-harbor:3000", null, 2, true)], guard: Gate);
        Assert.DoesNotContain("gb_gitberth", config);
        Assert.DoesNotContain("proxy_cache_path", config);
        Assert.DoesNotContain("8190", config);
    }

    [Fact]
    public void A_guarded_address_without_the_gates_settings_is_never_served_open()
    {
        var config = NginxRouting.EdgeConfig([new("inkwell.example.com", null, "http://gb-inkwell:3000", null, 1, true, "a1")], filesDomains: ["example.net"],
            guardedFiles: [("orchard.example.net", "s4")]);
        Assert.Contains("server {\n    listen 80;\n    server_name inkwell.example.com;\n    access_log off;\n    add_header Cache-Control \"no-store\" always;\n    return 503;\n}\n", config);
        Assert.Contains("server_name orchard.example.net;\n    access_log off;\n    add_header Cache-Control \"no-store\" always;\n    return 503;", config);
        Assert.DoesNotContain("gb-inkwell", config);
        Assert.DoesNotContain("auth_request", config);
    }

    [Fact]
    public void A_site_of_files_with_a_password_gets_a_gate_and_the_sites_server_answers_behind_it()
    {
        var config = NginxRouting.EdgeConfig([], filesDomains: ["example.net"], guard: Gate, guardedFiles: [("orchard.example.net", "s4")]);
        Assert.Contains("    listen 80;\n    listen 127.0.0.1:8190;\n    server_name \"~^(?<gb_site>", config);
        Assert.Contains("server_name orchard.example.net;", config);
        Assert.Contains("set $gb_guard \"s4\";", config);
        // A long name of its own makes room for itself in nginx's table of names.
        var longName = new string('o', 60) + ".example.net";
        Assert.Contains("server_names_hash_bucket_size 128;", NginxRouting.EdgeConfig([], filesDomains: ["example.net"], guard: Gate, guardedFiles: [(longName, "s4")]));
        // Without one, the sites' server answers on port 80 only.
        Assert.DoesNotContain("8190", NginxRouting.EdgeConfig([], filesDomains: ["example.net"], guard: Gate));
    }

    [Fact]
    public void A_www_redirect_is_never_gated()
    {
        var config = NginxRouting.EdgeConfig([new("www.inkwell.example.com", "inkwell.example.com", AppId: 1, Logged: true, Guard: "a1")], guard: Gate);
        Assert.DoesNotContain("auth_request", config);
        Assert.Contains("return 308 ", config);
    }

    // ---- The plan: a protected app's domains go through the edge, or nowhere ----

    private static (DomainService Domains, Func<string> Config) GuardedDomains(AppsRig rig, bool inContainer = true)
    {
        var config = "";
        var cli = new Docker.DockerCli(rig.Options)
        {
            Runner = (args, options, _) => Task.FromResult(args switch
            {
                ["container", "inspect", "--format", var format, ..] when format == DomainService.RoutesFormat => new Docker.ProcessResult(0, "", ""),
                ["container", "inspect", "--format", "{{.Name}}", "self123"] => new Docker.ProcessResult(0, "/gitberth\n", ""),
                ["container", "inspect", "--format", EdgeService.InspectFormat, EdgeService.Container] => new Docker.ProcessResult(0, "e1 true\n", ""),
                ["port", EdgeService.Container, "80/tcp"] => new Docker.ProcessResult(0, "127.0.0.1:41234\n", ""),
                ["exec", _, EdgeService.Container, _, _, var script] when script == EdgeService.Push => Keep(options!.Stdin!),
                _ => new Docker.ProcessResult(1, "", "not expected: " + string.Join(' ', args)),
            }),
        };
        Docker.ProcessResult Keep(string pushed)
        {
            config = pushed;
            return new Docker.ProcessResult(0, "", "");
        }
        var options = new GitberthOptions { DataDir = rig.Options.DataDir, RunningInContainer = inContainer, OwnContainer = inContainer ? "self123" : null };
        var edge = new EdgeService(TestEngines.Home(cli: cli), rig.Settings, rig.Options, NullLogger<EdgeService>.Instance);
        var domains = new DomainService(rig.Db, rig.Settings, null!, null!, TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance, options: options,
            edge: edge, moves: new NeverReady(), protectionKeys: new ProtectionKeys(rig.Settings));
        return (domains, () => config);
    }

    // A move checker that never finds an app ready: without a password an app would wait, staged.
    private sealed class NeverReady() : EdgeMoves(null!, null, NullLogger<EdgeMoves>.Instance);

    private static AppDefinition App(int id, string name, PasswordScope scope = PasswordScope.Off, int? parent = null, bool throughEdge = true, string? held = null) => new()
    {
        Id = id, Name = name, Slug = name, Container = $"gb-{name}", Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true }], PasswordScope = scope,
        ParentAppId = parent, ThroughEdge = throughEdge, EdgeHeld = held,
        Domains = [new CustomDomain { Id = id, AppId = id, Hostname = $"{name}.example.com", Service = $"http://localhost:{3000 + id}" }],
    };

    private static readonly TunnelInfo Tunnel = new("tunnel", "acc", "tun", HostNetwork: true, OnAppNetwork: false);

    private static Dictionary<int, (string, string)> Running(params AppDefinition[] apps) =>
        apps.ToDictionary(a => a.Id, a => ($"http://localhost:{3000 + a.Id}", a.Container!));

    [Fact]
    public async Task A_protected_app_goes_through_the_edge_at_once_whatever_its_switch_says_and_its_previews_follow_their_scope()
    {
        using var rig = new AppsRig();
        var (domains, config) = GuardedDomains(rig);
        var apps = new List<AppDefinition>
        {
            App(10, "inkwell", PasswordScope.Previews, throughEdge: false, held: "held before"),
            App(11, "inkwell-pr-3", parent: 10),
            App(12, "harbor"),
        };
        var notes = new List<DomainNote>();
        var plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        // Previews only: the preview is guarded, under its parent's guard, and goes through the edge at once; the parent
        // itself keeps its switch (off, so straight); harbor waits for its check, as every app without rules does.
        Assert.Equal([11], plan.Apps.Order());
        Assert.Equal([12], plan.Staged.Order());
        Assert.Empty(plan.Withheld);
        Assert.Contains("server_name inkwell-pr-3.example.com;\n    access_log off;\n    server_tokens off;", config());
        Assert.Contains("set $gb_guard \"a10\";", config());
        Assert.Contains("server gitberth:8080 resolve;", config());
        Assert.DoesNotContain("server_name inkwell.example.com;", config());

        // Production and previews: the parent goes through the edge too, though its switch is off and a check held it.
        apps[0].PasswordScope = PasswordScope.All;
        plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        Assert.Equal([10, 11], plan.Apps.Order());
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(config(), "set \\$gb_guard \"a10\";").Count);

        // A pull request from a fork's preview: behind its parent's password, under a guard of its own.
        var forkRow = await rig.AddAsync(new AppDefinition { Name = "inkwell-pr-4", Slug = "inkwell-pr-4", ParentAppId = 10 });
        await rig.AddAsync(new PreviewInfo { AppId = forkRow, ParentAppId = 10, Kind = PreviewKind.PullRequest, PullRequest = 4, Branch = "patch", Ref = "refs/pull/4/head", FromFork = true });
        apps.Add(App(forkRow, "inkwell-pr-4", parent: 10));
        plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        Assert.Equal(new[] { 10, 11, forkRow }.Order(), plan.Apps.Order());
        Assert.Contains($"server_name inkwell-pr-4.example.com;\n    access_log off;\n    server_tokens off;\n    absolute_redirect off;\n    client_max_body_size 0;\n    set $gb_guard \"f{forkRow}\";", config());
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(config(), "set \\$gb_guard \"a10\";").Count);
    }

    [Fact]
    public async Task A_protected_domain_the_edge_cant_guard_is_held_back_never_sent_straight()
    {
        using var rig = new AppsRig();
        var apps = new List<AppDefinition> { App(10, "inkwell", PasswordScope.Production), App(12, "harbor") };
        // Gitberth outside a container: the edge can't reach it to ask.
        var (outside, _) = GuardedDomains(rig, inContainer: false);
        var notes = new List<DomainNote>();
        var plan = await outside.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: []);
        Assert.Equal(["inkwell.example.com"], plan.Withheld);
        Assert.DoesNotContain(10, plan.Apps);
        Assert.Contains(notes, n => n.Problem && n.Text.StartsWith("inkwell.example.com isn't served: it's password protected (inkwell), and Gitberth's edge can't ask for the password now: Gitberth doesn't run in a container here", StringComparison.Ordinal));

        // A route of the app's that sets what the edge can't carry: held back too, not straight.
        var (domains, config) = GuardedDomains(rig);
        JsonArray ingress =
        [
            new JsonObject { ["hostname"] = "inkwell.example.com", ["service"] = "http://localhost:3010", ["originRequest"] = new JsonObject { ["http2Origin"] = true } },
            new JsonObject { ["service"] = "http_status:404" },
        ];
        notes.Clear();
        plan = await domains.PlanEdgeAsync(apps, Running([.. apps]), Tunnel, notes, CancellationToken.None, ingress: ingress);
        Assert.Equal(["inkwell.example.com"], plan.Withheld);
        Assert.Null(domains.EdgeBlocked(10));
        Assert.DoesNotContain("inkwell.example.com", config());
        Assert.Contains(notes, n => n.Problem && n.Text.Contains("password protected", StringComparison.Ordinal) && n.Text.Contains("HTTP/2", StringComparison.Ordinal));
    }

    // ---- The service ----

    private sealed class Rig : IDisposable
    {
        public AppsRig Apps { get; } = new();
        public Audit.AuditLog Audit { get; } = new();
        public Clock Clock { get; } = new();
        public ProtectionKeys Keys { get; }
        public ProtectionThrottle Throttle { get; }
        public ProtectionService Protection { get; }

        public Rig()
        {
            Keys = new ProtectionKeys(Apps.Settings);
            Throttle = new ProtectionThrottle(Clock);
            Protection = new ProtectionService(Apps.Db, Keys, Apps.Protector, Throttle, Apps.Domains, NullLogger<ProtectionService>.Instance, Audit, Clock,
                peers: new TunnelPeers(_ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { Cloudflared }), Clock));
        }

        public async Task<int> AppAsync(PasswordScope scope = PasswordScope.Off)
        {
            await using var db = await Apps.Db.CreateDbContextAsync();
            var app = await db.Apps.Include(a => a.Domains).FirstAsync(a => a.Id == Apps.OrbId);
            app.Domains.Add(new CustomDomain { Hostname = "orb.example.com" });
            await db.SaveChangesAsync();
            return app.Id;
        }

        public void Dispose() => Apps.Dispose();
    }

    private static string CookieOf(string header) => header.Split(';')[0].Split('=', 2)[1];

    // cloudflared's address on Gitberth's network, as the rig's tunnel has it.
    private const string Cloudflared = "172.18.0.2";

    [Fact]
    public async Task Turning_a_password_on_needs_one_of_eight_characters_and_says_it_in_the_audit_log()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        Assert.Equal("Choose a password first.", await rig.Protection.SaveAsync(id, PasswordScope.Production, null, null));
        Assert.Equal("A password needs at least 8 characters (and at most 256).", await rig.Protection.SaveAsync(id, PasswordScope.Production, "short", null));
        Assert.Equal("Visitors stay signed in for 1 to 365 days.", await rig.Protection.SaveAsync(id, PasswordScope.Production, "long enough", 0));
        Assert.Null(await rig.Protection.SaveAsync(id, PasswordScope.Production, "long enough", 7));
        var view = (await rig.Protection.GetAsync(id))!;
        Assert.Equal((PasswordScope.Production, true, 7, ProtectionMode.Password), (view.Scope, view.HasPassword, view.Days, view.Mode));
        Assert.Contains("orb.example.com", view.Hosts);
        await using (var db = await rig.Apps.Db.CreateDbContextAsync())
        {
            var row = await db.Apps.SingleAsync(a => a.Id == id);
            Assert.StartsWith("pbkdf2-sha256$", row.PasswordHash);
            Assert.DoesNotContain("long enough", row.PasswordHash);
        }
        var entry = Assert.Single(rig.Audit.Entries.Where(e => e.Action == "app.protection.changed").ToList());
        Assert.Contains("Password protection", entry.Summary);
        Assert.DoesNotContain("long enough", System.Text.Json.JsonSerializer.Serialize(entry));
    }

    [Fact]
    public async Task The_right_password_gets_a_cookie_that_passes_until_the_password_changes()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "first password", null);
        var guard = ProtectionCookie.AppGuard(id);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, secure: true)).Pass);
        var signedIn = await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "first password", "198.51.100.7", secure: true);
        Assert.Equal(PasswordResult.SignedIn, signedIn.Result);
        Assert.Contains("; HttpOnly; SameSite=Lax; Secure", signedIn.SetCookie);
        var cookie = CookieOf(signedIn.SetCookie!);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, secure: true)).Pass);
        // Its 30 days pass.
        rig.Clock.At = Now.AddDays(31);
        rig.Protection.Forget();
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, secure: true)).Pass);
        rig.Clock.At = Now;
        // A new password signs every visitor out.
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "second password", null);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, secure: true)).Pass);
        // Protection off: everything passes.
        await rig.Protection.SaveAsync(id, PasswordScope.Off, null, null);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, secure: true)).Pass);
    }

    [Fact]
    public async Task Wrong_passwords_are_counted_per_address_and_then_not_tried()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        Assert.Equal(PasswordResult.Wrong, (await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "wrong", "198.51.100.7", true)).Result);
        for (var n = 1; n < ProtectionThrottle.Tries - 1; n++) await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "wrong", "198.51.100.7", true);
        var last = await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "wrong", "198.51.100.7", true);
        Assert.Equal(PasswordResult.Throttled, last.Result);
        // Even the right one isn't tried meanwhile; another address is.
        Assert.Equal(PasswordResult.Throttled, (await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "right password", "198.51.100.7", true)).Result);
        Assert.Equal(PasswordResult.SignedIn, (await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "right password", "203.0.113.9", true)).Result);
        rig.Clock.At = Now.AddMinutes(16);
        Assert.Equal(PasswordResult.SignedIn, (await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "right password", "198.51.100.7", true)).Result);
    }

    [Fact]
    public async Task Tries_sent_at_once_get_no_more_checks_than_the_address_has_tries()
    {
        // The security review of 2026-12-21: every try sent in the same moment got past the count (which grew only once a
        // try was checked) and waited its turn at the checks, so thousands were checked every 15 minutes, the right one too.
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, true)).Pass);
        // Every check is taken while the tries come in.
        for (var n = 0; n < 4; n++) await rig.Protection.Verifying.WaitAsync();
        var tries = Enumerable.Range(0, 29).Select(_ => rig.Protection.TryPasswordAsync(guard, "orb.example.com", "wrong password", "198.51.100.7", true)).ToList();
        var right = rig.Protection.TryPasswordAsync(guard, "orb.example.com", "right password", "198.51.100.7", true);
        rig.Protection.Verifying.Release(4);
        var results = await Task.WhenAll(tries.Append(right));
        Assert.NotEqual(PasswordResult.SignedIn, (await right).Result);
        Assert.True(results.Count(r => r.Result == PasswordResult.Wrong) < ProtectionThrottle.Tries, string.Join(", ", results.Select(r => r.Result)));
        // Past the app's share of the checks, a try waits for nothing: it's told to come back, and isn't counted.
        Assert.Contains(results, r => r.Result == PasswordResult.Busy);
        Assert.Null(rig.Throttle.Wait("198.51.100.7"));
    }

    [Fact]
    public async Task Only_cloudflared_says_whose_address_a_try_is()
    {
        using var rig = new Rig();
        // Through cloudflared: the visitor's address, as Cloudflare saw it.
        Assert.Equal("198.51.100.7", await rig.Protection.VisitorAsync("198.51.100.7", Cloudflared));
        // From anyone else (an app's container on Gitberth's network): its own address, whatever it claims.
        Assert.Equal("172.18.0.9", await rig.Protection.VisitorAsync("198.51.100.7", "172.18.0.9"));
        Assert.Equal("172.18.0.9", await rig.Protection.VisitorAsync("", "172.18.0.9"));
        // An edge whose configuration doesn't say yet (until the sync after an update): as before.
        Assert.Equal("198.51.100.7", await rig.Protection.VisitorAsync("198.51.100.7", ""));
    }

    [Fact]
    public async Task A_share_link_lets_one_in_until_its_end_or_until_its_revoked()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        Assert.Equal((null, $"{(await rig.Protection.GetAsync(id))!.Name} has no password protection, so it needs no share link."),
            await rig.Protection.MakeShareLinkAsync(id, null, null));
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        var (url, error) = await rig.Protection.MakeShareLinkAsync(id, null, TimeSpan.FromDays(1));
        Assert.Null(error);
        Assert.StartsWith("https://orb.example.com/?_vercel_share=", url);
        var token = url![(url.IndexOf('=') + 1)..];
        Assert.Equal(url, await rig.Protection.ShareUrlAsync(id, (await rig.Protection.GetAsync(id))!.Links[0].Id));
        Assert.Null(await rig.Protection.UseShareAsync(guard, "orb.example.com", "not-the-token", true));
        var header = await rig.Protection.UseShareAsync(guard, "orb.example.com", token, true);
        Assert.NotNull(header);
        // It lasts until the link's end, sooner than 30 days.
        Assert.Contains("Max-Age=86400;", header);
        var cookie = CookieOf(header!);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, true)).Pass);
        var link = (await rig.Protection.GetAsync(id))!.Links.Single();
        Assert.Equal((1, Now.UtcDateTime), (link.Uses, link.LastUsedAt));
        // Revoked: the link lets nobody in, and its cookie stops passing.
        Assert.Null(await rig.Protection.RevokeShareLinkAsync(id, link.Id));
        Assert.Null(await rig.Protection.UseShareAsync(guard, "orb.example.com", token, true));
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, true)).Pass);
        Assert.Single(rig.Audit.Entries.Where(e => e.Action == "app.protection.share.revoked").ToList());
        // One whose time is up lets nobody in either.
        var (later, _) = await rig.Protection.MakeShareLinkAsync(id, "orb.example.com", TimeSpan.FromHours(1));
        rig.Clock.At = Now.AddHours(2);
        Assert.Null(await rig.Protection.UseShareAsync(guard, "orb.example.com", later![(later.IndexOf('=') + 1)..], true));
        Assert.Equal((null, "elsewhere.example.com isn't one of orb's protected addresses."),
            await rig.Protection.MakeShareLinkAsync(id, "elsewhere.example.com", null) is var (u, e) ? (u, e?.Replace((await rig.Protection.GetAsync(id))!.Name, "orb")) : default);
    }

    // A preview of the rig's app (orb), with a domain of its own; from a fork when asked.
    private static async Task<int> PreviewAsync(Rig rig, int parentId, string host, bool fork)
    {
        var preview = new AppDefinition { Name = "orb · PR #3", Slug = fork ? "orb-pr-4" : "orb-pr-3", Owner = "acme", Repo = "orb", ParentAppId = parentId };
        preview.Domains.Add(new CustomDomain { Hostname = host });
        var id = await rig.Apps.AddAsync(preview);
        await rig.Apps.AddAsync(new PreviewInfo { AppId = id, ParentAppId = parentId, Kind = PreviewKind.PullRequest, PullRequest = fork ? 4 : 3, Branch = "patch", Ref = "refs/pull/3/head", FromFork = fork });
        return id;
    }

    [Fact]
    public async Task A_cookie_given_on_a_previews_address_doesnt_open_production()
    {
        // The security review of 2026-12-21: production and its previews share a guard, and a preview's code saw the cookie
        // its visitor signed in with; set on production's host, it passed the gate there for 30 days.
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await PreviewAsync(rig, id, "orb-pr-3.example.com", fork: false);
        await rig.Protection.SaveAsync(id, PasswordScope.All, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        var signedIn = await rig.Protection.TryPasswordAsync(guard, "orb-pr-3.example.com", "right password", "198.51.100.7", true);
        var cookie = CookieOf(signedIn.SetCookie!);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb-pr-3.example.com", cookie, null, null, true)).Pass);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", cookie, null, null, true)).Pass);
        // The bypass secret's cookie too.
        var (secret, _) = await rig.Protection.MakeBypassAsync(id);
        var bypassCookie = CookieOf((await rig.Protection.CheckAsync(guard, "orb-pr-3.example.com", null, secret, "true", true)).SetCookie!);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", bypassCookie, null, null, true)).Pass);
    }

    [Fact]
    public async Task A_share_link_opens_only_the_address_it_was_made_for()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await PreviewAsync(rig, id, "orb-pr-3.example.com", fork: false);
        await rig.Protection.SaveAsync(id, PasswordScope.All, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        var (url, _) = await rig.Protection.MakeShareLinkAsync(id, "orb-pr-3.example.com", null);
        var token = url![(url.IndexOf('=') + 1)..];
        // Opened on production's address, the preview's link lets nobody in, and isn't counted as used.
        Assert.Null(await rig.Protection.UseShareAsync(guard, "orb.example.com", token, true));
        Assert.Equal(0, (await rig.Protection.GetAsync(id))!.Links.Single().Uses);
        var header = await rig.Protection.UseShareAsync(guard, "orb-pr-3.example.com", token, true);
        Assert.NotNull(header);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", CookieOf(header!), null, null, true)).Pass);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb-pr-3.example.com", CookieOf(header!), null, null, true)).Pass);
    }

    [Fact]
    public async Task A_forks_preview_has_a_guard_of_its_own()
    {
        // A pull request from a fork runs someone else's code: nothing given at its preview opens the app's other addresses,
        // and the app's bypass secret (which a fork's code could send on) doesn't open the preview.
        using var rig = new Rig();
        var id = await rig.AppAsync();
        var forkId = await PreviewAsync(rig, id, "orb-pr-4.example.com", fork: true);
        await rig.Protection.SaveAsync(id, PasswordScope.All, "right password", null);
        var (secret, _) = await rig.Protection.MakeBypassAsync(id);
        var fork = ProtectionCookie.ForkGuard(forkId);
        var production = ProtectionCookie.AppGuard(id);
        Assert.False((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", null, null, null, true)).Pass);
        Assert.False((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", null, secret, null, true)).Pass);
        // The app's password signs a visitor in there, under the fork's guard: production doesn't take that cookie.
        var signedIn = await rig.Protection.TryPasswordAsync(fork, "orb-pr-4.example.com", "right password", "198.51.100.7", true);
        Assert.Equal((PasswordResult.SignedIn, "orb"), (signedIn.Result, signedIn.Name));
        var cookie = CookieOf(signedIn.SetCookie!);
        Assert.StartsWith($"v1.{fork}.", cookie);
        Assert.True((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", cookie, null, null, true)).Pass);
        Assert.False((await rig.Protection.CheckAsync(production, "orb-pr-4.example.com", cookie, null, null, true)).Pass);
        Assert.False((await rig.Protection.CheckAsync(production, "orb.example.com", cookie, null, null, true)).Pass);
        // Its uptime check's pass is its own too.
        var pass = await rig.Protection.UptimeSecretAsync(forkId);
        Assert.NotNull(pass);
        Assert.NotEqual(await rig.Protection.UptimeSecretAsync(id), pass);
        Assert.True((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", null, pass, null, true)).Pass);
        Assert.False((await rig.Protection.CheckAsync(production, "orb.example.com", null, pass, null, true)).Pass);
        // A share link made for its address opens it, under its guard.
        var (url, _) = await rig.Protection.MakeShareLinkAsync(id, "orb-pr-4.example.com", null);
        var shared = await rig.Protection.UseShareAsync(fork, "orb-pr-4.example.com", url![(url.IndexOf('=') + 1)..], true);
        Assert.True((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", CookieOf(shared!), null, null, true)).Pass);
        // A new password signs its visitors out as well, at once.
        await rig.Protection.SaveAsync(id, PasswordScope.All, "second password", null);
        Assert.False((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", cookie, null, null, true)).Pass);
        // Production only: the fork's preview asks for nothing.
        await rig.Protection.SaveAsync(id, PasswordScope.Production, null, null);
        Assert.True((await rig.Protection.CheckAsync(fork, "orb-pr-4.example.com", null, null, null, true)).Pass);
    }

    [Fact]
    public async Task The_bypass_secret_passes_and_sets_the_cookie_only_when_asked()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var guard = ProtectionCookie.AppGuard(id);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, "anything", null, true)).Pass);
        var (secret, error) = await rig.Protection.MakeBypassAsync(id);
        Assert.Null(error);
        Assert.Equal(secret, await rig.Protection.BypassAsync(id));
        Assert.Equal(new CheckAnswer(true), await rig.Protection.CheckAsync(guard, "orb.example.com", null, secret, null, true));
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, secret + "x", null, true)).Pass);
        var withCookie = await rig.Protection.CheckAsync(guard, "orb.example.com", null, secret, "true", secure: true);
        Assert.True(withCookie.Pass);
        Assert.Contains("SameSite=Lax; Secure", withCookie.SetCookie);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", CookieOf(withCookie.SetCookie!), null, null, true)).Pass);
        Assert.Contains("SameSite=None; Secure", (await rig.Protection.CheckAsync(guard, "orb.example.com", null, secret, "samesitenone", secure: false)).SetCookie);
        // Made again: the old one stops working at once.
        var (again, _) = await rig.Protection.MakeBypassAsync(id);
        Assert.NotEqual(secret, again);
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, secret, null, true)).Pass);
        Assert.Equal(2, (rig.Audit.Entries.Where(e => e.Action == "app.protection.bypass.made").ToList()).Count);
    }

    [Fact]
    public async Task Gitberths_uptime_check_gets_past_the_password_to_the_app_itself()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        Assert.Null(await rig.Protection.UptimeSecretAsync(id));
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var pass = await rig.Protection.UptimeSecretAsync(id);
        Assert.NotNull(pass);
        var guard = ProtectionCookie.AppGuard(id);
        // It passes without setting a cookie, even when asked to.
        Assert.Equal(new CheckAnswer(true), await rig.Protection.CheckAsync(guard, "orb.example.com", null, pass, "true", true));
        // Another app's guard doesn't take it.
        Assert.False((await rig.Protection.CheckAsync(ProtectionCookie.AppGuard(id + 1000), "orb.example.com", null, pass, null, true)).Pass);
        // The check sends it.
        HttpRequestMessage? sent = null;
        var checker = new Uptime.UptimeChecker(new UptimeFactory(r => sent = r), protection: rig.Protection);
        await checker.CheckAsync(id, "https://orb.example.com/", CancellationToken.None);
        Assert.Equal(pass, sent!.Headers.GetValues("x-gitberth-protection-bypass").Single());
    }

    private sealed class UptimeFactory(Action<HttpRequestMessage> seen) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(seen));

        private sealed class Handler(Action<HttpRequestMessage> seen) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                seen(request);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        }
    }

    [Fact]
    public async Task A_site_of_files_has_a_password_of_its_own()
    {
        using var rig = new Rig();
        int siteId;
        await using (var db = await rig.Apps.Db.CreateDbContextAsync())
        {
            var site = new SiteDefinition { Name = "orchard" };
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            siteId = site.Id;
        }
        var guard = ProtectionCookie.SiteGuard(siteId);
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, true)).Pass);
        Assert.Null(await rig.Protection.SetSitePasswordAsync(siteId, "site password"));
        Assert.True(await rig.Protection.SiteHasPasswordAsync(siteId));
        Assert.False((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, true)).Pass);
        var signedIn = await rig.Protection.TryPasswordAsync(guard, "orb.example.com", "site password", "198.51.100.7", true);
        Assert.Equal((PasswordResult.SignedIn, "orchard"), (signedIn.Result, signedIn.Name));
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", CookieOf(signedIn.SetCookie!), null, null, true)).Pass);
        Assert.Null(await rig.Protection.SetSitePasswordAsync(siteId, null));
        Assert.True((await rig.Protection.CheckAsync(guard, "orb.example.com", null, null, null, true)).Pass);
    }

    // ---- The checker, as the edge asks it (the marker host, through the public pages' middleware) ----

    [Fact]
    public async Task Gitberth_answers_only_the_edges_own_checks_and_the_page_sets_the_cookie()
    {
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Keys);
        builder.Services.AddSingleton(rig.Protection);
        await using var app = builder.Build();
        app.Use(Security.UiHeaders.Middleware);
        app.Use(Public.PublicPages.Middleware);
        app.MapGet("/", () => "UI");
        await app.StartAsync();
        var client = app.GetTestClient();
        var key = await rig.Keys.EdgeKeyAsync();
        var guard = ProtectionCookie.AppGuard(id);
        async Task<HttpResponseMessage> Ask(HttpMethod method, string path, string? edgeKey, string? cookie = null, HttpContent? content = null, string? origin = null)
        {
            using var request = new HttpRequestMessage(method, $"http://{Public.MarkerHosts.Protect}{path}") { Content = content };
            if (edgeKey is not null) request.Headers.Add(ProtectionGate.EdgeHeader, edgeKey);
            request.Headers.Add(ProtectionGate.GuardHeader, guard);
            request.Headers.Add(ProtectionGate.IpHeader, "198.51.100.7");
            request.Headers.Add(ProtectionGate.ProtoHeader, "https");
            request.Headers.Add(ProtectionGate.UriHeader, "/dash?x=1");
            request.Headers.Add("X-Gitberth-Host", "orb.example.com");
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (origin is not null) request.Headers.Add("Origin", origin);
            return await client.SendAsync(request);
        }
        // Without the edge's key (someone on the LAN, say), nothing is answered.
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(HttpMethod.Get, "/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(HttpMethod.Get, "/check", key[..^1] + "x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(HttpMethod.Get, "/check", key)).StatusCode);
        var page = await Ask(HttpMethod.Get, "/page", key);
        Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Enter its password to continue.", html);
        Assert.Contains("name=\"next\" value=\"/dash?x=1\"", html);
        Assert.Contains("no-store", page.Headers.CacheControl!.ToString());
        // From another site's page, the password isn't tried.
        FormUrlEncodedContent Form(string password) => new([new("password", password), new("next", "/dash?x=1")]);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ask(HttpMethod.Post, "/form", key, content: Form("right password"), origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(HttpMethod.Post, "/form", key, content: Form("wrong one"), origin: "https://orb.example.com")).StatusCode);
        var right = await Ask(HttpMethod.Post, "/form", key, content: Form("right password"), origin: "https://orb.example.com");
        Assert.Equal(HttpStatusCode.SeeOther, right.StatusCode);
        Assert.Equal("/dash?x=1", right.Headers.Location!.OriginalString);
        var cookie = right.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.Equal(HttpStatusCode.OK, (await Ask(HttpMethod.Get, "/check", key, cookie)).StatusCode);
        // Gitberth's own UI never answers the marker host.
        Assert.Equal(HttpStatusCode.NotFound, (await Ask(HttpMethod.Get, "/", key)).StatusCode);
    }

    [Fact]
    public async Task A_container_that_claims_a_new_visitor_address_each_try_is_counted_by_its_own()
    {
        // The security review of 2026-12-21: any container on Gitberth's network could connect to the edge and send a new
        // CF-Connecting-IP every 10 tries.
        using var rig = new Rig();
        var id = await rig.AppAsync();
        await rig.Protection.SaveAsync(id, PasswordScope.Production, "right password", null);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(rig.Keys);
        builder.Services.AddSingleton(rig.Protection);
        await using var app = builder.Build();
        app.Use(Public.PublicPages.Middleware);
        await app.StartAsync();
        var client = app.GetTestClient();
        var key = await rig.Keys.EdgeKeyAsync();
        async Task<HttpStatusCode> Try(string claimed, string peer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{Public.MarkerHosts.Protect}/form")
            {
                Content = new FormUrlEncodedContent([new("password", "wrong one"), new("next", "/")]),
            };
            request.Headers.Add(ProtectionGate.EdgeHeader, key);
            request.Headers.Add(ProtectionGate.GuardHeader, ProtectionCookie.AppGuard(id));
            request.Headers.Add(ProtectionGate.IpHeader, claimed);
            request.Headers.Add(ProtectionGate.PeerHeader, peer);
            request.Headers.Add(ProtectionGate.ProtoHeader, "https");
            request.Headers.Add(ProtectionGate.HostHeader, "orb.example.com");
            return (await client.SendAsync(request)).StatusCode;
        }
        for (var n = 1; n < ProtectionThrottle.Tries; n++) Assert.Equal(HttpStatusCode.Unauthorized, await Try($"198.51.100.{n}", "172.18.0.9"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try("198.51.100.10", "172.18.0.9"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try("203.0.113.77", "172.18.0.9"));
        // Visitors through cloudflared are still told apart.
        Assert.Equal(HttpStatusCode.Unauthorized, await Try("203.0.113.77", Cloudflared));
    }

    [Fact]
    public async Task The_edge_key_is_made_once_and_kept()
    {
        using var rig = new AppsRig();
        var first = await new ProtectionKeys(rig.Settings).EdgeKeyAsync();
        Assert.Matches("^[0-9a-f]{40}$", first);
        Assert.Equal(first, await new ProtectionKeys(rig.Settings).EdgeKeyAsync());
        Assert.NotEqual(await new ProtectionKeys(rig.Settings).CookieKeyAsync(), Convert.FromHexString(first + first[..24]));
    }
}
