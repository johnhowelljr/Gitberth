using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Backup;

namespace Gitberth.Tests;

/// <summary>
/// Cloudflare's API for one account and its tunnel, kept in memory as Cloudflare keeps it: the tunnel's configuration (its
/// ingress rules, versioned), the account's zones, DNS records (added, changed, removed), Zero Trust's team domain and its
/// Access applications. A test fails any call by its method and path (<see cref="Fails"/>), and reads the calls made.
/// </summary>
internal sealed class CloudflareStandIn(string accountId, string tunnelId)
{
    private readonly object _gate = new();
    private int _next;

    /// <summary>The tunnel's ingress rules, the catch-all last.</summary>
    public JsonArray Ingress { get; set; } = [new JsonObject { ["service"] = "http_status:404" }];

    public long Version { get; private set; } = 1;

    /// <summary>The account's active zones by name.</summary>
    public HashSet<string> Zones { get; } = new(StringComparer.Ordinal) { "example.com" };

    /// <summary>Every DNS record of every zone: id, type, name, content, proxied, ttl, comment, tags.</summary>
    public List<JsonObject> Records { get; } = [];

    /// <summary>Zero Trust's team domain; null when Zero Trust isn't set up for the account.</summary>
    public string? TeamDomain { get; set; } = "acme.cloudflareaccess.com";

    public List<JsonObject> AccessApps { get; } = [];

    /// <summary>A call's refusal (its message) by its method and path under /client/v4/ ("PUT accounts/…/configurations"); null lets it through.</summary>
    public Func<string, string?>? Fails { get; set; }

    /// <summary>Every call, as "GET zones?name=example.com&amp;…".</summary>
    public List<string> Calls { get; } = [];

    /// <summary>A DNS record of the name, as one made in Cloudflare's dashboard would be.</summary>
    public JsonObject Record(string type, string name, string content, bool proxied = true)
    {
        var record = new JsonObject { ["id"] = $"record-{Interlocked.Increment(ref _next)}", ["type"] = type, ["name"] = name, ["content"] = content, ["proxied"] = proxied, ["ttl"] = 1 };
        lock (_gate) Records.Add(record);
        return record;
    }

    public HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath.StartsWith("/client/v4/", StringComparison.Ordinal) ? uri.AbsolutePath["/client/v4/".Length..] : uri.AbsolutePath.TrimStart('/');
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "", StringComparer.Ordinal);
        var method = request.Method.Method;
        var body = request.Content is null ? null : JsonNode.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult()) as JsonObject;
        lock (_gate)
        {
            Calls.Add($"{method} {path}{uri.Query}");
            if (Fails?.Invoke($"{method} {path}") is { } refused)
                return FakeHttp.Json(new JsonObject { ["success"] = false, ["errors"] = new JsonArray(new JsonObject { ["code"] = 10000, ["message"] = refused }) }.ToJsonString(),
                    HttpStatusCode.BadRequest);
            var tunnel = $"accounts/{accountId}/cfd_tunnel/{tunnelId}/configurations";
            var parts = path.Split('/');
            switch (method, parts)
            {
                case ("GET", _) when path == tunnel:
                    return Ok(new JsonObject { ["tunnel_id"] = tunnelId, ["version"] = Version, ["config"] = new JsonObject { ["ingress"] = Ingress.DeepClone() } });
                case ("PUT", _) when path == tunnel:
                    Ingress = (JsonArray)body!["config"]!["ingress"]!.DeepClone();
                    return Ok(new JsonObject { ["version"] = ++Version });
                case ("GET", ["zones"]):
                    var name = query.GetValueOrDefault("name", "");
                    return Ok(Zones.Contains(name) ? new JsonArray(new JsonObject { ["id"] = "zone-" + name, ["name"] = name }) : new JsonArray());
                case ("GET", ["zones", _, "dns_records"]):
                    var host = query.GetValueOrDefault("name", "");
                    return Ok(new JsonArray([.. Records.Where(r => string.Equals((string?)r["name"], host, StringComparison.OrdinalIgnoreCase)).Select(r => r.DeepClone())]));
                case ("POST", ["zones", _, "dns_records"]):
                    var made = (JsonObject)body!.DeepClone();
                    made["id"] = $"record-{++_next}";
                    Records.Add(made);
                    return Ok(made.DeepClone());
                case ("PATCH", ["zones", _, "dns_records", var id]):
                    if (Records.FirstOrDefault(r => (string?)r["id"] == id) is not { } patched) return Missing();
                    foreach (var (key, value) in body!) patched[key] = value?.DeepClone();
                    return Ok(patched.DeepClone());
                case ("DELETE", ["zones", _, "dns_records", var id]):
                    return Records.RemoveAll(r => (string?)r["id"] == id) > 0 ? Ok(new JsonObject { ["id"] = id }) : Missing();
                case ("GET", ["accounts", _, "access", "organizations"]):
                    return TeamDomain is null ? Missing() : Ok(new JsonObject { ["auth_domain"] = TeamDomain });
                case ("GET", ["accounts", _, "access", "apps"]):
                    return FakeHttp.Json(new JsonObject
                    {
                        ["success"] = true, ["errors"] = new JsonArray(), ["result"] = new JsonArray([.. AccessApps.Select(a => a.DeepClone())]),
                        ["result_info"] = new JsonObject { ["page"] = 1, ["total_pages"] = 1 },
                    }.ToJsonString());
                case ("GET", ["accounts", _, "access", "apps", var id]):
                    return AccessApps.FirstOrDefault(a => (string?)a["id"] == id) is { } app ? Ok(app.DeepClone()) : Missing();
                case ("POST", ["accounts", _, "access", "apps"]):
                    var created = (JsonObject)body!.DeepClone();
                    created["id"] = $"access-{++_next}";
                    created["aud"] = $"aud-{_next}";
                    AccessApps.Add(created);
                    return Ok(created.DeepClone());
                case ("PUT", ["accounts", _, "access", "apps", var id]):
                    var replaced = (JsonObject)body!.DeepClone();
                    replaced["id"] = id;
                    AccessApps.RemoveAll(a => (string?)a["id"] == id);
                    AccessApps.Add(replaced);
                    return Ok(replaced.DeepClone());
                case ("DELETE", ["accounts", _, "access", "apps", var id]):
                    return AccessApps.RemoveAll(a => (string?)a["id"] == id) > 0 ? Ok(new JsonObject { ["id"] = id }) : Missing();
                case ("GET", [.., "tokens", "verify"]):
                    return Ok(new JsonObject { ["status"] = "active" });
                default:
                    return FakeHttp.Json("""{"success":false,"errors":[{"code":7003,"message":"No route for that URI"}]}""", HttpStatusCode.NotFound);
            }
        }
    }

    private static HttpResponseMessage Ok(JsonNode result) =>
        FakeHttp.Json(new JsonObject { ["success"] = true, ["errors"] = new JsonArray(), ["result"] = result }.ToJsonString());

    private static HttpResponseMessage Missing() =>
        FakeHttp.Json("""{"success":false,"errors":[{"code":10006,"message":"Not found"}]}""", HttpStatusCode.NotFound);
}

/// <summary>
/// Docker Hub's tag listing for one repository, kept in memory: its tags newest first, 100 a page, found by name= as Docker
/// Hub finds them (any part of the name); or, while <see cref="LimitedUntil"/> is ahead, a 429 asking to wait until then.
/// </summary>
internal sealed class DockerHubStandIn(string ns, string repo)
{
    /// <summary>The tags as Docker Hub lists them, newest first.</summary>
    public List<JsonObject> Tags { get; } = [];

    public DateTimeOffset? LimitedUntil { get; set; }

    /// <summary>Every listing asked for, as its query ("page=1&amp;…&amp;name=zz").</summary>
    public List<string> Asked { get; } = [];

    /// <summary>
    /// A tag of one image for the platforms given (amd64 when none), pushed when given. Tags given the same image key share
    /// its digest (a sha256 made from the key, as Docker Hub gives one).
    /// </summary>
    public void Tag(string name, string image, DateTime? pushed = null, params string[] architectures)
    {
        var digest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(image)));
        var images = new JsonArray([.. (architectures.Length == 0 ? ["amd64"] : architectures)
            .Select(a => (JsonNode?)new JsonObject { ["architecture"] = a, ["os"] = "linux", ["digest"] = digest[..^a.Length] + a, ["size"] = 31457280 })]);
        lock (Tags)
            Tags.Add(new JsonObject
            {
                ["name"] = name, ["digest"] = digest, ["full_size"] = 31457280, ["images"] = images,
                ["tag_last_pushed"] = (pushed ?? DateTime.UtcNow.AddDays(-Tags.Count)).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <summary>The answer to a request for this repository's tags; null for any other.</summary>
    public HttpResponseMessage? Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "hub.docker.com" || uri.AbsolutePath != $"/v2/namespaces/{ns}/repositories/{repo}/tags") return null;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""), StringComparer.Ordinal);
        lock (Tags)
        {
            Asked.Add(uri.Query.TrimStart('?'));
            if (LimitedUntil is { } until && until > DateTimeOffset.UtcNow)
            {
                var limited = FakeHttp.Json("""{"message":"Too Many Requests"}""", HttpStatusCode.TooManyRequests);
                limited.Headers.TryAddWithoutValidation("Retry-After", Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return limited;
            }
            var page = int.Parse(query.GetValueOrDefault("page", "1"), System.Globalization.CultureInfo.InvariantCulture);
            var size = int.Parse(query.GetValueOrDefault("page_size", "100"), System.Globalization.CultureInfo.InvariantCulture);
            var matching = query.TryGetValue("name", out var name) ? Tags.Where(t => ((string)t["name"]!).Contains(name, StringComparison.OrdinalIgnoreCase)).ToList() : Tags;
            return FakeHttp.Json(new JsonObject
            {
                ["count"] = matching.Count, ["next"] = null, ["previous"] = null,
                ["results"] = new JsonArray([.. matching.Skip((page - 1) * size).Take(size).Select(t => t.DeepClone())]),
            }.ToJsonString());
        }
    }
}

/// <summary>
/// The backup service as a test scripts it: what can be saved, a save started (a ticket), and its progress by ticket. By
/// default Gitberth's data and one app, and saves start with a ticket that lasts a minute and no progress yet.
/// </summary>
internal sealed class BackupStandIn : IBackupService
{
    public Func<IReadOnlyList<BackupItem>> Lists { get; set; } = () =>
    [
        new("gitberth", BackupItemKind.GitberthData, "Gitberth's data", "Its database, keys and history", 5_000_000, Required: true, Included: true, Parent: null),
        new("app:1", BackupItemKind.App, "orb", "acme/orb", 120_000_000, Required: false, Included: true, Parent: null),
    ];

    public Func<BackupChoice, string, SaveTicket> Starts { get; set; } = (_, _) => new SaveTicket("t1", "gitberth-20261204.gbak", DateTime.UtcNow.AddMinutes(1));

    public Func<string, SaveProgress?> Progresses { get; set; } = _ => null;

    /// <summary>Every save started: what was chosen, and its passphrase.</summary>
    public List<(BackupChoice Choice, string Passphrase)> Saves { get; } = [];

    public Task<IReadOnlyList<BackupItem>> ItemsAsync(CancellationToken ct = default) => Task.FromResult(Lists());

    public Task<SaveTicket> StartSaveAsync(BackupChoice choice, string passphrase, CancellationToken ct = default)
    {
        Saves.Add((choice, passphrase));
        return Task.FromResult(Starts(choice, passphrase));
    }

    public SaveProgress? Progress(string ticketId) => Progresses(ticketId);
}

/// <summary>
/// The restore service as a test scripts it: each call answers what its function says. By default nothing was ever
/// restored, nothing is uploaded, and a restore can start; a function that throws stands for a broken one (a status file
/// being swapped at the restart, an upload that can't be read).
/// </summary>
internal sealed class RestoreStandIn : IRestoreService
{
    public Func<string?> CantRestoreSays { get; set; } = () => null;
    public Func<string?> CantRestoreEverythingSays { get; set; } = () => null;
    public Func<long?> Uploaded { get; set; } = () => null;
    public Func<string, UploadCheck> Checks { get; set; } = _ => throw new InvalidOperationException("Nothing is uploaded.");
    public Func<RestoreStatus?> Says { get; set; } = () => null;
    public Func<int, IReadOnlyList<string>> Log { get; set; } = _ => [];
    public Func<string, IReadOnlyList<RestorePick>?, Task> Starts { get; set; } = (_, _) => Task.CompletedTask;
    public Func<Task> Discards { get; set; } = () => Task.CompletedTask;

    /// <summary>Every restore started: its passphrase and its picks (null for the whole backup).</summary>
    public List<(string Passphrase, IReadOnlyList<RestorePick>? Picks)> Started { get; } = [];

    public string? CantRestore() => CantRestoreSays();
    public string? CantRestoreEverything() => CantRestoreEverythingSays();
    public long? UploadedBytes() => Uploaded();
    public Task<UploadCheck> CheckAsync(string passphrase, CancellationToken ct = default) => Task.FromResult(Checks(passphrase));

    public Task StartAsync(string passphrase, CancellationToken ct = default)
    {
        Started.Add((passphrase, null));
        return Starts(passphrase, null);
    }

    public Task StartAsync(string passphrase, IReadOnlyList<RestorePick> picks, CancellationToken ct = default)
    {
        Started.Add((passphrase, picks));
        return Starts(passphrase, picks);
    }

    /// <summary>How many times the owner said an unmarked file is theirs.</summary>
    public int Trusted { get; private set; }

    public void TrustUnmarked() => Trusted++;
    public RestoreStatus? Status() => Says();
    public IReadOnlyList<string> LogLines(int from) => Log(from);
    public Task DiscardUploadAsync(CancellationToken ct = default) => Discards();
}
