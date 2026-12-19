using System.Net;
using Gitberth.Audit;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// GitHub's and GitLab's tokens saved as Settings saves them (GitTokens), for Settings › GitHub access and Move in's review
/// alike: asked about first (one the host refuses isn't saved, and the audit log says so), kept encrypted, and in the audit
/// log by who they sign in as, never themselves.
/// </summary>
public sealed class GitTokensTests
{
    private const string Token = "tok-9f8e7d6c5b4a";

    [Fact]
    public async Task The_github_token_github_takes_is_saved_encrypted_with_who_it_is_and_one_it_refuses_isnt()
    {
        await using var page = new PageRig();
        var tokens = page.Services.GetRequiredService<GitTokens>();
        page.Http.Answer = request =>
        {
            if (request.RequestUri!.AbsoluteUri != "https://api.github.com/user" || request.Headers.Authorization?.Parameter != Token)
                return FakeHttp.Json("""{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
            var answer = FakeHttp.Json("""{"login":"octocat"}""");
            answer.Headers.Add("github-authentication-token-expiration", "2027-03-01 00:00:00 UTC");
            return answer;
        };

        Assert.Equal(new TokenSave(false, "GitHub says this token is invalid or expired."), await tokens.SaveGitHubAsync("tok-wrong"));
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));
        var refused = Assert.Single(page.Audit.Entries);
        Assert.Equal(("settings.github.token.saved", "Didn't save the GitHub token: GitHub refused it.", AuditOutcome.Failed, "GitHub token"),
            (refused.Action, refused.Summary, refused.Outcome, refused.Target));

        Assert.Equal(new TokenSave(true, "Token saved for octocat"), await tokens.SaveGitHubAsync($" {Token} "));
        Assert.Equal(Token, await page.Rig.Settings.GetSecretAsync(SettingKeys.GitHubToken));
        Assert.NotEqual(Token, await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));
        Assert.Equal("octocat", await page.Rig.Settings.GetAsync(SettingKeys.GitHubLogin));
        Assert.StartsWith("2027-03-01", await page.Rig.Settings.GetAsync(SettingKeys.GitHubTokenExpires), StringComparison.Ordinal);
        var saved = page.Audit.Entries[^1];
        Assert.Equal(("Saved the GitHub token for octocat.", "GitHub token", AuditOutcome.Succeeded), (saved.Summary, saved.Target, saved.Outcome));
        Assert.Equal([("Signs in as", (string?)null, (string?)"octocat"), ("Expires", null, "2027-03-01")], saved.Changes.Select(c => (c.Field, c.From, c.To)));

        // Saved again: it takes the place of the one before.
        await tokens.SaveGitHubAsync(Token);
        Assert.Equal("Replaced the GitHub token for octocat.", page.Audit.Entries[^1].Summary);
        Assert.Equal(("octocat", "octocat"), (page.Audit.Entries[^1].Changes[0].From, page.Audit.Entries[^1].Changes[0].To));
        Assert.DoesNotContain(page.Audit.Entries, e => $"{e.Summary} {string.Join(' ', e.Changes.Select(c => $"{c.From} {c.To}"))}".Contains("tok-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gitlabs_token_is_saved_as_settings_gitlab_saves_it_at_gitlabs_address_as_it_is()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.GitLabUrl, "https://git.example.com");
        page.Http.Answer = request => request.RequestUri!.AbsoluteUri switch
        {
            "https://git.example.com/api/v4/user" => FakeHttp.Json("""{"username":"jdoe"}"""),
            "https://git.example.com/api/v4/personal_access_tokens/self" => FakeHttp.Json("""{"scopes":["read_api","read_repository"],"expires_at":"2027-06-01"}"""),
            _ => FakeHttp.Json("{}", HttpStatusCode.NotFound),
        };

        Assert.Equal(new TokenSave(true, "Token saved for jdoe"), await page.Services.GetRequiredService<GitTokens>().SaveGitLabAsync(Token));
        Assert.Equal(Token, await page.Rig.Settings.GetSecretAsync(SettingKeys.GitLabToken));
        Assert.Equal(("https://git.example.com", "jdoe", "read_api,read_repository"),
            (await page.Rig.Settings.GetAsync(SettingKeys.GitLabUrl), await page.Rig.Settings.GetAsync(SettingKeys.GitLabLogin), await page.Rig.Settings.GetAsync(SettingKeys.GitLabScopes)));
        var saved = Assert.Single(page.Audit.Entries);
        Assert.Equal(("settings.gitlab.token.saved", "Saved the GitLab token for jdoe."), (saved.Action, saved.Summary));
    }
}
