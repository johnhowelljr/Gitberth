using Gitberth.Apps;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.MoveIn;

namespace Gitberth.Tests;

/// <summary>
/// An app's build settings (Move in, the Settings tab's Build and start): their JSON, and how every deploy's analysis uses
/// them where the repo doesn't say: Node's install, build and output, the Node version, a start command in any Dockerfile
/// Gitberth writes, a Procfile process in any language, a Dockerfile of the repo's, Railpack's own settings, and routing.
/// </summary>
public sealed class BuildSettingsTests
{
    private static DetectionResult Analyze(TempRepo repo, BuildSettings? build, string? appDir = null) =>
        new ProjectAnalyzer().Analyze(repo.Root, new AnalyzeOptions(AppDir: appDir, Build: build));

    private const string ExpressPackage = """{ "name": "shop", "scripts": { "start": "node server.js", "build": "tsc" }, "dependencies": { "express": "^5.1.0" } }""";

    private const string VitePackage = """{ "name": "site", "scripts": { "build": "vite build" }, "dependencies": { "react": "^19.0.0" }, "devDependencies": { "vite": "^7.0.0" } }""";

    private const string GoMain = """
        package main

        import (
        	"net/http"
        	"os"
        )

        func main() {
        	http.ListenAndServe(":"+os.Getenv("PORT"), nil)
        }
        """;

    // The last stage's lines (after its FROM), for what starts it.
    private static List<string> LastStage(string dockerfile)
    {
        var lines = dockerfile.Replace("\r\n", "\n").Split('\n').ToList();
        return lines.Skip(lines.FindLastIndex(l => l.StartsWith("FROM ", StringComparison.Ordinal))).ToList();
    }

    // ---- the JSON ----

    [Fact]
    public void The_json_holds_only_what_is_set_and_nothing_at_all_when_nothing_is()
    {
        Assert.Null(BuildSettings.ToJson(null));
        Assert.Null(BuildSettings.ToJson(new BuildSettings()));
        Assert.Null(BuildSettings.ToJson(new BuildSettings { StartCommand = "   ", Process = "" }));

        var json = BuildSettings.ToJson(new BuildSettings { InstallCommand = " npm ci ", StartCommand = "node server.js", NodeVersion = "22" });
        Assert.Equal("""{"installCommand":"npm ci","startCommand":"node server.js","nodeVersion":"22"}""", json);
        Assert.Equal(new BuildSettings { InstallCommand = "npm ci", StartCommand = "node server.js", NodeVersion = "22" }, BuildSettings.FromJson(json));
    }

    [Fact]
    public void Json_that_cant_be_read_is_no_settings_and_blank_values_are_unset()
    {
        Assert.True(BuildSettings.FromJson(null).IsEmpty);
        Assert.True(BuildSettings.FromJson("not json").IsEmpty);
        Assert.True(BuildSettings.FromJson("""["a"]""").IsEmpty);
        var read = BuildSettings.FromJson("""{"buildCommand":"  ","outputDirectory":" dist ","routing":"{\"redirects\":[]}"}""");
        Assert.Null(read.BuildCommand);
        Assert.Equal("dist", read.OutputDirectory);
        Assert.Equal("""{"redirects":[]}""", read.Routing);
    }

    [Fact]
    public void Where_an_app_moved_in_from_reads_back_and_makes_its_pages_line()
    {
        var at = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Unspecified);
        var json = MovedFrom.ToJson(new MovedFrom(HostKind.Vercel, "shop", null, at));
        Assert.Equal(new MovedFrom(HostKind.Vercel, "shop", null, at), MovedFrom.FromJson(json));
        Assert.Equal("Moved in from Vercel (project shop) on 16 December", MovedFrom.FromJson(json)!.Line(new DateTime(2026, 12, 20)));
        Assert.Equal("Moved in from Railway (project shop, service api) on 16 December 2026",
            new MovedFrom(HostKind.Railway, "shop", "api", at).Line(new DateTime(2027, 1, 2)));
        Assert.Equal("Moved in from Fly.io (app shop-api) on 16 December", new MovedFrom(HostKind.Fly, "shop-api", "shop-api", at).Line(at));
        Assert.Null(MovedFrom.FromJson(null));
        Assert.Null(MovedFrom.FromJson("{"));
        Assert.Null(MovedFrom.ToJson(null));
    }

    // ---- Node: install, build, output, framework, version ----

    [Fact]
    public void A_node_app_without_a_vercel_json_installs_and_builds_with_its_settings_and_says_so()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("package-lock.json", "{}").With("server.js", "require('express')().listen(process.env.PORT)");
        var r = Analyze(repo, new BuildSettings { InstallCommand = "npm ci --omit=optional", BuildCommand = "npm run compile" });

        Assert.Equal(ProjectKind.NodeServer, r.Kind);
        Assert.Contains("RUN --mount=type=cache,id=npm,target=/root/.npm npm ci --omit=optional", r.Dockerfile);
        Assert.Contains("RUN npm run compile", r.Dockerfile);
        Assert.DoesNotContain("RUN npm run build", r.Dockerfile);
        Assert.Contains("Installs with the install command in its build settings, `npm ci --omit=optional`", r.Evidence);
        Assert.Contains("Builds with the build command in its build settings, `npm run compile`", r.Evidence);
        Assert.Equal(r.SettingsUsed, r.Evidence.Where(e => e.Contains("build settings", StringComparison.Ordinal)).ToList());
        Assert.DoesNotContain(r.Evidence, e => e.Contains("vercel.json", StringComparison.Ordinal));
    }

    [Fact]
    public void A_vercel_json_wins_and_the_settings_fill_in_only_what_it_doesnt_say()
    {
        using var repo = new TempRepo()
            .With("package.json", VitePackage)
            .With("vercel.json", """{ "buildCommand": "vite build --mode production" }""");
        var r = Analyze(repo, new BuildSettings { BuildCommand = "npm run other", OutputDirectory = "public/build", Framework = "vite" });

        Assert.Equal(ProjectKind.NodeSpa, r.Kind);
        Assert.Contains("RUN vite build --mode production", r.Dockerfile);
        Assert.DoesNotContain("npm run other", r.Dockerfile);
        Assert.Contains("COPY --from=build /app/public/build/ /usr/share/nginx/html/", r.Dockerfile);
        Assert.Contains("Builds the way its vercel.json says", r.Evidence);
        Assert.Contains("Its output folder, public/build/, comes from its build settings", r.Evidence);
        Assert.Contains(r.Evidence, e => e.StartsWith("Its framework, vite, comes from its build settings", StringComparison.Ordinal));

        // Without settings the vercel.json alone says, as before.
        var alone = Analyze(repo, null);
        Assert.Contains("COPY --from=build /app/dist/ /usr/share/nginx/html/", alone.Dockerfile);
        Assert.Empty(alone.SettingsUsed);
    }

    [Fact]
    public void Its_node_version_is_used_only_when_the_repo_pins_none()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        var r = Analyze(repo, new BuildSettings { NodeVersion = "20" });
        Assert.Contains("FROM node:20-slim", r.Dockerfile);
        Assert.Contains("Node 20 (its build settings)", r.Evidence);
        Assert.Contains("Node 20 (its build settings)", r.SettingsUsed);

        repo.With(".nvmrc", "22\n");
        var pinned = Analyze(repo, new BuildSettings { NodeVersion = "20" });
        Assert.Contains("FROM node:22-slim", pinned.Dockerfile);
        Assert.Contains("Node 22 (.nvmrc: 22)", pinned.Evidence);
        Assert.Empty(pinned.SettingsUsed);
    }

    [Fact]
    public void What_the_repo_decides_whatever_its_settings_say_is_kept_for_the_deploys_log()
    {
        List<string> Says(TempRepo repo, BuildSettings? settings = null)
        {
            var r = Analyze(repo, settings);
            Assert.All(r.RepoSays, l => Assert.Contains(l, r.Evidence));
            return r.RepoSays;
        }

        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        // Gitberth's own default, and the app's settings: those can be changed in Gitberth.
        Assert.Empty(Says(repo));
        Assert.Empty(Says(repo, new BuildSettings { NodeVersion = "20", InstallCommand = "npm install" }));

        repo.With(".nvmrc", "v22.11.0\n");
        Assert.Equal(["Node 22 (.nvmrc: v22.11.0)"], Says(repo, new BuildSettings { NodeVersion = "20" }));
        Assert.Equal(".nvmrc", RepoWords.NodeFile(Says(repo)[0]));

        using var engines = new TempRepo().With("package.json", """{ "name": "shop", "scripts": { "start": "node server.js" }, "engines": { "node": "22.x" } }""").With("server.js", "x");
        Assert.Equal("engines.node", RepoWords.NodeFile(Assert.Single(Says(engines))));

        // Its vercel.json's install command, alone and beside a build command of the app's settings.
        using var vercel = new TempRepo().With("package.json", VitePackage).With("vercel.json", """{ "installCommand": "npm install --force" }""");
        Assert.Equal([RepoWords.VercelInstallsAndBuilds], Says(vercel, new BuildSettings { InstallCommand = "npm install" }));
        Assert.Equal([RepoWords.VercelInstalls], Says(vercel, new BuildSettings { BuildCommand = "npm run build" }));

        // The rest of the repo it uses is installed its own way.
        using var others = new TempRepo()
            .With("package.json", """{ "scripts": { "start": "node server.js", "build": "cd admin && npm run build" } }""").With("server.js", "x")
            .With("admin/package.json", """{ "scripts": { "build": "tsc" } }""");
        Assert.StartsWith(RepoWords.OthersInstall + "admin/, ", Assert.Single(Says(others)));
    }

    [Theory]
    [InlineData("Node 18 (.nvmrc: v18.20.4)", ".nvmrc")]
    [InlineData("Node 18 (.node-version: 18)", ".node-version")]
    [InlineData("Node 18 (engines.node: 18.x)", "engines.node")]
    [InlineData("Node 24 (Gitberth's default)", null)]
    [InlineData("Node 20 (its build settings)", null)]
    [InlineData("It says Node 18 (.nvmrc: v18.20.4)", null)]
    public void The_file_that_says_its_node_version_is_read_back_from_the_log(string line, string? file) => Assert.Equal(file, RepoWords.NodeFile(line));

    [Fact]
    public void A_node_version_file_of_many_lines_is_one_line_of_the_log()
    {
        var line = RepoWords.Node(22, ".nvmrc: 22\r\n# " + new string('x', 200));

        Assert.DoesNotContain('\n', line);
        Assert.InRange(line.Length, 60, 100);
        Assert.Equal(".nvmrc", RepoWords.NodeFile(line));
    }

    // ---- the start command, in every Dockerfile Gitberth writes ----

    [Fact]
    public void A_node_servers_start_command_is_its_cmd_through_a_shell_and_its_env_stays()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        var r = Analyze(repo, new BuildSettings { StartCommand = "node dist/main.js --port $PORT" });

        var last = LastStage(r.Dockerfile!);
        Assert.Equal("""CMD ["sh", "-c", "node dist/main.js --port $PORT"]""", Assert.Single(last, l => l.StartsWith("CMD", StringComparison.Ordinal)));
        Assert.Contains(last, l => l.StartsWith("ENV NODE_ENV=production HOST=0.0.0.0 PORT=", StringComparison.Ordinal));
        Assert.DoesNotContain(last, l => l.StartsWith("ENTRYPOINT", StringComparison.Ordinal));
        Assert.Contains("Starts with the start command in its build settings", r.Evidence);
        Assert.Contains("Starts with the start command in its build settings", r.SettingsUsed);
    }

    [Fact]
    public void A_python_apps_start_command_takes_the_place_of_its_own()
    {
        using var repo = new TempRepo().With("requirements.txt", "flask\n").With("app.py", "from flask import Flask\napp = Flask(__name__)\n");
        var before = Analyze(repo, null);
        Assert.Equal(ProjectKind.Python, before.Kind);

        var r = Analyze(repo, new BuildSettings { StartCommand = "gunicorn app:app --bind 0.0.0.0:$PORT" });
        var last = LastStage(r.Dockerfile!);
        Assert.Equal("""CMD ["sh", "-c", "gunicorn app:app --bind 0.0.0.0:$PORT"]""", Assert.Single(last, l => l.StartsWith("CMD", StringComparison.Ordinal)));
        // What the template set (its ENV, the port) is still there.
        Assert.Equal(before.ContainerPort, r.ContainerPort);
        Assert.Equal(LastStage(before.Dockerfile!).Where(l => l.StartsWith("ENV", StringComparison.Ordinal)), last.Where(l => l.StartsWith("ENV", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_go_apps_start_command_is_its_last_stages_cmd()
    {
        using var repo = new TempRepo().With("go.mod", "module example.com/hello\n\ngo 1.26\n").With("main.go", GoMain);
        var r = Analyze(repo, new BuildSettings { StartCommand = "./app --serve" });

        Assert.Equal(ProjectKind.Go, r.Kind);
        var last = LastStage(r.Dockerfile!);
        Assert.Equal("""CMD ["sh", "-c", "./app --serve"]""", Assert.Single(last, l => l.StartsWith("CMD", StringComparison.Ordinal)));
        // The build stage is as it was.
        Assert.Contains("FROM golang:1.26 AS build", r.Dockerfile);
    }

    [Fact]
    public void A_static_sites_start_command_runs_in_its_nginx_image_and_its_nginx_config_is_untouched()
    {
        using var repo = new TempRepo().With("index.html", "<h1>hi</h1>");
        var r = Analyze(repo, new BuildSettings { StartCommand = "nginx -g 'daemon off;'" });

        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.Contains("FROM nginx:stable-alpine", r.Dockerfile);
        Assert.EndsWith("""CMD ["sh", "-c", "nginx -g 'daemon off;'"]""" + "\n", r.Dockerfile);
        // The heredoc that writes nginx's config is the config's, not the Dockerfile's.
        Assert.Contains("try_files $uri $uri.html $uri/ =404;", r.Dockerfile);
    }

    [Fact]
    public void A_front_end_with_a_start_command_is_built_and_run_in_one_stage_as_a_node_server()
    {
        using var repo = new TempRepo().With("package.json", VitePackage);
        var r = Analyze(repo, new BuildSettings { StartCommand = "npx serve -s dist -l $PORT" });

        Assert.Equal(ProjectKind.NodeServer, r.Kind);
        Assert.Equal(ProjectAnalyzer.OwnStartPort, r.ContainerPort);
        Assert.DoesNotContain("nginx", r.Dockerfile);
        Assert.Single(r.Dockerfile!.Split('\n'), l => l.StartsWith("FROM ", StringComparison.Ordinal));
        Assert.EndsWith("""CMD ["sh", "-c", "npx serve -s dist -l $PORT"]""" + "\n", r.Dockerfile);
    }

    [Fact]
    public void A_line_break_in_a_start_command_goes_into_the_cmd_as_its_json_escape()
    {
        var dockerfile = DockerfileTemplates.WithStartCommand("FROM alpine:3\nENTRYPOINT [\"x\"]\nCMD [\"y\"]\n", "a\nb \"c\"");
        Assert.Equal("FROM alpine:3\nCMD [\"sh\", \"-c\", \"a\\nb \\\"c\\\"\"]\n", dockerfile);
    }

    // ---- a Procfile process, in every language ----

    [Fact]
    public void A_node_app_runs_the_procfile_line_of_its_process()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x")
            .With("Procfile", "web: node server.js\nworker: node jobs/worker.js --queue default\n");
        var r = Analyze(repo, new BuildSettings { Process = "worker" });

        Assert.EndsWith("""CMD ["sh", "-c", "node jobs/worker.js --queue default"]""" + "\n", r.Dockerfile);
        Assert.Contains("Starts with the Procfile's worker process, `node jobs/worker.js --queue default`, as its build settings say", r.Evidence);
        Assert.Null(r.SettingsProblem);

        // A start command wins over the process.
        var own = Analyze(repo, new BuildSettings { Process = "worker", StartCommand = "node other.js" });
        Assert.EndsWith("""CMD ["sh", "-c", "node other.js"]""" + "\n", own.Dockerfile);
    }

    [Fact]
    public void A_go_app_in_a_subfolder_runs_the_procfile_line_of_its_folder()
    {
        using var repo = new TempRepo().With("api/go.mod", "module example.com/api\n\ngo 1.26\n").With("api/main.go", GoMain)
            .With("api/Procfile", "clock: ./app --clock\n");
        var r = Analyze(repo, new BuildSettings { Process = "clock" }, appDir: "api");

        Assert.Equal(ProjectKind.Go, r.Kind);
        Assert.EndsWith("""CMD ["sh", "-c", "./app --clock"]""" + "\n", r.Dockerfile);
        Assert.Contains("Starts with api/Procfile's clock process, `./app --clock`, as its build settings say", r.Evidence);
    }

    [Fact]
    public void A_procfile_without_the_process_or_no_procfile_at_all_is_a_problem_that_names_it()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x").With("Procfile", "web: node server.js\n");
        var missing = Analyze(repo, new BuildSettings { Process = "worker" });
        Assert.Equal("Its build settings run the worker process, but the Procfile has no worker line. Add one, like `worker: <command>`, or set the start command.", missing.SettingsProblem);
        Assert.Contains(missing.SettingsProblem, missing.Warnings);

        using var none = new TempRepo().With("go.mod", "module example.com/hello\n\ngo 1.26\n").With("main.go", GoMain);
        var noFile = Analyze(none, new BuildSettings { Process = "worker" });
        Assert.StartsWith("Its build settings run the worker process, but there's no Procfile", noFile.SettingsProblem);
    }

    [Fact]
    public void The_web_process_with_no_procfile_starts_as_detected()
    {
        // Heroku runs a buildpack's own web process when the repo has no Procfile, and its API can't say which it was: the
        // web process is the default one, so with no Procfile the app starts as detection says, and nothing stops it.
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        var detected = Analyze(repo, null);
        var r = Analyze(repo, new BuildSettings { Process = "web" });

        Assert.Null(r.SettingsProblem);
        Assert.True(r.CanBuild);
        Assert.Equal((detected.Kind, detected.ContainerPort, detected.Dockerfile), (r.Kind, r.ContainerPort, r.Dockerfile));
        Assert.Contains("There's no Procfile, so its web process (in its build settings) starts as detected", r.SettingsUsed);

        // A front end keeps its own build: no one-stage server for a start command it doesn't have.
        using var site = new TempRepo().With("package.json", VitePackage);
        var siteDetected = Analyze(site, null);
        var siteWeb = Analyze(site, new BuildSettings { Process = "web", InstallCommand = "npm install" });
        Assert.Equal((siteDetected.Kind, siteDetected.ContainerPort), (siteWeb.Kind, siteWeb.ContainerPort));
        Assert.Null(siteWeb.SettingsProblem);

        // The repo's own Dockerfile (start = its command) and Railpack (no RAILPACK_START_CMD) take nothing from it either.
        Assert.Equal((null, null, null), ProjectAnalyzer.StartFor(repo.Root, "", new BuildSettings { Process = "web" }));
        using var quiet = new DeployLog(Path.Combine(repo.Root, "q.log"), new LiveLogHub().Open(3), []);
        Assert.Empty(DeployPipeline.WithBuildSettings([], new BuildSettings { Process = "web" }, repo.Root, "", quiet));

        // Any other process with no Procfile still stops it, with the plain message; so does a Procfile without a web line.
        Assert.StartsWith("Its build settings run the worker process, but there's no Procfile", Analyze(repo, new BuildSettings { Process = "worker" }).SettingsProblem);
        repo.With("Procfile", "worker: node jobs.js\n");
        Assert.Equal("Its build settings run the web process, but the Procfile has no web line. Add one, like `web: <command>`, or set the start command.",
            Analyze(repo, new BuildSettings { Process = "web" }).SettingsProblem);
    }

    [Fact]
    public void A_python_app_running_its_procfiles_web_process_leaves_the_release_line_to_its_release_command()
    {
        // Detection alone runs the Procfile's release line before the web process at every start; with the process in its
        // build settings the CMD is that process's line only: Move in made the release line the app's release command.
        using var repo = new TempRepo().With("requirements.txt", "flask\ngunicorn\n").With("app.py", "from flask import Flask\napp = Flask(__name__)\n")
            .With("Procfile", "web: gunicorn app:app --bind 0.0.0.0:$PORT\nrelease: python seed.py\n");
        Assert.Contains("python seed.py", Analyze(repo, null).Dockerfile);

        var r = Analyze(repo, new BuildSettings { Process = "web" });
        Assert.Equal("""CMD ["sh", "-c", "gunicorn app:app --bind 0.0.0.0:$PORT"]""", Assert.Single(LastStage(r.Dockerfile!), l => l.StartsWith("CMD", StringComparison.Ordinal)));
        Assert.DoesNotContain("python seed.py", r.Dockerfile);
    }

    // ---- a Dockerfile of the repo's ----

    [Fact]
    public void The_dockerfile_its_settings_name_is_built_as_it_is_from_the_apps_folder()
    {
        using var repo = new TempRepo()
            .With("web/package.json", ExpressPackage).With("web/server.js", "x")
            .With("web/docker/Dockerfile.prod", "FROM node:24-slim\nWORKDIR /app\nCOPY package.json server.js ./\nEXPOSE 4000\nCMD [\"node\", \"server.js\"]\n");
        var r = Analyze(repo, new BuildSettings { DockerfilePath = "docker/Dockerfile.prod" }, appDir: "web");

        Assert.Equal(ProjectKind.Dockerfile, r.Kind);
        Assert.Equal("web/docker/Dockerfile.prod", r.RepoDockerfile);
        Assert.Equal("web", r.BuildContext);
        Assert.Equal(4000, r.ContainerPort);
        Assert.Contains("Builds with web/docker/Dockerfile.prod, the Dockerfile its build settings name; it's used as-is", r.SettingsUsed);
    }

    [Fact]
    public void A_dockerfile_that_isnt_there_or_climbs_out_of_the_repo_is_a_problem()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        Assert.Equal("Its build settings build it with docker/Dockerfile, which isn't in the repo. Add it, or change the Dockerfile in its build settings.",
            Analyze(repo, new BuildSettings { DockerfilePath = "docker/Dockerfile" }).SettingsProblem);
        Assert.Equal("Its build settings can't be used. The Dockerfile path must be a file inside the app's folder, like docker/Dockerfile.",
            Analyze(repo, new BuildSettings { DockerfilePath = "../../etc/passwd" }).SettingsProblem);
        Assert.False(Analyze(repo, new BuildSettings { DockerfilePath = "nope" }).CanBuild);
        // A path from the app's folder with a leading slash or Windows' separators is the same file.
        repo.With("docker/Dockerfile", "FROM node:24-slim\nEXPOSE 3000\n");
        Assert.Equal("docker/Dockerfile", Analyze(repo, new BuildSettings { DockerfilePath = "/docker\\Dockerfile" }).RepoDockerfile);
    }

    [Fact]
    public void Settings_the_settings_tab_would_refuse_are_never_written_into_a_dockerfile()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        var r = Analyze(repo, new BuildSettings { InstallCommand = "npm ci\nRUN echo hi" });
        Assert.Equal("Its build settings can't be used. The install command must be one line.", r.SettingsProblem);
        Assert.Null(r.Dockerfile);
        Assert.False(r.CanBuild);
    }

    [Fact]
    public void The_repos_own_dockerfile_wins_over_a_start_command_and_says_how_to_change_it()
    {
        using var repo = new TempRepo().With("Dockerfile", "FROM node:24\nEXPOSE 5000\n").With("package.json", "{}");
        var r = Analyze(repo, new BuildSettings { StartCommand = "node other.js", Process = "worker" });

        Assert.Equal(ProjectKind.Dockerfile, r.Kind);
        Assert.Null(r.SettingsProblem);
        Assert.Null(r.Dockerfile);
        Assert.Contains(r.Warnings, w => w.StartsWith("The repo's own Dockerfile says how it starts", StringComparison.Ordinal));
    }

    // ---- Railpack ----

    [Fact]
    public void Railpack_gets_the_settings_as_its_own_variables_unless_the_app_sets_them()
    {
        using var repo = new TempRepo().With("Procfile", "worker: ./bin/run --jobs\n");
        var path = Path.Combine(repo.Root, "deploy.log");
        List<EnvValue> values;
        using (var log = new DeployLog(path, new LiveLogHub().Open(1), []))
        {
            values = DeployPipeline.WithBuildSettings([new EnvValue("RAILPACK_BUILD_CMD", "make app", false), new EnvValue("API_URL", "http://api", false)],
                new BuildSettings { InstallCommand = "make deps", BuildCommand = "make all", Process = "worker" }, repo.Root, "", log);
        }
        Assert.Equal(
        [
            ("RAILPACK_BUILD_CMD", "make app"), ("API_URL", "http://api"), ("RAILPACK_INSTALL_CMD", "make deps"), ("RAILPACK_START_CMD", "./bin/run --jobs"),
        ], values.Select(v => (v.Key, v.Value)));
        Assert.All(values, v => Assert.False(v.IsSecret));
        var text = File.ReadAllText(path);
        Assert.Contains("Its RAILPACK_BUILD_CMD variable wins over the build command in its build settings.", text);
        Assert.Contains("Railpack gets the Procfile's worker line (the process in its build settings) as RAILPACK_START_CMD.", text);

        using var quiet = new DeployLog(Path.Combine(repo.Root, "q.log"), new LiveLogHub().Open(2), []);
        var problem = Assert.Throws<DeployException>(() => DeployPipeline.WithBuildSettings([], new BuildSettings { Process = "web" }, repo.Root, "", quiet));
        Assert.Contains("Procfile has no web line", problem.Message);
        Assert.Empty(DeployPipeline.WithBuildSettings([], new BuildSettings(), repo.Root, "", quiet));
    }

    // ---- routing ----

    private const string SettingsRouting = """{ "redirects": [{ "source": "/old", "destination": "/new" }], "crons": [] }""";

    [Fact]
    public void A_sites_routing_comes_from_its_settings_when_its_vercel_json_has_none()
    {
        using var repo = new TempRepo().With("index.html", "x");
        var r = Analyze(repo, new BuildSettings { Routing = SettingsRouting });
        Assert.True(r.AppliesRouting);
        Assert.Equal("Routing from its build settings: 1 redirect. It's in the site's nginx config, so it applies on the LAN port and on every domain.", r.RoutingSummary);
        Assert.Contains("The routing in its build settings (1 redirect) goes into the site's nginx config", r.Evidence);
        Assert.Contains("/old", r.Dockerfile);

        // A vercel.json with routing of its own wins; one without any leaves the settings' in place.
        repo.With("vercel.json", """{ "redirects": [{ "source": "/a", "destination": "/b" }] }""");
        var own = Analyze(repo, new BuildSettings { Routing = SettingsRouting });
        Assert.StartsWith("Routing from vercel.json: 1 redirect", own.RoutingSummary);
        Assert.DoesNotContain("/old", own.Dockerfile);
        repo.With("vercel.json", """{ "cleanUrls": null }""");
        Assert.StartsWith("Routing from its build settings", Analyze(repo, new BuildSettings { Routing = SettingsRouting }).RoutingSummary);
    }

    [Fact]
    public void A_servers_routing_label_comes_from_its_settings_when_its_vercel_json_has_none()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x");
        var path = Path.Combine(repo.Root, "deploy.log");
        string? label;
        using (var log = new DeployLog(path, new LiveLogHub().Open(1), [])) label = DeployPipeline.RoutesLabel(repo.Root, "", log, SettingsRouting);
        // Only the routing keys travel with the image.
        Assert.Equal("""{"redirects":[{"source":"/old","destination":"/new"}]}""", label);
        Assert.Contains("Routing from its build settings: 1 redirect. It applies on the app's domains, through Gitberth's edge.", File.ReadAllText(path));

        repo.With("vercel.json", """{ "rewrites": [{ "source": "/x", "destination": "/" }] }""");
        using var again = new DeployLog(Path.Combine(repo.Root, "d2.log"), new LiveLogHub().Open(2), []);
        Assert.Equal("""{"rewrites":[{"source":"/x","destination":"/"}]}""", DeployPipeline.RoutesLabel(repo.Root, "", again, SettingsRouting));
        // Settings' routing that isn't a JSON object is none.
        using var empty = new TempRepo();
        Assert.Equal(((string?)null, (string?)null), VercelRouting.ReadFor(empty.Root, "", "[1]"));
    }

    // ---- the Settings tab's checks and lines ----

    [Fact]
    public void The_cards_fields_are_checked_and_a_change_reads_field_by_field_with_secrets_hidden()
    {
        var bad = new BuildSettings { StartCommand = "a\nb", OutputDirectory = "../out", DockerfilePath = ".", Process = "web worker", NodeVersion = "latest-ish", Framework = "next js" };
        Assert.Equal(
        [
            "The start command must be one line.",
            "The output folder must be inside the app's folder, like dist.",
            "The framework is a name like nextjs, vite or astro.",
            "The Dockerfile path must be a file inside the app's folder, like docker/Dockerfile.",
            "A process is a name from the Procfile, like web or worker.",
            "The Node version is a major version, like 22.",
        ], BuildSettingsRules.Problems(bad));
        Assert.Empty(BuildSettingsRules.Problems(new BuildSettings { OutputDirectory = "dist", DockerfilePath = "Dockerfile", Process = "web", NodeVersion = "22", Framework = "nextjs" }));

        Assert.Equal(
        [
            ("Install command", "detected", "npm ci"),
            ("Start command", "node a.js", $"node b.js --token={Security.Masking.Mask}"),
        ], BuildSettingsRules.Changes(new BuildSettings { StartCommand = "node a.js" }, new BuildSettings { InstallCommand = "npm ci", StartCommand = "node b.js --token=s3cret" }));
    }

    [Fact]
    public void A_change_on_the_card_is_a_build_change_line_by_line_and_the_audit_log_records_each()
    {
        var git = new GitOptions("main", null, Data.DockerfileMode.Auto, null, null, true, true, Build: new BuildSettings { NodeVersion = "20" });
        var after = git with { Build = new BuildSettings { StartCommand = "node server.js", NodeVersion = "22" } };
        var lines = AppSettingsService.GitLines(git, after).ToList();
        Assert.Equal(
        [
            ("Start command", "detected", "node server.js", ApplyKind.Rebuild),
            ("Node version", "20", "22", ApplyKind.Rebuild),
        ], lines.Select(l => (l.Label, l.Before, l.After, l.How)));
        // Options loaded without build settings, or a draft that left them alone, say nothing of them.
        Assert.Empty(AppSettingsService.GitLines(git with { Build = null }, git with { Build = null, AutoDeploy = true }));
        Assert.Empty(AppSettingsService.GitLines(git, git with { Build = null }));

        var options = new AppOptions { Name = "shop" };
        var plan = new SettingsPlan { Key = "gb-shop", Edit = new SettingsEdit(null, new ContainerSettings(), new ContainerSettings(), options, options, git, after), Lines = lines };
        var summary = new AppSummary("gb-shop", 7, "shop", "gb-shop", AppSource.Git, Services.ContainerRole.App, ImageOrigin.Built, "gitberth/shop:abc1234", null,
            AppState.Running, "Running", null, [], null, null, null, false, false, null);
        var entry = Assert.Single(SettingsAudit.For(summary, 7, plan));
        Assert.Equal(("app.settings.changed", "Changed shop's settings: start command and node version."), (entry.Action, entry.Summary));
        Assert.Equal([new Audit.AuditChange("Start command", "detected", "node server.js"), new Audit.AuditChange("Node version", "20", "22")], entry.Changes);

        // A bad field is a problem of the save's.
        Assert.Equal("The Node version is a major version, like 22.",
            Assert.Single(AppSettingsService.GitProblems(git, git with { Build = new BuildSettings { NodeVersion = "newest" } })).Message);
        Assert.Empty(AppSettingsService.GitProblems(git, git));
    }
}
