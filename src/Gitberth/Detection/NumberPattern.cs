using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>
/// Regexes that compare a value with a number, for vercel.json's gt, gte, lt and lte (and eq given as a number): nginx
/// compares nothing but text, so the comparison is written out as the numbers it takes. A value is compared when it's a
/// plain decimal number: an optional sign, then digits with an optional fraction, or a fraction alone (3, -1.5, +2, 007,
/// .5, 5.). Anything else (1e3, 0x10, a space, an empty value) never matches.
/// </summary>
internal static partial class NumberPattern
{
    /// <summary>The comparisons, as vercel.json names them.</summary>
    public static readonly string[] Operators = ["eq", "gt", "gte", "lt", "lte"];

    /// <summary>
    /// The regex, without anchors, of the plain numbers x for which "x <paramref name="op"/> <paramref name="c"/>" holds
    /// (op: eq, gt, gte, lt or lte).
    /// </summary>
    public static string Compare(string op, decimal c)
    {
        var (a, b) = Digits(Math.Abs(c));
        var zero = a == "0" && b.Length == 0;
        // A number written with a sign: + or none for one that's 0 or more, - for one that's 0 or less (-0 is 0).
        string? Plus(string? magnitude) => magnitude is null ? null : @"\+?(?:" + magnitude + ")";
        string? Minus(string? magnitude) => magnitude is null ? null : "-(?:" + magnitude + ")";
        var any = Magnitude(Any, Any);
        var none = Magnitude(Equal("0"), FractionEqual(""));
        string?[] alternatives = c >= 0
            ? op switch
            {
                "gt" => [Plus(Over(a, b, orEqual: false))],
                "gte" => [Plus(Over(a, b, orEqual: true)), zero ? Minus(none) : null],
                "lt" => [Plus(Under(a, b, orEqual: false)), zero ? Minus(Over("0", "", orEqual: false)) : Minus(any)],
                "lte" => [Plus(Under(a, b, orEqual: true)), Minus(any)],
                _ => [Plus(Same(a, b)), zero ? Minus(none) : null],
            }
            : op switch
            {
                "gt" => [Plus(any), Minus(Under(a, b, orEqual: false))],
                "gte" => [Plus(any), Minus(Under(a, b, orEqual: true))],
                "lt" => [Minus(Over(a, b, orEqual: false))],
                "lte" => [Minus(Over(a, b, orEqual: true))],
                _ => [Minus(Same(a, b))],
            };
        var taken = alternatives.OfType<string>().ToList();
        return taken.Count == 0 ? "(?!)" : string.Join('|', taken);
    }

    /// <summary>A number's digits: before the point without leading zeros ("0" for none), after it without trailing ones.</summary>
    private static (string Int, string Fraction) Digits(decimal m)
    {
        var text = m.ToString("0.############################", CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.');
        return dot < 0 ? (text, "") : (text[..dot], text[(dot + 1)..]);
    }

    // ---- a number without its sign: digits (a), digits.digits, digits. or .digits ----

    private const string Any = @"\d*";

    // The magnitudes over a.b, at least, or past it.
    private static string? Over(string a, string b, bool orEqual) =>
        Union(Magnitude(Greater(a), Any), Magnitude(Equal(a), orEqual ? Union(FractionGreater(b), FractionEqual(b)) : FractionGreater(b)));

    // The magnitudes under a.b, or up to it.
    private static string? Under(string a, string b, bool orEqual) =>
        Union(Magnitude(Less(a), Any), Magnitude(Equal(a), orEqual ? Union(FractionLess(b), FractionEqual(b)) : FractionLess(b)));

    private static string? Same(string a, string b) => Magnitude(Equal(a), FractionEqual(b));

    /// <summary>
    /// The magnitudes whose digits before the point match <paramref name="whole"/> and after it <paramref name="fraction"/>,
    /// in each way a number is written: digits alone, digits and a point (with digits after it or none), or a point and
    /// digits (the whole part is 0 then).
    /// </summary>
    private static string? Magnitude(string? whole, string? fraction)
    {
        if (whole is null || fraction is null) return null;
        var forms = new List<string>();
        if (Empty(fraction)) forms.Add($@"(?=\d)(?:{whole})");
        forms.Add($@"(?=\d)(?:{whole})\.(?:{fraction})");
        if (Empty(whole)) forms.Add($@"\.(?=\d)(?:{fraction})");
        return string.Join('|', forms);
    }

    private static bool Empty(string pattern) => Regex.IsMatch("", "^(?:" + pattern + ")$");

    private static string? Union(string? x, string? y) => x is null ? y : y is null ? x : x + "|" + y;

    // ---- the digits before the point (leading zeros allowed), against a (no leading zeros, "0" for none) ----

    private static string Equal(string a) => a == "0" ? "0*" : "0*" + a;

    private static string Greater(string a)
    {
        var n = a.Length;
        var alternatives = new List<string> { $@"[1-9]\d{{{n},}}" };
        for (var k = 0; k < n; k++)
            if (a[k] < '9') alternatives.Add(a[..k] + Range((char)(a[k] + 1), '9') + Repeat(n - k - 1));
        return "0*(?:" + string.Join('|', alternatives) + ")";
    }

    private static string? Less(string a)
    {
        if (a == "0") return null;
        var n = a.Length;
        // Fewer digits (none is 0), then as many but smaller at the first digit that differs.
        var alternatives = new List<string> { n == 1 ? "" : $@"(?:[1-9]\d{{0,{n - 2}}})?" };
        for (var k = 0; k < n; k++)
        {
            var low = k == 0 ? '1' : '0';
            if (a[k] > low) alternatives.Add(a[..k] + Range(low, (char)(a[k] - 1)) + Repeat(n - k - 1));
        }
        return "0*(?:" + string.Join('|', alternatives) + ")";
    }

    // ---- the digits after the point (trailing zeros allowed, none at all too), against b (no trailing zeros) ----

    private static string FractionEqual(string b) => b + "0*";

    private static string FractionGreater(string b)
    {
        var alternatives = new List<string>();
        for (var k = 0; k < b.Length; k++)
            if (b[k] < '9') alternatives.Add(b[..k] + Range((char)(b[k] + 1), '9') + @"\d*");
        alternatives.Add(b + @"0*[1-9]\d*");
        return string.Join('|', alternatives);
    }

    private static string? FractionLess(string b)
    {
        if (b.Length == 0) return null;
        var alternatives = new List<string>();
        // Stopping before b does (b's last digit isn't 0), or a smaller digit where they first differ.
        for (var k = 0; k < b.Length; k++)
            alternatives.Add(b[k] > '0' ? b[..k] + "(?:" + Range('0', (char)(b[k] - 1)) + @"\d*)?" : b[..k]);
        return string.Join('|', alternatives);
    }

    private static string Range(char from, char to) => from == to ? from.ToString() : $"[{from}-{to}]";

    private static string Repeat(int n) => n switch { 0 => "", 1 => @"\d", _ => $@"\d{{{n}}}" };

    /// <summary>A number in vercel.json (a JSON number, or text that's a plain number) as a decimal; null when it isn't one, or is too big.</summary>
    public static decimal? Parse(string text) =>
        PlainNumber().IsMatch(text) || JsonNumber().IsMatch(text)
            ? decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null
            : null;

    [GeneratedRegex(@"^[+-]?(?:\d+(?:\.\d*)?|\.\d+)$")]
    internal static partial Regex PlainNumber();

    [GeneratedRegex(@"^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$")]
    private static partial Regex JsonNumber();
}
