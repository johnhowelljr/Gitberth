using System.Net;
using Gitberth.Public;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// What PublicPagesTests left: a down page that fails as a whole (Gitberth's database unreadable) answers a bare 503 and
/// never the app's pages; a preview of a host Gitberth doesn't know is a 404; robots are turned away from the status page
/// too.
/// </summary>
public sealed partial class PublicPagesTests
{
    [Fact]
    public async Task A_down_page_that_fails_answers_a_bare_503_and_never_gitberths_own_pages()
    {
        await using (var db = _db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");
        try
        {
            var (response, body) = await SendAsync(HttpMethod.Get, Down(_openId) + "/");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain(UiMark, body, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretName, body, StringComparison.Ordinal);
        }
        finally
        {
            await using var db = _db.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"AppsGone\" RENAME TO \"Apps\";");
        }
    }

    [Fact]
    public async Task A_preview_of_a_host_gitberth_doesnt_know_is_a_404_and_robots_are_turned_away_from_the_status_page()
    {
        var context = new DefaultHttpContext();
        await _app.Services.GetRequiredService<PublicPages>().PreviewAsync(context, "nowhere.example.com");
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);

        var (robots, rules) = await SendAsync(HttpMethod.Get, "http://" + MarkerHosts.Status + "/robots.txt");
        Assert.Equal(HttpStatusCode.OK, robots.StatusCode);
        Assert.Equal("User-agent: *\nDisallow: /\n", rules);
        Assert.Equal("status", robots.Headers.GetValues(PublicPages.PageHeader).Single());
    }
}
