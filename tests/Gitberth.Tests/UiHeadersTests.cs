using System.Net;
using Gitberth.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>
/// Every response is never framed and sends no Referer to other sites (the security review of 2026-12-17): an app on
/// another port of Gitberth's host, or a site under a guest pass's domain, gets the browser's sign-in along with a frame of
/// Gitberth's UI, and a site a guest opens would learn the pass's address from the Referer.
/// </summary>
public sealed class UiHeadersTests
{
    [Fact]
    public async Task Every_page_is_never_framed_and_sends_no_referer_to_other_sites_and_antiforgery_doesnt_loosen_it()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAntiforgery();
        await using var app = builder.Build();
        app.Use(UiHeaders.Middleware);
        // A page whose form issues a new antiforgery cookie: antiforgery says SAMEORIGIN only when nothing was said before.
        app.MapGet("/settings", (HttpContext c, IAntiforgery antiforgery) =>
        {
            antiforgery.GetAndStoreTokens(c);
            return Results.Text("a page with a form");
        });
        // A picture with a policy of its own, which says frame-ancestors itself.
        app.MapGet("/help-media/x.svg", (HttpContext c) =>
        {
            c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox; frame-ancestors 'none'";
            return Results.Text("<svg/>", "image/svg+xml");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        foreach (var path in new[] { "/settings", "/nothing-here" })
        {
            var response = await client.GetAsync(path);
            Assert.Equal(("DENY", "frame-ancestors 'none'", "same-origin"), (One(response, "X-Frame-Options"), One(response, "Content-Security-Policy"), One(response, "Referrer-Policy")));
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/settings")).StatusCode);
        var picture = await client.GetAsync("/help-media/x.svg");
        Assert.Equal(("DENY", "default-src 'none'; sandbox; frame-ancestors 'none'"), (One(picture, "X-Frame-Options"), One(picture, "Content-Security-Policy")));
    }

    [Fact]
    public async Task The_error_page_keeps_them_and_an_upload_whose_form_doesnt_read_is_a_400_not_the_error_page()
    {
        // The error page clears every header, and a page could have Gitberth answer it, into a frame of its own, with an
        // upload whose first field's name is past the reader's limit (the verification of the security fixes, 2026-12-18).
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Use(UiHeaders.Middleware);
        app.UseExceptionHandler("/error");
        app.Use(UiHeaders.MalformedUploads);
        app.Map("/error", () => Results.Text("Something went wrong.", statusCode: 500));
        app.MapGet("/boom", (Func<string>)(() => throw new InvalidOperationException("boom")));
        app.MapPost("/upload", async (HttpContext c) =>
        {
            var boundary = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(c.Request.ContentType).Boundary).Value!;
            var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary, c.Request.Body) { HeadersLengthLimit = 16 * 1024 };
            await reader.ReadNextSectionAsync();
            return Results.Text("read");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        var failed = await client.GetAsync("/boom");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(("DENY", "frame-ancestors 'none'", "same-origin"), (One(failed, "X-Frame-Options"), One(failed, "Content-Security-Policy"), One(failed, "Referrer-Policy")));

        var body = new MultipartFormDataContent("gb-boundary") { { new StringContent("x"), new string('a', 17_000) } };
        var refused = await client.PostAsync("/upload", body);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("The upload's form couldn't be read. Reload the page and try again.", await refused.Content.ReadAsStringAsync());
        Assert.Equal("DENY", One(refused, "X-Frame-Options"));
    }

    [Fact]
    public void Gitberth_sets_them_before_anything_answers_and_its_own_pictures_say_frame_ancestors_too()
    {
        var src = Path.Combine(HelpTests.RepoRoot, "src", "Gitberth");
        var program = File.ReadAllText(Path.Combine(src, "Program.cs"));
        var headers = program.IndexOf("app.Use(Gitberth.Security.UiHeaders.Middleware);", StringComparison.Ordinal);
        Assert.InRange(headers, 0, program.IndexOf("app.Use(Gitberth.Public.PublicPages.Middleware);", StringComparison.Ordinal));
        Assert.Equal(headers, program.IndexOf("app.Use(", StringComparison.Ordinal));
        // An upload whose form doesn't read is answered before the error page can be.
        Assert.InRange(program.IndexOf("UseExceptionHandler(", StringComparison.Ordinal), 0, program.IndexOf("app.Use(Gitberth.Security.UiHeaders.MalformedUploads);", StringComparison.Ordinal));
        // A response that sets a policy of its own replaces Gitberth's: each one says frame-ancestors itself.
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            foreach (var line in File.ReadLines(file).Where(l => l.Contains("ContentSecurityPolicy =", StringComparison.Ordinal) || l.Contains("[\"Content-Security-Policy\"] =", StringComparison.Ordinal)))
                Assert.True(line.Contains("frame-ancestors 'none'", StringComparison.Ordinal) || file.EndsWith("UiHeaders.cs", StringComparison.Ordinal), $"{Path.GetFileName(file)}: {line.Trim()}");
    }

    private static string One(HttpResponseMessage response, string header) =>
        string.Join(",", response.Headers.TryGetValues(header, out var values) ? values : response.Content.Headers.TryGetValues(header, out var content) ? content : []);
}
