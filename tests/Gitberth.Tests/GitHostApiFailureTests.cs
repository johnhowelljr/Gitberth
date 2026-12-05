using System.Net;
using Gitberth.Git;
using Gitberth.Services;

namespace Gitberth.Tests;

/// <summary>
/// What Bitbucket, Forgejo/Gitea, GitLab and GitHub's APIs say when they refuse, fail or can't be reached, as Gitberth puts
/// it: each refusal in plain words with what the token needs, a write's refusal marked as a bad token, a missing permission,
/// a rate limit or a moment's failure (so the keeper knows whether to try again), and answers that can't be read said as
/// such, never thrown at the caller as JSON errors. Every host is a stand-in: nothing here reaches the network.
/// </summary>
public sealed class GitHostApiFailureTests : IDisposable
{
    private readonly HostsDb _hosts = new();
    private readonly GitLabStub _host = new();

    public void Dispose() => _hosts.Dispose();

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "{}") => GitLabStub.Json(status, body);

    private static HttpResponseMessage Text(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "text/plain") };

    // ---- Bitbucket ----

    private static readonly BitbucketRepoRef Site = new("acme", "site");
    private static readonly BitbucketApi.Connection Signed = new("acme", "s3cr3t-api-key");
    private static readonly BitbucketApi.Connection Anonymous = new(null, null);

    private BitbucketApi Bitbucket() => new(new GitLabStub.Factory(_host), _hosts.Store);

    [Fact]
    public async Task Bitbucket_test_says_whose_the_token_is_or_why_it_cant_tell()
    {
        var api = Bitbucket();
        _host.Respond = _ => Answer(HttpStatusCode.Forbidden);
        Assert.Equal(new BitbucketCheck(true, null, "Bitbucket took the token but won't say whose it is: give it the account read permission too."),
            await api.CheckAsync("acme", "s3cr3t"));
        _host.Respond = _ => Answer(HttpStatusCode.InternalServerError);
        Assert.Equal(new BitbucketCheck(null, null, "Bitbucket answered 500 when asked who the token is."), await api.CheckAsync("acme", "s3cr3t"));
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.Equal(new BitbucketCheck(null, null, "Bitbucket couldn't be reached (No route to host)."), await api.CheckAsync("acme", "s3cr3t"));
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        Assert.Equal(new BitbucketCheck(null, null, "Bitbucket didn't answer in time."), await api.CheckAsync("acme", "s3cr3t"));
        _host.Respond = _ => Text(HttpStatusCode.OK, "<html>a proxy's page</html>");
        Assert.Equal(new BitbucketCheck(null, null, "Bitbucket's answer couldn't be read."), await api.CheckAsync("acme", "s3cr3t"));
    }

    [Fact]
    public async Task Bitbucket_lists_the_repos_the_token_sees_and_says_when_a_pull_request_was_merged()
    {
        var api = Bitbucket();
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/2.0/repositories" => Answer(HttpStatusCode.OK, """
                {"values":[
                  {"full_name":"acme/site","is_private":true,"description":"The site","links":{"html":{"href":"https://bitbucket.org/acme/site"}}},
                  {"full_name":"acme/docs"},
                  {"name":"no full name"}]}
                """),
            "/2.0/repositories/acme/site/pullrequests/1" => Answer(HttpStatusCode.OK, """{"state":"MERGED"}"""),
            "/2.0/repositories/acme/site/pullrequests/2" => Answer(HttpStatusCode.OK, """{"state":"DECLINED"}"""),
            "/2.0/repositories/acme/site/pullrequests/3" => Answer(HttpStatusCode.OK, """{"state":"SUPERSEDED"}"""),
            "/2.0/repositories/acme/site/pullrequests/4" => Answer(HttpStatusCode.OK, """{"state":"OPEN"}"""),
            "/2.0/repositories/acme/site/pullrequests/5" => Text(HttpStatusCode.OK, "not json"),
            "/2.0/repositories/acme/site/pullrequests/6" => throw new HttpRequestException("reset"),
            _ => Answer(HttpStatusCode.NotFound),
        };
        var repos = await api.ListReposAsync(Signed);
        Assert.Equal([new HostRepo("acme/site", "https://bitbucket.org/acme/site", true, "The site"), new HostRepo("acme/docs", "https://bitbucket.org/acme/docs", false)], repos);

        Assert.Equal([true, false, false, null, null, null, null], [
            await api.MergedAsync(Site, 1), await api.MergedAsync(Site, 2), await api.MergedAsync(Site, 3), await api.MergedAsync(Site, 4),
            await api.MergedAsync(Site, 5), await api.MergedAsync(Site, 6), await api.MergedAsync(Site, 7)]);
    }

    [Fact]
    public async Task Bitbucket_finds_its_own_comment_and_a_refused_read_of_comments_or_webhooks_is_said_as_the_features_refusal()
    {
        var api = Bitbucket();
        _host.Respond = _ => Answer(HttpStatusCode.OK, """
            {"values":[
              {"id":7,"deleted":true,"content":{"raw":"<!-- gitberth -->old"}},
              {"id":8,"content":{"raw":"someone else"}},
              {"id":9,"content":{"raw":"<!-- gitberth -->preview"}}]}
            """);
        Assert.Equal(9, await api.FindCommentAsync(Signed, Site, 3, "<!-- gitberth -->"));

        (HttpStatusCode Status, bool Bad, bool Missing, bool Limited, bool Retry)[] cases =
        [
            (HttpStatusCode.Unauthorized, true, false, false, false), (HttpStatusCode.Forbidden, false, true, false, false),
            (HttpStatusCode.NotFound, false, true, false, false), (HttpStatusCode.TooManyRequests, false, false, true, false),
            (HttpStatusCode.BadGateway, false, false, false, true), (HttpStatusCode.Conflict, false, false, false, false),
        ];
        foreach (var c in cases)
        {
            _host.Respond = _ => Answer(c.Status);
            var comments = await Assert.ThrowsAsync<BitbucketWriteException>(() => api.FindCommentAsync(Signed, Site, 3, "<!-- gitberth -->"));
            Assert.Equal((c.Bad, c.Missing, c.Limited, c.Retry), (comments.BadToken, comments.MissingPermission, comments.RateLimited, comments.RetrySoon));
            var hooks = await Assert.ThrowsAsync<BitbucketWriteException>(() => api.ListHooksAsync(Signed, Site));
            Assert.Equal((c.Bad, c.Missing, c.Limited, c.Retry), (hooks.BadToken, hooks.MissingPermission, hooks.RateLimited, hooks.RetrySoon));
            if (c.Missing)
            {
                Assert.Equal("The Bitbucket token isn't allowed to read acme/site's webhooks. It needs the webhooks permission (read and write), and admin rights on the repository. "
                    + "Gitberth stops trying on this repository for an hour, or until the token is saved again.", hooks.Message);
                Assert.Contains("It needs the pull requests permission (read and write).", comments.Message);
            }
        }
        // No answer at all is for a moment.
        _host.Respond = _ => throw new HttpRequestException("reset");
        Assert.True((await Assert.ThrowsAsync<BitbucketWriteException>(() => api.ListHooksAsync(Signed, Site))).RetrySoon);
        Assert.Equal("the repositories permission (read and write)", BitbucketApi.NeedFor(GitHubFeature.Statuses));
    }

    [Fact]
    public async Task Bitbucket_removes_a_second_webhook_it_knows_and_says_why_a_write_was_refused()
    {
        var api = Bitbucket();
        // A webhook Gitberth never listed isn't asked about.
        await api.DeleteHookAsync(Signed, Site, 12345);
        Assert.Empty(_host.Calls);

        _host.Respond = r => r.Method == HttpMethod.Get
            ? Answer(HttpStatusCode.OK, """{"values":[{"uuid":"{aaaa-1111}","url":"https://hooks.example.com/hooks/bitbucket","active":true,"events":["repo:push"]},{"url":"no uuid"}]}""")
            : Answer(HttpStatusCode.NotFound);
        var hook = Assert.Single(await api.ListHooksAsync(Signed, Site));
        Assert.Equal((BitbucketApi.HookNumber("{aaaa-1111}"), "https://hooks.example.com/hooks/bitbucket", true), (hook.Id, hook.Url, hook.Active));
        Assert.Equal(["repo:push"], hook.Events);
        // Gone already: that's removed.
        await api.DeleteHookAsync(Signed, Site, hook.Id);
        Assert.StartsWith("DELETE /2.0/repositories/acme/site/hooks/", _host.Calls[^1]);

        // Bitbucket's own words when it fails the delete.
        _host.Respond = r => r.Method == HttpMethod.Get ? null : Answer(HttpStatusCode.InternalServerError, """{"error":{"message":"Something broke"}}""");
        var failed = await Assert.ThrowsAsync<BitbucketWriteException>(() => api.DeleteHookAsync(Signed, Site, hook.Id));
        Assert.Equal(("Bitbucket didn't let Gitberth remove a second copy of its webhook from acme/site: Something broke (HTTP 500).", true), (failed.Message, failed.RetrySoon));

        // The other refusals of a write: the rate limit, no sign-in at all, a permission, and a reason phrase when its words aren't JSON.
        _host.Respond = _ => Answer(HttpStatusCode.TooManyRequests);
        Assert.True((await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"))).RateLimited);
        _host.Respond = _ => Answer(HttpStatusCode.BadRequest);
        Assert.True((await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Anonymous, Site, 3, "hi"))).BadToken);
        _host.Respond = _ => Answer(HttpStatusCode.Forbidden);
        Assert.True((await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"))).MissingPermission);
        _host.Respond = _ => Text(HttpStatusCode.BadRequest, "<html>nope</html>");
        Assert.Equal("Bitbucket didn't let Gitberth comment on acme/site's pull request #3: Bad Request (HTTP 400).",
            (await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"))).Message);
        // A write that can't reach Bitbucket is for a moment.
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        var late = await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"));
        Assert.Equal(("Bitbucket didn't answer in time.", true), (late.Message, late.RetrySoon));
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.Equal("Bitbucket couldn't be reached (No route to host).", (await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"))).Message);

        // Done, but what it made can't be read back.
        _host.Respond = _ => Text(HttpStatusCode.Created, "made");
        Assert.Equal("Bitbucket didn't say which comment it made.", (await Assert.ThrowsAsync<BitbucketWriteException>(() => api.CreateCommentAsync(Signed, Site, 3, "hi"))).Message);
        Assert.Null(await api.SaveHookAsync(Signed, Site, null, "https://hooks.example.com/hooks/bitbucket", "secret"));
    }

    [Fact]
    public async Task Bitbucket_says_why_a_repository_variable_wasnt_saved_or_deleted()
    {
        var api = Bitbucket();
        const string listed = """{"values":[{"uuid":"{v-1}","key":"APP_MODE","value":"demo","secured":false}]}""";
        (HttpStatusCode Status, string Says)[] cases =
        [
            (HttpStatusCode.Unauthorized, "Bitbucket refused the user name and token. Update them in Settings › Git hosts."),
            (HttpStatusCode.Forbidden, "The Bitbucket token isn't allowed to save the variable APP_MODE to acme/site: it needs the pipelines permission to edit variables, and admin rights on the repository."),
            (HttpStatusCode.NotFound, "Bitbucket couldn't save the variable APP_MODE to acme/site: the repository isn't there, or the token can't see it."),
            (HttpStatusCode.TooManyRequests, "Bitbucket's rate limit is used up for the moment, so Gitberth couldn't save the variable APP_MODE to acme/site. Try again in a minute."),
            (HttpStatusCode.BadRequest, "Bitbucket didn't save the variable APP_MODE to acme/site: The value is too long (HTTP 400)."),
        ];
        foreach (var (status, says) in cases)
        {
            _host.Respond = r => r.Method == HttpMethod.Get ? Answer(HttpStatusCode.OK, listed) : Answer(status, """{"error":{"message":"The value is too long"}}""");
            var refused = await Assert.ThrowsAsync<BitbucketApiException>(() => api.SetVariableAsync(Signed, Site, "APP_MODE", "live"));
            Assert.Equal((says, (HttpStatusCode?)status), (refused.Message, refused.Status));
        }
        _host.Respond = r => r.Method == HttpMethod.Get ? Answer(HttpStatusCode.OK, listed) : Answer(HttpStatusCode.Forbidden);
        Assert.Equal("The Bitbucket token isn't allowed to delete the variable APP_MODE from acme/site: it needs the pipelines permission to edit variables, and admin rights on the repository.",
            (await Assert.ThrowsAsync<BitbucketApiException>(() => api.DeleteVariableAsync(Signed, Site, "APP_MODE"))).Message);
    }

    [Fact]
    public async Task Bitbucket_says_why_a_list_couldnt_be_read()
    {
        var api = Bitbucket();
        (HttpStatusCode Status, string Body, bool Json, BitbucketApi.Connection Conn, string Says)[] cases =
        [
            (HttpStatusCode.Unauthorized, "{}", true, Signed, "Bitbucket refused the user name and token. Update them in Settings › Git hosts."),
            (HttpStatusCode.Forbidden, "{}", true, Signed, "The Bitbucket token isn't allowed to read acme/site's repository variables: it needs the pipelines read permission."),
            (HttpStatusCode.NotFound, "{}", true, Signed, "Bitbucket can't read acme/site's repository variables: the repository isn't there, or the token can't see it."),
            (HttpStatusCode.NotFound, "{}", true, Anonymous,
                "Bitbucket can't read acme/site's repository variables without a sign-in. If the repository is private, add Bitbucket in Settings › Git hosts."),
            (HttpStatusCode.TooManyRequests, "{}", true, Signed,
                "Bitbucket's rate limit is used up for the moment, so Gitberth couldn't read acme/site's repository variables. Gitberth asks again later."),
            (HttpStatusCode.ServiceUnavailable, """{"error":{"message":"Down for maintenance"}}""", true, Signed,
                "Bitbucket answered 503 when Gitberth tried to read acme/site's repository variables: Down for maintenance"),
            (HttpStatusCode.OK, "not json", false, Signed, "Bitbucket's answer couldn't be read when Gitberth tried to read acme/site's repository variables."),
            (HttpStatusCode.OK, """{"size":0}""", true, Signed, "Bitbucket's answer couldn't be read when Gitberth tried to read acme/site's repository variables."),
        ];
        foreach (var (status, body, json, conn, says) in cases)
        {
            _host.Respond = _ => json ? Answer(status, body) : Text(status, body);
            Assert.Equal(says, (await Assert.ThrowsAsync<BitbucketApiException>(() => api.ListVariablesAsync(conn, Site))).Message);
        }
        // A read that can't reach Bitbucket at all.
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.Equal("Bitbucket couldn't be reached (No route to host).", (await Assert.ThrowsAsync<BitbucketApiException>(() => api.ListVariablesAsync(Signed, Site))).Message);
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        Assert.Equal("Bitbucket didn't answer in time.", (await Assert.ThrowsAsync<BitbucketApiException>(() => api.ListVariablesAsync(Signed, Site))).Message);
    }

    // ---- Forgejo and Gitea ----

    private const string Forge = "https://forge9.example.net";
    private const string Named = "Forgejo at forge9.example.net";
    private const string Repo = "forge9.example.net/acme/web";
    private static readonly GiteaRepoRef Web = new(Forge, "acme", "web");
    private static readonly GiteaApi.Connection Token = new(Forge, "tok-9f8e7d6c5b4a", Named);
    private static readonly GiteaApi.Connection NoToken = new(Forge, null, Named);

    private GiteaApi Gitea() => new(new GitLabStub.Factory(_host), _hosts.Store);

    [Fact]
    public async Task Forgejo_test_says_what_it_is_and_whose_the_token_is_or_why_it_cant_tell()
    {
        var api = Gitea();
        _host.Respond = _ => throw new HttpRequestException("Name does not resolve");
        Assert.Equal(new GiteaCheck(false, null, null, null, null, "forge9.example.net couldn't be reached (Name does not resolve)."), await api.CheckAsync(Forge, "tok"));

        var user = HttpStatusCode.Forbidden;
        Exception? fails = null;
        _host.Respond = r => r.RequestUri!.AbsolutePath == "/api/forgejo/v1/version" ? Answer(HttpStatusCode.OK, """{"version":"11.0.1"}""")
            : fails is not null ? throw fails : Answer(user);
        Assert.Equal(new GiteaCheck(true, "Forgejo", "11.0.1", true, null,
            "Forgejo took the token but won't say whose it is: give it the read:user scope too (and read and write repository, for webhooks, statuses and comments)."),
            await api.CheckAsync(Forge, "tok"));
        user = HttpStatusCode.BadGateway;
        Assert.Equal(new GiteaCheck(true, "Forgejo", "11.0.1", null, null, "Forgejo answered 502 when asked who the token is."), await api.CheckAsync(Forge, "tok"));
        fails = new TaskCanceledException("timed out");
        Assert.Equal(new GiteaCheck(true, "Forgejo", "11.0.1", null, null, "forge9.example.net didn't answer in time."), await api.CheckAsync(Forge, "tok"));
    }

    [Fact]
    public async Task Forgejo_says_whether_a_closed_pull_request_was_merged_and_null_when_it_cant()
    {
        var api = Gitea();
        _host.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v1/repos/acme/web/pulls/1" => Answer(HttpStatusCode.OK, """{"merged":true}"""),
            "/api/v1/repos/acme/web/pulls/2" => Answer(HttpStatusCode.OK, """{"merged":false}"""),
            "/api/v1/repos/acme/web/pulls/3" => Answer(HttpStatusCode.OK, """{"state":"closed"}"""),
            "/api/v1/repos/acme/web/pulls/4" => Text(HttpStatusCode.OK, "not json"),
            "/api/v1/repos/acme/web/pulls/5" => throw new HttpRequestException("reset"),
            _ => Answer(HttpStatusCode.NotFound),
        };
        Assert.Equal([true, false, null, null, null, null],
            [await api.MergedAsync(Web, 1), await api.MergedAsync(Web, 2), await api.MergedAsync(Web, 3), await api.MergedAsync(Web, 4), await api.MergedAsync(Web, 5), await api.MergedAsync(Web, 6)]);
    }

    [Fact]
    public async Task Forgejo_finds_its_own_comment_reads_lists_page_by_page_and_says_a_refused_read_as_the_features_refusal()
    {
        var api = Gitea();
        // A full page of 50 is followed by the next.
        var full = "[" + string.Join(",", Enumerable.Range(1, 50).Select(i => $$"""{"id":{{i}},"body":"comment {{i}}"}""")) + "]";
        _host.Respond = r => r.RequestUri!.Query.Contains("page=1", StringComparison.Ordinal) ? Answer(HttpStatusCode.OK, full)
            : Answer(HttpStatusCode.OK, """[{"id":77,"body":"<!-- gitberth -->preview"}]""");
        Assert.Equal(77, await api.FindCommentAsync(Token, Web, 3, "<!-- gitberth -->"));
        Assert.Equal(2, _host.Calls.Count);

        (HttpStatusCode Status, bool Bad, bool Missing, bool Retry)[] cases =
        [
            (HttpStatusCode.Unauthorized, true, false, false), (HttpStatusCode.Forbidden, false, true, false), (HttpStatusCode.NotFound, false, true, false),
            (HttpStatusCode.InternalServerError, false, false, true), (HttpStatusCode.Conflict, false, false, false),
        ];
        foreach (var c in cases)
        {
            _host.Respond = _ => Answer(c.Status);
            var comments = await Assert.ThrowsAsync<GiteaWriteException>(() => api.FindCommentAsync(Token, Web, 3, "<!-- gitberth -->"));
            Assert.Equal((c.Bad, c.Missing, c.Retry), (comments.BadToken, comments.MissingPermission, comments.RetrySoon));
            var hooks = await Assert.ThrowsAsync<GiteaWriteException>(() => api.ListHooksAsync(Token, Web));
            Assert.Equal((c.Bad, c.Missing, c.Retry), (hooks.BadToken, hooks.MissingPermission, hooks.RetrySoon));
            if (c.Missing)
                Assert.Equal($"The token for {Named} isn't allowed to read {Repo}'s webhooks. It needs the write:repository scope, and admin rights on the repository. "
                    + "Gitberth stops trying on this repository for an hour, or until the token is saved again.", hooks.Message);
        }
        // Secrets' names: an instance that can't say has none to say.
        _host.Respond = _ => Answer(HttpStatusCode.NotFound);
        Assert.Empty(await api.ListSecretNamesAsync(Token, Web));
        // The rate limit, on a write.
        _host.Respond = _ => Answer(HttpStatusCode.TooManyRequests);
        var limited = await Assert.ThrowsAsync<GiteaWriteException>(() => api.CreateCommentAsync(Token, Web, 3, "hi"));
        Assert.Equal(($"{Named} asked Gitberth to slow down, so it couldn't comment on {Repo}'s pull request #3. Gitberth asks again later.", true),
            (limited.Message, limited.RateLimited));
    }

    [Fact]
    public async Task Forgejo_removes_a_second_webhook_and_says_why_a_list_or_a_write_failed()
    {
        var api = Gitea();
        _host.Respond = _ => Answer(HttpStatusCode.NotFound);
        await api.DeleteHookAsync(Token, Web, 5);
        Assert.Equal("DELETE /api/v1/repos/acme/web/hooks/5", _host.Calls[^1]);
        _host.Respond = _ => Answer(HttpStatusCode.InternalServerError, """{"message":"database is locked"}""");
        var failed = await Assert.ThrowsAsync<GiteaWriteException>(() => api.DeleteHookAsync(Token, Web, 5));
        Assert.Equal(($"{Named} didn't let Gitberth remove a second copy of its webhook from {Repo}: database is locked (HTTP 500).", true), (failed.Message, failed.RetrySoon));

        const string doing = $"read {Repo}'s Actions variables";
        (HttpStatusCode Status, string Body, bool Json, GiteaApi.Connection Conn, string Says)[] reads =
        [
            (HttpStatusCode.Forbidden, """{"message":"token does not have at least one of required scope(s)"}""", true, Token,
                $"The token isn't allowed to {doing} on {Named}: it needs the read:repository scope."),
            (HttpStatusCode.NotFound, "{}", true, Token, $"{Named} can't {doing}: the repository isn't there, or the token's user can't see it."),
            (HttpStatusCode.NotFound, "{}", true, NoToken, $"{Named} can't {doing} without a token. If the repository is private, add a token in Settings › Git hosts."),
            (HttpStatusCode.BadGateway, "upstream connect error", false, Token, $"{Named} answered 502 when Gitberth tried to {doing}: upstream connect error"),
            (HttpStatusCode.ServiceUnavailable, "<html><body>down</body></html>", false, Token, $"{Named} answered 503 when Gitberth tried to {doing}: Service Unavailable"),
            (HttpStatusCode.OK, "not json", false, Token, $"{Named}'s answer couldn't be read when Gitberth tried to {doing}."),
            (HttpStatusCode.OK, """{"data":[]}""", true, Token, $"{Named}'s answer couldn't be read when Gitberth tried to {doing}."),
        ];
        foreach (var (status, body, json, conn, says) in reads)
        {
            _host.Respond = _ => json ? Answer(status, body) : Text(status, body);
            Assert.Equal(says, (await Assert.ThrowsAsync<GiteaApiException>(() => api.ListVariablesAsync(conn, Web))).Message);
        }
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.Equal($"{Named} couldn't be reached (No route to host).", (await Assert.ThrowsAsync<GiteaApiException>(() => api.ListVariablesAsync(Token, Web))).Message);
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        Assert.Equal($"{Named} didn't answer in time.", (await Assert.ThrowsAsync<GiteaApiException>(() => api.ListVariablesAsync(Token, Web))).Message);
        // Writes that can't reach it are for a moment.
        var down = await Assert.ThrowsAsync<GiteaWriteException>(() => api.CreateCommentAsync(Token, Web, 3, "hi"));
        Assert.Equal(($"{Named} didn't answer in time.", true), (down.Message, down.RetrySoon));
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.True((await Assert.ThrowsAsync<GiteaWriteException>(() => api.CreateCommentAsync(Token, Web, 3, "hi"))).RetrySoon);
        // Done, but what it made can't be read back.
        _host.Respond = _ => Text(HttpStatusCode.Created, "made");
        Assert.Equal($"{Named} didn't say which comment it made.", (await Assert.ThrowsAsync<GiteaWriteException>(() => api.CreateCommentAsync(Token, Web, 3, "hi"))).Message);
        Assert.Equal("the write:repository scope, and write access to the repository", GiteaApi.NeedFor(GitHubFeature.Comments));
    }

    [Fact]
    public async Task Forgejo_says_why_an_actions_variable_wasnt_saved_or_deleted()
    {
        var api = Gitea();
        const string doing = $"save the variable APP_MODE to {Repo}";
        (HttpStatusCode Status, string Body, string Says)[] cases =
        [
            (HttpStatusCode.Unauthorized, "{}", $"{Named} says the token is invalid, or it was deleted. Update it in Settings › Git hosts."),
            (HttpStatusCode.Forbidden, """{"message":"user should be the owner of the repo"}""",
                $"{Named} lets only the repository's owner {doing}, and the token's user isn't its owner. Save the owner's token in Settings › Git hosts."),
            (HttpStatusCode.Forbidden, """{"message":"token scope"}""", $"The token for {Named} isn't allowed to {doing}: it needs the write:repository scope."),
            (HttpStatusCode.UnprocessableEntity, """{"message":"name is invalid"}""", $"{Named} didn't {doing}: name is invalid."),
            (HttpStatusCode.BadRequest, """{"message":"value is empty"}""", $"{Named} didn't {doing}: value is empty."),
            (HttpStatusCode.InternalServerError, """{"message":"oops"}""", $"{Named} didn't {doing}: oops (HTTP 500)."),
        ];
        foreach (var (status, body, says) in cases)
        {
            _host.Respond = _ => Answer(status, body);
            Assert.Equal(says, (await Assert.ThrowsAsync<GiteaApiException>(() => api.SetVariableAsync(Token, Web, "APP_MODE", "live"))).Message);
        }
        // Not there to change, and then the repository isn't there to make it in either.
        _host.Respond = _ => Answer(HttpStatusCode.NotFound);
        Assert.Equal($"{Named} couldn't {doing}: the repository isn't there, or the token's user can't see it.",
            (await Assert.ThrowsAsync<GiteaApiException>(() => api.SetVariableAsync(Token, Web, "APP_MODE", "live"))).Message);
        _host.Respond = _ => Answer(HttpStatusCode.Forbidden, """{"message":"forbidden"}""");
        Assert.Equal($"The token for {Named} isn't allowed to delete the variable APP_MODE from {Repo}: it needs the write:repository scope.",
            (await Assert.ThrowsAsync<GiteaApiException>(() => api.DeleteVariableAsync(Token, Web, "APP_MODE"))).Message);
        Assert.Null(GiteaApi.ReadString("not json", "message"));
    }

    // ---- GitLab ----

    private static readonly GitLabRepoRef Project = new("acme", "web");
    private static readonly GitLabConnection Lab = new(GitLabRepoRef.DefaultInstance, "glpat-0123456789");

    private GitLabApi GitLab() => new(new GitLabStub.Factory(_host), _hosts.Settings);

    [Fact]
    public async Task GitLab_token_check_says_what_it_couldnt_find_out()
    {
        var api = GitLab();
        _host.Respond = _ => Answer(HttpStatusCode.InternalServerError, """{"message":"500 Internal Server Error"}""");
        Assert.Equal("GitLab answered 500 when asked who the token is (500 Internal Server Error).", (await api.CheckTokenAsync(GitLabRepoRef.DefaultInstance, "glpat-x")).Warning);
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        var unreachable = await api.CheckTokenAsync(GitLabRepoRef.DefaultInstance, "glpat-x");
        Assert.Equal((true, null), (unreachable.Valid, unreachable.Username));
        Assert.Contains("No route to host", unreachable.Warning);

        // Who it is, but not its scopes: the token's own page can't be reached, or isn't JSON.
        Func<HttpRequestMessage, HttpResponseMessage> self = _ => throw new HttpRequestException("reset");
        _host.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal) ? Answer(HttpStatusCode.OK, """{"username":"otis"}""") : self(r);
        const string noScopes = "GitLab didn't say which scopes the token has, so they can't be checked here: Gitberth needs api, read_api and read_repository.";
        Assert.Equal(new GitLabTokenCheck(true, "otis", null, null, noScopes), await api.CheckTokenAsync(GitLabRepoRef.DefaultInstance, "glpat-x"));
        self = _ => Text(HttpStatusCode.OK, "not json");
        Assert.Equal(new GitLabTokenCheck(true, "otis", null, null, noScopes), await api.CheckTokenAsync(GitLabRepoRef.DefaultInstance, "glpat-x"));
    }

    [Fact]
    public async Task GitLab_says_a_refused_read_of_notes_as_the_comments_refusal_and_reads_its_error_words_in_any_shape()
    {
        var api = GitLab();
        _host.Respond = _ => Answer(HttpStatusCode.Forbidden);
        var refused = await Assert.ThrowsAsync<GitLabWriteException>(() => api.ListNotesAsync(Lab, Project, 4));
        Assert.Equal(("The GitLab token isn't allowed to read the comments on acme/web's merge request !4. It needs the api scope, and at least the Reporter role on the project. "
            + "Gitberth stops trying on this project for an hour, or until the token is saved again.", true), (refused.Message, refused.MissingPermission));
        // An answer that can't be read is for a moment.
        _host.Respond = _ => Text(HttpStatusCode.OK, "not json");
        var unread = await Assert.ThrowsAsync<GitLabWriteException>(() => api.ListNotesAsync(Lab, Project, 4));
        Assert.Equal(("GitLab's answer couldn't be read when Gitberth tried to read the comments on acme/web's merge request !4.", true), (unread.Message, unread.RetrySoon));
        _host.Respond = _ => Answer(HttpStatusCode.Conflict);
        Assert.False((await Assert.ThrowsAsync<GitLabWriteException>(() => api.ListNotesAsync(Lab, Project, 4))).RetrySoon);

        Assert.Equal("is too long; is invalid", await GitLabApi.ErrorTextAsync(Answer(HttpStatusCode.BadRequest, """{"message":["is too long","is invalid"]}"""), default));
        Assert.Equal("Retry later", await GitLabApi.ErrorTextAsync(Text(HttpStatusCode.TooManyRequests, "Retry later\n"), default));
        Assert.Equal("Bad Gateway", await GitLabApi.ErrorTextAsync(Text(HttpStatusCode.BadGateway, "<html>502</html>"), default));

        // A merge request without its number can't be read; a note made that can't be read back says so.
        _host.Respond = _ => Answer(HttpStatusCode.OK, """[{"title":"no iid","source_branch":"x"}]""");
        Assert.Equal("GitLab's list of acme/web's merge requests couldn't be read.",
            (await Assert.ThrowsAsync<GitLabApiException>(() => api.ListOpenMergeRequestsAsync(Project))).Message);
        _host.Respond = _ => Text(HttpStatusCode.Created, "made");
        Assert.Equal("GitLab didn't say which comment it made.", (await Assert.ThrowsAsync<GitLabWriteException>(() => api.CreateNoteAsync(Lab, Project, 4, "hi"))).Message);
    }

    // ---- GitHub ----

    [Fact]
    public async Task GitHub_says_why_its_variables_couldnt_be_read_or_changed_and_reads_any_expiry_it_gives()
    {
        var api = new GitHubApi(new GitLabStub.Factory(_host));
        _host.Respond = _ => throw new HttpRequestException("No route to host");
        Assert.Equal("api.github.com couldn't be reached (No route to host).", (await Assert.ThrowsAsync<GitHubApiException>(() => api.ListVariablesAsync("ghp_x", "acme", "web"))).Message);
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        Assert.Equal("api.github.com didn't answer in time.", (await Assert.ThrowsAsync<GitHubApiException>(() => api.ListVariablesAsync("ghp_x", "acme", "web"))).Message);
        _host.Respond = _ => Answer(HttpStatusCode.Unauthorized);
        Assert.Equal("GitHub says the token is invalid or expired. Update it in Settings.", (await Assert.ThrowsAsync<GitHubApiException>(() => api.ListVariablesAsync("ghp_x", "acme", "web"))).Message);
        _host.Respond = _ => Answer(HttpStatusCode.UnprocessableEntity, """{"message":"Name must not start with GITHUB_"}""");
        Assert.Equal("GitHub rejected the variable: Name must not start with GITHUB_",
            (await Assert.ThrowsAsync<GitHubApiException>(() => api.SetVariableAsync("ghp_x", "acme", "web", "GITHUB_X", "1"))).Message);
        _host.Respond = _ => Text(HttpStatusCode.BadGateway, "<html>502</html>");
        Assert.Equal("GitHub answered 502: Bad Gateway", (await Assert.ThrowsAsync<GitHubApiException>(() => api.DeleteVariableAsync("ghp_x", "acme", "web", "X"))).Message);

        // Verifying a token that GitHub doesn't answer in time.
        _host.Respond = _ => throw new TaskCanceledException("timed out");
        Assert.Equal("Saved, but api.github.com didn't answer in time to verify it.", (await api.CheckTokenAsync("ghp_x")).Warning);

        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, new TimeSpan(-8, -30, 0)), GitHubApi.ParseExpiry("2026-12-01T00:00:00-0830"));
        Assert.Null(GitHubApi.ParseExpiry("next week"));
    }
}
