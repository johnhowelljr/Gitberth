using System.Globalization;
using Gitberth.Components.Shared;
using Gitberth.Credentials;
using Gitberth.Deploy;

namespace Gitberth.Services;

/// <summary>What saving GitHub's or GitLab's token did: saved or not, and what to say.</summary>
/// <param name="Warned">Saved, with something worth saying about it (the host couldn't say who it is, a scope it lacks).</param>
public sealed record TokenSave(bool Ok, string Message, bool Warned = false);

/// <summary>
/// Saves the GitHub token (Settings › GitHub access) and Gitberth's GitLab's (Settings › GitLab) as Settings saves them,
/// for Settings and for Move in's review alike: the host asked about it first (one it refuses isn't saved, and the audit
/// log says so), kept encrypted, the audit log told who it signs in as (never the token), then everything that uses it
/// told: the token watch reads it again, every repo is looked at, and what the old token was refused is tried again.
/// </summary>
public sealed class GitTokens(SettingsService settings, GitHubApi github, GitLabApi gitLab, GitLabSettings gitLabSettings, CredentialWatch credentials,
    WatchState watch, GitHubIntegrationState gitHubState, WebhookKeeper webhooks, Audit.AuditLog? audit = null)
{
    /// <summary>Settings › GitHub access's Save token: the token GitHub takes, in place of any saved before.</summary>
    public async Task<TokenSave> SaveGitHubAsync(string token, CancellationToken ct = default)
    {
        token = token.Trim();
        var check = await github.CheckTokenAsync(token, ct);
        if (!check.Valid)
        {
            audit?.Record(new Audit.AuditEntry("settings.github.token.saved", "Didn't save the GitHub token: GitHub refused it.")
            {
                Target = "GitHub token", Outcome = Audit.AuditOutcome.Failed,
            });
            return new TokenSave(false, check.Warning ?? "GitHub rejected the token.");
        }
        var replaced = await settings.GetAsync(SettingKeys.GitHubToken, ct) is not null;
        var login = await settings.GetAsync(SettingKeys.GitHubLogin, ct);
        await settings.SetSecretAsync(SettingKeys.GitHubToken, token, ct);
        await settings.SetAsync(SettingKeys.GitHubLogin, check.Login, ct);
        await settings.SetAsync(SettingKeys.GitHubTokenExpires, check.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture), ct);
        // Who it signs in as, never the token itself.
        audit?.Record(new Audit.AuditEntry("settings.github.token.saved",
            $"{(replaced ? "Replaced" : "Saved")} the GitHub token{(check.Login is null ? "" : $" for {check.Login}")}.")
        {
            Target = "GitHub token",
            Changes = [new("Signs in as", replaced ? login : null, check.Login ?? "unknown"),
                .. check.ExpiresAt is { } until ? new[] { new Audit.AuditChange("Expires", null, until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) } : []],
        });
        // A new token: a refusal of the old one goes at once, and the thresholds it's past count as told (its date is saved).
        await credentials.SavedAsync(CredentialWatch.GitHubKey, ct: ct);
        watch.CheckNow();
        // A new token may have the permissions the old one lacked: everything is tried again.
        gitHubState.Clear();
        webhooks.Poke();
        return new TokenSave(true, check.Warning ?? $"Token saved{(check.Login is null ? "" : $" for {check.Login}")}", check.Warning is not null);
    }

    /// <summary>Gitberth's GitLab's address (gitlab.com, or the one in Settings › GitLab).</summary>
    public Task<string> GitLabInstanceAsync(CancellationToken ct = default) => gitLab.InstanceAsync(ct);

    /// <summary>
    /// Settings › GitLab's Save with a new token, at Gitberth's GitLab as it is (its address doesn't change): the token GitLab
    /// takes, in place of any saved before, then what Settings › GitLab does after it (GitLabSection.SaveAsync).
    /// </summary>
    public async Task<TokenSave> SaveGitLabAsync(string token, CancellationToken ct = default)
    {
        var saved = await gitLabSettings.SaveAsync(await gitLab.InstanceAsync(ct), token, ct);
        if (!saved.Ok) return new TokenSave(false, saved.Message);
        // The token watch reads it again at once, with what the save's own check said of it; every GitLab project's hook is
        // set up again, and every project looked at.
        await credentials.SavedAsync(CredentialWatch.GitLabKey, GitLabSection.Took(saved), ct);
        webhooks.Poke();
        watch.CheckNow();
        return saved.Check?.Warning is { } warning ? new TokenSave(true, warning, Warned: true)
            : new TokenSave(true, saved.Check?.Username is { } user ? $"Token saved for {user}" : saved.Message.TrimEnd('.'));
    }
}
