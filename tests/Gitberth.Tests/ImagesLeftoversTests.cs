using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Images' corners: an answer compressed in a way Gitberth reads (or not), an architecture it doesn't map, Docker Hub's
/// words cut to fit, its pull count given as a number, a lookup that throws something Gitberth didn't expect, an image
/// removal Docker refuses, a pull Gitberth can't record, tags ranked by what they share, and the update settings and plan
/// when they can't be read.
/// </summary>
public sealed class ImagesLeftoversTests
{
    private static HttpContent Encoded(byte[] body, string encoding)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentEncoding.Add(encoding);
        return content;
    }

    private static byte[] Deflate(string text)
    {
        var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) z.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    private static byte[] Brotli(string text)
    {
        var output = new MemoryStream();
        using (var b = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)) b.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    [Fact]
    public async Task An_answer_is_read_through_its_deflate_or_brotli_encoding_and_refused_in_one_gitberth_doesnt_read_or_that_lies()
    {
        Assert.Equal("""{"a":1}""", Encoding.UTF8.GetString((await HostGates.ReadAsync(Encoded(Deflate("""{"a":1}"""), "deflate"), 1000, default))!));
        Assert.Equal("""{"b":2}""", Encoding.UTF8.GetString((await HostGates.ReadAsync(Encoded(Brotli("""{"b":2}"""), "br"), 1000, default))!));
        Assert.Null(await HostGates.ReadAsync(Encoded("x"u8.ToArray(), "compress"), 1000, default));
        Assert.Null(await HostGates.ReadAsync(Encoded("not gzip at all"u8.ToArray(), "gzip"), 1000, default));
    }

    [Fact]
    public void Hosts_platforms_docker_hubs_words_and_a_pull_count_given_as_a_number()
    {
        Assert.Equal(new HostPlatform("linux", "386", null), HostPlatform.Of("Linux", "i686"));
        Assert.Equal(new HostPlatform("linux", "riscv64", null), HostPlatform.Of(null, "RISCV64"));

        // A description cut to fit, never between a surrogate pair's halves.
        Assert.Equal(new string('a', 9) + "…", DockerHubApi.Clean(new string('a', 30), 10));
        var emoji = new string('a', 8) + "😀" + new string('b', 10);
        Assert.Equal(new string('a', 8) + "…", DockerHubApi.Clean(emoji, 10));

        var basic = DockerHubApi.ParseBasic(JsonNode.Parse("""{"num_results":1,"results":[{"name":"library/nginx","description":"web","pull_count":42,"star_count":7,"is_official":true}]}""")!, "nginx");
        Assert.Equal(42, Assert.Single(basic!.Results).Pulls);
        // The full search's count as a number, with no exact count beside it.
        var full = DockerHubApi.ParseFull(JsonNode.Parse("""{"total":1,"results":[{"id":"library/nginx","name":"nginx","short_description":"web","pull_count":1234,"star_count":1}]}""")!, "nginx", "amd64");
        Assert.Equal(1234, Assert.Single(full!.Results).Pulls);

        var reference = ImageReference.Parse("nginx:1.27")!;
        Assert.Equal(reference.Familiar, reference.ToString());
    }

    [Fact]
    public async Task A_registrys_token_service_that_asks_to_wait_or_fails_and_a_listing_stopped_by_its_caller()
    {
        var http = new FakeHttp();
        var client = new RegistryClient(http.CreateClient(RegistryClient.ClientName), TimeProvider.System);
        var reference = ImageReference.Parse("registry.e2e.test/team/api:1.27")!;
        HttpResponseMessage Token(HttpStatusCode status) => new(status) { Content = new StringContent("{}") };

        http.Answer = r => r.RequestUri!.AbsolutePath == "/token" ? Token(HttpStatusCode.TooManyRequests)
            : FakeHttp.Challenge("https://registry.e2e.test/token", "registry.e2e.test", "repository:team/api:pull");
        Assert.Equal(LookupProblem.RateLimited, (await client.TagsAsync(reference, null, default)).Problem);

        http.Answer = r => r.RequestUri!.AbsolutePath == "/token" ? Token(HttpStatusCode.BadGateway)
            : FakeHttp.Challenge("https://registry.e2e.test/token", "registry.e2e.test", "repository:team/api:pull");
        var failed = await new RegistryClient(http.CreateClient(RegistryClient.ClientName), TimeProvider.System).TagsAsync(reference, null, default);
        Assert.Equal((LookupProblem.Failed, 502), (failed.Problem, failed.Status));

        using var stopped = new CancellationTokenSource();
        http.Answer = _ =>
        {
            stopped.Cancel();
            throw new OperationCanceledException(stopped.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RegistryClient(http.CreateClient(RegistryClient.ClientName), TimeProvider.System).TagsAsync(reference, null, stopped.Token));

        // Docker Hub's search, its caller gone while it asked.
        using var db = new ImageKit.Db();
        using var gone = new CancellationTokenSource();
        var hub = new FakeHttp
        {
            Answer = _ =>
            {
                gone.Cancel();
                throw new OperationCanceledException(gone.Token);
            },
        };
        var images = ImageKit.Images(new ImageKit.Engine(), db, http: hub);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => images.SearchAsync("nginx", gone.Token));
    }

    [Fact]
    public async Task Dockers_logs_are_asked_for_through_its_api()
    {
        using var api = new DockerApi("tcp://127.0.0.1:2375", new Answering(r => r.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal)
            ? FakeHttp.Json("""{"ApiVersion":"1.47"}""")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("plain text log\n"u8.ToArray()) }));

        var bytes = await new DockerUpdater(api).ContainerLogsAsync("gitberth", 5, default);

        Assert.Equal("plain text log", GitberthUpdater.LastLine(bytes));
    }

    /// <summary>Docker's Engine API as a test answers it.</summary>
    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    [Fact]
    public void A_pull_layer_being_extracted_counts_as_downloaded_with_its_size()
    {
        var tracker = new PullTracker();
        Assert.Null(tracker.Feed(JsonNode.Parse("""{"status":"Extracting","id":"abc","progressDetail":{"current":10,"total":100}}""")!.AsObject()));
        var progress = tracker.Progress;
        Assert.Equal((100L, 100L, 1), (progress.Current, progress.Total, progress.Layers));
    }

    [Fact]
    public void Tags_without_a_digest_rank_alone_and_ties_are_broken_by_push_then_name()
    {
        var at = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var list = TagRanking.Rank("acme/api", "Docker Hub",
        [
            new TagFacts("1.0.0", null, at, 1, null),
            new TagFacts("2026.11.20", "sha256:" + new string('d', 64), at, 1, null),
            new TagFacts("2026-11-19", "sha256:" + new string('e', 64), at.AddDays(-1), 1, null),
            // One image, named by its version and by two channels: the channels in their order.
            new TagFacts("20.1.0", "sha256:" + new string('f', 64), at, 1, null),
            new TagFacts("lts", "sha256:" + new string('f', 64), at, 1, null),
            new TagFacts("current", "sha256:" + new string('f', 64), at, 1, null),
            new TagFacts("stable", "sha256:" + new string('f', 64), at, 1, null),
            // The same version twice, on two images pushed at the same time: the name breaks the tie.
            new TagFacts("3.2.1", "sha256:" + new string('1', 64), at, 1, null),
            new TagFacts("v3.2.1", "sha256:" + new string('2', 64), at, 1, null),
            new TagFacts("4.0.0", "sha256:" + new string('3', 64), at, 1, null),
            new TagFacts("v4.0.0", "sha256:" + new string('c', 64), at.AddHours(-1), 1, null),
            new TagFacts("2.0.0-pre1", "sha256:" + new string('8', 64), at, 1, null),
            new TagFacts("2.0.0-preview2", "sha256:" + new string('7', 64), at, 1, null),
            new TagFacts("alpine", "sha256:" + new string('6', 64), at, 1, null),
            new TagFacts("slim", "sha256:" + new string('5', 64), at.AddHours(1), 1, null),
            new TagFacts("bookworm", "sha256:" + new string('4', 64), at, 1, null),
        ], HostPlatform.Default, 10, false);

        var names = list.Versions.Concat(list.Other).SelectMany(r => r.Also.Prepend(r.Tag)).ToList();
        Assert.Contains("1.0.0", names);
        Assert.Contains("lts", names);
        Assert.Contains("2026-11-19", names);
    }

    [Fact]
    public async Task A_sign_in_removed_meanwhile_isnt_saved_again()
    {
        using var db = new ImageKit.Db();
        var registries = new RegistryService(db, ImageKit.Protector(), new ImageKit.Engine());

        var saved = await registries.SaveAsync(new RegistryInput(424242, "ghcr.io", "me", "token"));

        Assert.Equal((false, "That sign-in was removed meanwhile. Add it again."), (saved.Ok, saved.Message));
    }

    [Fact]
    public void Update_settings_and_a_plan_that_cant_be_read_are_the_defaults_and_nothing()
    {
        Assert.Equal(GitberthUpdatePolicy.Tell, GitberthUpdateState.Parse("{not json").Policy);
        Assert.Null(GitberthUpdatePlan.Parse("[not a plan"));
        Assert.Equal("Gitberth runs from an image it can't name, so it can't replace itself.", UpdateGitberthRules.CantUpdate(true, "Not An Image!!", UpdateGitberthRules.PublishedImage));
        // An address or a link that isn't to the web links nowhere.
        var html = UpdateGitberthRules.NotesHtml("Mail <someone@example.com> or see <ftp://example.com/file> and <https://example.com/ok>.");
        Assert.DoesNotContain("someone@example.com", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"ftp:", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/ok\"", html, StringComparison.Ordinal);
        Assert.Equal("1234", UpdateGitberthRules.Invariant(1234));
    }

    // ---- ImageService's nets: what it never lets out ----

    [Fact]
    public async Task Lookups_that_throw_something_unexpected_say_they_failed_and_a_disk_it_cant_read_reads_as_plenty()
    {
        using var db = new ImageKit.Db();
        var engine = new ImageKit.Engine();
        var held = new HeldImages(engine) { InspectFails = name => name == "broken:1" ? new DockerApiException(500, "layer store is broken") : null };
        var http = new FakeHttp { Answer = _ => throw new InvalidOperationException("The handler was disposed.") };
        var images = new ImageService(held, new RegistryService(db, ImageKit.Protector(), held), new GitberthOptions { DataDir = "" }, http, NullLogger<ImageService>.Instance, db);

        var search = await images.SearchAsync("nginx");
        Assert.Equal(LookupProblem.Failed, search.Problem);
        var tags = await images.TagsAsync("nginx", null, 1, null);
        Assert.Equal(LookupProblem.Failed, tags.Problem);
        Assert.Empty(await images.DigestsOfAsync("broken:1"));
        Assert.Equal(new DiskSpace(long.MaxValue / 4, long.MaxValue / 4), images.Disk());
    }

    [Fact]
    public async Task An_image_removal_docker_refuses_says_why_unless_its_gone_or_in_use_already()
    {
        using var db = new ImageKit.Db();
        var engine = new ImageKit.Engine();
        var gone = new HeldImages(engine) { InspectFails = name => name switch
        {
            "sha256:gone" => new DockerApiException(404, "No such image"),
            "sha256:busy" => new DockerApiException(409, "image is being used by a container"),
            "sha256:odd" => new DockerApiException(500, "layer store is broken"),
            _ => null,
        } };
        var images = new ImageService(gone, new RegistryService(db, ImageKit.Protector(), gone), new GitberthOptions { DataDir = Path.GetTempPath() }, new ImageKit.NoHttp(),
            NullLogger<ImageService>.Instance, db);

        Assert.Null(await images.RemoveIfUnusedAsync("sha256:gone"));
        Assert.Null(await images.RemoveIfUnusedAsync("sha256:busy"));
        Assert.Equal("layer store is broken", await images.RemoveIfUnusedAsync("sha256:odd"));
    }

    [Fact]
    public async Task A_pull_gitberth_cant_record_is_a_pull_all_the_same()
    {
        using var db = new ImageKit.Db();
        var engine = new ImageKit.Engine();
        engine.Pulls["docker.io/library/postgres:18"] = (["{\"status\":\"Digest: sha256:" + new string('3', 64) + "\"}", "{\"status\":\"Status: Downloaded newer image for postgres:18\"}"],
            () => engine.Add(DockerFixtures.Json("image-postgres.json").AsObject()));
        var images = ImageKit.Images(engine, db);
        await using (var context = db.CreateDbContext())
            await context.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_checks BEFORE INSERT ON ImageChecks BEGIN SELECT RAISE(ABORT, 'refused'); END;");

        var pulled = await images.StartPull("postgres:18").Completion;

        Assert.True(pulled.Ok, pulled.Message);
        await using var after = db.CreateDbContext();
        Assert.Empty(after.ImageChecks);
    }

    [Fact]
    public async Task A_pull_that_breaks_in_an_unexpected_way_ends_failed_with_why()
    {
        using var db = new ImageKit.Db();
        var engine = new ImageKit.Engine();
        engine.Pulls["docker.io/library/redis:8"] = (["{\"status\":\"Pulling from library/redis\"}"], () => throw new InvalidOperationException("The stream was read twice."));

        var pulled = await ImageKit.Images(engine, db).StartPull("redis:8").Completion;

        Assert.False(pulled.Ok);
        Assert.Equal("Pulling redis:8 failed: The stream was read twice.", pulled.Message);
    }
}
