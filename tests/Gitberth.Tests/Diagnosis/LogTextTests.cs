using Gitberth.Diagnosis;

namespace Gitberth.Tests.Diagnosis;

/// <summary>A deploy's log as the rules read it: who wrote each line, and what the container was given.</summary>
public sealed class LogTextTests
{
    private static readonly string[] Log =
    [
        "12:00:05 ==> Building gitberth/shop:3f9c2a1",
        "12:00:06 #7 [build 3/5] RUN npm ci",
        "12:00:06 #7 1.250 \u001b[32madded 212 packages\u001b[0m",
        "12:00:06 #7 1.250",
        "12:00:06 #7 DONE 1.3s",
        "12:00:39 ==> Running the release command: npm run migrate",
        "12:00:39 migrated",
        "12:00:40 ==> Starting the new container",
        "12:00:40 docker run -d --name gb-shop \\",
        "12:00:40   -e PORT=8080 \\",
        "12:00:40   -v gb-shop-data:/data \\",
        "12:00:40   gitberth/shop:3f9c2a1",
        "12:00:44 ==> Last output from the new container:",
        "12:00:44   ready",
        "12:00:44 ",
        "12:00:44 warning: something of Gitberth's",
        "12:00:45 ==> Starting the previous container again",
        "12:00:45 It's back.",
    ];

    [Fact]
    public void Each_line_is_its_writers()
    {
        var log = LogText.OfDeploy(Log);

        Assert.True(log.Started);
        Assert.Equal(["added 212 packages"], log.Build);
        Assert.Equal(["migrated", "ready"], log.App);
        Assert.Equal(["added 212 packages", "migrated", "ready"], log.Said);
    }

    [Fact]
    public void Of_a_build_that_failed_only_the_step_that_did_is_read()
    {
        // As docker compose build writes it: a service's image that was built, then one whose steps ran side by side.
        var log = LogText.OfDeploy(
        [
            "12:00:01 ==> Detected Node.js",
            "12:00:01   | RUN npm ci || echo \"it failed\"",
            "12:00:05 ==> Building the services' images",
            "12:00:05 #1 [internal] load build definition from Dockerfile",
            "12:00:06 #8 [2/3] RUN make web",
            "12:00:06 #8 0.4 web's",
            "12:00:06 #8 DONE 0.5s",
            "12:00:07 #1 [internal] load build definition from Dockerfile",
            "12:00:07 #7 [assets 2/2] RUN make assets",
            "12:00:07 #8 [2/3] RUN make api",
            "12:00:08 #7 0.9 assets'",
            "12:00:08 #8 1.1 api's",
            "12:00:08 #7 CANCELED",
            "12:00:08 #8 ERROR: process \"/bin/sh -c make api\" did not complete successfully: exit code: 2",
            "12:00:08 ------",
            "12:00:08  > [2/3] RUN make api:",
            "12:00:08 1.1 api's",
            "12:00:08 ------",
            "12:00:08 ERROR: failed to solve: process \"/bin/sh -c make api\" did not complete successfully: exit code: 2",
        ]);

        Assert.False(log.Started);
        Assert.Equal(["api's", "ERROR: process \"/bin/sh -c make api\" did not complete successfully: exit code: 2",
            "ERROR: failed to solve: process \"/bin/sh -c make api\" did not complete successfully: exit code: 2"], log.Build);
        Assert.Empty(log.App);
    }

    [Fact]
    public void An_engine_without_buildkit_has_its_lines_as_they_are()
    {
        var log = LogText.OfDeploy(["==> Building x", "STEP 3/9: RUN npm run build", "------", "1 error", "Error: building at STEP \"RUN npm run build\": while running runtime: exit status 1"]);

        Assert.Equal(4, log.Build.Count);
    }

    [Fact]
    public void The_end_of_a_long_log_begins_in_its_build()
    {
        var log = LogText.OfDeploy(["12:00:08 #8 1.1 error TS2322: no", "12:00:08 #8 ERROR: process \"x\" did not complete successfully: exit code: 2"]);

        Assert.False(log.Started);
        Assert.Equal("error TS2322: no", log.Build[0]);
    }

    [Fact]
    public void The_step_that_failed_is_named_as_the_dockerfile_has_it()
    {
        Assert.Equal("RUN make api", LogText.OfDeploy(["==> Building x", "#7 [web 2/2] RUN make web", "#8 [api 2/3] RUN make api", "#7 DONE 1.0s", "#8 1.1 no", "#8 ERROR: process \"x\" did not complete successfully: exit code: 2"]).FailedStep);
        // What BuildKit does by itself, too.
        Assert.Equal("load metadata for docker.io/library/node:99", LogText.OfDeploy(["==> Building x", "#2 [internal] load metadata for docker.io/library/node:99", "#2 ERROR: docker.io/library/node:99: not found"]).FailedStep);
        // None failed, or the end of the log doesn't name it.
        Assert.Null(LogText.OfDeploy(Log).FailedStep);
        Assert.Null(LogText.OfDeploy(["#8 1.1 no", "#8 ERROR: process \"x\" did not complete successfully: exit code: 2"]).FailedStep);
    }

    [Theory]
    [InlineData("==> Using the repo's Dockerfile", ImageBuilder.Dockerfile)]
    [InlineData("==> Using the repo's docker/web.Dockerfile", ImageBuilder.Dockerfile)]
    [InlineData("==> Using your custom Dockerfile", ImageBuilder.Dockerfile)]
    [InlineData("==> Building with Railpack, as the app's settings say", ImageBuilder.Railpack)]
    [InlineData("==> Gitberth doesn't know this kind of project, so Railpack builds it", ImageBuilder.Railpack)]
    [InlineData("==> Detected Next.js", ImageBuilder.Gitberth)]
    [InlineData("==> Cloning https://github.com/acme/shop (main)", null)]
    [InlineData("Detected Next.js", null)]
    public void Who_builds_it_is_in_the_deploys_own_steps(string line, ImageBuilder? builder) => Assert.Equal(builder, LogText.OfDeploy([line, "==> Building x"]).Builder);

    [Fact]
    public void Dotnets_json_logs_have_their_quotes_back() =>
        Assert.Equal(["{\"Message\":\"failed for 'MailOptions' members: \"Host\"\"}"], LogText.OfContainer([@"{""Message"":""failed for \u0027MailOptions\u0027 members: \u0022Host\u0022""}"]).App);

    [Fact]
    public void What_the_container_was_given_is_read_from_its_run_line()
    {
        var ran = LogText.OfDeploy(Log).Ran!;

        Assert.StartsWith("docker run -d --name gb-shop ", ran);
        Assert.Contains("-v gb-shop-data:/data ", ran);
        Assert.EndsWith("gitberth/shop:3f9c2a1 ", ran);
        // A second try's run line stands for the first's; and a build that failed has none.
        Assert.Equal("docker run b ", LogText.OfDeploy(["==> Starting the new container", "docker run a", "==> Starting the new container", "docker run b"]).Ran);
        Assert.Null(LogText.OfDeploy(["==> Building x", "docker run in a build"]).Ran);
    }

    [Fact]
    public void A_containers_output_is_all_its_own()
    {
        var log = LogText.OfContainer(["  one ", "", "\u001b[31mtwo\u001b[0m"]);

        Assert.True(log.Started);
        Assert.Equal(["one", "two"], log.App);
        Assert.Null(log.Ran);
    }

    [Fact]
    public void A_long_line_is_quoted_around_what_matters()
    {
        var match = System.Text.RegularExpressions.Regex.Match(new string('a', 500) + "HERE" + new string('b', 500), "HERE");

        var quote = LogText.Quote(new string('a', 500) + "HERE" + new string('b', 500), match);

        Assert.InRange(quote.Length, 200, LogText.MaxLine + 1);
        Assert.StartsWith("…", quote);
        Assert.EndsWith("…", quote);
        Assert.Contains("HERE", quote);
        Assert.Equal("short", LogText.Quote(" short "));
        Assert.EndsWith("bbb", LogText.Quote(new string('a', 500) + new string('b', 10), System.Text.RegularExpressions.Regex.Match(new string('a', 500) + "bbbbbbbbbb", "b")));
    }
}
