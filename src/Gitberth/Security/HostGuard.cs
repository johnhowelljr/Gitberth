using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Docker;

namespace Gitberth.Security;

/// <summary>
/// What this host's containers reach of the host, as Docker has them now (<see cref="HostReach"/>): an app's own container's,
/// or each service's of a Compose app; and which volumes a container with that access mounts (Gitberth's own data volume
/// is one, since Gitberth mounts Docker's socket). What a person without <see cref="Act.Host"/> may not give an app, nor
/// reach in one: its terminal, its files, what runs in it. An app on another engine (a Proxmox server) has none: nothing of
/// this host is mounted there.
/// </summary>
public sealed class HostGuard(Engines.HomeEngine home, SelfContainer self, GitberthOptions options, ILogger<HostGuard> logger)
{
    private IDockerApi Api => home.Api;

    /// <summary>Where Gitberth's data folder is on the Docker host; null when it can't be found (every bind counts then).</summary>
    public async Task<string?> DataHostDirAsync(CancellationToken ct = default)
    {
        try
        {
            return await self.HostPathAsync(options.DataDir, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or DockerApiException)
        {
            logger.LogInformation(ex, "Couldn't read where Gitberth's data folder is on the host");
            return null;
        }
    }

    /// <summary>The context an app's container is read in: Gitberth's data folder on the host, and the app's slug.</summary>
    public async Task<HostReachContext> ContextAsync(string? slug, CancellationToken ct = default) => new(await DataHostDirAsync(ct), slug);

    /// <summary>
    /// Which of <paramref name="volumes"/> (by name) a container with access to the host mounts too, each with that
    /// container's name; <paramref name="except"/> (the app's own container) isn't counted. A volume whose users can't be
    /// read counts, with why: what can't be checked isn't given.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GuardedVolumesAsync(IEnumerable<string> volumes, string? except = null, CancellationToken ct = default)
    {
        var wanted = volumes.Where(v => v.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            return await GuardedAsync(await ListAsync(ct), wanted, except, await DataHostDirAsync(ct), ct);
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            logger.LogInformation(ex, "Couldn't read which containers use {Volumes}", string.Join(", ", wanted));
            return wanted.ToDictionary(v => v, _ => Unknown, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// What the app's containers have of the host now: its own container's, or each service's of a Compose app (said with its
    /// service: "worker: privileged mode"). Empty for an app on another engine, or one with no container.
    /// </summary>
    public async Task<IReadOnlyList<string>> OfAppAsync(AppView view, CancellationToken ct = default)
    {
        if (view.Summary.Engine is not null) return [];
        var slug = view.Row?.Slug ?? Labels(view.Inspect).GetValueOrDefault("gitberth.app");
        var data = await DataHostDirAsync(ct);
        var said = new List<string>();
        try
        {
            var list = await ListAsync(ct);
            if (view.Row is { IsCompose: true } row)
                foreach (var c in list.Where(c => c.Labels.GetValueOrDefault("gitberth.app") == row.Slug))
                {
                    var service = c.Labels.GetValueOrDefault(Compose.ComposeNames.ServiceLabel) ?? c.Name;
                    said.AddRange((await ReachAsync(list, await Api.InspectContainerAsync(c.Id, ct), c.Name, slug, data, ct)).Select(l => $"{service}: {l}"));
                }
            else if (view.Inspect is { } inspect)
                said.AddRange(await ReachAsync(list, inspect, view.Summary.Container, slug, data, ct));
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            // What its own container says still counts; what Docker can't be asked of its volumes does too.
            logger.LogInformation(ex, "Couldn't read what {App}'s containers share", view.Summary.Key);
            if (view.Inspect is { } inspect)
                said.AddRange(HostReach.Of(inspect, new HostReachContext(data, slug, VolumesOf(inspect).ToDictionary(v => v, _ => Unknown, StringComparer.Ordinal))));
        }
        return said.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What a Compose app's services (by its slug, as their labels say) have of the host now, each said with its service. A
    /// service Docker can't be asked about counts as having it: what can't be checked isn't given.
    /// </summary>
    public async Task<IReadOnlyList<string>> OfServicesAsync(string slug, CancellationToken ct = default)
    {
        var data = await DataHostDirAsync(ct);
        var said = new List<string>();
        try
        {
            var list = await ListAsync(ct);
            foreach (var c in list.Where(c => c.Labels.GetValueOrDefault("gitberth.app") == slug && c.Labels.ContainsKey(Compose.ComposeNames.ServiceLabel)))
                said.AddRange((await ReachAsync(list, await Api.InspectContainerAsync(c.Id, ct), c.Name, slug, data, ct))
                    .Select(l => $"{c.Labels[Compose.ComposeNames.ServiceLabel]}: {l}"));
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            logger.LogInformation(ex, "Couldn't read {App}'s services", slug);
            said.Add("services Docker couldn't be asked about");
        }
        return said.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Why the person acting may not <paramref name="what"/> in the app <paramref name="key"/> names (its config files, a
    /// scheduled command, its release command, a new version): it reaches the host, and they may not; null when they may.
    /// </summary>
    public async Task<string?> RefusalAsync(AppCatalog catalog, string key, string what, CancellationToken ct = default)
    {
        if (Rights.Permits(Act.Host)) return null;
        var view = await catalog.GetAsync(key, "", ct);
        return view is null ? null : Said(view.Summary.Title, await OfAppAsync(view, ct), what);
    }

    /// <summary>What one container (a Compose app's service, say) has of the host now; empty when there's no such container.</summary>
    public async Task<IReadOnlyList<string>> OfContainerAsync(string container, string? slug, CancellationToken ct = default)
    {
        var data = await DataHostDirAsync(ct);
        var inspect = await Api.InspectContainerAsync(container, ct);
        if (inspect is null) return [];
        try
        {
            return await ReachAsync(await ListAsync(ct), inspect, container, slug, data, ct);
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            logger.LogInformation(ex, "Couldn't read what {Container} shares", container);
            return HostReach.Of(inspect, new HostReachContext(data, slug, VolumesOf(inspect).ToDictionary(v => v, _ => Unknown, StringComparer.Ordinal)));
        }
    }

    /// <summary>
    /// Why a person may not reach <paramref name="title"/> as they asked (<paramref name="what"/>: "open its terminal"), when
    /// it has <paramref name="reach"/> and they may not do <see cref="Act.Host"/>; null when they may, or it has none.
    /// </summary>
    public static string? Refusal(string title, IReadOnlyList<string> reach, string what) => Rights.Permits(Act.Host) ? null : Said(title, reach, what);

    /// <summary>What's said when <paramref name="title"/> has <paramref name="reach"/> (whoever looks); null when it has none.</summary>
    public static string? Said(string title, IReadOnlyList<string> reach, string what) =>
        reach.Count == 0 ? null : $"{title} has access to the host ({HostReach.Say(reach)}): only an Owner or Admin can {what}.";

    // What's said of a volume whose users Docker couldn't be asked about.
    private const string Unknown = "a container Docker couldn't name (it couldn't be asked)";

    private static bool Unreadable(Exception ex) =>
        ex is DockerApiException or HttpRequestException or IOException or TimeoutException or JsonException or InvalidOperationException or Network.EngineException;

    // A container's reach, with the volumes it shares with a container that has access to the host.
    private async Task<IReadOnlyList<string>> ReachAsync(List<Listed> list, JsonObject? inspect, string name, string? slug, string? data, CancellationToken ct)
    {
        if (inspect is null) return [];
        var guarded = await GuardedAsync(list, VolumesOf(inspect).ToHashSet(StringComparer.Ordinal), name, data, ct);
        // The app's own other containers (a Compose app's services), whose namespaces it may share.
        var siblings = slug is null ? null
            : list.Where(c => c.Name != name && c.Labels.GetValueOrDefault("gitberth.app") == slug).SelectMany(c => new[] { c.Name, c.Id }).ToHashSet(StringComparer.Ordinal);
        return HostReach.Of(inspect, new HostReachContext(data, slug, guarded, siblings));
    }

    private async Task<Dictionary<string, string>> GuardedAsync(List<Listed> list, HashSet<string> wanted, string? except, string? data, CancellationToken ct)
    {
        var guarded = new Dictionary<string, string>(StringComparer.Ordinal);
        if (wanted.Count == 0) return guarded;
        foreach (var c in list)
        {
            if (c.Name == except || !c.Volumes.Any(wanted.Contains)) continue;
            var inspect = await Api.InspectContainerAsync(c.Id, ct);
            if (HostReach.Of(inspect, new HostReachContext(data, c.Labels.GetValueOrDefault("gitberth.app"))).Count == 0) continue;
            foreach (var v in c.Volumes.Where(wanted.Contains)) guarded.TryAdd(v, c.Name);
        }
        return guarded;
    }

    private sealed record Listed(string Id, string Name, IReadOnlyDictionary<string, string> Labels, IReadOnlyList<string> Volumes);

    // Every container, with its labels and the volumes it mounts by name, as Docker lists them.
    private async Task<List<Listed>> ListAsync(CancellationToken ct)
    {
        var list = new List<Listed>();
        if (JsonNode.Parse(await Api.SendAsync(HttpMethod.Get, "containers/json?all=true", ct: ct)) is not JsonArray all) return list;
        foreach (var c in all.OfType<JsonObject>())
        {
            var name = (c["Names"] as JsonArray ?? []).Select(Str).FirstOrDefault(n => n is { Length: > 0 })?.TrimStart('/') ?? "";
            var volumes = (c["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Str(m["Type"]) == "volume").Select(m => Str(m["Name"]) ?? "").Where(v => v.Length > 0).ToList();
            list.Add(new Listed(Str(c["Id"]) ?? name, name, LabelsOf(c["Labels"]), volumes));
        }
        return list;
    }

    // The volumes a container mounts, by name.
    private static IEnumerable<string> VolumesOf(JsonObject inspect) =>
        (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Str(m["Type"]) == "volume").Select(m => Str(m["Name"]) ?? "").Where(v => v.Length > 0).Distinct();

    private static IReadOnlyDictionary<string, string> Labels(JsonObject? inspect) => LabelsOf(inspect?["Config"]?["Labels"]);

    private static Dictionary<string, string> LabelsOf(JsonNode? labels) =>
        (labels as JsonObject ?? []).Select(kv => (kv.Key, Value: Str(kv.Value))).Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
