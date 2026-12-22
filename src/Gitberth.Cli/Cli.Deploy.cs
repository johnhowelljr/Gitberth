using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gitberth.Cli;

public sealed partial class Cli
{
    /// <summary>
    /// gitberth deploy [folder]: the folder packed (without what the build makes again) and uploaded, to a new site by
    /// default (or --name's, or the one at --replace's address), or as a new version of an uploaded app with --app (a new
    /// app when none has the name, which takes an Admin token). Waits for a deploy the upload starts, and prints the address.
    /// </summary>
    private async Task<int> DeployAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("deploy", words,
            [new("app", TakesValue: true), new("name", TakesValue: true), new("domain", TakesValue: true), new("replace", TakesValue: true), new("no-wait"), new("json")], 1);
        if (a.Has("app") && (a.Has("name") || a.Has("domain") || a.Has("replace")))
            throw CliException.Usage("--app sends the folder to an app: --name, --domain and --replace are for sites.");
        if (a.Has("replace") && (a.Has("name") || a.Has("domain")))
            throw CliException.Usage("--replace names the site by its address already: leave --name and --domain out.");
        var folder = FullPath(a.At(0) ?? ".");
        if (!Directory.Exists(folder)) throw CliException.Usage($"There's no folder {a.At(0) ?? "."}.");
        var api = Api();
        var packed = FolderArchive.Pack(folder, host.TempDir);
        try
        {
            if (packed.Files == 0) throw new CliException(ExitCodes.Failed, $"{a.At(0) ?? "The folder"} has nothing to upload.");
            Err.WriteLine($"Uploading {packed.Files} file{(packed.Files == 1 ? "" : "s")} ({Size(packed.Bytes)}) from {folder}…");
            if (packed.LeftOut.Count > 0) Err.WriteLine($"Left out, as New app's upload leaves them: {string.Join(", ", packed.LeftOut.Take(8))}{(packed.LeftOut.Count > 8 ? ", …" : "")}.");
            var wait = a.Has("no-wait") ? "" : "wait=true";
            if (a.Value("app") is { } app)
                return await DeployAppAsync(api, app, packed, wait, a.Has("json"), ct);
            string path;
            if (a.Value("replace") is { } replace) path = "/api/v1/sites" + Query(("replace", replace), ("wait", wait.Length > 0 ? "true" : null));
            else if (a.Value("name") is { } name) path = "/api/v1/sites/" + Uri.EscapeDataString(name) + Query(("domain", a.Value("domain")), ("wait", wait.Length > 0 ? "true" : null));
            else path = "/api/v1/sites" + Query(("domain", a.Value("domain")), ("wait", wait.Length > 0 ? "true" : null));
            JsonNode put;
            try
            {
                put = await api.UploadAsync(path, packed.Archive, packed.FileName, ct);
            }
            catch (CliException ex) when (ex.ExitCode == ExitCodes.Failed && ex.Message.StartsWith("Sites have no domain", StringComparison.Ordinal))
            {
                throw new CliException(ExitCodes.Failed, ex.Message + " Or send the folder to an app: gitberth deploy --app <name>.");
            }
            if (a.Has("json"))
            {
                Out.WriteLine(put.ToJsonString(Indented));
                return put["deploy"] is JsonObject d && d["status"]?.GetValue<string>() is { } s && s != "Succeeded" && d["finished"]?.GetValue<bool>() == true ? ExitCodes.Failed : ExitCodes.Ok;
            }
            var site = put["site"];
            Err.WriteLine(Opt(put, "message") ?? (put["unchanged"]?.GetValue<bool>() == true ? "It held what the site serves already." : "The site is up."));
            if (put["deploy"] is JsonObject deploy && Outcome(deploy, false, "") != ExitCodes.Ok) return ExitCodes.Failed;
            Out.WriteLine(Opt(site, "address") ?? Str(site, "name"));
            if (a.Value("replace") is null && a.Value("name") is null && put["created"]?.GetValue<bool>() == true && Opt(site, "address") is { } address)
                Err.WriteLine($"Its next version: gitberth deploy --replace {address.Replace("https://", "", StringComparison.Ordinal)}");
            return ExitCodes.Ok;
        }
        finally
        {
            File.Delete(packed.Archive);
        }
    }

    private async Task<int> DeployAppAsync(GitberthApi api, string app, PackedFolder packed, string wait, bool json, CancellationToken ct)
    {
        var put = await api.UploadAsync("/api/v1/apps/" + Uri.EscapeDataString(app) + "/upload" + (wait.Length > 0 ? "?" + wait : ""), packed.Archive, packed.FileName, ct);
        if (json)
        {
            Out.WriteLine(put.ToJsonString(Indented));
            return put["deploy"] is JsonObject d && d["finished"]?.GetValue<bool>() == true && d["status"]?.GetValue<string>() != "Succeeded" ? ExitCodes.Failed : ExitCodes.Ok;
        }
        var title = Opt(put, "app") ?? app;
        Err.WriteLine(put["created"]?.GetValue<bool>() == true ? $"Made the app {title} from the folder." : $"Uploaded a new version of {title}.");
        if (put["deploy"] is not JsonObject deploy)
        {
            Err.WriteLine(Opt(put, "message") ?? $"Deploy #{put["deployment_id"]} is queued.");
            return ExitCodes.Ok;
        }
        var outcome = Outcome(deploy, false, "");
        if (outcome != ExitCodes.Ok || deploy["finished"]?.GetValue<bool>() != true) return outcome;
        var view = await api.ToolAsync("get_app", new JsonObject { ["app"] = Opt(put, "key") ?? title }, ct);
        Out.WriteLine(WebAddress(view) ?? Str(view, "page"));
        return ExitCodes.Ok;
    }

    private static string Query(params (string Name, string? Value)[] pairs)
    {
        var given = pairs.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}").ToList();
        return given.Count == 0 ? "" : "?" + string.Join('&', given);
    }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / 1024.0 / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1024.0 / 1024 / 1024).ToString("0.##", CultureInfo.InvariantCulture) + " GB",
    };

    /// <summary>
    /// gitberth env pull [file] --app NAME: the app's variables for production (or --environment preview, or one of the app's
    /// environments by its name: staging) into .env.local.
    /// The values Gitberth keeps secret come only with an Admin token (each such read is in Gitberth's audit log); with any
    /// other they're comments that say so.
    /// </summary>
    private async Task<int> EnvPullAsync(List<string> words, CancellationToken ct)
    {
        var a = CliArgs.Parse("env pull", words,
            [new("app", TakesValue: true), new("environment", 'e', true), new("yes", 'y'), new("no-secrets"), new("json")], 1);
        var app = a.Value("app") ?? throw CliException.Usage("Say which app's variables to pull: gitberth env pull --app <name>.");
        var environment = (a.Value("environment") ?? "production").Trim().ToLowerInvariant() switch
        {
            "production" or "prod" => "production",
            "preview" or "previews" => "preview",
            "development" or "dev" => throw CliException.Usage("Gitberth has no development environment: pull production's, preview's, or one of the app's environments (staging)."),
            // One of the app's environments that last, by its name (Gitberth says when the app has none of that name).
            var other when other.Length is > 0 and <= 20 && char.IsAsciiLetterLower(other[0]) && other.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') => other,
            var other => throw CliException.Usage($"--environment is production, preview, or the name of one of the app's environments (staging), not {other}."),
        };
        var file = FullPath(a.At(0) ?? ".env.local");
        var signIn = Config.Resolve();
        var api = Api(signIn);
        var who = await WhoAsync(api, ct);
        var admin = Str(who, "access") == "Admin";
        var withSecrets = admin && !a.Has("no-secrets");
        var path = $"/api/v1/apps/{Uri.EscapeDataString(app)}/env?environment={environment}" + (withSecrets ? "&secrets=true" : "");
        var env = await api.GetAsync(path, ct);
        if (a.Has("json"))
        {
            Out.WriteLine(env.ToJsonString(Indented));
            return ExitCodes.Ok;
        }
        var entries = env["variables"]?.AsArray().OfType<JsonNode>()
            .Select(v => new EnvEntry(Str(v, "name"), v["value"] is { } value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null))
            .ToList() ?? [];
        var title = Opt(env, "app") ?? app;
        if (File.Exists(file) && !a.Has("yes"))
        {
            if (!T.Interactive) throw new CliException(ExitCodes.Failed, $"{a.At(0) ?? ".env.local"} is there already: pass --yes to replace it.");
            Err.Write($"Replace {a.At(0) ?? ".env.local"}? [y/N] ");
            if (T.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                Err.WriteLine("Nothing was written.");
                return ExitCodes.Failed;
            }
        }
        var header = new[]
        {
            $"{title}'s variables for {environment}, from Gitberth at {signIn.Url}, pulled by gitberth env pull on {host.Now():yyyy-MM-dd HH:mm} UTC.",
            "Values Gitberth keeps secret are in this file only when an Admin token pulled them: keep it out of Git.",
        };
        CliConfig.WritePrivate(file, DotEnv.Write(entries, header));
        var pulled = entries.Count(e => e.Value is not null);
        Err.WriteLine($"Pulled {pulled} variable{(pulled == 1 ? "" : "s")} of {title} ({environment}) into {a.At(0) ?? ".env.local"}.");
        var missing = entries.Where(e => e.Value is null).Select(e => e.Name).ToList();
        if (missing.Count > 0)
        {
            Err.WriteLine(admin
                ? $"Left out {missing.Count} secret variable{(missing.Count == 1 ? "" : "s")} ({string.Join(", ", missing)}), as --no-secrets asked."
                : $"Left out {missing.Count} secret variable{(missing.Count == 1 ? "" : "s")} ({string.Join(", ", missing)}): the token {Str(who, "token")} has {Str(who, "access")} access, and only an Admin token reads secret values.");
        }
        return ExitCodes.Ok;
    }
}
