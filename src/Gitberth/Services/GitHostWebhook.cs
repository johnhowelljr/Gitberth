using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Services;

/// <summary>Reads what a Forgejo, Gitea or Bitbucket webhook delivery is about, and checks its signature.</summary>
public static class GitHostWebhookEvents
{
    /// <summary>Forgejo's and Gitea's events that can mean a deploy: a push (a new commit, or a branch deleted), a pull request.</summary>
    public static bool GiteaDeploys(string? eventName) => eventName is "push" or "pull_request" or "delete";

    /// <summary>Bitbucket's: a push, a pull request made, changed, merged or declined.</summary>
    public static bool BitbucketDeploys(string? eventKey) => eventKey is not null && (eventKey == "repo:push" || eventKey.StartsWith("pullrequest:", StringComparison.Ordinal));

    /// <summary>
    /// Whether a signature header is the body's HMAC-SHA256 with the secret, compared in fixed time: hex alone (Forgejo's and
    /// Gitea's X-Gitea-Signature, X-Forgejo-Signature) or "sha256=" and hex (X-Hub-Signature-256, Bitbucket's X-Hub-Signature).
    /// </summary>
    public static bool Signed(string? secret, ReadOnlySpan<byte> body, string? header)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(header)) return false;
        var hex = header.Trim();
        if (hex.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) hex = hex["sha256=".Length..];
        byte[] given;
        try
        {
            given = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    /// <summary>The repository a delivery is about (repository.full_name: owner/name, workspace/slug); null when it doesn't say.</summary>
    public static (string Owner, string Repo)? RepoOf(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!JsonDocument.TryParseValue(ref reader, out var parsed) || parsed is null) return null;
            using var doc = parsed;
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
                && repo.TryGetProperty("full_name", out var full) && full.ValueKind == JsonValueKind.String && full.GetString()?.Split('/') is [{ Length: > 0 } o, { Length: > 0 } r]
                ? (o, r) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// POST /hooks/gitea/&lt;host&gt; and POST /hooks/bitbucket: a Forgejo or Gitea instance in Settings › Git hosts (by its own
/// short name in the URL), or Bitbucket, tells Gitberth about a push or a pull request on a repo it deploys, and the watcher
/// looks at that repo at once instead of at its next check. Anonymous and without antiforgery: each delivery is signed with
/// the secret Gitberth set on its webhook there (HMAC-SHA256 of the body), checked in fixed time before anything in it is
/// read. A bad one gets a bare 401 and counts towards <see cref="WebhookThrottle"/> (shared with GitHub's and GitLab's),
/// which answers too many 429; a delivery about a repo Gitberth deploys gets 202; anything else 204; a delivery over 1 MB
/// a bare 413, since its signature can't be checked without reading it whole. Any other method gets 405, and a failure a
/// bare 500. It never deploys by itself: the watcher decides.
/// </summary>
public sealed class GitHostWebhookEndpoint(IDbContextFactory<GitberthDb> dbFactory, GitHostStore hosts, WatchState watch, WebhookThrottle throttle,
    ILogger<GitHostWebhookEndpoint> logger)
{
    public const string GiteaPath = "/hooks/gitea/{host}";
    public const string BitbucketPath = "/hooks/bitbucket";
    public const int MaxBody = 1024 * 1024;

    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>The webhook's URL on a Forgejo or Gitea instance's repos, on the webhook host name.</summary>
    public static string GiteaUrl(string webhookHost, string hostId) => $"https://{webhookHost}/hooks/gitea/{hostId}";

    /// <summary>The webhook's URL on Bitbucket's repos, on the webhook host name.</summary>
    public static string BitbucketUrl(string webhookHost) => $"https://{webhookHost}{BitbucketPath}";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.Map(GiteaPath, (HttpContext context, string host) => context.RequestServices.GetRequiredService<GitHostWebhookEndpoint>().HandleAsync(context, host))
            .AllowAnonymous().DisableAntiforgery();
        app.Map(BitbucketPath, (HttpContext context) => context.RequestServices.GetRequiredService<GitHostWebhookEndpoint>().HandleAsync(context, null))
            .AllowAnonymous().DisableAntiforgery();
    }

    /// <summary>The answer to one delivery, as an HTTP status code: <paramref name="hostId"/> is a Forgejo or Gitea host's, null for Bitbucket.</summary>
    public async Task<int> HandleAsync(string? hostId, string? eventName, string? signature, byte[] body, string sender, CancellationToken ct = default)
    {
        var host = hostId is null ? await hosts.BitbucketAsync(ct) : await hosts.GetAsync(hostId, ct) is { Kind: GitHostKind.Gitea } h ? h : null;
        // No secret yet means none of the host's deliveries is Gitberth's.
        var secret = host is null ? null : await hosts.ReadWebhookSecretAsync(host.Id, ct);
        if (!GitHostWebhookEvents.Signed(secret, body, signature))
        {
            var now = Now();
            if (throttle.Blocked(sender, now)) return StatusCodes.Status429TooManyRequests;
            throttle.Failed(sender, now);
            return StatusCodes.Status401Unauthorized;
        }
        var deploys = hostId is null ? GitHostWebhookEvents.BitbucketDeploys(eventName) : GitHostWebhookEvents.GiteaDeploys(eventName);
        if (!deploys || GitHostWebhookEvents.RepoOf(body) is not { } named) return StatusCodes.Status204NoContent;
        var owner = hostId is null ? RepoRef.BitbucketPrefix + named.Owner : RepoRef.GiteaPrefix + host!.Address + "/" + named.Owner;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var deployed = await db.Apps.AsNoTracking().Where(a => a.Source == AppSource.Git && a.Owner.StartsWith(hostId == null ? RepoRef.BitbucketPrefix : RepoRef.GiteaPrefix))
            .Select(a => new { a.Owner, a.Repo }).Distinct().ToListAsync(ct);
        var match = deployed.FirstOrDefault(a => string.Equals(a.Owner, owner, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Repo, named.Repo, StringComparison.OrdinalIgnoreCase));
        if (match is null) return StatusCodes.Status204NoContent;
        logger.LogInformation("{Host} says {Repo} changed ({Event}): checking it now", host!.Title, RepoRef.FullNameOf(match.Owner, match.Repo), eventName);
        watch.CheckNowFromWebhook(match.Owner, match.Repo, sender);
        return StatusCodes.Status202Accepted;
    }

    /// <summary>The endpoint itself: reads at most <see cref="MaxBody"/>, checks the signature, and answers with a status code and no body.</summary>
    public async Task HandleAsync(HttpContext context, string? hostId)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } pages) pages.Enabled = false;
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = HttpMethods.Post;
            return;
        }
        try
        {
            var sender = request.Headers["CF-Connecting-IP"].FirstOrDefault() is { Length: > 0 } ip ? ip : context.Connection.RemoteIpAddress?.ToString() ?? "";
            if (request.ContentLength > MaxBody)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBody)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }
            }
            string? Header(params string[] names) => names.Select(n => request.Headers[n].FirstOrDefault()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            var (eventName, signature) = hostId is null
                ? (Header("X-Event-Key"), Header("X-Hub-Signature", "X-Hub-Signature-256"))
                : (Header("X-Forgejo-Event", "X-Gitea-Event"), Header("X-Forgejo-Signature", "X-Gitea-Signature", "X-Hub-Signature-256"));
            context.Response.StatusCode = await HandleAsync(hostId, eventName, signature, buffer.ToArray(), sender, context.RequestAborted);
        }
        catch (Exception ex)
        {
            if (!context.RequestAborted.IsCancellationRequested) logger.LogError(ex, "A Git host's webhook delivery couldn't be handled");
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
    }
}
