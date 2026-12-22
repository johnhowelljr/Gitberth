using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gitberth.Git;
using Gitberth.Previews;

namespace Gitberth.Services;

/// <summary>A Forgejo or Gitea instance couldn't be reached, or said no, when Gitberth read something.</summary>
public sealed class GiteaApiException(string message, HttpStatusCode? status = null) : HostApiException(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>A Forgejo or Gitea instance refused, or failed, a commit status, a pull request's comment or a webhook.</summary>
public sealed class GiteaWriteException(string message, bool missingPermission = false, bool badToken = false, bool retrySoon = false, bool rateLimited = false)
    : HostWriteException(message, missingPermission, badToken, retrySoon, rateLimited);

/// <summary>What Test found: the instance and what it is, and who the token is.</summary>
/// <param name="Reached">The instance answered its version API.</param>
/// <param name="Flavor">Forgejo or Gitea.</param>
/// <param name="Valid">The instance took the token (GET /user answered); false when it refused it; null without a token.</param>
/// <param name="Warning">What couldn't be found out, when something couldn't.</param>
public sealed record GiteaCheck(bool Reached, string? Flavor, string? Version, bool? Valid, string? Login, string? Warning);

/// <summary>A repository the token's user can see, for New app's repository browser.</summary>
public sealed record HostRepo(string FullName, string Url, bool Private, string? Description = null);

/// <summary>
/// Gitberth's calls to a Forgejo or Gitea instance (REST API v1; Forgejo's is Gitea's): its version (which says which of the
/// two it is), who a token is, the repos it can see, a repo's open pull requests and whether one was merged, commit
/// statuses, the comment on a pull request with its preview, and Gitberth's webhook. A token goes as "Authorization: token";
/// without one, a public repo still answers its reads. Lists are read 50 at a time, a few pages at most.
/// </summary>
public sealed class GiteaApi(IHttpClientFactory httpFactory, GitHostStore hosts)
{
    /// <summary>The HttpClient's name (Program.cs).</summary>
    public const string ClientName = "gitea";

    internal const int MaxPages = 6;

    /// <summary>The events Gitberth's webhook asks for, in Forgejo's and Gitea's words.</summary>
    public static readonly IReadOnlyList<string> HookEvents = ["push", "pull_request"];

    /// <summary>An instance's address and its token (null when none is saved), for one repo's calls.</summary>
    public sealed record Connection(string Instance, string? Token, string Name)
    {
        public string ApiRoot => Instance.TrimEnd('/') + "/api/v1/";
        public bool HasToken => !string.IsNullOrEmpty(Token);
    }

    /// <summary>The connection for a repo's instance: its token, when the instance is in Settings › Git hosts.</summary>
    public async Task<Connection> ConnectionAsync(GiteaRepoRef repo, CancellationToken ct = default)
    {
        var host = await hosts.GiteaAsync(repo.Instance, ct);
        var token = host is { HasSecret: true } ? await hosts.SecretAsync(host.Id, ct) : null;
        return new Connection(repo.Instance, token, host?.Title ?? $"{repo.HostName} at {repo.Authority}");
    }

    // ---- The instance and the token ----

    /// <summary>
    /// What the instance is (Forgejo's /api/forgejo/v1/version, else /api/v1/version) and who the token is (GET /user). A
    /// Forgejo answers both; a Gitea only the second.
    /// </summary>
    public async Task<GiteaCheck> CheckAsync(string instance, string? token, CancellationToken ct = default)
    {
        var conn = new Connection(instance, token, GitHostRecord.AuthorityOf(instance));
        string? flavor = null, version = null;
        try
        {
            using (var forgejo = await SendAsync(conn, HttpMethod.Get, instance.TrimEnd('/') + "/api/forgejo/v1/version", null, ct, absolute: true))
            {
                if (forgejo.IsSuccessStatusCode && ReadString(await forgejo.Content.ReadAsStringAsync(ct), "version") is { } v)
                    (flavor, version) = ("Forgejo", v);
            }
            if (flavor is null)
            {
                using var gitea = await SendAsync(conn, HttpMethod.Get, "version", null, ct);
                if (!gitea.IsSuccessStatusCode || ReadString(await gitea.Content.ReadAsStringAsync(ct), "version") is not { } v)
                    return new GiteaCheck(false, null, null, null, null,
                        $"{conn.Name} didn't answer like Forgejo or Gitea (HTTP {(int)gitea.StatusCode} for its version). Check the address.");
                // Forgejo has said "+gitea-" in its version since it forked; older ones had only the version API above.
                (flavor, version) = (v.Contains("+gitea", StringComparison.OrdinalIgnoreCase) || v.Contains("forgejo", StringComparison.OrdinalIgnoreCase) ? "Forgejo" : "Gitea", v);
            }
        }
        catch (GiteaApiException ex)
        {
            return new GiteaCheck(false, null, null, null, null, ex.Message);
        }
        if (string.IsNullOrEmpty(token)) return new GiteaCheck(true, flavor, version, null, null, null);
        try
        {
            using var user = await SendAsync(conn, HttpMethod.Get, "user", null, ct);
            if (user.StatusCode == HttpStatusCode.Unauthorized)
                return new GiteaCheck(true, flavor, version, false, null, $"{flavor} says this token is invalid, or it was deleted.");
            if (user.StatusCode == HttpStatusCode.Forbidden)
                return new GiteaCheck(true, flavor, version, true, null,
                    $"{flavor} took the token but won't say whose it is: give it the read:user scope too (and read and write repository, for webhooks, statuses and comments).");
            if (!user.IsSuccessStatusCode)
                return new GiteaCheck(true, flavor, version, null, null, $"{flavor} answered {(int)user.StatusCode} when asked who the token is.");
            return new GiteaCheck(true, flavor, version, true, ReadString(await user.Content.ReadAsStringAsync(ct), "login"), null);
        }
        catch (GiteaApiException ex)
        {
            return new GiteaCheck(true, flavor, version, null, null, ex.Message);
        }
    }

    /// <summary>The repos the token's user can see (their own, their organizations', ones shared with them), newest change first.</summary>
    public async Task<List<HostRepo>> ListReposAsync(Connection conn, CancellationToken ct = default)
    {
        var all = new List<HostRepo>();
        await foreach (var r in ListAsync(conn, "user/repos", "list the repositories the token can see", ct, maxPages: 4))
            if (Str(r, "full_name") is { Length: > 0 } name && Str(r, "html_url") is { Length: > 0 } url)
                all.Add(new HostRepo(name, url, Bool(r, "private"), Str(r, "description")));
        return all;
    }

    // ---- Pull requests ----

    /// <summary>
    /// The repo's open pull requests, for its apps' previews. One counts as from this repo only when its head is one of the
    /// repo's branches; any other is someone else's code, as a fork's is. A pull request pushed for review (AGit:
    /// <c>git push origin HEAD:refs/for/main/topic</c>) needs only read access and no fork: its head is the repo itself,
    /// but with no branch (an empty label, and refs/pull/&lt;n&gt;/head as its ref).
    /// </summary>
    /// <exception cref="GiteaApiException">The instance couldn't be reached, or said no.</exception>
    public async Task<List<PullRequestInfo>> ListOpenPullsAsync(GiteaRepoRef repo, CancellationToken ct = default)
    {
        var conn = await ConnectionAsync(repo, ct);
        var all = new List<PullRequestInfo>();
        await foreach (var p in ListAsync(conn, $"repos/{Escape(repo)}/pulls?state=open", $"list {repo.FullName}'s pull requests", ct))
        {
            if (Long(p, "number") is not long number) continue;
            var head = Obj(p, "head");
            var headRepo = Obj(head, "repo");
            var baseRepo = Obj(Obj(p, "base"), "repo");
            var headRef = head is { } h ? Str(h, "ref") ?? "" : "";
            var label = head is { } hl ? Str(hl, "label") : null;
            var fromFork = headRepo is null || baseRepo is null || Long(headRepo.Value, "id") != Long(baseRepo.Value, "id")
                || label is not { Length: > 0 } || headRef.StartsWith("refs/", StringComparison.Ordinal);
            all.Add(new PullRequestInfo((int)number, Str(p, "title") ?? "", headRef, head is { } hs ? Str(hs, "sha") ?? "" : "", fromFork,
                Str(p, "html_url")));
        }
        return all;
    }

    /// <summary>Whether a pull request that isn't open any more was merged; null when the instance can't say.</summary>
    public async Task<bool?> MergedAsync(GiteaRepoRef repo, int number, CancellationToken ct = default)
    {
        try
        {
            var conn = await ConnectionAsync(repo, ct);
            using var response = await SendAsync(conn, HttpMethod.Get, $"repos/{Escape(repo)}/pulls/{number.ToString(CultureInfo.InvariantCulture)}", null, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("merged", out var merged) && merged.ValueKind is JsonValueKind.True or JsonValueKind.False ? merged.GetBoolean() : null;
        }
        catch (Exception ex) when (ex is GiteaApiException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A commit's statuses, the newest of each context (GET …/commits/:ref/status), for Wait for checks: 50 at a time, page
    /// after page while a page is full, at most <see cref="MaxPages"/> of them.
    /// </summary>
    /// <exception cref="GiteaApiException">The instance couldn't be reached, or said no.</exception>
    public async Task<List<JsonElement>> CommitStatusesAsync(Connection conn, GiteaRepoRef repo, string sha, CancellationToken ct = default)
    {
        var all = new List<JsonElement>();
        var doing = $"read the checks of {repo.FullName}'s commit {sha[..Math.Min(7, sha.Length)]}";
        for (var page = 1; page <= MaxPages; page++)
        {
            using var response = await SendAsync(conn, HttpMethod.Get,
                $"repos/{Escape(repo)}/commits/{Uri.EscapeDataString(sha)}/status?limit=50&page={page.ToString(CultureInfo.InvariantCulture)}", null, ct);
            await EnsureReadAsync(response, conn, doing, ct);
            int count;
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array)
                    return all;
                count = statuses.GetArrayLength();
                all.AddRange(statuses.EnumerateArray().Select(s => s.Clone()));
            }
            catch (JsonException)
            {
                throw new GiteaApiException($"{conn.Name}'s answer couldn't be read when Gitberth tried to {doing}.");
            }
            if (count < 50) break;
        }
        return all;
    }

    // ---- What deploys report ----

    /// <summary>A commit status: pending, success, failure or error, under the context (one per app), as GitHub's are.</summary>
    public async Task SetStatusAsync(Connection conn, GiteaRepoRef repo, string sha, CommitStatus status, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object> { ["state"] = status.State, ["context"] = status.Context, ["description"] = status.Description };
        if (status.TargetUrl is not null) body["target_url"] = status.TargetUrl;
        using var response = await SendAsync(conn, HttpMethod.Post, $"repos/{Escape(repo)}/statuses/{Uri.EscapeDataString(sha)}", body, ct, write: true);
        await EnsureWriteAsync(response, conn, GitHubFeature.Statuses, $"set a commit status on {repo.FullName}", ct);
    }

    /// <summary>The pull request's comments, to find Gitberth's own (by its marker) when its ID was lost.</summary>
    public async Task<long?> FindCommentAsync(Connection conn, GiteaRepoRef repo, int number, string marker, CancellationToken ct = default)
    {
        var doing = $"read the comments on {repo.FullName}'s pull request #{number.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            await foreach (var c in ListAsync(conn, $"repos/{Escape(repo)}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments", doing, ct, maxPages: 3))
                if (Str(c, "body") is { } body && body.StartsWith(marker, StringComparison.Ordinal) && Long(c, "id") is long id) return id;
        }
        catch (GiteaApiException ex)
        {
            throw AsWrite(ex, conn, GitHubFeature.Comments, doing);
        }
        return null;
    }

    /// <returns>The new comment's ID.</returns>
    public async Task<long> CreateCommentAsync(Connection conn, GiteaRepoRef repo, int number, string body, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Post, $"repos/{Escape(repo)}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments",
            new Dictionary<string, object> { ["body"] = body }, ct, write: true);
        await EnsureWriteAsync(response, conn, GitHubFeature.Comments, $"comment on {repo.FullName}'s pull request #{number.ToString(CultureInfo.InvariantCulture)}", ct);
        return ReadLong(await response.Content.ReadAsStringAsync(ct), "id") ?? throw new GiteaWriteException($"{conn.Name} didn't say which comment it made.");
    }

    /// <returns>False when the comment isn't there any more (someone deleted it), so a new one is made.</returns>
    public async Task<bool> UpdateCommentAsync(Connection conn, GiteaRepoRef repo, long id, string body, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Patch, $"repos/{Escape(repo)}/issues/comments/{id.ToString(CultureInfo.InvariantCulture)}",
            new Dictionary<string, object> { ["body"] = body }, ct, write: true);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return false;
        await EnsureWriteAsync(response, conn, GitHubFeature.Comments, $"update its comment on {repo.FullName}", ct);
        return true;
    }

    // ---- The webhook ----

    public async Task<List<RepoHook>> ListHooksAsync(Connection conn, GiteaRepoRef repo, CancellationToken ct = default)
    {
        var doing = $"read {repo.FullName}'s webhooks";
        var all = new List<RepoHook>();
        try
        {
            await foreach (var h in ListAsync(conn, $"repos/{Escape(repo)}/hooks", doing, ct, maxPages: 3))
            {
                if (Long(h, "id") is not long id) continue;
                var url = Obj(h, "config") is { } config ? Str(config, "url") : null;
                var events = h.TryGetProperty("events", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
                all.Add(new RepoHook(id, url, Bool(h, "active"), events));
            }
        }
        catch (GiteaApiException ex)
        {
            throw AsWrite(ex, conn, GitHubFeature.Webhooks, doing);
        }
        return all;
    }

    /// <summary>
    /// Adds Gitberth's webhook (push and pull request events, JSON, its secret, every branch), or sets an existing one
    /// (<paramref name="existingId"/>) to the same.
    /// </summary>
    public async Task<long?> SaveHookAsync(Connection conn, GiteaRepoRef repo, long? existingId, string url, string secret, CancellationToken ct = default)
    {
        var config = new Dictionary<string, object> { ["url"] = url, ["content_type"] = "json", ["secret"] = secret };
        var body = new Dictionary<string, object> { ["config"] = config, ["events"] = HookEvents, ["active"] = true, ["branch_filter"] = "*" };
        HttpResponseMessage response;
        if (existingId is long id)
        {
            response = await SendAsync(conn, HttpMethod.Patch, $"repos/{Escape(repo)}/hooks/{id.ToString(CultureInfo.InvariantCulture)}", body, ct, write: true);
        }
        else
        {
            body["type"] = "gitea";
            response = await SendAsync(conn, HttpMethod.Post, $"repos/{Escape(repo)}/hooks", body, ct, write: true);
        }
        using (response)
        {
            await EnsureWriteAsync(response, conn, GitHubFeature.Webhooks, $"add a webhook to {repo.FullName}", ct);
            return existingId ?? ReadLong(await response.Content.ReadAsStringAsync(ct), "id");
        }
    }

    /// <summary>Removes a webhook (a second copy of Gitberth's own); one that's gone already counts as removed.</summary>
    public async Task DeleteHookAsync(Connection conn, GiteaRepoRef repo, long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Delete, $"repos/{Escape(repo)}/hooks/{id.ToString(CultureInfo.InvariantCulture)}", null, ct, write: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        await EnsureWriteAsync(response, conn, GitHubFeature.Webhooks, $"remove a second copy of its webhook from {repo.FullName}", ct);
    }

    // ---- The repo's Actions variables, and its secrets' names ----

    /// <summary>The most variables read from one repo (Forgejo and Gitea hold far fewer in practice).</summary>
    internal const int MaxVariables = 200;

    /// <summary>
    /// The repo's Actions variables, with their values. Forgejo lists them without their values, so each one listed without
    /// a value is read on its own: neither Forgejo nor Gitea keeps a variable without one. Only the repo's owner may read them.
    /// </summary>
    /// <exception cref="GiteaApiException">The instance couldn't be reached, or said no.</exception>
    public async Task<List<RepoVariable>> ListVariablesAsync(Connection conn, GiteaRepoRef repo, CancellationToken ct = default)
    {
        var doing = $"read {repo.FullName}'s Actions variables";
        var listed = new List<(string Name, string Data)>();
        await foreach (var v in ListAsync(conn, $"repos/{Escape(repo)}/actions/variables", doing, ct, maxPages: MaxVariables / 50))
            if (Str(v, "name") is { Length: > 0 } name) listed.Add((name, Str(v, "data") ?? ""));
        var all = new List<RepoVariable>();
        foreach (var (name, data) in listed)
        {
            var value = data;
            if (value.Length == 0)
            {
                using var response = await SendAsync(conn, HttpMethod.Get, $"repos/{Escape(repo)}/actions/variables/{Uri.EscapeDataString(name)}", null, ct);
                // Deleted since it was listed.
                if (response.StatusCode == HttpStatusCode.NotFound) continue;
                await EnsureReadAsync(response, conn, doing, ct);
                value = ReadString(await response.Content.ReadAsStringAsync(ct), "data") ?? "";
            }
            all.Add(new RepoVariable(name, value));
        }
        return all;
    }

    /// <summary>The names of the repo's Actions secrets: no one can read their values, Gitberth included. Empty when the instance can't say.</summary>
    public async Task<List<string>> ListSecretNamesAsync(Connection conn, GiteaRepoRef repo, CancellationToken ct = default)
    {
        var names = new List<string>();
        try
        {
            await foreach (var s in ListAsync(conn, $"repos/{Escape(repo)}/actions/secrets", $"list {repo.FullName}'s Actions secrets", ct, maxPages: 2))
                if (Str(s, "name") is { Length: > 0 } name) names.Add(name);
        }
        catch (GiteaApiException)
        {
            // An older instance, or a token that can't see them: nothing to say about them then.
        }
        return names;
    }

    /// <summary>
    /// Saves an Actions variable: changes the one of that name, or makes it. Forgejo and Gitea keep the name in capitals, and
    /// refuse an empty value.
    /// </summary>
    /// <exception cref="GiteaApiException">The instance refused it, or couldn't be reached.</exception>
    public async Task SetVariableAsync(Connection conn, GiteaRepoRef repo, string name, string value, CancellationToken ct = default)
    {
        var doing = $"save the variable {name} to {repo.FullName}";
        var path = $"repos/{Escape(repo)}/actions/variables/{Uri.EscapeDataString(name)}";
        using (var changed = await SendAsync(conn, HttpMethod.Put, path, new Dictionary<string, object> { ["name"] = name, ["value"] = value }, ct))
        {
            if (changed.IsSuccessStatusCode) return;
            if (changed.StatusCode != HttpStatusCode.NotFound) throw await VariableWriteAsync(changed, conn, doing, ct);
        }
        using var made = await SendAsync(conn, HttpMethod.Post, path, new Dictionary<string, object> { ["value"] = value }, ct);
        if (!made.IsSuccessStatusCode) throw await VariableWriteAsync(made, conn, doing, ct);
    }

    /// <summary>Deletes an Actions variable; one that's gone already counts as deleted.</summary>
    /// <exception cref="GiteaApiException">The instance refused it, or couldn't be reached.</exception>
    public async Task DeleteVariableAsync(Connection conn, GiteaRepoRef repo, string name, CancellationToken ct = default)
    {
        using var response = await SendAsync(conn, HttpMethod.Delete, $"repos/{Escape(repo)}/actions/variables/{Uri.EscapeDataString(name)}", null, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
        throw await VariableWriteAsync(response, conn, $"delete the variable {name} from {repo.FullName}", ct);
    }

    private static async Task<GiteaApiException> VariableWriteAsync(HttpResponseMessage response, Connection conn, string doing, CancellationToken ct)
    {
        var status = response.StatusCode;
        var said = await ErrorTextAsync(response, ct);
        return new GiteaApiException(status switch
        {
            HttpStatusCode.Unauthorized => $"{conn.Name} says the token is invalid, or it was deleted. Update it in Settings › Git hosts.",
            // Forgejo and Gitea let only a repo's owner (a user, or an organization's owners) at its variables.
            HttpStatusCode.Forbidden when OwnerOnly(said) => OwnerOnlyText(conn, doing),
            HttpStatusCode.Forbidden => $"The token for {conn.Name} isn't allowed to {doing}: it needs the write:repository scope.",
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest => $"{conn.Name} didn't {doing}: {said}.",
            HttpStatusCode.NotFound => $"{conn.Name} couldn't {doing}: the repository isn't there, or the token's user can't see it.",
            _ => $"{conn.Name} didn't {doing}: {said} (HTTP {(int)status}).",
        }, status);
    }

    /// <summary>What a token needs for a feature, as the messages say it.</summary>
    public static string NeedFor(GitHubFeature feature) => feature switch
    {
        GitHubFeature.Webhooks => "the write:repository scope, and admin rights on the repository",
        _ => "the write:repository scope, and write access to the repository",
    };

    // ---- Requests ----

    private static string Escape(GiteaRepoRef repo) => $"{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Repo)}";

    private async Task<HttpResponseMessage> SendAsync(Connection conn, HttpMethod method, string path, object? body, CancellationToken ct, bool write = false,
        bool absolute = false)
    {
        using var request = new HttpRequestMessage(method, absolute ? path : conn.ApiRoot + path);
        if (conn.HasToken) request.Headers.TryAddWithoutValidation("Authorization", "token " + conn.Token);
        request.Headers.UserAgent.ParseAdd("Gitberth");
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            return await httpFactory.CreateClient(ClientName).SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            var text = $"{conn.Name} couldn't be reached ({ex.Message}).";
            throw write ? new GiteaWriteException(text, retrySoon: true) : new GiteaApiException(text);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            var text = $"{conn.Name} didn't answer in time.";
            throw write ? new GiteaWriteException(text, retrySoon: true) : new GiteaApiException(text);
        }
    }

    // Every item of a list, 50 at a time, page after page while a page is full, at most maxPages of them.
    private async IAsyncEnumerable<JsonElement> ListAsync(Connection conn, string path, string doing,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, int maxPages = MaxPages)
    {
        for (var page = 1; page <= maxPages; page++)
        {
            var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            using var response = await SendAsync(conn, HttpMethod.Get, $"{path}{separator}limit=50&page={page.ToString(CultureInfo.InvariantCulture)}", null, ct);
            await EnsureReadAsync(response, conn, doing, ct);
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            }
            catch (JsonException)
            {
                throw new GiteaApiException($"{conn.Name}'s answer couldn't be read when Gitberth tried to {doing}.");
            }
            int count;
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new GiteaApiException($"{conn.Name}'s answer couldn't be read when Gitberth tried to {doing}.");
                count = doc.RootElement.GetArrayLength();
                foreach (var item in doc.RootElement.EnumerateArray()) yield return item.Clone();
            }
            if (count < 50) yield break;
        }
    }

    /// <summary>A 403's words that say only the repo's owner may (Forgejo's and Gitea's "user should be the owner of the repo").</summary>
    internal static bool OwnerOnly(string said) => said.Contains("owner", StringComparison.OrdinalIgnoreCase);

    internal static string OwnerOnlyText(Connection conn, string doing) =>
        $"{conn.Name} lets only the repository's owner {doing}, and the token's user isn't its owner. Save the owner's token in Settings › Git hosts.";

    private static async Task EnsureReadAsync(HttpResponseMessage response, Connection conn, string doing, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        var said = status == HttpStatusCode.Forbidden ? await ErrorTextAsync(response, ct) : "";
        var message = status switch
        {
            HttpStatusCode.Unauthorized => $"{conn.Name} says the token is invalid, or it was deleted. Update it in Settings › Git hosts.",
            HttpStatusCode.Forbidden when OwnerOnly(said) => OwnerOnlyText(conn, doing),
            HttpStatusCode.Forbidden => $"The token isn't allowed to {doing} on {conn.Name}: it needs the read:repository scope.",
            HttpStatusCode.NotFound => conn.HasToken
                ? $"{conn.Name} can't {doing}: the repository isn't there, or the token's user can't see it."
                : $"{conn.Name} can't {doing} without a token. If the repository is private, add a token in Settings › Git hosts.",
            _ => $"{conn.Name} answered {(int)status} when Gitberth tried to {doing}: {await ErrorTextAsync(response, ct)}",
        };
        throw new GiteaApiException(message, status);
    }

    private static async Task EnsureWriteAsync(HttpResponseMessage response, Connection conn, GitHubFeature feature, string doing, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        if (status == HttpStatusCode.TooManyRequests)
            throw new GiteaWriteException($"{conn.Name} asked Gitberth to slow down, so it couldn't {doing}. Gitberth asks again later.", rateLimited: true);
        if (status == HttpStatusCode.Unauthorized || !conn.HasToken)
            throw new GiteaWriteException($"{conn.Name} says the token is invalid, or it was deleted. Update it in Settings › Git hosts.", badToken: true);
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new GiteaWriteException(MissingPermissionText(conn, feature, doing), missingPermission: true);
        throw new GiteaWriteException($"{conn.Name} didn't let Gitberth {doing}: {await ErrorTextAsync(response, ct)} (HTTP {(int)status}).", retrySoon: (int)status >= 500);
    }

    internal static string MissingPermissionText(Connection conn, GitHubFeature feature, string doing) =>
        $"The token for {conn.Name} isn't allowed to {doing}. It needs {NeedFor(feature)}. Gitberth stops trying on this repository for an hour, or until the token is saved again.";

    private static GiteaWriteException AsWrite(GiteaApiException ex, Connection conn, GitHubFeature feature, string doing) => ex.Status switch
    {
        HttpStatusCode.Unauthorized => new GiteaWriteException(ex.Message, badToken: true),
        HttpStatusCode.Forbidden or HttpStatusCode.NotFound => new GiteaWriteException(MissingPermissionText(conn, feature, doing), missingPermission: true),
        _ => new GiteaWriteException(ex.Message, retrySoon: ex.Status is null || (int)ex.Status >= 500),
    };

    /// <summary>The instance's own words for an error (its message), else the reason phrase.</summary>
    internal static async Task<string> ErrorTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (ReadString(text, "message") is { Length: > 0 } message) return message;
        var line = text.Trim();
        return line.Length is > 0 and <= 300 && !line.Contains('<') && !line.Contains('\n') ? line : response.ReasonPhrase ?? "";
    }

    internal static string? ReadString(string json, string name)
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

    private static long? ReadLong(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Long(doc.RootElement, name);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Obj(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
