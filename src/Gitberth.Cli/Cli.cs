using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Cli;

/// <summary>What the command line runs with: the real console, network, clock and browser, or a test's.</summary>
public sealed class CliHost
{
    public required ITerminal Terminal { get; init; }
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;
    /// <summary>The client every request goes through (a test's in-process fake of Gitberth's API).</summary>
    public Func<HttpClient> Http { get; init; } = () => new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
    /// <summary>Opens an address in the browser; false when it couldn't.</summary>
    public Func<string, bool> OpenUrl { get; init; } = Browser.Open;
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    public string TempDir { get; init; } = Path.GetTempPath();
    public string CurrentDirectory { get; init; } = Environment.CurrentDirectory;
    /// <summary>How often logs -f asks for new lines.</summary>
    public TimeSpan FollowEvery { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// The <c>gitberth</c> command line: each command, its help, and the exit code it ends with (<see cref="ExitCodes"/>).
/// Data goes to standard output (an address, a table, JSON with --json); what's happening and why something failed to
/// standard error, so <c>url=$(gitberth deploy)</c> takes the address alone.
/// </summary>
public sealed partial class Cli(CliHost host)
{
    private ITerminal T => host.Terminal;
    private TextWriter Out => host.Terminal.Out;
    private TextWriter Err => host.Terminal.Error;
    private CliConfig Config => new(host.Env);

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        try
        {
            return await DispatchAsync(args, ct);
        }
        catch (CliException ex)
        {
            Err.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ExitCodes.Ok;
        }
    }

    private async Task<int> DispatchAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0 || args[0] is "help" or "--help" or "-h")
        {
            if (args.Count > 1 && Help(args[1]) is { } one)
            {
                Out.Write(one);
                return ExitCodes.Ok;
            }
            Out.Write(MainHelp);
            return ExitCodes.Ok;
        }
        if (args[0] is "--version" or "-v") args = ["version", .. args.Skip(1)];
        var command = args[0];
        var rest = args.Skip(1).ToList();
        if (command == "env")
        {
            if (rest.Count == 0 || rest[0] is "--help" or "-h")
            {
                Out.Write(Help("env")!);
                return rest.Count == 0 ? ExitCodes.Usage : ExitCodes.Ok;
            }
            if (rest[0] != "pull") throw CliException.Usage($"gitberth env has pull only (gitberth env pull [file] --app <name>), not {rest[0]}.");
            command = "env pull";
            rest = rest.Skip(1).ToList();
        }
        if (rest.Contains("--help") || rest.Contains("-h"))
        {
            Out.Write(Help(command) ?? MainHelp);
            return ExitCodes.Ok;
        }
        return command switch
        {
            "login" => await LoginAsync(rest, ct),
            "logout" => Logout(rest),
            "whoami" => await WhoAmIAsync(rest, ct),
            "ls" or "list" => await ListAsync(rest, ct),
            "deploy" => await DeployAsync(rest, ct),
            "env pull" => await EnvPullAsync(rest, ct),
            "logs" => await LogsAsync(rest, ct),
            "promote" => await PromoteAsync(rest, ct),
            "rollback" => await RollbackAsync(rest, ct),
            "open" => await OpenAsync(rest, ct),
            "version" => await VersionAsync(rest, ct),
            _ => throw CliException.Usage($"gitberth has no command {command}. Run gitberth help for the list."),
        };
    }

    // ---- Signing in ----

    private GitberthApi Api(SignIn signIn) => new(host.Http(), signIn.Url, signIn.Token);

    private GitberthApi Api() => Api(Config.Resolve());

    /// <summary>The token's own name and access (GET /api/v1/whoami); an older Gitberth without it is said plainly.</summary>
    private static async Task<JsonNode> WhoAsync(GitberthApi api, CancellationToken ct)
    {
        try
        {
            return await api.GetAsync("/api/v1/whoami", ct);
        }
        catch (CliException ex) when (ex.ExitCode == ExitCodes.NotFound)
        {
            throw new CliException(ExitCodes.Failed, $"Gitberth at {api.Url} doesn't know the command line yet: update it to the version this gitberth ({CliInfo.Version}) comes with.");
        }
    }

    private async Task<int> LoginAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("login", words, [new("url", TakesValue: true), new("token-stdin")], 0);
        var (savedUrl, _) = Config.Read();
        var url = a.Value("url") ?? host.Env(CliConfig.UrlVariable);
        if (string.IsNullOrWhiteSpace(url))
        {
            Err.Write(savedUrl is null ? "Gitberth's address (like http://192.168.1.10:8080): " : $"Gitberth's address [{savedUrl}]: ");
            url = T.ReadLine();
            if (string.IsNullOrWhiteSpace(url)) url = savedUrl;
        }
        var root = CliConfig.NormalizeUrl(url) ?? throw CliException.Usage(string.IsNullOrWhiteSpace(url)
            ? "Say Gitberth's address: gitberth login --url http://192.168.1.10:8080."
            : $"{url} isn't an address: give it like http://192.168.1.10:8080.");
        string? token;
        if (a.Has("token-stdin"))
        {
            token = T.ReadLine();
        }
        else
        {
            Err.Write("API token (gbt_…, made in Gitberth's Settings › AI agents and API): ");
            token = T.ReadSecret();
        }
        token = token?.Trim();
        if (string.IsNullOrEmpty(token)) throw CliException.Usage("No token was given: make one in Gitberth's Settings › AI agents and API, then paste it.");
        if (!token.StartsWith("gbt_", StringComparison.Ordinal) || token.Length != 47 || !token[4..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw CliException.Usage("That isn't a Gitberth API token: one starts with gbt_ and has 43 characters after it.");
        var who = await WhoAsync(new GitberthApi(host.Http(), root, token), ct);
        Config.Save(root, token);
        Err.WriteLine($"Signed in to Gitberth {Str(who, "version")} at {root} as the token {Str(who, "token")} ({Str(who, "access")} access).");
        Err.WriteLine($"Saved in {Config.Path}, which only you can read.");
        if (host.Env(CliConfig.TokenVariable) is { Length: > 0 })
            Err.WriteLine($"{CliConfig.TokenVariable} is set, and wins over the saved token while it is.");
        return ExitCodes.Ok;
    }

    private int Logout(List<string> words)
    {
        CliArgs.Parse("logout", words, [], 0);
        var path = Config.Path;
        Err.WriteLine(Config.Remove()
            ? $"Signed out: {path} is gone. The token itself works until it's revoked in Gitberth's Settings › AI agents and API."
            : "There was no saved sign-in.");
        if (host.Env(CliConfig.TokenVariable) is { Length: > 0 })
            Err.WriteLine($"{CliConfig.TokenVariable} is still set, so commands still sign in with it.");
        return ExitCodes.Ok;
    }

    private async Task<int> WhoAmIAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("whoami", words, [new("json")], 0);
        var signIn = Config.Resolve();
        var who = await WhoAsync(Api(signIn), ct);
        if (a.Has("json"))
        {
            Out.WriteLine(who.ToJsonString(Indented));
            return ExitCodes.Ok;
        }
        Out.WriteLine($"The token {Str(who, "token")} ({Str(who, "access")} access) on Gitberth {Str(who, "version")} at {signIn.Url}");
        if (who["expires_at"] is { } expires && expires.GetValueKind() == JsonValueKind.String)
            Out.WriteLine($"It expires on {DateTimeOffset.Parse(expires.GetValue<string>(), CultureInfo.InvariantCulture).ToLocalTime():yyyy-MM-dd}.");
        Out.WriteLine($"Signed in with {(signIn.From == CliConfig.TokenVariable ? CliConfig.TokenVariable : signIn.From)}.");
        return ExitCodes.Ok;
    }

    private async Task<int> VersionAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("version", words, [new("json")], 0);
        string? gitberth = null, url = null;
        try
        {
            var signIn = Config.Resolve();
            url = signIn.Url;
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(10));
            gitberth = Str(await WhoAsync(Api(signIn), quick.Token), "version");
        }
        catch (Exception ex) when (ex is CliException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Not signed in, or Gitberth out of reach: the command line's own version still says itself.
        }
        if (a.Has("json"))
        {
            Out.WriteLine(new JsonObject { ["cli"] = CliInfo.Version, ["gitberth"] = gitberth, ["url"] = url }.ToJsonString(Indented));
            return ExitCodes.Ok;
        }
        Out.WriteLine($"gitberth {CliInfo.Version}");
        if (gitberth is not null) Out.WriteLine($"Gitberth {gitberth} at {url}");
        return ExitCodes.Ok;
    }

    // ---- Apps ----

    private async Task<int> ListAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("ls", words, [new("json")], 1);
        var args = new JsonObject();
        if (a.At(0) is { } filter) args["filter"] = filter;
        var listed = await Api().ToolAsync("list_apps", args, ct);
        if (a.Has("json"))
        {
            Out.WriteLine(listed.ToJsonString(Indented));
            return ExitCodes.Ok;
        }
        var apps = listed["apps"]?.AsArray().OfType<JsonNode>().ToList() ?? [];
        if (listed["docker_error"] is { } error && error.GetValueKind() == JsonValueKind.String) Err.WriteLine(error.GetValue<string>());
        if (apps.Count == 0)
        {
            Err.WriteLine(a.At(0) is { } f ? $"No app's name has {f} in it." : "There are no apps yet.");
            return ExitCodes.Ok;
        }
        var now = host.Now();
        var rows = apps.Select(app => new[]
        {
            Str(app, "name"),
            Str(app, "state"),
            Opt(app, "address") ?? "-",
            Opt(app, "commit") ?? "-",
            app["last_deploy"] is JsonObject last
                ? $"#{last["id"]} {Str(last, "status")} {Ago(DateTimeOffset.Parse(Str(last, "at"), CultureInfo.InvariantCulture), now)}"
                : "-",
        }).ToList();
        WriteTable(["NAME", "STATE", "ADDRESS", "COMMIT", "LAST DEPLOY"], rows);
        return ExitCodes.Ok;
    }

    private void WriteTable(string[] header, List<string[]> rows)
    {
        var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        foreach (var row in new[] { header }.Concat(rows))
            Out.WriteLine(string.Join("  ", row.Select((cell, i) => i == row.Length - 1 ? cell : cell.PadRight(widths[i]))).TrimEnd());
    }

    private async Task<int> LogsAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("logs", words,
            [new("follow", 'f'), new("tail", 'n', true), new("since", TakesValue: true), new("grep", TakesValue: true), new("service", TakesValue: true), new("json")], 1);
        var app = a.At(0) ?? throw CliException.Usage("Say which app: gitberth logs <app>.");
        var tail = 100;
        if (a.Value("tail") is { } n && (!int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out tail) || tail is < 1 or > 5000))
            throw CliException.Usage("--tail is a number of lines from 1 to 5000.");
        if (a.Has("follow") && a.Has("json")) throw CliException.Usage("--json and --follow don't go together: --json prints one answer.");
        var api = Api();
        JsonObject Args(string? since, int lines)
        {
            var args = new JsonObject { ["app"] = app, ["tail"] = lines };
            if (since is not null) args["since"] = since;
            if (a.Value("grep") is { } grep) args["grep"] = grep;
            if (a.Value("service") is { } service) args["service"] = service;
            return args;
        }
        var first = await api.ToolAsync("get_app_logs", Args(a.Value("since"), tail), ct);
        if (a.Has("json"))
        {
            Out.WriteLine(first.ToJsonString(Indented));
            return ExitCodes.Ok;
        }
        var seen = new LogEdge();
        foreach (var line in Lines(first))
            if (seen.IsNew(line)) Out.WriteLine(line);
        if (!a.Has("follow")) return ExitCodes.Ok;
        Out.Flush();
        while (!ct.IsCancellationRequested)
        {
            await host.Delay(host.FollowEvery, ct);
            var next = await api.ToolAsync("get_app_logs", Args(seen.Since, 5000), ct);
            foreach (var line in Lines(next))
                if (seen.IsNew(line)) Out.WriteLine(line);
            Out.Flush();
        }
        return ExitCodes.Ok;
    }

    private static IEnumerable<string> Lines(JsonNode logs) =>
        logs["lines"]?.AsArray().Select(l => l?.GetValue<string>() ?? "") ?? [];

    /// <summary>
    /// Which log lines were printed already, for logs -f: each line starts with Docker's timestamp, and the next read asks
    /// for the lines since the second of the newest one, so the lines of that second come again and are skipped here.
    /// </summary>
    internal sealed class LogEdge
    {
        private string? _second;
        private readonly HashSet<string> _atSecond = new(StringComparer.Ordinal);

        /// <summary>Since the newest line's second (2026-12-21T10:00:05Z); null before any line was seen.</summary>
        public string? Since => _second is null ? null : _second + "Z";

        public bool IsNew(string line)
        {
            var second = line.Length >= 19 && DateTime.TryParseExact(line[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                ? line[..19] : null;
            if (second is null) return _atSecond.Add(line);
            var order = _second is null ? 1 : string.CompareOrdinal(second, _second);
            if (order < 0) return false;
            if (order > 0)
            {
                _second = second;
                _atSecond.Clear();
            }
            return _atSecond.Add(line);
        }
    }

    private async Task<int> OpenAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("open", words, [new("page"), new("print")], 1);
        var name = a.At(0) ?? throw CliException.Usage("Say which app: gitberth open <app>.");
        var app = await Api().ToolAsync("get_app", new JsonObject { ["app"] = name }, ct);
        string url;
        if (a.Has("page"))
        {
            url = Str(app, "page");
        }
        else
        {
            url = WebAddress(app) ?? throw new CliException(ExitCodes.Failed,
                $"{Str(app, "name")} has no web address to open: it has no domain and no port open on the LAN. gitberth open {name} --page opens its page in Gitberth.");
        }
        Out.WriteLine(url);
        if (!a.Has("print") && !host.OpenUrl(url)) Err.WriteLine("The browser couldn't be opened from here: the address is above.");
        return ExitCodes.Ok;
    }

    /// <summary>Where an app answers on the web: its main domain, else its first domain, else its address on the LAN.</summary>
    internal static string? WebAddress(JsonNode app)
    {
        var domains = app["domains"]?.AsArray().OfType<JsonNode>().ToList() ?? [];
        var main = domains.FirstOrDefault(d => d["main"]?.GetValue<bool>() == true) ?? domains.FirstOrDefault();
        if (main is not null) return "https://" + Str(main, "hostname");
        return Opt(app, "address") is { } address && (address.StartsWith("http://", StringComparison.Ordinal) || address.StartsWith("https://", StringComparison.Ordinal))
            ? address : null;
    }

    private async Task<int> PromoteAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("promote", words, [new("no-wait"), new("json")], 2);
        var app = a.At(0) ?? throw CliException.Usage("Say which app and which of its previews: gitberth promote <app> <preview>.");
        var which = a.At(1) ?? throw CliException.Usage("Say which preview of the app to promote: its branch, its pull request (#12), its key or its deploy's number.");
        var api = Api();
        var listed = await api.ToolAsync("list_previews", new JsonObject { ["app"] = app }, ct);
        var previews = listed["previews"]?.AsArray().OfType<JsonNode>().ToList() ?? [];
        var preview = FindPreview(previews, which) ?? throw new CliException(ExitCodes.NotFound, previews.Count == 0
            ? $"{Str(listed, "app")} has no previews to promote."
            : $"{Str(listed, "app")} has no preview {which}. Its previews: {string.Join(", ", previews.Select(Describe))}.");
        if (preview["can_promote"]?.GetValue<bool>() == false)
            throw new CliException(ExitCodes.Failed, $"The preview {Describe(preview)} can't be promoted now: it hasn't deployed successfully.");
        Err.WriteLine($"Promoting {Describe(preview)} to production…");
        var done = await api.ToolAsync("promote_preview", new JsonObject { ["preview"] = Str(preview, "key"), ["wait"] = !a.Has("no-wait") }, ct);
        return Outcome(done, a.Has("json"), $"{Str(listed, "app")} runs {Describe(preview)}'s commit in production now.");
    }

    internal static JsonNode? FindPreview(List<JsonNode> previews, string which)
    {
        var w = which.Trim();
        var number = w.TrimStart('#');
        if (number.StartsWith("pr-", StringComparison.OrdinalIgnoreCase)) number = number[3..];
        return previews.FirstOrDefault(p => Opt(p, "key") == w)
            ?? previews.FirstOrDefault(p => string.Equals(Opt(p, "branch"), w, StringComparison.Ordinal))
            ?? (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? previews.FirstOrDefault(p => p["pull_request"]?.GetValueKind() == JsonValueKind.Number && p["pull_request"]!.GetValue<int>() == n)
                  ?? previews.FirstOrDefault(p => p["deployment_id"]?.GetValueKind() == JsonValueKind.Number && p["deployment_id"]!.GetValue<int>() == n && !w.StartsWith('#'))
                  ?? previews.FirstOrDefault(p => p["id"]?.GetValueKind() == JsonValueKind.Number && p["id"]!.GetValue<int>() == n && !w.StartsWith('#'))
                : null);
    }

    private static string Describe(JsonNode preview) =>
        preview["pull_request"]?.GetValueKind() == JsonValueKind.Number ? $"#{preview["pull_request"]} ({Opt(preview, "branch") ?? Str(preview, "key")})"
        : Opt(preview, "branch") ?? Str(preview, "key");

    private async Task<int> RollbackAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("rollback", words, [new("yes", 'y'), new("no-wait"), new("json")], 2);
        var name = a.At(0) ?? throw CliException.Usage("Say which app: gitberth rollback <app> [deploy].");
        int? to = null;
        if (a.At(1) is { } d)
        {
            if (!int.TryParse(d.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw CliException.Usage($"{d} isn't a deploy's number: give it like 12 or #12 (gitberth ls and the app's Activity tab show them).");
            to = id;
        }
        var api = Api();
        var app = await api.ToolAsync("get_app", new JsonObject { ["app"] = name }, ct);
        var title = Str(app, "name");
        var deployed = Opt(app, "source") is "Git" or "Compose" or "Upload";
        string what;
        if (deployed)
        {
            if (to is null)
            {
                var listed = await api.ToolAsync("list_deployments", new JsonObject { ["app"] = name, ["limit"] = 100 }, ct);
                var back = listed["deployments"]?.AsArray().OfType<JsonNode>().FirstOrDefault(x => x["can_roll_back"]?.GetValue<bool>() == true)
                    ?? throw new CliException(ExitCodes.Failed, $"{title} has no earlier deploy to go back to: none that succeeded still has its image on Gitberth's host.");
                to = back["id"]!.GetValue<int>();
                what = $"deploy #{to}" + (Opt(back, "commit") is { } c ? $" ({c})" : "");
            }
            else
            {
                what = $"deploy #{to}";
            }
        }
        else
        {
            if (to is not null) throw CliException.Usage($"{title} runs a registry's image: it goes back to the image it ran before its last update, so leave the deploy out.");
            what = "the image it ran before its last update";
        }
        if (!a.Has("yes"))
        {
            if (!T.Interactive) throw CliException.Usage($"gitberth rollback asks first: pass --yes to roll {title} back to {what} without asking.");
            Err.Write($"Roll {title} back to {what}? [y/N] ");
            if (T.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                Err.WriteLine("Nothing was changed.");
                return ExitCodes.Failed;
            }
        }
        var args = new JsonObject { ["app"] = name, ["confirm"] = title, ["wait"] = !a.Has("no-wait") };
        if (to is int target) args["deployment_id"] = target;
        Err.WriteLine($"Rolling {title} back to {what}…");
        var done = await api.ToolAsync("rollback_app", args, ct);
        return Outcome(done, a.Has("json"), $"{title} is back on {what}.");
    }

    /// <summary>
    /// How a deploy (or an image app's change) a tool started ended, said to the person: 0 when it succeeded or is still
    /// queued (without waiting), 1 when it failed, with its error and the last lines of its log.
    /// </summary>
    private int Outcome(JsonNode done, bool json, string succeeded)
    {
        if (json) Out.WriteLine(done.ToJsonString(Indented));
        var status = Opt(done, "status");
        if (done["still_running"]?.GetValue<bool>() == true)
        {
            Err.WriteLine(Opt(done, "hint") ?? Opt(done, "message") ?? "It's still running after 10 minutes.");
            return ExitCodes.Ok;
        }
        if (status is null && done["changed"] is { } changed)
        {
            // An image app's change: changed says whether it took.
            if (!json) Err.WriteLine(Opt(done, "message") ?? succeeded);
            return changed.GetValue<bool>() ? ExitCodes.Ok : ExitCodes.Failed;
        }
        if (done["finished"]?.GetValue<bool>() != true)
        {
            if (!json) Err.WriteLine(Opt(done, "message") ?? $"Deploy #{done["deployment_id"]} is {status?.ToLowerInvariant() ?? "queued"}.");
            return ExitCodes.Ok;
        }
        if (status == "Succeeded")
        {
            if (!json) Err.WriteLine($"Deploy #{done["deployment_id"]} succeeded. {succeeded}");
            return ExitCodes.Ok;
        }
        if (!json)
        {
            Err.WriteLine($"Deploy #{done["deployment_id"]} {status?.ToLowerInvariant() ?? "failed"}{(Opt(done, "error") is { } e ? ": " + e : ".")}");
            foreach (var line in done["log_tail"]?.AsArray().Select(l => l?.GetValue<string>()).TakeLast(15) ?? []) Err.WriteLine("  " + line);
        }
        return ExitCodes.Failed;
    }

    // ---- Little helpers ----

    internal static string Str(JsonNode? node, string name) =>
        node?[name] is { } value && value.GetValueKind() is JsonValueKind.String ? value.GetValue<string>()
        : node?[name] is { } other ? other.ToJsonString()
        : "";

    internal static string? Opt(JsonNode? node, string name) =>
        node?[name] is { } value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>"just now", "5 minutes ago", "3 hours ago", "2 days ago".</summary>
    internal static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var span = now - at;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return Plural((int)span.TotalMinutes, "minute") + " ago";
        if (span < TimeSpan.FromHours(48)) return Plural((int)span.TotalHours, "hour") + " ago";
        return Plural((int)span.TotalDays, "day") + " ago";
    }

    private static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    private string FullPath(string path) => Path.GetFullPath(path, host.CurrentDirectory);
}

/// <summary>Opens an address in the person's browser, the way each system does it.</summary>
public static class Browser
{
    public static bool Open(string url)
    {
        try
        {
            var start = OperatingSystem.IsWindows() ? new ProcessStartInfo(url) { UseShellExecute = true }
                : OperatingSystem.IsMacOS() ? new ProcessStartInfo("open", [url])
                : new ProcessStartInfo("xdg-open", [url]);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
