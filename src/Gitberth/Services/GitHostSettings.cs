using System.Collections.Concurrent;
using Gitberth.Git;

namespace Gitberth.Services;

/// <summary>What a save or a Test of a Git host did, in a sentence.</summary>
/// <param name="Ok">It was saved (or Test found it working); false when nothing changed, and <paramref name="Message"/> says why.</param>
/// <param name="Warning">What Test couldn't find out, or what to do next.</param>
public sealed record GitHostSave(bool Ok, string Message, GitHostRecord? Host = null, string? Warning = null);

/// <summary>
/// What each Git host refused while Gitberth reported deploys and kept its webhooks, by host (the keeper's and the reporter's
/// state, as Settings › Git hosts shows it), like GitHub's and GitLab's.
/// </summary>
public sealed class GitHostStates
{
    private readonly ConcurrentDictionary<string, GitHubIntegrationState> _states = new(StringComparer.Ordinal);

    /// <summary>Raised when any host's state changes, so an open Settings page shows it.</summary>
    public event Action? Changed;

    public GitHubIntegrationState For(string hostId) => _states.GetOrAdd(hostId, _ =>
    {
        var state = new GitHubIntegrationState();
        state.Changed += () => Changed?.Invoke();
        return state;
    });

    public void Forget(string hostId) => _states.TryRemove(hostId, out _);
}

/// <summary>
/// Settings › Git hosts: Forgejo and Gitea instances (address and token), Bitbucket (user name and API token or app
/// password), and plain Git servers (by host name: a user name and password or token for https, and an SSH key pair
/// Gitberth makes, with the server's host key pinned on first use). Each secret is checked before it's kept, kept
/// encrypted, never shown again, and every change is in the audit log without it.
/// </summary>
public sealed class GitHostSettings(GitHostStore store, GiteaApi gitea, BitbucketApi bitbucket, GitHostStates states, GitClient git, Audit.AuditLog? audit = null)
{
    /// <summary>
    /// Adds a Forgejo or Gitea instance, or changes one (<paramref name="id"/>): its address and, when given, a new token.
    /// The instance is asked what it is first, and a token it refuses isn't saved.
    /// </summary>
    public async Task<GitHostSave> SaveGiteaAsync(string? id, string? address, string? token, CancellationToken ct = default)
    {
        if (GitHostRecord.NormalizeAddress(address, out var problem) is not { } instance) return new GitHostSave(false, problem ?? "That isn't an address.");
        var all = await store.ListAsync(ct);
        var before = id is null ? null : all.FirstOrDefault(h => h.Id == id);
        if (all.FirstOrDefault(h => h.Kind == GitHostKind.Gitea && h.Id != id && string.Equals(h.Address, instance, StringComparison.OrdinalIgnoreCase)) is { } other)
            return new GitHostSave(false, $"{other.Title} is in the list already.");
        var secret = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        // A saved token only ever goes to the address it was saved for, so a mistyped new address never gets it.
        if (secret is null && before is { HasSecret: true } && !string.Equals(before.Address, instance, StringComparison.OrdinalIgnoreCase))
            return new GitHostSave(false, "The address changed, so enter the token again: Gitberth never sends the saved one to another address.");
        var check = await gitea.CheckAsync(instance, secret ?? (before is { HasSecret: true } ? await store.SecretAsync(before.Id, ct) : null), ct);
        if (!check.Reached) return new GitHostSave(false, check.Warning ?? $"{GitHostRecord.AuthorityOf(instance)} didn't answer like Forgejo or Gitea.");
        if (secret is not null && check.Valid == false)
        {
            Record("settings.githosts.saved", $"Didn't save the token for {check.Flavor} at {GitHostRecord.AuthorityOf(instance)}: it refused it.", instance, failed: true);
            return new GitHostSave(false, check.Warning ?? $"{check.Flavor} refused the token.");
        }
        var host = (before ?? new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Gitea, AddedAt = DateTimeOffset.UtcNow }) with
        {
            Address = instance, Flavor = check.Flavor, Version = check.Version, Login = check.Valid == true ? check.Login ?? before?.Login : before?.Login,
            CheckedAt = check.Valid is not null ? DateTimeOffset.UtcNow : before?.CheckedAt,
        };
        var saved = await store.SaveAsync(host, secret, ct: ct);
        states.Forget(saved.Id);
        Record("settings.githosts.saved", before is null
            ? $"Added {saved.Title}{(secret is null ? "" : $", with a token{(saved.Login is null ? "" : $" for {saved.Login}")}")}."
            : $"Changed {saved.Title}{(secret is null ? "" : ": a new token")}.", saved.Title,
            changes: [.. before is not null && before.Address != saved.Address ? new[] { new Audit.AuditChange("Address", before.Address, saved.Address) } : [],
                .. secret is not null ? new[] { new Audit.AuditChange("Token", before is { HasSecret: true } ? "(saved)" : null, "(saved)") } : []]);
        var warning = check.Warning ?? (secret is null && !saved.HasSecret
            ? "Without a token, Gitberth clones public repositories only, and can't add webhooks, statuses or comments: it checks for new commits instead." : null);
        return new GitHostSave(true, $"Saved: {saved.Title} ({check.Flavor} {saved.ShortVersion}).", saved, warning);
    }

    /// <summary>Adds Bitbucket, or changes its user name and, when given, its secret, once Bitbucket took them.</summary>
    public async Task<GitHostSave> SaveBitbucketAsync(string? id, string? username, string? secret, CancellationToken ct = default)
    {
        var user = username?.Trim() ?? "";
        if (user.Length == 0) return new GitHostSave(false, "Give the user name (for an app password) or your Atlassian account's email (for an API token).");
        var all = await store.ListAsync(ct);
        var before = all.FirstOrDefault(h => h.Kind == GitHostKind.Bitbucket && (id is null || h.Id == id));
        var newSecret = string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
        var using_ = newSecret ?? (before is { HasSecret: true } ? await store.SecretAsync(before.Id, ct) : null);
        if (using_ is null) return new GitHostSave(false, "Give an API token or an app password.");
        var check = await bitbucket.CheckAsync(user, using_, ct);
        if (check.Valid == false)
        {
            Record("settings.githosts.saved", "Didn't save the Bitbucket token: Bitbucket refused it.", "Bitbucket", failed: true);
            return new GitHostSave(false, check.Warning ?? "Bitbucket refused the user name and token.");
        }
        var host = (before ?? new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Bitbucket, AddedAt = DateTimeOffset.UtcNow }) with
        {
            Address = BitbucketRepoRef.WebRoot, Username = user, Login = check.Login ?? before?.Login, CheckedAt = check.Valid is not null ? DateTimeOffset.UtcNow : before?.CheckedAt,
        };
        var saved = await store.SaveAsync(host, newSecret, ct: ct);
        states.Forget(saved.Id);
        Record("settings.githosts.saved", before is null ? $"Added Bitbucket, for {user}." : $"Changed Bitbucket's sign-in{(newSecret is null ? "" : ": a new token")}.", "Bitbucket",
            changes: [.. before?.Username != user ? new[] { new Audit.AuditChange("User name", before?.Username, user) } : [],
                .. newSecret is not null ? new[] { new Audit.AuditChange("Token", before is { HasSecret: true } ? "(saved)" : null, "(saved)") } : []]);
        return new GitHostSave(true, check.Login is { } who ? $"Saved: Bitbucket took the token, which is {who}'s." : "Saved.", saved, check.Warning);
    }

    /// <summary>
    /// Adds a plain Git server's credentials, or changes them: its host name, and for https a user name and, when given, a
    /// password or token. There's no API to check them with: Test does, with one of its repositories.
    /// </summary>
    public async Task<GitHostSave> SavePlainAsync(string? id, string? hostName, string? username, string? password, bool forgetPassword = false, CancellationToken ct = default)
    {
        if (GitHostRecord.NormalizeHostName(hostName, out var problem) is not { } name) return new GitHostSave(false, problem ?? "That isn't a host name.");
        if (name is "github.com" or "www.github.com" or "bitbucket.org" or "www.bitbucket.org")
            return new GitHostSave(false, name.Contains("github") ? "github.com's token is in Settings › GitHub access." : "Add Bitbucket as Bitbucket, above.");
        var all = await store.ListAsync(ct);
        if (all.Any(h => h.Kind == GitHostKind.Gitea && string.Equals(new Uri(h.Address).Host, name, StringComparison.OrdinalIgnoreCase)))
            return new GitHostSave(false, $"{name} is a Forgejo or Gitea instance in the list: its token signs in already.");
        var before = id is null ? null : all.FirstOrDefault(h => h.Id == id);
        if (all.FirstOrDefault(h => h.Kind == GitHostKind.Plain && h.Id != id && string.Equals(h.Address, name, StringComparison.OrdinalIgnoreCase)) is { } other)
            return new GitHostSave(false, $"{other.Address} is in the list already.");
        var user = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        var secret = string.IsNullOrWhiteSpace(password) ? null : password;
        var moved = before is not null && !string.Equals(before.Address, name, StringComparison.OrdinalIgnoreCase);
        // A saved password only ever goes to the server it was saved for, so a mistyped new name never gets it.
        if (moved && secret is null && !forgetPassword && before is { HasSecret: true })
            return new GitHostSave(false, "The server changed, so enter the password again, or forget it: Gitberth never sends the saved one to another server.");
        var host = (before ?? new GitHostRecord { Id = GitHostStore.NewId(), Kind = GitHostKind.Plain, AddedAt = DateTimeOffset.UtcNow }) with { Address = name, Username = user };
        // Another server name: the keys pinned for the old one aren't this one's.
        if (moved) host = host with { HostKeys = [] };
        var saved = await store.SaveAsync(host, secret, forgetSecret: forgetPassword, ct: ct);
        Record("settings.githosts.saved", before is null ? $"Added the Git server {name}." : $"Changed the Git server {name}'s sign-in.", name,
            changes: [.. before?.Username != user ? new[] { new Audit.AuditChange("User name", before?.Username, user) } : [],
                .. secret is not null ? new[] { new Audit.AuditChange("Password", before is { HasSecret: true } ? "(saved)" : null, "(saved)") } : [],
                .. forgetPassword && before is { HasSecret: true } ? new[] { new Audit.AuditChange("Password", "(saved)", null) } : []]);
        return new GitHostSave(true, "Saved.", saved);
    }

    /// <summary>
    /// Test: a Forgejo or Gitea instance and Bitbucket are asked who the token is; a plain Git server lists a repository's
    /// branches (git ls-remote) with its credentials, which pins its SSH host key the first time.
    /// </summary>
    /// <param name="repoUrl">For a plain Git server: a repository on it to try.</param>
    public async Task<GitHostSave> TestAsync(string id, string? repoUrl = null, CancellationToken ct = default)
    {
        var host = await store.GetAsync(id, ct);
        if (host is null) return new GitHostSave(false, "That Git host isn't in Settings any more.");
        switch (host.Kind)
        {
            case GitHostKind.Gitea:
            {
                var token = host.HasSecret ? await store.SecretAsync(host.Id, ct) : null;
                var check = await gitea.CheckAsync(host.Address, token, ct);
                if (!check.Reached) return new GitHostSave(false, check.Warning ?? $"{host.Title} didn't answer.", host);
                var updated = await store.UpdateAsync(host.Id, h => h with
                {
                    Flavor = check.Flavor, Version = check.Version, Login = check.Valid == true ? check.Login ?? h.Login : h.Login,
                    CheckedAt = check.Valid is not null ? DateTimeOffset.UtcNow : h.CheckedAt,
                }, ct) ?? host;
                if (check.Valid == true) states.Forget(host.Id);
                return check.Valid switch
                {
                    true => new GitHostSave(true, $"{updated.Title} answers ({check.Flavor} {updated.ShortVersion}), and took the token{(check.Login is { } who ? $": it's {who}'s" : "")}.", updated, check.Warning),
                    false => new GitHostSave(false, check.Warning ?? $"{check.Flavor} refused the token.", updated),
                    _ => new GitHostSave(true, $"{updated.Title} answers ({check.Flavor} {updated.ShortVersion}).", updated, check.Warning
                        ?? "No token is saved: public repositories only, with nothing reported to it."),
                };
            }
            case GitHostKind.Bitbucket:
            {
                if (!host.HasSecret || await store.SecretAsync(host.Id, ct) is not { } secret) return new GitHostSave(false, "No token is saved for Bitbucket.", host);
                var check = await bitbucket.CheckAsync(host.Username ?? "", secret, ct);
                var updated = check.Valid is null ? host : await store.UpdateAsync(host.Id, h => h with { Login = check.Login ?? h.Login, CheckedAt = DateTimeOffset.UtcNow }, ct) ?? host;
                if (check.Valid == true) states.Forget(host.Id);
                return check.Valid switch
                {
                    true => new GitHostSave(true, $"Bitbucket took the token{(check.Login is { } who ? $": it's {who}'s" : "")}.", updated, check.Warning),
                    false => new GitHostSave(false, check.Warning ?? "Bitbucket refused the user name and token.", updated),
                    _ => new GitHostSave(false, $"Couldn't ask Bitbucket: {check.Warning ?? "it didn't answer."} Nothing changed.", updated),
                };
            }
            default:
            {
                if (string.IsNullOrWhiteSpace(repoUrl)) return new GitHostSave(false, $"Give a repository on {host.Address} to test with.", host);
                if (!PlainGitRepoRef.TryParse(repoUrl, out var repo, out var error) || repo is null) return new GitHostSave(false, error ?? "That isn't a Git URL.", host);
                if (!string.Equals(repo.Server, host.Address, StringComparison.OrdinalIgnoreCase))
                    return new GitHostSave(false, $"That repository is on {repo.Server}, not {host.Address}.", host);
                try
                {
                    var remote = await git.LsRemoteAsync(repo, ct);
                    var updated = await store.UpdateAsync(host.Id, h => h with { CheckedAt = DateTimeOffset.UtcNow }, ct) ?? host;
                    var branches = remote.Branches.Count;
                    return new GitHostSave(true, $"{host.Address} answered{(repo.Ssh ? " over ssh" : "")}: {repo.FullName} has {branches} branch{(branches == 1 ? "" : "es")}.", updated);
                }
                catch (GitException ex)
                {
                    return new GitHostSave(false, ex.Message, await store.GetAsync(host.Id, ct) ?? host);
                }
            }
        }
    }

    /// <summary>A plain Git server's SSH key pair, made (or made again: the old public key stops working) by Gitberth.</summary>
    public async Task<GitHostSave> MakeSshKeyAsync(string id, CancellationToken ct = default)
    {
        var host = await store.GetAsync(id, ct);
        if (host is not { Kind: GitHostKind.Plain }) return new GitHostSave(false, "Only a Git server's sign-in has an SSH key.");
        var again = host.SshPublicKey is not null;
        await store.MakeSshKeyAsync(id, ct);
        var saved = await store.GetAsync(id, ct);
        Record("settings.githosts.saved", again ? $"Made a new SSH key for {host.Address}: the old one stops working." : $"Made an SSH key for {host.Address}.", host.Address,
            changes: [new Audit.AuditChange("SSH key", again ? SshKeys.Fingerprint(host.SshPublicKey!) : null, saved?.SshPublicKey is { } key ? SshKeys.Fingerprint(key) : null)]);
        return new GitHostSave(true, again ? "A new SSH key is made. Add its public key where the old one was." : "SSH key made. Add its public key to your repositories as a deploy key.", saved);
    }

    /// <summary>
    /// A plain Git server's webhook key (<see cref="PlainGitHooks.Key"/>), for its URL in Settings › Git hosts: made from the
    /// host's secret, which is made the first time it's asked for. Null for a host that isn't a plain Git server's.
    /// </summary>
    public async Task<string?> PlainHookKeyAsync(string id, CancellationToken ct = default) =>
        await store.GetAsync(id, ct) is { Kind: GitHostKind.Plain } ? PlainGitHooks.Key(await store.WebhookSecretAsync(id, ct)) : null;

    /// <summary>A new webhook URL for a plain Git server: the old one stops working at once, so each repo's hook needs the new one.</summary>
    public async Task<GitHostSave> NewPlainHookAsync(string id, CancellationToken ct = default)
    {
        var host = await store.GetAsync(id, ct);
        if (host is not { Kind: GitHostKind.Plain }) return new GitHostSave(false, "Only a Git server has a webhook URL of its own.");
        await store.NewWebhookSecretAsync(id, ct);
        Record("settings.githosts.saved", $"Made a new webhook URL for the Git server {host.Address}: the old one stops working.", host.Address,
            changes: [new Audit.AuditChange("Webhook URL", "(saved)", "(new)")]);
        return new GitHostSave(true, "A new URL is made. Put it in the hooks on the server: the old one stops working now.", host);
    }

    /// <summary>Forgets a pinned host key (one line, or all of them): the next connection pins the server's key again.</summary>
    public async Task<GitHostSave> ForgetHostKeyAsync(string id, string? line, CancellationToken ct = default)
    {
        var host = await store.GetAsync(id, ct);
        if (host is null) return new GitHostSave(false, "That Git host isn't in Settings any more.");
        var gone = line is null ? host.HostKeys : host.HostKeys.Where(k => k == line).ToList();
        if (gone.Count == 0) return new GitHostSave(false, "That host key isn't pinned.", host);
        var saved = await store.UpdateAsync(id, h => h with { HostKeys = [.. h.HostKeys.Where(k => !gone.Contains(k, StringComparer.Ordinal))] }, ct);
        Record("settings.githosts.saved", $"Forgot {host.Address}'s pinned SSH host key: the next connection pins the server's key again.", host.Address,
            changes: [.. gone.Select(k => new Audit.AuditChange("Host key", SshKeys.Fingerprint(k), null))]);
        return new GitHostSave(true, "Forgotten. The next connection pins the server's key again.", saved);
    }

    /// <summary>Turns a Forgejo, Gitea or Bitbucket host's commit statuses or comments on or off.</summary>
    public async Task<GitHostSave> SetReportsAsync(string id, bool statuses, bool comments, CancellationToken ct = default)
    {
        var host = await store.GetAsync(id, ct);
        if (host is null) return new GitHostSave(false, "That Git host isn't in Settings any more.");
        var saved = await store.UpdateAsync(id, h => h with { Statuses = statuses, Comments = comments }, ct);
        var said = host.Statuses != statuses
            ? statuses ? $"Deploys set commit statuses on {host.Title} again." : $"Deploys don't set commit statuses on {host.Title} any more."
            : comments ? $"Previews comment on pull requests on {host.Title} again." : $"Previews don't comment on pull requests on {host.Title} any more.";
        Record("settings.githosts.changed", said, host.Title,
            changes: [.. host.Statuses != statuses ? new[] { new Audit.AuditChange("Commit statuses", host.Statuses ? "on" : "off", statuses ? "on" : "off") } : [],
                .. host.Comments != comments ? new[] { new Audit.AuditChange("Comments on pull requests", host.Comments ? "on" : "off", comments ? "on" : "off") } : []]);
        return new GitHostSave(true, said, saved);
    }

    /// <summary>Removes a host, with its secrets; its apps stay, cloned without a sign-in from now on.</summary>
    public async Task<GitHostSave> RemoveAsync(string id, CancellationToken ct = default)
    {
        var gone = await store.RemoveAsync(id, ct);
        if (gone is null) return new GitHostSave(false, "That Git host isn't in Settings any more.");
        states.Forget(id);
        Record("settings.githosts.removed", $"Removed {gone.Title} and what Gitberth kept for it: its apps clone without a sign-in until it's added again, and its webhooks stay on the host.", gone.Title);
        return new GitHostSave(true, $"{gone.Title} is removed.");
    }

    private void Record(string action, string summary, string target, bool failed = false, IReadOnlyList<Audit.AuditChange>? changes = null) =>
        audit?.Record(new Audit.AuditEntry(action, summary)
        {
            Target = target, Outcome = failed ? Audit.AuditOutcome.Failed : Audit.AuditOutcome.Succeeded, Changes = changes ?? [],
        });
}
