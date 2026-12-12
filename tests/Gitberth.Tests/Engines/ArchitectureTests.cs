using System.Text.RegularExpressions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The middleware's rule: outside src/Gitberth/Docker and src/Gitberth/Engines (and Program.cs, which registers them),
/// nothing takes an engine's own client as a type: DockerApi, DockerCli, the Proxmox client (ProxmoxApi), or the Proxmox
/// engine itself (ProxmoxEngine: the screens ask any engine the same things, such as its ConsoleUrl, and never cast to it).
/// Everything else takes the faces every engine has (IDockerApi, IDockerCli), from the engine it works on. Calling one of their static
/// members (DockerApi.ParseStats) and making one (new DockerApi(…)) are allowed, and comments, XML docs and strings don't
/// count.
/// </summary>
public sealed partial class ArchitectureTests
{
    [Fact]
    public void Nothing_outside_the_engines_takes_an_engines_own_client_as_a_type()
    {
        var src = Path.Combine(RepoRoot(), "src", "Gitberth");
        var files = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Select(f => (Path: f, Relative: Path.GetRelativePath(src, f).Replace('\\', '/')))
            .Where(f => !f.Relative.Split('/').Any(part => part is "bin" or "obj"))
            .ToList();
        Assert.True(files.Count > 300, $"Only {files.Count} source files under {src}: not Gitberth's.");

        var found = new List<string>();
        foreach (var (path, relative) in files.Where(f => !Exempt(f.Relative)))
        {
            var text = File.ReadAllText(path);
            var lines = text.Split('\n');
            foreach (var line in TypeUses(text)) found.Add($"{relative}:{line}: {lines[line - 1].Trim()}");
        }
        Assert.True(found.Count == 0,
            "These take DockerApi, DockerCli, ProxmoxApi or ProxmoxEngine as a type outside src/Gitberth/Docker and src/Gitberth/Engines. Take "
            + "IDockerApi or IDockerCli instead (an engine's Api and Cli), so they work on every engine:\n" + string.Join('\n', found));
    }

    [Theory]
    [InlineData("public sealed class A(DockerApi api)")]
    [InlineData("public sealed class A(int n, DockerCli? docker = null)")]
    [InlineData("    private readonly DockerCli _docker;")]
    [InlineData("    private DockerApi Api => engine ?? throw new InvalidOperationException();")]
    [InlineData("@inject DockerCli Docker")]
    [InlineData("services.AddSingleton(sp => sp.GetRequiredService<DockerApi>());")]
    [InlineData("Func<int, DockerCli, Task> run = null!;")]
    [InlineData("var all = new Dictionary<string, Gitberth.Docker.DockerApi>();")]
    [InlineData("var api = (DockerApi)engine;")]
    [InlineData("if (engine is DockerApi api) { }")]
    [InlineData("var list = new List<DockerCli[]>();")]
    [InlineData("static Task Run(Docker.DockerCli docker) => Task.CompletedTask;")]
    [InlineData("var quote = '\"'; DockerCli docker = null!; var s = \"x\";")]
    [InlineData("public sealed class A(ProxmoxApi proxmox)")]
    [InlineData("private readonly Gitberth.Engines.Proxmox.ProxmoxApi? _proxmox;")]
    [InlineData("var servers = new List<ProxmoxApi>();")]
    [InlineData("var proxmox = (ProxmoxEngine)engine;")]
    [InlineData("if (engine is Gitberth.Engines.Proxmox.ProxmoxEngine server) { }")]
    public void A_type_use_is_found(string code)
    {
        Assert.Equal(new[] { 1 }, TypeUses(code));
    }

    [Theory]
    [InlineData("var stats = DockerApi.ParseStats(json);")]
    [InlineData("if (api >= DockerCli.GwPriorityApi) { }")]
    [InlineData("var x = Gitberth.Docker.DockerApi.ParseContainers(json);")]
    [InlineData("using var api = new DockerApi(options);")]
    [InlineData("var api = new Gitberth.Docker.DockerApi(new GitberthOptions { DataDir = \"/data\" });")]
    [InlineData("/// <see cref=\"DockerApi\"/>'s calls")]
    [InlineData("// DockerCli docker, as it was")]
    [InlineData("/* DockerCli docker */ var x = 1;")]
    [InlineData("@* @inject DockerCli Docker *@")]
    [InlineData("public string DockerApi { get; set; } = \"\";")]
    [InlineData("internal const string DockerApi = \"Docker API\";")]
    [InlineData("(2375 or 2376, \"tcp\") => DockerApi,")]
    [InlineData("DockerApi = (await engine.ApiVersionAsync(ct)).ToString(2),")]
    [InlineData("Assert.Equal(\"1.44\", manifest.DockerApi);")]
    [InlineData("var text = \"DockerCli docker\";")]
    [InlineData("var text = @\"DockerCli docker\";")]
    [InlineData("catch (DockerApiException ex) when (ex.NotFound)")]
    [InlineData("public sealed class A(IDockerApi api, IDockerCli? docker = null)")]
    [InlineData("@inject IDockerCli Docker")]
    [InlineData("var address = ProxmoxApi.NormalizeAddress(text);")]
    [InlineData("using var api = new ProxmoxApi(address, id, secret, fingerprint);")]
    [InlineData("public sealed class A(IProxmoxApi proxmox, ProxmoxApis apis)")]
    public void What_isnt_a_type_use_isnt_found(string code)
    {
        Assert.Empty(TypeUses(code));
    }

    [Fact]
    public void Raw_strings_and_lines_of_their_own_count_right()
    {
        var code = "var a = \"\"\"\n    DockerApi api\n    \"\"\";\n// DockerCli x\nDockerCli cli = null!;\n";

        Assert.Equal(new[] { 5 }, TypeUses(code));
    }

    private static bool Exempt(string relative) =>
        relative.StartsWith("Docker/", StringComparison.Ordinal) || relative.StartsWith("Engines/", StringComparison.Ordinal) || relative == "Program.cs";

    /// <summary>The lines (from 1) where <paramref name="code"/> uses DockerApi, DockerCli, ProxmoxApi or ProxmoxEngine as a type.</summary>
    internal static List<int> TypeUses(string code)
    {
        var bare = CommentOrLiteral().Replace(code, m => Blank(m.Value));
        var lines = new List<int>();
        foreach (Match name in DockerType().Matches(bare))
        {
            if (!IsTypeUse(bare, name.Index, name.Index + name.Length)) continue;
            var line = bare.AsSpan(0, name.Index).Count('\n') + 1;
            if (!lines.Contains(line)) lines.Add(line);
        }
        return lines;
    }

    // A comment, a string or a character literal, the same length in spaces (its line breaks kept, so lines still count).
    private static string Blank(string text) => NotALineBreak().Replace(text, " ");

    // Whether the name at [start, end) is used as a type, from the code around it: a declaration (DockerApi api,
    // DockerApi? api, DockerApi[]), a type argument, a cast, typeof or default, or a type test. A static member
    // (DockerApi.X), one made (new DockerApi(…)), and anything else named so (a property, a constant) aren't.
    private static bool IsTypeUse(string code, int start, int end)
    {
        var next = Skip(code, end);
        var after = Token(code, next);
        if (after == ".") return false;
        var before = TokenBefore(code, QualifiedStart(code, start));
        if (before == "new" && after == "(") return false;
        if (IsName(after)) return true;
        if (after == "?" && IsName(Token(code, Skip(code, next + 1)))) return true;
        if (after == "[" && Token(code, Skip(code, next + 1)) == "]") return true;
        if (before == "<" || (before == "," && InTypeArguments(code, start))) return true;
        if (before == "(" && after == ")") return true;
        return before is "is" or "as";
    }

    // Words that can follow an expression, so the name before them isn't a declaration's type.
    private static readonly HashSet<string> Operators = ["is", "as", "and", "or", "not", "when", "switch", "with", "in"];

    private static bool IsName(string token) => token.Length > 0 && (char.IsLetter(token[0]) || token[0] is '_' or '@') && !Operators.Contains(token);

    // The first character at or after i that isn't white space; the end of the code when there's none.
    private static int Skip(string code, int i)
    {
        while (i < code.Length && char.IsWhiteSpace(code[i])) i++;
        return i;
    }

    // The word, or the one character, at i; empty at the end.
    private static string Token(string code, int i)
    {
        if (i >= code.Length) return "";
        if (!IsWordChar(code[i])) return code[i].ToString();
        var end = i;
        while (end < code.Length && IsWordChar(code[end])) end++;
        return code[i..end];
    }

    // The word, or the one character, just before i (white space skipped); empty at the start.
    private static string TokenBefore(string code, int i)
    {
        var end = i;
        while (end > 0 && char.IsWhiteSpace(code[end - 1])) end--;
        if (end == 0) return "";
        if (!IsWordChar(code[end - 1])) return code[end - 1].ToString();
        var begin = end;
        while (begin > 0 && IsWordChar(code[begin - 1])) begin--;
        return code[begin..end];
    }

    // Where a name's qualifier starts (Gitberth.Docker.DockerApi, global::Gitberth.Docker.DockerApi): the name's own start when it has none.
    private static int QualifiedStart(string code, int start)
    {
        while (true)
        {
            var i = start;
            while (i > 0 && char.IsWhiteSpace(code[i - 1])) i--;
            var dot = i > 0 && code[i - 1] == '.' ? 1 : i > 1 && code[i - 1] == ':' && code[i - 2] == ':' ? 2 : 0;
            if (dot == 0) return start;
            i -= dot;
            while (i > 0 && char.IsWhiteSpace(code[i - 1])) i--;
            var word = i;
            while (word > 0 && IsWordChar(code[word - 1])) word--;
            if (word == i) return start;
            start = word;
        }
    }

    // Whether the name at start is inside a type's argument list (Func<int, DockerApi, Task>): the nearest bracket open
    // around it is a '<'. A statement's end, or a block's, is as far as it looks.
    private static bool InTypeArguments(string code, int start)
    {
        var depth = 0;
        for (var i = start - 1; i >= 0; i--)
        {
            switch (code[i])
            {
                case ';' or '{' or '}':
                    return false;
                case ')' or ']':
                    depth++;
                    break;
                case '(' or '[':
                    if (depth == 0) return false;
                    depth--;
                    break;
                case '>' when i > 0 && code[i - 1] is '=' or '-':
                    break;
                case '>':
                    depth++;
                    break;
                case '<':
                    if (depth == 0) return true;
                    depth--;
                    break;
            }
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '@';

    // The repo's root, found above the tests' own folder: the test runner copies the whole tree.
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "Gitberth", "Gitberth.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("The repo (src/Gitberth/Gitberth.csproj) wasn't found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"(?<![\w@])(?:Docker(?:Api|Cli)|Proxmox(?:Api|Engine))\b")]
    private static partial Regex DockerType();

    // Line comments (XML docs among them), block comments, Razor's and HTML's comments, raw strings, verbatim and plain
    // strings (a plain one ends with its line), and character literals.
    [GeneratedRegex("""//[^\n]*|/\*[\s\S]*?\*/|@\*[\s\S]*?\*@|<!--[\s\S]*?-->|\$*(?<q>"{3,})[\s\S]*?\k<q>|(?:\$@|@\$|@)"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\u[0-9A-Fa-f]{4}|\\.|[^'\\\n])'""")]
    private static partial Regex CommentOrLiteral();

    [GeneratedRegex(@"[^\n]")]
    private static partial Regex NotALineBreak();
}
