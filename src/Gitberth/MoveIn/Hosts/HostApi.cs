using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Gitberth.MoveIn.Hosts;

/// <summary>
/// How a host's source reads its API, the same for every host: one request at a time with the owner's token (Bearer,
/// unless <c>authorize</c> puts it on the request another way, with any header the host wants: Heroku's Accept, Railway's
/// Project-Access-Token), JSON back. The host's refusals become <see cref="HostRefusedException"/>s
/// written for the owner: 401 and 403 are the token's problem, 404 is what the caller says is gone, 429 waits as long as
/// the host asks (<see cref="MaxWait"/> at most) and tries once more; anything else is a plain message. The token is never
/// in a message, a log line or an exception, and neither is the host's answer. A source only reads: it never builds, runs
/// or changes anything on the host (the one command it runs is env, in a Fly.io machine that's already running).
/// </summary>
public sealed class HostApi(HttpClient http, string hostName, Action<HttpRequestMessage, string>? authorize = null)
{
    /// <summary>How long one request may take: a host's typed client has it (<see cref="MoveSources.AddMoveSource{TSource}"/>).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The longest a 429 is waited out before the one more try.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    /// <summary>The wait after a 429 that says nothing of how long.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(2);

    /// <summary>The host's name in messages: Vercel, Fly.io.</summary>
    public string HostName { get; } = hostName;

    /// <summary>How a wait is waited: tests record it instead.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = (time, ct) => Task.Delay(time, ct);

    /// <summary>The time now, for a rate limit's reset time: tests set it.</summary>
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>GET <paramref name="path"/> (relative to the host's API) as JSON; a 404 is <paramref name="gone"/> (or a plain "nothing there").</summary>
    public async Task<JsonElement> GetAsync(string path, string token, string? gone = null, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, path, token, null, null, gone, ct, optional: false)).Body;

    /// <summary>
    /// GET for something not every account has (a paid feature, a newer API): null when the host answers 400, 403 or 404,
    /// so the read goes on without it. A wrong token (401), a rate limit, a host that's down still stop the read.
    /// </summary>
    public async Task<JsonElement?> GetOptionalAsync(string path, string token, CancellationToken ct = default) =>
        (await GetOptionalPageAsync(path, token, null, ct))?.Body;

    /// <summary>
    /// GET with request headers of the call's own (Heroku's Range), answered with the response's status and headers too:
    /// for a host that pages by headers (Heroku's Next-Range, Fly's fly-next-cursor). A 404 is <paramref name="gone"/>.
    /// </summary>
    public Task<HostAnswer> GetPageAsync(string path, string token, IReadOnlyDictionary<string, string>? headers = null, string? gone = null,
        CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, path, token, null, headers, gone, ct, optional: false);

    /// <summary><see cref="GetPageAsync"/> for something not every account has: null on 400, 403 or 404, as <see cref="GetOptionalAsync"/>.</summary>
    public async Task<HostAnswer?> GetOptionalPageAsync(string path, string token, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, path, token, null, headers, null, ct, optional: true);
        }
        catch (OptionalMissing)
        {
            return null;
        }
    }

    /// <summary>A request with a body made fresh for each try (a GraphQL query): JSON back.</summary>
    public async Task<JsonElement> SendAsync(HttpMethod method, string path, string token, Func<HttpContent>? body, string? gone = null, CancellationToken ct = default) =>
        (await SendAsync(method, path, token, body, null, gone, ct, optional: false)).Body;

    /// <summary>
    /// A request whose refusals the caller reads itself (Vercel refusing a build for the plan, Fly answering 412 for a machine
    /// that isn't running): the answer whatever its status, its body when it's JSON (else undefined). A 429 is still waited
    /// out and tried once more; a host that can't be reached or doesn't answer still throws, as for every request.
    /// </summary>
    public Task<HostAnswer> AnswerAsync(HttpMethod method, string path, string token, Func<HttpContent>? body = null, CancellationToken ct = default) =>
        SendAsync(method, path, token, body, null, null, ct, optional: false, answerAll: true);

    private async Task<HostAnswer> SendAsync(HttpMethod method, string path, string token, Func<HttpContent>? body, IReadOnlyDictionary<string, string>? headers,
        string? gone, CancellationToken ct, bool optional, bool answerAll = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = body();
            if (authorize is null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            else authorize(request, token);
            if (request.Headers.Accept.Count == 0) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            // As the host writes them (Heroku's "id ..; max=1000" isn't a byte range .NET would parse).
            foreach (var (name, value) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new HostRefusedException($"{HostName} didn't answer in {http.Timeout.TotalSeconds:0} seconds: try again in a minute.");
            }
            catch (HttpRequestException)
            {
                // Its message can name the address; the plain sentence is all the owner needs.
                throw new HostRefusedException($"{HostName} couldn't be reached: check that Gitberth can reach the internet, then try again.");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode) return new HostAnswer(await ReadAsync(response, ct), (int)response.StatusCode, HeadersOf(response));
                var status = (int)response.StatusCode;
                if (answerAll && !(status == 429 && attempt == 0)) return new HostAnswer(await ReadAnyAsync(response, ct), status, HeadersOf(response));
                if (optional && status is 400 or 403 or 404) throw new OptionalMissing();
                switch (status)
                {
                    case 401:
                        throw new HostRefusedException($"{HostName} didn't accept the token: it may be mistyped, expired or revoked. Make a new one and paste it here.", tokenProblem: true);
                    case 403:
                        throw new HostRefusedException($"{HostName} refused the token: it may be expired, or not allowed to read this. Make one with access to the team the projects are in.", tokenProblem: true);
                    case 404:
                        throw new HostRefusedException(gone ?? $"{HostName} has nothing there: it may be gone, or the token can't see it.");
                    case 429 when attempt == 0:
                        await Wait(WaitFor(response), ct);
                        continue;
                    case 429:
                        throw new HostRefusedException($"{HostName} says there have been too many requests: wait a minute, then try again.");
                    case >= 500:
                        throw new HostRefusedException($"{HostName} had a problem ({status}): try again in a few minutes.");
                    default:
                        throw new HostRefusedException($"{HostName} refused the request ({status} {response.ReasonPhrase}).");
                }
            }
        }
    }

    /// <summary>
    /// How long a 429 asks to wait: Retry-After (seconds or a date), else the rate limit's reset time (X-RateLimit-Reset,
    /// Unix seconds; or Render's Ratelimit-Reset, seconds from now, or Unix seconds when it's that big); capped.
    /// </summary>
    internal TimeSpan WaitFor(HttpResponseMessage response)
    {
        TimeSpan? wait = null;
        if (response.Headers.RetryAfter is { } retry)
            wait = retry.Delta ?? (retry.Date is { } date ? date - Now() : null);
        else if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out var reset))
            wait = DateTimeOffset.FromUnixTimeSeconds(reset) - Now();
        else if (response.Headers.TryGetValues("RateLimit-Reset", out var resets) && long.TryParse(resets.FirstOrDefault(), out var seconds) && seconds >= 0)
            wait = seconds >= 1_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(seconds) - Now() : TimeSpan.FromSeconds(seconds);
        if (wait is not { } w) return DefaultWait;
        return w <= TimeSpan.Zero ? TimeSpan.Zero : w > MaxWait ? MaxWait : w;
    }

    // The response's headers and its content's, by name in any case; a header sent more than once, its values joined.
    private static Dictionary<string, string> HeadersOf(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            headers[name] = string.Join(", ", values);
        return headers;
    }

    private async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new HostRefusedException($"{HostName} answered with something that isn't JSON: try again in a minute.");
        }
    }

    // A refusal's body for the caller to read: its JSON, or nothing (undefined) when it isn't JSON.
    private static async Task<JsonElement> ReadAnyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private sealed class OptionalMissing : Exception;
}

/// <summary>A host's JSON answer with its status (206 for Heroku's partial pages) and headers, for a host that pages by them.</summary>
public sealed class HostAnswer(JsonElement body, int status, IReadOnlyDictionary<string, string> headers)
{
    public JsonElement Body { get; } = body;
    public int Status { get; } = status;

    /// <summary>A response header's value (its name in any case); null when the host didn't send it.</summary>
    public string? Header(string name) => headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Reading a host's JSON without ceremony: a member of the wrong kind reads as missing.</summary>
public static class HostJson
{
    /// <summary>The member's text; null when it's missing, null or not text.</summary>
    public static string? Text(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The member's number (a whole one, or a fraction cut to one); null when it's missing or not a number.</summary>
    public static long? Number(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return null;
        return v.TryGetInt64(out var n) ? n : (long)v.GetDouble();
    }

    /// <summary>The member's true or false; null when it's missing or neither.</summary>
    public static bool? Flag(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    /// <summary>The member when it's an object; null otherwise.</summary>
    public static JsonElement? Child(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    /// <summary>The member's items when it's a list (only its objects); none otherwise.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList()
            : [];

    /// <summary>The member's texts: a list of them, or one text on its own (Vercel's target is either).</summary>
    public static IReadOnlyList<string> Texts(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return [];
        return v.ValueKind switch
        {
            JsonValueKind.String => [v.GetString()!],
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
            _ => [],
        };
    }

    /// <summary>A time in milliseconds since 1970 (Vercel's createdAt, updatedAt) as UTC; null when it's missing.</summary>
    public static DateTime? Millis(this JsonElement e, string name) =>
        e.Number(name) is { } ms && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

    /// <summary>A time written as ISO 8601 text (Heroku's released_at: 2026-12-01T10:00:00Z) as UTC; null when it's missing or isn't one.</summary>
    public static DateTime? Time(this JsonElement e, string name) =>
        e.Text(name) is { Length: > 0 } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var time)
            ? time.UtcDateTime
            : null;
}
