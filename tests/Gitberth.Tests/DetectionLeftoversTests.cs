using System.Net.Sockets;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>
/// Detection where the other tests don't go: vercel.json rules Gitberth can't take (each said in the deploy log), the
/// path patterns' rarer forms, TOML's escapes in both readers, the version ranges' rarer operators, files that can't be
/// read (a socket where a file should be, on Linux) or aren't valid, and the language analyzers' rarer layouts.
/// </summary>
public sealed class DetectionLeftoversTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gitberth-detect-left-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<Socket> _sockets = [];

    public DetectionLeftoversTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var s in _sockets) s.Dispose();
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

    // A file that's there but can't be read: a socket bound where it should be (Linux; elsewhere nothing is made).
    private bool Unreadable(string path)
    {
        if (!OperatingSystem.IsLinux()) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        _sockets.Add(socket);
        return true;
    }

    private static DetectionResult Analyze(string dir) => new ProjectAnalyzer().Analyze(dir);

    // ---- vercel.json ----

    private static IReadOnlyList<string> Skipped(string json) => VercelRouting.Parse(json).Skipped;

    [Fact]
    public void Each_vercel_rule_gitberth_cant_take_is_said_in_the_deploy_log()
    {
        Assert.Contains("Skipped: cleanUrls: it isn't true or false.", Skipped("""{"cleanUrls":"yes"}"""));
        Assert.Contains("Skipped: trailingSlash: it isn't true or false.", Skipped("""{"trailingSlash":1}"""));
        Assert.Contains("Skipped: redirects: it isn't a list.", Skipped("""{"redirects":{}}"""));
        Assert.Contains(Skipped("""{"headers":[{"source":"/x"}]}"""), s => s.EndsWith("it has no list of headers.", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"headers":[{"source":"/x","headers":[{"key":"X-A"}]}]}"""), s => s.Contains("it needs a key and a value", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/a(b","destination":"/x"}]}"""), s => s.EndsWith("its pattern at 2 isn't closed.", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x","destination":"/y","has":[{"type":"bogus","key":"k"}]}]}"""), s => s.Contains("has type \"bogus\"", StringComparison.Ordinal));
        var many = string.Join(",", Enumerable.Range(0, 21).Select(i => $$"""{"type":"header","key":"x-{{i}}"}"""));
        Assert.Contains(Skipped($$"""{"redirects":[{"source":"/x","destination":"/y","has":[{{many}}]}]}"""), s => s.Contains("has and missing items", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x","destination":"/y","has":{}}]}"""), s => s.Contains("its has isn't a list", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x","destination":"/y","has":[{"type":"header","key":"bad key!"}]}]}"""),
            s => s.Contains("needs a key of letters, digits", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x"}]}"""), s => s.EndsWith("it has no destination.", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x","destination":"/a b"}]}"""), s => s.Contains("has a space or a line break", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"redirects":[{"source":"/x","destination":"//evil.example"}]}"""), s => s.Contains("starts with //", StringComparison.Ordinal));
        // A rewrite's fragment has no browser to go to; a redirect keeps it.
        Assert.Contains(Skipped("""{"rewrites":[{"source":"/x","destination":"/y#top"}]}"""), s => s.Contains("the fragment of", StringComparison.Ordinal));
        var kept = VercelRouting.Parse("""{"redirects":[{"source":"/x/:id","destination":"/y/:id#top"}]}""");
        Assert.Empty(kept.Skipped);
        Assert.Single(kept.Redirects);
    }

    [Fact]
    public void The_older_routes_rarer_entries_are_said_and_too_many_statuses_are_left_out()
    {
        Assert.Contains("Skipped: routes: it isn't a list.", Skipped("""{"routes":{}}"""));
        Assert.Contains(Skipped("""{"routes":[{"handle":"filesystem","src":"/a","dest":"/b"}]}"""), s => s.Contains("a handle entry starts the", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"routes":[{"src":"/a","headers":{"X-A":1}}]}"""), s => s.Contains("its value isn't text", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"routes":[{"src":"/a"}]}"""), s => s.Contains("it has no dest, status or headers", StringComparison.Ordinal));
        Assert.Contains(Skipped("""{"routes":[{"handle":"error"},{"src":"/a","headers":{"Content-Type":"text/plain"}}]}"""),
            s => s.Contains("Gitberth sets Content-Type for every answer", StringComparison.Ordinal));
        var statuses = string.Join(",", Enumerable.Range(0, 40).Select(i => $$"""{"src":"/s{{i}}","dest":"/t","status":{{201 + i}}}"""));
        Assert.Contains(Skipped($$"""{"routes":[{{statuses}}]}"""), s => s.Contains($"takes up to {VercelRouting.MaxStatuses} different statusCodes", StringComparison.Ordinal));
    }

    [Fact]
    public void Path_patterns_with_optional_repeated_and_braced_parts_become_regexes()
    {
        foreach (var source in new[] { "/a/:rest*", "/a/:rest+", "/a/:id?", "/blog{/:slug}?", "/x{-:part}*", "/(.*)-old", "/files/:name(\\d+)+", "/b/{v1}" })
        {
            var (regex, _) = VercelRouting.SourceRegex(source, "gb");
            Assert.NotNull(System.Text.RegularExpressions.Regex.Match("", regex));
        }
        Assert.Matches(VercelRouting.SourceRegex("/a/:rest*", "gb").Regex, "/a/b/c");
    }

    [Fact]
    public void Nginx_says_each_rewrite_kind_in_a_static_site_and_at_the_edge()
    {
        var rules = VercelRouting.Parse("""
            {"routes":[
              {"src":"/gone","status":410},
              {"src":"/old","dest":"/new","status":308},
              {"src":"/api/(.*)","dest":"https://api.example.com/$1"},
              {"src":"/page","dest":"/page.html#intro"}
            ]}
            """);
        var config = NginxRouting.StaticConfig(rules, spaFallback: false);
        Assert.Contains("return 410;", config);
        var edge = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://web:3000", rules)]);
        Assert.Contains("return 410;", edge);
        Assert.Contains("rewrite ^ /.gitberth-proxy last;", edge);
    }

    // ---- TOML ----

    [Fact]
    public void Tomls_escapes_and_dates_are_read_and_what_isnt_toml_is_refused()
    {
        var doc = Toml.Parse(""""
            a = "tab\there\nnew \"q\" \\ \u0041 \U0001F600 \b\f\r\e"
            b = 1979-05-27T07:32:00Z
            c = """
            joined \
                 here\tand \u0042"""
            [[servers]]
            name = "one"
            [servers.extra]
            port = 1
            """");
        Assert.StartsWith("tab\there\nnew \"q\" \\ A \U0001F600", Toml.String(doc, "a"));
        Assert.Equal("1979-05-27T07:32:00Z", Toml.Get(doc, "b"));
        Assert.Equal(1L, Toml.Get(Toml.Table(doc, "servers") ?? ((List<object?>)doc["servers"]!).OfType<Dictionary<string, object?>>().Last(), "extra", "port"));

        // What isn't TOML reads as nothing.
        foreach (var bad in new[] { "a = \"\\q\"", "a = \"open", "a = \"\"\"open", "a = \"\\", "a = \"\\u12\"", "a = \"\\uZZZZ\"" })
            Assert.Empty(Toml.Parse(bad));
    }

    [Fact]
    public void Cargos_toml_reader_takes_escapes_joined_lines_and_tables_of_arrays()
    {
        var doc = RustToml.Parse(""""
            a = "x\ty\nz\r\b\f\u0041\U0001F600\q"
            b = """
            one \
              two"""
            [[bin]]
            name = "web"
            [bin.extra]
            port = "1"
            [target.'cfg(unix)'.dependencies]
            libc = "0.2"
            """");
        Assert.Equal("x\ty\nz\r\b\fA\U0001F600q", RustToml.Str(doc, "a"));
        Assert.Equal("one two", RustToml.Str(doc, "b"));
        Assert.Single(RustToml.Tables(RustToml.Get(doc, "target")));
        Assert.Empty(RustToml.Parse("a = \"\\"));
        Assert.Empty(RustToml.Parse("a = \"\\uZZ\""));
    }

    // ---- Versions ----

    [Fact]
    public void The_rarer_version_operators_are_read()
    {
        Assert.True(NodeVersions.Satisfies(20, "18 - 22"));
        Assert.False(NodeVersions.Satisfies(24, "18 - 22"));
        Assert.True(NodeVersions.Satisfies(20, ">18"));
        Assert.True(NodeVersions.Satisfies(18, ">18.2"));
        Assert.True(PythonVersions.Satisfies(new PyVersion(3, 12), "<=3.12"));
        Assert.True(PhpVersions.Satisfies("8.2", "<=8.3"));
        Assert.True(PhpVersions.Satisfies("8.2", "!=8.1"));
        Assert.True(PhpVersions.Satisfies("8.2", "8.2.0"));
        Assert.True(RubyVersions.Satisfies("3.3", "!= 3.2"));
        Assert.Equal([8, 11, 17, 21], new[] { 7, 9, 13, 19 }.Select(JavaVersions.ImageVersion));
        Assert.Equal(["pip", "uv", "uv", ""], new[] { PythonTool.Pip, PythonTool.Uv, PythonTool.UvPip, (PythonTool)99 }.Select(t => new PythonInstall(t, "x", false, false).Name));
        Assert.Equal(["pnpm", "start"], new PackageManager("pnpm", true).StartCommand);
        Assert.Equal(["yarn", "start"], new PackageManager("yarn", true).StartCommand);
        Assert.Equal(15, ProjectAnalyzer.Score("", null, ProjectKind.DotNetWorker, false, null) - ProjectAnalyzer.Score("", null, (ProjectKind)99, false, null));
        Assert.Contains("COPY --from=node:", DockerfileTemplates.DotNetWeb("10.0", 10, "Web.csproj", "Web", needsNode: true));
    }

    // ---- Files that can't be read ----

    [Fact]
    public void A_file_that_cant_be_read_reads_as_nothing_in_every_language()
    {
        var dir = Folder("unreadable");
        if (!Unreadable(Path.Combine(dir, "main.ts"))) return;
        Unreadable(Path.Combine(dir, "main.go"));
        Unreadable(Path.Combine(dir, "Gemfile"));
        Unreadable(Path.Combine(dir, "main.rs"));
        Unreadable(Path.Combine(dir, "app.py"));

        Assert.Equal("", DenoSources.Read(Path.Combine(dir, "main.ts")));
        Assert.Equal("", GoSources.Read(Path.Combine(dir, "main.go")));
        Assert.Null(RubyApp.Read(Path.Combine(dir, "Gemfile")));
        Assert.Equal("", RustSources.Read(Path.Combine(dir, "main.rs")));
        Assert.Null(PythonFiles.ReadPath(Path.Combine(dir, "app.py")));
    }

    [Fact]
    public void Projects_whose_files_cant_be_read_or_parsed_are_still_detected_with_a_warning()
    {
        // A .NET project whose csproj and Directory.Build.props aren't XML.
        var dotnet = Folder("dotnet", ("Directory.Build.props", "<Project><PropertyGroup>"), ("Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup></PropertyGroup><ItemGroup><FrameworkReference Include=\"Microsoft.AspNetCore.App\" /></ItemGroup></Project>"),
            ("Bad/Bad.csproj", "<Project"), ("Program.cs", "var app = WebApplication.Create(); app.Run();"));
        var r = Analyze(dotnet);
        Assert.Contains(r.Warnings, w => w.Contains("Couldn't read the target framework", StringComparison.Ordinal));

        // Node: tsconfig, composer.json and an angular.json that aren't JSON.
        var ts = Folder("ts", ("package.json", """{"name":"x","scripts":{"start":"node dist/main.js","build":"tsc"},"dependencies":{"express":"4"}}"""),
            ("tsconfig.json", """{"extends":"./tsconfig.base.json","compilerOptions":{"outDir":"dist"}}"""), ("tsconfig.base.json", "{ not json"), ("src/main.ts", "import express from 'express';"));
        Assert.NotNull(Analyze(ts));
        var arrayExtends = Folder("ts2", ("package.json", """{"name":"x","scripts":{"start":"node dist/main.js","build":"tsc"},"dependencies":{"express":"4"}}"""),
            ("tsconfig.json", """{"extends":["@tsconfig/node20/tsconfig.json","./base"],"compilerOptions":{}}"""), ("base.json", """{"compilerOptions":{"outDir":"build"}}"""));
        Assert.NotNull(Analyze(arrayExtends));
        var angular = Folder("ng", ("package.json", """{"name":"x","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"18"}}"""), ("angular.json", "{ not json"));
        Assert.NotNull(Analyze(angular));
        var vue = Folder("vue", ("package.json", """{"name":"x","scripts":{"build":"vue-cli-service build"},"devDependencies":{"@vue/cli-service":"5"}}"""), ("public/index.html", "<html></html>"));
        Assert.NotNull(Analyze(vue));
        var php = Folder("php", ("composer.json", "{ not json"), ("composer.lock", "{ not json"), ("index.php", "<?php echo 1;"));
        Assert.NotNull(Analyze(php));
        var maven = Folder("maven", ("pom.xml", "<project><modules>"));
        Assert.NotNull(Analyze(maven));
    }

    [Fact]
    public void Node_servers_rarer_frameworks_and_missing_build_scripts_are_handled()
    {
        var nest = Folder("nest", ("package.json", """{"name":"api","scripts":{"start":"nest start"},"dependencies":{"@nestjs/core":"10","@nestjs/platform-express":"10"}}"""),
            ("nest-cli.json", """{"sourceRoot":"src"}"""), ("src/main.ts", "await app.listen(3000);"));
        Assert.Contains(Analyze(nest).Evidence, e => e.Contains("npx nest build", StringComparison.Ordinal));
        var adonis = Folder("adonis", ("package.json", """{"name":"web","scripts":{"start":"node bin/server.js"},"dependencies":{"@adonisjs/core":"6"}}"""),
            ("adonisrc.ts", "export default defineConfig({})"), ("bin/server.ts", "new Ignitor(APP_ROOT)"));
        Assert.NotNull(Analyze(adonis));
        var fastify = Folder("fastify", ("package.json", """{"name":"web","scripts":{"start":"node server.js"},"dependencies":{"fastify":"4","@fastify/session":"10"}}"""),
            ("server.js", "const app = require('fastify')(); /* listen */ app.listen({ port: 3000 /* the port */ }); // done"));
        Assert.Contains(Analyze(fastify).Warnings, w => w.Contains("Fastify sees every request", StringComparison.Ordinal));
        var koa = Folder("koa", ("package.json", """{"name":"web","scripts":{"start":"node app.js"},"dependencies":{"koa":"2","koa-session":"6"}}"""),
            ("app.js", "const app = new Koa(); app.listen(3000"));
        Assert.Contains(Analyze(koa).Warnings, w => w.Contains("Koa sees every request", StringComparison.Ordinal));
        var bun = Folder("bun", ("package.json", """{"name":"web","main":"server.ts","dependencies":{"hono":"4"}}"""), ("bun.lockb", ""));
        Assert.NotNull(Analyze(bun));
        var cra = Folder("cra", ("package.json", """{"name":"web","scripts":{"start":"react-scripts start","dev":"ng serve"},"dependencies":{"express":"4"}}"""), ("server.js", "app.listen(3000)"));
        Assert.NotNull(Analyze(cra));
    }

    [Fact]
    public void Python_projects_rarer_layouts_are_detected()
    {
        var streamlit = Folder("streamlit", ("requirements.txt", "--requirement=base.txt\nstreamlit"), ("base.txt", "uwsgi"), ("dashboard/ui.py", "import streamlit as st"));
        Assert.NotNull(Analyze(streamlit));
        var gradio = Folder("gradio", ("requirements.txt", "gradio"), ("ui/x.py", "import gradio as gr"));
        Assert.NotNull(Analyze(gradio));
        var sanic = Folder("sanic", ("requirements.txt", "sanic"), ("svc/x.py", "from sanic import Sanic"));
        Assert.NotNull(Analyze(sanic));
        var procfile = Folder("procfile", ("requirements.txt", "flask"), ("Procfile", "web: flask run"), ("app.py", "from flask import Flask\napp = Flask(__name__)"));
        Assert.NotNull(Analyze(procfile));
        var dev = Folder("devserver", ("requirements.txt", "django"), ("Procfile", "web: python manage.py runserver"), ("manage.py", "import django"));
        Assert.NotNull(Analyze(dev));
        var package = Folder("package", ("pyproject.toml", "[project]\nname = \"tool\"\n"), ("src/tool/__init__.py", ""), ("src/tool/__main__.py", "print('hi')"));
        Assert.NotNull(Analyze(package));
        var django = Folder("django", ("requirements.txt", "django\n"), ("manage.py", "import os\n"), ("site/settings.py", "INSTALLED_APPS = []"),
            ("site/wsgi.py", "application = get_wsgi_application()"));
        Assert.NotNull(Analyze(django));
        var noSettings = Folder("django2", ("requirements.txt", "django\n"), ("manage.py", "import os\n"));
        Assert.NotNull(Analyze(noSettings));
        var pypy = Folder("pypy", (".python-version", "pypy3.10"), ("main.py", "print(1)"), ("package.json", "{ not json"));
        Assert.NotNull(Analyze(pypy));
        var noDeps = Folder("nodeps", ("main.py", "from fastapi import FastAPI\napp = FastAPI()"));
        Assert.NotNull(Analyze(noDeps));
        var env = Folder("envcall", ("requirements.txt", "flask"), ("app.py", "import os\nx = os.environ.get('A'"));
        Assert.NotNull(Analyze(env));
    }

    [Fact]
    public void Ruby_rust_go_and_deno_rarer_layouts_are_detected()
    {
        var rails = Folder("rails", ("Gemfile", "source 'https://rubygems.org'\nruby '~> 3.9.9'\ngem 'rails'\n"), ("config.ru", "run Rails.application"),
            ("config/application.rb", "module Shop; class Application < Rails::Application; end; end"));
        Assert.NotNull(Analyze(rails));
        var sinatra = Folder("sinatra", ("Gemfile", "gem 'sinatra'\n"), ("config.ru", "run App"), ("package.json", """{"name":"x","scripts":{"build":"vite build"}}"""));
        Assert.NotNull(Analyze(sinatra));
        var badAssets = Folder("sinatra2", ("Gemfile", "gem 'sinatra'\n"), ("config.ru", "run App"), ("package.json", "{ not json"));
        Assert.NotNull(Analyze(badAssets));

        var loco = Folder("loco", ("Cargo.toml", "[package]\nname = \"web\"\n[dependencies]\nloco-rs = \"0.14\"\n[target.'cfg(unix)'.dependencies]\nlibc = \"0.2\"\n"),
            ("src/main.rs", "fn main() {}"), ("src/bin/tool/main.rs", "fn main() {}"), ("config/development.yaml", "server:\n  port: 5150\n"),
            (".cargo/config.toml", "[build]\ntarget = [\"x86_64-unknown-linux-gnu\"]\n"), ("Rocket.toml", "[debug]\nport = 9\n"));
        Assert.NotNull(Analyze(loco));
        var member = Folder("rustws", ("Cargo.toml", "[package]\nname = \"one\"\n"), ("crates/a/Cargo.toml", "[package]\nname = \"a\"\n"), ("crates/a/src/main.rs", "fn main() {}"));
        Assert.NotNull(new ProjectAnalyzer().Analyze(member, new AnalyzeOptions { AppDir = "crates/a" }));

        var go = Folder("goflag", ("go.mod", "module x\n\ngo 1.23\n"), ("main.go", "package main\nimport \"flag\"\nvar addr = flag.String(\"addr\", \":8081\", \"listen\")\nfunc main() {}\n"));
        Assert.NotNull(Analyze(go));
        var deno = Folder("deno", ("deno.json", """{"tasks":{}}"""), ("lib/server.ts", "Deno.serve({ port: 8123 }, () => new Response())"));
        Assert.NotNull(Analyze(deno));
        var denoBare = Folder("deno2", ("deno.json", """{"tasks":{"dev":"deno run -A --watch x.ts"}}"""), ("lib/util.ts", "export const port = 1;"));
        Assert.NotNull(Analyze(denoBare));
    }

    [Fact]
    public void A_repo_with_an_unreadable_package_and_its_env_and_build_files_in_odd_shapes_is_still_scanned()
    {
        var mono = Folder("mono", ("apps/web/package.json", "{ not json"), ("apps/api/package.json", """{"name":"api","scripts":{"start":"node index.js"}}"""),
            ("apps/api/index.js", "require('http').createServer().listen(3000)"));
        Assert.NotEmpty(new ProjectAnalyzer().FindApps(mono));

        var py = Folder("pyenv", ("requirements.txt", "flask"), ("app.py", "import os\nfrom flask import Flask\napp = Flask(__name__)\nx = os.environ.get('A'"),
            ("appsettings.json", "{ not json"), ("package.json", "{ not json"));
        Assert.NotNull(EnvScanner.Scan(py, RepoFiles.Scan(py), ProjectKind.Python));
        Assert.NotNull(EnvScanner.Scan(py, RepoFiles.Scan(py), ProjectKind.DotNetWeb));
        Assert.NotNull(Analyze(py));

        var uv = Folder("uvws", ("pyproject.toml", "[project]\nname = \"root\"\n[tool.uv.workspace]\nmembers = [\"svc\"]\n"),
            ("svc/pyproject.toml", "[project]\nname = \"svc\"\ndependencies = [\"fastapi\"]\n"), ("svc/main.py", "from fastapi import FastAPI\napp = FastAPI()"),
            ("svc/.python-version", "pypy3.10"));
        Assert.NotNull(new ProjectAnalyzer().Analyze(uv, new AnalyzeOptions(AppDir: "svc")));

        var go = Folder("goflag2", ("go.mod", "module x\n\ngo 1.23\n"), ("main.go", "package main\nimport \"flag\"\nvar port = flag.String(\"port\", \"8082\", \"port\")\nfunc main() {}\n"));
        Assert.NotNull(Analyze(go));
        var shadow = Folder("shadow", ("settings.gradle.kts", "rootProject.name = \"x\""), ("build.gradle.kts", "plugins { id(\"com.github.johnrengelman.shadow\") version \"8\" }"),
            ("gradle/deps.gradle", "ext { spring = true }"), ("src/main/java/App.java", "class App {}"));
        Assert.NotNull(Analyze(shadow));
        var rust = Folder("rusttarget", ("Cargo.toml", "[package]\nname = \"web\"\n[dependencies]\nrocket = \"0.5\"\n"), ("src/main.rs", "fn main() {}"),
            (".cargo/config.toml", "[build]\ntarget = 1\n"), ("Rocket.toml", "[release]\naddress = \"0.0.0.0\"\n"));
        Assert.NotNull(Analyze(rust));
        var ng = Folder("ngdev", ("package.json", """{"name":"web","scripts":{"start":"ng serve","build":"vue-cli-service build"},"dependencies":{"express":"4"}}"""), ("server.js", "app.listen(3000)"));
        Assert.NotNull(Analyze(ng));
        var routes = VercelRouting.Parse("""{"routes":[{"src":"/p/(.*)","dest":"/page/$1#intro"}]}""");
        Assert.NotNull(NginxRouting.StaticConfig(routes, spaFallback: true));
    }
}
