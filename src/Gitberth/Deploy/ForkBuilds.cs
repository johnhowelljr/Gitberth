namespace Gitberth.Deploy;

/// <summary>
/// What a pull request from a fork's build may not do (the security review of 2026-12-17). It never runs a BuildKit
/// frontend of its own (a # syntax= line, or a BUILDKIT_SYNTAX build arg): one ignores --pull, reads any image this host
/// has (production's builds among them) and names any cache mount. And it never ADDs from a URL or a git repo: Docker's
/// daemon fetches those itself, from the host's own network, where 127.0.0.1 and every Docker network's services answer.
/// That holds for every Dockerfile it builds, as it's built: the repo's own, the one Gitberth makes from the repo's files,
/// and the app's custom one (the security review of phase A, 2026-12-20). The check reads every line, a heredoc's too, so a
/// line that only reads like such an ADD stops the build as well.
/// </summary>
public static partial class ForkBuilds
{
    /// <summary>The official Dockerfile frontend, pinned by its digest: every fork's build runs it, whatever its file says.</summary>
    public const string Frontend = "docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183";

    /// <summary>The build arg that has a build run <see cref="Frontend"/>, ahead of a # syntax= line: given after the file's own.</summary>
    public static readonly IReadOnlyList<string> FrontendArgs = ["--build-arg", "BUILDKIT_SYNTAX=" + Frontend];

    /// <summary>
    /// The first ADD of a Dockerfile that fetches from the network (a URL, a git repo), one instruction as BuildKit joins its
    /// lines; null for none. A source is refused when it has a variable in it ($: BuildKit puts ARG and ENV values in, a
    /// Compose service's build.args among them, before it decides what a source is), reads as an address once its quotes
    /// and escapes are gone ("://"), or names a repo as user@host:path; and an ADD with "://" anywhere in it is refused as
    /// well. An ONBUILD ADD too: a later stage built FROM its stage runs it. The file is read with either escape character
    /// and either reading of what follows one, so a line BuildKit reads otherwise (a parser directive it doesn't take) can't
    /// hide an ADD (the security review of 2026-12-21).
    /// </summary>
    public static string? Fetch(string dockerfile)
    {
        var lines = dockerfile.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF').Split('\n');
        foreach (var escape in (char[])['\\', '`'])
            foreach (var strict in (bool[])[true, false])
                if (FetchIn(lines, escape, strict) is { } add) return add.Length > 160 ? add[..160] + "…" : add;
        return null;
    }

    // One reading of the file: its instructions joined as BuildKit joins them (the next line's text right after the one
    // before, without the escape; comment and empty lines inside an instruction passed over). Strict: only spaces and tabs
    // may follow the escape, as BuildKit has it; else any white space.
    private static string? FetchIn(string[] lines, char escape, bool strict)
    {
        var instruction = new System.Text.StringBuilder();
        var open = false;
        foreach (var line in lines)
        {
            var start = line.TrimStart();
            if (start.Length == 0 || start[0] == '#') continue;
            var end = strict ? line.TrimEnd(' ', '\t') : line.TrimEnd();
            open = end.EndsWith(escape);
            instruction.Append(open ? end[..^1] : end);
            if (open) continue;
            var text = instruction.ToString().Trim();
            instruction.Clear();
            if (Fetches(text)) return text;
        }
        var last = instruction.ToString().Trim();
        return open && Fetches(last) ? last : null;
    }

    // Whether one instruction is an ADD (or ONBUILD ADD) that fetches from the network.
    private static bool Fetches(string text)
    {
        if (Word(text, "ONBUILD") is { } trigger) text = trigger.TrimStart();
        if (Word(text, "ADD") is not { } args) return false;
        if (text.Contains("://", StringComparison.Ordinal)) return true;
        // Its flags (--chown=…, --checksum=…) come first; the sources are every word after them but the last.
        var rest = AfterFlags(args);
        var words = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var sources = words.Length > 1 ? words[..^1].ToList() : words.ToList();
        if (rest.StartsWith('['))
        {
            // The JSON form: its strings as BuildKit reads them (\u0024 is a $, \/ a slash). One that doesn't read as
            // JSON here is refused: BuildKit's reader may take it.
            try
            {
                var items = System.Text.Json.JsonSerializer.Deserialize<string[]>(rest);
                if (items is null || items.Any(i => i is null)) return true;
                sources.AddRange(items.Length > 1 ? items[..^1] : items);
            }
            catch (System.Text.Json.JsonException)
            {
                return true;
            }
        }
        return sources.Any(s => s.Contains('$') || Unquoted(s).Contains("://", StringComparison.Ordinal) || ScpStyle().IsMatch(Unquoted(s)));
    }

    // The instruction's arguments when it's this one (the word, then white space); null otherwise.
    private static string? Word(string text, string word) =>
        text.Length > word.Length && text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(text[word.Length]) ? text[(word.Length + 1)..] : null;

    // A word without its quotes and escapes: what BuildKit's shell words leave of it, or more.
    private static string Unquoted(string word) => new(word.Where(c => c is not ('\'' or '"' or '\\' or '`')).ToArray());

    // What follows an instruction's flags (each a word that starts with --, as BuildKit reads them).
    private static string AfterFlags(string args)
    {
        var rest = args.TrimStart();
        while (rest.StartsWith("--", StringComparison.Ordinal))
        {
            var end = 0;
            while (end < rest.Length && !char.IsWhiteSpace(rest[end])) end++;
            rest = rest[end..].TrimStart();
        }
        return rest;
    }

    // A git repo as scp writes it: user@host:path (git@github.com:acme/app.git), which BuildKit fetches over SSH.
    [System.Text.RegularExpressions.GeneratedRegex(@"\A[^/@\s]+@[^/:\s]+:")]
    private static partial System.Text.RegularExpressions.Regex ScpStyle();

    /// <summary>Why a fork's build of a Dockerfile Gitberth couldn't read (a link, too big, not there) doesn't run.</summary>
    public static string Unread(string what) =>
        $"A pull request from a fork builds only what Gitberth checked: {what} can't be read (it isn't there, it's a link, or it's too big for a Dockerfile).";

    /// <summary>Why a fork's build that ADDs from the network doesn't run.</summary>
    public static string FetchRefused(string what, string add) =>
        $"A pull request from a fork doesn't fetch from the network in its build: {what} has {add}. Download it in a RUN step instead, which runs off the host's network.";
}
