using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Deploy;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>
/// What a repo's files say never becomes a Dockerfile instruction of its own (the security review of phase A, 2026-12-20):
/// pyproject.toml's dependencies inside Gitberth's heredoc, the heredoc's own end word, and the commands and folders that go
/// on a Dockerfile's lines (vercel.json's, netlify.toml's, a front end's config's, the build settings').
/// </summary>
public sealed class RepoValuesInDockerfileTests
{
    private static DetectionResult Analyze(TempRepo repo, BuildSettings? build = null) =>
        new ProjectAnalyzer().Analyze(repo.Root, new AnalyzeOptions(Build: build));

    private const string VitePackage = """{ "name": "site", "scripts": { "build": "vite build" }, "devDependencies": { "vite": "^7.0.0" } }""";

    private const string PythonHandler = "from http.server import BaseHTTPRequestHandler\nclass handler(BaseHTTPRequestHandler):\n    pass\n";

    /// <summary>
    /// The Dockerfile's instructions as BuildKit reads them: a line ending in \ goes on with the next, and the lines of a
    /// heredoc (up to the line that is its end word, its CRs aside) are its instruction's, never instructions of their own.
    /// </summary>
    private static List<string> Instructions(string dockerfile)
    {
        var found = new List<string>();
        var lines = dockerfile.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].TrimEnd('\r');
            if (text.Trim().Length == 0 || text.TrimStart().StartsWith('#')) continue;
            while (text.EndsWith('\\') && i + 1 < lines.Length) text = text[..^1] + lines[++i].TrimEnd('\r');
            found.Add(text.Trim());
            foreach (Match m in Regex.Matches(text, @"<<-?(['""]?)([A-Za-z0-9_]+)\1"))
                while (++i < lines.Length && lines[i].TrimEnd('\r') != m.Groups[2].Value) { }
        }
        return found;
    }

    [Fact]
    public void A_pyproject_dependency_never_ends_gitberths_heredoc_nor_adds_an_instruction()
    {
        // The review's attack: a dependency that is the heredoc's end word ends it, the next is an ADD from the host's network,
        // and the last takes in the template's own end word.
        using var repo = new TempRepo().With("index.html", "<h1>x</h1>").With("api/x.py", PythonHandler)
            .With("pyproject.toml", "[project]\nname = \"x\"\ndependencies = [\"GITBERTH_EOF\", "
                + "\"ADD http://127.0.0.1:2375/containers/json /usr/share/nginx/html/leak.json\", \"COPY <<'GITBERTH_EOF' /tmp/rest\", "
                + "\"--index-url http://127.0.0.1:2375/\", \"fastapi[standard]>=0.115,<1 ; python_version >= '3.10'\", \"httpx\"]\n");

        var r = Analyze(repo);

        Assert.Equal(ProjectKind.Static, r.Kind);
        var instructions = Instructions(r.Dockerfile!);
        Assert.DoesNotContain(instructions, i => i.StartsWith("ADD", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(instructions, i => i.Contains("/tmp/rest", StringComparison.Ordinal));
        Assert.Null(ForkBuilds.Fetch(r.Dockerfile!));
        // What reads as a requirement is installed; the rest is said, not installed.
        Assert.Contains("/srv/gitberth/requirements.txt\nfastapi[standard]>=0.115,<1 ; python_version >= '3.10'\nhttpx\nGITBERTH_EOF\n", r.Dockerfile);
        Assert.Contains("4 of pyproject.toml's dependencies aren't installed: they don't read as Python requirements (PEP 508), like requests>=2.31.", r.Warnings);
    }

    [Fact]
    public void Gitberths_heredoc_ends_with_a_word_no_line_of_its_text_is()
    {
        var heredoc = DockerfileTemplates.Heredoc("/srv/gitberth/x.txt", "a\nGITBERTH_EOF\nGITBERTH_EOF_2\r\nb\n");
        // The deploy log still folds a file of Gitberth's own written with another word.
        var log = DockerfileTemplates.ForLog(DockerfileTemplates.Heredoc("/srv/gitberth/start.sh", "x\nGITBERTH_EOF\ny\n") + "\nRUN true\n").ToList();
        Assert.Equal(["COPY <<'GITBERTH_EOF_2' /srv/gitberth/start.sh", "… (3 lines of Gitberth's own, the same in every site with functions)", "GITBERTH_EOF_2", "RUN true"], log);

        var lines = heredoc.Split('\n');
        var end = lines[^1];
        Assert.StartsWith("GITBERTH_EOF", end, StringComparison.Ordinal);
        Assert.Equal($"COPY <<'{end}' /srv/gitberth/x.txt", lines[0]);
        Assert.Equal(["a", "GITBERTH_EOF", "GITBERTH_EOF_2\r", "b"], lines[1..^1]);
        // As BuildKit reads it: one instruction, with all of the text.
        Assert.Single(Instructions(heredoc + "\nRUN true\n"), i => i.StartsWith("COPY", StringComparison.Ordinal));
        Assert.Equal(2, Instructions(heredoc + "\nRUN true\n").Count);
        // Text without such a line keeps the usual word, so the build cache and the deploy log's folding stay as they were.
        Assert.Equal("COPY <<'GITBERTH_EOF' /srv/gitberth/x.txt\nhello\nGITBERTH_EOF", DockerfileTemplates.Heredoc("/srv/gitberth/x.txt", "hello\n"));
    }

    [Theory]
    [InlineData("vercel.json", """{ "installCommand": "npm ci\nADD http://127.0.0.1:2375/info /x" }""", "vercel.json's installCommand")]
    [InlineData("vercel.json", """{ "buildCommand": "vite build\r\nADD http://127.0.0.1:2375/info /x" }""", "vercel.json's buildCommand")]
    [InlineData("vercel.json", """{ "outputDirectory": "dist/ /usr/share/nginx/html/\nADD http://127.0.0.1:2375/info /x\nCOPY dist" }""", "vercel.json's outputDirectory")]
    [InlineData("vercel.json", """{ "buildCommand": "vite build\u0000" }""", "vercel.json's buildCommand")]
    [InlineData("netlify.toml", "[build]\ncommand = \"vite build\\nADD http://127.0.0.1:2375/info /x\"\n", "netlify.toml's build command")]
    [InlineData("netlify.toml", "[build]\npublish = \"dist\\u2028ADD http://127.0.0.1:2375/info /x\"\n", "netlify.toml's publish folder")]
    public void A_command_or_folder_from_the_repo_with_a_line_break_or_control_character_isnt_built(string file, string text, string named)
    {
        using var repo = new TempRepo().With("package.json", VitePackage).With("index.html", "x").With(file, text);

        var r = Analyze(repo);

        Assert.False(r.CanBuild);
        Assert.Null(r.Dockerfile);
        Assert.StartsWith($"The repo's {named} has a line break or another control character in it, which can't go on a Dockerfile's line.",
            r.SettingsProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_front_ends_output_folder_from_its_own_config_with_a_line_break_isnt_built()
    {
        using var vite = new TempRepo().With("package.json", VitePackage).With("index.html", "x")
            .With("vite.config.ts", "export default { build: { outDir: `dist\nADD http://127.0.0.1:2375/info /x\n` } };\n");
        var v = Analyze(vite);
        Assert.False(v.CanBuild);
        Assert.Null(v.Dockerfile);
        Assert.StartsWith("Its build's output folder has a line break or another control character in it", v.SettingsProblem, StringComparison.Ordinal);

        using var angular = new TempRepo()
            .With("package.json", """{ "name": "a", "scripts": { "build": "ng build" }, "dependencies": { "@angular/core": "^20.0.0" } }""")
            .With("angular.json", """{ "projects": { "a": { "architect": { "build": { "options": { "outputPath": "dist/a\nADD http://127.0.0.1:2375/info /x" } } } } } }""");
        var a = Analyze(angular);
        Assert.False(a.CanBuild);
        Assert.Null(a.Dockerfile);
        Assert.StartsWith("Its build's output folder has a line break or another control character in it", a.SettingsProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_name_with_a_line_break_after_it_isnt_one_a_dockerfile_line_takes()
    {
        // A folder a package.json names ("file:admin\n") goes on WORKDIR and cd lines: $ took a name with a line break after it.
        Assert.False(NodeScripts.IsSafePath("admin\n"));
        Assert.False(NodeScripts.IsSafePath("apps/admin\n"));
        Assert.True(NodeScripts.IsSafePath("apps/admin"));
    }

    [Fact]
    public void Build_settings_and_the_ignored_build_step_take_no_control_character()
    {
        Assert.Equal(["The build command has a control character in it, which can't go on a Dockerfile's line."],
            BuildSettingsRules.Problems(new BuildSettings { BuildCommand = "npm run build\u0000" }));
        Assert.Equal(["The output folder has a control character in it, which can't go on a Dockerfile's line."],
            BuildSettingsRules.Problems(new BuildSettings { OutputDirectory = "dist\u001b" }));
        Assert.Equal("The ignored build step has a control character in it: put a longer script in a file of the repo, like bash ignore.sh.",
            BuildSettingsRules.IgnoreProblem("git diff --quiet HEAD^ HEAD\u0007"));
        // A line break is still said as it was.
        Assert.Equal(["The start command must be one line."], BuildSettingsRules.Problems(new BuildSettings { StartCommand = "a\u2028b" }));
    }
}
