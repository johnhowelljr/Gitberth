using Gitberth.Security;
using Microsoft.AspNetCore.Http;

namespace Gitberth.Tests;

/// <summary>The UI's live connection (/_blazor) refuses other sites' pages (the security review of 2026-12-17).</summary>
public class LiveConnectionOriginTests
{
    private static async Task<(int Status, bool WentOn)> SendAsync(string path, string host, string? origin)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Host = new HostString(host);
        if (origin is not null) context.Request.Headers.Origin = origin;
        context.Response.Body = new MemoryStream();
        var wentOn = false;
        await LiveConnectionOrigin.Middleware(context, _ =>
        {
            wentOn = true;
            return Task.CompletedTask;
        });
        return (context.Response.StatusCode, wentOn);
    }

    [Fact]
    public async Task The_uis_live_connection_is_refused_to_another_sites_page()
    {
        // A page of an app on another port of Gitberth's host, or of another site under a guest pass's domain: its browser
        // sends Gitberth's cookie along (a cookie goes to every port of its host, and the domain is the same site), so it
        // could open a circuit as the one signed in and drive the UI. Its negotiate, its WebSocket, an opaque origin: refused.
        Assert.Equal((403, false), await SendAsync("/_blazor", "10.1.1.80:8080", "http://10.1.1.80:3002"));
        Assert.Equal((403, false), await SendAsync("/_blazor/negotiate", "10.1.1.80:8080", "http://10.1.1.80:3002"));
        Assert.Equal((403, false), await SendAsync("/_blazor/negotiate", "3fa94c21.example.net", "https://evil.example.net"));
        Assert.Equal((403, false), await SendAsync("/_blazor", "10.1.1.80:8080", "null"));

        // Gitberth's own pages, a guest's at the pass's address, and a request without an Origin (a same-origin GET) go on.
        Assert.Equal((200, true), await SendAsync("/_blazor/negotiate", "10.1.1.80:8080", "http://10.1.1.80:8080"));
        Assert.Equal((200, true), await SendAsync("/_blazor", "3fa94c21.example.net", "https://3fa94c21.example.net"));
        Assert.Equal((200, true), await SendAsync("/_blazor", "10.1.1.80:8080", null));

        // It looks at the live connection alone.
        Assert.Equal((200, true), await SendAsync("/settings", "10.1.1.80:8080", "http://10.1.1.80:3002"));
        Assert.Equal((200, true), await SendAsync("/_blazorx", "10.1.1.80:8080", "http://10.1.1.80:3002"));
    }

    [Fact]
    public void Gitberth_checks_the_origin_before_the_live_connection_is_mapped()
    {
        var program = File.ReadAllText(Path.Combine(HelpTests.RepoRoot, "src", "Gitberth", "Program.cs"));
        var check = program.IndexOf("app.Use(Gitberth.Security.LiveConnectionOrigin.Middleware);", StringComparison.Ordinal);
        Assert.InRange(check, 0, program.IndexOf("app.MapRazorComponents<App>()", StringComparison.Ordinal));
    }
}
