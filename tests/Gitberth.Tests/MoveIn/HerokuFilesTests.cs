using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Heroku's files in a repo, read as "A repository" reads them: the Procfile (an app per process type, each running its own
/// line, the release command), app.json (variables with values, descriptions, a generated secret, ones to type; Heroku
/// Postgres and Redis as new databases; formation; scripts; buildpacks) and heroku.yml (a note).
/// </summary>
public sealed class HerokuFilesTests
{
    private const string Procfile = """
        web: bundle exec puma -C config/puma.rb
        worker: bundle exec sidekiq -C config/sidekiq.yml
        release: bin/rails db:migrate

        # the clock runs the scheduled jobs
        clock:  bundle exec clockwork lib/clock.rb
        """;

    private const string AppJson = """
        {
          "name": "Shop",
          "description": "A small shop on Rails",
          "repository": "https://github.com/acme/shop.git",
          "keywords": ["rails", "shop"],
          "stack": "heroku-24",
          "env": {
            "RAILS_ENV": "production",
            "SECRET_KEY_BASE": { "description": "Signs the cookies", "generator": "secret" },
            "STRIPE_SECRET_KEY": { "description": "From the Stripe dashboard.", "required": true },
            "SENTRY_DSN": { "description": "Where errors are reported", "required": false },
            "WEB_CONCURRENCY": { "description": "Puma's workers", "value": "2" },
            "MAX_THREADS": 5
          },
          "formation": {
            "web": { "quantity": 2, "size": "standard-2x" },
            "worker": { "quantity": 1, "size": "standard-1x" },
            "clock": { "quantity": 0, "size": "basic" }
          },
          "addons": [
            "heroku-postgresql:essential-0",
            { "plan": "heroku-redis:mini", "as": "CACHE" },
            "scheduler",
            "papertrail:choklad"
          ],
          "buildpacks": [ { "url": "heroku/nodejs" }, { "url": "heroku/ruby" } ],
          "scripts": { "postdeploy": "bin/rails db:seed", "pr-predestroy": "bin/cleanup" },
          "environments": { "test": { "scripts": { "test": "bin/rails test" } }, "review": { "addons": ["heroku-postgresql:essential-0"] } }
        }
        """;

    [Fact]
    public void A_procfile_makes_an_app_per_process_type_each_running_its_line_and_the_release_command()
    {
        var files = HerokuFiles.Read("shop", Procfile);

        Assert.Equal(["web", "worker", "clock"], files.Services.Select(s => s.Key));
        Assert.Equal(["shop", "shop-worker", "shop-clock"], files.Services.Select(s => s.Name));
        Assert.Equal([ServiceRole.Web, ServiceRole.Worker, ServiceRole.Worker], files.Services.Select(s => s.Role));
        Assert.Equal(["web", "worker", "clock"], files.Services.Select(s => s.Build.Process));
        Assert.Equal("bin/rails db:migrate", files.Services[0].ReleaseCommand);
        Assert.All(files.Services.Skip(1), s => Assert.Null(s.ReleaseCommand));
        Assert.All(files.Services, s => Assert.True(s.Code.NeedsRepo && s.Include));
        Assert.Empty(files.Notes);
        Assert.Empty(files.Datastores);
        // The same lines a deploy reads.
        Assert.Equal(("clock", "bundle exec clockwork lib/clock.rb"), (HerokuFiles.Processes(Procfile)[3].Key, HerokuFiles.Processes(Procfile)[3].Value));
    }

    [Fact]
    public void App_json_brings_its_repo_formation_and_variables_to_every_app()
    {
        var files = HerokuFiles.Read("shop", Procfile, AppJson);

        var (web, worker, clock) = (files.Services[0], files.Services[1], files.Services[2]);
        Assert.All(files.Services, s => Assert.Equal("https://github.com/acme/shop", s.Code.RepoUrl));
        Assert.Equal((2, 1), (web.Instances, worker.Instances));
        Assert.Contains(web.Notes, n => n.Text == "app.json's formation runs 2 standard-2x dynos of it on Heroku: it runs once here.");
        Assert.Contains(worker.Notes, n => n.Text == "app.json's formation runs 1 standard-1x dyno of it on Heroku.");
        Assert.False(clock.Include);
        Assert.Contains(clock.Notes, n => n.Text.StartsWith("app.json's formation runs none of it (0 dynos)"));

        foreach (var app in files.Services)
        {
            MoveVariable Var(string key) => Assert.Single(app.Variables, v => v.Key == key);
            Assert.Equal(6, app.Variables.Count);
            Assert.Equal(("production", false), (Var("RAILS_ENV").Value, Var("RAILS_ENV").Secret));
            Assert.Equal(("2", "Puma's workers"), (Var("WEB_CONCURRENCY").Value, Var("WEB_CONCURRENCY").Note));
            Assert.Equal("5", Var("MAX_THREADS").Value);
            // Heroku makes this one: so does Gitberth, the same for every app.
            var secret = Var("SECRET_KEY_BASE");
            Assert.Matches("^[0-9a-f]{64}$", secret.Value);
            Assert.True(secret.Secret);
            Assert.Equal(web.Variables.Single(v => v.Key == "SECRET_KEY_BASE").Value, secret.Value);
            // One to type; an optional one is left out unless it's given.
            var stripe = Var("STRIPE_SECRET_KEY");
            Assert.Equal((null, true, true, true), (stripe.Value, stripe.Unreadable, stripe.Secret, stripe.Include));
            Assert.Equal("app.json asks for it when the app is made: type it here (From the Stripe dashboard).", stripe.Note);
            var sentry = Var("SENTRY_DSN");
            Assert.Equal((null, true, true, false), (sentry.Value, sentry.Unreadable, sentry.Secret, sentry.Include));
            Assert.Equal("Optional in app.json: type a value to use it (Where errors are reported).", sentry.Note);
        }
        // Each app has its own copy, for the review to change one app's.
        Assert.NotSame(web.Variables[0], worker.Variables[0]);
    }

    [Fact]
    public void App_jsons_postgres_and_redis_are_new_databases_and_its_other_add_ons_scripts_and_buildpacks_notes()
    {
        var files = HerokuFiles.Read("shop", Procfile, AppJson);

        Assert.Equal(["database", "cache"], files.Datastores.Select(d => d.Key));
        var (pg, redis) = (files.Datastores[0], files.Datastores[1]);
        Assert.Equal((DatastoreKind.Postgres, DataChoice.Empty, null), (pg.Kind, pg.Suggested, pg.Url));
        Assert.Equal([new DatastoreUse("web", "DATABASE_URL"), new DatastoreUse("worker", "DATABASE_URL"), new DatastoreUse("clock", "DATABASE_URL")], pg.UsedBy);
        Assert.Equal((DatastoreKind.Redis, DataChoice.Empty), (redis.Kind, redis.Suggested));
        Assert.All(redis.UsedBy, u => Assert.Equal("CACHE_URL", u.Variable));

        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Heroku Scheduler's jobs aren't in Heroku's API or the repo"));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("app.json adds the add-on papertrail:choklad on Heroku: it isn't made here."));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Info && n.Text == "Heroku built it with heroku/nodejs and heroku/ruby: Gitberth finds the language itself, so they aren't needed here.");
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Step && n.Text == "app.json's postdeploy script (`bin/rails db:seed`) ran once after Heroku made the app: run it once here, after the first deploy.");
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("app.json's pr-predestroy script is for Heroku's review apps"));
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("app.json's environments (test, review) are settings for Heroku CI and review apps"));
        Assert.DoesNotContain(files.Notes, n => n.Text == HerokuFiles.DockerNote);
    }

    [Fact]
    public void Without_a_procfile_web_starts_as_detection_says_and_a_formation_type_with_no_line_is_noted()
    {
        var files = HerokuFiles.Read("api", null, """{"formation":{"web":{"quantity":1},"worker":{"quantity":1}},"addons":[{"plan":"heroku-postgresql","as":"main_db"},"heroku-postgresql"]}""");

        var web = Assert.Single(files.Services);
        Assert.Equal(("web", "api", ServiceRole.Web), (web.Key, web.Name, web.Role));
        Assert.Null(web.Build.Process);
        Assert.Contains(files.Notes, n => n.Kind == NoteKind.Cant && n.Text == "app.json's formation runs worker, which the Procfile has no line for: it doesn't come over.");
        // "as" names the variable; the default one is DATABASE_URL.
        Assert.Equal(["MAIN_DB_URL", "DATABASE_URL"], files.Datastores.Select(d => d.UsedBy.Single().Variable));
    }

    [Fact]
    public void Heroku_yml_is_a_note_and_files_that_cant_be_read_say_so()
    {
        var docker = HerokuFiles.Read("site", null, null, "build:\n  docker:\n    web: Dockerfile\nrun:\n  web: bundle exec puma -C config/puma.rb\n");
        var web = Assert.Single(docker.Services);
        Assert.Null(web.Build.Process);
        Assert.Equal([new MoveNote(NoteKind.Info, HerokuFiles.DockerNote)], docker.Notes);

        var broken = HerokuFiles.Read("site", "web: node server.js\n", "{ \"env\": { ");
        Assert.Equal("web", Assert.Single(broken.Services).Build.Process);
        Assert.Contains(broken.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("app.json isn't a JSON object Gitberth can read"));

        var empty = HerokuFiles.Read("site", "# nothing here yet\n");
        Assert.Null(Assert.Single(empty.Services).Build.Process);
        Assert.Contains(empty.Notes, n => n.Text.StartsWith("The Procfile has no line Gitberth can read"));
    }

    [Theory]
    [InlineData("heroku/python", true)]
    [InlineData("https://github.com/heroku/heroku-buildpack-nodejs.git", true)]
    [InlineData("https://buildpack-registry.s3.amazonaws.com/buildpacks/heroku/php.tgz", true)]
    [InlineData("heroku-community/apt", false)]
    [InlineData("https://github.com/heroku/heroku-buildpack-google-chrome", false)]
    [InlineData("https://github.com/jontewks/puppeteer-heroku-buildpack", false)]
    public void Herokus_language_buildpacks_arent_needed_and_any_other_doesnt_come_over(string buildpack, bool language)
    {
        var note = Assert.Single(HerokuFiles.BuildpackNotes([buildpack]));

        Assert.Equal(language ? NoteKind.Info : NoteKind.Cant, note.Kind);
        Assert.Contains(buildpack, note.Text);
    }

    [Theory]
    [InlineData("https://github.com/acme/shop.git", "https://github.com/acme/shop")]
    [InlineData("git@github.com:acme/shop.git", "https://github.com/acme/shop")]
    [InlineData("https://gitlab.com/acme/sub/shop", "https://gitlab.com/acme/sub/shop")]
    [InlineData("https://bitbucket.org/acme/shop", "https://bitbucket.org/acme/shop")]
    [InlineData("https://example.com/acme/shop", null)]
    [InlineData("", null)]
    public void App_jsons_repository_is_a_plain_https_url_on_github_gitlab_or_bitbucket(string repository, string? url) =>
        Assert.Equal(url, HerokuFiles.RepoUrl(repository));
}
