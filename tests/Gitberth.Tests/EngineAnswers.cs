using System.Net;
using System.Text;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// Docker's Engine API as a test answers it, call by call (GET /version is answered for it): every call written down as
/// "METHOD /path" without the API version, and a DockerApi over it.
/// </summary>
internal sealed class EngineAnswers(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    public List<string> Calls { get; } = [];

    public DockerApi Api() => new("tcp://127.0.0.1:2375", this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/version") return Json("""{"ApiVersion":"1.47","Version":"28.0.0"}""");
        var unversioned = path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path;
        lock (Calls) Calls.Add($"{request.Method} {unversioned}");
        return await answer(request, unversioned, ct);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        Json(System.Text.Json.Nodes.JsonValue.Create(message)!.ToJsonString() is var m ? $"{{\"message\":{m}}}" : "", status);

    public static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);
}
