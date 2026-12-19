using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Git;
using Gitberth.MoveIn.Hosts;
using Gitberth.Security;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// Heroku's files in a repo, in Move in's model. The Procfile has a "type: command" line for each process type: web serves
/// HTTP and becomes a web app, release runs before each new version (the release command), any other runs with no port and
/// becomes a worker; each app runs its own line (BuildSettings.Process), so the repo's Procfile stays what starts it.
/// app.json adds its variables (a value, a description, one Heroku generates, one it asks for), add-ons (Heroku Postgres
/// and Redis become new, empty databases; Scheduler a step; any other a note), formation, scripts and buildpacks.
/// heroku.yml is only noted. Pure: the files' text in, <see cref="HostFiles"/> out. <see cref="HerokuSource"/> makes its
/// apps by the same rules (<see cref="AppName"/>, <see cref="Role"/>, <see cref="DatastoreOf"/>, <see cref="BuildpackNotes"/>).
/// </summary>
public static partial class HerokuFiles
{
    /// <summary>The app a process type becomes: web keeps the Heroku app's own name, any other adds its type (shop-worker).</summary>
    public static string AppName(string app, string type) => type == "web" ? app : $"{app}-{type}";

    /// <summary>web serves HTTP (only to other apps when Heroku routed it internally); every other process type runs with no port.</summary>
    public static ServiceRole Role(string type, bool internalOnly = false) =>
        type != "web" ? ServiceRole.Worker : internalOnly ? ServiceRole.Private : ServiceRole.Web;

    /// <summary>The Procfile's process types with their commands, in its order (a type's first line wins), read as a deploy reads it.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Processes(string? procfile) =>
        procfile is null ? [] : Procfile.Parse(procfile)?.Processes.ToList() ?? [];

    /// <summary>
    /// The add-on services Move in makes a database for: Heroku Postgres, and Heroku Key-Value Store (Redis, whose add-on is
    /// still called heroku-redis). Null for any other.
    /// </summary>
    public static DatastoreKind? DatastoreOf(string? addonService) => addonService switch
    {
        "heroku-postgresql" => DatastoreKind.Postgres,
        "heroku-redis" or "heroku-key-value-store" => DatastoreKind.Redis,
        _ => null,
    };

    /// <summary>What a Docker-built Heroku app (stack container, heroku.yml) comes over as.</summary>
    public const string DockerNote =
        "Heroku built it with Docker (heroku.yml): Gitberth builds the repo's Dockerfile too, but doesn't read heroku.yml. If it names " +
        "another Dockerfile, or run and release commands, set them in the app's Build and start.";

    /// <summary>
    /// Notes on the buildpacks Heroku built with: its own language ones (heroku/nodejs, heroku/python…) aren't needed, as
    /// Gitberth finds the language itself; any other added something Gitberth's build doesn't (system packages, a browser,
    /// a tool), which doesn't come over.
    /// </summary>
    public static List<MoveNote> BuildpackNotes(IEnumerable<string> buildpacks)
    {
        var all = buildpacks.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).Distinct().ToList();
        var language = all.Where(IsLanguageBuildpack).ToList();
        var others = all.Except(language).ToList();
        var notes = new List<MoveNote>();
        if (language.Count > 0)
            notes.Add(new(NoteKind.Info, $"Heroku built it with {Words(language)}: Gitberth finds the language itself, so {(language.Count == 1 ? "it isn't" : "they aren't")} needed here."));
        if (others.Count > 0)
            notes.Add(new(NoteKind.Cant, $"{(others.Count == 1 ? "The buildpack" : "The buildpacks")} {Words(others)} added what Gitberth's build doesn't (system packages, tools): it doesn't come over. If the app needs it, give the repo a Dockerfile that installs it."));
        return notes;
    }

    // Heroku's own language buildpacks, by name (heroku/ruby) or by their GitHub repo or registry address.
    [GeneratedRegex(@"^(heroku/|https://github\.com/heroku/heroku-buildpack-|https://buildpack-registry\.s3\.amazonaws\.com/buildpacks/heroku/)(nodejs|python|ruby|php|go|java|gradle|scala|clojure|jvm|dotnet|procfile)(\.git|\.tgz)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageBuildpack();

    private static bool IsLanguageBuildpack(string buildpack) => LanguageBuildpack().IsMatch(buildpack);

    // ---- a repo's files ----

    /// <summary>
    /// What a repo's Procfile, app.json and heroku.yml say (any of them null when the repo hasn't it), for an app called
    /// <paramref name="name"/>: an app for each process type (app.json's formation adds how many dynos and which size; one
    /// with none is left out), the release command, app.json's variables on each app, its Heroku Postgres and Redis as new
    /// empty databases, and notes for the rest.
    /// </summary>
    public static HostFiles Read(string name, string? procfile, string? appJson = null, string? herokuYml = null)
    {
        var files = new HostFiles();
        var processes = Processes(procfile);
        if (procfile is not null && processes.Count == 0)
            files.Notes.Add(Info("The Procfile has no line Gitberth can read (type: command): Gitberth finds how the app starts itself."));
        var json = AppJson(appJson, files.Notes);
        var repo = RepoUrl(json?.Text("repository"));
        var formation = json?.Child("formation");

        // The process types: the Procfile's, and a web one app.json's formation runs with the buildpack's own command.
        var types = processes.Select(p => p.Key).Where(t => t != "release").ToList();
        if (formation is { } f)
            foreach (var t in f.EnumerateObject().Select(p => p.Name).Where(t => t != "release" && !types.Contains(t)))
                if (t == "web") types.Insert(0, t);
                else files.Notes.Add(Cant($"app.json's formation runs {t}, which the Procfile has no line for: it doesn't come over."));
        if (types.Count == 0) types.Add("web");
        foreach (var type in types.OrderBy(t => t == "web" ? 0 : 1))
        {
            var line = processes.FirstOrDefault(p => p.Key == type).Value;
            var spec = formation?.Child(type);
            var quantity = spec?.Number("quantity") is { } q ? (int)q : (int?)null;
            var notes = new List<MoveNote>();
            if (quantity == 0) notes.Add(Info("app.json's formation runs none of it (0 dynos): it's left out unless you tick it."));
            else if (spec?.Text("size") is { Length: > 0 } size) notes.Add(Info($"app.json's formation runs {Dynos(quantity ?? 1, size)} of it on Heroku{(quantity > 1 ? ": it runs once here" : "")}."));
            files.Services.Add(new MoveService
            {
                Key = type,
                Name = AppName(name, type),
                Role = Role(type),
                Code = new MoveCode(repo),
                // A web process without a Procfile line is the buildpack's: detection finds how it starts, as before.
                Build = new BuildSettings { Process = line is null ? null : type },
                Instances = quantity,
                Include = quantity != 0,
                Notes = notes,
            });
        }
        if (processes.FirstOrDefault(p => p.Key == "release").Value is { } release)
            (files.Services.FirstOrDefault(s => s.Key == "web") ?? files.Services[0]).ReleaseCommand = release;

        if (json is { } app)
        {
            var variables = Variables(app.Child("env"), files.Notes);
            foreach (var service in files.Services) service.Variables.AddRange(variables.Select(Copy));
            AddOns(app, files);
            files.Notes.AddRange(BuildpackNotes(app.Items("buildpacks").Select(b => b.Text("url") ?? "")));
            if (app.Text("stack") == "container") files.Notes.Add(Info(DockerNote));
            Scripts(app.Child("scripts"), files.Notes);
            if (app.Child("environments") is { } environments && environments.EnumerateObject().Any())
                files.Notes.Add(Info($"app.json's environments ({string.Join(", ", environments.EnumerateObject().Select(e => e.Name))}) are settings for Heroku CI and review apps: they aren't used here."));
        }
        if (herokuYml is not null && json?.Text("stack") != "container") files.Notes.Add(Info(DockerNote));
        return files;
    }

    // app.json's object; null when there's none, or (with a note) when it isn't JSON.
    private static JsonElement? AppJson(string? text, List<MoveNote> notes)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
        }
        notes.Add(Cant("app.json isn't a JSON object Gitberth can read, so its variables, add-ons and formation don't come over."));
        return null;
    }

    /// <summary>app.json's repository as a plain https URL when it's on GitHub, GitLab or Bitbucket; null for anything else.</summary>
    internal static string? RepoUrl(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository) || !RepoUrls.TryParse(repository, GitLabRepoRef.DefaultInstance, out var repo, out _) || repo is null) return null;
        return GitHostWords.WebUrl(repo.AppOwner, repo.AppRepo, GitLabRepoRef.DefaultInstance);
    }

    // app.json's env: a value (text, or an object with one), one Heroku generates (a new random secret here too), one it asks
    // for when the app is made (a box to type it in; an optional one left out unless it's given).
    private static List<MoveVariable> Variables(JsonElement? env, List<MoveNote> notes)
    {
        var list = new List<MoveVariable>();
        if (env is not { } e) return list;
        foreach (var p in e.EnumerateObject())
        {
            var key = p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object)
            {
                var spec = p.Value;
                var description = spec.Text("description") is { Length: > 0 } d ? d.Trim().TrimEnd('.') : null;
                if (spec.Text("generator") == "secret")
                    list.Add(MoveVariables.Make(key, NewSecret(), secret: true, note: "A new random secret, as app.json has Heroku make one."));
                else if (spec.TryGetProperty("value", out var value) && Scalar(value) is { } v)
                    list.Add(MoveVariables.Make(key, v, note: description));
                else
                    list.Add(new MoveVariable
                    {
                        Key = key,
                        Unreadable = true,
                        Secret = Masking.IsSecretName(key),
                        BuildTime = EnvRules.IsBuildTimePrefix(key),
                        Note = (spec.Flag("required") == false ? "Optional in app.json: type a value to use it" : "app.json asks for it when the app is made: type it here")
                            + (description is null ? "." : $" ({description})."),
                        Include = spec.Flag("required") != false,
                    });
            }
            else if (Scalar(p.Value) is { } v)
            {
                list.Add(MoveVariables.Make(key, v));
            }
        }
        return list;
    }

    private static string? Scalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
        _ => null,
    };

    // Each app gets its own copy of a variable (the review may change one app's).
    private static MoveVariable Copy(MoveVariable v) => new()
    {
        Key = v.Key, Value = v.Value, Scope = v.Scope, Secret = v.Secret, BuildTime = v.BuildTime, Unreadable = v.Unreadable, PointsAt = v.PointsAt,
        Note = v.Note, Include = v.Include,
    };

    /// <summary>A new random secret, 64 hex digits: what a host's file asks the host to generate (app.json's generator, render.yaml's generateValue).</summary>
    internal static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    // app.json's add-ons: "service[:plan]" or {plan, as}. Heroku Postgres and Redis become new, empty databases under the
    // variable Heroku would have set (DATABASE_URL, REDIS_URL, or <as>_URL); Scheduler is a step; any other a note.
    private static void AddOns(JsonElement app, HostFiles files)
    {
        if (!app.TryGetProperty("addons", out var addons) || addons.ValueKind != JsonValueKind.Array) return;
        foreach (var a in addons.EnumerateArray())
        {
            var plan = a.ValueKind == JsonValueKind.String ? a.GetString() : a.Text("plan");
            if (string.IsNullOrWhiteSpace(plan)) continue;
            var service = plan.Split(':')[0].Trim();
            if (service == "scheduler")
            {
                files.Notes.Add(Step(SchedulerStep));
                continue;
            }
            if (DatastoreOf(service) is not { } kind)
            {
                files.Notes.Add(Cant($"app.json adds the add-on {plan} on Heroku: it isn't made here. If the app needs it, sign up with its provider and add the variables it gives."));
                continue;
            }
            var attachment = (a.Text("as") is { Length: > 0 } named ? named : kind == DatastoreKind.Postgres ? "DATABASE" : "REDIS").ToUpperInvariant();
            var variable = attachment + "_URL";
            if (files.Datastores.Any(d => d.UsedBy.Any(u => u.Variable == variable)))
            {
                files.Notes.Add(Info($"app.json adds {plan} a second time as {variable}: it's left out (name it with \"as\" to bring it)."));
                continue;
            }
            var store = new MoveDatastore
            {
                Key = attachment.ToLowerInvariant(),
                Kind = kind,
                Name = attachment.ToLowerInvariant(),
                Suggested = DataChoice.Empty,
            };
            store.UsedBy.AddRange(files.Services.Select(s => new DatastoreUse(s.Key, variable)));
            files.Datastores.Add(store);
        }
    }

    // app.json's scripts: postdeploy ran once after Heroku made the app; pr-predestroy is for review apps.
    private static void Scripts(JsonElement? scripts, List<MoveNote> notes)
    {
        if (scripts is not { } s) return;
        if (Command(s, "postdeploy") is { } postdeploy)
            notes.Add(Step($"app.json's postdeploy script (`{postdeploy}`) ran once after Heroku made the app: run it once here, after the first deploy."));
        if (Command(s, "pr-predestroy") is not null)
            notes.Add(Info("app.json's pr-predestroy script is for Heroku's review apps: it isn't used here."));
    }

    // A script: its command as text, or an object with a command (and a dyno size).
    private static string? Command(JsonElement scripts, string name) =>
        scripts.Text(name) is { Length: > 0 } text ? text : scripts.Child(name)?.Text("command") is { Length: > 0 } command ? command : null;

    /// <summary>The Step for Heroku Scheduler, which has no API: its jobs are made again here by hand.</summary>
    public const string SchedulerStep =
        "Heroku Scheduler's jobs aren't in Heroku's API or the repo: open the Scheduler from the app's Resources tab on Heroku, and add each " +
        "job here as a scheduled command of its app, with the same command and time (Scheduler's times are UTC).";

    /// <summary>"1 Standard-1X dyno", "3 Performance-M dynos".</summary>
    public static string Dynos(int quantity, string size) => $"{quantity} {size} dyno{(quantity == 1 ? "" : "s")}";

    private static string Words(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Step(string text) => new(NoteKind.Step, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
