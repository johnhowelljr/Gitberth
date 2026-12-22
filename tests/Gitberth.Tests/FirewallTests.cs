using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Apps' firewalls at Cloudflare: the rules, their expressions and packing per zone, the plans' limits, the changes that
/// touch only Gitberth's own rules, the permission check and Cloudflare's errors in plain words, through a stand-in
/// Cloudflare (zones with plans, and their rulesets). Nothing here reaches Cloudflare.
/// </summary>
public sealed class FirewallTests : IDisposable
{
    // ---- The rules as typed ----

    [Fact]
    public void Addresses_are_written_the_way_cloudflares_rules_take_them()
    {
        var (addresses, problem) = FirewallRules.ParseAddresses("203.0.113.7, 198.51.100.7/24\n2001:DB8::1/32 ::ffff:192.0.2.1;10.0.0.0/8 203.0.113.7\n0.0.0.0/0");

        Assert.Null(problem);
        Assert.Equal(["203.0.113.7", "198.51.100.0/24", "2001:db8::/32", "192.0.2.1", "10.0.0.0/8", "0.0.0.0/0"], addresses);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1")]
    [InlineData("300.1.1.1")]
    [InlineData("1.2.3.4/33")]
    [InlineData("1.2.3.4/")]
    [InlineData("1.2.3.4/-1")]
    [InlineData("2001:db8::/129")]
    [InlineData("fe80::1%eth0")]
    [InlineData("example.com")]
    [InlineData("0x7f.0.0.1")]
    // Digits of another script: \d took them, then reading the number threw (found by the patterns' table).
    [InlineData("\u0661.\u0662.\u0663.\u0664")]
    [InlineData("1.2.3.\u0664")]
    public void Something_else_than_an_address_or_a_range_is_refused_by_name(string typed)
    {
        var (_, problem) = FirewallRules.ParseAddresses($"203.0.113.7\n{typed}");

        Assert.Equal($"\"{typed}\" isn't an address or a range (203.0.113.7, 198.51.100.0/24, 2001:db8::/32).", problem);
    }

    [Fact]
    public void More_than_two_hundred_addresses_are_refused()
    {
        var (_, problem) = FirewallRules.ParseAddresses(string.Join('\n', Enumerable.Range(0, 201).Select(i => $"10.0.{i / 250}.{i % 250}")));

        Assert.Equal("Up to 200 addresses, and there are 201. Use ranges for addresses next to each other.", problem);
    }

    [Fact]
    public void Countries_have_their_names_and_are_found_by_name_or_code()
    {
        Assert.Equal("France", Countries.Name("FR"));
        Assert.Equal("Tor", Countries.Name("T1"));
        Assert.Equal("Unknown", Countries.Name("XX"));
        Assert.Equal("France (FR)", Countries.Label("FR"));
        Assert.Equal("FR", Countries.Find("fra")[0].Code);
        Assert.Equal("DE", Countries.Find("de")[0].Code);
        Assert.Contains(Countries.Find("united"), c => c.Code == "US");
        Assert.Empty(Countries.Find("  "));
        Assert.True(Countries.IsKnown("XK"));
        Assert.False(Countries.IsKnown("ZZ"));
        Assert.Equal(Countries.All.Count, Countries.All.Select(c => c.Code).Distinct().Count());
    }

    [Fact]
    public void The_rules_round_trip_as_json_and_none_is_no_json()
    {
        var rules = new FirewallRules
        {
            BlockCountries = ["ru", "CN", "RU"], BlockAddresses = ["198.51.100.0/24"], AllowAddresses = ["203.0.113.7"],
            RateLimit = new FirewallRateLimit(100, 10, 60), UnderAttack = true,
        };

        var json = FirewallRules.ToJson(rules);
        var back = FirewallRules.FromJson(json);

        Assert.Equal(["CN", "RU"], back.BlockCountries);
        Assert.Equal(new FirewallRateLimit(100, 10, 60), back.RateLimit);
        Assert.True(back.UnderAttack);
        Assert.True(back.SameAs(rules));
        Assert.Null(FirewallRules.ToJson(FirewallRules.None));
        Assert.Same(FirewallRules.None, FirewallRules.FromJson("{not json"));
        Assert.False(new FirewallRules { AllowAddresses = ["203.0.113.7"] }.Any);
        Assert.Equal("blocks 2 countries, blocks 198.51.100.0/24, lets 203.0.113.7 through, limits each visitor to 100 requests per 10 seconds, then blocked for 1 minute, under attack",
            back.Summary());
    }

    [Fact]
    public void What_cant_be_saved_is_said()
    {
        Assert.Equal("\"ZZ\" isn't a country Cloudflare knows.", FirewallRules.Problem(new FirewallRules { BlockCountries = ["ZZ"] }));
        Assert.StartsWith("Rate limit: the period is one of 10 seconds, 1 minute", FirewallRules.Problem(new FirewallRules { RateLimit = new(10, 30, 60) }));
        Assert.StartsWith("Rate limit: the block lasts one of", FirewallRules.Problem(new FirewallRules { RateLimit = new(10, 10, 30) }));
        Assert.Equal("Rate limit: from 1 to 1,000,000 requests.", FirewallRules.Problem(new FirewallRules { RateLimit = new(0, 10, 60) }));
        Assert.Equal("Blocked addresses: \"10.0.0.1/8\" isn't an address or a range.", FirewallRules.Problem(new FirewallRules { BlockAddresses = ["10.0.0.1/8"] }));
        Assert.Null(FirewallRules.Problem(new FirewallRules { BlockCountries = ["T1"], RateLimit = new(100, 3600, 86400) }));
    }

    // ---- Planning a zone's rules ----

    private static readonly IReadOnlyDictionary<string, ZoneRules> Nothing = new Dictionary<string, ZoneRules>();

    private static FirewallApp App(int id, string name, FirewallRules rules, params string[] hosts) => new(id, name, hosts, rules);

    [Fact]
    public void Every_apps_blocks_in_a_zone_go_in_one_rule_with_their_allowed_addresses_left_out()
    {
        var (wanted, notes) = FirewallPlan.Plan("example.com", "free", [
            App(2, "lanternworks", new FirewallRules { BlockCountries = ["FR"], BlockAddresses = ["198.51.100.0/24"], AllowAddresses = ["203.0.113.7"] }, "lanternworks.example.com", "www.lanternworks.example.com"),
            App(1, "inkwell", new FirewallRules { BlockCountries = ["CN", "RU"] }, "inkwell.example.com"),
        ], Nothing);

        Assert.Empty(notes);
        var rule = Assert.Single(wanted);
        Assert.Equal(FirewallPhases.Custom, rule.Phase);
        Assert.Equal("Gitberth: blocked countries and addresses", rule.Description);
        Assert.Equal("block", rule.Body["action"]!.GetValue<string>());
        Assert.Equal(
            """(http.host in {"inkwell.example.com"} and ip.src.country in {"CN" "RU"}) or (http.host in {"lanternworks.example.com" "www.lanternworks.example.com"} and (ip.src.country in {"FR"} or ip.src in {198.51.100.0/24}) and not ip.src in {203.0.113.7})""",
            rule.Body["expression"]!.GetValue<string>());
    }

    [Fact]
    public void Apps_with_the_same_rate_limit_share_a_rule_and_the_others_get_their_own()
    {
        var (wanted, notes) = FirewallPlan.Plan("example.com", "pro", [
            App(1, "inkwell", new FirewallRules { RateLimit = new(100, 10, 60) }, "inkwell.example.com"),
            App(2, "lanternworks", new FirewallRules { RateLimit = new(100, 10, 60) }, "lanternworks.example.com"),
            App(3, "harborlab", new FirewallRules { RateLimit = new(50, 60, 600) }, "harborlab.example.com"),
        ], Nothing);

        Assert.Empty(notes);
        Assert.All(wanted, w => Assert.Equal(FirewallPhases.RateLimit, w.Phase));
        Assert.Equal(["Gitberth: rate limit, 100 requests per 10 seconds, then blocked for 1 minute", "Gitberth: rate limit, 50 requests per 1 minute, then blocked for 10 minutes"],
            wanted.Select(w => w.Description).Order(StringComparer.Ordinal));
        var shared = wanted.Single(w => w.Description.Contains("100 requests", StringComparison.Ordinal));
        Assert.Equal("""(http.host in {"inkwell.example.com" "lanternworks.example.com"})""", shared.Body["expression"]!.GetValue<string>());
        Assert.Equal("""{"characteristics":["cf.colo.id","ip.src"],"period":10,"requests_per_period":100,"mitigation_timeout":60}""", shared.Body["ratelimit"]!.ToJsonString());
        Assert.Equal("block", shared.Body["action"]!.GetValue<string>());
    }

    [Fact]
    public void Allowed_addresses_skip_the_rate_limit_and_under_attack()
    {
        var (wanted, _) = FirewallPlan.Plan("example.com", "business", [
            App(1, "inkwell", new FirewallRules { AllowAddresses = ["203.0.113.7", "2001:db8::/32"], RateLimit = new(100, 10, 60), UnderAttack = true }, "inkwell.example.com"),
            App(2, "orchardlane", new FirewallRules { UnderAttack = true }, "orchardlane.example.com"),
        ], Nothing);

        var skip = wanted.Single(w => w.Description == FirewallPlan.SkipRule);
        Assert.Equal(FirewallPhases.Custom, skip.Phase);
        Assert.Equal("skip", skip.Body["action"]!.GetValue<string>());
        Assert.Equal("""{"phases":["http_ratelimit"]}""", skip.Body["action_parameters"]!.ToJsonString());
        Assert.Equal("""(http.host in {"inkwell.example.com"} and ip.src in {203.0.113.7 2001:db8::/32})""", skip.Body["expression"]!.GetValue<string>());
        var attack = wanted.Single(w => w.Phase == FirewallPhases.Config);
        Assert.Equal(FirewallPlan.UnderAttackRule, attack.Description);
        Assert.Equal("set_config", attack.Body["action"]!.GetValue<string>());
        Assert.Equal("""{"security_level":"under_attack"}""", attack.Body["action_parameters"]!.ToJsonString());
        Assert.Equal("""(http.host in {"inkwell.example.com"} and not ip.src in {203.0.113.7 2001:db8::/32}) or (http.host in {"orchardlane.example.com"})""",
            attack.Body["expression"]!.GetValue<string>());
    }

    [Fact]
    public void The_free_plan_gets_no_rate_limit_and_says_why()
    {
        var (wanted, notes) = FirewallPlan.Plan("example.com", "free", [
            App(1, "inkwell", new FirewallRules { AllowAddresses = ["203.0.113.7"], RateLimit = new(100, 10, 10), UnderAttack = true }, "inkwell.example.com"),
        ], Nothing);

        Assert.DoesNotContain(wanted, w => w.Phase == FirewallPhases.RateLimit);
        // With no rate limit there, nothing to let the allowed addresses past either.
        Assert.DoesNotContain(wanted, w => w.Description == FirewallPlan.SkipRule);
        Assert.Contains(wanted, w => w.Phase == FirewallPhases.Config);
        var note = Assert.Single(notes);
        Assert.Equal("inkwell's rate limit isn't applied on example.com: on Cloudflare's Free plan a rate limiting rule can't name a domain, so it would count every name in the zone. Cloudflare's Pro plan and up can.",
            note.Text);
        Assert.True(note.Problem);
        Assert.Equal([1], note.Apps);
    }

    [Fact]
    public void A_period_or_block_longer_than_the_plan_allows_is_said()
    {
        var (wanted, notes) = FirewallPlan.Plan("example.com", "pro", [
            App(1, "inkwell", new FirewallRules { RateLimit = new(100, 600, 60) }, "inkwell.example.com"),
            App(2, "lanternworks", new FirewallRules { RateLimit = new(100, 60, 86400) }, "lanternworks.example.com"),
        ], Nothing);

        Assert.Empty(wanted);
        Assert.Equal([
            "inkwell's rate limit counts requests over 10 minutes, and Cloudflare's Pro plan counts over 1 minute at most: it isn't applied on example.com. Choose a shorter period.",
            "lanternworks's rate limit blocks for 1 day, and Cloudflare's Pro plan blocks for 1 hour at most: it isn't applied on example.com. Choose a shorter block.",
        ], notes.Select(n => n.Text));
    }

    [Fact]
    public void A_zone_with_no_room_left_says_what_isnt_applied()
    {
        var full = new Dictionary<string, ZoneRules>
        {
            [FirewallPhases.Custom] = new(FirewallPhases.Custom, "rs1", [.. Enumerable.Range(1, 5).Select(i => new ZoneRule($"o{i}", $"Mine {i}", new JsonObject()))]),
            [FirewallPhases.RateLimit] = new(FirewallPhases.RateLimit, "rs2", [new ZoneRule("r1", "Mine", new JsonObject())]),
        };

        var (wanted, notes) = FirewallPlan.Plan("example.com", "pro", [
            App(1, "inkwell", new FirewallRules { RateLimit = new(100, 10, 60) }, "inkwell.example.com"),
            App(2, "lanternworks", new FirewallRules { RateLimit = new(10, 10, 60) }, "lanternworks.example.com"),
        ], full);
        Assert.Equal(["Gitberth: rate limit, 100 requests per 10 seconds, then blocked for 1 minute"], wanted.Select(w => w.Description));
        Assert.Equal("Cloudflare's Pro plan allows 2 rules in example.com's rate limiting rules, and 1 is taken by rules Gitberth didn't make, so the rate limit of lanternworks isn't applied there. Remove a rule there in Cloudflare, or move to a bigger plan.",
            Assert.Single(notes).Text);

        (wanted, notes) = FirewallPlan.Plan("example.com", "free", [App(1, "inkwell", new FirewallRules { BlockCountries = ["CN"] }, "inkwell.example.com")], full);
        Assert.Empty(wanted);
        Assert.Equal("Cloudflare's Free plan allows 5 rules in example.com's custom rules, and 5 are taken by rules Gitberth didn't make, so the blocked countries and addresses of inkwell aren't applied there. Remove a rule there in Cloudflare, or move to a bigger plan.",
            Assert.Single(notes).Text);
    }

    [Fact]
    public void A_plan_gitberth_doesnt_know_is_left_to_cloudflare()
    {
        var (wanted, notes) = FirewallPlan.Plan("example.com", null, [App(1, "inkwell", new FirewallRules { RateLimit = new(100, 3600, 86400) }, "inkwell.example.com")], Nothing);

        Assert.Single(wanted);
        Assert.Empty(notes);
    }

    [Fact]
    public void A_rule_longer_than_cloudflare_takes_is_split()
    {
        // Each app blocks 150 addresses: about 2,500 characters, so two apps don't fit in one rule.
        static FirewallRules Many(int b) => new() { BlockAddresses = [.. Enumerable.Range(0, 150).Select(i => $"10.{b}.{i}.0/24")] };
        var (wanted, notes) = FirewallPlan.Plan("example.com", "pro", [App(1, "inkwell", Many(1), "inkwell.example.com"), App(2, "lanternworks", Many(2), "lanternworks.example.com")], Nothing);

        Assert.Empty(notes);
        Assert.Equal(["Gitberth: blocked countries and addresses", "Gitberth: blocked countries and addresses (2)"], wanted.Select(w => w.Description));
        Assert.All(wanted, w => Assert.True(w.Body["expression"]!.GetValue<string>().Length <= FirewallPlan.MaxExpression));
        Assert.Contains("inkwell.example.com", wanted[0].Body["expression"]!.GetValue<string>());
        Assert.Contains("lanternworks.example.com", wanted[1].Body["expression"]!.GetValue<string>());
    }

    [Fact]
    public void Quotes_and_backslashes_are_escaped()
    {
        Assert.Equal("\"a\\\"b\\\\c\"", FirewallPlan.Quote("a\"b\\c"));
        Assert.Equal("""http.host in {"inkwell.example.com"}""", FirewallPlan.HostSet(["Inkwell.Example.com"]));
    }

    // ---- The changes: only Gitberth's own rules ----

    private static JsonObject Rule(string id, string description, string expression, string action = "block", bool enabled = true) =>
        new() { ["id"] = id, ["description"] = description, ["expression"] = expression, ["action"] = action, ["enabled"] = enabled, ["version"] = "1", ["last_updated"] = "2026-12-21T10:00:00Z" };

    [Fact]
    public void Only_gitberths_rules_are_ever_changed_or_removed()
    {
        var current = new Dictionary<string, ZoneRules>
        {
            [FirewallPhases.Custom] = new(FirewallPhases.Custom, "rs1", [
                new ZoneRule("mine", "Block bad bots", Rule("mine", "Block bad bots", "(cf.client.bot)")),
                new ZoneRule("g1", FirewallPlan.BlockRule, Rule("g1", FirewallPlan.BlockRule, "(old)")),
                new ZoneRule("g2", FirewallPlan.BlockRule + " (2)", Rule("g2", FirewallPlan.BlockRule + " (2)", "(older)")),
                new ZoneRule("g3", FirewallPlan.SkipRule, Rule("g3", FirewallPlan.SkipRule, "(x)", "skip")),
            ]),
            [FirewallPhases.Config] = new(FirewallPhases.Config, null, []),
        };
        var (wanted, _) = FirewallPlan.Plan("example.com", "pro", [App(1, "inkwell", new FirewallRules { BlockCountries = ["CN"], UnderAttack = true }, "inkwell.example.com")], current);

        var ops = FirewallPlan.Diff(current, wanted);

        Assert.Equal([
            (FirewallOpKind.Remove, "g2", FirewallPlan.BlockRule + " (2)"),
            (FirewallOpKind.Remove, "g3", FirewallPlan.SkipRule),
            (FirewallOpKind.Update, "g1", FirewallPlan.BlockRule),
            (FirewallOpKind.Add, (string?)null, FirewallPlan.UnderAttackRule),
        ], ops.Select(o => (o.Kind, o.RuleId, o.Description)));
        Assert.DoesNotContain(ops, o => o.RuleId == "mine");
    }

    [Fact]
    public void A_rule_as_wanted_is_left_alone_unless_it_was_turned_off()
    {
        var (wanted, _) = FirewallPlan.Plan("example.com", "pro", [App(1, "inkwell", new FirewallRules { RateLimit = new(100, 10, 60) }, "inkwell.example.com")], Nothing);
        var have = (JsonObject)wanted[0].Body.DeepClone();
        have["id"] = "g1";
        // Cloudflare adds parameters of its own.
        have["ratelimit"]!["requests_to_origin"] = false;
        var current = new Dictionary<string, ZoneRules> { [FirewallPhases.RateLimit] = new(FirewallPhases.RateLimit, "rs", [new ZoneRule("g1", wanted[0].Description, have)]) };

        Assert.Empty(FirewallPlan.Diff(current, wanted));

        have["enabled"] = false;
        Assert.Equal(FirewallOpKind.Update, Assert.Single(FirewallPlan.Diff(current, wanted)).Kind);
    }

    // ---- Cloudflare's answers ----

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return answer(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Envelope(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static readonly CloudflareZone Zone = new("z1", "example.com", "pro");

    [Fact]
    public async Task A_token_without_the_permission_is_told_which_one_to_add()
    {
        var api = new CloudflareApi(new Factory(new Answering(_ => Envelope(HttpStatusCode.Forbidden,
            """{"success":false,"errors":[{"code":10000,"message":"Authentication error"}],"messages":[],"result":null}"""))));

        var waf = await Assert.ThrowsAsync<CloudflareApiException>(() => api.GetPhaseRulesAsync("token", Zone, FirewallPhases.Custom));
        var config = await Assert.ThrowsAsync<CloudflareApiException>(() => api.GetPhaseRulesAsync("token", Zone, FirewallPhases.Config));

        Assert.Equal($"Cloudflare didn't let Gitberth's token read example.com's custom rules. The token needs {CloudflareApi.Permissions}, plus Zone › Zone WAF › Edit for apps' firewalls.", waf.Message);
        Assert.Contains("Zone › Config Rules › Edit for apps' firewalls", config.Message);
        Assert.False(waf.Transient);
        Assert.Equal("Zone › Zone WAF › Edit and Zone › Config Rules › Edit", CloudflareApi.FirewallPermission);
    }

    [Fact]
    public async Task A_zone_without_an_entry_point_has_no_rules_and_gets_one_with_gitberths_rule_alone()
    {
        var cloudflare = new Answering(request => request.Method == HttpMethod.Get
            ? Envelope(HttpStatusCode.NotFound, """{"success":false,"errors":[{"code":10003,"message":"could not find entrypoint ruleset in the http_ratelimit phase"}],"messages":[],"result":null}""")
            : Envelope(HttpStatusCode.OK, """{"success":true,"errors":[],"messages":[],"result":{"id":"rs9","phase":"http_ratelimit","rules":[{"id":"n1","description":"Gitberth: rate limit","expression":"(x)","action":"block"}]}}"""));
        var api = new CloudflareApi(new Factory(cloudflare));

        var rules = await api.GetPhaseRulesAsync("token", Zone, FirewallPhases.RateLimit);
        Assert.Null(rules.RulesetId);
        Assert.Empty(rules.Rules);

        var after = await api.AddRuleAsync("token", Zone, rules, new JsonObject { ["description"] = "Gitberth: rate limit", ["expression"] = "(x)", ["action"] = "block" });

        Assert.Equal(["GET /client/v4/zones/z1/rulesets/phases/http_ratelimit/entrypoint", "PUT /client/v4/zones/z1/rulesets/phases/http_ratelimit/entrypoint"], cloudflare.Asked);
        Assert.Equal("""{"rules":[{"description":"Gitberth: rate limit","expression":"(x)","action":"block"}]}""", cloudflare.Bodies.Single());
        Assert.Equal("rs9", after.RulesetId);
        Assert.Equal("n1", Assert.Single(after.Rules).Id);
    }

    [Fact]
    public async Task A_rule_goes_after_the_zones_others_and_comes_out_by_its_id()
    {
        var cloudflare = new Answering(_ => Envelope(HttpStatusCode.OK, """{"success":true,"errors":[],"messages":[],"result":{"id":"rs1","rules":[]}}"""));
        var api = new CloudflareApi(new Factory(cloudflare));
        var rules = new ZoneRules(FirewallPhases.Custom, "rs1", [new ZoneRule("g1", FirewallPlan.BlockRule, new JsonObject())]);

        await api.AddRuleAsync("token", Zone, rules, new JsonObject { ["description"] = FirewallPlan.SkipRule });
        await api.UpdateRuleAsync("token", Zone, rules, "g1", new JsonObject { ["description"] = FirewallPlan.BlockRule });
        await api.DeleteRuleAsync("token", Zone, rules, "g1", FirewallPlan.BlockRule);

        Assert.Equal([
            "POST /client/v4/zones/z1/rulesets/rs1/rules",
            "PATCH /client/v4/zones/z1/rulesets/rs1/rules/g1",
            "DELETE /client/v4/zones/z1/rulesets/rs1/rules/g1",
        ], cloudflare.Asked);
    }

    [Fact]
    public async Task Cloudflares_refusal_is_said_in_plain_words()
    {
        var api = new CloudflareApi(new Factory(new Answering(_ => Envelope(HttpStatusCode.BadRequest,
            """{"success":false,"errors":[{"code":20217,"message":"exceeded maximum number of rules in the phase http_request_firewall_custom: 5 out of 5"}],"messages":[],"result":null}"""))));

        var refused = await Assert.ThrowsAsync<CloudflareApiException>(() =>
            api.AddRuleAsync("token", Zone, new ZoneRules(FirewallPhases.Custom, "rs1", []), new JsonObject { ["description"] = FirewallPlan.BlockRule }));

        Assert.Equal("Cloudflare couldn't add a rule to example.com's custom rules: exceeded maximum number of rules in the phase http_request_firewall_custom: 5 out of 5 (error 20217).", refused.Message);
    }

    [Fact]
    public async Task A_zones_plan_comes_with_it()
    {
        var api = new CloudflareApi(new Factory(new Answering(_ => Envelope(HttpStatusCode.OK,
            """{"success":true,"errors":[],"messages":[],"result":[{"id":"z1","name":"example.com","plan":{"id":"0feeeeeeeeeeeeeeeeeeeeeeeeeeeeee","name":"Free Website","legacy_id":"free"}}]}"""))));

        Assert.Equal(new CloudflareZone("z1", "example.com", "free"), await api.FindZoneAsync("token", "account", "inkwell.example.com"));
    }

    // ---- Through DomainService, with a stand-in Cloudflare and docker ----

    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";

    /// <summary>A Cloudflare with the tunnel, the zone example.com (its plan as set) and its rulesets, which keeps every rule it's given.</summary>
    private sealed class Cloudflare : HttpMessageHandler
    {
        public string Plan { get; set; } = "pro";
        /// <summary>The phases the token may not read or change: Cloudflare answers 403 (10000) there.</summary>
        public HashSet<string> Refused { get; } = [];
        /// <summary>Each phase's entry point: its ID and rules.</summary>
        public Dictionary<string, (string Id, List<JsonObject> Rules)> Phases { get; } = new();
        public List<string> Writes { get; } = [];
        public JsonArray Ingress { get; set; } = (JsonArray)JsonNode.Parse("""[{"hostname":"inkwell.example.com","service":"http://localhost:3001"},{"service":"http_status:404"}]""")!;
        private int _next = 1;

        private static HttpResponseMessage Ok(JsonNode? result) =>
            new(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["success"] = true, ["errors"] = new JsonArray(), ["result"] = result }.ToJsonString(), Encoding.UTF8, "application/json") };

        private JsonObject Ruleset(string phase) => new()
        {
            ["id"] = Phases[phase].Id, ["phase"] = phase, ["kind"] = "zone",
            ["rules"] = new JsonArray([.. Phases[phase].Rules.Select(r => (JsonNode?)r.DeepClone())]),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (path, query) = (request.RequestUri!.AbsolutePath, request.RequestUri.Query);
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (request.Method != HttpMethod.Get && path.Contains("/rulesets", StringComparison.Ordinal)) Writes.Add($"{request.Method} {path}");
            if (path.EndsWith("/configurations", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put) Ingress = (JsonArray)body!["config"]!["ingress"]!.DeepClone();
                return Ok(request.Method == HttpMethod.Put ? new JsonObject { ["version"] = 2 } : new JsonObject { ["config"] = new JsonObject { ["ingress"] = Ingress.DeepClone() } });
            }
            if (path.EndsWith("/zones", StringComparison.Ordinal))
                return Ok(query.Contains("name=example.com&", StringComparison.Ordinal) ? new JsonArray(new JsonObject { ["id"] = "z1", ["name"] = "example.com", ["plan"] = new JsonObject { ["legacy_id"] = Plan } }) : new JsonArray());
            if (path.EndsWith("/zones/z1/dns_records", StringComparison.Ordinal))
                return Ok(query.Contains("name=inkwell.example.com&", StringComparison.Ordinal)
                    ? new JsonArray(new JsonObject { ["id"] = "r1", ["type"] = "CNAME", ["name"] = "inkwell.example.com", ["content"] = $"{TunnelId}.cfargotunnel.com", ["proxied"] = true })
                    : new JsonArray());
            var entry = System.Text.RegularExpressions.Regex.Match(path, "/zones/z1/rulesets/phases/([a-z_]+)/entrypoint$");
            var rules = System.Text.RegularExpressions.Regex.Match(path, "/zones/z1/rulesets/([a-z0-9-]+)/rules(?:/([a-z0-9-]+))?$");
            var phase = entry.Success ? entry.Groups[1].Value : rules.Success ? Phases.FirstOrDefault(p => p.Value.Id == rules.Groups[1].Value).Key : null;
            if (phase is null) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (Refused.Contains(phase))
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"success":false,"errors":[{"code":10000,"message":"Authentication error"}],"result":null}""", Encoding.UTF8, "application/json") };
            JsonObject Made(JsonNode rule)
            {
                var made = (JsonObject)rule.DeepClone();
                made["id"] = $"n{_next++}";
                made["version"] = "1";
                return made;
            }
            if (entry.Success && request.Method == HttpMethod.Get)
                return Phases.ContainsKey(phase) ? Ok(Ruleset(phase))
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"success":false,"errors":[{"code":10003,"message":"could not find entrypoint ruleset"}],"result":null}""", Encoding.UTF8, "application/json") };
            if (entry.Success && request.Method == HttpMethod.Put)
            {
                Phases[phase] = ($"rs{_next++}", [.. body!["rules"]!.AsArray().Select(r => Made(r!))]);
                return Ok(Ruleset(phase));
            }
            var list = Phases[phase].Rules;
            if (request.Method == HttpMethod.Post)
            {
                list.Add(Made(body!));
                return Ok(Ruleset(phase));
            }
            var id = rules.Groups[2].Value;
            var index = list.FindIndex(r => r["id"]!.GetValue<string>() == id);
            if (index < 0) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Delete) list.RemoveAt(index);
            else
            {
                var changed = (JsonObject)body!.DeepClone();
                changed["id"] = id;
                list[index] = changed;
            }
            return Ok(Ruleset(phase));
        }
    }

    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-firewall-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private Db? _db;
    private SettingsService? _settings;
    private readonly Cloudflare _cloudflare = new();
    private DomainService? _domains;
    private int _appId;

    private DomainService Domains()
    {
        if (_domains is not null) return _domains;
        Directory.CreateDirectory(_dir);
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var app = new AppDefinition { Name = "inkwell", Slug = "inkwell", Owner = "acme", Repo = "inkwell" };
            app.Ports.Add(new PortMapping { HostPort = 3001, ContainerPort = 3000, IsWeb = true });
            app.Domains.Add(new CustomDomain { Hostname = "inkwell.example.com", Service = "http://localhost:3001" });
            db.Apps.Add(app);
            db.SaveChanges();
            _appId = app.Id;
        }
        _settings = new SettingsService(_db, new SecretProtector(new EphemeralDataProtectionProvider()));
        var docker = new DockerCli(new GitberthOptions { DataDir = _dir, DockerPath = WriteFakeDocker(_dir) });
        _domains = new DomainService(_db, _settings, new CloudflareApi(new Factory(_cloudflare)), new TunnelLocator(TestEngines.Home(cli: docker)), TestEngines.Home(cli: docker),
            NullLogger<DomainService>.Instance);
        _settings.SetSecretAsync(SettingKeys.CloudflareToken, "token").GetAwaiter().GetResult();
        _settings.SetAsync(SettingKeys.DomainsEnabled, "true").GetAwaiter().GetResult();
        return _domains;
    }

    public void Dispose()
    {
        _connection.Dispose();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // A docker that lists a running cloudflared on the host's network (run with a tunnel token) and the app's container.
    private static string WriteFakeDocker(string dir)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        string[] ps =
        [
            """{"Names":"tunnel","State":"running","Status":"Up 1 hour","Image":"cloudflare/cloudflared:latest","Ports":"","Labels":"","Command":"cloudflared tunnel run"}""",
            """{"Names":"gb-inkwell","State":"running","Status":"Up 1 hour","Image":"gitberth/inkwell:1","Ports":"0.0.0.0:3001->3000/tcp","Labels":"gitberth.managed=true","Command":"node server.js"}""",
        ];
        var inspect = """[{"Id":"t1","Name":"/tunnel","Args":["tunnel","run","--token","TOKEN"],"Config":{"Cmd":["tunnel","run","--token","TOKEN"],"Env":[]},"HostConfig":{"NetworkMode":"host"},"NetworkSettings":{"Networks":{"host":{}}}}]"""
            .Replace("TOKEN", token, StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(dir, "docker.cmd");
            File.WriteAllLines(cmd, ["@echo off", "if \"%~1\"==\"ps\" (", .. ps.Select(line => "echo " + line), "exit /b 0", ")", "if \"%~1\"==\"container\" (", "echo " + inspect, "exit /b 0", ")", "exit /b 1"]);
            return cmd;
        }
        var sh = Path.Combine(dir, "docker");
        File.WriteAllLines(sh, ["#!/bin/sh", "case \"$1\" in", "ps)", .. ps.Select(line => $"echo '{line}'"), ";;", "container)", $"echo '{inspect}'", ";;", "*) exit 1 ;;", "esac"]);
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static readonly FirewallRules Full = new()
    {
        BlockCountries = ["CN"], AllowAddresses = ["203.0.113.7"], RateLimit = new FirewallRateLimit(100, 10, 60), UnderAttack = true,
    };

    [Fact]
    public async Task Saving_puts_the_firewall_in_the_zone_and_leaves_the_owners_rules_alone()
    {
        var domains = Domains();
        _cloudflare.Phases[FirewallPhases.Custom] = ("rs-own", [new JsonObject { ["id"] = "mine", ["description"] = "Block bad bots", ["expression"] = "(cf.client.bot)", ["action"] = "block" }]);

        var (error, report) = await domains.SaveFirewallAsync(_appId, Full);

        Assert.Null(error);
        // Named with this Gitberth's ID: "Gitberth 3fa94c21: …".
        var mark = FirewallMarker.For(await Gitberth.Deploy.InstallIds.GetAsync(_db!));
        Assert.Matches("^Gitberth [0-9a-f]{8}: $", mark.Prefix);
        Assert.Equal([
            $"Added \"{mark.Block}\" to example.com's custom rules",
            $"Added \"{mark.Skip}\" to example.com's custom rules",
            $"Added \"{mark.Prefix}rate limit, 100 requests per 10 seconds, then blocked for 1 minute\" to example.com's rate limiting rules",
            $"Added \"{mark.UnderAttack}\" to example.com's configuration rules",
        ], report.Notes.Select(n => n.Text));
        Assert.Equal(["Block bad bots", mark.Block, mark.Skip], _cloudflare.Phases[FirewallPhases.Custom].Rules.Select(r => r["description"]!.GetValue<string>()));
        Assert.Equal("(cf.client.bot)", _cloudflare.Phases[FirewallPhases.Custom].Rules[0]["expression"]!.GetValue<string>());
        Assert.Single(_cloudflare.Phases[FirewallPhases.RateLimit].Rules);
        Assert.Single(_cloudflare.Phases[FirewallPhases.Config].Rules);

        // The card says it's there, and saving again changes nothing at Cloudflare.
        var view = await domains.GetFirewallAsync(_appId);
        Assert.Null(view!.Off);
        Assert.Equal([new FirewallZoneState("example.com", true, "In place in example.com's rules at Cloudflare.")], view.Zones);
        var writes = _cloudflare.Writes.Count;
        (_, report) = await domains.SaveFirewallAsync(_appId, Full);
        Assert.Equal(writes, _cloudflare.Writes.Count);
        Assert.Equal(["example.com's rules at Cloudflare already match: nothing to change"], report.Notes.Select(n => n.Text));

        // Changed, its rules change in place; taken off, they go, and the owner's stays.
        (_, report) = await domains.SaveFirewallAsync(_appId, Full with { BlockCountries = ["CN", "RU"] });
        Assert.Equal([$"Changed \"{mark.Block}\" in example.com's custom rules"], report.Notes.Select(n => n.Text));
        (_, report) = await domains.SaveFirewallAsync(_appId, FirewallRules.None);
        Assert.Equal(4, report.Notes.Count(n => n.Text.StartsWith($"Removed \"{mark.Prefix}", StringComparison.Ordinal)));
        Assert.Equal(["Block bad bots"], _cloudflare.Phases[FirewallPhases.Custom].Rules.Select(r => r["description"]!.GetValue<string>()));
        Assert.Empty(_cloudflare.Phases[FirewallPhases.RateLimit].Rules);
        Assert.Empty(_cloudflare.Phases[FirewallPhases.Config].Rules);
    }

    [Fact]
    public async Task A_missing_permission_is_said_on_the_card_in_settings_and_when_saving()
    {
        var domains = Domains();
        _cloudflare.Refused.Add(FirewallPhases.Custom);
        _cloudflare.Refused.Add(FirewallPhases.RateLimit);

        var status = await domains.FirewallStatusAsync();
        Assert.False(status.Ready);
        Assert.Contains("Zone › Zone WAF › Edit", status.Problem);
        Assert.Equal("example.com", Assert.Single(status.Zones).Zone);

        var (error, report) = await domains.SaveFirewallAsync(_appId, Full);
        Assert.Null(error);
        Assert.Contains(report.Notes, n => n.Problem && n.Text.StartsWith("example.com's firewall rules weren't changed: Cloudflare didn't let Gitberth's token read example.com's custom rules.", StringComparison.Ordinal));
        Assert.Empty(_cloudflare.Writes);

        var view = await domains.GetFirewallAsync(_appId);
        var zone = Assert.Single(view!.Zones);
        Assert.True(zone.Problem);
        Assert.Contains("Zone › Zone WAF › Edit", zone.Summary);

        // Given the permission, Check the firewall finds it ready.
        _cloudflare.Refused.Clear();
        Assert.True((await domains.FirewallStatusAsync()).Ready);
    }

    [Fact]
    public async Task A_domain_taken_off_takes_its_rules_out_at_the_next_sync()
    {
        var domains = Domains();
        await domains.SaveFirewallAsync(_appId, new FirewallRules { BlockCountries = ["CN"] });
        Assert.Single(_cloudflare.Phases[FirewallPhases.Custom].Rules);

        var report = await domains.RemoveAsync(_appId, "inkwell.example.com");

        var mark = FirewallMarker.For(await Gitberth.Deploy.InstallIds.GetAsync(_db!));
        Assert.Contains(report.Notes, n => n.Text == $"Removed \"{mark.Block}\" from example.com's custom rules");
        Assert.Empty(_cloudflare.Phases[FirewallPhases.Custom].Rules);
        Assert.Null(await _settings!.GetAsync(SettingKeys.FirewallZones));
    }

    [Fact]
    public async Task With_domains_off_the_firewall_is_saved_and_said_to_wait()
    {
        var domains = Domains();
        await _settings!.SetAsync(SettingKeys.DomainsEnabled, null);

        var (error, report) = await domains.SaveFirewallAsync(_appId, Full);

        Assert.Null(error);
        Assert.StartsWith("Domains are turned off in Settings", Assert.Single(report.Notes).Text);
        Assert.True(FirewallRules.FromJson((await _db!.CreateDbContext().Apps.FirstAsync()).Firewall).SameAs(Full));
        Assert.Empty(_cloudflare.Writes);
        Assert.StartsWith("Domains are turned off in Settings", (await domains.GetFirewallAsync(_appId))!.Off);
    }

    [Fact]
    public async Task Rules_that_cant_be_saved_arent()
    {
        var (error, _) = await Domains().SaveFirewallAsync(_appId, new FirewallRules { BlockCountries = ["ZZ"] });

        Assert.Equal("\"ZZ\" isn't a country Cloudflare knows.", error);
        Assert.Null((await _db!.CreateDbContext().Apps.FirstAsync()).Firewall);
    }

    // ---- The security review of 2026-12-21 ----

    // A restored app's firewall (a backup made elsewhere, or edited) went into Cloudflare's expressions as it was read: an
    // "address" that closes the set and adds a condition of its own blocked every host in the zone.
    [Fact]
    public void Rules_read_back_keep_only_what_cloudflares_rules_can_take_and_the_plan_says_what_it_left_out()
    {
        const string injected = "1.2.3.4} or http.host ne \"\" or ip.src in {1.2.3.4";
        var read = FirewallRules.FromJson(new JsonObject
        {
            ["blockAddresses"] = new JsonArray(injected, "198.51.100.7"), ["allowAddresses"] = new JsonArray("10.0.0.1/8"),
            ["blockCountries"] = new JsonArray("CN", "X\" or true or \""), ["rateLimit"] = new JsonObject { ["requests"] = 0, ["period"] = 7, ["timeout"] = 5 },
        }.ToJsonString());
        Assert.Equal(["198.51.100.7"], read.BlockAddresses);
        Assert.Equal(["10.0.0.0/8"], read.AllowAddresses);
        Assert.Equal(["CN"], read.BlockCountries);
        Assert.Null(read.RateLimit);
        Assert.Null(FirewallRules.Problem(read));

        // Given to the plan as they are, the same is left out, and said.
        var raw = new FirewallRules { BlockAddresses = [injected, "198.51.100.7"] };
        var (wanted, notes) = FirewallPlan.Plan("example.com", "pro", [App(1, "inkwell", raw, "inkwell.example.com")], Nothing);
        var expression = Assert.Single(wanted).Body["expression"]!.GetValue<string>();
        Assert.DoesNotContain("http.host ne", expression);
        Assert.Contains("198.51.100.7", expression);
        Assert.Contains(notes, n => n.Problem && n.Text.Contains("left out", StringComparison.Ordinal) && n.Apps.SequenceEqual([1]));
    }

    private static string Described(JsonObject rule) => rule["description"]!.GetValue<string>();

    // Every rule whose description started "Gitberth: " was taken for this Gitberth's: two Gitberths with apps in one zone
    // changed and removed each other's rules at each sync, and an owner's own rule named so went too.
    [Fact]
    public async Task Only_this_gitberths_own_rules_are_changed_marked_with_its_id()
    {
        var domains = Domains();
        var theirs = new JsonObject
        {
            ["id"] = "other", ["description"] = "Gitberth: blocked countries and addresses",
            ["expression"] = "(http.host in {\"lanternworks.example.com\"} and ip.src.country in {\"RU\"})", ["action"] = "block",
        };
        var another = new JsonObject { ["id"] = "another", ["description"] = "Gitberth 0badc0de: under attack", ["expression"] = "(x)", ["action"] = "set_config" };
        _cloudflare.Phases[FirewallPhases.Custom] = ("rs-own", [theirs]);
        _cloudflare.Phases[FirewallPhases.Config] = ("rs-config", [another]);

        var (error, _) = await domains.SaveFirewallAsync(_appId, new FirewallRules { BlockCountries = ["CN"] });

        Assert.Null(error);
        var id = (await Gitberth.Deploy.InstallIds.GetAsync(_db!))[..8];
        var custom = _cloudflare.Phases[FirewallPhases.Custom].Rules;
        Assert.Equal(theirs.ToJsonString(), custom.Single(r => r["id"]!.GetValue<string>() == "other").ToJsonString());
        Assert.Equal($"Gitberth {id}: blocked countries and addresses", Described(Assert.Single(custom, r => r["id"]!.GetValue<string>() != "other")));
        Assert.Equal(another.ToJsonString(), Assert.Single(_cloudflare.Phases[FirewallPhases.Config].Rules).ToJsonString());

        // Taken off, only its own go.
        await domains.SaveFirewallAsync(_appId, FirewallRules.None);
        Assert.Equal(["Gitberth: blocked countries and addresses"], _cloudflare.Phases[FirewallPhases.Custom].Rules.Select(Described));
        Assert.Single(_cloudflare.Phases[FirewallPhases.Config].Rules);
    }

    // Rules from before the ID ("Gitberth: …") in a zone this Gitberth remembers are its own, once: then they're replaced,
    // and a rule named so there later is somebody else's.
    [Fact]
    public async Task Plain_rules_from_before_the_id_are_taken_over_once_and_only_where_this_gitberth_had_rules()
    {
        var domains = Domains();
        await _settings!.SetAsync(SettingKeys.FirewallZones, """{"z1":"example.com"}""");
        _cloudflare.Phases[FirewallPhases.Custom] = ("rs-own",
            [new JsonObject { ["id"] = "old", ["description"] = "Gitberth: blocked countries and addresses", ["expression"] = "(old)", ["action"] = "block" }]);

        await domains.SaveFirewallAsync(_appId, new FirewallRules { BlockCountries = ["CN"] });

        var id = (await Gitberth.Deploy.InstallIds.GetAsync(_db!))[..8];
        var custom = _cloudflare.Phases[FirewallPhases.Custom].Rules;
        Assert.Equal([$"Gitberth {id}: blocked countries and addresses"], custom.Select(Described));
        Assert.DoesNotContain(custom, r => r["id"]!.GetValue<string>() == "old");

        custom.Add(new JsonObject { ["id"] = "later", ["description"] = "Gitberth: the owner's own rule", ["expression"] = "(x)", ["action"] = "block" });
        await domains.SaveFirewallAsync(_appId, new FirewallRules { BlockCountries = ["CN", "RU"] });
        Assert.Equal([$"Gitberth {id}: blocked countries and addresses", "Gitberth: the owner's own rule"], _cloudflare.Phases[FirewallPhases.Custom].Rules.Select(Described));
    }

    // A restored app's firewall came back as the backup had it.
    [Fact]
    public void A_restored_apps_firewall_comes_back_checked_and_says_what_was_left_out()
    {
        var notes = new List<string>();
        var json = Gitberth.Backup.RestoreService.FirewallOf(
            new JsonObject { ["blockAddresses"] = new JsonArray("1.2.3.4} or http.host ne \"\" or ip.src in {1.2.3.4", "198.51.100.7") }.ToJsonString(), notes);
        Assert.Equal(["198.51.100.7"], FirewallRules.FromJson(json).BlockAddresses);
        Assert.DoesNotContain("http.host", json);
        Assert.Contains(notes, n => n.Contains("left out", StringComparison.Ordinal));
        // A firewall with nothing wrong comes back as it was, without a word.
        notes.Clear();
        var fine = FirewallRules.ToJson(new FirewallRules { BlockCountries = ["CN"] });
        Assert.Equal(fine, Gitberth.Backup.RestoreService.FirewallOf(fine, notes));
        Assert.Empty(notes);
    }
}
