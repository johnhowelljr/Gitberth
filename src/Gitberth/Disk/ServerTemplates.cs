using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Disk;

/// <summary>
/// The disk clean-up's part on each server in Settings › Engines that runs Gitberth's apps: the templates of this install
/// there that no app of it keeps any more. Each deploy already deletes its app's own templates no container of the app was
/// made from (keeping the newest and the one to go back to); what's left behind is a deleted app's (its server couldn't be
/// reached when it was deleted) and a deploy's whose own tidy-up failed. Only templates whose names carry this install's ID
/// (gitberth-&lt;slug&gt;-&lt;install&gt;-&lt;image&gt;.tar, <see cref="ServerNames.TemplateSlug"/>) are ever looked at:
/// never another install's, and never any other template on the server (the owner's own). Each one's slug is looked up among
/// all of this install's apps, wherever they run: servers added as two engines can share one template storage (two nodes of
/// a cluster on NFS or Ceph), and each lists the other's templates too. An app of this install on that server keeps the
/// ones its containers there were made from; its others go only while nothing has it (no deploy queued or under way, its
/// lock free, not being deleted), read again right before each one goes, so a deploy queued meanwhile keeps a template it
/// may use again. One of an app that runs elsewhere (on another server, or on this host) is left to that app's own engine.
/// Only a template of a slug no app of this install has anywhere goes as it is. A server that can't be read is left for
/// the next run, and said.
/// </summary>
public sealed class ServerTemplates(IDbContextFactory<GitberthDb> dbFactory, IEngines engines, ServerApps servers, AppLocks locks, ILogger<ServerTemplates> logger,
    AppActions? actions = null)
{
    /// <summary>How long one server may take to list its templates and the apps' containers there.</summary>
    internal TimeSpan ServerWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The templates removed on every server ("Rack: gitberth-shop-3f2a9c1d-0123456789ab.tar"), and what went wrong on one
    /// that couldn't be cleaned up, in a sentence (null when nothing did).
    /// </summary>
    public async Task<(IReadOnlyList<string> Removed, string? Problem)> CleanAsync(CancellationToken ct = default)
    {
        var removed = new List<string>();
        string? problem = null;
        var onServers = engines.All.Where(e => e.Id != HomeEngine.HomeId && !ReferenceEquals(e, engines.Home) && e.Deploys is not null).ToList();
        if (onServers.Count == 0) return (removed, null);
        // This install's ID: none yet means nothing was ever shipped from here.
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            if (!await db.Settings.AsNoTracking().AnyAsync(s => s.Key == SettingKeys.InstallId, ct)) return (removed, null);
        var install = await servers.InstallIdAsync(ct);
        foreach (var engine in onServers)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ServerWait);
            try
            {
                removed.AddRange((await CleanOnAsync(engine, engine.Deploys!, install, limit.Token)).Select(t => $"{engine.Name}: {Name(t)}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The disk clean-up couldn't tidy the templates on {Server}", engine.Name);
                problem ??= ex is OperationCanceledException
                    ? $"{engine.Name} didn't answer within {Apps.AppCatalog.Seconds(ServerWait)}, so its templates are left for the next run."
                    : $"{engine.Name}'s templates couldn't be tidied: {ex.Message.TrimEnd('.')}.";
            }
        }
        return (removed, problem);
    }

    // One server: this install's templates there, by the app they're of.
    private async Task<List<string>> CleanOnAsync(IEngine engine, IEngineDeploys deploys, string install, CancellationToken ct)
    {
        var removed = new List<string>();
        var templates = await deploys.InstallTemplatesAsync(install, ct);
        if (templates.Count == 0) return removed;
        // Every app of this install, wherever it runs: another engine's templates can be on this one's storage too.
        List<AppDefinition> apps;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            apps = await db.Apps.AsNoTracking().ToListAsync(ct);
        foreach (var group in templates.GroupBy(t => ServerNames.TemplateSlug(t, install)!, StringComparer.Ordinal))
        {
            var slug = group.Key;
            var r = new ServerAppRef(0, slug, install);
            var named = apps.Where(a => a.Slug == slug).ToList();
            if (named.Count == 0)
            {
                // No app of this install has the slug anywhere: a deleted app's leftovers.
                foreach (var template in group)
                {
                    await deploys.DeleteTemplateAsync(r, template, ct);
                    removed.Add(template);
                }
                continue;
            }
            // An app that runs elsewhere (another server sharing this storage, or this host): its own engine's run sees to
            // its templates, under its lock and with its containers.
            if (named.FirstOrDefault(a => a.EngineId == engine.Id) is not { } app) continue;
            // The app's own: under its lock when it's free, read again, while nothing has it; its containers' stay.
            using var held = await locks.TryAcquireAsync(app.Id);
            if (held is null || actions?.IsDeleting(app.Id) == true || await DeployingAsync(app.Id, ct)) continue;
            var mine = r with { AppId = app.Id };
            var used = (await deploys.ContainersAsync(mine, ct)).Select(c => c.Template).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var template in group.Where(t => !used.Contains(t)))
            {
                // A deploy queued since (reading its containers takes a while) may use it again, as one it has already.
                if (actions?.IsDeleting(app.Id) == true || await DeployingAsync(app.Id, ct)) break;
                await deploys.DeleteTemplateAsync(mine, template, ct);
                removed.Add(template);
            }
        }
        if (removed.Count > 0) logger.LogInformation("The disk clean-up removed {Count} templates on {Server} that no app keeps: {Templates}", removed.Count, engine.Name,
            string.Join(", ", removed.Select(Name)));
        return removed;
    }

    private async Task<bool> DeployingAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Deployments.AnyAsync(d => d.AppId == appId && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning
            || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
    }

    // A template as its file is called: gitberth-shop-3f2a9c1d-0123456789ab.tar for local:vztmpl/gitberth-shop-….
    private static string Name(string template) => template[(template.LastIndexOf('/') + 1)..];
}
