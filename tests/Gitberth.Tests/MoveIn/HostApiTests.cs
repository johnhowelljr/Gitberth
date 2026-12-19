using System.Net;
using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// What every host's source shares: how a request carries the token (Bearer, or the host's own way with its own headers),
/// reads a host's optional parts, and how a variable and a database's address come over.
/// </summary>
public sealed class HostApiTests
{
    private const string Token = "test-token-not-real-shared";

    [Fact]
    public async Task A_host_can_carry_the_token_its_own_way_with_its_own_accept_header()
    {
        string? accept = null, auth = null, custom = null;
        var host = new FakeHost().On("/apps", request =>
        {
            accept = request.Headers.Accept.ToString();
            auth = request.Headers.Authorization?.ToString();
            custom = request.Headers.TryGetValues("Project-Access-Token", out var v) ? v.Single() : null;
            return FakeHost.Json("[]");
        });
        var api = new HostApi(host.Client("https://api.example.test/"), "Example", (request, token) =>
        {
            request.Headers.Add("Project-Access-Token", token);
            request.Headers.Accept.ParseAdd("application/vnd.example+json; version=3");
        });

        await api.GetAsync("apps", Token);

        Assert.Equal("application/vnd.example+json; version=3", accept);
        Assert.Null(auth);
        Assert.Equal(Token, custom);
    }

    [Fact]
    public async Task A_page_carries_the_calls_own_headers_as_written_and_answers_with_the_status_and_headers()
    {
        string? range = null;
        var host = new FakeHost()
            .On("/apps", request =>
            {
                range = request.Headers.TryGetValues("Range", out var v) ? string.Join(", ", v) : null;
                var answer = FakeHost.Json("""[{"id":"a1"}]""", HttpStatusCode.PartialContent);
                answer.Headers.TryAddWithoutValidation("Next-Range", "id ]a1..; max=1000");
                return answer;
            })
            .On("/gone", "{}", HttpStatusCode.NotFound);
        var api = new HostApi(host.Client("https://api.example.test/"), "Example");

        var page = await api.GetPageAsync("apps", Token, new Dictionary<string, string> { ["Range"] = "version ..; order=desc, max=10" });

        Assert.Equal("version ..; order=desc, max=10", range);
        Assert.Equal(206, page.Status);
        Assert.Equal("id ]a1..; max=1000", page.Header("next-range"));
        Assert.Null(page.Header("Fly-Next-Cursor"));
        Assert.Equal("a1", page.Body[0].Text("id"));
        Assert.Null(await api.GetOptionalPageAsync("gone", Token));
        Assert.Equal("Example: the thing is gone.", (await Assert.ThrowsAsync<HostRefusedException>(() => api.GetPageAsync("gone", Token, gone: "Example: the thing is gone."))).Message);
    }

    [Fact]
    public void An_iso_time_reads_as_utc_and_anything_else_as_missing()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"at":"2026-12-01T10:00:00Z","offset":"2026-12-01T12:00:00+02:00","bad":"soon","none":null}""");
        var e = doc.RootElement;
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), e.Time("at"));
        Assert.Equal(DateTimeKind.Utc, e.Time("at")!.Value.Kind);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), e.Time("offset"));
        Assert.Null(e.Time("bad"));
        Assert.Null(e.Time("none"));
        Assert.Null(e.Time("missing"));
    }

    [Fact]
    public async Task An_optional_part_a_plan_doesnt_have_is_null_but_a_wrong_token_still_stops_the_read()
    {
        var api = new HostApi(new FakeHost()
            .On("/forbidden", "{}", HttpStatusCode.Forbidden)
            .On("/missing", "{}", HttpStatusCode.NotFound)
            .On("/bad", "{}", HttpStatusCode.BadRequest)
            .On("/unauthorized", "{}", HttpStatusCode.Unauthorized)
            .On("/ok", """{"a":1}""")
            .Client("https://api.example.test/"), "Example");

        Assert.Null(await api.GetOptionalAsync("forbidden", Token));
        Assert.Null(await api.GetOptionalAsync("missing", Token));
        Assert.Null(await api.GetOptionalAsync("bad", Token));
        Assert.Equal(1L, (await api.GetOptionalAsync("ok", Token))!.Value.Number("a"));
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => api.GetOptionalAsync("unauthorized", Token));
        Assert.True(e.TokenProblem);
    }

    [Theory]
    [InlineData("DATABASE_URL", DatastorePart.Url)]
    [InlineData("POSTGRES_URL_NON_POOLING", DatastorePart.Url)]
    [InlineData("PGHOST_UNPOOLED", DatastorePart.Host)]
    [InlineData("POSTGRES_PORT", DatastorePart.Port)]
    [InlineData("PGUSER", DatastorePart.User)]
    [InlineData("POSTGRES_PASSWORD", DatastorePart.Password)]
    [InlineData("PGDATABASE", DatastorePart.Database)]
    [InlineData("REDIS_URL", null)]
    [InlineData("database_url", null)]
    public void Well_known_names_say_which_part_of_a_postgres_address_they_hold(string key, DatastorePart? part) =>
        Assert.Equal(part, MoveVariables.PostgresPart(key));

    [Theory]
    [InlineData("postgres://u:p@h/db", DatastoreKind.Postgres)]
    [InlineData("postgresql://u:p@h/db", DatastoreKind.Postgres)]
    [InlineData("mysql://u:p@h/db", DatastoreKind.MySql)]
    [InlineData("mongodb+srv://u:p@cluster0.example.net/db", DatastoreKind.Mongo)]
    [InlineData("rediss://default:p@fine-owl-1.upstash.io:6379", DatastoreKind.Redis)]
    [InlineData("https://api.example.com", null)]
    [InlineData("", null)]
    public void A_connection_strings_scheme_says_its_kind(string value, DatastoreKind? kind) =>
        Assert.Equal(kind, MoveVariables.KindOfUrl(value));

    [Theory]
    [InlineData("postgres://u:p@ep-cool-name-123-pooler.us-east-2.aws.neon.tech/db?sslmode=require", "postgres://u:p@ep-cool-name-123.us-east-2.aws.neon.tech/db?sslmode=require")]
    [InlineData("postgres://u:p@ep-cool-name-123.us-east-2.aws.neon.tech/db", "postgres://u:p@ep-cool-name-123.us-east-2.aws.neon.tech/db")]
    [InlineData("postgres://u:p@db-pooler.example.com/db", "postgres://u:p@db-pooler.example.com/db")]
    public void A_pooled_neon_address_is_made_direct_and_any_other_is_left_alone(string url, string direct) =>
        Assert.Equal(direct, MoveVariables.Unpooled(url));

    [Fact]
    public void A_variable_is_secret_when_the_host_says_its_name_says_or_its_value_holds_a_password()
    {
        Assert.False(MoveVariables.Make("SITE_NAME", "Shop").Secret);
        Assert.True(MoveVariables.Make("SITE_NAME", "Shop", secret: true).Secret);
        Assert.True(MoveVariables.Make("API_TOKEN", "x").Secret);
        Assert.True(MoveVariables.Make("UPSTREAM", "postgres://app:not-a-real-password@db/app").Secret);
        var typed = MoveVariables.Make("STRIPE_KEY", "ignored", EnvScope.Production, unreadable: true);
        Assert.Null(typed.Value);
        Assert.True(typed.Secret && typed.Unreadable);
        Assert.True(MoveVariables.Make("VITE_API_URL", "https://api.example.com").BuildTime);
        Assert.Equal("shopdb", MoveVariables.DatabaseName("postgres://u:p@h:5432/shopdb?sslmode=require"));
        Assert.Null(MoveVariables.DatabaseName("postgres://u:p@h:5432/"));
    }

    [Fact]
    public async Task An_answer_the_caller_reads_itself_comes_whatever_its_status_after_one_more_try_for_a_rate_limit()
    {
        var calls = 0;
        var host = new FakeHost()
            .On("/build", """{"error":{"code":"payment_required","message":"Upgrade the plan"}}""", HttpStatusCode.PaymentRequired, "POST")
            .On("/page", _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>down</html>") })
            .On("/busy", _ =>
            {
                var answer = FakeHost.Json(++calls == 1 ? """{"error":"slow down"}""" : """{"ok":true}""", calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
                if (calls == 1) answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return answer;
            }, "POST");
        var api = new HostApi(host.Client("https://api.example.test/"), "Example");
        var waits = new List<TimeSpan>();
        api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };

        var refused = await api.AnswerAsync(HttpMethod.Post, "build", Token, () => new StringContent("{}"));
        Assert.Equal((402, "Upgrade the plan"), (refused.Status, refused.Body.Child("error")?.Text("message")));
        var notJson = await api.AnswerAsync(HttpMethod.Get, "page", Token);
        Assert.Equal((502, System.Text.Json.JsonValueKind.Undefined), (notJson.Status, notJson.Body.ValueKind));
        var busy = await api.AnswerAsync(HttpMethod.Post, "busy", Token);
        Assert.Equal((200, true, 2), (busy.Status, busy.Body.Flag("ok"), calls));
        Assert.Equal([TimeSpan.FromSeconds(2)], waits);

        // A host that can't be reached still throws, without the token.
        var down = new HostApi(new FakeHost().Always(_ => throw new HttpRequestException("refused " + Token)).Client("https://api.example.test/"), "Example");
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => down.AnswerAsync(HttpMethod.Delete, "build", Token));
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Theory]
    [InlineData("postgres://u:p@h:5432/db", "postgres://u:p@h:5432/db?sslmode=require")]
    [InlineData("postgres://u:p@h:5432/db?connect_timeout=5", "postgres://u:p@h:5432/db?connect_timeout=5&sslmode=require")]
    [InlineData("postgres://u:p@h:5432/db?sslmode=verify-full", "postgres://u:p@h:5432/db?sslmode=verify-full")]
    public void A_database_that_takes_only_tls_gets_sslmode_require_unless_its_url_says_its_own(string url, string expected) =>
        Assert.Equal(expected, MoveVariables.RequireSsl(url));
}
