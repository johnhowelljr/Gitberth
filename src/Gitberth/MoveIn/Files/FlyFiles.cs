using System.Globalization;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Detection;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// Fly.io's file in a repo, in Move in's model: fly.toml. Each of its process groups ([processes]: a name and its command;
/// none: one group, app, that runs the image's own command) becomes an app running that command (its start command, and
/// BuildSettings.Process): one that [http_service] or [[services]] serves is a web app (their internal_port its port, their
/// HTTP check's path its health path; other apps reached it by app.internal or app.flycast), any other a worker. [build]
/// dockerfile is the Dockerfile it's built with (an image in [build] is run as it is), [build.args] build-time variables,
/// [env] its variables, [deploy] release_command the main app's release command, [[mounts]] its volumes (made empty: their
/// files are copied by hand); primary_region is listed, [[vm]] sizes, buildpacks, statics and files are notes. Fly's
/// secrets aren't in the file: the review asks for them. Pure: the file's text in, <see cref="HostFiles"/> out.
/// <see cref="FlySource"/> reads the config an app was deployed with (the same keys, as JSON: <see cref="FromJson"/>) and its
/// machines by the same rules (<see cref="AppName"/>, <see cref="PrivateHosts"/>, <see cref="Volume"/>, <see cref="Shell"/>).
/// </summary>
public static class FlyFiles
{
    /// <summary>The process group a Fly app runs when nothing names another: the image's own command.</summary>
    internal const string DefaultGroup = "app";

    /// <summary>The port Fly sends a service's traffic to when fly.toml gives none.</summary>
    internal const int DefaultPort = 8080;

    /// <summary>
    /// What a repo's fly.toml says (null when the repo hasn't it), for an app called <paramref name="name"/> when the file
    /// names none: an app for each process group, its variables, and notes.
    /// </summary>
    public static HostFiles Read(string name, string? flyToml)
    {
        if (string.IsNullOrWhiteSpace(flyToml)) return new HostFiles();
        var config = Toml.Parse(flyToml);
        if (config.Count == 0)
        {
            var files = new HostFiles();
            files.Notes.Add(Cant("fly.toml isn't TOML Gitberth can read, so nothing in it comes over."));
            return files;
        }
        return FromConfig(config, name, "fly.toml");
    }

    /// <summary>
    /// A Fly config read (fly.toml, or the config an app was deployed with: <paramref name="from"/> says which, for the
    /// notes): an app for each process group, the main one first.
    /// </summary>
    internal static HostFiles FromConfig(Dictionary<string, object?> config, string name, string from)
    {
        var files = new HostFiles();
        var app = Str(config, "app") ?? name;
        var processes = Processes(config);
        var groups = processes.Count > 0 ? processes.Keys.ToList() : [DefaultGroup];
        var defaultGroup = DefaultGroupOf(groups);
        var http = Toml.Table(config, "http_service");
        var services = Tables(config, "services");
        var build = Toml.Table(config, "build");
        var image = Str(build, "image");
        var dockerfile = image is null ? Dockerfile(config) : null;
        var region = Str(config, "primary_region");

        bool HttpServes(string g) => http is not null && Applies(Texts(http, "processes"), g, defaultGroup);
        List<Dictionary<string, object?>> ServicesOf(string g) => services.Where(s => Applies(Texts(s, "processes"), g, defaultGroup)).ToList();
        bool Served(string g) => HttpServes(g) || ServicesOf(g).Count > 0;
        var main = Served(defaultGroup) ? defaultGroup : groups.FirstOrDefault(Served) ?? defaultGroup;

        foreach (var group in groups.OrderBy(g => g == main ? 0 : 1))
        {
            var notes = new List<MoveNote>();
            var web = Served(group);
            var own = ServicesOf(group);
            var command = processes.GetValueOrDefault(group) ?? (group == defaultGroup ? ExperimentalCommand(config) : null);
            var service = new MoveService
            {
                Key = group,
                Name = AppName(app, group, group == main),
                Role = web ? ServiceRole.Web : ServiceRole.Worker,
                Code = image is not null ? new MoveCode(null, Image: image) : new MoveCode(null),
                Build = new BuildSettings { StartCommand = command, Process = command is null ? null : group, DockerfilePath = dockerfile }.Normalized(),
                Port = web ? (HttpServes(group) ? (int?)Long(http, "internal_port") ?? DefaultPort : WebPort(own)) : null,
                HealthPath = web ? HealthPath(HttpServes(group) ? http : null, own, Toml.Table(config, "checks"), group, defaultGroup) : null,
                Region = region,
                Notes = notes,
            };
            if (web) service.PrivateHosts.AddRange(PrivateHosts(app, group, groups.Count > 1, group == main));

            foreach (var mount in Tables(config, "mounts").Where(m => Applies(Texts(m, "processes"), group, defaultGroup)))
                if (Volume(Str(mount, "destination"), SizeGb(Toml.Get(mount, "initial_size")), Str(mount, "source"), notes) is { } volume)
                    service.Volumes.Add(volume);
            if (Tables(config, "vm").Where(v => Applies(Texts(v, "processes"), group, defaultGroup)).Select(SizeWords).OfType<string>().FirstOrDefault() is { } size)
                notes.Add(Info($"{from} sizes its machines {size}: here it runs with what the server has (its settings can limit it)."));
            if (web && AutoStops(HttpServes(group) ? Toml.Get(http, "auto_stop_machines") : null, own.Select(s => Toml.Get(s, "auto_stop_machines"))))
                notes.Add(Info(AutoStopNote));
            foreach (var s in own.Where(s => !IsHttp(s)))
                notes.Add(Cant($"{from} opens {PortsWords(s)} to the internet for it ({Str(s, "protocol") ?? "tcp"}): an app here takes web traffic from the internet, so that doesn't come over. Open the port in the app's settings for the LAN if it's needed."));

            foreach (var (key, value) in Toml.Table(config, "env") ?? [])
                if (Text(value) is { } text) service.Variables.Add(MoveVariables.Make(key, text, note: $"From {from}."));
            foreach (var (key, value) in Toml.Table(build, "args") ?? [])
                if (Text(value) is { } text && service.Variables.All(v => v.Key != key))
                    service.Variables.Add(MoveVariables.Make(key, text, note: $"A build argument in {from} ([build.args]).", buildTime: true));
            files.Services.Add(service);
        }

        if (ReleaseCommand(config) is { } release && files.Services.Count > 0) files.Services[0].ReleaseCommand = release;
        if (image is not null)
            files.Notes.Add(Info($"{from} runs the image {image} as it is, with no build: it comes over as an image app. Give it a repo instead to build it from code."));
        files.Notes.AddRange(BuildNotes(build, from));
        foreach (var s in Tables(config, "statics"))
            if (Str(s, "url_prefix") is { } prefix)
                files.Notes.Add(Cant(StaticsNote(Str(s, "guest_path"), prefix, from)));
        var written = Tables(config, "files").Select(f => Str(f, "guest_path")).OfType<string>().ToList();
        if (written.Count > 0) files.Notes.Add(Cant(FilesNote(written, from)));
        if (from == "fly.toml")
            files.Notes.Add(Info("Fly's secrets aren't in fly.toml (fly secrets list names them): add each one to its app here."));
        return files;
    }

    // ---- what Fly's API and fly.toml share ----

    /// <summary>The app a process group becomes: the main one keeps the Fly app's own name, any other adds its group's (shop-worker).</summary>
    internal static string AppName(string app, string group, bool main) => main ? app : $"{app}-{group}";

    /// <summary>
    /// The process group a section without its own processes list serves: app when there's one called that, else the first
    /// by name (as flyctl picks it).
    /// </summary>
    internal static string DefaultGroupOf(IEnumerable<string> groups)
    {
        var all = groups.ToList();
        return all.Contains(DefaultGroup) ? DefaultGroup : all.Order(StringComparer.Ordinal).FirstOrDefault() ?? DefaultGroup;
    }

    /// <summary>Whether a section (a service, a check, a mount) serves <paramref name="group"/>: it names it, or names none and it's the default group.</summary>
    internal static bool Applies(IReadOnlyList<string> processes, string group, string defaultGroup) =>
        processes.Count == 0 ? group == defaultGroup : processes.Contains(group);

    /// <summary>
    /// The names other apps reached a process group by on Fly's private network: the app's own (app.flycast through Fly's
    /// proxy, app.internal straight to its machines) for the main group, and the group's (worker.process.app.internal) when
    /// the app has several.
    /// </summary>
    internal static List<string> PrivateHosts(string app, string group, bool several, bool main)
    {
        var a = app.ToLowerInvariant();
        var hosts = new List<string>();
        if (main) hosts.AddRange([$"{a}.flycast", $"{a}.internal"]);
        if (several) hosts.Add($"{group.ToLowerInvariant()}.process.{a}.internal");
        return hosts;
    }

    /// <summary>A volume as the app's, made empty: a note says its files are copied by hand.</summary>
    internal static MoveVolume? Volume(string? path, int? sizeGb, string? name, List<MoveNote> notes)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var size = sizeGb is > 0 ? sizeGb : null;
        notes.Add(Step($"Fly's volume{(string.IsNullOrWhiteSpace(name) ? "" : " " + name.Trim())} at {path.Trim()}{(size is null ? "" : $" ({size} GB)")} comes over as an empty volume: " +
            "its files don't. Copy them by hand (fly ssh sftp get from a machine of the app, then into the app's volume here) before the app needs them."));
        return new MoveVolume(path.Trim(), size, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    /// <summary>A size as fly.toml writes it (10, "10gb", "500mb", "1tb") in whole GB, rounded up; null for none.</summary>
    internal static int? SizeGb(object? size)
    {
        switch (size)
        {
            case long gb:
                return gb is > 0 and <= int.MaxValue ? (int)gb : null;
            case double d:
                return d > 0 && d <= int.MaxValue ? (int)Math.Ceiling(d) : null;
            case string text:
                var t = text.Trim().ToLowerInvariant().Replace(" ", "");
                var unit = t.TrimStart("0123456789.".ToCharArray());
                if (!double.TryParse(t[..^unit.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
                var inGb = unit switch
                {
                    "" or "g" or "gb" or "gib" => n,
                    "m" or "mb" or "mib" => n / 1024,
                    "t" or "tb" or "tib" => n * 1024,
                    _ => -1,
                };
                return inGb > 0 && inGb <= int.MaxValue ? (int)Math.Ceiling(inGb) : null;
            default:
                return null;
        }
    }

    /// <summary>A command as one line a shell runs (["bin/rails", "server"] → bin/rails server), each word quoted when it needs it.</summary>
    internal static string Shell(IEnumerable<string> words) =>
        string.Join(' ', words.Select(w => w.Length > 0 && w.All(c => char.IsAsciiLetterOrDigit(c) || "_@%+=:,./-".Contains(c)) ? w : "'" + w.Replace("'", "'\\''") + "'"));

    /// <summary>The process groups and their commands ([processes]), in the file's order; empty when it names none.</summary>
    internal static Dictionary<string, string> Processes(Dictionary<string, object?>? config)
    {
        var processes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, value) in Toml.Table(config, "processes") ?? [])
            if (group.Trim().Length > 0 && Text(value) is { } command) processes[group.Trim()] = command;
        return processes;
    }

    /// <summary>[deploy] release_command: run once before each new version starts.</summary>
    internal static string? ReleaseCommand(Dictionary<string, object?>? config) => Str(Toml.Table(config, "deploy"), "release_command");

    /// <summary>[build] dockerfile, relative to the app's folder (fly.toml's); null for the usual ./Dockerfile.</summary>
    internal static string? Dockerfile(Dictionary<string, object?>? config)
    {
        var file = VercelSource.Folder(Str(Toml.Table(config, "build"), "dockerfile"));
        return file is null or "Dockerfile" ? null : file;
    }

    /// <summary>A config as JSON (Fly's deployed one: fly.toml's keys) in the shape <see cref="Toml.Parse"/> gives, so it's read by the same rules.</summary>
    internal static Dictionary<string, object?> FromJson(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object ? (Dictionary<string, object?>)Value(config)! : new Dictionary<string, object?>(StringComparer.Ordinal);

    private static object? Value(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Aggregate(new Dictionary<string, object?>(StringComparer.Ordinal), (d, p) =>
        {
            d[p.Name] = Value(p.Value);
            return d;
        }),
        JsonValueKind.Array => e.EnumerateArray().Select(Value).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var n) ? n : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>What an app that Fly stopped when idle comes over as.</summary>
    internal const string AutoStopNote =
        "Fly stopped its machines when no requests came and started them on the next one: here it runs all the time.";

    /// <summary>Fly's [[statics]]: files Fly served from the image itself, which the app here serves (or doesn't).</summary>
    internal static string StaticsNote(string? path, string prefix, string from) =>
        $"{from} has Fly serve {(string.IsNullOrWhiteSpace(path) ? "files from the image" : path.Trim())} at {prefix} itself: here the app serves its own files, so check it serves those, or that address answers nothing.";

    /// <summary>Fly's [[files]]: files written into each machine, which don't come over.</summary>
    internal static string FilesNote(IReadOnlyList<string> paths, string from) =>
        $"{from} writes {(paths.Count == 1 ? "a file" : "files")} into its machines ({RenderFiles.Words(paths)}): that doesn't come over. Put what {(paths.Count == 1 ? "it holds" : "they hold")} in the repo or in variables.";

    // ---- reading the config ----

    // The command [experimental] gives the default group: exec, or entrypoint and cmd.
    private static string? ExperimentalCommand(Dictionary<string, object?> config)
    {
        var experimental = Toml.Table(config, "experimental");
        var exec = Texts(experimental, "exec");
        if (exec.Count > 0) return Shell(exec);
        var words = Texts(experimental, "entrypoint").Concat(Texts(experimental, "cmd")).ToList();
        return words.Count > 0 ? Shell(words) : null;
    }

    // The port of a group's [[services]]: the one that takes web traffic (an http or tls handler), else the first.
    private static int? WebPort(IReadOnlyList<Dictionary<string, object?>> services) =>
        services.Where(IsHttp).Concat(services).Select(s => (int?)Long(s, "internal_port")).FirstOrDefault(p => p is > 0 and < 65536);

    // A service that takes web traffic: one of its ports has an http or tls handler.
    private static bool IsHttp(Dictionary<string, object?> service) =>
        Str(service, "protocol") is null or "tcp" && Tables(service, "ports").Any(p => Texts(p, "handlers").Any(h => h is "http" or "tls"));

    private static string PortsWords(Dictionary<string, object?> service)
    {
        var ports = Tables(service, "ports").Select(p => Long(p, "port") is { } port ? port.ToString(CultureInfo.InvariantCulture)
            : Long(p, "start_port") is { } start ? $"{start}-{Long(p, "end_port")}" : null).OfType<string>().ToList();
        return ports.Count == 0 ? $"its port {Long(service, "internal_port")}" : ports.Count == 1 ? $"port {ports[0]}" : $"ports {RenderFiles.Words(ports)}";
    }

    // The path of the first HTTP check of a group: [http_service]'s, its [[services]]' http_checks, else a top-level [checks.x] of its.
    private static string? HealthPath(Dictionary<string, object?>? http, IReadOnlyList<Dictionary<string, object?>> services, Dictionary<string, object?>? checks,
        string group, string defaultGroup)
    {
        var candidates = Tables(http, "checks").Concat(services.SelectMany(s => Tables(s, "http_checks")))
            .Concat((checks ?? []).Values.OfType<Dictionary<string, object?>>().Where(c => Str(c, "type") == "http" && Applies(Texts(c, "processes"), group, defaultGroup)));
        return candidates.Select(c => Str(c, "path")).FirstOrDefault(p => p is not null && p.StartsWith('/'));
    }

    // auto_stop_machines: "stop" or "suspend" (true in older files) stops idle machines.
    private static bool AutoStops(object? http, IEnumerable<object?> services) =>
        services.Prepend(http).Any(v => v is true || v is string s && s.Trim() is "stop" or "suspend" or "true");

    // [[vm]] as words: shared-cpu-2x with 1gb.
    private static string? SizeWords(Dictionary<string, object?> vm)
    {
        var size = Str(vm, "size") ?? (Long(vm, "cpus") is { } cpus ? $"{Str(vm, "cpu_kind") ?? "shared"}-cpu-{cpus}x" : null);
        var memory = Str(vm, "memory");
        if (memory is not null && long.TryParse(memory, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb)) memory = $"{mb} MB";
        return size is null && memory is null ? null : size is null ? $"with {memory}" : memory is null ? size : $"{size} with {memory}";
    }

    // [build]: buildpacks and a Dockerfile stage, which Gitberth's build doesn't take.
    private static IEnumerable<MoveNote> BuildNotes(Dictionary<string, object?>? build, string from)
    {
        if (Str(build, "builder") is not null || Texts(build, "buildpacks").Count > 0)
            yield return Info($"{from} builds it with buildpacks{(Str(build, "builder") is { } b ? $" ({b})" : "")}: Gitberth finds the language itself, so they aren't used here.");
        if (Str(build, "build-target") is { } target)
            yield return Cant($"{from} builds its Dockerfile's {target} stage: Gitberth builds a Dockerfile's last stage, so put that stage last (or give the app a Dockerfile that ends with it).");
    }

    // ---- reading values ----

    /// <summary>A value as text: strings as they are, numbers and true or false written out; null for anything else.</summary>
    internal static string? Text(object? value) => value switch
    {
        string s => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => null,
    };

    private static string? Str(Dictionary<string, object?>? table, string key) => Text(Toml.Get(table, key)) is { } s && s.Trim().Length > 0 ? s.Trim() : null;

    private static long? Long(Dictionary<string, object?>? table, string key) => Toml.Get(table, key) switch
    {
        long l => l,
        double d => (long)d,
        string s when long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    // An array of tables ([[mounts]]), or one table written alone ([mounts]).
    private static List<Dictionary<string, object?>> Tables(Dictionary<string, object?>? table, string key) => Toml.Get(table, key) switch
    {
        List<object?> list => list.OfType<Dictionary<string, object?>>().ToList(),
        Dictionary<string, object?> one => [one],
        _ => [],
    };

    // A list of texts, or one text alone.
    private static List<string> Texts(Dictionary<string, object?>? table, string key) => Toml.Get(table, key) switch
    {
        List<object?> list => list.Select(Text).OfType<string>().ToList(),
        string s => [s],
        _ => [],
    };

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
