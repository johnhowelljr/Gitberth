using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Gitberth.Cli;

/// <summary>
/// Gitberth's HTTP API (/api/v1) with an API token: its tools (POST /api/v1/tools/{name}), the Sites and upload endpoints,
/// and the command line's own reads (whoami, an app's variables). Every refusal becomes a <see cref="CliException"/> with
/// Gitberth's own sentence and the exit code its status means.
/// </summary>
public sealed class GitberthApi(HttpClient http, string url, string token)
{
    public string Url { get; } = url.TrimEnd('/');

    /// <summary>Calls a tool with its arguments; its JSON result.</summary>
    public Task<JsonNode> ToolAsync(string name, JsonObject? args, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/api/v1/tools/" + Uri.EscapeDataString(name), new StringContent((args ?? []).ToJsonString(), Encoding.UTF8, "application/json"), ct);

    public Task<JsonNode> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);

    /// <summary>Sends an archive as a form upload (its part named file), as curl -F file=@site.tar.gz does.</summary>
    public async Task<JsonNode> UploadAsync(string path, string archive, string fileName, CancellationToken ct)
    {
        await using var stream = File.OpenRead(archive);
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        var form = new MultipartFormDataContent { { file, "file", fileName } };
        return await SendAsync(HttpMethod.Post, path, form, ct);
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Url + path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("gitberth-cli", CliInfo.Version));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new CliException(ExitCodes.Unreachable, $"Gitberth can't be reached at {Url}: {ex.Message.TrimEnd('.')}.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CliException(ExitCodes.Unreachable, $"Gitberth at {Url} didn't answer in time.");
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? body = null;
            try
            {
                body = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException)
            {
            }
            if (response.IsSuccessStatusCode)
                return body ?? throw new CliException(ExitCodes.Failed, $"Gitberth at {Url} answered with something that isn't JSON. Is that Gitberth's address?");
            var said = (body as JsonObject)?["error"]?.GetValue<string>();
            throw Refusal(response.StatusCode, said);
        }
    }

    private CliException Refusal(HttpStatusCode status, string? said) => status switch
    {
        HttpStatusCode.Unauthorized => new CliException(ExitCodes.SignIn,
            (said ?? "Gitberth didn't take the token.").TrimEnd() + " Run gitberth login with a token from Settings › AI agents and API."),
        HttpStatusCode.Forbidden => new CliException(ExitCodes.Access, said ?? "The token's access doesn't allow that."),
        HttpStatusCode.NotFound => new CliException(ExitCodes.NotFound, said ?? $"Gitberth at {Url} has nothing there: is that Gitberth's address?"),
        HttpStatusCode.TooManyRequests => new CliException(ExitCodes.SignIn, said ?? "Too many tries with a bad token from here: wait a few minutes."),
        _ => new CliException(ExitCodes.Failed, said ?? $"Gitberth answered {(int)status} {status}."),
    };
}

/// <summary>The command line's own version: the release it was built for.</summary>
public static class CliInfo
{
    public static string Version { get; } = Normalize(typeof(CliInfo).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion);

    // 1.18.0+3f2a… (the commit the SDK adds) is 1.18.0.
    private static string Normalize(string? informational) => (informational ?? "0.0.0").Split('+')[0];
}
