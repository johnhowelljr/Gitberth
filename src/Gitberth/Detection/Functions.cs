using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>What runs a function of an api/ folder.</summary>
public enum FunctionRuntime { Node, Python }

/// <summary>A part of a function's address its file name gives it: [id], [...slug] (one or more segments), [[...slug]] (any number).</summary>
public sealed record FunctionParam(string Name, bool CatchAll, bool Optional);

/// <summary>
/// One function of a project's api/ folder, as Vercel runs them: api/hello.js answers at /api/hello (and /api/hello.js),
/// api/users/[id].ts at /api/users/42 with id in its query, api/index.js at /api.
/// </summary>
/// <param name="File">Its file, from the app's folder: api/users/[id].ts.</param>
/// <param name="Route">Its address in Vercel's words, for the deploy log: /api/users/:id, /api/:slug+, /api/:slug*.</param>
/// <param name="Pattern">
/// The regular expression its addresses match, anchored, with one group for each of <paramref name="Params"/> in order. Only
/// what nginx's PCRE2 and JavaScript read alike: the functions server and the site's nginx use the same text.
/// </param>
/// <param name="MaxDuration">The seconds it may take, from vercel.json's functions or its own config; null: the default.</param>
public sealed record ApiFunction(string File, FunctionRuntime Runtime, string Route, string Pattern, IReadOnlyList<FunctionParam> Params, int? MaxDuration)
{
    /// <summary>A TypeScript function: esbuild compiles it as the image builds.</summary>
    public bool TypeScript => File.EndsWith(".ts", StringComparison.Ordinal) || File.EndsWith(".mts", StringComparison.Ordinal) || File.EndsWith(".cts", StringComparison.Ordinal);

    /// <summary>A TypeScript function compiles to an ES module (.mts, or .ts in a package of "type": "module"); else CommonJS, as Vercel does.</summary>
    public bool Esm { get; init; }

    /// <summary>What the functions server loads: the file itself, or for TypeScript what esbuild writes beside it (api/x.gitberth.cjs).</summary>
    public string Load => TypeScript ? File[..File.LastIndexOf('.')] + ".gitberth" + (Esm ? ".mjs" : ".cjs") : File;
}

/// <summary>The functions of a project's api/ folder, in the order an address is matched, and what was left out and why.</summary>
public sealed record FunctionSet(IReadOnlyList<ApiFunction> Functions, IReadOnlyList<string> Notes)
{
    public static FunctionSet None { get; } = new([], []);

    public bool Any => Functions.Count > 0;
    public bool HasNode => Functions.Any(f => f.Runtime == FunctionRuntime.Node);
    public bool HasPython => Functions.Any(f => f.Runtime == FunctionRuntime.Python);
    public bool HasTypeScript => Functions.Any(f => f.TypeScript);

    /// <summary>"Node, Python": what runs them.</summary>
    public string Runtimes => string.Join(", ", new[] { HasNode ? "Node" : null, HasPython ? "Python" : null }.OfType<string>());

    /// <summary>The app's Settings line: "3 from api/ (Node, Python)".</summary>
    public string Label => $"{Functions.Count.ToString(CultureInfo.InvariantCulture)} from api/ ({Runtimes})";

    /// <summary>The deploy log's line: "3 functions: api/hello.js, api/users/[id].ts, api/py/hello.py".</summary>
    public string Summary
    {
        get
        {
            var names = Functions.Select(f => f.File).ToList();
            var shown = names.Count > 12 ? string.Join(", ", names.Take(10)) + $" and {names.Count - 10} more" : string.Join(", ", names);
            return $"{(names.Count == 1 ? "1 function" : $"{names.Count} functions")}: {shown}. They run beside the site's files in its container, as on Vercel.";
        }
    }

    /// <summary>One regular expression for every function's addresses: the site's nginx sends what it matches to the functions server.</summary>
    public string NginxPattern => "^(?:" + string.Join('|', Functions.Select(f => f.Pattern[1..^1])) + ")$";

    /// <summary>The functions server's manifest (functions.json): each function, in the order addresses are matched.</summary>
    /// <param name="root">Where the app's folder is in the image.</param>
    public string Manifest(string root = ApiFunctions.AppFolder)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("port", ApiFunctions.ServerPort);
            w.WriteNumber("pythonPort", ApiFunctions.PythonPort);
            w.WriteString("root", root);
            w.WriteNumber("maxDuration", ApiFunctions.DefaultMaxDuration);
            w.WriteNumber("bodyLimit", ApiFunctions.BodyLimitKb * 1024);
            w.WriteStartArray("functions");
            foreach (var f in Functions)
            {
                w.WriteStartObject();
                w.WriteString("file", f.File);
                w.WriteString("load", f.Load);
                w.WriteString("runtime", f.Runtime == FunctionRuntime.Python ? "python" : "node");
                w.WriteString("pattern", f.Pattern);
                w.WriteStartArray("params");
                foreach (var p in f.Params)
                {
                    w.WriteStartObject();
                    w.WriteString("name", p.Name);
                    w.WriteBoolean("catchAll", p.CatchAll);
                    w.WriteBoolean("optional", p.Optional);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (f.MaxDuration is int seconds) w.WriteNumber("maxDuration", seconds);
                else w.WriteNull("maxDuration");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }
}

/// <summary>
/// Finds the functions in a project's api/ folder (under the app's folder), the way Vercel does for a site without a
/// framework server: Node (.js .mjs .cjs .ts .mts .cts, never .d.ts) and Python (.py) files, leaving out helpers (a file
/// or folder whose name starts with _ or .) and node_modules. Go and Ruby functions don't run here yet: they're named.
/// </summary>
public static partial class ApiFunctions
{
    /// <summary>Where the functions server listens, inside the site's container only.</summary>
    public const int ServerPort = 3001;

    /// <summary>Where the Python worker listens, inside the container: the functions server forwards Python functions to it.</summary>
    public const int PythonPort = 3002;

    /// <summary>Where the project's files (api/, the files it imports, node_modules) are in the image.</summary>
    public const string AppFolder = "/srv/app";

    /// <summary>The seconds a function may take when nothing says otherwise: Vercel's default, 300.</summary>
    public const int DefaultMaxDuration = 300;

    /// <summary>The most seconds Gitberth lets a function run: the time nginx waits for an answer.</summary>
    public const int MaxMaxDuration = 3600;

    /// <summary>A request's body may be up to 4.5 MB, as on Vercel; a bigger one gets 413.</summary>
    public const int BodyLimitKb = 4608;

    /// <summary>The most files of an api/ folder looked at.</summary>
    private const int MaxFiles = 5000;

    private static readonly string[] NodeExtensions = [".js", ".mjs", ".cjs", ".ts", ".mts", ".cts"];

    /// <summary>The functions of the app in <paramref name="appDir"/>, with vercel.json's functions settings (maxDuration).</summary>
    public static FunctionSet Find(string repoRoot, string appDir)
    {
        var appRoot = appDir.Length == 0 ? repoRoot : Path.Combine(repoRoot, appDir.Replace('/', Path.DirectorySeparatorChar));
        var api = Path.Combine(appRoot, "api");
        if (!Directory.Exists(api) || (new DirectoryInfo(api).Attributes & FileAttributes.ReparsePoint) != 0) return FunctionSet.None;
        var warnings = new List<string>();
        var config = CronJobs.Find(repoRoot, appDir, warnings)?.Config;
        return From(RepoFiles.Scan(api, MaxFiles).Files.Select(f => "api/" + f), appRoot, config);
    }

    /// <summary>The functions among an api/ folder's files (paths from the app's folder), in the order an address is matched.</summary>
    internal static FunctionSet From(IEnumerable<string> files, string? appRoot, JsonElement? vercelJson)
    {
        var notes = new List<string>();
        var found = new List<(ApiFunction Function, int[] Weights)>();
        var esmPackage = appRoot is not null && PackageType(appRoot) == "module";
        var globs = MaxDurations(vercelJson, notes);
        var notYet = new List<string>();
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var segments = file.Split('/');
            if (segments.Any(s => s.StartsWith('_') || s.StartsWith('.'))) continue;
            var name = segments[^1];
            var ext = Path.GetExtension(name);
            if (ext is ".go" or ".rb")
            {
                notYet.Add(file);
                continue;
            }
            var runtime = NodeExtensions.Contains(ext, StringComparer.Ordinal) ? FunctionRuntime.Node : ext == ".py" ? FunctionRuntime.Python : (FunctionRuntime?)null;
            if (runtime is null || name.EndsWith(".d.ts", StringComparison.Ordinal) || name.EndsWith(".d.mts", StringComparison.Ordinal)
                || name.EndsWith(".d.cts", StringComparison.Ordinal) || name.Contains(".gitberth.", StringComparison.Ordinal)) continue;
            if (Route(segments, ext) is not var (route, pattern, parameters, weights))
            {
                notes.Add($"Skipped: {file}: its name has characters Gitberth doesn't put in an address (letters, digits and . _ ~ @ + - work, and [name] parts).");
                continue;
            }
            var seconds = OwnMaxDuration(appRoot, file, runtime.Value) ?? globs.FirstOrDefault(g => g.Glob.IsMatch(file)).Seconds;
            var function = new ApiFunction(file, runtime.Value, route, pattern, parameters, seconds)
            {
                Esm = ext == ".mts" || (ext == ".ts" && esmPackage),
            };
            found.Add((function, weights));
        }
        found.Sort((a, b) => Compare(a.Weights, b.Weights) is var c and not 0 ? c : string.CompareOrdinal(a.Function.File, b.Function.File));
        var kept = new List<ApiFunction>();
        // Two files for one address (api/hello.js and api/hello.ts, [id] and [slug]): the first in the order answers.
        static string Shape(ApiFunction f) => ParamName().Replace(f.Route, ":");
        foreach (var (function, _) in found)
        {
            if (kept.FirstOrDefault(k => Shape(k) == Shape(function)) is { } same)
            {
                notes.Add($"Skipped: {function.File}: {same.File} answers at the same address.");
                continue;
            }
            kept.Add(function);
        }
        if (notYet.Count > 0)
            notes.Add($"Not run: {string.Join(", ", notYet.Take(5))}{(notYet.Count > 5 ? $" and {notYet.Count - 5} more" : "")}: Go and Ruby functions don't run on Gitberth yet.");
        return new FunctionSet(kept, notes);
    }

    /// <summary>
    /// A function's address from its path's segments: its route in Vercel's words, its pattern, its parts and the weights it's
    /// sorted by (per segment: 0 a name, 1 [param], 2 [...slug], 3 [[...slug]]). Null when a name can't go into an address.
    /// </summary>
    private static (string Route, string Pattern, List<FunctionParam> Params, int[] Weights)? Route(string[] segments, string ext)
    {
        var pattern = new StringBuilder();
        var route = new StringBuilder();
        var parameters = new List<FunctionParam>();
        var weights = new List<int>();
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i == segments.Length - 1;
            var segment = last ? segments[i][..^ext.Length] : segments[i];
            if (Param().Match(segment) is { Success: true } m)
            {
                var optional = m.Groups["open"].Value.Length == 2;
                var catchAll = m.Groups["dots"].Success && last;
                if (optional != (m.Groups["close"].Value.Length == 2) || (optional && !catchAll)) return null;
                var name = m.Groups["name"].Value;
                parameters.Add(new FunctionParam(name, catchAll, optional));
                if (optional)
                {
                    pattern.Append("(?:/((?:[^/]+/)*[^/]+))?");
                    route.Append("/:").Append(name).Append('*');
                    weights.Add(3);
                }
                else if (catchAll)
                {
                    pattern.Append("/((?:[^/]+/)*[^/]+)");
                    route.Append("/:").Append(name).Append('+');
                    weights.Add(2);
                }
                else
                {
                    pattern.Append("/([^/]+)");
                    route.Append("/:").Append(name);
                    weights.Add(1);
                }
                continue;
            }
            if (!Plain().IsMatch(segment)) return null;
            if (last && segment == "index")
            {
                // The folder's own address, with or without the slash, and /index and /index.js too.
                pattern.Append("(?:/|/index/?|/index").Append(Escape(ext)).Append(")?");
                return (route.Length == 0 ? "/" : route.ToString(), "^" + pattern + "$", parameters, [.. weights]);
            }
            if (last)
            {
                pattern.Append("/(?:").Append(Escape(segment)).Append("/?|").Append(Escape(segment + ext)).Append(')');
                route.Append('/').Append(segment);
                weights.Add(0);
                return (route.ToString(), "^" + pattern + "$", parameters, [.. weights]);
            }
            pattern.Append('/').Append(Escape(segment));
            route.Append('/').Append(segment);
            weights.Add(0);
        }
        return (route.ToString(), "^" + pattern + "/?$", parameters, [.. weights]);
    }

    // Segment by segment, the lighter first; when one is the start of the other, the shorter (the folder's own address).
    private static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        return a.Length.CompareTo(b.Length);
    }

    /// <summary>A name as a regex's literal text: what's special to PCRE2 and JavaScript alike gets a backslash.</summary>
    private static string Escape(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if ("\\^$.|?*+()[]{}".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The "type" of the app's package.json ("module" or "commonjs"), or null.</summary>
    private static string? PackageType(string appRoot)
    {
        var path = Path.Combine(appRoot, "package.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(RepoFiles.ReadBounded(path, RepoFiles.MaxJson) ?? "{}", new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// vercel.json's functions settings: each glob (api/*.js, api/**/*.ts) with its maxDuration, in the file's order (the
    /// first that matches a function counts). Its other settings (memory, regions, runtime) mean nothing here.
    /// </summary>
    private static List<(Regex Glob, int? Seconds)> MaxDurations(JsonElement? vercelJson, List<string> notes)
    {
        var list = new List<(Regex, int?)>();
        if (vercelJson is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("functions", out var functions) || functions.ValueKind != JsonValueKind.Object) return list;
        foreach (var entry in functions.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object || !entry.Value.TryGetProperty("maxDuration", out var value)) continue;
            var seconds = Seconds(value);
            if (seconds is null) notes.Add($"Skipped: the maxDuration of {entry.Name} in vercel.json: it isn't a number of seconds from 1 to {MaxMaxDuration}.");
            list.Add((GlobRegex(entry.Name), seconds));
        }
        return list;
    }

    private static int? Seconds(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && d >= 1 && d <= MaxMaxDuration ? (int)Math.Ceiling(d) : null;

    /// <summary>A glob of vercel.json's functions (from the app's folder) as a regex: ** any folders, * and ? within one name, {a,b} either.</summary>
    internal static Regex GlobRegex(string glob)
    {
        var g = glob.Trim().TrimStart('/');
        while (g.StartsWith("./", StringComparison.Ordinal)) g = g[2..];
        var sb = new StringBuilder("^");
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                // **/ is any number of folders, none included.
                if (i + 2 < g.Length && g[i + 2] == '/') { sb.Append("(?:[^/]+/)*"); i += 2; }
                else { sb.Append(".*"); i++; }
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else if (c == '{') sb.Append("(?:");
            else if (c == '}') sb.Append(')');
            else if (c == ',' ) sb.Append('|');
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    }

    /// <summary>The maxDuration a Node function sets itself (`export const config = { maxDuration: 60 }`, `export const maxDuration = 60`), or null.</summary>
    private static int? OwnMaxDuration(string? appRoot, string file, FunctionRuntime runtime)
    {
        if (appRoot is null || runtime != FunctionRuntime.Node) return null;
        var text = RepoFiles.ReadBounded(Path.Combine(appRoot, file.Replace('/', Path.DirectorySeparatorChar)), 1 << 20);
        if (text is null) return null;
        text = TypeStripping.WithoutComments(text);
        var m = ConfigMaxDuration().Match(text);
        if (!m.Success) m = ExportedMaxDuration().Match(text);
        return m.Success && double.TryParse(m.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 1 && d <= MaxMaxDuration
            ? (int)Math.Ceiling(d) : null;
    }

    [GeneratedRegex(@"^(?<open>\[\[?)(?<dots>\.\.\.)?(?<name>[A-Za-z_][A-Za-z0-9_]*)(?<close>\]\]?)$")]
    private static partial Regex Param();

    [GeneratedRegex(@"^[A-Za-z0-9._~@+-]+$")]
    private static partial Regex Plain();

    [GeneratedRegex(@":[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex ParamName();

    [GeneratedRegex(@"\bexport\s+const\s+config\s*(?::[^=]+)?=\s*\{[^}]*?\bmaxDuration\s*:\s*(?<s>\d+(?:\.\d+)?)")]
    private static partial Regex ConfigMaxDuration();

    [GeneratedRegex(@"\bexport\s+const\s+maxDuration\s*(?::[^=]+)?=\s*(?<s>\d+(?:\.\d+)?)")]
    private static partial Regex ExportedMaxDuration();
}
