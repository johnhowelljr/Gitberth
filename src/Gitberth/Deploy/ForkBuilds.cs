namespace Gitberth.Deploy;

/// <summary>
/// What a pull request from a fork's build may not do (the security review of 2026-12-17). It never runs a BuildKit
/// frontend of its own (a # syntax= line, or a BUILDKIT_SYNTAX build arg): one ignores --pull, reads any image this host
/// has (production's builds among them) and names any cache mount. And it never ADDs from a URL or a git repo: Docker's
/// daemon fetches those itself, from the host's own network, where 127.0.0.1 and every Docker network's services answer.
/// </summary>
public static class ForkBuilds
{
    /// <summary>The official Dockerfile frontend, pinned by its digest: every fork's build runs it, whatever its file says.</summary>
    public const string Frontend = "docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183";

    /// <summary>The build arg that has a build run <see cref="Frontend"/>, ahead of a # syntax= line: given after the file's own.</summary>
    public static readonly IReadOnlyList<string> FrontendArgs = ["--build-arg", "BUILDKIT_SYNTAX=" + Frontend];

    /// <summary>The first ADD of a Dockerfile that fetches from the network (a URL, a git repo), one line as written; null for none.</summary>
    public static string? Fetch(string dockerfile)
    {
        var lines = dockerfile.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        // The escape directive, among the parser directives at the top, changes what continues a line (\ or `).
        var escape = '\\';
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (!t.StartsWith('#')) break;
            var directive = t[1..].Trim();
            if (directive.StartsWith("escape", StringComparison.OrdinalIgnoreCase) && directive.IndexOf('=') is var eq and > 0
                && directive[(eq + 1)..].Trim() is { Length: > 0 } value && directive[..eq].Trim().Equals("escape", StringComparison.OrdinalIgnoreCase))
                escape = value[0];
            else if (!directive.Contains('=')) break;
        }
        var instruction = new System.Text.StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (instruction.Length == 0 && (line.TrimStart().StartsWith('#') || line.Length == 0)) continue;
            var continues = line.EndsWith(escape);
            instruction.Append(continues ? line[..^1] : line).Append(' ');
            if (continues) continue;
            var text = instruction.ToString().Trim();
            instruction.Clear();
            if (text.Length > 3 && text[..3].Equals("ADD", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(text[3])
                && (text.Contains("://", StringComparison.Ordinal) || text.Contains("git@", StringComparison.Ordinal)))
                return text.Length > 160 ? text[..160] + "…" : text;
        }
        return null;
    }

    /// <summary>Why a fork's build that ADDs from the network doesn't run.</summary>
    public static string FetchRefused(string what, string add) =>
        $"A pull request from a fork doesn't fetch from the network in its build: {what} has {add}. Download it in a RUN step instead, which runs off the host's network.";
}
