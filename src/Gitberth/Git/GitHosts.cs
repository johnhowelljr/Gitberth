using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gitberth.Services;

namespace Gitberth.Git;

/// <summary>What sort of Git host Settings › Git hosts has: a Forgejo or Gitea instance, Bitbucket Cloud, or any other Git server.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitHostKind>))]
public enum GitHostKind { Gitea, Bitbucket, Plain }

/// <summary>
/// One host in Settings › Git hosts, as it's saved (settings row <see cref="GitHostStore.ListKey"/>, a JSON list): never a
/// secret, which each has in rows of its own, encrypted (<see cref="GitHostStore.SecretKey"/>, <see cref="GitHostStore.SshKeyKey"/>).
/// </summary>
public sealed record GitHostRecord
{
    /// <summary>Its own short name, in its settings rows and its webhook's URL (/hooks/gitea/&lt;id&gt;): 10 lower-case letters and digits.</summary>
    public string Id { get; init; } = "";

    public GitHostKind Kind { get; init; }

    /// <summary>
    /// A Forgejo or Gitea instance's address (https://git.example.com, maybe under a path); Bitbucket's
    /// (<see cref="BitbucketRepoRef.WebRoot"/>); a plain Git server's host name, lower case, which its credentials are for.
    /// </summary>
    public string Address { get; init; } = "";

    /// <summary>Forgejo or Gitea, as the instance's version API said; null for the other kinds.</summary>
    public string? Flavor { get; init; }

    /// <summary>The instance's version, as it said.</summary>
    public string? Version { get; init; }

    /// <summary>The version as people read it: Forgejo's own number, without the Gitea version it's built on (11.0.16+gitea-1.22.0 is 11.0.16).</summary>
    [JsonIgnore]
    public string? ShortVersion => Version?.Split('+')[0];

    /// <summary>Bitbucket: the user name or email the token goes with; a plain Git server: the user name for https.</summary>
    public string? Username { get; init; }

    /// <summary>Who the token is, as the host's API said when it was last checked.</summary>
    public string? Login { get; init; }

    /// <summary>A token or password is saved (encrypted, in its own row).</summary>
    public bool HasSecret { get; init; }

    /// <summary>A plain Git server: the public half of the SSH key pair Gitberth made for it, to add as a deploy key.</summary>
    public string? SshPublicKey { get; init; }

    /// <summary>
    /// A plain Git server: the host keys Gitberth pinned on first use, as known_hosts lines ([host]:port keytype key). An
    /// ssh connection to a host whose key isn't the one pinned is refused, until it's forgotten here.
    /// </summary>
    public IReadOnlyList<string> HostKeys { get; init; } = [];

    /// <summary>Deploys set commit statuses there (Forgejo, Gitea and Bitbucket); on unless turned off.</summary>
    public bool Statuses { get; init; } = true;

    /// <summary>Previews of pull requests keep a comment on them there; on unless turned off.</summary>
    public bool Comments { get; init; } = true;

    public DateTimeOffset AddedAt { get; init; }

    /// <summary>When the host last took (or refused) its credentials, from Test or the token watch.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>gitea.example.com or 10.1.1.5:3000/git: the address as sentences name it.</summary>
    [JsonIgnore]
    public string Authority => Kind == GitHostKind.Plain ? Address : AuthorityOf(Address);

    /// <summary>Its name in sentences: Forgejo (or Gitea) at git.example.com, Bitbucket, the Git server git.example.com.</summary>
    [JsonIgnore]
    public string Title => Kind switch
    {
        GitHostKind.Gitea => $"{Flavor ?? "Forgejo"} at {Authority}",
        GitHostKind.Bitbucket => "Bitbucket",
        _ => Address,
    };

    /// <summary>What the host is called on its own: Forgejo, Gitea, Bitbucket, Git.</summary>
    [JsonIgnore]
    public string KindName => Kind switch
    {
        GitHostKind.Gitea => Flavor ?? "Forgejo",
        GitHostKind.Bitbucket => "Bitbucket",
        _ => "Git",
    };

    /// <summary>The host's credential watch key (<see cref="Credentials.CredentialWatch"/>): githost:&lt;id&gt;.</summary>
    [JsonIgnore]
    public string WatchKey => Credentials.CredentialWatch.GitHostPrefix + Id;

    /// <summary>host[:port][/path] of an address: what a sentence calls it.</summary>
    public static string AuthorityOf(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Authority + uri.AbsolutePath.TrimEnd('/') : address;

    /// <summary>
    /// An instance's address as Gitberth keeps it: scheme, host, port and any path it's served under, without a trailing
    /// slash (https://git.example.com, http://10.1.1.5:3000/git). Null, with why, for anything else.
    /// </summary>
    public static string? NormalizeAddress(string? input, out string? error)
    {
        error = null;
        var s = input?.Trim() ?? "";
        if (s.Length == 0)
        {
            error = "Give the instance's address, like https://git.example.com.";
            return null;
        }
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            error = "Give the instance's address, like https://git.example.com.";
            return null;
        }
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "Give the address alone, without a user, a query or a #.";
            return null;
        }
        return $"{uri.Scheme}://{uri.Authority.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>A plain Git server's host name as its credentials are kept: lower case, without a scheme, a user, a port or a path.</summary>
    public static string? NormalizeHostName(string? input, out string? error)
    {
        error = null;
        var host = RepoUrls.HostNameOf(input ?? "");
        if (host is null || host.Length == 0 || host.Length > 253 || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
        {
            error = "Give the server's host name, like git.example.com, or a URL on it.";
            return null;
        }
        return host;
    }
}

/// <summary>
/// Settings › Git hosts, as it's kept: the list of hosts in one settings row, and each host's secrets in rows of their own,
/// encrypted with SecretProtector: the token or password, the SSH key pair's private half, the webhook's secret. The list
/// is cached; every change replaces it whole and tells <see cref="Changed"/>.
/// </summary>
public sealed class GitHostStore(SettingsService settings)
{
    /// <summary>The settings row with the list (JSON).</summary>
    public const string ListKey = "githosts.list";

    /// <summary>The host's token (Forgejo, Gitea), API token or app password (Bitbucket), or https password or token (plain Git), encrypted.</summary>
    public static string SecretKey(string id) => $"githosts.{id}.secret";

    /// <summary>The private half of the SSH key pair Gitberth made for a plain Git server (PEM), encrypted.</summary>
    public static string SshKeyKey(string id) => $"githosts.{id}.sshKey";

    /// <summary>
    /// The host's one webhook secret, encrypted: a plain Git server's webhook URL is made from it; on Forgejo, Gitea and
    /// Bitbucket, it's what Gitberth 1.11 set on every webhook it added there, so it now checks only a webhook not moved to a
    /// secret of its own yet, and goes once none is left (<see cref="RepoWebhookRootKey"/>).
    /// </summary>
    public static string WebhookSecretKey(string id) => $"githosts.{id}.webhookSecret";

    /// <summary>
    /// What each repo's own webhook secret is made from (<see cref="RepoWebhookSecret"/>), encrypted: a secret no webhook ever
    /// carried. One made from the host's one secret could be signed for by anyone who read that secret off a 1.11 webhook.
    /// </summary>
    public static string RepoWebhookRootKey(string id) => $"githosts.{id}.repoWebhookRoot";

    /// <summary>The webhook Gitberth added (or took over) on each of the host's repos: its ID and URL, by repo, as JSON (<see cref="WebhookKeeper"/>).</summary>
    public static string WebhookIdsKey(string id) => $"githosts.{id}.webhookIds";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<GitHostRecord>? _cache;

    /// <summary>Raised after any change, so an open Settings page and New app show it.</summary>
    public event Action? Changed;

    /// <summary>Every host, in the order they were added.</summary>
    public async Task<IReadOnlyList<GitHostRecord>> ListAsync(CancellationToken ct = default)
    {
        if (_cache is { } cached) return cached;
        var list = Parse(await settings.GetAsync(ListKey, ct));
        _cache = list;
        GitHostWords.Remember(list.Where(h => h.Kind == GitHostKind.Gitea).Select(h => (h.Address, h.Flavor)));
        return list;
    }

    internal static IReadOnlyList<GitHostRecord> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<GitHostRecord>>(json, Json)?.Where(h => h.Id.Length > 0 && h.Address.Length > 0).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<GitHostRecord?> GetAsync(string id, CancellationToken ct = default) =>
        (await ListAsync(ct)).FirstOrDefault(h => h.Id == id);

    /// <summary>The Forgejo or Gitea instance a repo is on, by its address.</summary>
    public async Task<GitHostRecord?> GiteaAsync(string instance, CancellationToken ct = default) =>
        (await ListAsync(ct)).FirstOrDefault(h => h.Kind == GitHostKind.Gitea && string.Equals(h.Address, instance.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>Bitbucket, when it's added.</summary>
    public async Task<GitHostRecord?> BitbucketAsync(CancellationToken ct = default) =>
        (await ListAsync(ct)).FirstOrDefault(h => h.Kind == GitHostKind.Bitbucket);

    /// <summary>A plain Git server's credentials, by its host name.</summary>
    public async Task<GitHostRecord?> PlainAsync(string hostName, CancellationToken ct = default) =>
        (await ListAsync(ct)).FirstOrDefault(h => h.Kind == GitHostKind.Plain && string.Equals(h.Address, hostName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The host a repo is on, when it's in Settings › Git hosts.</summary>
    public async Task<GitHostRecord?> ForRepoAsync(RepoRef repo, CancellationToken ct = default) => repo switch
    {
        GiteaRepoRef gitea => await GiteaAsync(gitea.Instance, ct),
        BitbucketRepoRef => await BitbucketAsync(ct),
        PlainGitRepoRef plain => await PlainAsync(plain.Server, ct),
        _ => null,
    };

    public Task<string?> SecretAsync(string id, CancellationToken ct = default) => settings.GetSecretAsync(SecretKey(id), ct);

    public Task<string?> SshKeyAsync(string id, CancellationToken ct = default) => settings.GetSecretAsync(SshKeyKey(id), ct);

    /// <summary>A new host's own short name: 10 lower-case letters and digits.</summary>
    public static string NewId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(10, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        });
    }

    /// <summary>
    /// Saves a host (a new one, or one with its Id already: replaced whole), and its secret when one is given (an empty one
    /// forgets it). One host per kind and address: another with the same takes its place.
    /// </summary>
    public async Task<GitHostRecord> SaveAsync(GitHostRecord host, string? secret = null, bool forgetSecret = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = Parse(await settings.GetAsync(ListKey, ct)).ToList();
            if (secret is { Length: > 0 }) await settings.SetSecretAsync(SecretKey(host.Id), secret, ct);
            else if (forgetSecret) await settings.SetSecretAsync(SecretKey(host.Id), null, ct);
            var hasSecret = secret is { Length: > 0 } || !forgetSecret && await settings.GetAsync(SecretKey(host.Id), ct) is not null;
            var saved = host with { HasSecret = hasSecret };
            var at = list.FindIndex(h => h.Id == host.Id);
            if (at >= 0) list[at] = saved;
            else list.Add(saved);
            await WriteAsync(list, ct);
            return saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Changes one host in place (its check's result, a pinned host key), if it's still there.</summary>
    public async Task<GitHostRecord?> UpdateAsync(string id, Func<GitHostRecord, GitHostRecord> change, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = Parse(await settings.GetAsync(ListKey, ct)).ToList();
            var at = list.FindIndex(h => h.Id == id);
            if (at < 0) return null;
            list[at] = change(list[at]) with { Id = id };
            await WriteAsync(list, ct);
            return list[at];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes a host and all its secrets; its webhooks stay on the host.</summary>
    public async Task<GitHostRecord?> RemoveAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = Parse(await settings.GetAsync(ListKey, ct)).ToList();
            var gone = list.FirstOrDefault(h => h.Id == id);
            if (gone is null) return null;
            list.Remove(gone);
            foreach (var key in new[] { SecretKey(id), SshKeyKey(id), WebhookSecretKey(id), RepoWebhookRootKey(id), WebhookIdsKey(id) }) await settings.SetAsync(key, null, ct);
            await WriteAsync(list, ct);
            return gone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes (or makes again) the SSH key pair of a plain Git server's host, and keeps its private half encrypted; returns the public half.</summary>
    public async Task<string> MakeSshKeyAsync(string id, CancellationToken ct = default)
    {
        var host = await GetAsync(id, ct) ?? throw new InvalidOperationException("That Git host isn't in Settings any more.");
        var (privatePem, publicKey) = SshKeys.Make($"gitberth@{host.Address}");
        await settings.SetSecretAsync(SshKeyKey(id), privatePem, ct);
        await UpdateAsync(id, h => h with { SshPublicKey = publicKey }, ct);
        return publicKey;
    }

    /// <summary>The host's one webhook secret, when there is one (<see cref="WebhookSecretKey"/>).</summary>
    public Task<string?> ReadWebhookSecretAsync(string id, CancellationToken ct = default) => settings.GetSecretAsync(WebhookSecretKey(id), ct);

    /// <summary>What the repos' own webhook secrets are made from, when it was made; null before the first such webhook.</summary>
    public Task<string?> ReadRepoWebhookRootAsync(string id, CancellationToken ct = default) => settings.GetSecretAsync(RepoWebhookRootKey(id), ct);

    /// <summary>Ensures what the repos' own webhook secrets are made from, made on first use; returns it.</summary>
    public Task<string> RepoWebhookRootAsync(string id, CancellationToken ct = default) => EnsureSecretAsync(RepoWebhookRootKey(id), ct);

    /// <summary>The webhooks Gitberth keeps on the host's repos, as the keeper records them (JSON; null when none).</summary>
    public Task<string?> WebhookIdsAsync(string id, CancellationToken ct = default) => settings.GetAsync(WebhookIdsKey(id), ct);

    /// <summary>
    /// The secret of the webhook Gitberth keeps on one repo: its own, made from the host's root for them
    /// (<paramref name="root"/>, <see cref="RepoWebhookRootKey"/>) and the repo's full name as the host's deliveries name it
    /// (owner/name on Forgejo and Gitea, workspace/slug on Bitbucket), in any case. Whoever reads one repo's webhook secret
    /// can't sign another repo's deliveries with it, and nothing more is kept: the root makes each one again.
    /// </summary>
    public static string RepoWebhookSecret(string root, string repoFullName) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(root), Encoding.UTF8.GetBytes("gitberth-webhook\n" + repoFullName.Trim().ToLowerInvariant())))
            .ToLowerInvariant();

    /// <summary>Ensures the host's one webhook secret (a plain Git server's URL), made on first use; returns it.</summary>
    public Task<string> WebhookSecretAsync(string id, CancellationToken ct = default) => EnsureSecretAsync(WebhookSecretKey(id), ct);

    private async Task<string> EnsureSecretAsync(string key, CancellationToken ct)
    {
        if (await settings.GetSecretAsync(key, ct) is { } secret) return secret;
        await settings.SetSecretAsync(key, WebhookSignature.NewSecret(), ct);
        return await settings.GetSecretAsync(key, ct) ?? throw new InvalidOperationException("The webhook's secret couldn't be saved.");
    }

    /// <summary>A new webhook secret for the host (a plain Git server's new URL), in place of the one it had; returns it.</summary>
    public async Task<string> NewWebhookSecretAsync(string id, CancellationToken ct = default)
    {
        await settings.SetSecretAsync(WebhookSecretKey(id), WebhookSignature.NewSecret(), ct);
        var secret = await settings.GetSecretAsync(WebhookSecretKey(id), ct) ?? throw new InvalidOperationException("The webhook's secret couldn't be saved.");
        Changed?.Invoke();
        return secret;
    }

    private async Task WriteAsync(List<GitHostRecord> list, CancellationToken ct)
    {
        await settings.SetAsync(ListKey, list.Count == 0 ? null : JsonSerializer.Serialize(list, Json), ct);
        _cache = list;
        GitHostWords.Remember(list.Where(h => h.Kind == GitHostKind.Gitea).Select(h => (h.Address, h.Flavor)));
        Changed?.Invoke();
    }
}

/// <summary>
/// The SSH key pairs Gitberth makes for plain Git servers: ECDSA on P-256 (ecdsa-sha2-nistp256), which OpenSSH, Forgejo,
/// Gitea, GitLab, GitHub and Bitbucket all take as a deploy key, made with .NET's own cryptography. The private half is PEM
/// (SEC 1), as ssh reads it; the public half is one authorized_keys line.
/// </summary>
public static class SshKeys
{
    public const string KeyType = "ecdsa-sha2-nistp256";

    public static (string PrivatePem, string PublicKey) Make(string comment)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(includePrivateParameters: false);
        var point = new byte[65];
        point[0] = 0x04;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        using var blob = new MemoryStream();
        Write(blob, Encoding.ASCII.GetBytes(KeyType));
        Write(blob, "nistp256"u8.ToArray());
        Write(blob, point);
        var publicKey = $"{KeyType} {Convert.ToBase64String(blob.ToArray())} {comment}";
        return (key.ExportECPrivateKeyPem(), publicKey);
    }

    /// <summary>A key's fingerprint as ssh shows it (SHA256:…), from an authorized_keys or known_hosts line; null when it holds none.</summary>
    public static string? Fingerprint(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Length < 40 || !part.StartsWith("AAAA", StringComparison.Ordinal)) continue;
            try
            {
                return "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(part))).TrimEnd('=');
            }
            catch (FormatException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>The key type of a known_hosts line (ssh-ed25519, ecdsa-sha2-nistp256, ssh-rsa); null when it has none.</summary>
    public static string? TypeOf(string line) =>
        line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(p => p.StartsWith("ssh-", StringComparison.Ordinal) || p.StartsWith("ecdsa-", StringComparison.Ordinal)
            || p.StartsWith("sk-", StringComparison.Ordinal));

    /// <summary>The host (and port) a known_hosts line is for: git.example.com, or [git.example.com]:2222.</summary>
    public static string HostOf(string line) => line.Split(' ', 2)[0];

    private static void Write(Stream s, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        s.Write(length);
        s.Write(data);
    }
}
