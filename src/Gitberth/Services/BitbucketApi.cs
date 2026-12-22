using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitberth.Git;
using Gitberth.Previews;

namespace Gitberth.Services;

/// <summary>Bitbucket couldn't be reached, or said no, when Gitberth read something.</summary>
public sealed class BitbucketApiException(string message, HttpStatusCode? status = null) : HostApiException(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Bitbucket refused, or failed, a build status, a pull request's comment or a webhook.</summary>
public sealed class BitbucketWriteException(string message, bool missingPermission = false, bool badToken = false, bool retrySoon = false, bool rateLimited = false)
    : HostWriteException(message, missingPermission, badToken, retrySoon, rateLimited);

/// <summary>What Test found: whether Bitbucket took the user name and secret, and whose they are.</summary>
public sealed record BitbucketCheck(bool? Valid, string? Login, string? Warning);

/// <summary>
/// Gitberth's calls to Bitbucket Cloud (REST API 2.0, api.bitbucket.org): who the credentials are, the repos they can see, a
/// repo's open pull requests and whether one was merged, build statuses on commits, the comment on a pull request with its
/// preview, and Gitberth's webhook (with its secret, which Bitbucket signs deliveries with). Credentials go as Basic: the
/// user name (or the Atlassian account's email, for an API token) and the API token or app password. Lists follow
/// Bitbucket's "next" links, a few pages at most.
/// </summary>
public sealed class BitbucketApi(IHttpClientFactory httpFactory, GitHostStore hosts)
{
    /// <summary>The HttpClient's name (Program.cs).</summary>
    public const string ClientName = "bitbucket";

    /// <summary>Bitbucket Cloud's API.</summary>
    public const string ApiRoot = "https://api.bitbucket.org/2.0/";

    internal const int MaxPages = 5;

    /// <summary>The events Gitberth's webhook asks for, in Bitbucket's words.</summary>
    public static readonly IReadOnlyList<string> HookEvents =
        ["repo:push", "pullrequest:created", "pullrequest:updated", "pullrequest:fulfilled", "pullrequest:rejected"];

    /// <summary>Bitbucket's sign-in for one call: the user name and secret (null when none is saved).</summary>
    public sealed record Connection(string? Username, string? Secret)
    {
        public bool HasToken => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Secret);
    }

    public async Task<Connection> ConnectionAsync(CancellationToken ct = default)
    {
        var host = await hosts.BitbucketAsync(ct);
        return host is { HasSecret: true } ? new Connection(host.Username, await hosts.SecretAsync(host.Id, ct)) : new Connection(null, null);
    }

    // Bitbucket names webhooks by UUID, Gitberth's keeper by number: each UUID's stable number, and back.
    private readonly ConcurrentDictionary<long, string> _hookUuids = new();

    /// <summary>The number a webhook's UUID stands for: the first 8 bytes of its SHA-256, positive.</summary>
    internal static long HookNumber(string uuid) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(uuid.Trim('{', '}').ToLowerInvariant())), 0) & long.MaxValue;

    // ---- The credentials ----

    /// <summary>Who the credentials are (GET /user).</summary>
    public async Task<BitbucketCheck> CheckAsync(string username, string secret, CancellationToken ct = default)
    {
        var conn = new Connection(username, secret);
        try
        {
            using var user = await SendAsync(conn, HttpMethod.Get, "user", null, ct);
            if (user.StatusCode == HttpStatusCode.Unauthorized)
                return new BitbucketCheck(false, null, "Bitbucket refused the user name and token: check both (an API token goes with your Atlassian account's email, an app password with your Bitbucket user name).");
            if (user.StatusCode == HttpStatusCode.Forbidden)
                return new BitbucketCheck(true, null, "Bitbucket took the token but won't say whose it is: give it the account read permission too.");
            if (!user.IsSuccessStatusCode)
                return new BitbucketCheck(null, null, $"Bitbucket answered {(int)user.StatusCode} when asked who the token is.");
            using var doc = JsonDocument.Parse(await user.Content.ReadAsStringAsync(ct));
            return new BitbucketCheck(true, Str(doc.RootElement, "username") ?? Str(doc.RootElement, "display_name"), null);
        }
        catch (BitbucketApiException ex)
        {
            return new BitbucketCheck(null, null, ex.Message);
        }
        catch (JsonException)
        {
            return new BitbucketCheck(null, null, "Bitbucket's answer couldn't be read.");
        }
    }

    /// <summary>The repos the credentials can see, newest change first.</summary>
    public async Task<List<HostRepo>> ListReposAsync(Connection conn, CancellationToken ct = default)
    {
        var all = new List<HostRepo>();
        await foreach (var r in ListAsync(conn, "repositories?role=member&sort=-updated_on", "list the repositories the token can see", ct, maxPages: 4))
            if (Str(r, "full_name") is { Length: > 0 } name)
                all.Add(new HostRepo(name, Href(r, "html") ?? $"{BitbucketRepoRef.WebRoot}/{name}", Bool(r, "is_private"), Str(r, "description")));
        return all;
    }

    // ---- Pull requests ----

    /// <summary>
    /// The repo's open pull requests, for its apps' previews. Bitbucket gives a commit's hash shortened here: the planner
    /// takes the branch's whole SHA from git, from the repo for one of its own branches, from the fork for one from a fork
    /// (whose <see cref="PullRequestInfo.HeadRepo"/> names it: Bitbucket keeps a fork's commits in the fork only).
    /// </summary>
    /// <exception cref="BitbucketApiException">Bitbucket couldn't be reached, or said no.</exception>
    public async Task<List<PullRequestInfo>> ListOpenPullsAsync(BitbucketRepoRef repo, CancellationToken ct = default)
    {
        var conn = await ConnectionAsync(ct);
        var all = new List<PullRequestInfo>();
        await foreach (var p in ListAsync(conn, $"repositories/{Escape(repo)}/pullrequests?state=OPEN", $"list {repo.FullName}'s pull requests", ct))
        {
            if (Long(p, "id") is not long id) continue;
            var source = Obj(p, "source");
            var sourceRepo = source is { } s ? Obj(s, "repository") is { } sr ? Str(sr, "full_name") : null : null;
            var targetRepo = Obj(p, "destination") is { } d && Obj(d, "repository") is { } dr ? Str(dr, "full_name") : null;
            var branch = source is { } s2 && Obj(s2, "branch") is { } b ? Str(b, "name") ?? "" : "";
            var hash = source is { } s3 && Obj(s3, "commit") is { } c ? Str(c, "hash") ?? "" : "";
            var fromFork = sourceRepo is null || targetRepo is null || !string.Equals(sourceRepo, targetRepo, StringComparison.OrdinalIgnoreCase);
            all.Add(new PullRequestInfo((int)id, Str(p, "title") ?? "", branch, hash, fromFork, Href(p, "html"), fromFork ? sourceRepo : null));
        }
        return all;
    }

    /// <summary>Whether a pull request that isn't open any more was merged (MERGED) or declined; null when Bitbucket can't say.</summary>
    public async Task<bool?> MergedAsync(BitbucketRepoRef repo, int number, CancellationToken ct = default)
    {
        try
        {
            var conn = await ConnectionAsync(ct);
            using var response = await SendAsync(conn, HttpMethod.Get, $"repositories/{Escape(repo)}/pullrequests/{number.ToString(CultureInfo.InvariantCulture)}", null, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return Str(doc.RootElement, "state") switch
            {
                "MERGED" => true,
                "DECLINED" or "SUPERSEDED" => false,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is BitbucketApiException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A commit's build statuses (GET …/commit/:sha/statuses), for Wait for checks: one per key, as each was last set.</summary>
    /// <exception cref="BitbucketApiException">Bitbucket couldn't be reached, or said no.</exception>
    public async Task<List<JsonElement>> CommitStatusesAsync(Connection conn, BitbucketRepoRef repo, string sha, CancellationToken ct = default)
    {
        var all = new List<JsonElement>();
        await foreach (var s in ListAsync(conn, $"repositories/{Escape(repo)}/commit/{Uri.EscapeDataString(sha)}/statuses",
            $"read the build statuses of {repo.FullName}'s commit {sha[..Math.Min(7, sha.Length)]}", ct))
            all.Add(s);
        return all;
    }

    // ---- What deploys report ----

    /// <summary>A GitHub status's state as Bitbucket's build state: pending is in progress, error stopped.</summary>
    internal static string StateOf(string gitHubState) => gitHubState switch
    {
        "pending" => "INPROGRESS",
        "success" => "SUCCESSFUL",
        "failure" => "FAILED",
        _ => "STOPPED",
    };

    /// <summary>The build status's key: one per app (its context), at most 40 characters, as Bitbucket allows.</summary>
    internal static string KeyOf(string context) =>
        "gitberth-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)))[..16].ToLowerInvariant();

    /// <summary>
    /// A build status on the commit (one per app, by its key), in Bitbucket's states. Bitbucket needs a link with every one:
    /// a status without one (Gitberth's address isn't known yet) isn't set.
    /// </summary>
    public async Task SetStatusAsync(Connection conn, BitbucketRepoRef repo, string sha, CommitStatus status, string? gitRef, CancellationToken ct = default)
    {
        if (status.TargetUrl is null) return;
        var body = new Dictionary<string, object>
        {
            ["key"] = KeyOf(status.Context), ["state"] = StateOf(status.State), ["name"] = status.Context, ["description"] = status.Description, ["url"] = status.TargetUrl,
        };
        if (gitRef is not null) body["refname"] = gitRef;
        using var response = await SendAsync(conn, HttpMethod.Post, $"repositories/{Escape(repo)}/commit/{Uri.EscapeDataString(sha)}/statuses/build", body, ct, write: true);
        await EnsureWriteAsync(response, conn, GitHubFeature.Statuses, $"set a build status on {repo.FullName}", ct);
    }

    /// <summary>The pull request's comments, to find Gitberth's own (by its marker) when its ID was lost.</summary>
    public async Task<long?> FindCommentAsync(Connection conn, BitbucketRepoRef repo, int number, string marker, CancellationToken ct = default)
    {
        var doing = $"read the comments on {repo.FullName}'s pull request #{number.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            await foreach (var c in ListAsync(conn, $"repositories/{Escape(repo)}/pullrequests/{number.ToString(CultureInfo.InvariantCulture)}/comments", doing, ct, maxPages: 3))
                if (!Bool(c, "deleted") && Obj(c, "content") is { } content && Str(content, "raw") is { } raw && raw.StartsWith(marker, StringComparison.Ordinal)
                    && Long(c, "id") is long id) return id;
        }
        catch (BitbucketApiException ex)
        {
            throw AsWrite(ex, GitHubFeature.Comments, doing);
        }
        return null;
    }

    /// <returns>The new comment's ID.</returns>
    public async Task<long> CreateCommentAsync(Connection conn, BitbucketRepoRef repo, int number, string body, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Post, $"repositories/{Escape(repo)}/pullrequests/{number.ToString(CultureInfo.InvariantCulture)}/comments",
            new Dictionary<string, object> { ["content"] = new Dictionary<string, object> { ["raw"] = body } }, ct, write: true);
        await EnsureWriteAsync(response, conn, GitHubFeature.Comments, $"comment on {repo.FullName}'s pull request #{number.ToString(CultureInfo.InvariantCulture)}", ct);
        return ReadLong(await response.Content.ReadAsStringAsync(ct)) ?? throw new BitbucketWriteException("Bitbucket didn't say which comment it made.");
    }

    /// <returns>False when the comment isn't there any more (someone deleted it), so a new one is made.</returns>
    public async Task<bool> UpdateCommentAsync(Connection conn, BitbucketRepoRef repo, int number, long id, string body, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Put,
            $"repositories/{Escape(repo)}/pullrequests/{number.ToString(CultureInfo.InvariantCulture)}/comments/{id.ToString(CultureInfo.InvariantCulture)}",
            new Dictionary<string, object> { ["content"] = new Dictionary<string, object> { ["raw"] = body } }, ct, write: true);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return false;
        await EnsureWriteAsync(response, conn, GitHubFeature.Comments, $"update its comment on {repo.FullName}", ct);
        return true;
    }

    // ---- The webhook ----

    public async Task<List<RepoHook>> ListHooksAsync(Connection conn, BitbucketRepoRef repo, CancellationToken ct = default)
    {
        var doing = $"read {repo.FullName}'s webhooks";
        var all = new List<RepoHook>();
        try
        {
            await foreach (var h in ListAsync(conn, $"repositories/{Escape(repo)}/hooks", doing, ct, maxPages: 3))
            {
                if (Str(h, "uuid") is not { Length: > 0 } uuid) continue;
                var number = HookNumber(uuid);
                _hookUuids[number] = uuid;
                var events = h.TryGetProperty("events", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
                all.Add(new RepoHook(number, Str(h, "url"), Bool(h, "active"), events));
            }
        }
        catch (BitbucketApiException ex)
        {
            throw AsWrite(ex, GitHubFeature.Webhooks, doing);
        }
        return all;
    }

    /// <summary>Adds Gitberth's webhook (push and pull request events, its secret), or sets an existing one to the same.</summary>
    public async Task<long?> SaveHookAsync(Connection conn, BitbucketRepoRef repo, long? existingId, string url, string secret, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["description"] = "Gitberth", ["url"] = url, ["active"] = true, ["secret"] = secret, ["events"] = HookEvents,
        };
        HttpResponseMessage response;
        if (existingId is long id && _hookUuids.TryGetValue(id, out var uuid))
            response = await SendAsync(conn, HttpMethod.Put, $"repositories/{Escape(repo)}/hooks/{Uri.EscapeDataString(uuid)}", body, ct, write: true);
        else
            response = await SendAsync(conn, HttpMethod.Post, $"repositories/{Escape(repo)}/hooks", body, ct, write: true);
        using (response)
        {
            await EnsureWriteAsync(response, conn, GitHubFeature.Webhooks, $"add a webhook to {repo.FullName}", ct);
            if (existingId is long kept && _hookUuids.ContainsKey(kept)) return kept;
            var made = ReadString(await response.Content.ReadAsStringAsync(ct), "uuid");
            if (made is null) return null;
            var number = HookNumber(made);
            _hookUuids[number] = made;
            return number;
        }
    }

    /// <summary>Removes a webhook (a second copy of Gitberth's own); one that's gone already counts as removed.</summary>
    public async Task DeleteHookAsync(Connection conn, BitbucketRepoRef repo, long id, CancellationToken ct = default)
    {
        if (!_hookUuids.TryGetValue(id, out var uuid)) return;
        using var response = await SendAsync(conn, HttpMethod.Delete, $"repositories/{Escape(repo)}/hooks/{Uri.EscapeDataString(uuid)}", null, ct, write: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        await EnsureWriteAsync(response, conn, GitHubFeature.Webhooks, $"remove a second copy of its webhook from {repo.FullName}", ct);
    }

    // ---- The repo's repository variables (Pipelines) ----

    /// <summary>A repository variable as Bitbucket lists it: a secured one comes without its value.</summary>
    internal sealed record PipelineVariable(string Uuid, string Key, string? Value, bool Secured);

    private async Task<List<PipelineVariable>> PipelineVariablesAsync(Connection conn, BitbucketRepoRef repo, string doing, CancellationToken ct)
    {
        var all = new List<PipelineVariable>();
        await foreach (var v in ListAsync(conn, $"repositories/{Escape(repo)}/pipelines_config/variables", doing, ct, maxPages: 4))
            if (Str(v, "uuid") is { Length: > 0 } uuid && Str(v, "key") is { Length: > 0 } key)
                all.Add(new PipelineVariable(uuid, key, Str(v, "value"), Bool(v, "secured")));
        return all;
    }

    /// <summary>
    /// The repo's repository variables (Repository settings › Pipelines › Repository variables). A secured one comes without
    /// its value: Bitbucket never gives it out, to Gitberth or anyone, so it's marked <see cref="RepoVariable.Secured"/>.
    /// </summary>
    /// <exception cref="BitbucketApiException">Bitbucket couldn't be reached, or said no.</exception>
    public async Task<List<RepoVariable>> ListVariablesAsync(Connection conn, BitbucketRepoRef repo, CancellationToken ct = default) =>
        (await PipelineVariablesAsync(conn, repo, $"read {repo.FullName}'s repository variables", ct))
            .Select(v => v.Secured ? new RepoVariable(v.Key, "", Secured: true) : new RepoVariable(v.Key, v.Value ?? "")).ToList();

    /// <summary>
    /// Saves a repository variable, plain (a secured one couldn't be read back): changes the one with that key, or makes it.
    /// One that's secured in Bitbucket is left as it is, and said.
    /// </summary>
    /// <exception cref="BitbucketApiException">Bitbucket refused it, or couldn't be reached.</exception>
    public async Task SetVariableAsync(Connection conn, BitbucketRepoRef repo, string key, string value, CancellationToken ct = default)
    {
        var doing = $"save the variable {key} to {repo.FullName}";
        var there = (await PipelineVariablesAsync(conn, repo, doing, ct)).FirstOrDefault(v => v.Key == key);
        if (there is { Secured: true })
            throw new BitbucketApiException($"{key} is secured in Bitbucket, so no app can get it from there. Delete it first to keep a plain one, or set {key} on the app's Environment tab, marked Secret.");
        var body = new Dictionary<string, object> { ["key"] = key, ["value"] = value, ["secured"] = false };
        using var response = there is null
            ? await SendAsync(conn, HttpMethod.Post, $"repositories/{Escape(repo)}/pipelines_config/variables", body, ct)
            : await SendAsync(conn, HttpMethod.Put, $"repositories/{Escape(repo)}/pipelines_config/variables/{Uri.EscapeDataString(there.Uuid)}", body, ct);
        if (!response.IsSuccessStatusCode) throw await VariableWriteAsync(response, doing, ct);
    }

    /// <summary>Deletes a repository variable (secured or not); one that's gone already counts as deleted.</summary>
    /// <exception cref="BitbucketApiException">Bitbucket refused it, or couldn't be reached.</exception>
    public async Task DeleteVariableAsync(Connection conn, BitbucketRepoRef repo, string key, CancellationToken ct = default)
    {
        var doing = $"delete the variable {key} from {repo.FullName}";
        if ((await PipelineVariablesAsync(conn, repo, doing, ct)).FirstOrDefault(v => v.Key == key) is not { } there) return;
        using var response = await SendAsync(conn, HttpMethod.Delete, $"repositories/{Escape(repo)}/pipelines_config/variables/{Uri.EscapeDataString(there.Uuid)}", null, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
        throw await VariableWriteAsync(response, doing, ct);
    }

    private static async Task<BitbucketApiException> VariableWriteAsync(HttpResponseMessage response, string doing, CancellationToken ct)
    {
        var status = response.StatusCode;
        return new BitbucketApiException(status switch
        {
            HttpStatusCode.Unauthorized => "Bitbucket refused the user name and token. Update them in Settings › Git hosts.",
            HttpStatusCode.Forbidden => $"The Bitbucket token isn't allowed to {doing}: it needs the pipelines permission to edit variables, and admin rights on the repository.",
            HttpStatusCode.NotFound => $"Bitbucket couldn't {doing}: the repository isn't there, or the token can't see it.",
            HttpStatusCode.TooManyRequests => $"Bitbucket's rate limit is used up for the moment, so Gitberth couldn't {doing}. Try again in a minute.",
            _ => $"Bitbucket didn't {doing}: {await ErrorTextAsync(response, ct)} (HTTP {(int)status}).",
        }, status);
    }

    public static string NeedFor(GitHubFeature feature) => feature switch
    {
        GitHubFeature.Webhooks => "the webhooks permission (read and write), and admin rights on the repository",
        GitHubFeature.Comments => "the pull requests permission (read and write)",
        _ => "the repositories permission (read and write)",
    };

    // ---- Requests ----

    private static string Escape(BitbucketRepoRef repo) => $"{Uri.EscapeDataString(repo.Workspace)}/{Uri.EscapeDataString(repo.Slug)}";

    private async Task<HttpResponseMessage> SendAsync(Connection conn, HttpMethod method, string path, object? body, CancellationToken ct, bool write = false)
    {
        using var request = new HttpRequestMessage(method, path.StartsWith(ApiRoot, StringComparison.Ordinal) ? path : ApiRoot + path);
        if (conn.HasToken)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{conn.Username}:{conn.Secret}")));
        request.Headers.UserAgent.ParseAdd("Gitberth");
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            return await httpFactory.CreateClient(ClientName).SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            var text = $"Bitbucket couldn't be reached ({ex.Message}).";
            throw write ? new BitbucketWriteException(text, retrySoon: true) : new BitbucketApiException(text);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            var text = "Bitbucket didn't answer in time.";
            throw write ? new BitbucketWriteException(text, retrySoon: true) : new BitbucketApiException(text);
        }
    }

    // Every item of a list: a page of 50, then Bitbucket's "next" link (on its own API only), at most maxPages pages.
    private async IAsyncEnumerable<JsonElement> ListAsync(Connection conn, string path, string doing,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, int maxPages = MaxPages)
    {
        var next = path + (path.Contains('?', StringComparison.Ordinal) ? '&' : '?') + "pagelen=50";
        // Repository variables are Pipelines': a token needs that permission for them.
        var need = path.Contains("/pipelines_config/", StringComparison.Ordinal) ? "the pipelines read permission" : "the repositories and pull requests read permissions";
        for (var page = 0; page < maxPages && next is not null; page++)
        {
            using var response = await SendAsync(conn, HttpMethod.Get, next, null, ct);
            await EnsureReadAsync(response, conn, doing, ct, need);
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            }
            catch (JsonException)
            {
                throw new BitbucketApiException($"Bitbucket's answer couldn't be read when Gitberth tried to {doing}.");
            }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
                    throw new BitbucketApiException($"Bitbucket's answer couldn't be read when Gitberth tried to {doing}.");
                foreach (var item in values.EnumerateArray()) yield return item.Clone();
                next = Str(doc.RootElement, "next") is { } link && link.StartsWith(ApiRoot, StringComparison.Ordinal) ? link : null;
            }
        }
    }

    private static async Task EnsureReadAsync(HttpResponseMessage response, Connection conn, string doing, CancellationToken ct,
        string need = "the repositories and pull requests read permissions")
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        var message = status switch
        {
            HttpStatusCode.Unauthorized => "Bitbucket refused the user name and token. Update them in Settings › Git hosts.",
            HttpStatusCode.Forbidden => $"The Bitbucket token isn't allowed to {doing}: it needs {need}.",
            HttpStatusCode.NotFound => conn.HasToken
                ? $"Bitbucket can't {doing}: the repository isn't there, or the token can't see it."
                : $"Bitbucket can't {doing} without a sign-in. If the repository is private, add Bitbucket in Settings › Git hosts.",
            HttpStatusCode.TooManyRequests => $"Bitbucket's rate limit is used up for the moment, so Gitberth couldn't {doing}. Gitberth asks again later.",
            _ => $"Bitbucket answered {(int)status} when Gitberth tried to {doing}: {await ErrorTextAsync(response, ct)}",
        };
        throw new BitbucketApiException(message, status);
    }

    private static async Task EnsureWriteAsync(HttpResponseMessage response, Connection conn, GitHubFeature feature, string doing, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        if (status == HttpStatusCode.TooManyRequests)
            throw new BitbucketWriteException($"Bitbucket's rate limit is used up for the moment, so Gitberth couldn't {doing}. Gitberth asks again later.", rateLimited: true);
        if (status == HttpStatusCode.Unauthorized || !conn.HasToken)
            throw new BitbucketWriteException("Bitbucket refused the user name and token. Update them in Settings › Git hosts.", badToken: true);
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new BitbucketWriteException(MissingPermissionText(feature, doing), missingPermission: true);
        throw new BitbucketWriteException($"Bitbucket didn't let Gitberth {doing}: {await ErrorTextAsync(response, ct)} (HTTP {(int)status}).", retrySoon: (int)status >= 500);
    }

    internal static string MissingPermissionText(GitHubFeature feature, string doing) =>
        $"The Bitbucket token isn't allowed to {doing}. It needs {NeedFor(feature)}. Gitberth stops trying on this repository for an hour, or until the token is saved again.";

    private static BitbucketWriteException AsWrite(BitbucketApiException ex, GitHubFeature feature, string doing) => ex.Status switch
    {
        HttpStatusCode.Unauthorized => new BitbucketWriteException(ex.Message, badToken: true),
        HttpStatusCode.Forbidden or HttpStatusCode.NotFound => new BitbucketWriteException(MissingPermissionText(feature, doing), missingPermission: true),
        HttpStatusCode.TooManyRequests => new BitbucketWriteException(ex.Message, rateLimited: true),
        _ => new BitbucketWriteException(ex.Message, retrySoon: ex.Status is null || (int)ex.Status >= 500),
    };

    /// <summary>Bitbucket's own words for an error (error.message), else the reason phrase.</summary>
    internal static async Task<string> ErrorTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (Obj(doc.RootElement, "error") is { } error && Str(error, "message") is { Length: > 0 } message) return message;
        }
        catch (JsonException)
        {
        }
        return response.ReasonPhrase ?? "";
    }

    private static string? ReadString(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Str(doc.RootElement, name);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long? ReadLong(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Long(doc.RootElement, "id");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Href(JsonElement e, string link) =>
        Obj(e, "links") is { } links && Obj(links, link) is { } l ? Str(l, "href") : null;

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
