using System.Net;
using System.Text;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// A host's API for a source's tests: canned answers by method and path (with its query: an exact match first, then the
/// path alone), in the host's own field names. Every request is kept ("GET /v9/projects/prj_1?teamId=team_1") with the
/// token it carried, so a test sees what was asked and how. Anything not set up is the host's 404.
/// </summary>
internal sealed class FakeHost : HttpMessageHandler
{
    private sealed record Route(string Method, string Target, Func<HttpRequestMessage, HttpResponseMessage> Answer);

    private readonly List<Route> _routes = [];

    /// <summary>What was asked, in order: method, path and query.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>The token each request carried (the Authorization header's credential), in order.</summary>
    public List<string?> Tokens { get; } = [];

    /// <summary>The User-Agent each request carried, in order.</summary>
    public List<string> Agents { get; } = [];

    /// <summary>Answers <paramref name="target"/> (a path, with or without its query) with this JSON.</summary>
    public FakeHost On(string target, string json, HttpStatusCode status = HttpStatusCode.OK, string method = "GET") =>
        On(target, _ => Json(json, status), method);

    public FakeHost On(string target, Func<HttpRequestMessage, HttpResponseMessage> answer, string method = "GET")
    {
        _routes.Add(new Route(method, target, answer));
        return this;
    }

    /// <summary>Every request answered this way: a host that's down, a refused token.</summary>
    public FakeHost Always(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _routes.Insert(0, new Route("*", "*", answer));
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Asked.Add($"{request.Method} {uri.PathAndQuery}");
        Tokens.Add(request.Headers.Authorization?.Parameter);
        Agents.Add(request.Headers.UserAgent.ToString());
        var method = request.Method.Method;
        var route = _routes.FirstOrDefault(r => r.Method == "*")
            ?? _routes.FirstOrDefault(r => r.Method == method && r.Target == uri.PathAndQuery)
            ?? _routes.FirstOrDefault(r => r.Method == method && r.Target == uri.AbsolutePath);
        return Task.FromResult(route is null ? Json("""{"error":{"code":"not_found","message":"Not Found"}}""", HttpStatusCode.NotFound) : route.Answer(request));
    }

    /// <summary>A client for the source, as its typed client would be (the host's API as its base address).</summary>
    public HttpClient Client(string baseAddress) => new(this, disposeHandler: false) { BaseAddress = new Uri(baseAddress) };

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
