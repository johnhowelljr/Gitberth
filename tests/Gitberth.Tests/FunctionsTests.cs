using System.Text.Json;
using System.Text.RegularExpressions;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>A site's api/ functions, as Vercel runs them: which projects get them, their addresses, nginx and the image.</summary>
public class FunctionsTests
{
    private static DetectionResult Analyze(TempRepo repo, string? appDir = null) => new ProjectAnalyzer().Analyze(repo.Root, new AnalyzeOptions(AppDir: appDir));

    private const string Hello = "export default function handler(req, res) { res.json({ ok: true }); }";

    // ---- which projects ----

    [Fact]
    public void A_static_site_with_an_api_folder_runs_its_functions_beside_its_files()
    {
        using var repo = new TempRepo().With("index.html", "<h1>hi</h1>").With("api/hello.js", Hello).With("api/_lib/db.js", "export const db = 1;")
            .With("api/.hidden.js", Hello).With("api/types.d.ts", "export type X = 1;").With("api/node_modules/x/index.js", Hello);
        var r = Analyze(repo);
        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.Equal(["api/hello.js"], r.Functions.Functions.Select(f => f.File));
        Assert.Equal("1 from api/ (Node)", r.Functions.Label);
        Assert.Contains("FROM node:24-alpine AS functions", r.Dockerfile);
        // The site's files are the app's folder: api/ (and package.json) aren't served as files.
        Assert.Contains("RUN cd /usr/share/nginx/html && rm -rf api package.json node_modules", r.Dockerfile);
        Assert.Contains("COPY --from=functions /app /srv/app", r.Dockerfile);
        Assert.Contains("location ~ \"", r.Dockerfile);
        Assert.Contains("proxy_pass http://127.0.0.1:3001;", r.Dockerfile);
        Assert.EndsWith("STOPSIGNAL SIGTERM\nCMD [\"/bin/sh\", \"/srv/gitberth/start.sh\"]\n", r.Dockerfile);
        Assert.DoesNotContain("esbuild", r.Dockerfile);
        Assert.DoesNotContain("apk add", r.Dockerfile);
        Assert.DoesNotContain("/srv/gitberth/python.py\n", r.Dockerfile);
        Assert.Contains(r.Evidence, e => e.Contains("Runs 1 function from api/ (Node) beside its files", StringComparison.Ordinal));
    }

    [Fact]
    public void A_static_site_in_public_keeps_its_files_and_a_site_without_functions_is_as_it_was()
    {
        using var repo = new TempRepo().With("public/index.html", "x").With("api/hello.js", Hello);
        var r = Analyze(repo);
        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.DoesNotContain("rm -rf api", r.Dockerfile);
        Assert.Contains("COPY public/ /usr/share/nginx/html/", r.Dockerfile);

        using var plain = new TempRepo().With("index.html", "x").With("api/_only_a_helper.js", Hello).With("api/readme.md", "docs");
        var none = Analyze(plain);
        Assert.False(none.Functions.Any);
        Assert.Equal(DockerfileTemplates.Static(""), none.Dockerfile);
    }

    [Fact]
    public void A_vite_front_end_gets_its_functions_and_a_nextjs_app_keeps_todays_server()
    {
        using var vite = new TempRepo().With("package.json", """{ "scripts": { "build": "vite build" }, "devDependencies": { "vite": "^7.0.0" } }""")
            .With("index.html", "x").With("api/hello.ts", "export default function handler(req: any, res: any) { res.json({}); }");
        var r = Analyze(vite);
        Assert.Equal(ProjectKind.NodeSpa, r.Kind);
        Assert.Equal("1 from api/ (Node)", r.Functions.Label);
        Assert.Contains("COPY --from=build /app/dist/ /usr/share/nginx/html/", r.Dockerfile);
        Assert.DoesNotContain("rm -rf api", r.Dockerfile);
        // The app's own install, again on Alpine for the functions, then esbuild for its TypeScript.
        Assert.Matches(new Regex(@"FROM node:24-alpine AS functions\nWORKDIR /app\nCOPY \. \.\n# gitberth:build-args\nRUN --mount=type=cache,id=npm,target=/root/\.npm npm install\n"), r.Dockerfile);
        Assert.Contains("npx --yes esbuild@0.25 'api/hello.ts' --bundle --platform=node --packages=external --format=cjs --target=node24 --outdir=. --outbase=. --entry-names='[dir]/[name].gitberth' --out-extension:.js=.cjs", r.Dockerfile);
        Assert.Equal("api/hello.gitberth.cjs", r.Functions.Functions[0].Load);

        using var next = new TempRepo().With("package.json", """{ "scripts": { "build": "next build", "start": "next start" }, "dependencies": { "next": "^16.0.0" } }""")
            .With("api/hello.js", Hello);
        var n = Analyze(next);
        Assert.Equal(ProjectKind.NextJs, n.Kind);
        Assert.False(n.Functions.Any);
        Assert.DoesNotContain("functions", n.Dockerfile);
    }

    [Fact]
    public void A_package_json_with_no_framework_and_nothing_that_starts_a_server_is_a_site_with_functions()
    {
        using var repo = new TempRepo().With("package.json", """{ "scripts": { "start": "vercel dev" }, "dependencies": { "ms": "^2.1.3" } }""")
            .With("index.html", "x").With("api/hello.js", Hello);
        var r = Analyze(repo);
        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.Equal(80, r.ContainerPort);
        Assert.Contains("COPY ./ /usr/share/nginx/html/", r.Dockerfile);
        Assert.Contains("rm -rf api package.json node_modules", r.Dockerfile);
        Assert.Contains("npm install", r.Dockerfile);
        Assert.Contains(r.Evidence, e => e.StartsWith("No framework, so the app's folder is served as files by nginx", StringComparison.Ordinal));

        // public/ when there is one, and a build script runs first.
        using var built = new TempRepo().With("package.json", """{ "scripts": { "build": "node build.mjs" } }""").With("public/index.html", "x").With("api/hello.js", Hello);
        var b = Analyze(built);
        Assert.Equal(ProjectKind.NodeSpa, b.Kind);
        Assert.Contains("RUN npm run build", b.Dockerfile);
        Assert.Contains("COPY --from=build /app/public/ /usr/share/nginx/html/", b.Dockerfile);

        // A server that starts itself stays one: its api/ folder is its own code.
        using var server = new TempRepo().With("package.json", """{ "scripts": { "start": "node server.js" } }""").With("server.js", "require('http').createServer().listen(3000)")
            .With("api/users.js", "module.exports = {}");
        var s = Analyze(server);
        Assert.Equal(ProjectKind.NodeServer, s.Kind);
        Assert.False(s.Functions.Any);
    }

    // ---- addresses ----

    private static FunctionSet Set(params string[] files) => ApiFunctions.From(files, null, null);

    private static string? Answering(FunctionSet set, string path) => set.Functions.FirstOrDefault(f => Regex.IsMatch(path, f.Pattern))?.File;

    [Fact]
    public void Addresses_go_to_the_exact_file_then_a_part_then_a_catch_all_then_an_optional_one()
    {
        var set = Set("api/[[...all]].js", "api/[...slug].js", "api/[id].js", "api/hello.js", "api/index.js", "api/users/[id].ts", "api/users/index.ts", "api/users/me.ts",
            "api/py/hello.py");
        // Segment by segment, a name before a part; when one address is the start of another, the shorter first.
        Assert.Equal(["api/index.js", "api/hello.js", "api/users/index.ts", "api/py/hello.py", "api/users/me.ts", "api/users/[id].ts", "api/[id].js", "api/[...slug].js", "api/[[...all]].js"],
            set.Functions.Select(f => f.File));
        Assert.Equal("api/hello.js", Answering(set, "/api/hello"));
        Assert.Equal("api/hello.js", Answering(set, "/api/hello.js"));
        Assert.Equal("api/hello.js", Answering(set, "/api/hello/"));
        Assert.Equal("api/index.js", Answering(set, "/api"));
        Assert.Equal("api/index.js", Answering(set, "/api/index.js"));
        Assert.Equal("api/users/index.ts", Answering(set, "/api/users"));
        Assert.Equal("api/users/me.ts", Answering(set, "/api/users/me"));
        Assert.Equal("api/users/[id].ts", Answering(set, "/api/users/42"));
        Assert.Equal("api/[id].js", Answering(set, "/api/other"));
        Assert.Equal("api/[...slug].js", Answering(set, "/api/a/b/c"));
        Assert.Equal("api/py/hello.py", Answering(set, "/api/py/hello"));
        Assert.Null(Answering(set, "/apix"));
        Assert.Null(Answering(set, "/other/api/hello"));

        var users = set.Functions.Single(f => f.File == "api/users/[id].ts");
        Assert.Equal("/api/users/:id", users.Route);
        Assert.Equal([new FunctionParam("id", false, false)], users.Params);
        Assert.Equal("/api/:slug+", set.Functions.Single(f => f.File == "api/[...slug].js").Route);
        Assert.Equal("/api/:all*", set.Functions.Single(f => f.File == "api/[[...all]].js").Route);
        // The optional catch-all answers its folder too, when nothing else does.
        Assert.Equal("api/[[...all]].js", Answering(Set("api/[[...all]].js"), "/api"));
        Assert.Matches(new Regex("^/api$"), "/api");
    }

    [Fact]
    public void Names_that_cant_go_in_an_address_and_two_files_for_one_address_are_left_out_with_why()
    {
        var set = Set("api/hello.js", "api/hello.ts", "api/bad name.js", "api/[[id]].js", "api/main.go", "api/app.rb", "api/hello.gitberth.cjs",
            "api/users/[id].js", "api/users/[name].js");
        Assert.Equal(["api/hello.js", "api/users/[id].js"], set.Functions.Select(f => f.File));
        Assert.Contains("Skipped: api/hello.ts: api/hello.js answers at the same address.", set.Notes);
        Assert.Contains("Skipped: api/users/[name].js: api/users/[id].js answers at the same address.", set.Notes);
        Assert.Contains(set.Notes, n => n.StartsWith("Skipped: api/bad name.js: its name has characters", StringComparison.Ordinal));
        Assert.Contains(set.Notes, n => n.StartsWith("Skipped: api/[[id]].js:", StringComparison.Ordinal));
        Assert.Contains("Not run: api/app.rb, api/main.go: Go and Ruby functions don't run on Gitberth yet.", set.Notes);
    }

    [Fact]
    public void MaxDuration_comes_from_the_functions_own_config_else_vercel_json_else_the_default()
    {
        using var repo = new TempRepo().With("index.html", "x")
            .With("api/own.js", "export const config = { maxDuration: 30 };\nexport default function h(req, res) { res.end(); }")
            .With("api/next.ts", "export const maxDuration = 45;\nexport default function h(req: any, res: any) { res.end(); }")
            .With("api/slow.js", Hello).With("api/fast.js", Hello).With("api/deep/x.js", Hello)
            .With("vercel.json", """{ "functions": { "api/own.js": { "maxDuration": 5 }, "api/slow.js": { "maxDuration": 60 }, "api/deep/**/*.js": { "maxDuration": 90 }, "api/fast.js": { "maxDuration": 99999 } } }""");
        var r = Analyze(repo);
        int? Of(string file) => r.Functions.Functions.Single(f => f.File == file).MaxDuration;
        Assert.Equal(30, Of("api/own.js"));
        Assert.Equal(45, Of("api/next.ts"));
        Assert.Equal(60, Of("api/slow.js"));
        Assert.Equal(90, Of("api/deep/x.js"));
        Assert.Null(Of("api/fast.js"));
        Assert.Contains(r.Functions.Notes, n => n.StartsWith("Skipped: the maxDuration of api/fast.js in vercel.json", StringComparison.Ordinal));
        using var manifest = JsonDocument.Parse(r.Functions.Manifest());
        Assert.Equal(300, manifest.RootElement.GetProperty("maxDuration").GetInt32());
        Assert.Equal(4608 * 1024, manifest.RootElement.GetProperty("bodyLimit").GetInt32());
        Assert.Equal(60, manifest.RootElement.GetProperty("functions").EnumerateArray().Single(f => f.GetProperty("file").GetString() == "api/slow.js").GetProperty("maxDuration").GetInt32());
    }

    // ---- nginx ----

    [Fact]
    public void Functions_come_before_the_files_and_the_rewrites_so_a_fallback_never_takes_them()
    {
        var rules = VercelRouting.Parse("""
            { "rewrites": [ { "source": "/alias", "destination": "/api/hello" }, { "source": "/(.*)", "destination": "/index.html" } ],
              "redirects": [ { "source": "/old", "destination": "/api/hello" } ],
              "headers": [ { "source": "/api/(.*)", "headers": [ { "key": "X-Fn", "value": "yes" }, { "key": "Set-Cookie", "value": "a=1" } ] } ] }
            """);
        var conf = NginxRouting.StaticConfig(rules, spaFallback: true, Set("api/hello.js", "api/users/[id].ts"));
        var fn = conf.IndexOf("location ~ \"", StringComparison.Ordinal);
        Assert.True(fn > 0 && fn < conf.IndexOf("location / {", StringComparison.Ordinal), conf);
        // Redirects and header values are set at the server's level, before any location: they apply to functions too.
        Assert.True(conf.IndexOf("return 308", StringComparison.Ordinal) < fn, conf);
        // The rewrites are tried only once the files have nothing; a rewrite to a function's address finds its location.
        Assert.Contains("location @gb_rw {", conf);
        Assert.Contains("rewrite ^ \"/api/hello\" last;", conf);
        Assert.Contains("^(?:/api/(?:hello/?|hello\\\\.js)|/api/users/([^/]+)/?)$", conf);
        Assert.Contains("client_max_body_size 4608k;", conf);
        Assert.Contains("proxy_set_header X-Forwarded-For $gb_fn_ip;", conf);
        Assert.Contains("proxy_set_header X-Vercel-IP-Country $http_cf_ipcountry;", conf);
        Assert.Contains("map $http_cf_connecting_ip $gb_fn_ip {", conf);
        // A rule's header takes the place of the function's own; Set-Cookie is added to the function's.
        Assert.Contains("proxy_hide_header X-Fn;", conf);
        Assert.Matches(new Regex(@"map \$gb_hd0_1 \$gb_fnh1 \{\n    volatile;\n    """" \$upstream_http_x_fn;\n    default \$gb_hd0_1;\n\}"), conf);
        Assert.DoesNotContain("proxy_hide_header Set-Cookie;", conf);
        Assert.Contains("add_header Set-Cookie $gb_hd0_2 always;", conf);

        // With no routing, the single-page fallback still serves index.html for anything that isn't a function or a file.
        var plain = NginxRouting.StaticConfig(RoutingRules.None, spaFallback: true, Set("api/hello.js"));
        Assert.Contains("try_files $uri $uri/index.html $uri/ /index.html;", plain);
        Assert.DoesNotContain("add_header", plain);
    }

    // ---- the image ----

    [Fact]
    public void Python_functions_get_python_and_their_requirements_and_both_kinds_share_the_image()
    {
        using var py = new TempRepo().With("index.html", "x").With("api/hello.py", "class handler: pass").With("requirements.txt", "flask>=3\n");
        var r = Analyze(py);
        Assert.Equal("1 from api/ (Python)", r.Functions.Label);
        Assert.Contains("apk add --no-cache python3 py3-pip && pip install --break-system-packages --root-user-action=ignore -r /srv/app/requirements.txt", r.Dockerfile);
        Assert.Contains("COPY <<'GITBERTH_EOF' /srv/gitberth/python.py", r.Dockerfile);
        Assert.DoesNotContain("esbuild", r.Dockerfile);

        using var both = new TempRepo().With("index.html", "x").With("api/a.ts", Hello).With("api/b.py", "app = None")
            .With("pyproject.toml", "[project]\nname = \"x\"\ndependencies = [\"fastapi>=0.115\", \"httpx\"]\n");
        var b = Analyze(both);
        Assert.Equal("2 from api/ (Node, Python)", b.Functions.Label);
        Assert.Contains("COPY <<'GITBERTH_EOF' /srv/gitberth/requirements.txt\nfastapi>=0.115\nhttpx\nGITBERTH_EOF", b.Dockerfile);
        Assert.Contains("-r /srv/gitberth/requirements.txt", b.Dockerfile);
        Assert.Contains("esbuild@0.25 'api/a.ts'", b.Dockerfile);

        // An app in a folder: its own copy in the image is under its folder.
        using var sub = new TempRepo().With("web/index.html", "x").With("web/api/hello.js", Hello);
        var s = Analyze(sub, "web");
        Assert.Contains("\"root\": \"/srv/app\"", s.Dockerfile);
    }

    [Fact]
    public void The_image_runs_the_functions_server_and_the_deploy_log_folds_gitberths_own_files()
    {
        using var repo = new TempRepo().With("index.html", "x").With("api/hello.js", Hello).With("api/x.py", "app = None");
        var r = Analyze(repo);
        Assert.Contains("COPY <<'GITBERTH_EOF' /srv/gitberth/functions.mjs\n" + FunctionsRuntime.Server.TrimEnd('\n') + "\nGITBERTH_EOF", r.Dockerfile);
        Assert.Contains("COPY <<'GITBERTH_EOF' /srv/gitberth/start.sh\n", r.Dockerfile);
        Assert.Contains("COPY --from=node:24-alpine /usr/lib/libstdc++.so.6* /usr/lib/libgcc_s.so.1 /srv/gitberth/lib/", r.Dockerfile);
        Assert.Contains("RUN nginx -t", r.Dockerfile);
        // No line of Gitberth's own files is a Dockerfile instruction Gitberth would fill in or a heredoc's end.
        foreach (var file in new[] { FunctionsRuntime.Server, FunctionsRuntime.Python, FunctionsRuntime.Start })
            Assert.DoesNotContain(file.Split('\n'), l => l.Trim() is DockerfileMarkers.BuildArgs or DockerfileMarkers.Volumes or FunctionsRuntime.HeredocEnd
                || l.TrimStart().StartsWith("RUN ", StringComparison.OrdinalIgnoreCase) || l.TrimStart().StartsWith("CMD ", StringComparison.OrdinalIgnoreCase));
        var log = DockerfileTemplates.ForLog(r.Dockerfile!).ToList();
        Assert.True(log.Count < 200, $"{log.Count} lines");
        Assert.Contains(log, l => l.StartsWith("… (", StringComparison.Ordinal) && l.EndsWith("lines of Gitberth's own, the same in every site with functions)", StringComparison.Ordinal));
        // The manifest stays in the log: it's the site's own.
        Assert.Contains(log, l => l.Contains("\"file\": \"api/hello.js\"", StringComparison.Ordinal));
        // A start command of its own still takes the place of the entry, and leaves the heredocs alone.
        var own = DockerfileTemplates.WithStartCommand(r.Dockerfile!, "nginx -g 'daemon off;'");
        Assert.Single(Regex.Matches(own, "^CMD ", RegexOptions.Multiline));
    }

    /// <summary>For a look at the real thing: GITBERTH_FN_OUT=&lt;folder&gt; writes the end-to-end sample's Dockerfile there.</summary>
    [Fact]
    public void Writes_the_end_to_end_samples_dockerfile_when_asked()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Gitberth.slnx"))) root = Path.GetDirectoryName(root)!;
        var sample = Path.Combine(root, "tests", "e2e", "apps", "functions");
        var r = new ProjectAnalyzer().Analyze(sample);
        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.Equal(13, r.Functions.Functions.Count);
        if (Environment.GetEnvironmentVariable("GITBERTH_FN_OUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "Dockerfile"), DockerfileMarkers.Expand(r.Dockerfile!, [], []));
            File.WriteAllText(Path.Combine(output, "Dockerfile.dockerignore"), r.DockerIgnore ?? "");
        }
    }
}
