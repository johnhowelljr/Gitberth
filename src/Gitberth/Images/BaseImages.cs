using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gitberth.Images;

/// <summary>
/// One base image a Git app's image was built from: a registry's tag in a FROM line of the Dockerfile its build used
/// (the repo's, the app's custom one, or Gitberth's own), or an image Railpack's plan starts from, with the digest the
/// build used. Kept with the app (<see cref="Data.AppDefinition.BaseImages"/>) and with the deploy that built it.
/// </summary>
/// <param name="Reference">The tag as ImageChecks keys it: docker.io/library/node:22-alpine.</param>
/// <param name="Digest">The digest the build used (sha256:…), as BuildKit resolved it; null when it didn't say, and then it isn't watched.</param>
/// <param name="Service">A Compose app's service it was built for; null for any other app.</param>
public sealed record BaseImage(string Reference, string? Digest, string? Service = null)
{
    /// <summary>The newest digest of it Gitberth told about (Tell me): each new build is told once.</summary>
    public string? Told { get; init; }

    /// <summary>The newest digest of it an automatic rebuild was queued for: each new build gets one automatic try.</summary>
    public string? Tried { get; init; }

    /// <summary>As people write it: node:22-alpine, ghcr.io/o/r:1.</summary>
    [JsonIgnore]
    public string Familiar => ImageReference.FamiliarOf(Reference);
}

/// <summary>What a Dockerfile's FROM lines start from: registry tags (canonical, each once, in order), and tags pinned to a digest.</summary>
/// <param name="Tags">What a new build of upstream changes: watched.</param>
/// <param name="Pinned">Pinned to a digest in the FROM line, as people write them: never updated, so never watched.</param>
public sealed record DockerfileBases(IReadOnlyList<string> Tags, IReadOnlyList<string> Pinned)
{
    public static readonly DockerfileBases None = new([], []);
}

/// <summary>
/// Base images: what a Dockerfile's FROM lines name (every stage; the ARGs declared before the first FROM filled in with
/// their defaults, which Gitberth never overrides there; <c>scratch</c> and earlier stages' names left out; a platform
/// flag skipped; heredocs and comments read past), the digests a build's output says it used, and their JSON.
/// </summary>
public static partial class BaseImages
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The most base images one app keeps (a Dockerfile of many stages, a Compose app of many services).</summary>
    public const int Most = 40;

    /// <summary>The base images a Dockerfile starts from; <see cref="DockerfileBases.None"/> for none, or for text that isn't one.</summary>
    /// <param name="buildArgs">The build args the build is given: one of an ARG declared before the first FROM wins over its default.</param>
    public static DockerfileBases FromDockerfile(string? text, IReadOnlyDictionary<string, string>? buildArgs = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return DockerfileBases.None;
        var escape = EscapeOf(text);
        // The ARGs before the first FROM: the only ones a FROM line can use. A name without a default is null.
        var args = new Dictionary<string, string?>(StringComparer.Ordinal);
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new List<string>();
        var pinned = new List<string>();
        var fromSeen = false;
        foreach (var instruction in Instructions(text, escape))
        {
            var (keyword, rest) = Split(instruction);
            if (keyword.Equals("ARG", StringComparison.OrdinalIgnoreCase))
            {
                if (fromSeen) continue;
                foreach (var (name, value) in ArgsOf(rest))
                    args[name] = buildArgs is not null && buildArgs.TryGetValue(name, out var given) ? given : value is null ? null : Expand(value, args, escape);
                continue;
            }
            if (!keyword.Equals("FROM", StringComparison.OrdinalIgnoreCase)) continue;
            fromSeen = true;
            var words = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var i = 0;
            while (i < words.Length && words[i].StartsWith("--", StringComparison.Ordinal)) i++;
            if (i >= words.Length) continue;
            var stage = i + 2 < words.Length && words[i + 1].Equals("AS", StringComparison.OrdinalIgnoreCase) ? words[i + 2] : null;
            var image = Expand(words[i], args, escape);
            if (image is { Length: > 0 } && !image.Equals("scratch", StringComparison.OrdinalIgnoreCase) && !stages.Contains(image)
                && ImageReference.Parse(image) is { } reference)
            {
                if (reference.Digest is not null)
                {
                    if (!pinned.Contains(reference.Familiar)) pinned.Add(reference.Familiar);
                }
                else if (!tags.Contains(reference.Canonical))
                {
                    tags.Add(reference.Canonical);
                }
            }
            if (stage is not null) stages.Add(stage);
        }
        return new DockerfileBases(tags, pinned);
    }

    /// <summary>
    /// The base image and digest a line of a build's output says it used: BuildKit's <c>[stage 1/3] FROM
    /// docker.io/library/node:22-alpine@sha256:…</c> (and its <c>resolve …@sha256:…</c> and <c>docker-image://…</c>
    /// forms). Null for any other line.
    /// </summary>
    public static (string Reference, string Digest)? Resolved(string? line)
    {
        if (line is null || line.Length > 2048) return null;
        var match = ResolvedLine().Match(line);
        if (!match.Success || ImageReference.Parse(match.Groups[1].Value) is not { Digest: null } reference) return null;
        return (reference.Canonical, match.Groups[2].Value);
    }

    /// <summary>Collects the digests a build's output names, line by line (its OnLine), for <see cref="Record"/>.</summary>
    public sealed class Collector
    {
        private readonly Dictionary<string, string> _digests = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public void Line(string line)
        {
            if (Resolved(line) is not { } found) return;
            lock (_gate) _digests[found.Reference] = found.Digest;
        }

        /// <summary>The digests seen, by canonical reference.</summary>
        public IReadOnlyDictionary<string, string> Digests
        {
            get
            {
                lock (_gate) return new Dictionary<string, string>(_digests, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// The base images a build used: each tag with the digest its output (or the host's copy) gave, and what was told or tried
    /// for a newer one carried over from <paramref name="before"/> (the same tag of the same service), so a new build on
    /// the same old base never tells the same new build twice.
    /// </summary>
    public static List<BaseImage> Record(IEnumerable<string> tags, IReadOnlyDictionary<string, string> digests, string? service, IReadOnlyList<BaseImage>? before = null) =>
        tags.Distinct(StringComparer.Ordinal).Select(tag =>
        {
            var had = before?.FirstOrDefault(b => b.Reference == tag && b.Service == service);
            return new BaseImage(tag, digests.GetValueOrDefault(tag), service) { Told = had?.Told, Tried = had?.Tried };
        }).ToList();

    /// <summary>
    /// The build args docker build's arguments give (--build-arg NAME=value, or --build-arg NAME with its value in the CLI's
    /// <paramref name="environment"/>), for <see cref="FromDockerfile"/>.
    /// </summary>
    public static Dictionary<string, string> BuildArgsOf(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment = null)
    {
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] != "--build-arg") continue;
            var arg = args[++i];
            var eq = arg.IndexOf('=');
            if (eq > 0) given[arg[..eq]] = arg[(eq + 1)..];
            else if (environment?.TryGetValue(arg, out var value) == true) given[arg] = value;
        }
        return given;
    }

    /// <summary>The base images as kept: an empty list for none, or for text that isn't them.</summary>
    public static IReadOnlyList<BaseImage> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<BaseImage>>(json, Json)?.Where(b => b is { Reference.Length: > 0 }).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The base images as they're kept (at most <see cref="Most"/>); null for none.</summary>
    public static string? Write(IReadOnlyList<BaseImage>? bases) =>
        bases is null || bases.Count == 0 ? null : JsonSerializer.Serialize(bases.Take(Most).ToList(), Json);

    /// <summary>"node:22-alpine" or "node:22-alpine and nginx:stable-alpine": the names in a sentence.</summary>
    public static string Names(IEnumerable<string> familiar)
    {
        var list = familiar.Distinct(StringComparer.Ordinal).ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1];
    }

    // ---- The Dockerfile's own rules ----

    // A parser directive at the very top (# escape=`) sets the escape character; \ otherwise.
    private static char EscapeOf(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var directive = Directive().Match(line);
            if (!directive.Success) break;
            if (directive.Groups[1].Value.Equals("escape", StringComparison.OrdinalIgnoreCase) && directive.Groups[2].Value is "`" or "\\")
                return directive.Groups[2].Value[0];
        }
        return '\\';
    }

    // The instructions, each on one line: continuations joined, comment lines and a heredoc's body left out.
    private static IEnumerable<string> Instructions(string text, char escape)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var current = new StringBuilder();
        string? heredoc = null;
        var heredocTabs = false;
        foreach (var raw in lines)
        {
            if (heredoc is not null)
            {
                if ((heredocTabs ? raw.TrimStart('\t') : raw) == heredoc) heredoc = null;
                continue;
            }
            var trimmed = raw.Trim();
            // A comment line, also one inside a continued instruction.
            if (trimmed.StartsWith('#')) continue;
            if (current.Length == 0 && trimmed.Length == 0) continue;
            var line = raw.TrimEnd();
            var continued = line.EndsWith(escape) && !(escape == '\\' && line.EndsWith("\\\\", StringComparison.Ordinal));
            current.Append(continued ? line[..^1] : line).Append(' ');
            if (continued) continue;
            var instruction = current.ToString().Trim();
            current.Clear();
            if (instruction.Length == 0) continue;
            // RUN <<EOF … EOF (and COPY's): the lines up to the end word are its body, never instructions.
            if (Heredoc().Match(instruction) is { Success: true } here && !instruction.StartsWith("FROM", StringComparison.OrdinalIgnoreCase))
            {
                heredoc = here.Groups[2].Value;
                heredocTabs = here.Groups[1].Value == "-";
            }
            yield return instruction;
        }
        if (current.Length > 0 && current.ToString().Trim() is { Length: > 0 } last) yield return last;
    }

    private static (string Keyword, string Args) Split(string instruction)
    {
        var space = instruction.IndexOfAny([' ', '\t']);
        return space < 0 ? (instruction, "") : (instruction[..space], instruction[(space + 1)..].Trim());
    }

    // ARG NAME, ARG NAME=value, ARG A=1 B="two words": each name and its default (unquoted), null without one.
    private static IEnumerable<(string Name, string? Value)> ArgsOf(string rest)
    {
        foreach (var word in Tokens(rest))
        {
            var eq = word.IndexOf('=');
            var name = eq < 0 ? word : word[..eq];
            if (!ArgName().IsMatch(name)) continue;
            yield return (name, eq < 0 ? null : Unquote(word[(eq + 1)..]));
        }
    }

    // Words separated by whitespace outside quotes.
    private static IEnumerable<string> Tokens(string text)
    {
        var word = new StringBuilder();
        char? quote = null;
        foreach (var c in text)
        {
            if (quote is { } q)
            {
                word.Append(c);
                if (c == q) quote = null;
            }
            else if (c is '"' or '\'')
            {
                word.Append(c);
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (word.Length > 0) yield return word.ToString();
                word.Clear();
            }
            else
            {
                word.Append(c);
            }
        }
        if (word.Length > 0) yield return word.ToString();
    }

    private static string Unquote(string value)
    {
        var sb = new StringBuilder();
        char? quote = null;
        foreach (var c in value)
        {
            if (quote is { } q)
            {
                if (c == q) quote = null;
                else sb.Append(c);
            }
            else if (c is '"' or '\'') quote = c;
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A FROM line's word with the ARGs before the first FROM filled in: $NAME, ${NAME}, ${NAME:-word}, ${NAME-word},
    /// ${NAME:+word}, ${NAME+word}. Null when it names one that isn't declared there (TARGETARCH, say), which Gitberth
    /// can't know.
    /// </summary>
    internal static string? Expand(string word, IReadOnlyDictionary<string, string?> args, char escape = '\\')
    {
        var sb = new StringBuilder();
        for (var i = 0; i < word.Length; i++)
        {
            var c = word[i];
            if (c == escape && i + 1 < word.Length && word[i + 1] == '$')
            {
                sb.Append('$');
                i++;
                continue;
            }
            if (c != '$')
            {
                sb.Append(c);
                continue;
            }
            if (i + 1 < word.Length && word[i + 1] == '{')
            {
                var close = word.IndexOf('}', i + 2);
                if (close < 0) return null;
                var inner = word[(i + 2)..close];
                var op = inner.IndexOfAny([':', '-', '+']);
                var name = op < 0 ? inner : inner[..op];
                if (!ArgName().IsMatch(name)) return null;
                var declared = args.TryGetValue(name, out var value);
                if (op < 0)
                {
                    if (!declared) return null;
                    sb.Append(value);
                }
                else
                {
                    var colon = inner[op] == ':';
                    var kind = colon ? (op + 1 < inner.Length ? inner[op + 1] : '\0') : inner[op];
                    var rest = inner[(op + (colon ? 2 : 1))..];
                    if (kind is not ('-' or '+')) return null;
                    var set = colon ? !string.IsNullOrEmpty(value) : declared && value is not null;
                    var alternative = Expand(rest, args, escape);
                    if (alternative is null) return null;
                    if (kind == '-') sb.Append(set ? value : alternative);
                    else sb.Append(set ? alternative : "");
                }
                i = close;
                continue;
            }
            var end = i + 1;
            while (end < word.Length && (char.IsAsciiLetterOrDigit(word[end]) || word[end] == '_')) end++;
            if (end == i + 1)
            {
                sb.Append('$');
                continue;
            }
            if (!args.TryGetValue(word[(i + 1)..end], out var plain)) return null;
            sb.Append(plain);
            i = end - 1;
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"(?:\]\s+FROM\s+|docker-image://|\bresolve\s+)([^\s@]+)@(sha256:[0-9a-f]{64})")]
    private static partial Regex ResolvedLine();

    [GeneratedRegex(@"^#\s*([A-Za-z]+)\s*=\s*(\S+)\s*$")]
    private static partial Regex Directive();

    [GeneratedRegex("""<<(-?)\s*["']?([A-Za-z_][A-Za-z0-9_]*)["']?""")]
    private static partial Regex Heredoc();

    // \z, not $: a name never ends in a line break.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex ArgName();
}
