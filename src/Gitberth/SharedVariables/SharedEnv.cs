using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Security;

namespace Gitberth.SharedVariables;

/// <summary>One shared variable's value as one app gets it.</summary>
/// <param name="IsSecret">Marked secret, or secret by its name or value: masked wherever it's shown and kept out of logs.</param>
/// <param name="BuildTime">Passed to builds too (a RAILPACK_ one always is).</param>
/// <param name="Environment">The environment it's for, when <paramref name="Scope"/> is Environment.</param>
public sealed record SharedValue(int Id, string Key, string Value, bool IsSecret, bool BuildTime, EnvScope Scope, string Environment = "");

/// <summary>
/// What of an app's shared variables isn't live yet: names it gets now that its container doesn't have, values that
/// changed, names it no longer gets that are still there, and whether a build has to run for the build-time ones.
/// </summary>
public sealed record SharedDiff(IReadOnlyList<string> Added, IReadOnlyList<string> Changed, IReadOnlyList<string> Removed, bool NeedsBuild)
{
    public static readonly SharedDiff None = new([], [], [], false);

    /// <summary>Something isn't live yet.</summary>
    public bool Any => Runtime || NeedsBuild;

    /// <summary>The container's environment has to change.</summary>
    public bool Runtime => Added.Count > 0 || Changed.Count > 0 || Removed.Count > 0;

    /// <summary>"TZ is new; API_URL changed; OLD goes", or "Its next build gets them" for a build-only change.</summary>
    public string Text => SharedText.Changes(this);
}

/// <summary>
/// The rules of shared variables (Settings › Shared variables), pure: which reach an app (every app's, or one it picked;
/// a preview goes by its parent), which a deploy for production or previews takes (a Production or Preview value wins
/// over an All one of the same name, as an app's own), what an app's own variables and its databases leave to them (the
/// app's own value of a name wins), and what of them an app's container has now.
/// </summary>
public static class SharedEnv
{
    /// <summary>The prefix of what a build got, in what Gitberth applied (<see cref="AppDefinition.SharedApplied"/>).</summary>
    public const string BuildPrefix = "build:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

    /// <summary>Whether it reaches the app: every app's, or one the app picked. A container without a row picks none.</summary>
    public static bool Reaches(SharedVariable v, int? appId) => v.EveryApp || appId is int id && v.Apps.Any(a => a.AppId == id);

    /// <summary>The shared variables that reach the app, as a deploy for production or previews takes them, oldest first.</summary>
    public static List<SharedVariable> InScope(IEnumerable<SharedVariable> rows, int? appId, bool preview) => InScope(rows, appId, EnvTarget.Of(preview));

    /// <summary>The shared variables that reach the app, as a deploy of <paramref name="target"/> takes them (an environment's too), oldest first.</summary>
    public static List<SharedVariable> InScope(IEnumerable<SharedVariable> rows, int? appId, EnvTarget target) =>
        EnvScopes.ForDeploy(rows.Where(v => Reaches(v, appId)), target);

    /// <summary>
    /// What the app gets: the shared variables in scope, less the names in <paramref name="taken"/> (its own, and its
    /// databases'), each with its value. A RAILPACK_ one is always build-time, as an app's own is.
    /// </summary>
    public static List<SharedValue> Wanted(IEnumerable<SharedVariable> rows, int? appId, bool preview, IReadOnlySet<string> taken, SecretProtector protector) =>
        Wanted(rows, appId, EnvTarget.Of(preview), taken, protector);

    /// <summary>What a deploy of <paramref name="target"/> gets (<see cref="Wanted(IEnumerable{SharedVariable}, int?, bool, IReadOnlySet{string}, SecretProtector)"/>).</summary>
    public static List<SharedValue> Wanted(IEnumerable<SharedVariable> rows, int? appId, EnvTarget target, IReadOnlySet<string> taken, SecretProtector protector)
    {
        var list = new List<SharedValue>();
        foreach (var v in InScope(rows, appId, target))
        {
            if (taken.Contains(v.Key)) continue;
            var value = protector.TryUnprotect(v.ProtectedValue);
            if (value.Length == 0) continue;
            list.Add(new SharedValue(v.Id, v.Key, value, v.IsSecret || Masking.IsSecret(v.Key, value), v.BuildTime || EnvRules.IsRailpackKey(v.Key), v.Scope, v.Environment));
        }
        return list;
    }

    /// <summary>
    /// The names a container (any app that isn't deployed) sets itself among those the shared variables in scope would set:
    /// a value there that is neither the shared one nor the one Gitberth last put there is the app's own, and wins.
    /// </summary>
    /// <param name="containerOwn">The container's own variables (not its image's untouched ones), by name.</param>
    public static HashSet<string> OwnInContainer(IEnumerable<SharedVariable> inScope, IReadOnlyDictionary<string, string> containerOwn,
        IReadOnlyDictionary<string, string> applied, SecretProtector protector)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in inScope)
            if (containerOwn.TryGetValue(v.Key, out var there) && there != protector.TryUnprotect(v.ProtectedValue)
                && !(applied.TryGetValue(v.Key, out var put) && put == there))
                own.Add(v.Key);
        return own;
    }

    /// <summary>
    /// The values as Gitberth keeps what it applied: NAME → value, and with <paramref name="builds"/> build:NAME → value for
    /// each build-time one, which only a build gets.
    /// </summary>
    public static Dictionary<string, string> Map(IEnumerable<SharedValue> values, bool builds)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var v in values)
        {
            map[v.Key] = v.Value;
            if (builds && v.BuildTime) map[BuildPrefix + v.Key] = v.Value;
        }
        return map;
    }

    /// <summary>
    /// What a deploy leaves applied: what it set (<paramref name="used"/>); after one without a build, the build values the
    /// last build left stay as they were.
    /// </summary>
    public static Dictionary<string, string> AfterDeploy(IReadOnlyDictionary<string, string> used, IReadOnlyDictionary<string, string> before, bool build)
    {
        var map = used.Where(kv => build || !kv.Key.StartsWith(BuildPrefix, StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (!build)
            foreach (var (key, value) in before)
                if (key.StartsWith(BuildPrefix, StringComparison.Ordinal)) map[key] = value;
        return map;
    }

    /// <summary>
    /// What an image app's container has of Gitberth's shared values now: each name wanted or last applied whose value there
    /// is the wanted one or the one Gitberth put there.
    /// </summary>
    public static Dictionary<string, string> InContainer(IReadOnlyDictionary<string, string> wanted, IReadOnlyDictionary<string, string> applied,
        IReadOnlyDictionary<string, string> containerOwn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in wanted.Keys.Union(applied.Keys).Where(k => !k.StartsWith(BuildPrefix, StringComparison.Ordinal)))
            if (containerOwn.TryGetValue(key, out var there)
                && (wanted.TryGetValue(key, out var w) && w == there || applied.TryGetValue(key, out var a) && a == there))
                map[key] = there;
        return map;
    }

    /// <summary>What isn't live yet: the wanted values against those applied.</summary>
    public static SharedDiff Diff(IReadOnlyDictionary<string, string> wanted, IReadOnlyDictionary<string, string> applied)
    {
        static bool Build(string key) => key.StartsWith(BuildPrefix, StringComparison.Ordinal);
        var added = new List<string>();
        var changed = new List<string>();
        foreach (var (key, value) in wanted.Where(kv => !Build(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!applied.TryGetValue(key, out var was)) added.Add(key);
            else if (was != value) changed.Add(key);
        }
        var removed = applied.Keys.Where(k => !Build(k) && !wanted.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        var wantedBuild = wanted.Where(kv => Build(kv.Key)).ToHashSet();
        var appliedBuild = applied.Where(kv => Build(kv.Key)).ToHashSet();
        return new SharedDiff(added, changed, removed, !wantedBuild.SetEquals(appliedBuild));
    }

    /// <summary>What Gitberth applied, as it's kept on the app's row; empty when nothing was, or it can't be read.</summary>
    public static Dictionary<string, string> Read(string? stored, SecretProtector protector)
    {
        if (string.IsNullOrEmpty(stored)) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var json = protector.TryUnprotect(stored);
            var map = json.Length == 0 ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json);
            return map is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>What Gitberth applied, as it's kept: encrypted JSON, or null for nothing.</summary>
    public static string? Write(IReadOnlyDictionary<string, string> map, SecretProtector protector) =>
        map.Count == 0 ? null : protector.Protect(JsonSerializer.Serialize(map.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value), Json));

    /// <summary>Why a shared variable can't be saved as it is, or null.</summary>
    /// <param name="isNew">A new one needs a value; an edit with none keeps the saved one.</param>
    public static string? Problem(string key, string? value, bool secret, bool isNew)
    {
        if (key.Length == 0) return "Give it a name, like TZ or SMTP_HOST.";
        if (!EnvRules.IsValidKey(key)) return $"'{key}' isn't a valid variable name (letters, digits and _; it can't start with a digit).";
        if (key.Length > 200) return "Keep the name to 200 characters.";
        if (value is null ? isNew : value.Length == 0) return "Give it a value.";
        if (value is { Length: > 32 * 1024 }) return "Keep the value to 32 KB.";
        // A RAILPACK_ value goes into Railpack's plan and the image, so it can't be secret (as an app's own can't).
        if (value is not null && Railpack.RailpackSettings.IsSecret(key, value, secret)) return Railpack.RailpackText.SecretSetting(key);
        return null;
    }
}

/// <summary>The words shared variables are said in.</summary>
public static class SharedText
{
    /// <summary>"A, B and C".</summary>
    public static string Join(IReadOnlyList<string> names) => Audit.AuditText.Join(names.ToList());

    /// <summary>"TZ is new; API_URL changed; OLD goes", or "Its next build gets them" when only a build is to run.</summary>
    public static string Changes(SharedDiff diff)
    {
        var parts = new List<string>();
        if (diff.Added.Count > 0) parts.Add($"{Join(diff.Added)} {(diff.Added.Count == 1 ? "is" : "are")} new");
        if (diff.Changed.Count > 0) parts.Add($"{Join(diff.Changed)} changed");
        if (diff.Removed.Count > 0) parts.Add($"{Join(diff.Removed)} {(diff.Removed.Count == 1 ? "goes" : "go")}");
        if (parts.Count == 0) return diff.NeedsBuild ? "Its build doesn't have the newest build-time values yet" : "";
        return string.Join("; ", parts);
    }

    /// <summary>Who uses a shared variable: "Every app", or the apps that picked it ("web, api and 2 more"), or none yet.</summary>
    public static string UsedBy(bool everyApp, IReadOnlyList<string> picked) => everyApp ? "Every app"
        : picked.Count == 0 ? "No app picked it yet"
        : picked.Count <= 3 ? Join(picked)
        : $"{string.Join(", ", picked.Take(2))} and {picked.Count - 2} more";

    /// <summary>A scope as the lists name it.</summary>
    public static string Scope(EnvScope scope) => scope switch
    {
        EnvScope.Production => "Production",
        EnvScope.Preview => "Previews",
        _ => "All deploys",
    };
}
