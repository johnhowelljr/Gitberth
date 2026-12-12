using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Network;

namespace Gitberth.Engines.Proxmox;

/// <summary>
/// A client for a Proxmox VE server's API (https://&lt;address&gt;/api2/json), signed in with an API token
/// (Authorization: PVEAPIToken=&lt;id&gt;=&lt;secret&gt;). The server's certificate is its own (self-signed, or signed by its
/// cluster's own authority), so it's trusted by the SHA-256 fingerprint pinned when the server was added, and by nothing
/// else. Every answer is Proxmox's {"data": …}. A failure is an <see cref="EngineException"/> with the HTTP status and
/// Proxmox's own words, or status 0 when no answer came; a guest that isn't there is a 404 (Proxmox says so with a 500). A
/// change Proxmox runs as a task (a start, a stop…) answers with the task's UPID, which <see cref="WaitAsync"/> follows to
/// its end. The token is never part of a message.
/// </summary>
public sealed class ProxmoxApi : IDisposable
{
    /// <summary>The port Proxmox's API answers on, unless an address says another.</summary>
    public const int DefaultPort = 8006;

    /// <summary>How long a task is followed when the caller doesn't say.</summary>
    public static readonly TimeSpan DefaultTaskWait = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly string _authorization;
    private readonly bool _signedIn;

    /// <param name="address">host:port, as <see cref="NormalizeAddress"/> gives it.</param>
    /// <param name="handler">How it reaches the server: a stand-in in tests; else one that trusts the pinned certificate only (<see cref="PinnedHandler"/>).</param>
    public ProxmoxApi(string address, string tokenId, string tokenSecret, string fingerprint, HttpMessageHandler? handler = null)
    {
        Address = NormalizeAddress(address) ?? throw new ArgumentException($"'{address}' isn't a server's address.", nameof(address));
        _signedIn = tokenId.Length > 0 && tokenSecret.Length > 0;
        _authorization = $"PVEAPIToken={tokenId}={tokenSecret}";
        _http = new HttpClient(handler ?? PinnedHandler(fingerprint))
        {
            BaseAddress = new Uri($"https://{Address}/api2/json/"),
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>Where the server's API answers: host:port.</summary>
    public string Address { get; }

    /// <summary>How long one call may take.</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a task's status is asked while it runs.</summary>
    internal TimeSpan TaskPoll { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>GET a path under api2/json (such as "cluster/resources"); the answer's data.</summary>
    public Task<JsonNode?> GetAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, path, query, ct);

    /// <summary>POST, with the values as a form; the answer's data (a task's UPID, for a change Proxmox runs as one).</summary>
    public Task<JsonNode?> PostAsync(string path, IReadOnlyDictionary<string, string>? form = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, path, form, ct);

    /// <summary>PUT, with the values as a form; the answer's data.</summary>
    public Task<JsonNode?> PutAsync(string path, IReadOnlyDictionary<string, string>? form = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, path, form, ct);

    /// <summary>DELETE, with the values in the query; the answer's data.</summary>
    public Task<JsonNode?> DeleteAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, path, query, ct);

    /// <summary>
    /// A change Proxmox runs as a task, asked for and followed to its end (<see cref="WaitAsync"/>), for up to
    /// <paramref name="limit"/>. An answer that isn't a task is a failure.
    /// </summary>
    public async Task<ProxmoxTask> RunAsync(HttpMethod method, string path, IReadOnlyDictionary<string, string>? values = null, TimeSpan? limit = null,
        CancellationToken ct = default)
    {
        var answer = ProxmoxJson.Text(await SendAsync(method, path, values, ct));
        if (ProxmoxTask.Parse(answer) is null)
            throw new EngineException(0, $"Proxmox at {Address} didn't start a task for {method} {path}{(answer.Length > 0 ? $" (it said {answer})" : "")}.");
        return await WaitAsync(answer, limit, ct);
    }

    /// <summary>
    /// A task followed to its end: its status asked every <see cref="TaskPoll"/>, for up to <paramref name="limit"/>
    /// (<see cref="DefaultTaskWait"/>). One that failed is an <see cref="EngineException"/> with its exit status; one still
    /// running at the limit is one with status 0, and it goes on there.
    /// </summary>
    public async Task<ProxmoxTask> WaitAsync(string upid, TimeSpan? limit = null, CancellationToken ct = default)
    {
        var task = ProxmoxTask.Parse(upid) ?? throw new EngineException(0, $"'{upid}' isn't a task of Proxmox's.");
        var wait = limit ?? DefaultTaskWait;
        var until = DateTime.UtcNow + wait;
        var path = $"nodes/{Uri.EscapeDataString(task.Node)}/tasks/{Uri.EscapeDataString(upid)}/status";
        while (true)
        {
            task = task.With(await GetAsync(path, ct: ct));
            if (task.Succeeded) return task;
            if (task.Ended) throw Failure(500, task.ExitStatus ?? $"Proxmox's {task.Type} task failed.");
            if (DateTime.UtcNow >= until)
                throw new EngineException(0, $"Proxmox's {task.Type} task for {task.Id} still hadn't ended after {Seconds(wait)} seconds; it goes on there.");
            await Task.Delay(TaskPoll, ct);
        }
    }

    /// <summary>GET /version: which Proxmox VE the server runs.</summary>
    public async Task<ProxmoxVersion> VersionAsync(CancellationToken ct = default) => ProxmoxVersion.Of(await GetAsync("version", ct: ct));

    /// <summary>GET /nodes: the cluster's nodes (one, on a server of its own).</summary>
    public async Task<IReadOnlyList<ProxmoxNode>> NodesAsync(CancellationToken ct = default) =>
        [.. Rows(await GetAsync("nodes", ct: ct)).Select(ProxmoxNode.Of)];

    /// <summary>GET /cluster/resources?type=vm: every guest in the cluster, VMs and containers, as Proxmox last saw each.</summary>
    public async Task<IReadOnlyList<ProxmoxGuest>> GuestsAsync(CancellationToken ct = default) =>
        [.. Rows(await GetAsync("cluster/resources", new Dictionary<string, string> { ["type"] = "vm" }, ct)).Select(ProxmoxGuest.Of)];

    /// <summary>A container's configuration.</summary>
    public async Task<ProxmoxConfig> ConfigAsync(string node, int vmid, CancellationToken ct = default) =>
        new(await GetAsync($"{Container(node, vmid)}/config", ct: ct) as JsonObject);

    /// <summary>A container's state as it is now.</summary>
    public async Task<ProxmoxStatus> StatusAsync(string node, int vmid, CancellationToken ct = default) =>
        ProxmoxStatus.Of(await GetAsync($"{Container(node, vmid)}/status/current", ct: ct));

    /// <summary>A running container's network cards and addresses; none while it's stopped.</summary>
    public async Task<IReadOnlyList<ProxmoxInterface>> InterfacesAsync(string node, int vmid, CancellationToken ct = default) =>
        [.. Rows(await GetAsync($"{Container(node, vmid)}/interfaces", ct: ct)).Select(ProxmoxInterface.Of)];

    /// <summary>Starts a container, and waits until it has.</summary>
    public Task<ProxmoxTask> StartAsync(string node, int vmid, CancellationToken ct = default) =>
        RunAsync(HttpMethod.Post, $"{Container(node, vmid)}/status/start", limit: TimeSpan.FromMinutes(2), ct: ct);

    /// <summary>Stops a container at once, as pulling its plug would, and waits until it has.</summary>
    public Task<ProxmoxTask> StopAsync(string node, int vmid, CancellationToken ct = default) =>
        RunAsync(HttpMethod.Post, $"{Container(node, vmid)}/status/stop", limit: TimeSpan.FromMinutes(2), ct: ct);

    /// <summary>
    /// Asks a container to shut down (its stop signal), and waits until it has: for up to <paramref name="timeoutSeconds"/>,
    /// after which <paramref name="force"/> stops it at once, and without it the task fails.
    /// </summary>
    public Task<ProxmoxTask> ShutdownAsync(string node, int vmid, int timeoutSeconds, bool force, CancellationToken ct = default) =>
        RunAsync(HttpMethod.Post, $"{Container(node, vmid)}/status/shutdown",
            new Dictionary<string, string> { ["timeout"] = Number(timeoutSeconds), ["forceStop"] = force ? "1" : "0" },
            TimeSpan.FromSeconds(timeoutSeconds) + TimeSpan.FromMinutes(1), ct);

    /// <summary>Shuts a running container down (stopped at once after <paramref name="timeoutSeconds"/>) and starts it again.</summary>
    public Task<ProxmoxTask> RebootAsync(string node, int vmid, int timeoutSeconds, CancellationToken ct = default) =>
        RunAsync(HttpMethod.Post, $"{Container(node, vmid)}/status/reboot", new Dictionary<string, string> { ["timeout"] = Number(timeoutSeconds) },
            TimeSpan.FromSeconds(timeoutSeconds) + TimeSpan.FromMinutes(2), ct);

    /// <summary>A node's storages, and what each may hold.</summary>
    public async Task<IReadOnlyList<ProxmoxStorage>> StoragesAsync(string node, CancellationToken ct = default) =>
        [.. Rows(await GetAsync($"nodes/{Uri.EscapeDataString(node)}/storage", ct: ct)).Select(ProxmoxStorage.Of)];

    /// <summary>A node's bridges: what containers' network cards join.</summary>
    public async Task<IReadOnlyList<ProxmoxBridge>> BridgesAsync(string node, CancellationToken ct = default) =>
        [.. Rows(await GetAsync($"nodes/{Uri.EscapeDataString(node)}/network", new Dictionary<string, string> { ["type"] = "any_bridge" }, ct)).Select(ProxmoxBridge.Of)];

    /// <summary>
    /// A node's containers as they are now (GET /nodes/{node}/lxc, read from their configurations there and then, unlike the
    /// cluster's list of guests, which lags): each one's number and state.
    /// </summary>
    public async Task<IReadOnlyList<(int Vmid, string Status)>> NodeContainersAsync(string node, CancellationToken ct = default) =>
        [.. Rows(await GetAsync($"nodes/{Uri.EscapeDataString(node)}/lxc", ct: ct)).Select(r => ((int)ProxmoxJson.Long(r, "vmid"), ProxmoxJson.Str(r, "status")))];

    /// <summary>
    /// Whether no guest of the cluster has the number now (GET /cluster/nextid?vmid=…, which answers 400 for one that's in
    /// use): asked right before a create, which can still find it taken by one made meanwhile.
    /// </summary>
    public async Task<bool> IsFreeAsync(int vmid, CancellationToken ct = default)
    {
        try
        {
            await GetAsync("cluster/nextid", new Dictionary<string, string> { ["vmid"] = Number(vmid) }, ct);
            return true;
        }
        catch (EngineException ex) when (ex.Status == 400)
        {
            return false;
        }
    }

    /// <summary>What a storage holds of one kind (vztmpl, rootdir, images…): each volume's name (local:vztmpl/x.tar).</summary>
    public async Task<IReadOnlyList<string>> ContentAsync(string node, string storage, string? content = null, CancellationToken ct = default) =>
        [.. Rows(await GetAsync($"nodes/{Uri.EscapeDataString(node)}/storage/{Uri.EscapeDataString(storage)}/content",
            content is null ? null : new Dictionary<string, string> { ["content"] = content }, ct)).Select(r => ProxmoxJson.Str(r, "volid")).Where(v => v.Length > 0)];

    /// <summary>Deletes a volume from a storage (a template, a disk), and waits for the task that does it when there's one.</summary>
    public async Task DeleteContentAsync(string node, string storage, string volume, CancellationToken ct = default)
    {
        var answer = ProxmoxJson.Text(await DeleteAsync($"nodes/{Uri.EscapeDataString(node)}/storage/{Uri.EscapeDataString(storage)}/content/{Uri.EscapeDataString(volume)}",
            ct: ct));
        if (ProxmoxTask.Parse(answer) is not null) await WaitAsync(answer, TimeSpan.FromMinutes(2), ct);
    }

    /// <summary>How long an upload may take, the server's copy of it to the storage included.</summary>
    internal TimeSpan UploadTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Uploads a file to a storage as <paramref name="fileName"/> (POST …/storage/{storage}/upload, multipart), streamed
    /// from disk, never whole in memory, and waits for the task that puts it in its place. <paramref name="content"/> is
    /// what it is there: vztmpl for a container template. One of the same name is replaced.
    /// </summary>
    public async Task<ProxmoxTask> UploadAsync(string node, string storage, string content, string fileName, string path, CancellationToken ct = default)
    {
        if (!_signedIn) throw new EngineException(401, $"There's no API token to sign in to Proxmox at {Address} with: give it again in Settings › Engines.");
        var route = $"nodes/{Uri.EscapeDataString(node)}/storage/{Uri.EscapeDataString(storage)}/upload";
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // Each part has one header, its Content-Disposition, with its name and the file's quoted (no filename* beside it):
        // pveproxy reads a part's first header line as that (read on the test server: a part with its Content-Type first
        // is dropped, the connection with it), and the file's name from there. The boundary goes unquoted, as a browser
        // writes it.
        var boundary = "gitberth" + Guid.NewGuid().ToString("N");
        using var form = new MultipartFormDataContent(boundary);
        form.Headers.Remove("Content-Type");
        form.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        var kind = new StringContent(content);
        kind.Headers.ContentType = null;
        kind.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"content\"" };
        form.Add(kind);
        var body = new StreamContent(file, 1 << 16);
        body.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"filename\"", FileName = $"\"{fileName}\"" };
        form.Add(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = form };
        request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(UploadTimeout);
        string answer;
        try
        {
            using var response = await _http.SendAsync(request, timer.Token);
            var text = await response.Content.ReadAsStringAsync(timer.Token);
            if (!response.IsSuccessStatusCode) throw Failure((int)response.StatusCode, Message(text, response.ReasonPhrase));
            answer = ProxmoxJson.Text(Data(text, HttpMethod.Post, route));
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new EngineException(0, $"Uploading {fileName} to Proxmox at {Address} took longer than {Seconds(UploadTimeout)} seconds.");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError || ex.InnerException is AuthenticationException)
        {
            throw new EngineException(0,
                $"The certificate Proxmox at {Address} showed isn't the one pinned when it was added. If the server's certificate was renewed, check its new fingerprint and confirm it in Settings › Engines.");
        }
        catch (HttpRequestException ex)
        {
            // The socket's own words say more than "Error while copying content to a stream".
            var why = ex.InnerException is { } inner ? $"{ex.Message} ({(inner.InnerException ?? inner).Message})" : ex.Message;
            throw new EngineException(0, $"Couldn't upload {fileName} to Proxmox at {Address}: {why}");
        }
        if (ProxmoxTask.Parse(answer) is null)
            throw new EngineException(0, $"Proxmox at {Address} didn't start a task for the upload of {fileName}{(answer.Length > 0 ? $" (it said {answer})" : "")}.");
        return await WaitAsync(answer, UploadTimeout, ct);
    }

    public void Dispose() => _http.Dispose();

    private static string Container(string node, int vmid) => $"nodes/{Uri.EscapeDataString(node)}/lxc/{Number(vmid)}";

    private static IEnumerable<JsonNode?> Rows(JsonNode? data) => data as JsonArray ?? [];

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, IReadOnlyDictionary<string, string>? values, CancellationToken ct)
    {
        if (!_signedIn) throw new EngineException(401, $"There's no API token to sign in to Proxmox at {Address} with: give it again in Settings › Engines.");
        var form = method == HttpMethod.Post || method == HttpMethod.Put;
        var query = !form && values is { Count: > 0 }
            ? "?" + string.Join('&', values.Select(v => $"{Uri.EscapeDataString(v.Key)}={Uri.EscapeDataString(v.Value)}"))
            : "";
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(Timeout);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path.TrimStart('/') + query);
            // Not a standard scheme, so it's added as it is.
            request.Headers.TryAddWithoutValidation("Authorization", _authorization);
            if (form) request.Content = new FormUrlEncodedContent(values ?? new Dictionary<string, string>());
            try
            {
                using var response = await _http.SendAsync(request, timer.Token);
                var body = await response.Content.ReadAsStringAsync(timer.Token);
                if (!response.IsSuccessStatusCode) throw Failure((int)response.StatusCode, Message(body, response.ReasonPhrase));
                return Data(body, method, path);
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new EngineException(0, $"Proxmox at {Address} didn't answer within {Seconds(Timeout)} seconds.");
            }
            catch (Exception ex) when (attempt == 1 && NeverSent(ex) && !timer.IsCancellationRequested)
            {
                // One dropped connection never fails the call by itself: it's asked once more, on a new connection, within
                // the same time limits (the caller's and the call's). A change (POST, PUT, DELETE) too, as what failed was
                // making the connection, and the handler writes a request only on a connection it has made: none of this
                // one reached the server.
                Interlocked.Increment(ref _retried);
            }
            catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException && !ct.IsCancellationRequested)
            {
                // The handler's own limit on a connection (ConnectTimeout): the server took none in time, twice.
                throw new EngineException(0, $"Couldn't reach Proxmox at {Address}: it took no connection in time.");
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError || ex.InnerException is AuthenticationException)
            {
                throw new EngineException(0,
                    $"The certificate Proxmox at {Address} showed isn't the one pinned when it was added. If the server's certificate was renewed, check its new fingerprint and confirm it in Settings › Engines.");
            }
            catch (HttpRequestException ex)
            {
                throw new EngineException(0, $"Couldn't reach Proxmox at {Address}: {ex.Message}");
            }
        }
    }

    /// <summary>How many calls were asked again after their connection couldn't be made (for the tests).</summary>
    internal int Retried => _retried;

    private int _retried;

    /// <summary>
    /// Whether a call failed before its connection was made, so the server never saw its request: the handler's own limit on
    /// making one (its ConnectTimeout, which covers the TLS handshake too) ran out, or the socket was refused or dropped
    /// while it was being made (a SocketException of the connect itself; one on a connection that was there comes wrapped
    /// in an IOException, and isn't this).
    /// </summary>
    internal static bool NeverSent(Exception ex) => ex switch
    {
        OperationCanceledException { InnerException: TimeoutException } => true,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError, InnerException: SocketException } => true,
        _ => false,
    };

    // Proxmox's own words for a failure: its message (and each parameter it refused), else the status line's reason.
    private static string Message(string body, string? reason)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject answer)
            {
                var message = ProxmoxJson.Str(answer, "message").Trim();
                var refused = answer["errors"] is JsonObject errors
                    ? string.Join("; ", errors.Select(e => $"{e.Key}: {ProxmoxJson.Text(e.Value).Trim()}"))
                    : "";
                if (message.Length > 0 || refused.Length > 0) return string.Join(" ", new[] { message, refused }.Where(p => p.Length > 0));
            }
        }
        catch (JsonException)
        {
        }
        return reason?.Trim() is { Length: > 0 } said ? said : "no reason given";
    }

    private EngineException Failure(int status, string message) => status switch
    {
        401 => new EngineException(401, $"Proxmox at {Address} refused the API token ({message}): check its ID and secret."),
        // Proxmox answers a guest that isn't there with a 500.
        500 when message.StartsWith("Configuration file '", StringComparison.Ordinal) && message.Contains("' does not exist", StringComparison.Ordinal) =>
            new EngineException(404, message),
        _ => new EngineException(status, message),
    };

    private JsonNode? Data(string body, HttpMethod method, string path)
    {
        if (body.Trim().Length == 0) return null;
        try
        {
            return JsonNode.Parse(body) is JsonObject answer ? answer["data"]?.DeepClone() : null;
        }
        catch (JsonException)
        {
            throw new EngineException(0, $"Proxmox at {Address} answered {method} {path} with something that isn't JSON.");
        }
    }

    /// <summary>
    /// A server's address as it's kept: host:port, the host in lower case (an IPv6 one in brackets), port 8006 unless one
    /// is given. A scheme and a path are dropped. Null for what isn't an address.
    /// </summary>
    public static string? NormalizeAddress(string? text)
    {
        var s = text?.Trim() ?? "";
        foreach (var scheme in new[] { "https://", "http://" })
            if (s.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) s = s[scheme.Length..];
        if (s.IndexOfAny(['/', '?', '#']) is >= 0 and var end) s = s[..end];
        var port = DefaultPort;
        string host;
        var bracketed = s.StartsWith('[');
        if (bracketed)
        {
            var close = s.IndexOf(']');
            if (close < 0) return null;
            host = s[1..close];
            var rest = s[(close + 1)..];
            if (rest.Length > 0 && (!rest.StartsWith(':') || !TryPort(rest[1..], out port))) return null;
        }
        else if (s.Count(c => c == ':') == 1)
        {
            host = s[..s.IndexOf(':')];
            if (!TryPort(s[(s.IndexOf(':') + 1)..], out port)) return null;
        }
        else
        {
            host = s;
        }
        host = host.ToLowerInvariant();
        return Uri.CheckHostName(host) switch
        {
            UriHostNameType.IPv6 => $"[{host}]:{Number(port)}",
            // Brackets are for an IPv6 address alone.
            UriHostNameType.IPv4 or UriHostNameType.Dns when !bracketed && !host.Contains(':') => $"{host}:{Number(port)}",
            _ => null,
        };

        static bool TryPort(string text, out int port) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
    }

    /// <summary>
    /// A SHA-256 fingerprint as it's kept: 32 bytes as AB:CD:… in upper case, from hex with or without colons, spaces or
    /// dashes (openssl's "sha256 Fingerprint=AB:…" too). Null for what isn't one.
    /// </summary>
    public static string? NormalizeFingerprint(string? text)
    {
        var s = text?.Trim() ?? "";
        if (s.LastIndexOf('=') is >= 0 and var eq) s = s[(eq + 1)..];
        var hex = new string([.. s.Where(c => c is not (':' or ' ' or '-'))]);
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? Pairs(hex.ToUpperInvariant()) : null;
    }

    /// <summary>A certificate's SHA-256 fingerprint, as AB:CD:… in upper case.</summary>
    public static string FingerprintOf(X509Certificate certificate) => Pairs(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())));

    private static string Pairs(string hex) => string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    /// <summary>
    /// The handler Gitberth reaches a server with: TLS that trusts the certificate whose fingerprint is
    /// <paramref name="fingerprint"/> and nothing else, whoever signed it.
    /// </summary>
    public static SocketsHttpHandler PinnedHandler(string fingerprint)
    {
        var pinned = NormalizeFingerprint(fingerprint);
        return new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) => pinned is not null && certificate is not null && FingerprintOf(certificate) == pinned,
            },
        };
    }

    /// <summary>
    /// The certificate the server at <paramref name="address"/> shows, read over TLS without trusting it (nothing else is
    /// sent), for its owner to confirm before it's pinned. A server that can't be reached is an <see cref="EngineException"/>.
    /// </summary>
    public static async Task<ProxmoxCertificate> ReadCertificateAsync(string address, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var normal = NormalizeAddress(address) ?? throw new EngineException(0, $"'{address}' isn't a server's address.");
        var colon = normal.LastIndexOf(':');
        var host = normal[..colon].Trim('[', ']');
        var port = int.Parse(normal[(colon + 1)..], CultureInfo.InvariantCulture);
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(wait);
        byte[] shown;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timer.Token);
            await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // Whatever it shows is read: it's for its owner to confirm, not trusted here.
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            }, timer.Token);
            // A server always shows one in TLS: the handshake fails without it.
            shown = tls.RemoteCertificate!.GetRawCertData();
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new EngineException(0, $"{normal} didn't answer within {Seconds(wait)} seconds.");
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException)
        {
            throw new EngineException(0, $"Couldn't read the certificate of {normal}: {ex.Message}");
        }
        using var certificate = X509CertificateLoader.LoadCertificate(shown);
        return new ProxmoxCertificate(FingerprintOf(certificate), certificate.Subject, certificate.Issuer, certificate.NotAfter.ToUniversalTime());
    }
}
