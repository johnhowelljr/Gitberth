namespace Gitberth.Tests.Patterns;

/// <summary>
/// src/Gitberth/Domains/Firewall.cs: an IPv4 address as the firewall takes it, four groups of one to three ASCII digits
/// (each then read as a number up to 255), before an optional /prefix is looked at.
/// </summary>
public sealed class FirewallPatterns : IPatternTable
{
    private const string Type = "Gitberth.Domains.FirewallRules";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "DottedQuad", "a8f46cd5")
            .Matches("203.0.113.7", ("0", "203.0.113.7"))
            .Matches("0.0.0.0", ("0", "0.0.0.0"))
            // Three digits a group: the number's size (999) is checked after it.
            .Matches("999.999.999.999", ("0", "999.999.999.999"))
            // Too few or too many groups, a group too long, empty or not digits.
            .Rejects("1.2.3")
            .Rejects("1.2.3.4.5")
            .Rejects("1")
            .Rejects("1234.0.0.1")
            .Rejects("1..2.3")
            .Rejects("0x7f.0.0.1")
            .Rejects("a.b.c.d")
            // Another script's digits, which \d would take and int.Parse refuses.
            .Rejects("\u0661.\u0662.\u0663.\u0664")
            .Rejects("1.2.3.\u0664")
            // Nothing before or after it: a prefix is cut off before, and a final newline isn't taken ($ would).
            .Rejects(" 1.2.3.4")
            .Rejects("1.2.3.4/24")
            .Rejects("1.2.3.4\n"),
    ];
}
