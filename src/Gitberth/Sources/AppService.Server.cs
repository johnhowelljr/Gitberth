using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Network;
using Gitberth.Sources;

namespace Gitberth.Services;

// An image app on a server (New app's Runs on, for a registry's image, a local one or one set up by hand): made as a deployed
// app is, its settings in its rows, and its first deploy pulls its image on this host and ships it there.
public sealed partial class AppService
{
    /// <summary>
    /// Adds an image app that runs on a server, from New app's plan (<see cref="AppCreator.PlanAsync"/> with a server): the
    /// plan's settings in its rows as its Settings tab keeps them, its image the one each deploy pulls, its ports reached at
    /// its own address on the LAN (nothing is published on this host). The caller deploys it. Returns its ID.
    /// </summary>
    public async Task<int> CreateOnServerAsync(CreatePlan plan, CancellationToken ct = default)
    {
        var draft = plan.Draft;
        if (draft.EngineId is not { } engineId) throw new InvalidOperationException($"{draft.Name} runs on this host: New app creates its container there.");
        if (await ServerProblemAsync(engineId, ct) is { } server) throw new InvalidOperationException(server);
        if (!plan.CanCreate) throw new InvalidOperationException(plan.Problems.FirstOrDefault()?.Message ?? "It can't be created as it is.");
        // The name the review showed, or none: one taken meanwhile is said, not swapped for another.
        if ((await ChooseSlugAsync(draft.Name, ct)).Slug != plan.Slug)
            throw new InvalidOperationException($"{plan.Container} was taken meanwhile: review it again for the name it gets now.");
        var settings = ServerRules.ForServer(plan.Settings);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = new AppDefinition
        {
            Name = draft.Name.Trim(),
            Slug = plan.Slug,
            Source = draft.Source,
            ImageRef = settings.Image,
            // Its registry's sign-in (Settings › Registries), which each deploy pulls the image with on this host.
            RegistryId = draft.RegistryId,
            EngineId = engineId,
            // A deployed app goes in the menu, as a Git app does.
            Pinned = true,
            HealthCheckPath = NullIfBlank(draft.Options.HealthCheckPath?.Trim()),
            // Gitberth doesn't check a server app's image for updates: each deploy pulls its tag.
            UpdatePolicy = UpdatePolicy.Off,
            AutoDeploy = false,
            VercelVariables = false,
        };
        // Its ports at its own address: no host port, and the web marker on the port the form marked.
        var ports = settings.Ports.Select(p => new PortRule(p.ContainerPort, p.Protocol, PortAccess.Internal)).ToList();
        GitAppSettings.Apply(app, settings with { Ports = ports }, ServerRules.Carried, protector);
        foreach (var p in app.Ports) p.IsWeb = p.ContainerPort == draft.Options.WebPort && p.Protocol == "tcp" && !app.Ports.Any(o => o.IsWeb);
        if (draft.Options.SecretKeys.Count > 0) app.SecretKeys = System.Text.Json.JsonSerializer.Serialize(draft.Options.SecretKeys);
        db.Apps.Add(app);
        await db.SaveChangesAsync(ct);
        await health.SetGatheredAsync(app.ContainerName, draft.Options.GatherStats, ct);
        if (notify is not null) await notify.SetMutedAsync(app.ContainerName, false, ct);
        audit?.Record(new Audit.AuditEntry("app.created", $"Created {app.Name} from {From(draft.Source, settings.Image)}, to run on {ServerName(engineId)}.")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes =
            [
                new("Source", null, draft.Source.ToString()),
                new("Image", null, settings.Image),
                new("Runs on", null, ServerName(engineId)),
                new("Ports", null, SettingsAudit.Ports(app.Ports)),
                .. app.Volumes.Count > 0 ? new Audit.AuditChange[] { new("Volumes", null, string.Join(", ", app.Volumes.Select(v => v.Target))) } : [],
                .. app.EnvVars.Count > 0 ? new Audit.AuditChange[] { new("Variables", null, string.Join(", ", app.EnvVars.Select(v => v.Key).Order(StringComparer.Ordinal))) } : [],
            ],
        });
        return app.Id;
    }

    /// <summary>
    /// Adds a template's app on a server (<see cref="Templates.TemplateInstaller"/>): an image app made as New app makes one
    /// there, from the template's service (<see cref="Templates.TemplateOnServer.Settings"/>), its web port reached at its own
    /// address on the LAN and checked at <paramref name="healthPath"/>. It keeps the template's ID: each deploy sets its
    /// built-ins and fills in its file's values. The caller adds its databases and deploys it. Its ID and key (gb-&lt;slug&gt;).
    /// </summary>
    public async Task<(int Id, string Key)> CreateTemplateOnServerAsync(string name, string slug, string engineId, ContainerSettings settings, string templateId,
        string healthPath, CancellationToken ct = default)
    {
        if (await ServerProblemAsync(engineId, ct) is { } server) throw new InvalidOperationException(server);
        if ((await ChooseSlugAsync(name, ct)).Slug != slug) throw new InvalidOperationException($"gb-{slug} was taken meanwhile: try again for the name it gets now.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = new AppDefinition
        {
            Name = name.Trim(),
            Slug = slug,
            Source = AppSource.Registry,
            ImageRef = settings.Image,
            EngineId = engineId,
            TemplateId = templateId,
            Pinned = true,
            HealthCheckPath = NullIfBlank(healthPath.Trim()),
            UpdatePolicy = UpdatePolicy.Off,
            AutoDeploy = false,
            VercelVariables = false,
        };
        GitAppSettings.Apply(app, settings, ServerRules.Carried, protector);
        foreach (var p in app.Ports) p.IsWeb = p.Protocol == "tcp" && !app.Ports.Any(o => o.IsWeb);
        if (settings.Env.Where(e => e.Secret).Select(e => e.Key).ToList() is { Count: > 0 } secretKeys) app.SecretKeys = System.Text.Json.JsonSerializer.Serialize(secretKeys);
        db.Apps.Add(app);
        await db.SaveChangesAsync(ct);
        if (notify is not null) await notify.SetMutedAsync(app.ContainerName, false, ct);
        audit?.Record(new Audit.AuditEntry("app.created", $"Created {app.Name} from the template {templateId}, to run on {ServerName(engineId)}.")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Changes =
            [
                new("Source", null, $"template {templateId}"),
                new("Image", null, settings.Image),
                new("Runs on", null, ServerName(engineId)),
                new("Ports", null, SettingsAudit.Ports(app.Ports)),
                .. app.Volumes.Count > 0 ? new Audit.AuditChange[] { new("Volumes", null, string.Join(", ", app.Volumes.Select(v => v.Target))) } : [],
                .. app.EnvVars.Count > 0 ? new Audit.AuditChange[] { new("Variables", null, string.Join(", ", app.EnvVars.Select(v => v.Key).Order(StringComparer.Ordinal))) } : [],
            ],
        });
        return (app.Id, app.ContainerName);
    }

    private static string From(AppSource source, string image) => source switch
    {
        AppSource.Local => $"the local image {image}",
        AppSource.Manual => $"{image}, set up by hand",
        _ => $"the image {image}",
    };
}
