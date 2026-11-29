using System.Text;

namespace Gitberth.Logs;

/// <summary>One thing to find: a word, a "quoted phrase", or a word's start (word*).</summary>
public sealed record SearchTerm(string Text, bool Phrase, bool Prefix);

/// <summary>
/// The History's search box, read the way a search engine reads one: words, every one of which a line must have, and
/// "quoted phrases", whose words must come together in that order. A word ending in * matches any word it starts. Case
/// and accents don't count; punctuation separates words. Turned into SQLite's FTS5 query language with every term quoted,
/// so nothing typed is ever read as that language's own syntax (AND, OR, NOT, NEAR, column filters).
/// </summary>
public static class LogSearch
{
    /// <summary>Most terms a search keeps: the rest is left out.</summary>
    public const int MaxTerms = 12;

    public static IReadOnlyList<SearchTerm> Terms(string? text)
    {
        var terms = new List<SearchTerm>();
        if (string.IsNullOrWhiteSpace(text)) return terms;
        var s = text.Trim();
        var i = 0;
        while (i < s.Length && terms.Count < MaxTerms)
        {
            if (char.IsWhiteSpace(s[i]))
            {
                i++;
                continue;
            }
            if (s[i] == '"')
            {
                var end = s.IndexOf('"', i + 1);
                var phrase = end < 0 ? s[(i + 1)..] : s[(i + 1)..end];
                i = end < 0 ? s.Length : end + 1;
                if (HasWord(phrase)) terms.Add(new SearchTerm(phrase.Trim(), true, false));
                continue;
            }
            var start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '"') i++;
            var word = s[start..i];
            var prefix = word.EndsWith('*') && word.Length > 1;
            if (prefix) word = word.TrimEnd('*');
            if (HasWord(word)) terms.Add(new SearchTerm(word, false, prefix));
        }
        return terms;
    }

    /// <summary>The FTS5 query for the terms, each quoted: "error" "connection refused" "db"*; null when there's none.</summary>
    public static string? Match(IReadOnlyList<SearchTerm> terms)
    {
        if (terms.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var t in terms)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append('"').Append(t.Text.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            if (t.Prefix) sb.Append('*');
        }
        return sb.ToString();
    }

    public static string? Match(string? text) => Match(Terms(text));

    // A term with nothing but punctuation finds nothing (punctuation only separates words): it's left out.
    private static bool HasWord(string text) => text.Any(char.IsLetterOrDigit);

    /// <summary>
    /// The parts of a line, each with whether it's one of the terms as typed (case and accents aside), for the History to
    /// mark: the words a search found.
    /// </summary>
    public static IReadOnlyList<(string Text, bool Hit)> Marks(string line, IReadOnlyList<SearchTerm> terms)
    {
        if (terms.Count == 0 || line.Length == 0) return [(line, false)];
        var hits = new bool[line.Length];
        var any = false;
        foreach (var t in terms)
        {
            var at = 0;
            while (at < line.Length)
            {
                var found = line.IndexOf(t.Text, at, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                for (var k = found; k < found + t.Text.Length; k++) hits[k] = true;
                any = true;
                at = found + Math.Max(1, t.Text.Length);
            }
        }
        if (!any) return [(line, false)];
        var parts = new List<(string, bool)>();
        var from = 0;
        for (var k = 1; k <= line.Length; k++)
            if (k == line.Length || hits[k] != hits[from])
            {
                parts.Add((line[from..k], hits[from]));
                from = k;
            }
        return parts;
    }
}
