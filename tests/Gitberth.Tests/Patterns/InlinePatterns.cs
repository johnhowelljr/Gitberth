using System.Text;
using System.Text.RegularExpressions;

namespace Gitberth.Tests.Patterns;

/// <summary>
/// The regular expressions a source file builds in place, without the generator: <c>Regex.Match(text, "...")</c>,
/// <c>new Regex("...")</c>, <c>Regex x = new("...")</c>. Each with its pattern's argument as written, and whether that's
/// fixed text (a string literal, or an interpolated one with no <c>Regex.Escape</c> in it) or made at run time.
/// </summary>
public static class InlinePatterns
{
    public sealed record Site(string File, int Line, string Argument, bool Fixed);

    // A call whose pattern is its second argument (Regex.Match(input, pattern)), or a construction whose pattern is its first.
    private static readonly Regex Start = new(
        @"(?:\bRegex\.(?<static>IsMatch|Match|Matches|Replace|Split|Count|EnumerateMatches|EnumerateSplits)" +
        @"|\bnew\s+(?:System\.Text\.RegularExpressions\.)?Regex|\bRegex\??\s+\w+\s*=\s*new)\s*\(");

    public static IEnumerable<Site> In(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal)
                || !(rel.EndsWith(".cs", StringComparison.Ordinal) || rel.EndsWith(".razor", StringComparison.Ordinal)))
                continue;
            foreach (var site in Find(File.ReadAllText(path), rel))
                yield return site;
        }
    }

    public static IEnumerable<Site> Find(string text, string file)
    {
        foreach (Match m in Start.Matches(text))
        {
            var args = Arguments(text, m.Index + m.Length);
            var which = m.Groups["static"].Success ? 1 : 0;
            if (args.Count <= which)
                continue;
            var arg = args[which].Trim();
            var line = 1 + text.AsSpan(0, m.Index).Count('\n');
            yield return new Site(file, line, arg, IsFixed(arg));
        }
    }

    /// <summary>The arguments of the call whose '(' is just before <paramref name="at"/>, split at its own commas.</summary>
    private static List<string> Arguments(string text, int at)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var i = at;
        while (i < text.Length)
        {
            var c = text[i];
            if (StringAt(text, i) is { } end)
            {
                current.Append(text, i, end - i);
                i = end;
                continue;
            }
            if (c is '(' or '[' or '{')
                depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                {
                    args.Add(current.ToString());
                    return args;
                }
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                args.Add(current.ToString());
                current.Clear();
                i++;
                continue;
            }
            current.Append(c);
            i++;
        }
        return args;
    }

    /// <summary>When a string or char literal starts at <paramref name="i"/>: the index just past its end.</summary>
    private static int? StringAt(string text, int i)
    {
        var prefix = 0;
        bool verbatim = false, interpolated = false;
        while (i + prefix < text.Length && text[i + prefix] is '@' or '$' && prefix < 2)
        {
            verbatim |= text[i + prefix] == '@';
            interpolated |= text[i + prefix] == '$';
            prefix++;
        }
        if (i + prefix >= text.Length)
            return null;
        if (prefix == 0 && text[i] == '\'')
        {
            var j = i + 1;
            while (j < text.Length && text[j] != '\'')
                j += text[j] == '\\' ? 2 : 1;
            return Math.Min(j + 1, text.Length);
        }
        if (text[i + prefix] != '"')
            return null;
        if (text.AsSpan(i + prefix).StartsWith("\"\"\""))
        {
            var close = text.IndexOf("\"\"\"", i + prefix + 3, StringComparison.Ordinal);
            return close < 0 ? text.Length : close + 3;
        }
        var k = i + prefix + 1;
        while (k < text.Length)
        {
            var c = text[k];
            if (!verbatim && c == '\\')
            {
                k += 2;
                continue;
            }
            if (c == '"')
            {
                if (verbatim && k + 1 < text.Length && text[k + 1] == '"')
                {
                    k += 2;
                    continue;
                }
                return k + 1;
            }
            if (interpolated && c == '{')
            {
                if (k + 1 < text.Length && text[k + 1] == '{')
                {
                    k += 2;
                    continue;
                }
                // A hole: code, perhaps with strings of its own, to its closing brace.
                var depth = 0;
                k++;
                while (k < text.Length)
                {
                    if (StringAt(text, k) is { } end)
                    {
                        k = end;
                        continue;
                    }
                    if (text[k] == '{')
                        depth++;
                    else if (text[k] == '}' && depth-- == 0)
                        break;
                    k++;
                }
            }
            k++;
        }
        return text.Length;
    }

    /// <summary>A pattern argument that's one string literal, with nothing from the run in it.</summary>
    public static bool IsFixed(string arg)
    {
        if (StringAt(arg, 0) is not { } end || end != arg.Length)
            return false;
        var interpolated = arg.TrimStart('@').StartsWith('$');
        return !interpolated || !arg.Contains("Regex.Escape(", StringComparison.Ordinal);
    }
}
