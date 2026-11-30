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
}
