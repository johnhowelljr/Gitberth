using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Gitberth.Git;
using Gitberth.Services;

namespace Gitberth.Deploy;

/// <summary>A commit's checks couldn't be read: its Git host couldn't be reached, refused, or asked Gitberth to slow down.</summary>
/// <param name="wait">How long the host asked Gitberth to wait (its rate limit), when it said.</param>
/// <param name="rateLimited">The host's rate limit for the token is used up: every read fails until it's reset.</param>
public sealed class ChecksReadException(string message, TimeSpan? wait = null, bool rateLimited = false) : Exception(message)
{
    public TimeSpan? Wait { get; } = wait;
    public bool RateLimited { get; } = rateLimited;
}

/// <summary>Reads a commit's checks from its Git host.</summary>
public interface ICommitChecks
{
    /// <summary>The commit's checks on its repo's host, Gitberth's own left out.</summary>
    /// <exception cref="ChecksReadException">They couldn't be read now.</exception>
    Task<IReadOnlyList<CommitCheck>> ReadAsync(string owner, string repo, string sha, CancellationToken ct);
}

/// <summary>Each host's answer as checks: pure, so each host's words are tested on their own.</summary>
public static class HostChecks
{
    /// <summary>
    /// GitHub's check runs (GET /repos/…/commits/:ref/check-runs, the latest run of each): queued, in progress, waiting or
    /// requested is pending; completed is passed when its conclusion is success, neutral or skipped, failed otherwise
    /// (failure, cancelled, timed out, action required, stale…).
    /// </summary>
    public static IEnumerable<CommitCheck> GitHubRuns(JsonElement root)
    {
        if (!root.TryGetProperty("check_runs", out var runs) || runs.ValueKind != JsonValueKind.Array) yield break;
        foreach (var run in runs.EnumerateArray())
        {
            if (Str(run, "name") is not { Length: > 0 } name) continue;
            var status = Str(run, "status") ?? "queued";
            if (status != "completed")
            {
                yield return new CommitCheck(name, CheckState.Pending, Words(status));
                continue;
            }
            var conclusion = Str(run, "conclusion") ?? "unknown";
            yield return new CommitCheck(name, conclusion is "success" or "neutral" or "skipped" ? CheckState.Passed : CheckState.Failed, Words(conclusion));
        }
    }

    /// <summary>GitHub's commit statuses, the latest of each context (GET /repos/…/commits/:ref/status): success passed, pending pending, failure or error failed.</summary>
    public static IEnumerable<CommitCheck> GitHubStatuses(JsonElement root)
    {
        if (!root.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array) yield break;
        foreach (var s in statuses.EnumerateArray())
            if (Str(s, "context") is { Length: > 0 } context && !ChecksWords.Ours(context))
                yield return Status(context, Str(s, "state") ?? "pending");
    }

    /// <summary>
    /// A GitLab commit's statuses (GET …/repository/commits/:sha/statuses): its pipelines' jobs and what others posted on
    /// it, the newest of each name. created, waiting for a resource, preparing, pending, running and scheduled are pending;
    /// success and skipped passed; failed and canceled failed, unless the job may fail (allow_failure); a manual job waits for
    /// someone to run it, unless it may fail, when it doesn't hold anything up.
    /// </summary>
    public static IEnumerable<CommitCheck> GitLabStatuses(IEnumerable<JsonElement> statuses)
    {
        var newest = new Dictionary<string, (long Id, CommitCheck Check)>(StringComparer.Ordinal);
        foreach (var s in statuses)
        {
            if (Str(s, "name") is not { Length: > 0 } name || ChecksWords.Ours(name)) continue;
            var id = Long(s, "id") ?? 0;
            if (newest.TryGetValue(name, out var had) && had.Id > id) continue;
            var allowed = Bool(s, "allow_failure");
            var state = Str(s, "status") ?? "pending";
            var check = state switch
            {
                "success" => new CommitCheck(name, CheckState.Passed, "success"),
                "skipped" => new CommitCheck(name, CheckState.Passed, "skipped"),
                "failed" or "canceled" when allowed => new CommitCheck(name, CheckState.Passed, $"{Words(state)}, allowed to fail"),
                "failed" => new CommitCheck(name, CheckState.Failed, "failed"),
                "canceled" => new CommitCheck(name, CheckState.Failed, "canceled"),
                "manual" when allowed => new CommitCheck(name, CheckState.Passed, "manual, not run"),
                "manual" => new CommitCheck(name, CheckState.Pending, "manual: waits for someone to run it"),
                _ => new CommitCheck(name, CheckState.Pending, Words(state)),
            };
            newest[name] = (id, check);
        }
        return newest.Values.Select(v => v.Check);
    }

    /// <summary>
    /// A GitLab commit's pipelines (GET …/pipelines?sha=), for a commit whose statuses list no job: a pipeline that failed
    /// before it had any (its .gitlab-ci.yml has an error) fails it, one that's starting holds it. A pipeline made by commit
    /// statuses alone (its source is external: Gitberth's own status makes one) isn't a check.
    /// </summary>
    public static IEnumerable<CommitCheck> GitLabPipelines(IEnumerable<JsonElement> pipelines)
    {
        foreach (var p in pipelines.Where(p => Str(p, "source") != "external").OrderByDescending(p => Long(p, "id") ?? 0).Take(1))
        {
            var state = Str(p, "status") ?? "pending";
            yield return state switch
            {
                "success" or "skipped" => new CommitCheck("pipeline", CheckState.Passed, state),
                "failed" or "canceled" => new CommitCheck("pipeline", CheckState.Failed, state),
                _ => new CommitCheck("pipeline", CheckState.Pending, Words(state)),
            };
        }
    }

    /// <summary>
    /// A Forgejo or Gitea commit's statuses, the latest of each context (GET …/commits/:ref/status): success, skipped and
    /// warning passed; pending pending; failure and error failed.
    /// </summary>
    public static IEnumerable<CommitCheck> GiteaStatuses(IEnumerable<JsonElement> statuses)
    {
        foreach (var s in statuses)
            if (Str(s, "context") is { Length: > 0 } context && !ChecksWords.Ours(context))
                yield return Status(context, Str(s, "status") ?? Str(s, "state") ?? "pending");
    }

    /// <summary>Bitbucket's build statuses (GET …/commit/:sha/statuses): SUCCESSFUL passed, INPROGRESS pending, FAILED and STOPPED failed.</summary>
    public static IEnumerable<CommitCheck> BitbucketStatuses(IEnumerable<JsonElement> statuses)
    {
        foreach (var s in statuses)
        {
            var key = Str(s, "key");
            var name = Str(s, "name") is { Length: > 0 } n ? n : key;
            if (name is not { Length: > 0 } || ChecksWords.Ours(name) || ChecksWords.Ours(key)) continue;
            var state = Str(s, "state") ?? "INPROGRESS";
            yield return state switch
            {
                "SUCCESSFUL" => new CommitCheck(name, CheckState.Passed, "successful", key),
                "FAILED" => new CommitCheck(name, CheckState.Failed, "failed", key),
                "STOPPED" => new CommitCheck(name, CheckState.Failed, "stopped", key),
                _ => new CommitCheck(name, CheckState.Pending, "in progress", key),
            };
        }
    }

    // A commit status in GitHub's (and Forgejo's) states.
    private static CommitCheck Status(string context, string state) => state switch
    {
        "success" => new CommitCheck(context, CheckState.Passed, "success"),
        "skipped" => new CommitCheck(context, CheckState.Passed, "skipped"),
        "warning" => new CommitCheck(context, CheckState.Passed, "warning"),
        "failure" or "error" => new CommitCheck(context, CheckState.Failed, state),
        _ => new CommitCheck(context, CheckState.Pending, Words(state)),
    };

    // A host's word as a sentence has it: in_progress → in progress, timed_out → timed out, waiting_for_resource → waiting for a resource.
    private static string Words(string state) => state switch
    {
        "waiting_for_resource" => "waiting for a resource",
        _ => state.Replace('_', ' '),
    };

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>
/// Reads a commit's checks with the app's Git credentials, as Gitberth already keeps them: GitHub's check runs and commit
/// statuses with Settings' GitHub token (a public repo's without one, within GitHub's limit for calls without a token), a
/// GitLab project's jobs and statuses (and its pipelines, when no job is listed) with Settings › GitLab's token, a Forgejo or
/// Gitea repo's commit statuses and a Bitbucket repo's build statuses with Settings › Git hosts'. A plain Git server has no
/// API, so it has no checks to read.
/// </summary>
public sealed class CommitChecks(
    IHttpClientFactory httpFactory,
    SettingsService settings,
    GitLabApi? gitLab = null,
    GiteaApi? gitea = null,
    BitbucketApi? bitbucket = null) : ICommitChecks
{
    private const string GitHubRoot = "https://api.github.com/";

    /// <summary>How many pages of 100 GitHub's lists are read at most.</summary>
    internal const int MaxPages = 5;

    /// <summary>The fine-grained token permissions a GitHub repo's checks need, as GitHub's token page names them.</summary>
    public const string GitHubPermissions = "Checks: Read-only and Commit statuses: Read-only";

    public async Task<IReadOnlyList<CommitCheck>> ReadAsync(string owner, string repo, string sha, CancellationToken ct)
    {
        try
        {
            return RepoRef.Of(owner, repo) switch
            {
                GitLabRepoRef project when gitLab is not null => await GitLabAsync(project, sha, ct),
                GiteaRepoRef giteaRepo when gitea is not null => await GiteaAsync(giteaRepo, sha, ct),
                BitbucketRepoRef bitbucketRepo when bitbucket is not null => await BitbucketAsync(bitbucketRepo, sha, ct),
                GitHubRepoRef => await GitHubAsync(owner, repo, sha, ct),
                PlainGitRepoRef => throw new ChecksReadException("A plain Git server has no API Gitberth can read a commit's checks from."),
                _ => throw new ChecksReadException("Gitberth can't read checks from this repository's host."),
            };
        }
        catch (GitLabApiException ex)
        {
            throw new ChecksReadException(ex.Message, ex.RetryAfter, ex.RateLimited);
        }
        catch (GiteaApiException ex)
        {
            throw new ChecksReadException(ex.Message, rateLimited: ex.Status == HttpStatusCode.TooManyRequests);
        }
        catch (BitbucketApiException ex)
        {
            throw new ChecksReadException(ex.Message, rateLimited: ex.Status == HttpStatusCode.TooManyRequests);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new ChecksReadException($"The host's answer about the commit's checks couldn't be read ({ex.Message}).");
        }
    }

    // ---- GitHub ----

    private async Task<IReadOnlyList<CommitCheck>> GitHubAsync(string owner, string repo, string sha, CancellationToken ct)
    {
        var token = await settings.GetSecretAsync(SettingKeys.GitHubToken, ct);
        var path = $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(sha)}";
        var checks = new List<CommitCheck>();
        await GitHubPagesAsync(token, $"{path}/check-runs?per_page=100", owner, repo, root => checks.AddRange(HostChecks.GitHubRuns(root)), ct);
        await GitHubPagesAsync(token, $"{path}/status?per_page=100", owner, repo, root => checks.AddRange(HostChecks.GitHubStatuses(root)), ct);
        return checks;
    }

    // Every page of a GitHub list, each handed to read: its Link header's next, on GitHub's API only, at most MaxPages of them.
    private async Task GitHubPagesAsync(string? token, string path, string owner, string repo, Action<JsonElement> read, CancellationToken ct)
    {
        string? url = GitHubRoot + path;
        for (var page = 0; page < MaxPages && url is not null; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Gitberth");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            HttpResponseMessage response;
            try
            {
                response = await httpFactory.CreateClient("github").SendAsync(request, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new ChecksReadException($"api.github.com couldn't be reached ({ex.Message}).");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ChecksReadException("api.github.com didn't answer in time.");
            }
            using (response)
            {
                await EnsureGitHubAsync(response, token is not null, owner, repo, ct);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                read(doc.RootElement);
                url = NextLink(response);
            }
        }
    }

    // A refusal in plain words: the rate limit (with when it's reset), the token, the permissions the checks need.
    private static async Task EnsureGitHubAsync(HttpResponseMessage response, bool hasToken, string owner, string repo, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        if (status == HttpStatusCode.TooManyRequests || (status == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null || (response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0"))))
        {
            var wait = WaitOf(response, DateTimeOffset.UtcNow);
            throw new ChecksReadException(hasToken
                ? "GitHub's API rate limit for this token is used up for the moment."
                : "GitHub's API rate limit for calls without a token (60 an hour) is used up for the moment: save a GitHub token in Settings for a higher one.",
                wait, rateLimited: true);
        }
        throw new ChecksReadException(status switch
        {
            HttpStatusCode.Unauthorized => "GitHub says the token is invalid or expired. Update it in Settings.",
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound when hasToken =>
                $"GitHub didn't show {owner}/{repo}'s checks to the token. A fine-grained token needs {GitHubPermissions} on the repo; a classic one the repo scope.",
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound => $"GitHub didn't show {owner}/{repo}'s checks without a token: save one in Settings for a private repo.",
            _ => $"GitHub answered {(int)status} when Gitberth read the commit's checks: {await MessageAsync(response, ct)}",
        });
    }

    /// <summary>How long GitHub asks to wait: Retry-After, else until x-ratelimit-reset (a Unix time); null when it says neither.</summary>
    internal static TimeSpan? WaitOf(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        if (response.Headers.TryGetValues("x-ratelimit-reset", out var reset)
            && long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var unix))
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(unix);
            return at > now ? at - now : TimeSpan.Zero;
        }
        return null;
    }

    // Link: <https://api.github.com/…&page=2>; rel="next"
    internal static string? NextLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values)) return null;
        foreach (var part in string.Join(',', values).Split(','))
        {
            var bits = part.Split(';');
            if (bits.Length < 2 || !bits.Skip(1).Any(b => b.Trim() == "rel=\"next\"")) continue;
            var url = bits[0].Trim().TrimStart('<').TrimEnd('>');
            return url.StartsWith(GitHubRoot, StringComparison.Ordinal) ? url : null;
        }
        return null;
    }

    private static async Task<string> MessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return response.ReasonPhrase ?? "";
        }
    }

    // ---- GitLab, Forgejo and Gitea, Bitbucket ----

    private async Task<IReadOnlyList<CommitCheck>> GitLabAsync(GitLabRepoRef project, string sha, CancellationToken ct)
    {
        var conn = await gitLab!.ConnectionAsync(ct);
        var jobs = HostChecks.GitLabStatuses(await gitLab.CommitStatusesAsync(conn, project, sha, ct)).ToList();
        // No job listed: a pipeline that failed before it had any, or one that's only starting.
        return jobs.Count > 0 ? jobs : HostChecks.GitLabPipelines(await gitLab.CommitPipelinesAsync(conn, project, sha, ct)).ToList();
    }

    private async Task<IReadOnlyList<CommitCheck>> GiteaAsync(GiteaRepoRef repo, string sha, CancellationToken ct)
    {
        var conn = await gitea!.ConnectionAsync(repo, ct);
        return HostChecks.GiteaStatuses(await gitea.CommitStatusesAsync(conn, repo, sha, ct)).ToList();
    }

    private async Task<IReadOnlyList<CommitCheck>> BitbucketAsync(BitbucketRepoRef repo, string sha, CancellationToken ct)
    {
        var conn = await bitbucket!.ConnectionAsync(ct);
        return HostChecks.BitbucketStatuses(await bitbucket.CommitStatusesAsync(conn, repo, sha, ct)).ToList();
    }
}
