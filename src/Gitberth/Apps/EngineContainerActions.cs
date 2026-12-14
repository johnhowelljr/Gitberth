using Gitberth.Audit;
using Gitberth.Engines;
using Gitberth.Services;

namespace Gitberth.Apps;

/// <summary>
/// Start, stop and restart of a container on another engine (a Proxmox server's), through that engine alone: the one way
/// Gitberth acts on another engine's containers. Only its owner's own click on that container's Start, Stop or Restart
/// comes here (AppCommands, from its row in the Apps list and its page); nothing that runs by itself does, and nothing here
/// goes near this host's Docker. It acts on the very container the owner saw (by the ID its summary was read with): one
/// replaced meanwhile isn't touched. A stop asks it to shut down, as Proxmox's own Shutdown does, and never stops it at
/// once: Gitberth waits for it (up to 10 minutes), and one that doesn't end by then is said, not killed. A restart is that
/// stop, then a start (Proxmox's own reboot stops it at once when its wait is over). Each is in the audit log.
/// </summary>
public sealed class EngineContainerActions(IEngines engines, AuditLog? audit = null, ILogger<EngineContainerActions>? logger = null)
{
    // The stop's timeout: none, so it's never stopped at once (docker stop -t -1), only waited for, up to DockerApi.LongestStop.
    private const int NeverForced = -1;

    /// <summary>Starts, stops or restarts the app's container on its own engine: null when it's done, else why not, in plain words.</summary>
    public async Task<string?> RunAsync(AppSummary app, ContainerAction action, CancellationToken ct = default)
    {
        if (app.Engine is not { } on || !EngineKeys.TryParse(app.Key, out var engineId, out var name) || engineId != on.Id)
            return $"{app.Title} isn't on another engine.";
        var verb = action switch { ContainerAction.Start => "start", ContainerAction.Stop => "stop", ContainerAction.Restart => "restart", _ => null };
        if (verb is null) return $"Gitberth only starts, stops and restarts containers on {on.Name}.";
        string? error;
        if (engines.Get(engineId) is not { } engine || ReferenceEquals(engine, engines.Home) || engine.Id == HomeEngine.HomeId)
            error = $"{on.Name} isn't in Settings › Engines any more.";
        else if (app.ContainerId is not { Length: > 0 } id)
            error = $"{name} isn't on {engine.Name} any more.";
        else
        {
            var r = action switch
            {
                ContainerAction.Start => await engine.Cli.StartAsync(id, ct),
                ContainerAction.Stop => await engine.Cli.StopAsync(id, NeverForced, ct),
                _ => await engine.Cli.StopAsync(id, NeverForced, ct) is { Ok: false } stopping ? stopping : await engine.Cli.StartAsync(id, ct),
            };
            error = r.Ok ? null
                // The one the page showed is gone (removed, or made again under its name): nothing else is touched.
                : r.ErrorText.Contains("No such container", StringComparison.Ordinal) ? $"{name} isn't on {engine.Name} as it was: open its page again."
                : r.ErrorText.Trim();
        }
        var done = action switch { ContainerAction.Start => "Started", ContainerAction.Stop => "Stopped", _ => "Restarted" };
        audit?.Record(new AuditEntry($"app.{done.ToLowerInvariant()}", error is null
            ? $"{done} {name} on {on.Name}."
            : $"Couldn't {verb} {name} on {on.Name}: {AuditLog.Clean(error, 300)?.TrimEnd('.')}.")
        {
            AppName = name, Target = on.Name, Outcome = error is null ? AuditOutcome.Succeeded : AuditOutcome.Failed,
        });
        if (error is null) logger?.LogInformation("{Done} {Container} on {Engine}", done, name, on.Name);
        else logger?.LogWarning("Couldn't {Verb} {Container} on {Engine}: {Error}", verb, name, on.Name, error);
        return error;
    }
}
