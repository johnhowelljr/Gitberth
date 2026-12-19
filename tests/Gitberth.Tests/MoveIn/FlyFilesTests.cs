using System.Text.Json;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// fly.toml read into Move in's model: a Rails app's (fly launch's file: two process groups, the web one served by
/// [http_service] with its check, a volume, a release command, statics, a VM size), a plain one with no [processes]
/// ([[services]] with an HTTP and a TCP port, a top-level check, [mounts] alone), an image run as it is with buildpacks and
/// build arguments, [experimental] commands, the deployed config's JSON read by the same rules, and files it can't read.
/// </summary>
public sealed class FlyFilesTests
{
    private const string Rails = """
        # fly.toml app configuration file generated for shop on 2026-01-01T10:00:00Z
        #
        # See https://fly.io/docs/reference/configuration/ for information about how to use this file.
        #

        app = 'shop'
        primary_region = 'iad'
        console_command = '/rails/bin/rails console'

        [build]
          dockerfile = 'Dockerfile.production'

        [deploy]
          release_command = './bin/rails db:prepare'

        [env]
          PORT = '8080'
          RAILS_LOG_TO_STDOUT = 'enabled'
          WEB_CONCURRENCY = 2

        [processes]
          app = './bin/rails server'
          worker = 'bundle exec sidekiq'

        [http_service]
          internal_port = 3000
          force_https = true
          auto_stop_machines = 'stop'
          auto_start_machines = true
          min_machines_running = 0
          processes = ['app']

          [[http_service.checks]]
            interval = '10s'
            grace_period = '5s'
            method = 'GET'
            path = '/up'
            protocol = 'http'
            timeout = '2s'

        [[mounts]]
          source = 'data'
          destination = '/data'
          initial_size = '10gb'
          processes = ['app']

        [[vm]]
          memory = '1gb'
          cpu_kind = 'shared'
          cpus = 1
          processes = ['worker']

        [[statics]]
          guest_path = '/rails/public'
          url_prefix = '/'
        """;

    [Fact]
    public void A_rails_apps_process_groups_come_over_as_a_web_app_and_a_worker()
    {
        var files = FlyFiles.Read("repo-name", Rails);

        Assert.Equal(["app", "worker"], files.Services.Select(s => s.Key));
        var web = files.Services[0];
        Assert.Equal(("shop", ServiceRole.Web, 3000, "/up", "iad"), (web.Name, web.Role, web.Port, web.HealthPath, web.Region));
        Assert.Equal(("./bin/rails server", "app", "Dockerfile.production"), (web.Build.StartCommand, web.Build.Process, web.Build.DockerfilePath));
        Assert.Equal("./bin/rails db:prepare", web.ReleaseCommand);
        Assert.True(web.Code.NeedsRepo);
        Assert.Equal([new MoveVolume("/data", 10, "data")], web.Volumes);
        Assert.Equal(["shop.flycast", "shop.internal", "app.process.shop.internal"], web.PrivateHosts);
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Fly's volume data at /data (10 GB) comes over as an empty volume", StringComparison.Ordinal));
        Assert.Contains(web.Notes, n => n.Text == FlyFiles.AutoStopNote);
        Assert.Equal(["PORT", "RAILS_LOG_TO_STDOUT", "WEB_CONCURRENCY"], web.Variables.Select(v => v.Key));
        Assert.Equal(("2", "From fly.toml."), (web.Variables[2].Value, web.Variables[2].Note));

        var worker = files.Services[1];
        Assert.Equal(("shop-worker", ServiceRole.Worker, (int?)null, (string?)null), (worker.Name, worker.Role, worker.Port, worker.ReleaseCommand));
        Assert.Equal(("bundle exec sidekiq", "worker"), (worker.Build.StartCommand, worker.Build.Process));
        Assert.Empty(worker.Volumes);
        Assert.Empty(worker.PrivateHosts);
        Assert.Contains(worker.Notes, n => n.Text == "fly.toml sizes its machines shared-cpu-1x with 1gb: here it runs with what the server has (its settings can limit it).");
        Assert.Equal(3, worker.Variables.Count);

        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("fly.toml has Fly serve /rails/public at / itself", StringComparison.Ordinal));
        Assert.Contains(files.Notes, n => n.Text.StartsWith("Fly's secrets aren't in fly.toml", StringComparison.Ordinal));
        Assert.Empty(files.Datastores);
    }

    [Fact]
    public void A_file_with_no_processes_is_one_app_that_runs_its_images_own_command()
    {
        var files = FlyFiles.Read("api", """
            primary_region = "ams"

            [[services]]
              internal_port = 4000
              protocol = "tcp"
              auto_stop_machines = false

              [[services.ports]]
                port = 80
                handlers = ["http"]
                force_https = true

              [[services.ports]]
                port = 443
                handlers = ["tls", "http"]

            [[services]]
              internal_port = 5432
              protocol = "tcp"

              [[services.ports]]
                port = 5432
                handlers = ["pg_tls"]

            [checks.alive]
              type = "http"
              port = 4000
              path = "/healthz"
              interval = "15s"

            [mounts]
              source = "store"
              destination = "/var/lib/store"
              initial_size = "500mb"
            """);

        var app = Assert.Single(files.Services);
        Assert.Equal(("app", "api", ServiceRole.Web, 4000, "/healthz"), (app.Key, app.Name, app.Role, app.Port, app.HealthPath));
        Assert.Equal(((string?)null, (string?)null, (string?)null), (app.Build.StartCommand, app.Build.Process, app.Build.DockerfilePath));
        Assert.Equal(["api.flycast", "api.internal"], app.PrivateHosts);
        Assert.Equal([new MoveVolume("/var/lib/store", 1, "store")], app.Volumes);
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("fly.toml opens port 5432 to the internet for it (tcp)", StringComparison.Ordinal));
        Assert.DoesNotContain(app.Notes, n => n.Text == FlyFiles.AutoStopNote);
        Assert.Null(app.ReleaseCommand);
    }

    [Fact]
    public void A_web_app_with_no_port_gets_flys_default_and_a_worker_only_file_has_no_web_app()
    {
        var web = Assert.Single(FlyFiles.Read("site", "app = 'site'\n[http_service]\n  force_https = true\n").Services);
        Assert.Equal((ServiceRole.Web, 8080), (web.Role, web.Port));

        var files = FlyFiles.Read("jobs", """
            app = 'jobs'
            [processes]
              runner = 'python -m jobs.run'
              beat = 'python -m jobs.beat'
            """);
        // No section serves either: the default group is the first by name (beat), and both are workers.
        Assert.Equal(["beat", "runner"], files.Services.Select(s => s.Key));
        Assert.Equal(["jobs", "jobs-runner"], files.Services.Select(s => s.Name));
        Assert.All(files.Services, s => Assert.Equal(ServiceRole.Worker, s.Role));
        Assert.All(files.Services, s => Assert.Empty(s.PrivateHosts));
    }

    [Fact]
    public void An_image_with_buildpacks_and_build_arguments_comes_over_as_said_with_notes()
    {
        var files = FlyFiles.Read("status", """
            app = "status"

            [build]
              image = "ghcr.io/acme/status:1.4"
              builder = "paketobuildpacks/builder:base"
              buildpacks = ["gcr.io/paketo-buildpacks/nodejs"]
              build-target = "runtime"

              [build.args]
                NODE_ENV = "production"
                NEXT_PUBLIC_SITE = "https://status.example.com"

            [http_service]
              internal_port = 3000
            """);

        var app = Assert.Single(files.Services);
        Assert.Equal(new MoveCode(null, Image: "ghcr.io/acme/status:1.4"), app.Code);
        Assert.Null(app.Build.DockerfilePath);
        var args = app.Variables.Where(v => v.Note == "A build argument in fly.toml ([build.args]).").ToList();
        Assert.Equal(["NODE_ENV", "NEXT_PUBLIC_SITE"], args.Select(v => v.Key));
        Assert.All(args, v => Assert.True(v.BuildTime));
        Assert.Contains(files.Notes, n => n.Text.StartsWith("fly.toml runs the image ghcr.io/acme/status:1.4 as it is", StringComparison.Ordinal));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("fly.toml builds it with buildpacks (paketobuildpacks/builder:base)", StringComparison.Ordinal));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("fly.toml builds its Dockerfile's runtime stage", StringComparison.Ordinal));
    }

    [Fact]
    public void Experimental_commands_start_the_default_group_and_a_files_name_stands_in_when_it_names_no_app()
    {
        var files = FlyFiles.Read("from-repo", """
            [experimental]
              entrypoint = ["/entry.sh"]
              cmd = ["node", "server.js", "--title", "it's on"]

            [[files]]
              guest_path = "/etc/app/config.json"
              local_path = "config/app.json"
            """);

        var app = Assert.Single(files.Services);
        Assert.Equal(("from-repo", ServiceRole.Worker), (app.Name, app.Role));
        Assert.Equal(("/entry.sh node server.js --title 'it'\\''s on'", "app"), (app.Build.StartCommand, app.Build.Process));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Cant && n.Text.Contains("(/etc/app/config.json)", StringComparison.Ordinal));
    }

    [Fact]
    public void The_deployed_configs_json_reads_as_fly_toml_does()
    {
        using var json = JsonDocument.Parse("""
            {"app": "shop", "primary_region": "iad", "deploy": {"release_command": "./bin/rails db:prepare"},
             "processes": {"app": "./bin/rails server", "worker": "bundle exec sidekiq"},
             "http_service": {"internal_port": 3000, "processes": ["app"], "checks": [{"path": "/up", "protocol": "http"}]},
             "mounts": [{"source": "data", "destination": "/data", "initial_size": 10, "processes": ["app"]}], "env": {"DEBUG": false}}
            """);

        var config = FlyFiles.FromJson(json.RootElement);
        var files = FlyFiles.FromConfig(config, "shop", "Fly's deployed config");

        Assert.Equal(["app", "worker"], files.Services.Select(s => s.Key));
        Assert.Equal((3000, "/up", "./bin/rails db:prepare"), (files.Services[0].Port, files.Services[0].HealthPath, files.Services[0].ReleaseCommand));
        Assert.Equal([new MoveVolume("/data", 10, "data")], files.Services[0].Volumes);
        Assert.Equal(("DEBUG", "false", "From Fly's deployed config."), (files.Services[0].Variables[0].Key, files.Services[0].Variables[0].Value, files.Services[0].Variables[0].Note));
        Assert.Equal(new Dictionary<string, string> { ["app"] = "./bin/rails server", ["worker"] = "bundle exec sidekiq" }, FlyFiles.Processes(config));
        Assert.DoesNotContain(files.Notes, n => n.Text.Contains("secrets aren't in", StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_that_isnt_toml_is_a_note_and_none_is_nothing()
    {
        Assert.Equal(NoteKind.Cant, Assert.Single(FlyFiles.Read("x", "{ not toml at all").Notes).Kind);
        var none = FlyFiles.Read("x", null);
        Assert.Empty(none.Services);
        Assert.Empty(none.Notes);
    }

    [Theory]
    [InlineData(10L, 10)]
    [InlineData("10gb", 10)]
    [InlineData("10 GB", 10)]
    [InlineData("1.5gb", 2)]
    [InlineData("500mb", 1)]
    [InlineData("2048MB", 2)]
    [InlineData("1tb", 1024)]
    [InlineData("3", 3)]
    [InlineData("lots", null)]
    [InlineData("", null)]
    [InlineData(0L, null)]
    public void Sizes_are_read_as_fly_toml_writes_them(object size, int? gb) => Assert.Equal(gb, FlyFiles.SizeGb(size));

    [Fact]
    public void Commands_are_joined_for_a_shell_quoting_only_what_needs_it()
    {
        Assert.Equal("bin/rails server -b 0.0.0.0", FlyFiles.Shell(["bin/rails", "server", "-b", "0.0.0.0"]));
        Assert.Equal("sh -c 'echo $HOME && sleep 1'", FlyFiles.Shell(["sh", "-c", "echo $HOME && sleep 1"]));
        Assert.Equal("echo ''", FlyFiles.Shell(["echo", ""]));
    }

    [Fact]
    public void A_sections_processes_name_its_groups_and_none_is_the_default_groups()
    {
        Assert.Equal("app", FlyFiles.DefaultGroupOf(["worker", "app"]));
        Assert.Equal("api", FlyFiles.DefaultGroupOf(["web", "api"]));
        Assert.Equal("app", FlyFiles.DefaultGroupOf([]));
        Assert.True(FlyFiles.Applies([], "app", "app"));
        Assert.False(FlyFiles.Applies([], "worker", "app"));
        Assert.True(FlyFiles.Applies(["worker"], "worker", "app"));
        Assert.Equal(["shop.flycast", "shop.internal"], FlyFiles.PrivateHosts("Shop", "app", several: false, main: true));
        Assert.Equal(["api.process.shop.internal"], FlyFiles.PrivateHosts("shop", "api", several: true, main: false));
    }
}
