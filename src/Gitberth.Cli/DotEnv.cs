using System.Text;

namespace Gitberth.Cli;

/// <summary>One variable as it goes into a .env file; a null value is a secret one that wasn't pulled.</summary>
public sealed record EnvEntry(string Name, string? Value);

/// <summary>
/// A .env file (.env.local) as dotenv reads it, and with it Next.js, Vite, Node's --env-file and docker compose: one
/// NAME=value line per variable, sorted by name, each value quoted so it reads back as it is:
/// <list type="bullet">
/// <item>in single quotes, where nothing is special ('a "b" $c' is a "b" $c), when it has no single quote or line break;</item>
/// <item>else in double quotes, with a line break written \n (and \r), as Vercel's env pull writes it, and a double quote
/// as \" (dotenv itself keeps that backslash: a value with both kinds of quote is the one it can't read back exactly).</item>
/// </list>
/// A secret that wasn't pulled is a comment that says so, and a name dotenv can't read (anything but letters, digits, _, .
/// and -) is left out with a comment.
/// </summary>
public static class DotEnv
{
    public static string Write(IEnumerable<EnvEntry> entries, IEnumerable<string> header)
    {
        var text = new StringBuilder();
        foreach (var line in header) text.Append("# ").Append(line).Append('\n');
        foreach (var e in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (!ReadableName(e.Name))
            {
                text.Append("# ").Append(Sanitize(e.Name)).Append(" is left out: dotenv can't read a name like it.\n");
                continue;
            }
            if (e.Value is null)
            {
                text.Append("# ").Append(e.Name).Append(" is secret: an Admin token pulls its value.\n");
                continue;
            }
            text.Append(e.Name).Append('=').Append(Quote(e.Value)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The value, quoted so dotenv reads it back as it is.</summary>
    public static string Quote(string value)
    {
        if (!value.Contains('\'') && !value.Contains('\n') && !value.Contains('\r')) return "'" + value + "'";
        var quoted = new StringBuilder("\"");
        foreach (var c in value)
            quoted.Append(c switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '"' => "\\\"",
                _ => c.ToString(),
            });
        return quoted.Append('"').ToString();
    }

    private static bool ReadableName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static string Sanitize(string name) => new(name.Select(c => char.IsControl(c) ? '?' : c).ToArray());
}
