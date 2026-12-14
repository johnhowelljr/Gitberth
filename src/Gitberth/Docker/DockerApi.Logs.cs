using System.Text.Json.Nodes;

namespace Gitberth.Docker;

// [builder B, B2] Logs that last: a container's output followed as Docker writes it (Logs/LogCollector).
public sealed partial class DockerApi
{
    /// <summary>
    /// GET containers/{id}/logs?follow=1&amp;timestamps=1: the container's stdout and stderr from <paramref name="since"/> on,
    /// each line stamped by Docker, then as the container writes them. The answer ends when the container stops. The caller
    /// reads its body (Logs.LogFrames: framed without a TTY, raw with one) and disposes it.
    /// </summary>
    public async Task<HttpResponseMessage> FollowLogsAsync(string id, DateTime since, CancellationToken ct = default)
    {
        var ticks = Math.Max(0, (since.ToUniversalTime() - DateTime.UnixEpoch).Ticks);
        var from = $"{ticks / TimeSpan.TicksPerSecond}.{ticks % TimeSpan.TicksPerSecond * 100:D9}";
        var path = await VersionedAsync($"containers/{Uri.EscapeDataString(id)}/logs?follow=1&stdout=1&stderr=1&timestamps=1&since={from}", ct);
        var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
            throw new DockerApiException((int)response.StatusCode, ErrorMessage(await response.Content.ReadAsStringAsync(ct), response));
    }

    /// <summary>
    /// GET containers/{id}/logs with Docker's own <paramref name="query"/> (stdout, stderr, tail, timestamps, follow…): the
    /// answer as it comes, for the caller to read and dispose; Docker's error as a <see cref="DockerApiException"/>. What
    /// `docker logs` asks, for a command face that answers it through an agent.
    /// </summary>
    internal async Task<HttpResponseMessage> LogsAsync(string id, string query, CancellationToken ct = default)
    {
        var path = await VersionedAsync($"containers/{Uri.EscapeDataString(id)}/logs?{query}", ct);
        var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
            throw new DockerApiException((int)response.StatusCode, ErrorMessage(await response.Content.ReadAsStringAsync(ct), response));
    }

    /// <summary>
    /// POST containers/{id}/attach?stream=1&amp;stdout=1&amp;stderr=1, on a connection of its own that Docker hands over (as
    /// exec's start is): what the container writes from then on, as it writes it, until it ends; framed for a container
    /// without a TTY (stdout 1, stderr 2), raw with one. Attached before it starts, nothing it writes is missed; Docker keeps
    /// none of it for later, so a container whose log goes nowhere leaves nothing anywhere. Disposing the stream detaches.
    /// (Over plain HTTP, Docker's answer says it's chunked when it isn't, so it's read the way Docker's own clients read it.)
    /// </summary>
    public async Task<Stream> AttachAsync(string id, CancellationToken ct = default) =>
        (await HijackAsync($"containers/{Uri.EscapeDataString(id)}/attach?stream=1&stdout=1&stderr=1", new JsonObject(), ct)).Stream;
}
