using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gitberth.Domains;

/// <summary>A rate limit: at most <paramref name="Requests"/> from one visitor (address) in <paramref name="Period"/> seconds, then blocked for <paramref name="Timeout"/> seconds.</summary>
public sealed record FirewallRateLimit(int Requests, int Period, int Timeout);

/// <summary>
/// An app's firewall (AppDefinition.Firewall as JSON; null is none), applied to each of its domains at Cloudflare through
/// the zone's rules (<see cref="FirewallPlan"/>): countries and addresses blocked, addresses always let through, a rate
/// limit per visitor, and Cloudflare's "under attack" challenge.
/// </summary>
public sealed partial record FirewallRules
{
    /// <summary>The most addresses or ranges in one list.</summary>
    public const int MaxAddresses = 200;

    /// <summary>The periods a rate limit counts over, in seconds, as Cloudflare offers them (each plan up to its own longest).</summary>
    public static readonly IReadOnlyList<int> Periods = [10, 60, 120, 300, 600, 3600];

    /// <summary>How long a visitor over the limit is blocked, in seconds, as Cloudflare offers it (each plan up to its own longest).</summary>
    public static readonly IReadOnlyList<int> Timeouts = [10, 60, 120, 300, 600, 3600, 86400];

    /// <summary>The most requests a rate limit may allow in its period.</summary>
    public const int MaxRequests = 1_000_000;

    /// <summary>Visitors from these countries (ISO codes, upper case; T1 is Tor, XX unknown) get Cloudflare's block page.</summary>
    public IReadOnlyList<string> BlockCountries { get; init; } = [];

    /// <summary>Visitors from these addresses and ranges (203.0.113.7, 198.51.100.0/24, 2001:db8::/32) get the block page.</summary>
    public IReadOnlyList<string> BlockAddresses { get; init; } = [];

    /// <summary>Always let through: the blocks, the rate limit and the under attack challenge skip them.</summary>
    public IReadOnlyList<string> AllowAddresses { get; init; } = [];

    /// <summary>Requests per visitor; null is none.</summary>
    public FirewallRateLimit? RateLimit { get; init; }

    /// <summary>Cloudflare's "I'm Under Attack" challenge, for the app's domains only.</summary>
    public bool UnderAttack { get; init; }

    public static readonly FirewallRules None = new();

    /// <summary>It blocks countries or addresses.</summary>
    [JsonIgnore] public bool Blocks => BlockCountries.Count > 0 || BlockAddresses.Count > 0;

    /// <summary>It makes a rule at Cloudflare: allowed addresses alone change nothing.</summary>
    [JsonIgnore] public bool Any => Blocks || RateLimit is not null || UnderAttack;

    /// <summary>Nothing is set at all.</summary>
    [JsonIgnore] public bool Empty => !Any && AllowAddresses.Count == 0;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The column's JSON; null for none.</summary>
    public static string? ToJson(FirewallRules? rules) => rules is null || rules.Empty ? null : JsonSerializer.Serialize(rules.Normalized(), Json);

    /// <summary>
    /// The column's rules, checked (<see cref="Checked"/>): <see cref="None"/> for none, or for JSON that can't be read.
    /// </summary>
    public static FirewallRules FromJson(string? json) => Read(json)?.Checked().Rules ?? None;

    /// <summary>The rules a column or a backup holds as they were written, unchecked: <see cref="None"/> for none, null for JSON that can't be read.</summary>
    public static FirewallRules? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            return JsonSerializer.Deserialize<FirewallRules>(json, Json)?.Normalized() ?? None;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The rules as Cloudflare's rules can take them, and what was left out, in words: each entry is checked as Save firewall
    /// checks it (a country Cloudflare knows; an address or a range, written the way Cloudflare's rules take it; at most
    /// <see cref="MaxAddresses"/> in a list; a rate limit Cloudflare offers). Everything read back (the column, a backup made
    /// elsewhere or edited) goes through this before it's in an expression, so text that isn't an address never closes a set
    /// and adds a condition of its own (the security review of 2026-12-21).
    /// </summary>
    public (FirewallRules Rules, IReadOnlyList<string> LeftOut) Checked()
    {
        var left = new List<string>();
        var countries = new List<string>();
        foreach (var raw in BlockCountries ?? [])
        {
            var code = raw?.Trim().ToUpperInvariant() ?? "";
            if (code.Length == 0) continue;
            if (!Countries.IsKnown(code)) left.Add($"{Shown(raw)} in the blocked countries, which isn't a country Cloudflare knows");
            else if (!countries.Contains(code)) countries.Add(code);
        }
        countries.Sort(StringComparer.Ordinal);
        List<string> Addresses(IReadOnlyList<string>? list, string what)
        {
            var kept = new List<string>();
            foreach (var raw in list ?? [])
            {
                if (Normalize(raw ?? "") is not { } address) left.Add($"{Shown(raw)} in the {what}, which isn't an address or a range");
                else if (!kept.Contains(address)) kept.Add(address);
            }
            if (kept.Count <= MaxAddresses) return kept;
            left.Add($"the {what} past the first {MaxAddresses}");
            return kept.Take(MaxAddresses).ToList();
        }
        var block = Addresses(BlockAddresses, "blocked addresses");
        var allow = Addresses(AllowAddresses, "allowed addresses");
        var limit = RateLimit;
        if (limit is not null && Problem(None with { RateLimit = limit }) is { } wrong)
        {
            left.Add($"the rate limit ({wrong.TrimEnd('.')})");
            limit = null;
        }
        return (this with { BlockCountries = countries, BlockAddresses = block, AllowAddresses = allow, RateLimit = limit }, left);
    }

    // A value read back, as a note says it: quoted, and cut short.
    private static string Shown(string? value)
    {
        var text = value ?? "";
        return "\"" + (text.Length > 60 ? text[..60] + "…" : text) + "\"";
    }

    /// <summary>The same rules with each list sorted, upper-cased (countries) and each entry once.</summary>
    public FirewallRules Normalized() => this with
    {
        BlockCountries = (BlockCountries ?? []).OfType<string>().Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList(),
        BlockAddresses = (BlockAddresses ?? []).OfType<string>().Distinct().ToList(),
        AllowAddresses = (AllowAddresses ?? []).OfType<string>().Distinct().ToList(),
    };

    /// <summary>Whether two sets of rules are the same once saved.</summary>
    public bool SameAs(FirewallRules? other) => ToJson(this) == ToJson(other);

    /// <summary>What's wrong with the rules as they'd be saved, in plain words; null when they can be.</summary>
    public static string? Problem(FirewallRules rules)
    {
        if (rules.BlockCountries.FirstOrDefault(c => !Countries.IsKnown(c)) is { } unknown) return $"\"{unknown}\" isn't a country Cloudflare knows.";
        foreach (var (list, what) in new[] { (rules.BlockAddresses, "Blocked addresses"), (rules.AllowAddresses, "Allowed addresses") })
        {
            if (list.Count > MaxAddresses) return $"{what}: up to {MaxAddresses}, and there are {list.Count}. Use ranges for addresses next to each other.";
            if (list.FirstOrDefault(a => Normalize(a) != a) is { } wrong) return $"{what}: \"{wrong}\" isn't an address or a range.";
        }
        if (rules.RateLimit is { } limit)
        {
            if (limit.Requests is < 1 or > MaxRequests) return $"Rate limit: from 1 to {MaxRequests:N0} requests.";
            if (!Periods.Contains(limit.Period)) return $"Rate limit: the period is one of {string.Join(", ", Periods.Select(Seconds))}.";
            if (!Timeouts.Contains(limit.Timeout)) return $"Rate limit: the block lasts one of {string.Join(", ", Timeouts.Select(Seconds))}.";
        }
        return null;
    }

    /// <summary>
    /// The addresses typed, one per line (commas and spaces work too), each written the way Cloudflare's rules take it: an
    /// address, or a range by its first address (198.51.100.7/24 is 198.51.100.0/24); and what's wrong with any.
    /// </summary>
    public static (List<string> Addresses, string? Problem) ParseAddresses(string? text)
    {
        var addresses = new List<string>();
        foreach (var raw in (text ?? "").Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Normalize(raw) is not { } address) return (addresses, $"\"{raw}\" isn't an address or a range (203.0.113.7, 198.51.100.0/24, 2001:db8::/32).");
            if (!addresses.Contains(address)) addresses.Add(address);
        }
        return addresses.Count > MaxAddresses
            ? (addresses, $"Up to {MaxAddresses} addresses, and there are {addresses.Count}. Use ranges for addresses next to each other.")
            : (addresses, null);
    }

    /// <summary>An address or range as Cloudflare's rules take it, or null when it's neither.</summary>
    public static string? Normalize(string raw)
    {
        var text = raw.Trim();
        var slash = text.IndexOf('/');
        var part = slash < 0 ? text : text[..slash];
        IPAddress? ip;
        if (part.Contains(':'))
        {
            if (part.Contains('%') || !IPAddress.TryParse(part, out ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) return null;
            if (ip.IsIPv4MappedToIPv6 && slash < 0) ip = ip.MapToIPv4();
        }
        else
        {
            if (!DottedQuad().IsMatch(part) || part.Split('.').Any(b => int.Parse(b, System.Globalization.CultureInfo.InvariantCulture) > 255)) return null;
            ip = IPAddress.Parse(part);
        }
        var bits = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix) || prefix > bits))
            return null;
        if (prefix == bits) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        return $"{new IPAddress(bytes)}/{prefix}";
    }

    // ASCII digits only (\d takes other scripts' too, which int.Parse refuses), to the text's very end.
    [GeneratedRegex(@"^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\z")]
    private static partial Regex DottedQuad();

    /// <summary>10 seconds, 1 minute, 2 hours, 1 day.</summary>
    public static string Seconds(int seconds) => seconds switch
    {
        >= 86400 when seconds % 86400 == 0 => seconds == 86400 ? "1 day" : $"{seconds / 86400} days",
        >= 3600 when seconds % 3600 == 0 => seconds == 3600 ? "1 hour" : $"{seconds / 3600} hours",
        >= 60 when seconds % 60 == 0 => seconds == 60 ? "1 minute" : $"{seconds / 60} minutes",
        _ => seconds == 1 ? "1 second" : $"{seconds} seconds",
    };

    /// <summary>The rate limit in words: "100 requests per 10 seconds, then blocked for 1 minute".</summary>
    public static string Words(FirewallRateLimit limit) =>
        $"{(limit.Requests == 1 ? "1 request" : $"{limit.Requests:N0} requests")} per {Seconds(limit.Period)}, then blocked for {Seconds(limit.Timeout)}";

    /// <summary>The rules in words, for the audit log and the API: what each part does, or "none".</summary>
    public string Summary()
    {
        var parts = new List<string>();
        if (BlockCountries.Count > 0) parts.Add($"blocks {(BlockCountries.Count == 1 ? Countries.Name(BlockCountries[0]) : $"{BlockCountries.Count} countries")}");
        if (BlockAddresses.Count > 0) parts.Add($"blocks {(BlockAddresses.Count == 1 ? BlockAddresses[0] : $"{BlockAddresses.Count} addresses")}");
        if (AllowAddresses.Count > 0) parts.Add($"lets {(AllowAddresses.Count == 1 ? AllowAddresses[0] : $"{AllowAddresses.Count} addresses")} through");
        if (RateLimit is { } limit) parts.Add($"limits each visitor to {Words(limit)}");
        if (UnderAttack) parts.Add("under attack");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }
}

/// <summary>Cloudflare's phases Gitberth's firewall writes to: custom rules, rate limiting rules and configuration rules.</summary>
public static class FirewallPhases
{
    public const string Custom = "http_request_firewall_custom";
    public const string RateLimit = "http_ratelimit";
    public const string Config = "http_config_settings";

    public static readonly IReadOnlyList<string> All = [Custom, RateLimit, Config];

    /// <summary>The phase as Cloudflare's dashboard names it.</summary>
    public static string Name(string phase) => phase switch
    {
        Custom => "custom rules",
        RateLimit => "rate limiting rules",
        Config => "configuration rules",
        _ => phase,
    };
}

/// <summary>
/// How this Gitberth's rules are named at Cloudflare: "Gitberth 3fa94c21: blocked countries and addresses", the first eight
/// digits of its install ID (Deploy.InstallIds) after "Gitberth", so it changes and removes only its own rules, never another
/// Gitberth's with apps in the same zone, nor an owner's rule that happens to start with "Gitberth: " (the security review of
/// 2026-12-21). In a zone where it had rules before it put its ID in them (<paramref name="TakesPlain"/>), the plain
/// "Gitberth: " rules there are its own too, once: they're replaced by its named ones.
/// </summary>
/// <param name="Prefix">How its rules' descriptions start: "Gitberth 3fa94c21: ".</param>
public sealed record FirewallMarker(string Prefix, bool TakesPlain = false)
{
    /// <summary>The marker of the Gitberth with this install ID.</summary>
    public static FirewallMarker For(string installId, bool takesPlain = false)
    {
        var digits = new string(installId.Where(char.IsAsciiHexDigit).Select(char.ToLowerInvariant).ToArray());
        return new($"Gitberth {(digits.Length >= 8 ? digits[..8] : digits)}: ", takesPlain);
    }

    /// <summary>The plain marker of rules from before IDs ("Gitberth: "): what the plan names rules with when no marker is given.</summary>
    public static readonly FirewallMarker Plain = new(FirewallPlan.Marker);

    /// <summary>Whether a rule is this Gitberth's, by its description.</summary>
    public bool Ours(string? description) =>
        description is not null && (description.StartsWith(Prefix, StringComparison.Ordinal) || (TakesPlain && description.StartsWith(FirewallPlan.Marker, StringComparison.Ordinal)));

    public string Block => Prefix + "blocked countries and addresses";

    public string Skip => Prefix + "allowed addresses skip the rate limit";

    public string UnderAttack => Prefix + "under attack";

    /// <summary>A rate limiting rule's description: its numbers, so the dashboard says what it does.</summary>
    public string RateLimit(FirewallRateLimit limit) => $"{Prefix}rate limit, {FirewallRules.Words(limit)}";
}

/// <summary>One of a zone's rules as Cloudflare lists it: its ID, its description, and the rule itself.</summary>
public sealed record ZoneRule(string Id, string? Description, JsonObject Body);

/// <summary>A zone's rules in one phase: its entry point (null when it has none yet) and the rules there, in order.</summary>
public sealed record ZoneRules(string Phase, string? RulesetId, IReadOnlyList<ZoneRule> Rules);

/// <summary>An app with firewall rules, and its host names in one zone (its domains, and the other names of their www redirects).</summary>
public sealed record FirewallApp(int Id, string Name, IReadOnlyList<string> Hosts, FirewallRules Rules);

/// <summary>A rule Gitberth wants in a zone's phase, by its description (which marks it as Gitberth's).</summary>
public sealed record WantedRule(string Phase, string Description, JsonObject Body);

/// <summary>What planning a zone's rules found: something applied, or (Problem) why part of an app's rules isn't.</summary>
/// <param name="Apps">The apps it's about; empty for the whole zone.</param>
public sealed record FirewallNote(string Zone, string Text, bool Problem, IReadOnlyList<int> Apps);

public enum FirewallOpKind { Add, Update, Remove }

/// <summary>One change to a zone's rules: add a rule of Gitberth's, change one, or remove one.</summary>
public sealed record FirewallOp(string Phase, FirewallOpKind Kind, string? RuleId, string Description, JsonObject? Body);

/// <summary>What a plan allows in a zone: how many rules each phase takes, and what a rate limit may count over.</summary>
/// <param name="RateLimitByHost">A rate limiting rule may name a host: from the Pro plan (the Free plan's only path and verified bots).</param>
public sealed record PlanLimits(string Name, int Custom, int RateLimits, int Config, int MaxPeriod, int MaxTimeout, bool RateLimitByHost);

/// <summary>
/// The rules of a zone from every app's firewall there, packed into the fewest rules (free plans allow few): one block
/// rule (custom rules: countries and addresses, the allowed addresses left out), one rule that lets allowed addresses past
/// the rate limit (a skip of the rate limiting phase, the only way every plan has), one rate limiting rule per rate limit
/// (apps with the same numbers share one, so a visitor's requests to either count together), and one configuration rule
/// that sets the security level to under attack. A rule that would be longer than Cloudflare takes (4,096 characters) is
/// split. Rules this Gitberth didn't make are never changed: its own are the ones whose description starts with its marker
/// (<see cref="FirewallMarker"/>: "Gitberth 3fa94c21: ", its install ID's first eight digits).
/// </summary>
public static class FirewallPlan
{
    /// <summary>How rules from before Gitberth put its ID in them start (and the plain marker's rules in tests).</summary>
    public const string Marker = "Gitberth: ";

    /// <summary>The longest expression Cloudflare takes.</summary>
    public const int MaxExpression = 4096;

    public const string BlockRule = Marker + "blocked countries and addresses";
    public const string SkipRule = Marker + "allowed addresses skip the rate limit";
    public const string UnderAttackRule = Marker + "under attack";

    /// <summary>Whether a rule is a plain one's (from before IDs), by its description.</summary>
    public static bool Ours(string? description) => FirewallMarker.Plain.Ours(description);

    /// <summary>What each of Cloudflare's plans allows (its docs, December 2026); null for a plan Gitberth doesn't know, which only Cloudflare checks.</summary>
    public static PlanLimits? Limits(string? plan) => plan switch
    {
        "free" => new("Free", 5, 1, 10, 10, 10, RateLimitByHost: false),
        "pro" => new("Pro", 20, 2, 25, 60, 3600, RateLimitByHost: true),
        "business" => new("Business", 100, 5, 50, 600, 86400, RateLimitByHost: true),
        "enterprise" => new("Enterprise", 1000, 100, 300, 3600, 86400, RateLimitByHost: true),
        _ => null,
    };

    /// <summary>The description of a rate limiting rule: its numbers, so the dashboard says what it does.</summary>
    public static string RateLimitRule(FirewallRateLimit limit) => $"{Marker}rate limit, {FirewallRules.Words(limit)}";

    // ---- Expressions ----

    /// <summary>A string as the rules language writes it: in double quotes, with \ and " escaped.</summary>
    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public static string HostSet(IEnumerable<string> hosts) => "http.host in {" + string.Join(' ', hosts.Select(h => Quote(h.ToLowerInvariant()))) + "}";

    public static string AddressSet(IEnumerable<string> addresses) => "ip.src in {" + string.Join(' ', addresses) + "}";

    public static string CountrySet(IEnumerable<string> countries) => "ip.src.country in {" + string.Join(' ', countries.Select(Quote)) + "}";

    /// <summary>An app's part of the block rule: its hosts, and its countries or addresses, but never its allowed addresses.</summary>
    public static string BlockClause(FirewallApp app)
    {
        var what = new List<string>();
        if (app.Rules.BlockCountries.Count > 0) what.Add(CountrySet(app.Rules.BlockCountries));
        if (app.Rules.BlockAddresses.Count > 0) what.Add(AddressSet(app.Rules.BlockAddresses));
        var clause = $"{HostSet(app.Hosts)} and {(what.Count == 1 ? what[0] : "(" + string.Join(" or ", what) + ")")}";
        if (app.Rules.AllowAddresses.Count > 0) clause += $" and not {AddressSet(app.Rules.AllowAddresses)}";
        return "(" + clause + ")";
    }

    /// <summary>An app's part of the rule that lets its allowed addresses past the rate limit.</summary>
    public static string SkipClause(FirewallApp app) => $"({HostSet(app.Hosts)} and {AddressSet(app.Rules.AllowAddresses)})";

    /// <summary>An app's part of the under attack rule: its hosts, its allowed addresses left out.</summary>
    public static string UnderAttackClause(FirewallApp app) =>
        app.Rules.AllowAddresses.Count > 0 ? $"({HostSet(app.Hosts)} and not {AddressSet(app.Rules.AllowAddresses)})" : $"({HostSet(app.Hosts)})";

    /// <summary>
    /// Clauses joined with "or" into as few expressions as fit in Cloudflare's longest; a clause too long on its own is
    /// left out (<paramref name="tooLong"/>).
    /// </summary>
    internal static List<(string Expression, List<FirewallApp> Apps)> Pack(IEnumerable<(FirewallApp App, string Clause)> clauses, List<FirewallApp> tooLong)
    {
        var packed = new List<(string Expression, List<FirewallApp> Apps)>();
        var expression = "";
        var apps = new List<FirewallApp>();
        foreach (var (app, clause) in clauses)
        {
            if (clause.Length > MaxExpression)
            {
                tooLong.Add(app);
                continue;
            }
            if (expression.Length > 0 && expression.Length + 4 + clause.Length > MaxExpression)
            {
                packed.Add((expression, apps));
                (expression, apps) = ("", []);
            }
            expression = expression.Length == 0 ? clause : expression + " or " + clause;
            apps.Add(app);
        }
        if (expression.Length > 0) packed.Add((expression, apps));
        return packed;
    }

    private static string Numbered(string description, int n) => n == 0 ? description : $"{description} ({n + 1})";

    private static string Names(IEnumerable<FirewallApp> apps)
    {
        var names = apps.Select(a => a.Name).Distinct().ToList();
        return names.Count switch
        {
            0 => "",
            1 => names[0],
            _ => string.Join(", ", names[..^1]) + " and " + names[^1],
        };
    }

    // A rule as planned: its description, its expression, the apps it's for, and what it does (its kind, and a rate limit's numbers).
    private sealed record Planned(string Description, string Expression, List<FirewallApp> Apps, string Kind, FirewallRateLimit? Limit = null);

    /// <summary>
    /// The rules Gitberth wants in a zone, from its apps there, and what of their rules can't be applied (the plan's limits,
    /// the room the zone's other rules leave, an app's rule too long).
    /// </summary>
    /// <param name="plan">The zone's plan as Cloudflare names it (free, pro, business, enterprise); null when it didn't say.</param>
    /// <param name="current">The zone's rules now, by phase; the rules that aren't Gitberth's take room the plan allows.</param>
    /// <param name="marker">How this Gitberth's rules are named (its ID); the plain marker when none is given (tests).</param>
    public static (List<WantedRule> Wanted, List<FirewallNote> Notes) Plan(string zone, string? plan, IReadOnlyList<FirewallApp> apps,
        IReadOnlyDictionary<string, ZoneRules> current, FirewallMarker? marker = null)
    {
        var mark = marker ?? FirewallMarker.Plain;
        var notes = new List<FirewallNote>();
        var limits = Limits(plan);
        // Each app's rules checked first, as read back (a backup made elsewhere, or edited): what Cloudflare's rules can't take is
        // left out, and said.
        var sorted = apps.Select(a => Check(zone, a, notes)).Where(a => a.Hosts.Count > 0).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id).ToList();
        int Others(string phase) => current.TryGetValue(phase, out var r) ? r.Rules.Count(x => !mark.Ours(x.Description)) : 0;

        void Problem(string text, IEnumerable<FirewallApp> about) => notes.Add(new FirewallNote(zone, text, true, about.Select(a => a.Id).Distinct().ToList()));

        // Keeps the rules that fit in the room the phase leaves Gitberth (what the plan allows, less the zone's other rules
        // there); the apps of the others are told.
        List<Planned> Fit(string phase, int allowed, List<Planned> rules)
        {
            if (limits is null) return rules;
            var others = Others(phase);
            var room = Math.Max(0, allowed - others);
            if (rules.Count <= room) return rules;
            var left = rules.Skip(room).ToList();
            var parts = left.GroupBy(r => r.Kind).Select(g => g.Key switch
            {
                "block" => (Text: $"the blocked countries and addresses of {Names(g.SelectMany(r => r.Apps))}", Plural: true),
                "skip" => (Text: $"letting the allowed addresses of {Names(g.SelectMany(r => r.Apps))} past the rate limit", Plural: false),
                "rate" => (Text: $"the rate limit of {Names(g.SelectMany(r => r.Apps))}", Plural: false),
                _ => (Text: $"under attack for {Names(g.SelectMany(r => r.Apps))}", Plural: false),
            }).ToList();
            var each = allowed == 1 ? "1 rule" : $"{allowed} rules";
            var taken = others == 0 ? "" : $", and {others} {(others == 1 ? "is" : "are")} taken by rules Gitberth didn't make";
            Problem($"Cloudflare's {limits.Name} plan allows {each} in {zone}'s {FirewallPhases.Name(phase)}{taken}, so {string.Join(" and ", parts.Select(p => p.Text))} "
                + $"{(parts.Count == 1 && !parts[0].Plural ? "isn't" : "aren't")} applied there. Remove a rule there in Cloudflare, or move to a bigger plan.", left.SelectMany(r => r.Apps));
            return rules.Take(room).ToList();
        }

        // ---- Rate limits: one rule per limit, the apps with the same numbers together ----
        var limited = new List<FirewallApp>();
        foreach (var app in sorted.Where(a => a.Rules.RateLimit is not null))
        {
            var limit = app.Rules.RateLimit!;
            if (limits is { RateLimitByHost: false })
                Problem($"{app.Name}'s rate limit isn't applied on {zone}: on Cloudflare's {limits.Name} plan a rate limiting rule can't name a domain, so it would count every name in the zone. Cloudflare's Pro plan and up can.", [app]);
            else if (limits is not null && limit.Period > limits.MaxPeriod)
                Problem($"{app.Name}'s rate limit counts requests over {FirewallRules.Seconds(limit.Period)}, and Cloudflare's {limits.Name} plan counts over {FirewallRules.Seconds(limits.MaxPeriod)} at most: it isn't applied on {zone}. Choose a shorter period.", [app]);
            else if (limits is not null && limit.Timeout > limits.MaxTimeout)
                Problem($"{app.Name}'s rate limit blocks for {FirewallRules.Seconds(limit.Timeout)}, and Cloudflare's {limits.Name} plan blocks for {FirewallRules.Seconds(limits.MaxTimeout)} at most: it isn't applied on {zone}. Choose a shorter block.", [app]);
            else limited.Add(app);
        }
        var rates = new List<Planned>();
        foreach (var group in limited.GroupBy(a => a.Rules.RateLimit!))
        {
            // Each rule names as many of the group's hosts as fit.
            var chunks = new List<List<(FirewallApp App, string Host)>>();
            foreach (var entry in group.SelectMany(a => a.Hosts.Select(h => (App: a, Host: h))))
            {
                if (chunks.Count == 0 || $"({HostSet(chunks[^1].Append(entry).Select(e => e.Host))})".Length > MaxExpression) chunks.Add([]);
                chunks[^1].Add(entry);
            }
            for (var n = 0; n < chunks.Count; n++)
                rates.Add(new Planned(Numbered(mark.RateLimit(group.Key), n), $"({HostSet(chunks[n].Select(e => e.Host))})", chunks[n].Select(e => e.App).Distinct().ToList(), "rate", group.Key));
        }
        rates = Fit(FirewallPhases.RateLimit, limits?.RateLimits ?? 0, rates);
        var applied = rates.SelectMany(r => r.Apps).Select(a => a.Id).ToHashSet();

        // ---- Custom rules: the blocks, then the allowed addresses past the rate limit ----
        var tooLong = new List<FirewallApp>();
        var custom = Pack(sorted.Where(a => a.Rules.Blocks).Select(a => (a, BlockClause(a))), tooLong)
            .Select((b, n) => new Planned(Numbered(mark.Block, n), b.Expression, b.Apps, "block")).ToList();
        foreach (var app in tooLong)
            Problem($"{app.Name}'s blocked countries and addresses don't fit in one Cloudflare rule ({MaxExpression:N0} characters at most), so they aren't applied on {zone}. Use ranges for addresses next to each other.", [app]);
        tooLong.Clear();
        custom.AddRange(Pack(sorted.Where(a => applied.Contains(a.Id) && a.Rules.AllowAddresses.Count > 0).Select(a => (a, SkipClause(a))), tooLong)
            .Select((s, n) => new Planned(Numbered(mark.Skip, n), s.Expression, s.Apps, "skip")));
        foreach (var app in tooLong)
            Problem($"{app.Name}'s allowed addresses don't fit in one Cloudflare rule ({MaxExpression:N0} characters at most), so its rate limit counts them too on {zone}.", [app]);
        tooLong.Clear();
        custom = Fit(FirewallPhases.Custom, limits?.Custom ?? 0, custom);

        // ---- Configuration rules: under attack ----
        var config = Pack(sorted.Where(a => a.Rules.UnderAttack).Select(a => (a, UnderAttackClause(a))), tooLong)
            .Select((r, n) => new Planned(Numbered(mark.UnderAttack, n), r.Expression, r.Apps, "attack")).ToList();
        foreach (var app in tooLong)
            Problem($"{app.Name}'s domains and allowed addresses don't fit in one Cloudflare rule ({MaxExpression:N0} characters at most), so under attack isn't on for them on {zone}.", [app]);
        config = Fit(FirewallPhases.Config, limits?.Config ?? 0, config);

        var wanted = new List<WantedRule>();
        foreach (var rule in custom)
        {
            var body = new JsonObject { ["description"] = rule.Description, ["expression"] = rule.Expression, ["action"] = rule.Kind == "block" ? "block" : "skip", ["enabled"] = true };
            if (rule.Kind == "skip") body["action_parameters"] = new JsonObject { ["phases"] = new JsonArray("http_ratelimit") };
            wanted.Add(new WantedRule(FirewallPhases.Custom, rule.Description, body));
        }
        foreach (var rule in rates)
        {
            wanted.Add(new WantedRule(FirewallPhases.RateLimit, rule.Description, new JsonObject
            {
                ["description"] = rule.Description,
                ["expression"] = rule.Expression,
                ["action"] = "block",
                ["ratelimit"] = new JsonObject
                {
                    ["characteristics"] = new JsonArray("cf.colo.id", "ip.src"),
                    ["period"] = rule.Limit!.Period,
                    ["requests_per_period"] = rule.Limit.Requests,
                    ["mitigation_timeout"] = rule.Limit.Timeout,
                },
                ["enabled"] = true,
            }));
        }
        foreach (var rule in config)
        {
            wanted.Add(new WantedRule(FirewallPhases.Config, rule.Description, new JsonObject
            {
                ["description"] = rule.Description,
                ["expression"] = rule.Expression,
                ["action"] = "set_config",
                ["action_parameters"] = new JsonObject { ["security_level"] = "under_attack" },
                ["enabled"] = true,
            }));
        }
        return (wanted, notes);
    }

    // An app's rules as Cloudflare's rules can take them (FirewallRules.Checked), with a note for what was left out.
    private static FirewallApp Check(string zone, FirewallApp app, List<FirewallNote> notes)
    {
        var (rules, leftOut) = app.Rules.Checked();
        if (leftOut.Count > 0)
            notes.Add(new FirewallNote(zone, $"{app.Name}'s firewall has what Cloudflare's rules can't take, so it's left out on {zone}: {string.Join("; ", leftOut)}. Save its firewall again to put it right.",
                true, [app.Id]));
        return app with { Rules = rules };
    }

    /// <summary>
    /// The changes that make a zone's rules of Gitberth's what's wanted, phase by phase: removals first (they free room the
    /// plan counts), then changes, then additions. A rule matches by its description; one that's the same as wanted (its
    /// action, expression, being on, and what Gitberth sets of its parameters) isn't touched. Rules Gitberth didn't make
    /// are never in it.
    /// </summary>
    public static List<FirewallOp> Diff(IReadOnlyDictionary<string, ZoneRules> current, IReadOnlyList<WantedRule> wanted, FirewallMarker? marker = null)
    {
        var mark = marker ?? FirewallMarker.Plain;
        var ops = new List<FirewallOp>();
        foreach (var phase in FirewallPhases.All)
        {
            var ours = current.TryGetValue(phase, out var rules) ? rules.Rules.Where(r => mark.Ours(r.Description)).ToList() : [];
            var here = wanted.Where(w => w.Phase == phase).ToList();
            var kept = new Dictionary<string, ZoneRule>(StringComparer.Ordinal);
            foreach (var rule in ours)
            {
                if (here.Any(w => w.Description == rule.Description) && kept.TryAdd(rule.Description!, rule)) continue;
                ops.Add(new FirewallOp(phase, FirewallOpKind.Remove, rule.Id, rule.Description!, null));
            }
            foreach (var want in here)
            {
                if (!kept.TryGetValue(want.Description, out var have)) ops.Add(new FirewallOp(phase, FirewallOpKind.Add, null, want.Description, want.Body));
                else if (!Same(have.Body, want.Body)) ops.Add(new FirewallOp(phase, FirewallOpKind.Update, have.Id, want.Description, want.Body));
            }
        }
        // Removals first across every phase, then changes, then additions.
        return ops.OrderBy(o => o.Kind switch { FirewallOpKind.Remove => 0, FirewallOpKind.Update => 1, _ => 2 }).ToList();
    }

    /// <summary>Whether a rule as Cloudflare has it is the one wanted: its action, expression, being on, and every parameter Gitberth sets.</summary>
    public static bool Same(JsonObject have, JsonObject want)
    {
        static string? S(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (S(have, "action") != S(want, "action") || S(have, "expression") != S(want, "expression")) return false;
        if (have["enabled"] is JsonValue e && e.TryGetValue<bool>(out var on) && !on) return false;
        foreach (var part in new[] { "action_parameters", "ratelimit" })
        {
            if (want[part] is not JsonObject wanted) continue;
            if (have[part] is not JsonObject has) return false;
            foreach (var (key, value) in wanted)
                if (!JsonNode.DeepEquals(value, has[key])) return false;
        }
        return true;
    }
}
