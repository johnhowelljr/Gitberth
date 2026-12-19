using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Railpack;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Workbench;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's config file that a build-time value names by its path (NODE_EXTRA_CA_CERTS=/etc/gitberth/neon-ca.pem, as the
/// Neon stand-in sets it) is there while the image builds, too: in a Dockerfile Gitberth fills in, mounted read-only into
/// every step from its build-args line (a BuildKit secret: never in the image), keying the steps' cache by its contents;
/// in Railpack's plan, written first thing in every step that runs a command. Not a secret one, not at a path a build can't
/// mount at, and not into the repo's own Dockerfile: the log says which, and why.
/// </summary>
public sealed class BuildFilesTests
{
    private const string Path0 = "/etc/gitberth/neon-ca.pem";
    private const string Ca = "-----BEGIN CERTIFICATE-----\nMIIBmade-up-not-a-real-certificate\n-----END CERTIFICATE-----";

    private const string Template = """
        FROM node:24-slim AS build
        WORKDIR /app
        RUN echo before
        COPY . .
        # gitberth:build-args
        RUN --mount=type=cache,id=npm,target=/root/.npm npm ci
        RUN npm run build
        FROM nginx:stable-alpine
        RUN echo final
        """;

    private static readonly DockerfileMarkers.BuildFileMount Mount = new(DockerfileMarkers.FileId(0), Path0, 420);

    [Fact]
    public void A_file_is_mounted_read_only_at_its_path_into_every_step_from_the_build_args_line_and_keys_their_cache()
    {
        Assert.Equal("gitberth-file-0", Mount.Id);
        var expanded = DockerfileMarkers.Expand(Template, ["NODE_EXTRA_CA_CERTS"], [], ["DATABASE_URL"], [Mount]);
        Assert.Equal("""
            FROM node:24-slim AS build
            WORKDIR /app
            RUN echo before
            COPY . .
            ARG NODE_EXTRA_CA_CERTS
            ARG GITBERTH_SECRETS
            RUN --mount=type=secret,id=DATABASE_URL,env=DATABASE_URL --mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 --mount=type=cache,id=npm,target=/root/.npm npm ci
            RUN --mount=type=secret,id=DATABASE_URL,env=DATABASE_URL --mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 npm run build
            FROM nginx:stable-alpine
            RUN echo final

            """.Replace("\r\n", "\n"), expanded);

        // A file alone keys the steps too; two keep their order and modes.
        var alone = DockerfileMarkers.Expand(Template, [], [], files: [Mount, new(DockerfileMarkers.FileId(1), "/run/app/config.json", 384)]);
        Assert.Contains("ARG GITBERTH_SECRETS\nRUN --mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 " +
                        "--mount=type=secret,id=gitberth-file-1,target=/run/app/config.json,mode=0600 --mount=type=cache", alone, StringComparison.Ordinal);
        // One at a path a mount can't name is left out; without the build-args line nothing goes in.
        Assert.DoesNotContain("--mount=type=secret", DockerfileMarkers.Expand(Template, [], [], files: [new("gitberth-file-0", "/etc/my app/ca.pem", 420)]), StringComparison.Ordinal);
        const string plain = "FROM node:24\nRUN npm ci\n";
        Assert.Equal(plain, DockerfileMarkers.Expand(plain, [], [], files: [Mount]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Next_js_and_node_templates_mount_it_in_every_build_step_and_never_in_the_image_they_run(bool standalone)
    {
        // Next.js as Gitberth builds it (standalone: a build stage and a slim one that runs it; else one stage), and a Node server.
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-buildfiles-next-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "package.json"),
                """{"name":"shop","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"15.1.0","react":"19.0.0","@neondatabase/serverless":"1.2.2"}}""");
            File.WriteAllText(Path.Combine(dir, "next.config.mjs"), standalone ? "export default { output: 'standalone' };\n" : "export default {};\n");
            var next = new ProjectAnalyzer().Analyze(dir).Dockerfile!;
            var expanded = DockerfileMarkers.Expand(next, ["NODE_EXTRA_CA_CERTS"], [], ["DATABASE_URL"], [Mount]);
            var stages = expanded.Split("\nFROM ");
            Assert.Equal(standalone ? 2 : 1, stages.Length);
            var buildRuns = stages[0].Split('\n').Where(l => l.StartsWith("RUN ", StringComparison.Ordinal)).ToList();
            Assert.Contains(buildRuns, l => l.EndsWith("npm run build", StringComparison.Ordinal));
            Assert.All(buildRuns, l => Assert.Contains("--mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 ", l, StringComparison.Ordinal));
            // The stage the image runs gets none of it: the running app has its own mount of the file.
            if (standalone) Assert.DoesNotContain("--mount=type=secret", stages[1], StringComparison.Ordinal);

            // A Node server, as the moved app is: its install and its build both have it.
            File.WriteAllText(Path.Combine(dir, "package.json"),
                """{"name":"shop","type":"module","scripts":{"build":"node build.mjs","start":"node server.mjs"},"dependencies":{"@neondatabase/serverless":"1.2.2"}}""");
            File.Delete(Path.Combine(dir, "next.config.mjs"));
            File.WriteAllText(Path.Combine(dir, "server.mjs"), "import http from 'node:http';\nhttp.createServer((q, s) => s.end('ok')).listen(process.env.PORT || 3000);\n");
            var node = DockerfileMarkers.Expand(new ProjectAnalyzer().Analyze(dir).Dockerfile!, ["NODE_EXTRA_CA_CERTS"], [], [], [Mount]);
            var nodeRuns = node.Split('\n').Where(l => l.StartsWith("RUN ", StringComparison.Ordinal)).ToList();
            Assert.True(nodeRuns.Count >= 2, node);
            Assert.All(nodeRuns, l => Assert.StartsWith("RUN --mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 ", l, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("/etc/gitberth/neon-ca.pem", true)]
    [InlineData("/run/secrets/app_key+v2@1.json", true)]
    [InlineData("/etc/my app/ca.pem", false)]
    [InlineData("/etc/ca.pem,target=/etc/passwd", false)]
    [InlineData("/etc/ca\"pem", false)]
    [InlineData("/etc/../root/ca.pem", false)]
    [InlineData("/etc/./ca.pem", false)]
    [InlineData("/etc//ca.pem", false)]
    [InlineData("/etc/ssl/", false)]
    [InlineData("/", false)]
    [InlineData("etc/ca.pem", false)]
    [InlineData("/etc/çà.pem", false)]
    public void A_build_mounts_a_file_only_at_a_plain_absolute_path(string path, bool mountable) => Assert.Equal(mountable, DockerfileMarkers.Mountable(path));

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task A_files_contents_reach_the_build_from_the_clis_environment_never_its_arguments_and_change_its_stamp()
    {
        const string marked = "FROM node:24\n# gitberth:build-args\nRUN npm ci\n";
        EnvValue[] env = [new("NODE_EXTRA_CA_CERTS", Path0, false), new("DATABASE_URL", "postgres://app:live-pw@db/app", true)];
        Task<byte[]> KeyAsync() => Task.FromResult(Key);

        var values = await DeployPipeline.BuildValuesAsync(marked, filledIn: true, env, new HashSet<string>(), new HashSet<string>(), KeyAsync, [(Mount.Id, Path0, Ca)]);

        // The secret value, then the file: BuildKit secrets read from neutral names in the CLI's environment.
        Assert.Equal(["--secret", "id=DATABASE_URL,env=GITBERTH_SECRET_0", "--secret", "id=gitberth-file-0,env=GITBERTH_SECRET_1"],
            values.Args.Where((_, i) => values.Args[i] == "--secret" || (i > 0 && values.Args[i - 1] == "--secret")));
        Assert.Equal(Ca, values.Environment["GITBERTH_SECRET_1"]);
        Assert.DoesNotContain(values.Args, a => a.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal));
        var stamp = values.Args.Single(a => a.StartsWith(DockerfileMarkers.SecretsArg + "=", StringComparison.Ordinal));
        Assert.Equal($"GITBERTH_SECRETS={BuildSecrets.Stamp(Key, [env[1], new EnvValue("gitberth-file-0:" + Path0, Ca, true)])}", stamp);

        // Another certificate builds those steps again.
        var renewed = await DeployPipeline.BuildValuesAsync(marked, filledIn: true, env, new HashSet<string>(), new HashSet<string>(), KeyAsync, [(Mount.Id, Path0, Ca + "\n")]);
        Assert.NotEqual(stamp, renewed.Args.Single(a => a.StartsWith(DockerfileMarkers.SecretsArg + "=", StringComparison.Ordinal)));
        // A file alone is stamped too.
        var alone = await DeployPipeline.BuildValuesAsync(marked, filledIn: true, [env[0]], new HashSet<string>(), new HashSet<string>(), KeyAsync, [(Mount.Id, Path0, Ca)]);
        Assert.Contains(alone.Args, a => a.StartsWith(DockerfileMarkers.SecretsArg + "=", StringComparison.Ordinal));
        Assert.Contains("id=gitberth-file-0,env=GITBERTH_SECRET_0", alone.Args);
    }

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    [Fact]
    public async Task The_files_a_build_gets_are_the_apps_own_whose_path_a_value_is()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-buildfiles-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var options = new GitberthOptions { DataDir = dir };
            var db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(dir, "gitberth.db")}").Options);
            var protector = new SecretProtector(new EphemeralDataProtectionProvider());
            AppDefinition app, other;
            await using (var ctx = db.CreateDbContext())
            {
                await ctx.Database.EnsureCreatedAsync();
                app = new AppDefinition { Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb" };
                other = new AppDefinition { Name = "web", Slug = "web", Owner = "acme", Repo = "web" };
                ctx.Apps.AddRange(app, other);
                await ctx.SaveChangesAsync();
                ConfigFile File(int appId, string path, string content, bool secret = false, string? service = null) =>
                    new() { AppId = appId, Path = path, ContentProtected = protector.Protect(content), Mode = 420, Secret = secret, Service = service };
                ctx.ConfigFiles.AddRange(File(app.Id, Path0, Ca), File(app.Id, "/run/key.json", "{\"k\":\"made-up-not-real\"}", secret: true),
                    File(app.Id, "/etc/other.conf", "x"), File(app.Id, "/etc/worker.conf", "w", service: "worker"), File(other.Id, "/etc/web.conf", "y"));
                await ctx.SaveChangesAsync();
            }
            var cli = new DockerCli(options);
            var files = new ConfigFiles(db, protector, new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance) { DataHostDir = dir }, options,
                NullLogger<ConfigFiles>.Instance);

            // A value that's exactly a file's path names it (spaces round it aside); a URL, a relative path, another app's
            // file, or another service's, never.
            var found = await files.ForBuildAsync(app, [Path0, " /run/key.json ", "etc/other.conf", "https://orb.example.com", "/etc/web.conf", "/etc/worker.conf", Path0]);
            Assert.Equal([(Path0, Ca, 420, false), ("/run/key.json", "{\"k\":\"made-up-not-real\"}", 420, true)], found.Select(f => (f.Path, f.Content, f.Mode, f.Secret)));
            // Its text form never holds the contents.
            Assert.Equal("BuildConfigFile { Path = /run/key.json, Mode = 0644, Secret = True }", found[1].ToString());
            Assert.Empty(await files.ForBuildAsync(app, ["plain", ""]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void Railpacks_steps_that_run_a_command_write_each_file_first_from_an_asset_of_their_own()
    {
        var plan = RailpackFixtures.Plan("plan-node-subsets.json");
        var before = plan.DeepClone().AsObject();
        RailpackPlanFile.PlanFile[] files = [new("gitberth-file-0", Path0, Ca, 420), new("gitberth-file-1", "/run/app/config.json", "{}", 384)];

        RailpackPlanFile.AddFiles(plan, files);

        var steps = plan["steps"]!.AsArray().OfType<JsonObject>().ToDictionary(s => s["name"]!.GetValue<string>());
        foreach (var name in new[] { "packages:mise", "install", "packages:apt:runtime" })
        {
            var commands = steps[name]["commands"]!.AsArray();
            var was = before["steps"]!.AsArray().OfType<JsonObject>().Single(s => s["name"]!.GetValue<string>() == name)["commands"]!.AsArray();
            // The files first, in order, then the step's own commands as they were.
            Assert.Equal("""{"path":"/etc/gitberth/neon-ca.pem","name":"gitberth-file-0","mode":420}""", commands[0]!.ToJsonString());
            Assert.Equal("""{"path":"/run/app/config.json","name":"gitberth-file-1","mode":384}""", commands[1]!.ToJsonString());
            Assert.Equal(was.ToJsonString(), new JsonArray(commands.Skip(2).Select(c => c!.DeepClone()).ToArray()).ToJsonString());
            Assert.Equal((Ca, "{}"), (steps[name]["assets"]!["gitberth-file-0"]!.GetValue<string>(), steps[name]["assets"]!["gitberth-file-1"]!.GetValue<string>()));
        }
        // mise's own asset stays; the step that runs nothing and the deploy are left as they were.
        var miseAssets = steps["packages:mise"]["assets"]!.AsObject().Select(a => a.Key).ToList();
        Assert.Equal(3, miseAssets.Count);
        Assert.Equal(before["steps"]![2]!.ToJsonString(), steps["build"].ToJsonString());
        Assert.Equal(before["deploy"]!.ToJsonString(), plan["deploy"]!.ToJsonString());
        // None: the plan as it was.
        var untouched = RailpackFixtures.Plan("plan-node-subsets.json");
        Assert.Equal(before.ToJsonString(), RailpackPlanFile.AddFiles(untouched, []).ToJsonString());
        Assert.Equal("PlanFile { Name = gitberth-file-0, Path = /etc/gitberth/neon-ca.pem }", files[0].ToString());
    }
}

/// <summary>
/// The same through a deploy of a Node app whose repo Gitberth writes the Dockerfile for (and one with its own): git and
/// docker are stand-ins, and the build is only looked at (it fails: nothing here builds).
/// </summary>
public sealed class BuildFilesPipelineTests : IDisposable
{
    private const string Ca = "-----BEGIN CERTIFICATE-----\nMIIBmade-up-not-a-real-certificate\n-----END CERTIFICATE-----";
    private const string Sha = "3333333333333333333333333333333333333333";

    private readonly ImageKit.Db _db = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-buildfilesp-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly List<(List<string> Args, IReadOnlyDictionary<string, string>? Environment, string Dockerfile)> _builds = [];
    private readonly ConfigFiles _files;
    private readonly DeployPipeline _pipeline;

    /// <summary>The repo's files: a Node server with a build step.</summary>
    private Dictionary<string, string> Files { get; } = new()
    {
        ["package.json"] = """{"name":"orb","private":true,"type":"module","scripts":{"build":"node build.mjs","start":"node server.mjs"},"dependencies":{"@neondatabase/serverless":"1.2.2"}}""",
        ["server.mjs"] = "import http from 'node:http';\nhttp.createServer((q, s) => s.end('ok')).listen(process.env.PORT || 3000);\n",
        ["build.mjs"] = "console.log('built');\n",
    };

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    public BuildFilesPipelineTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        var settings = new SettingsService(_db, _protector);
        var cli = new DockerCli(_options) { Runner = DockerAsync };
        var http = new ImageKit.NoHttp();
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        _files = new ConfigFiles(_db, _protector, new SelfContainer(cli, _options, NullLogger<SelfContainer>.Instance) { DataHostDir = _options.DataDir }, _options,
            NullLogger<ConfigFiles>.Instance);
        _pipeline = new DeployPipeline(_db, new GitClient(_options, settings) { Runner = GitAsync }, TestEngines.Of(cli: cli), new ProjectAnalyzer(), new AppLocks(),
            new LiveLogHub(), _protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(),
            NullLogger<DeployPipeline>.Instance, configFiles: _files, rewrites: new RewriteTargets(NullLogger<RewriteTargets>.Instance)
            {
                // api.example.com is public; legacy.example.org leads to an address on the LAN.
                Lookup = (host, _) => Task.FromResult(host switch
                {
                    "api.example.com" => new[] { System.Net.IPAddress.Parse("93.184.215.14") },
                    "legacy.example.org" => [System.Net.IPAddress.Parse("10.1.1.80")],
                    _ => [],
                }),
            });
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    private Task<ProcessResult> GitAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
    {
        if (args is ["clone" or "init", .., var dir])
        {
            foreach (var (path, text) in Files)
            {
                var full = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
        }
        return Task.FromResult(args is ["log", ..]
            ? new ProcessResult(0, $"{Sha}\u001fAda\u001f2026-12-17T10:00:00+00:00\u001fBuild\u001fBuild\n", "")
            : new ProcessResult(0, "", ""));
    }

    private Task<ProcessResult> DockerAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
    {
        if (args is ["build", ..])
        {
            lock (_builds) _builds.Add(([.. args], options?.Environment, File.ReadAllText(args[args.ToList().IndexOf("-f") + 1])));
            return Task.FromResult(new ProcessResult(1, "", "the test's docker builds nothing"));
        }
        return Task.FromResult(args is ["image", "inspect", ..] ? new ProcessResult(1, "", "Error: No such image") : new ProcessResult(0, "", ""));
    }

    // orb, with NODE_EXTRA_CA_CERTS for its build naming its config file; the file as given.
    private async Task<AppDefinition> AppAsync(bool secret = false, string path = "/etc/gitberth/neon-ca.pem", bool buildTime = true)
    {
        var app = new AppDefinition { Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", Branch = "main" };
        app.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3000, IsWeb = true });
        app.EnvVars.Add(new EnvVar { Key = "NODE_EXTRA_CA_CERTS", ProtectedValue = _protector.Protect(path), BuildTime = buildTime });
        app = await _db.AddAsync(app);
        var saved = await _files.SaveAsync("gb-orb", null, new ConfigFileInput(path, Ca, secret, "0644", null));
        Assert.True(saved.Ok, saved.Message);
        return app;
    }

    private async Task<string> DeployAsync(AppDefinition app)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);
        return await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
    }

    [Fact]
    public async Task A_node_apps_build_gets_the_certificate_its_build_time_value_names_mounted_in_every_step_that_installs_or_builds()
    {
        var log = await DeployAsync(await AppAsync());

        var (args, environment, dockerfile) = Assert.Single(_builds);
        Assert.Contains("There while it builds too, as build-time values name it: /etc/gitberth/neon-ca.pem.", log, StringComparison.Ordinal);
        // Gitberth's Node template: the install and the build both have it, read-only at its path; the value is an ARG.
        const string mount = "--mount=type=secret,id=gitberth-file-0,target=/etc/gitberth/neon-ca.pem,mode=0644 ";
        var runs = dockerfile.Split('\n').Where(l => l.StartsWith("RUN ", StringComparison.Ordinal)).ToList();
        Assert.Contains(runs, l => l.Contains("npm run build", StringComparison.Ordinal));
        Assert.All(runs, l => Assert.StartsWith("RUN " + mount, l, StringComparison.Ordinal));
        Assert.Contains("\nARG NODE_EXTRA_CA_CERTS\n", dockerfile, StringComparison.Ordinal);
        Assert.Contains("\nARG GITBERTH_SECRETS\n", dockerfile, StringComparison.Ordinal);
        // Its contents from the CLI's environment, never its arguments.
        var secret = args[args.IndexOf("id=gitberth-file-0,env=GITBERTH_SECRET_0") - 1];
        Assert.Equal("--secret", secret);
        Assert.Equal(Ca, environment!["GITBERTH_SECRET_0"]);
        Assert.DoesNotContain(args, a => a.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_generated_dockerfiles_cache_mounts_are_the_apps_own_and_the_repos_own_dockerfile_is_left_as_it_is()
    {
        // BuildKit keys a cache mount by its id alone, for every build on the engine: with the templates' plain ids (npm,
        // gomod, nuget…) one repo's build (a fork's preview) could leave files there that every other app's next build takes
        // as downloaded packages (the security review, 2026-12-17). A generated Dockerfile's are the app's own, under an id
        // no other build can name.
        var orb = await AppAsync();
        await DeployAsync(orb);
        var shop = new AppDefinition { Name = "shop", Slug = "shop", Owner = "acme", Repo = "shop", Branch = "main" };
        shop.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3001, IsWeb = true });
        await DeployAsync(await _db.AddAsync(shop));

        var key = await BuildSecrets.KeyAsync(_db, _protector);
        var (orbs, shops) = (CacheMounts.Scope(key, orb.Id), CacheMounts.Scope(key, shop.Id));
        var (orbIds, shopIds) = (CacheMounts.IdPrefix(key, orb.Id), CacheMounts.IdPrefix(key, shop.Id));
        Assert.NotEqual(orbs, shops);
        Assert.Contains($"--mount=type=cache,id={orbIds}-npm,target=/root/.npm ", _builds[0].Dockerfile, StringComparison.Ordinal);
        Assert.Contains($"--mount=type=cache,id={shopIds}-npm,target=/root/.npm ", _builds[1].Dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("id=npm", _builds[0].Dockerfile + _builds[1].Dockerfile, StringComparison.Ordinal);
        // The ids show in the build's log (its RUN lines); the namespace that keeps the app's cache its own never does.
        Assert.DoesNotContain(orbs, _builds[0].Dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain(shops, _builds[1].Dockerfile, StringComparison.Ordinal);

        // The repo's own Dockerfile is built as it's written; BuildKit puts its cache mounts under the app's scope all the
        // same (BUILDKIT_CACHE_MOUNT_NS), so a fork's own Dockerfile can't reach production's either.
        Files["Dockerfile"] = "FROM node:22-slim\nWORKDIR /app\nCOPY . .\nRUN --mount=type=cache,id=npm,target=/root/.npm npm ci\nCMD [\"npm\", \"start\"]\n";
        await DeployAsync(orb);
        Assert.Equal(Files["Dockerfile"], _builds[2].Dockerfile);
        Assert.Contains($"BUILDKIT_CACHE_MOUNT_NS={orbs}", _builds[0].Args);
        Assert.Contains($"BUILDKIT_CACHE_MOUNT_NS={shops}", _builds[1].Args);
        Assert.Contains($"BUILDKIT_CACHE_MOUNT_NS={orbs}", _builds[2].Args);
        Assert.All(_builds, b => Assert.Equal("--build-arg", b.Args[b.Args.FindIndex(a => a.StartsWith("BUILDKIT_CACHE_MOUNT_NS=", StringComparison.Ordinal)) - 1]));
    }

    [Fact]
    public async Task The_repos_own_dockerfile_is_built_as_it_is_without_the_file_and_the_log_says_so()
    {
        Files["Dockerfile"] = "FROM node:22-slim\nWORKDIR /app\nCOPY . .\nRUN npm install && npm run build\nEXPOSE 3000\nCMD [\"npm\", \"start\"]\n";
        var log = await DeployAsync(await AppAsync());
        Assert.Contains("Not there while it builds, as the repo's own Dockerfile is built as it is: /etc/gitberth/neon-ca.pem.", log, StringComparison.Ordinal);
        Assert.DoesNotContain(_builds.Single().Args, a => a.Contains("gitberth-file-", StringComparison.Ordinal));
        Assert.DoesNotContain("--mount=type=secret", _builds.Single().Dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_custom_dockerfile_without_the_build_args_line_doesnt_get_it_and_the_log_says_so()
    {
        var app = await AppAsync();
        await using (var db = _db.CreateDbContext())
        {
            var row = await db.Apps.SingleAsync(a => a.Id == app.Id);
            (row.DockerfileMode, row.CustomDockerfile) = (DockerfileMode.Custom, "FROM node:22-slim\nCOPY . .\nRUN npm install\nCMD [\"npm\", \"start\"]\n");
            await db.SaveChangesAsync();
        }
        var log = await DeployAsync(app);
        Assert.Contains("Not there while it builds, as its Dockerfile has no # gitberth:build-args line: /etc/gitberth/neon-ca.pem.", log, StringComparison.Ordinal);
        Assert.DoesNotContain("gitberth-file-", _builds.Single().Dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_file_or_one_at_a_path_a_build_cant_mount_at_isnt_there_and_the_log_says_why()
    {
        var log = await DeployAsync(await AppAsync(secret: true));
        Assert.Contains("Not there while it builds, as it's a secret config file: /etc/gitberth/neon-ca.pem (NODE_EXTRA_CA_CERTS names it).", log, StringComparison.Ordinal);
        Assert.DoesNotContain("gitberth-file-", _builds.Single().Dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_at_a_path_with_a_space_isnt_mounted_and_the_log_says_why()
    {
        var log = await DeployAsync(await AppAsync(path: "/etc/my certs/ca.pem"));
        Assert.Contains("Not there while it builds, as a build can't put a file at a path with those characters: /etc/my certs/ca.pem (NODE_EXTRA_CA_CERTS names it).",
            log, StringComparison.Ordinal);
        Assert.DoesNotContain("gitberth-file-", _builds.Single().Dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_value_only_the_running_app_gets_names_no_file_for_the_build()
    {
        var log = await DeployAsync(await AppAsync(buildTime: false));
        Assert.DoesNotContain("while it builds", log, StringComparison.Ordinal);
        Assert.DoesNotContain("gitberth-file-", _builds.Single().Dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_static_sites_rewrites_to_other_sites_get_their_upstreams_in_its_image_and_a_label_that_names_them()
    {
        Files.Clear();
        Files["index.html"] = "<h1>docs</h1>";
        Files["vercel.json"] = """
            {"rewrites":[{"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"},{"source":"/old/:p","destination":"http://legacy.example.org:8080/:p"},
              {"source":"/a","destination":"/index.html"}]}
            """;
        var log = await DeployAsync(await _db.AddAsync(new AppDefinition { Name = "docs", Slug = "docs", Owner = "acme", Repo = "docs", Branch = "main" }));
        var api = new ProxyTarget("https", "api.example.com", 443);
        var legacy = new ProxyTarget("http", "legacy.example.org", 8080);
        var build = Assert.Single(_builds);
        var label = string.Join(' ', new[] { api, legacy }.OrderBy(t => t.Upstream, StringComparer.Ordinal).Select(t => t.Url));
        var at = build.Args.IndexOf($"{ImageLabels.Proxies}={label}");
        Assert.True(at > 0 && build.Args[at - 1] == "--label", string.Join(' ', build.Args));
        // The addresses found now are built in: the public one, and the one on the LAN never (down).
        Assert.Contains($"COPY <<'EOF' {NginxRouting.ProxiesFile}\n", build.Dockerfile, StringComparison.Ordinal);
        Assert.Contains($"upstream {api.Upstream} {{\n    server 93.184.215.14:443;\n}}\n", build.Dockerfile, StringComparison.Ordinal);
        Assert.Contains($"upstream {legacy.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", build.Dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.1.80", build.Dockerfile, StringComparison.Ordinal);
        Assert.Contains("Rewrites to api.example.com, legacy.example.org go only to the public addresses Gitberth finds for them: the ones it finds now are built in, "
            + "and on this host it looks again as the site starts and every 5 minutes", log, StringComparison.Ordinal);
        Assert.Contains("warning: rewrites to legacy.example.org aren't proxied: Gitberth finds no public address for it, and the site reaches no other.", log, StringComparison.Ordinal);
        Assert.DoesNotContain("warning: rewrites to api.example.com", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dockerfile_of_the_apps_own_with_gitberths_routing_gets_the_addresses_built_in_too()
    {
        Files.Clear();
        Files["index.html"] = "<h1>docs</h1>";
        var own = DockerfileTemplates.WithRouting(DockerfileTemplates.Static("."),
            VercelRouting.Parse("""{"rewrites":[{"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"}]}"""))!;
        var log = await DeployAsync(await _db.AddAsync(new AppDefinition
        {
            Name = "own", Slug = "own", Owner = "acme", Repo = "own", Branch = "main", DockerfileMode = DockerfileMode.Custom, CustomDockerfile = own,
        }));
        var api = new ProxyTarget("https", "api.example.com", 443);
        var build = Assert.Single(_builds);
        Assert.Contains("Using your custom Dockerfile", log, StringComparison.Ordinal);
        Assert.Contains($"upstream {api.Upstream} {{\n    server 93.184.215.14:443;\n}}\n", build.Dockerfile, StringComparison.Ordinal);
        Assert.Contains($"{ImageLabels.Proxies}=https://api.example.com:443", build.Args);
    }

    [Fact]
    public async Task A_static_site_whose_rewrites_stay_on_it_and_a_repos_own_dockerfile_get_no_upstreams_label()
    {
        Files.Clear();
        Files["index.html"] = "<h1>docs</h1>";
        Files["vercel.json"] = """{"rewrites":[{"source":"/a","destination":"/index.html"}]}""";
        await DeployAsync(await _db.AddAsync(new AppDefinition { Name = "docs", Slug = "docs", Owner = "acme", Repo = "docs", Branch = "main" }));
        // A repo's own Dockerfile names nothing Gitberth writes into its container, whatever its lines say.
        var api = new ProxyTarget("https", "api.example.com", 443);
        Files.Clear();
        Files["Dockerfile"] = $"FROM nginx:stable-alpine\n# {api.Upstream} {api.Url}\n";
        await DeployAsync(await _db.AddAsync(new AppDefinition { Name = "own", Slug = "own", Owner = "acme", Repo = "own", Branch = "main" }));
        Assert.Equal(2, _builds.Count);
        Assert.All(_builds, b => Assert.DoesNotContain(b.Args, a => a.StartsWith(ImageLabels.Proxies + "=", StringComparison.Ordinal)));
        Assert.DoesNotContain(NginxRouting.ProxiesFile, _builds[0].Dockerfile, StringComparison.Ordinal);
    }
}
