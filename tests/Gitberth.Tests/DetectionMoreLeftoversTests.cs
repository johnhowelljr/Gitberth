using System.Net.Sockets;
using System.Reflection;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>
/// Detection where b7's tests didn't go: the rarer layouts of Deno, Go, .NET, Python and Rust apps, vercel.json's rarer
/// patterns and nginx's answers for them, Dockerfile COPY lines Gitberth can't read, files that can't be read (a socket
/// where a file should be on Linux, a file another program holds elsewhere), folders that are gone by the time they're
/// listed, and (on Linux) folders deeper than a path can name.
/// </summary>
public sealed class DetectionMoreLeftoversTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gitberth-detect-more-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _held = [];
    private readonly List<(string Moved, string Back)> _deep = [];

    public DetectionMoreLeftoversTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var held in _held) held.Dispose();
        // A path too long to name can't be deleted either: each deep part goes back where it was made first.
        foreach (var (moved, back) in _deep)
        {
            try { Directory.Move(moved, back); }
            catch (IOException) { }
        }
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string Folder(string name, params (string Path, string Text)[] files)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return dir;
    }

    // A file that's there but can't be read: on Linux a socket bound where it should be, elsewhere a file another program
    // holds open without sharing it.
    private void Unreadable(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (OperatingSystem.IsLinux())
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(path));
            _held.Add(socket);
            return;
        }
        _held.Add(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None));
    }

    // Folders under `under` deeper than Linux lets a path name (4,096 bytes), as no checkout makes them: a chain short
    // enough to make, and a second one moved to its end. Listing everything under `under` fails at the deep end. Made on
    // Linux only (false elsewhere).
    private bool TooDeep(string under)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var name = new string('d', 200);
        var top = under;
        while (top.Length < 3_700) top = Path.Combine(top, name);
        Directory.CreateDirectory(top);
        var rest = Path.Combine(_root, "rest-" + _deep.Count);
        Directory.CreateDirectory(Path.Combine(rest, name, name, name));
        var moved = Path.Combine(top, "rest");
        Directory.Move(rest, moved);
        _deep.Add((moved, rest));
        return true;
    }

    private static DetectionResult Analyze(string dir, string? appDir = null) => new ProjectAnalyzer().Analyze(dir, new AnalyzeOptions(AppDir: appDir));

    // ---- Layouts ----

    [Fact]
    public void Deno_with_only_a_development_start_task_or_its_port_in_another_file_is_detected()
    {
        // The start task runs a development server, and there's no entry file: it's started with the task anyway, and said.
        var dev = Analyze(Folder("deno-dev", ("deno.json", """{"tasks":{"start":"deno run -A --watch dev.ts"}}""")));
        Assert.Contains(dev.Warnings, w => w.StartsWith("No start task or entry file", StringComparison.Ordinal));

        // The entry imports the file that listens: the port is found there.
        var split = Analyze(Folder("deno-split", ("deno.json", """{"tasks":{"start":"deno run -A main.ts"}}"""), ("main.ts", "import \"./lib/server.ts\";\n"),
            ("lib/server.ts", "Deno.serve({ port: 8123 }, () => new Response(\"hi\"));\n")));
        Assert.Equal(8123, split.ContainerPort);
        Assert.Contains(split.Evidence, e => e.Contains("(lib/server.ts)", StringComparison.Ordinal));
    }

    [Fact]
    public void Go_main_package_without_a_module_or_with_a_bare_port_flag_and_dotnet_props_without_a_framework()
    {
        // A main package with no go.mod above it: nothing Go can build from there.
        var lone = Analyze(Folder("go-lone", ("cmd/main.go", "package main\n\nfunc main() {}\n")), appDir: "cmd");
        Assert.NotEqual(ProjectKind.Go, lone.Kind);

        // A port flag whose default is a bare port in a string.
        var flagged = Analyze(Folder("go-flag", ("go.mod", "module x\n\ngo 1.23\n"), ("main.go",
            "package main\n\nimport (\n\t\"flag\"\n\t\"net/http\"\n)\n\nvar port = flag.String(\"port\", \"8082\", \"where it listens\")\n\nfunc main() {\n\tflag.Parse()\n\thttp.ListenAndServe(\":\"+*port, nil)\n}\n")));
        Assert.Equal(8082, flagged.ContainerPort);

        // A Directory.Build.props that sets no target framework either.
        var dotnet = Analyze(Folder("dotnet-props", ("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>"),
            ("Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup></PropertyGroup></Project>"), ("Program.cs", "var app = WebApplication.Create(); app.Run();")));
        Assert.NotNull(dotnet);
    }

    [Fact]
    public void Python_apps_with_two_candidate_files_no_streamlit_page_or_a_procfile_without_a_port()
    {
        // Two Gradio demos, and two Flask apps, side by side: the conventional name wins.
        const string demo = "import gradio as gr\ndemo = gr.Interface(fn=lambda x: x, inputs=\"text\", outputs=\"text\")\ndemo.launch()\n";
        var gradio = Analyze(Folder("gradio2", ("requirements.txt", "gradio\n"), ("demo.py", demo), ("app.py", demo)));
        Assert.Contains(gradio.Evidence, e => e.Contains("python app.py", StringComparison.Ordinal));
        const string flask = "from flask import Flask\napp = Flask(__name__)\n";
        var two = Analyze(Folder("flask2", ("requirements.txt", "flask\n"), ("app.py", flask), ("main.py", flask)));
        Assert.Contains(two.Evidence, e => e.Contains("main:app", StringComparison.Ordinal));

        // Streamlit listed, with only a page of a multipage app: streamlit_app.py is assumed, and what to do is said.
        var streamlit = Analyze(Folder("streamlit2", ("requirements.txt", "streamlit\n"), ("pages/home.py", "import streamlit as st\nst.title(\"x\")\n")));
        Assert.Contains(streamlit.Warnings, w => w.Contains("streamlit run <file> --server.port $PORT", StringComparison.Ordinal));

        // A Procfile's web command that says no port.
        var waitress = Analyze(Folder("waitress", ("requirements.txt", "flask\nwaitress\n"), ("Procfile", "web: waitress-serve app:app\n"), ("app.py", flask)));
        Assert.Contains(waitress.Warnings, w => w.StartsWith("The Procfile's web command doesn't say which port", StringComparison.Ordinal));

        // django-environ's Env( that never closes, and a TOML table under a key that's a value.
        Assert.Empty(PythonEnv.Keys("import environ\nenv = environ.Env(DEBUG=(bool, False)\n").Where(k => k == "DEBUG"));
        Assert.Equal(1L, Toml.Parse("a = 1\n[a.b]\nc = 2\n")["a"]);
    }

    [Fact]
    public void Rust_with_a_build_target_table_and_a_workspace_whose_folder_is_gone()
    {
        var rust = Analyze(Folder("rust-table", ("Cargo.toml", "[package]\nname = \"web\"\n[dependencies]\naxum = \"0.7\"\n"), ("src/main.rs", "fn main() {}\n"),
            (".cargo/config.toml", "[build.target]\nx = \"y\"\n")));
        Assert.DoesNotContain(rust.Evidence, e => e.StartsWith("Builds for ", StringComparison.Ordinal));

        var workspace = Folder("rust-ws", ("Cargo.toml", "[workspace]\nmembers = [\"*\"]\n"));
        var manifest = CargoManifest.Load(workspace, "")!;
        Assert.Empty(manifest.MemberDirs(Path.Combine(_root, "gone")));

        // Poetry's ~ (the last operator a Python version range is read with).
        Assert.True(PythonVersions.Satisfies(new PyVersion(3, 12), "~3.12"));
        Assert.False(PythonVersions.Satisfies(new PyVersion(4, 0), "~3"));
    }

    // ---- Dockerfiles ----

    [Fact]
    public void Copy_lines_gitberth_cant_read_count_for_neither_folder()
    {
        Assert.Empty(ProjectAnalyzer.CopySources("COPY [not json /app/\n"));
        var repo = Folder("docker-nul", ("sub/Dockerfile", "FROM scratch\n"), ("sub/package.json", "{}"));
        // A wildcard with a NUL in it is no path a folder can hold.
        Assert.Equal("sub", ProjectAnalyzer.DockerContext(repo, "sub", "FROM scratch\nCOPY a\0b* /app/\n"));
    }

    // ---- vercel.json and nginx ----

    [Fact]
    public void Vercels_rarer_patterns_are_read_or_said()
    {
        Assert.Contains(VercelRouting.Parse("""{"redirects":[{"source":"/a/:id(b(?x))","destination":"/b"}]}""").Skipped,
            s => s.Contains("isn't a pattern Gitberth can use", StringComparison.Ordinal));
        Assert.Contains(VercelRouting.Parse("""{"redirects":[{"source":"/a","destination":"/b","has":[{"type":"query","key":"n","value":{"gt":true}}]}]}""").Skipped,
            s => s.Contains("isn't a number Gitberth can compare", StringComparison.Ordinal));
        Assert.NotNull(VercelRouting.RegexProblem("[[:abc"));
        // A parameter after a character other than / or . (and one that repeats).
        Assert.Matches(VercelRouting.SourceRegex("/a-:id", "gb").Regex, "/a-7");
        Assert.Matches(VercelRouting.SourceRegex("/a-:rest*", "gb").Regex, "/a-x");
        // The older routes: a destination with a has item's value by its key.
        var legacy = VercelRouting.Parse("""{"routes":[{"src":"/a","dest":"/b?t=$token","has":[{"type":"query","key":"token"}]}]}""");
        Assert.Empty(legacy.Skipped);
    }

    [Fact]
    public void Nginx_answers_status_only_and_redirect_routes_after_the_files_and_keeps_a_fragments_variables()
    {
        var rules = VercelRouting.Parse("""
            {"routes":[
              {"handle":"filesystem"},
              {"src":"/gone","status":410},
              {"src":"/old","headers":{"Location":"/new"},"status":308}
            ]}
            """);
        Assert.Empty(rules.Skipped);
        var site = NginxRouting.StaticConfig(rules, spaFallback: false);
        Assert.Contains("return 410;", site);
        Assert.Contains("return 308 ", site);
        var edge = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://web:3000", rules)]);
        Assert.Contains("return 410;", edge);

        // A redirect's fragment with a parameter in it: the query goes before the fragment, the parameter stays in it.
        var fragment = VercelRouting.Parse("""{"redirects":[{"source":"/x/:id","destination":"/y#item-:id"}]}""");
        Assert.Empty(fragment.Skipped);
        Assert.Contains("#item-", NginxRouting.StaticConfig(fragment, spaFallback: false));
    }

    [Fact]
    public void A_listen_call_inside_a_template_literal_still_skips_its_comments()
    {
        Assert.Equal(3000, ProjectAnalyzer.PortInCode("const doc = `\napp.listen({ port: 3000 // the port\n});\n`;\n"));
    }

    // ---- Files and folders that can't be read ----

    [Fact]
    public void Files_that_cant_be_read_read_as_nothing()
    {
        // A Vite app whose vite.config.ts can't be read: dist/ is assumed, and the variables scan passes it over.
        var vite = Folder("vite-held", ("package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"5"}}"""),
            ("index.html", "<html></html>"));
        Unreadable(Path.Combine(vite, "vite.config.ts"));
        Assert.Equal(ProjectKind.NodeSpa, Analyze(vite).Kind);

        // An entry Node would strip types from, that can't be read: nothing in it stops Node.
        var ts = Folder("ts-held");
        Unreadable(Path.Combine(ts, "main.ts"));
        Assert.Null(TypeStripping.Check(ts, "main.ts", 22).Why);
    }

    [Fact]
    public void Folders_gone_by_the_time_theyre_listed_have_nothing_in_them()
    {
        var gone = Path.Combine(_root, "gone");
        Assert.Empty(RepoFiles.Scan(gone).Files);
        var names = (HashSet<string>)typeof(GoLanguage).GetMethod("TopLevelNames", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [gone])!;
        Assert.Empty(names);
        Assert.Equal("web", typeof(RustLanguage).GetMethod("RuntimeName", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, ["web", gone]));
    }

    [Fact]
    public void Folders_deeper_than_a_path_can_name_are_passed_over()
    {
        // A Ktor app with its convention plugins in build-logic, and buildSrc and src/main too deep to list whole.
        var ktor = Folder("ktor-deep",
            ("build.gradle.kts", "plugins {\n    kotlin(\"jvm\") version \"2.4.21\"\n    id(\"io.ktor.plugin\") version \"3.6.1\"\n}\ndependencies { implementation(\"io.ktor:ktor-server-netty-jvm\") }\napplication { mainClass.set(\"io.ktor.server.netty.EngineMain\") }\n"),
            ("settings.gradle.kts", "rootProject.name = \"shop\"\n"),
            ("build-logic/conventions.gradle.kts", "kotlin { jvmToolchain(21) }\n"),
            ("src/main/resources/application.conf", "ktor {\n    deployment {\n        port = 9090\n    }\n}\n"),
            ("src/main/kotlin/Application.kt", "fun Application.module() { install(XForwardedHeaders) }\n"));
        var deep = TooDeep(Path.Combine(ktor, "buildSrc")) & TooDeep(Path.Combine(ktor, "src", "main", "kotlin"));
        var r = Analyze(ktor);
        Assert.Equal("Kotlin (Ktor)", r.Title);
        // src/main can't be read whole, so the forwarded headers it installs aren't seen.
        Assert.Equal(deep, r.Warnings.Any(w => w.Contains("XForwardedHeaders", StringComparison.Ordinal)));

        // A crate whose src/bin is too deep to list whole: its other sources are still read, src/bin's aren't.
        var crate = Folder("rust-deep", ("Cargo.toml", "[package]\nname = \"web\"\n"), ("src/main.rs", "fn main() {}\n"), ("src/bin/tool.rs", "fn main() {}\n"));
        var binDeep = TooDeep(Path.Combine(crate, "src", "bin"));
        var sources = RustSources.All(RepoFiles.Scan(crate)).ToList();
        Assert.Contains(sources, f => f.Path == "src/main.rs");
        Assert.Equal(binDeep, !sources.Any(f => f.Path == "src/bin/tool.rs"));
    }
}
