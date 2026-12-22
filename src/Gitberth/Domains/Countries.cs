using System.Globalization;

namespace Gitberth.Domains;

/// <summary>
/// The countries Cloudflare tells apart by a visitor's address (its ip.src.country, CF-IPCountry): every ISO 3166-1
/// alpha-2 code, plus XK (Kosovo), T1 (Tor) and XX (unknown), with their names in English, for the firewall's countries.
/// </summary>
public static class Countries
{
    private const string IsoCodes =
        "AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ CA CC " +
        "CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR GA GB GD " +
        "GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP KE KG KH " +
        "KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW " +
        "MX MY MZ NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY QA RE RO RS RU RW SA SB SC " +
        "SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ UA UG UM US UY " +
        "UZ VA VC VE VG VI VN VU WF WS YE YT ZA ZM ZW XK T1 XX";

    /// <summary>Every code, with its name, sorted by name (Tor and Unknown with the rest).</summary>
    public static IReadOnlyList<(string Code, string Name)> All { get; } = IsoCodes.Split(' ')
        .Select(code => (code, Name(code)))
        .OrderBy(c => c.Item2, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static readonly HashSet<string> Known = new(IsoCodes.Split(' '), StringComparer.Ordinal);

    /// <summary>Whether Cloudflare can name a visitor's country by this code (upper case).</summary>
    public static bool IsKnown(string code) => Known.Contains(code);

    /// <summary>A country's name in English from its code; T1 is Tor and XX unknown, as Cloudflare uses them.</summary>
    public static string Name(string code)
    {
        switch (code)
        {
            case "T1": return "Tor";
            case "XX": return "Unknown";
            case "XK": return "Kosovo";
        }
        try
        {
            var name = new RegionInfo(code).EnglishName;
            return string.IsNullOrWhiteSpace(name) || name == code ? code : name;
        }
        catch (ArgumentException)
        {
            return code;
        }
    }

    /// <summary>"France (FR)": how the firewall names a country.</summary>
    public static string Label(string code) => Name(code) is var name && name != code ? $"{name} ({code})" : code;

    /// <summary>
    /// The countries a search finds: by code (an exact one first), then names that start with the text, then names that
    /// hold it, each in name order.
    /// </summary>
    public static IReadOnlyList<(string Code, string Name)> Find(string? text, int max = 8)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return [];
        return All
            .Select(c => (Country: c, Rank: string.Equals(c.Code, q, StringComparison.OrdinalIgnoreCase) ? 0
                : c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
                : c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2 : 3))
            .Where(x => x.Rank < 3)
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Country.Name, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(x => x.Country)
            .ToList();
    }
}
