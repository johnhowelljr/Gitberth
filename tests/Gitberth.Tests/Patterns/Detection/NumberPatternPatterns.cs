namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/NumberPattern.cs: the numbers vercel.json's gt, gte, lt and lte (and eq) compare with, as text or as JSON.</summary>
public sealed class NumberPatternPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.NumberPattern";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A plain decimal number, as a has value's text compares: a sign or none, then digits with a fraction or none, or a
        // fraction alone (3, -1.5, +2, 007, .5, 5.). Exponents, hex, spaces and an empty text aren't one.
        PatternCase.For(Type, "PlainNumber", "8f44402b")
            .Matches("3")
            .Matches("-1.5")
            .Matches("+2")
            .Matches("007")
            .Matches(".5")
            .Matches("5.")
            .Matches("-0")
            .Matches("+.25")
            .Matches("-.5")
            .Matches("0.000")
            .Matches("123456789012345678901234567890")
            .Rejects("1e3")
            .Rejects("0x10")
            .Rejects(" 5")
            .Rejects("5 ")
            .Rejects("1,5")
            .Rejects("100%")
            .Rejects(".5em")
            .Rejects("1.2.3")
            .Rejects("5.5.")
            .Rejects(".")
            .Rejects("-.")
            .Rejects("+")
            .Rejects("-")
            .Rejects("+-1")
            .Rejects("--1")
            .Rejects("five")
            .Rejects("")
            // $ lets one final newline through: a has value of "5\n" (written with the \n escape) is compared as 5, as
            // decimal.TryParse and JavaScript's Number read it.
            .Matches("5\n")
            .Rejects("5\n\n")
            // \d takes any Unicode digit: decimal.TryParse then refuses it, and the value isn't a number Gitberth compares.
            .Matches("٥"),

        // A JSON number's own text (gt: 1e3): no leading zeros or plus, an exponent allowed.
        PatternCase.For(Type, "JsonNumber", "7333271e")
            .Matches("0")
            .Matches("-0")
            .Matches("42")
            .Matches("-1.5")
            .Matches("10.0")
            .Matches("1e3")
            .Matches("1E+2")
            .Matches("2.5e-3")
            .Matches("-0.0e0")
            .Matches("907")
            .Rejects("01")
            .Rejects("-01")
            .Rejects("+1")
            .Rejects(".5")
            .Rejects("5.")
            .Rejects("1.e3")
            .Rejects("1e")
            .Rejects("1e+")
            .Rejects("123.456e+")
            .Rejects("1E3.5")
            .Rejects("1e2e3")
            .Rejects("--1")
            .Rejects("1x")
            .Rejects("0x10")
            .Rejects("Infinity")
            .Rejects("NaN")
            .Rejects("- 1")
            .Rejects("-")
            .Rejects("")
            // $ lets one final newline through; a JSON number's text never has one.
            .Matches("1e3\n")
            .Rejects("1e3\n\n"),
    ];
}
