using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Gitberth.Docker;
using Gitberth.Notifications;

namespace Gitberth.Logs;

/// <summary>How a destination is doing, for its card in Settings › Logs.</summary>
/// <param name="Waiting">Lines queued for it now.</param>
/// <param name="Dropped">Lines that couldn't wait (the queue was full, or the destination refused them) since it last worked.</param>
/// <param name="FailingSince">When its sends began failing; null while they work.</param>
public sealed record DrainHealth(DateTime? LastSent, long Sent, int Waiting, long Dropped, DateTime? FailingSince, string? Error);

/// <summary>Why a send failed, in words for Settings (never a password, a token or a URL's secret).</summary>
public sealed class DrainException(string message, bool retry) : Exception(message)
{
    /// <summary>Worth sending the same lines again later: the destination was down, slow, busy or refused the sign-in.</summary>
    public bool Retry { get; } = retry;
}

/// <summary>
/// Sends a copy of the kept lines to each destination in Settings › Logs, in the background, never holding the collector
/// up: each destination has a queue of its own (the newest <see cref="MaxQueue"/> lines, in <see cref="MaxQueueBytes"/> of
/// memory at most; the oldest go first and are counted), sent in batches of up to <see cref="BatchSize"/> about once a
/// second, tried again with a growing wait (1 s to a minute) while it fails. After <see cref="NotifyAfter"/> of failing a
/// notification goes out, and another once it works again.
/// </summary>
/// <param name="home">This host's engine, whose name syslog's lines carry; none in tests, which take the machine's.</param>
public sealed class LogShipper(LogSettings settings, IHttpClientFactory http, ILogger<LogShipper> logger, Notifier? notifier = null,
    Engines.HomeEngine? home = null) : BackgroundService
{
    public const string ClientName = "logdrain";
    public const int MaxQueue = 20_000, BatchSize = 500;

    /// <summary>The most memory one destination's waiting lines take (<see cref="PendingLine.Memory"/>): 32 MB.</summary>
    public const long MaxQueueBytes = 32L * 1024 * 1024;
    public static readonly TimeSpan NotifyAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    private readonly IHttpClientFactory _http = http;
    private readonly ILogger<LogShipper> _logger = logger;
    private readonly Notifier? _notifier = notifier;
    private readonly IDockerApi? _docker = home?.Api;
    private readonly ConcurrentDictionary<string, DrainWorker> _workers = new(StringComparer.Ordinal);
    // The workers' lifetime: Gitberth's, ended when it stops. They may start before ExecuteAsync runs (the first line).
    private readonly CancellationTokenSource _life = new();
    private readonly Lock _syncGate = new();
    private volatile bool _synced;
    private string? _host;

    /// <summary>How long a quiet queue waits for more lines before it sends; shorter in tests.</summary>
    internal TimeSpan Gather { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a destination fails before it's told (<see cref="NotifyAfter"/>), and its first wait to try again; shorter in tests.</summary>
    internal TimeSpan FailFor { get; set; } = NotifyAfter;
    internal TimeSpan FirstWait { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Raised when a destination's health changes (it worked, it failed), for open Settings pages.</summary>
    public event Action? Changed;

    /// <summary>Hands a kept line to every destination that covers its app (one for every app never takes Gitberth's own). Never waits.</summary>
    public void Offer(PendingLine line)
    {
        if (!_synced) Sync();
        foreach (var worker in _workers.Values)
            if (worker.Drain.Covers(line.Source)) worker.Enqueue(line);
    }

    public DrainHealth? Health(string id)
    {
        if (!_synced) Sync();
        return _workers.TryGetValue(id, out var w) ? w.Health() : null;
    }

    /// <summary>Sends one test line to the destination now (saved or not), without its queue. Null when it went, else why not.</summary>
    public async Task<string?> TestAsync(LogDrain drain, CancellationToken ct = default)
    {
        var line = new PendingLine(new LogSource("ctr:gitberth", "gitberth", "gitberth"), "", DateTime.UtcNow, LogStreamKind.Stdout,
            "Gitberth can reach this destination: a test line from Settings › Logs.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var sender = new DrainSender(_http, await HostAsync(ct));
        try
        {
            await sender.SendAsync(DrainText.Clean(drain), [line], timeout.Token);
            return null;
        }
        catch (DrainException ex)
        {
            return ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"{drain.Title} didn't answer in 20 seconds.";
        }
        finally
        {
            sender.Dispose();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        settings.Changed += Sync;
        try
        {
            Sync();
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            settings.Changed -= Sync;
            await _life.CancelAsync();
        }
    }

    public override void Dispose()
    {
        // _life is never disposed, so Cancel can't throw the ObjectDisposedException a catch here used to wait for.
        _life.Cancel();
        base.Dispose();
    }

    // The workers follow the settings: one per destination, its queue kept when only its settings changed.
    internal void Sync()
    {
        lock (_syncGate)
        {
            if (_life.IsCancellationRequested) return;
            var wanted = settings.Drains.ToDictionary(d => d.Id, StringComparer.Ordinal);
            foreach (var (id, worker) in _workers)
                if (!wanted.ContainsKey(id) && _workers.TryRemove(id, out _)) worker.Stop();
            foreach (var drain in wanted.Values)
            {
                if (_workers.TryGetValue(drain.Id, out var running))
                {
                    running.Update(drain);
                    continue;
                }
                var worker = new DrainWorker(this, drain);
                if (_workers.TryAdd(drain.Id, worker)) worker.Start(_life.Token);
            }
            _synced = true;
        }
        Changed?.Invoke();
    }

    internal async Task<string> HostAsync(CancellationToken ct)
    {
        if (_host is { } known) return known;
        try
        {
            if (_docker is not null) _host = (await _docker.GetHostInfoAsync(ct)).Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Couldn't read the Docker host's name for syslog");
        }
        return _host is { Length: > 0 } name ? name : Environment.MachineName;
    }

    private void Raise() => Changed?.Invoke();

    /// <summary>One destination: its queue, its loop of batches and tries, and how it's doing.</summary>
    private sealed class DrainWorker(LogShipper owner, LogDrain drain)
    {
        private readonly ConcurrentQueue<PendingLine> _queue = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly Lock _gate = new();
        private CancellationTokenSource? _cts;
        private int _count;
        private long _bytes, _sent, _dropped, _droppedBefore;
        private DateTime? _lastSent, _failingSince;
        private string? _error;
        private bool _told;
        private DateTime _raised;

        public LogDrain Drain { get; private set; } = drain;

        public void Update(LogDrain changed) => Drain = changed;

        public void Enqueue(PendingLine line)
        {
            _queue.Enqueue(line);
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _bytes, line.Memory);
            // The newest wait: past MaxQueue lines, or MaxQueueBytes of them, the oldest go first, and are counted.
            while ((Volatile.Read(ref _count) > MaxQueue || Interlocked.Read(ref _bytes) > MaxQueueBytes) && _queue.TryDequeue(out var old))
            {
                Interlocked.Decrement(ref _count);
                Interlocked.Add(ref _bytes, -old.Memory);
                Interlocked.Increment(ref _dropped);
            }
            if (_signal.CurrentCount == 0)
            {
                try { _signal.Release(); }
                catch (SemaphoreFullException) { }
            }
        }

        public DrainHealth Health()
        {
            lock (_gate) return new DrainHealth(_lastSent, _sent, Volatile.Read(ref _count), Interlocked.Read(ref _dropped), _failingSince, _error);
        }

        public void Start(CancellationToken stopping)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _ = Task.Run(() => RunAsync(_cts.Token));
        }

        public void Stop()
        {
            // _cts is never disposed, so Cancel can't throw the ObjectDisposedException a catch here used to wait for.
            _cts?.Cancel();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var batch = new List<PendingLine>(BatchSize);
            var wait = owner.FirstWait;
            using var sender = new DrainSender(owner._http, await owner.HostAsync(ct));
            try
            {
                while (true)
                {
                    if (batch.Count == 0)
                    {
                        if (Volatile.Read(ref _count) == 0) await _signal.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        // A moment for more lines to come, so a busy app's lines go in batches, not one by one.
                        if (Volatile.Read(ref _count) < BatchSize) await Task.Delay(owner.Gather, ct);
                        while (batch.Count < BatchSize && _queue.TryDequeue(out var line))
                        {
                            Interlocked.Decrement(ref _count);
                            Interlocked.Add(ref _bytes, -line.Memory);
                            batch.Add(line);
                        }
                        if (batch.Count == 0) continue;
                    }
                    try
                    {
                        await sender.SendAsync(Drain, batch, ct);
                        Worked(batch.Count);
                        batch.Clear();
                        wait = owner.FirstWait;
                    }
                    catch (DrainException ex)
                    {
                        if (!ex.Retry)
                        {
                            // Refused for what the lines are, not for being down: they're dropped, and the next ones go.
                            Interlocked.Add(ref _dropped, batch.Count);
                            batch.Clear();
                        }
                        await FailedAsync(ex.Message);
                        await Task.Delay(wait, ct);
                        wait = TimeSpan.FromTicks(Math.Min(LongestWait.Ticks, wait.Ticks * 2));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                owner._logger.LogWarning(ex, "Sending logs to {Destination} stopped", Drain.Title);
            }
        }

        private void Worked(int lines)
        {
            bool tell, changed, was;
            long dropped;
            lock (_gate)
            {
                tell = _told;
                was = _failingSince is not null;
                changed = was || DateTime.UtcNow - _raised > TimeSpan.FromSeconds(5);
                _told = false;
                _failingSince = null;
                _error = null;
                _lastSent = DateTime.UtcNow;
                _sent += lines;
                dropped = Interlocked.Read(ref _dropped) - _droppedBefore;
                if (changed) _raised = DateTime.UtcNow;
            }
            if (was) owner._logger.LogInformation("Sending logs to {Destination} works again", Drain.Title);
            if (tell)
                _ = TellAsync(NotifyEvent.LogDrainOk, NoticeLevel.Good, $"Sending logs to {Drain.Title} works again",
                    $"Gitberth sends logs to {Drain.Title} ({DrainText.KindName(Drain.Kind)}) again." +
                    (dropped > 0 ? $" {dropped:N0} lines couldn't wait meanwhile and weren't sent." : ""));
            if (changed) owner.Raise();
        }

        private async Task FailedAsync(string error)
        {
            bool first, tell;
            DateTime since;
            lock (_gate)
            {
                first = _failingSince is null;
                if (first) _droppedBefore = Interlocked.Read(ref _dropped);
                _failingSince ??= DateTime.UtcNow;
                since = _failingSince.Value;
                _error = error;
                tell = !_told && DateTime.UtcNow - since >= owner.FailFor;
                if (tell) _told = true;
            }
            if (first) owner._logger.LogWarning("Sending logs to {Destination} failed: {Problem} It's tried again in a moment.", Drain.Title, error);
            if (tell)
                await TellAsync(NotifyEvent.LogDrainFailed, NoticeLevel.Warning, $"Sending logs to {Drain.Title} fails",
                    $"Gitberth couldn't send logs to {Drain.Title} ({DrainText.KindName(Drain.Kind)}) for {(int)NotifyAfter.TotalMinutes} minutes: {error.TrimEnd('.')}. " +
                    $"It keeps trying, and keeps the newest {MaxQueue:N0} lines waiting meanwhile.");
            owner.Raise();
        }

        private async Task TellAsync(NotifyEvent e, NoticeLevel level, string title, string text)
        {
            if (owner._notifier is not { } n) return;
            try
            {
                n.Publish(new Notice(e, level, title, text, await n.LinkAsync("settings#logs"), "", null, DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                owner._logger.LogDebug(ex, "Couldn't tell about {Destination}", Drain.Title);
            }
        }
    }
}

/// <summary>
/// One destination's connection: an HTTP POST per batch for Loki and a URL, and for syslog a datagram per line (UDP), or
/// a connection kept open and opened again after a failure (TCP, TLS with the server's certificate checked as any other).
/// </summary>
internal sealed class DrainSender(IHttpClientFactory http, string host) : IDisposable
{
    private TcpClient? _tcp;
    private Stream? _stream;
    private UdpClient? _udp;
    private string? _for;

    public async Task SendAsync(LogDrain d, IReadOnlyList<PendingLine> lines, CancellationToken ct)
    {
        if (d.Kind == DrainKind.Syslog)
        {
            await SyslogAsync(d, lines, ct);
            return;
        }
        var body = d.Kind == DrainKind.Loki ? DrainFormats.Loki(lines) : DrainFormats.Http(lines);
        using var request = new HttpRequestMessage(HttpMethod.Post, d.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (d.Auth == DrainAuth.Basic && d.User is { } user)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{d.Password}")));
        else if (d.Token is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var who = d.Title;
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(LogShipper.ClientName).SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DrainException($"{who} didn't answer in time.", true);
        }
        catch (HttpRequestException ex)
        {
            throw new DrainException($"{who} couldn't be reached: {Reason(ex.InnerException ?? ex)}", true);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            var code = (int)response.StatusCode;
            var said = await SaidAsync(response, ct);
            throw code switch
            {
                401 or 403 => new DrainException($"{who} refused the sign-in ({code}): check the {(d.Auth == DrainAuth.Basic ? "user name and password" : "token")}.", true),
                404 => new DrainException($"{who} says the URL doesn't exist (404): check it{(d.Kind == DrainKind.Loki ? ", it ends in " + DrainText.LokiPath : "")}.", true),
                429 => new DrainException($"{who} asked Gitberth to slow down (429).", true),
                >= 500 => new DrainException($"{who} had a problem ({code}){said}.", true),
                _ => new DrainException($"{who} didn't take the lines ({code} {response.ReasonPhrase}){said}.", false),
            };
        }
    }

    private async Task SyslogAsync(LogDrain d, IReadOnlyList<PendingLine> lines, CancellationToken ct)
    {
        var key = $"{d.Host}:{d.Port}:{d.Transport}";
        if (_for != key) Close();
        _for = key;
        try
        {
            if (d.Transport == SyslogTransport.Udp)
            {
                _udp ??= new UdpClient();
                foreach (var line in lines)
                {
                    var bytes = DrainFormats.Frame(DrainFormats.Syslog(line, host), SyslogTransport.Udp);
                    await _udp.SendAsync(bytes, d.Host, d.Port, ct);
                }
                return;
            }
            if (_stream is null)
            {
                _tcp = new TcpClient();
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(10));
                    await _tcp.ConnectAsync(d.Host, d.Port, connect.Token);
                }
                Stream stream = _tcp.GetStream();
                if (d.Transport == SyslogTransport.Tls)
                {
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = d.Host }, ct);
                    stream = tls;
                }
                _stream = stream;
            }
            using var buffer = new MemoryStream();
            foreach (var line in lines) buffer.Write(DrainFormats.Frame(DrainFormats.Syslog(line, host), d.Transport));
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(TimeSpan.FromSeconds(15));
            await _stream.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), write.Token);
            await _stream.FlushAsync(write.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException or System.Security.Authentication.AuthenticationException
                                       || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Close();
            throw new DrainException($"The syslog server {d.Host}:{d.Port} couldn't be reached over {DrainText.TransportName(d.Transport)}: {Reason(ex)}", true);
        }
    }

    private static async Task<string> SaidAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
            var first = text.Split('\n', 2)[0].Trim();
            return first.Length == 0 ? "" : ": " + (first.Length > 200 ? first[..200] + "…" : first);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return "";
        }
    }

    internal static string Reason(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => "its name isn't known (DNS).",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "nothing answers there.",
        SocketException { SocketErrorCode: SocketError.TimedOut } or OperationCanceledException => "it didn't answer in time.",
        System.Security.Authentication.AuthenticationException => "its TLS certificate isn't trusted.",
        { InnerException: SocketException inner } => Reason(inner),
        _ => ex.Message.TrimEnd('.') + ".",
    };

    private void Close()
    {
        try { _stream?.Dispose(); } catch (Exception) { }
        try { _tcp?.Dispose(); } catch (Exception) { }
        try { _udp?.Dispose(); } catch (Exception) { }
        (_stream, _tcp, _udp) = (null, null, null);
    }

    public void Dispose() => Close();
}
