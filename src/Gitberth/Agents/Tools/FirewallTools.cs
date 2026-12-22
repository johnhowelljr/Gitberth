using System.ComponentModel;
using Gitberth.Data;
using Gitberth.Domains;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>
/// An app's firewall, as its Network tab's Firewall card shows and changes it: countries and addresses blocked, addresses
/// let through, a rate limit and Cloudflare's under attack check, applied to its domains through the owner's Cloudflare.
/// Changing it takes Admin access, and puts it at Cloudflare at once.
/// </summary>
[McpServerToolType]
public sealed class FirewallTools(AgentContext ctx, DomainService domains)
{
    [McpServerTool(Name = "get_app_firewall", Title = "Get an app's firewall", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Read)]
    [Description("The app's firewall, as its Network tab's Firewall card shows it: the countries and addresses it blocks, the addresses it always lets through, " +
        "its rate limit (requests per period per visitor's address, then blocked for a while) and whether Cloudflare's under attack check is on; the names it covers; " +
        "why it can't be put at Cloudflare now (off); how it's doing in each zone of its domains, read from Cloudflare now; and what of it Cloudflare can't take (notes).")]
    public async Task<object> GetAppFirewall(
        [Description("The app: its key, name or number.")] string app,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        return Shape(view);
    }

    [McpServerTool(Name = "set_app_firewall", Title = "Set an app's firewall", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Sets the app's firewall, as Save firewall on its Network tab does, and puts it at Cloudflare at once (the zones of its domains, as Gitberth's own rules: " +
        "rules made in Cloudflare stay). Each argument left out keeps what the app has. block_countries: ISO codes (FR, US; T1 is Tor, XX unknown), [] for none. " +
        "block_addresses and allow_addresses: addresses and ranges (203.0.113.7, 198.51.100.0/24, 2001:db8::/32), [] for none; allowed ones skip the blocks, the rate limit " +
        "and under attack. rate_limit_requests 0 turns the rate limit off; with it, rate_limit_period (10, 60, 120, 300, 600 or 3600 seconds) and rate_limit_block (10, 60, 120, " +
        "300, 600, 3600 or 86400 seconds). Cloudflare's Free plan can't limit one domain's requests. Needs Gitberth's Cloudflare token to have Zone › Zone WAF › Edit and " +
        "Zone › Config Rules › Edit. Returns the firewall and what happened at Cloudflare.")]
    public async Task<object> SetAppFirewall(
        [Description("The app: its key, name or number.")] string app,
        [Description("Countries to block, by ISO code. [] for none.")] string[]? block_countries = null,
        [Description("Addresses and ranges to block. [] for none.")] string[]? block_addresses = null,
        [Description("Addresses and ranges always let through. [] for none.")] string[]? allow_addresses = null,
        [Description("Requests a visitor may send in the period; 0 turns the rate limit off.")] int? rate_limit_requests = null,
        [Description("The period the requests are counted over, in seconds. Default 10.")] int? rate_limit_period = null,
        [Description("How long a visitor over the limit is blocked, in seconds. Default 60.")] int? rate_limit_block = null,
        [Description("Cloudflare's under attack check for the app's domains: true or false.")] bool? under_attack = null,
        CancellationToken ct = default)
    {
        var view = await ViewAsync(app, ct);
        var rules = view.Rules;
        if (block_countries is not null) rules = rules with { BlockCountries = block_countries.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).ToList() };
        if (block_addresses is not null) rules = rules with { BlockAddresses = Addresses(block_addresses, "block_addresses") };
        if (allow_addresses is not null) rules = rules with { AllowAddresses = Addresses(allow_addresses, "allow_addresses") };
        if (rate_limit_requests is 0) rules = rules with { RateLimit = null };
        else if (rate_limit_requests is int requests || rate_limit_period is not null || rate_limit_block is not null)
        {
            var had = rules.RateLimit;
            if (had is null && rate_limit_requests is null) throw new ToolError("The app has no rate limit: give rate_limit_requests to turn it on.");
            rules = rules with { RateLimit = new FirewallRateLimit(rate_limit_requests ?? had!.Requests, rate_limit_period ?? had?.Period ?? 10, rate_limit_block ?? had?.Timeout ?? 60) };
        }
        if (under_attack is bool attack) rules = rules with { UnderAttack = attack };
        var (error, report) = await domains.SaveFirewallAsync(view.AppId, rules, ct);
        if (error is not null) throw new ToolError(error);
        var after = await domains.GetFirewallAsync(view.AppId, ct) ?? view;
        return new { firewall = Shape(after), at_cloudflare = report.Notes.Select(n => new { text = n.Text, problem = n.Problem }).ToList() };
    }

    // Each address as Cloudflare's rules take it; one that isn't an address or a range is refused with what it was.
    private static List<string> Addresses(string[] given, string name)
    {
        var (addresses, problem) = FirewallRules.ParseAddresses(string.Join('\n', given));
        if (problem is not null) throw new ToolError($"{name}: {problem}");
        return addresses;
    }

    private async Task<FirewallView> ViewAsync(string app, CancellationToken ct)
    {
        var found = await ctx.AppAsync(app, ct);
        if (found.Summary.AppId is not int id || await domains.GetFirewallAsync(id, ct) is not { } view)
            throw ToolError.NotFound($"{found.Summary.Title} isn't one of Gitberth's apps yet: a firewall is for an app Gitberth keeps.");
        if (found.Row?.IsPreview == true) throw ToolError.Conflict($"{found.Summary.Title} is a preview: a preview has no firewall of its own.");
        return view;
    }

    private static object Shape(FirewallView view) => new
    {
        app = view.Name,
        block_countries = view.Rules.BlockCountries.Select(c => new { code = c, name = Countries.Name(c) }).ToList(),
        block_addresses = view.Rules.BlockAddresses,
        allow_addresses = view.Rules.AllowAddresses,
        rate_limit = view.Rules.RateLimit is { } limit
            ? new { requests = limit.Requests, period_seconds = limit.Period, block_seconds = limit.Timeout, words = FirewallRules.Words(limit) }
            : null,
        under_attack = view.Rules.UnderAttack,
        covers = view.Hosts,
        off = view.Off,
        zones = view.Zones.Select(z => new { zone = z.Zone, in_place = z.InPlace, summary = z.Summary, problem = z.Problem }).ToList(),
        notes = view.Notes,
    };
}
