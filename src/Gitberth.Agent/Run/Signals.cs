using System.Globalization;

namespace Gitberth.Agent;

/// <summary>Signals by name, as Docker reads an image's STOPSIGNAL: SIGTERM, TERM, 15, SIGRTMIN+3, RTMAX-1 (Linux's numbers).</summary>
internal static class Signals
{
    private static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HUP"] = 1, ["INT"] = 2, ["QUIT"] = 3, ["ILL"] = 4, ["TRAP"] = 5, ["ABRT"] = 6, ["IOT"] = 6, ["BUS"] = 7, ["FPE"] = 8,
        ["KILL"] = 9, ["USR1"] = 10, ["SEGV"] = 11, ["USR2"] = 12, ["PIPE"] = 13, ["ALRM"] = 14, ["TERM"] = 15, ["STKFLT"] = 16,
        ["CHLD"] = 17, ["CLD"] = 17, ["CONT"] = 18, ["STOP"] = 19, ["TSTP"] = 20, ["TTIN"] = 21, ["TTOU"] = 22, ["URG"] = 23,
        ["XCPU"] = 24, ["XFSZ"] = 25, ["VTALRM"] = 26, ["PROF"] = 27, ["WINCH"] = 28, ["IO"] = 29, ["POLL"] = 29, ["PWR"] = 30,
        ["SYS"] = 31,
    };

    // Docker's (moby/sys/signal): RTMIN is 34 and RTMAX 64 on Linux.
    private const int RtMin = 34, RtMax = 64;

    /// <summary>The signal's number; null when <paramref name="text"/> names none (empty or null too).</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number is > 0 and <= RtMax ? number : null;
        if (s.StartsWith("SIG", StringComparison.OrdinalIgnoreCase)) s = s[3..];
        if (Names.TryGetValue(s, out var known)) return known;
        foreach (var (name, at, sign) in new[] { ("RTMIN", RtMin, 1), ("RTMAX", RtMax, -1) })
        {
            if (!s.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = s[name.Length..];
            if (rest.Length == 0) return at;
            if (rest[0] != (sign > 0 ? '+' : '-') || !int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) return null;
            var signal = at + sign * offset;
            return signal is >= RtMin and <= RtMax ? signal : null;
        }
        return null;
    }
}
