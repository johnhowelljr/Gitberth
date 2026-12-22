using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Gitberth.Cli.Tests;

/// <summary>A request the stand-in got: its method, path, query, JSON body (or upload) and token.</summary>
internal sealed record Seen(string Method, string Path, string Query, string Body, string? Token, string? FileName, byte[]? File, string Root = "")
{
    public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
}

/// <summary>
/// An in-process stand-in of Gitberth's API: each route ("POST /api/v1/tools/list_apps", "GET /api/v1/whoami") answers
/// what a test gives it (a status and JSON), and every request is kept. A route nobody gave is a 404 with the API's own
/// sentence; Unreachable makes every request fail as a refused connection does.
/// </summary>
internal sealed class FakeGitberth : HttpMessageHandler
{
    private readonly Dictionary<string, Func<Seen, (int Status, string Body)>> _routes = new(StringComparer.Ordinal);

    public List<Seen> Requests { get; } = [];
    public bool Unreachable { get; set; }

    public FakeGitberth On(string route, int status, string body) => On(route, _ => (status, body));

    public FakeGitberth On(string route, Func<Seen, (int Status, string Body)> answer)
    {
        _routes[route] = answer;
        return this;
    }

    /// <summary>A tool's answer: POST /api/v1/tools/{name}.</summary>
    public FakeGitberth Tool(string name, string body, int status = 200) => On("POST /api/v1/tools/" + name, status, body);

    public FakeGitberth Tool(string name, Func<Seen, string> body) => On("POST /api/v1/tools/" + name, s => (200, body(s)));

    public FakeGitberth WhoAmI(string access = "Operate", string token = "laptop") =>
        On("GET /api/v1/whoami", 200, $$"""{"token":"{{token}}","access":"{{access}}","version":"1.19.0","address":"http://gitberth.test:8080/"}""");

    public IEnumerable<Seen> To(string route) => Requests.Where(r => $"{r.Method} {r.Path}" == route);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Unreachable) throw new HttpRequestException("Connection refused (gitberth.test:8080)");
        string body = "";
        string? fileName = null;
        byte[]? file = null;
        if (request.Content is MultipartFormDataContent form)
        {
            foreach (var part in form)
            {
                fileName = part.Headers.ContentDisposition?.FileName?.Trim('"');
                file = await part.ReadAsByteArrayAsync(ct);
            }
        }
        else if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(ct);
        }
        var uri = request.RequestUri!;
        var seen = new Seen(request.Method.Method, uri.AbsolutePath, uri.Query.TrimStart('?'), body, request.Headers.Authorization?.Parameter, fileName, file, uri.GetLeftPart(UriPartial.Authority));
        lock (Requests) Requests.Add(seen);
        var (status, answer) = _routes.TryGetValue($"{seen.Method} {seen.Path}", out var route)
            ? route(seen)
            : (404, """{"error":"There's nothing here. GET /api/v1/tools lists what there is."}""");
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    }
}

/// <summary>A terminal of buffers: what was written, and lines to type in (piped unless Interactive).</summary>
internal sealed class TestTerminal : ITerminal
{
    public StringWriter OutText { get; } = new();
    public StringWriter ErrorText { get; } = new();
    public Queue<string> Typed { get; } = new();
    public bool Interactive { get; set; }

    public TextWriter Out => OutText;
    public TextWriter Error => ErrorText;
    public string? ReadLine() => Typed.Count > 0 ? Typed.Dequeue() : null;
    public string? ReadSecret() => ReadLine();
}

/// <summary>
/// One command line run against the stand-in: a config folder of its own (GITBERTH_CONFIG), a working folder of its own,
/// a clock, and a browser that only notes what it was asked to open.
/// </summary>
internal sealed class CliRig : IDisposable
{
    public const string Token = "gbt_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";

    public FakeGitberth Api { get; } = new();
    public TestTerminal Terminal { get; } = new();
    public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "gitberth-cli-" + Guid.NewGuid().ToString("N")[..8]);
    public List<string> Opened { get; } = [];
    public bool BrowserWorks { get; set; } = true;
    public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    /// <summary>How many waits logs -f gets before the run is stopped (as Ctrl+C would).</summary>
    public int Polls { get; set; } = 2;

    public string ConfigPath => Path.Combine(Dir, "config", "gitberth", "config.json");
    public string Work => Path.Combine(Dir, "work");

    public CliRig(bool signedIn = true)
    {
        Directory.CreateDirectory(Work);
        Env[CliConfig.ConfigVariable] = ConfigPath;
        if (signedIn) new CliConfig(Variable).Save("http://gitberth.test:8080", Token);
    }

    private string? Variable(string name) => Env.TryGetValue(name, out var v) ? v : null;

    public string Out => Terminal.OutText.ToString();
    public string Error => Terminal.ErrorText.ToString();

    public async Task<int> RunAsync(params string[] args)
    {
        using var stop = new CancellationTokenSource();
        var polls = 0;
        var host = new CliHost
        {
            Terminal = Terminal,
            Env = Variable,
            Http = () => new HttpClient(Api, disposeHandler: false),
            OpenUrl = url =>
            {
                Opened.Add(url);
                return BrowserWorks;
            },
            Delay = (_, ct) =>
            {
                if (++polls > Polls) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            Now = () => Now,
            TempDir = Path.Combine(Dir, "tmp"),
            CurrentDirectory = Work,
        };
        return await new Cli(host).RunAsync(args, stop.Token);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
