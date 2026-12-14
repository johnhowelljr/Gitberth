using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Templates;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// A template's app on a server (<see cref="TemplateOnServer"/>): an image app whose variables keep the values its template's
/// file makes of others (BASE_URL: ${APP_URL}), which each deploy fills in, as Compose fills in the file of a template's app on
/// this host: from the app's own variables, its databases' (in parts too: DATABASE_URL_HOST…), and its built-ins, which say
/// where it's reached (<see cref="TemplateBuiltIns"/>): its main domain, else its own address on the LAN at its web port.
/// </summary>
public sealed partial class DeployPipeline
{
    // The app's own variables whose values its template's file made of others; none for any other app.
    private static HashSet<string> TemplateComposed(AppDefinition app, IEnumerable<EnvValue> own) =>
        app.TemplateId is not null && !app.IsCompose && app.OnServer
            ? own.Where(e => TemplateOnServer.IsComposed(e.Value)).Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];

    /// <summary>
    /// A template's app on a server, its deploy's variables with its file's values filled in, and the same for its own
    /// command's words. Where it's reached: its main domain, else the address its container there has on the LAN; before
    /// its first container has one, localhost, and the keep-running look deploys it again without a build once it has
    /// (<see cref="TemplateBuiltIns.AddressKey"/> keeps which one its values were made with).
    /// </summary>
    private async Task<(List<EnvValue> Env, Func<string, string> Words)> TemplateValuesAsync(AppDefinition app, List<EnvValue> env,
        IReadOnlyList<Databases.ProvidedVariable> provided, DeployLog log)
    {
        string? lan = null;
        try
        {
            lan = await servers!.AddressAsync(app, CancellationToken.None);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or DockerApiException)
        {
            logger.LogDebug(ex, "Couldn't read {App}'s address on its server for its built-ins", app.Slug);
        }
        var domain = await domains.MainHostnameAsync(app.Id, CancellationToken.None);
        var address = TemplateAddress.OnServer(domain, lan, PortRules.WebOf(app.Ports)?.ContainerPort);
        var builtIns = TemplateBuiltIns.Values(address);
        var composed = TemplateComposed(app, env);

        // What a ${…} finds: the built-ins, the app's own values over them, its databases' over those.
        var values = new Dictionary<string, (string Value, bool Secret)>(StringComparer.Ordinal);
        foreach (var (k, v) in builtIns) values[k] = (v, false);
        foreach (var e in env.Where(e => !composed.Contains(e.Key))) values[e.Key] = (e.Value, e.IsSecret);
        foreach (var p in provided)
        {
            values[p.Key] = (p.Value, true);
            foreach (var (k, v) in Databases.DatabaseUrls.Parts(p.Key, p.Value)) values[k] = (v, k.EndsWith("_PASSWORD", StringComparison.Ordinal));
        }
        string? Lookup(string name) => values.TryGetValue(name, out var found) ? found.Value : null;

        var filled = env.Select(e =>
        {
            if (!composed.Contains(e.Key)) return e;
            var used = new HashSet<string>(StringComparer.Ordinal);
            var value = TemplateOnServer.Resolve(e.Value, Lookup, used);
            return e with { Value = value, IsSecret = e.IsSecret || used.Any(u => values.TryGetValue(u, out var x) && x.Secret) };
        }).ToList();
        log.Mask(filled.Where(e => e.IsSecret && composed.Contains(e.Key)).Select(e => e.Value));
        log.Line($"Where it's reached, as its template asks: {string.Join(", ", builtIns.Select(b => $"{b.Key}={b.Value}"))}.");
        if (domain is null && lan is null)
            log.Line("Its address on the LAN isn't known before its container there has one, so APP_URL says localhost for now: once it has one, the keep-running look deploys it again without a build, which gives it its address.");
        if (composed.Count > 0) log.Line($"Its template's values made of others, filled in: {string.Join(", ", composed.Order(StringComparer.Ordinal))}.");
        await KeepTemplateAddressAsync(app.Id, domain is not null ? TemplateBuiltIns.ByDomain : lan ?? "");
        return (filled, word => TemplateOnServer.Resolve(word, Lookup));
    }

    // Which address a template's app on a server had its values made with (its LAN address, "" for none yet, or its domain).
    private async Task KeepTemplateAddressAsync(int appId, string address)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            var key = TemplateBuiltIns.AddressKey(appId);
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, CancellationToken.None);
            if (row is null) db.Settings.Add(new Setting { Key = key, Value = address });
            else row.Value = address;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Couldn't keep the address app {AppId}'s built-ins were made with", appId);
        }
    }
}
