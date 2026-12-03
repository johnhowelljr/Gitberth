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
/// A plain Git server's webhook: a URL of its own per server in Settings › Git hosts (/hooks/git/&lt;host&gt;/&lt;key&gt;), whose
/// key is made from the host's secret, so the URL itself is what's checked; and the post-receive hook that calls it after a
/// push, with the repository's folder on the server. A plain Git server has no API, so that's all it tells: no statuses,
/// no comments.
/// </summary>
public static class PlainGitHooks
{
    /// <summary>The URL's key: made from the host's secret (base64url, 43 characters), so a new secret makes a new URL.</summary>
    public static string Key(string root) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(root), "gitberth-plain-git-webhook"u8))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The webhook's URL at <paramref name="baseUrl"/> (https://hooks.example.com, or the address Gitberth's pages are at).</summary>
    public static string Url(string baseUrl, string hostId, string key) => $"{baseUrl.TrimEnd('/')}/hooks/git/{hostId}/{key}";

    /// <summary>
    /// The post-receive hook a Git server runs after each push: it posts the repository's folder to the URLs in turn (the
    /// one on your network first) until one answers, in the background, so a push never waits for Gitberth or fails for
    /// it. curl when the server has it, else wget.
    /// </summary>
    public static string Script(params IEnumerable<string> urls) =>
        $$"""
        #!/bin/sh
        # Gitberth: tells Gitberth which repository a push changed, so it deploys its apps at once.
        # Put it in each repository on this server as hooks/post-receive, or call it from the one there, and make it executable.
        # The URLs are this server's own: if they leak, make new ones in Gitberth's Settings › Git hosts.
        repo=$(pwd)
        (
          for url in {{string.Join(" ", urls.Select(u => "'" + u.Replace("'", "", StringComparison.Ordinal) + "'"))}}; do
            if command -v curl >/dev/null 2>&1; then
              curl -fsS -m 10 -H 'Content-Type: text/plain' --data-binary "$repo" "$url" && break
            else
              wget -q -T 10 -O /dev/null --header='Content-Type: text/plain' --post-data="$repo" "$url" && break
            fi
          done
        ) >/dev/null 2>&1 &
        exit 0

        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>A repository's path as folders, without .git (a folder called .git is a working copy's: its parent is the repository).</summary>
    internal static List<string> Folders(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[^1] == ".git") parts.RemoveAt(parts.Count - 1);
        if (parts.Count > 0 && parts[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)) parts[^1] = parts[^1][..^4];
        return parts;
    }

    /// <summary>The path of a plain Git repo's clone URL, as folders (git@host:team/web.git and https://host/team/web.git are team, web).</summary>
    internal static List<string> FoldersOf(PlainGitRepoRef repo)
    {
        var scp = PlainGitRepoRef.ScpUrl().Match(repo.Url);
        if (scp.Success && !repo.Url.Contains("://", StringComparison.Ordinal)) return Folders(scp.Groups["path"].Value);
        return Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri) ? Folders(Uri.UnescapeDataString(uri.AbsolutePath)) : [];
    }

    /// <summary>
    /// Whether a hook's folder on the server (/srv/git/team/web.git) is a repo's: the repo's path (team/web) is its end, folder
    /// by folder, as a server keeps its repositories under a folder of its own. Case counts, as on the server.
    /// </summary>
    public static bool Matches(PlainGitRepoRef repo, string folder)
    {
        var mine = FoldersOf(repo);
        var given = Folders(folder);
        return mine.Count > 0 && given.Count >= mine.Count && given.Skip(given.Count - mine.Count).SequenceEqual(mine, StringComparer.Ordinal);
    }
}

/// <summary>
/// POST /hooks/gitea/&lt;host&gt; and POST /hooks/bitbucket: a Forgejo or Gitea instance in Settings › Git hosts (by its own
/// short name in the URL), or Bitbucket, tells Gitberth about a push or a pull request on a repo it deploys, and the watcher
/// looks at that repo at once instead of at its next check. Anonymous and without antiforgery: each delivery is signed with
/// the secret Gitberth set on that repo's webhook (HMAC-SHA256 of the body), checked in fixed time once the repo it names is
/// read. A bad one gets a bare 401 and counts towards <see cref="WebhookThrottle"/> (shared with GitHub's and GitLab's),
/// which answers too many 429; a delivery about a repo Gitberth deploys gets 202; anything else 204; a delivery over 1 MB
/// a bare 413, since its signature can't be checked without reading it whole. Any other method gets 405, and a failure a
/// bare 500. It never deploys by itself: the watcher decides.
/// POST /hooks/git/&lt;host&gt;/&lt;key&gt;: a plain Git server's post-receive hook (<see cref="PlainGitHooks"/>), whose URL's key
/// is checked in fixed time; its body is the repository's folder on the server, and the watcher looks at the apps' repos on
/// that server whose path it ends with, or at all of them when none does.
/// </summary>
public sealed class GitHostWebhookEndpoint(IDbContextFactory<GitberthDb> dbFactory, GitHostStore hosts, WatchState watch, WebhookThrottle throttle,
    ILogger<GitHostWebhookEndpoint> logger)
{
    public const string GiteaPath = "/hooks/gitea/{host}";
    public const string BitbucketPath = "/hooks/bitbucket";
    public const string PlainPath = "/hooks/git/{host}/{key}";
    public const int MaxBody = 1024 * 1024;

    /// <summary>The most a plain Git server's hook may send: a folder's path.</summary>
    public const int MaxPlainBody = 16 * 1024;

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
        app.Map(PlainPath, (HttpContext context, string host, string key) => context.RequestServices.GetRequiredService<GitHostWebhookEndpoint>().HandlePlainAsync(context, host, key))
            .AllowAnonymous().DisableAntiforgery();
    }

    /// <summary>
    /// A plain Git server's hook, as an HTTP status code: 202 when the watcher looks at one of the server's repos now, 204 when
    /// no app deploys from the server, 401 for a URL that isn't the server's (429 when the sender failed too often).
    /// </summary>
    /// <param name="folder">What the hook sent: the repository's folder on the server; empty for none.</param>
    public async Task<int> HandlePlainAsync(string hostId, string key, string folder, string sender, CancellationToken ct = default)
    {
        var host = await hosts.GetAsync(hostId, ct) is { Kind: GitHostKind.Plain } h ? h : null;
        // No secret yet means no URL was ever shown for the server.
        var root = host is null ? null : await hosts.ReadWebhookSecretAsync(host.Id, ct);
        if (root is not { Length: > 0 } || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(PlainGitHooks.Key(root)), Encoding.UTF8.GetBytes(key)))
        {
            var now = Now();
            if (throttle.Blocked(sender, now)) return StatusCodes.Status429TooManyRequests;
            throttle.Failed(sender, now);
            return StatusCodes.Status401Unauthorized;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var onServer = (await db.Apps.AsNoTracking().Where(a => a.Source == AppSource.Git && a.Owner.StartsWith(RepoRef.PlainPrefix))
                .Select(a => new { a.Owner, a.Repo }).Distinct().ToListAsync(ct))
            .Select(a => (a.Owner, a.Repo, Ref: (PlainGitRepoRef)RepoRef.Of(a.Owner, a.Repo)))
            .Where(a => string.Equals(a.Ref.Server, host!.Address, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (onServer.Count == 0) return StatusCodes.Status204NoContent;
        // The repos whose path the folder ends with; when it names none (or none was sent), every repo on the server.
        var named = folder.Length == 0 ? [] : onServer.Where(a => PlainGitHooks.Matches(a.Ref, folder)).ToList();
        var looked = named.Count > 0 ? named : onServer;
        logger.LogInformation("The Git server {Host} says {Repos} changed: checking {Count} now", host!.Address,
            named.Count > 0 ? string.Join(", ", named.Select(a => a.Ref.FullName).Distinct()) : "a repository", looked.Count == 1 ? "it" : $"its {looked.Count} repositories");
        foreach (var (owner, repo, _) in looked) watch.CheckNowFromWebhook(owner, repo, sender);
        return StatusCodes.Status202Accepted;
    }

    /// <summary>The plain Git endpoint itself: reads at most <see cref="MaxPlainBody"/> of text, and answers with a status code and no body.</summary>
    public async Task HandlePlainAsync(HttpContext context, string hostId, string key)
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
            if (request.ContentLength > MaxPlainBody)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxPlainBody)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }
            }
            // The folder, one line; a form's repo=… too.
            var text = Encoding.UTF8.GetString(buffer.ToArray()).Trim();
            if (text.StartsWith("repo=", StringComparison.Ordinal)) text = Uri.UnescapeDataString(text["repo=".Length..].Replace('+', ' '));
            var folder = text.Split('\n', 2)[0].Trim();
            if (folder.Any(char.IsControl)) folder = "";
            context.Response.StatusCode = await HandlePlainAsync(hostId, key, folder, sender, context.RequestAborted);
        }
        catch (Exception ex)
        {
            if (!context.RequestAborted.IsCancellationRequested) logger.LogError(ex, "A Git server's webhook couldn't be handled");
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
    }

    /// <summary>The answer to one delivery, as an HTTP status code: <paramref name="hostId"/> is a Forgejo or Gitea host's, null for Bitbucket.</summary>
    public async Task<int> HandleAsync(string? hostId, string? eventName, string? signature, byte[] body, string sender, CancellationToken ct = default)
    {
        var host = hostId is null ? await hosts.BitbucketAsync(ct) : await hosts.GetAsync(hostId, ct) is { Kind: GitHostKind.Gitea } h ? h : null;
        // The repo the delivery names, read before its signature is checked: each repo's webhook has a secret of its own.
        var named = GitHostWebhookEvents.RepoOf(body);
        if (!await SignedAsync(host, named, body, signature, ct))
        {
            var now = Now();
            if (throttle.Blocked(sender, now)) return StatusCodes.Status429TooManyRequests;
            throttle.Failed(sender, now);
            return StatusCodes.Status401Unauthorized;
        }
        var deploys = hostId is null ? GitHostWebhookEvents.BitbucketDeploys(eventName) : GitHostWebhookEvents.GiteaDeploys(eventName);
        if (!deploys || named is not { } repoNamed) return StatusCodes.Status204NoContent;
        var owner = OwnerOf(host!, repoNamed.Owner);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var deployed = await db.Apps.AsNoTracking().Where(a => a.Source == AppSource.Git && a.Owner.StartsWith(hostId == null ? RepoRef.BitbucketPrefix : RepoRef.GiteaPrefix))
            .Select(a => new { a.Owner, a.Repo }).Distinct().ToListAsync(ct);
        var match = deployed.FirstOrDefault(a => string.Equals(a.Owner, owner, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Repo, repoNamed.Repo, StringComparison.OrdinalIgnoreCase));
        if (match is null) return StatusCodes.Status204NoContent;
        logger.LogInformation("{Host} says {Repo} changed ({Event}): checking it now", host!.Title, RepoRef.FullNameOf(match.Owner, match.Repo), eventName);
        watch.CheckNowFromWebhook(match.Owner, match.Repo, sender);
        return StatusCodes.Status202Accepted;
    }

    // An app's Owner column for a repo the host's delivery names by its owner (or workspace).
    private static string OwnerOf(GitHostRecord host, string owner) =>
        host.Kind == GitHostKind.Bitbucket ? RepoRef.BitbucketPrefix + owner : RepoRef.GiteaPrefix + host.Address + "/" + owner;

    /// <summary>
    /// Whether the delivery is signed with the secret of the webhook Gitberth keeps on the repo it names: that repo's own
    /// (<see cref="GitHostStore.RepoWebhookSecret"/>, made from a root no webhook ever carried), or, for a webhook Gitberth
    /// set before repos had their own and hasn't moved over yet (its record says so), the host's one secret. No secret yet
    /// means none of the host's deliveries is Gitberth's; a delivery that names no repo has no secret to be checked against.
    /// </summary>
    private async Task<bool> SignedAsync(GitHostRecord? host, (string Owner, string Repo)? named, byte[] body, string? signature, CancellationToken ct)
    {
        if (host is null || named is not { } repo) return false;
        if (await hosts.ReadRepoWebhookRootAsync(host.Id, ct) is { Length: > 0 } root
            && GitHostWebhookEvents.Signed(GitHostStore.RepoWebhookSecret(root, $"{repo.Owner}/{repo.Repo}"), body, signature)) return true;
        var kept = WebhookKeeper.KeptHooks(await hosts.WebhookIdsAsync(host.Id, ct));
        return kept.TryGetValue(RepoRef.FullNameOf(OwnerOf(host, repo.Owner), repo.Repo), out var hook) && !hook.Own
            && await hosts.ReadWebhookSecretAsync(host.Id, ct) is { Length: > 0 } legacy && GitHostWebhookEvents.Signed(legacy, body, signature);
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
