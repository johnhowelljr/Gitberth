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

    private static string From(AppSource source, string image) => source switch
    {
        AppSource.Local => $"the local image {image}",
        AppSource.Manual => $"{image}, set up by hand",
        _ => $"the image {image}",
    };
}
