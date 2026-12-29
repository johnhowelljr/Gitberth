using Gitberth.Apps;
using Gitberth.Images;
using Gitberth.Services;
using MudBlazor;

namespace Gitberth.Components.Apps;

/// <summary>
/// Start, stop and restart for any app, by key, the same from every page: each says first what it would do to the rest
/// of the host (the domains cloudflared serves, the apps that use a database), and what Gitberth won't do (stop itself)
/// is refused with the reason.
/// </summary>
public static class AppCommands
{
    /// <summary>Why the action can't be done here, or null.</summary>
    public static string? Refusal(AppSummary app, ContainerAction action) => (app.Role, action) switch
    {
        (ContainerRole.Self, ContainerAction.Stop or ContainerAction.Remove) => "Gitberth can't stop or remove its own container. Use docker compose on the host for that.",
        _ when app.State is AppState.Deploying or AppState.Changing => $"{app.Title} is being changed. Try again when that's done.",
        _ => null,
    };

    public static string Verb(ContainerAction action) => action switch
    {
        ContainerAction.Start => "Start",
        ContainerAction.Stop => "Stop",
        ContainerAction.Restart => "Restart",
        _ => "Remove",
    };

    /// <summary>Asks first when it affects anything else, runs it, and says how it went. True when it ran.</summary>
    /// <param name="engine">
    /// Another engine's containers' own actions: an app on another engine (a Proxmox server's container) is started,
    /// stopped and restarted through its own engine, and only from here, on its owner's click; none, and it isn't.
    /// </param>
    public static async Task<bool> RunAsync(AppSummary app, ContainerAction action, AppActions actions, ContainerService containers,
        IDialogService dialogs, ISnackbar snackbar, EngineContainerActions? engine = null)
    {
        if (Refusal(app, action) is { } refusal)
        {
            snackbar.Add(refusal, Severity.Warning);
            return false;
        }
        // A server's own container, through its engine; one of Gitberth's own apps on a server is an app like any other
        // (AppActions reaches its container there).
        if (app.Engine is not null && !app.OnServer) return await RunOnEngineAsync(app, action, engine, dialogs, snackbar);
        try
        {
            if (action != ContainerAction.Start)
            {
                // What it would do to the rest of this host: nothing for an app on a server.
                var row = app.OnServer ? null : (await containers.ListAsync()).Rows.FirstOrDefault(r => r.Container.Name == app.Container);
                var warnings = row is null ? [] : await containers.WarningsAsync(row, action);
                if (action == ContainerAction.Stop || warnings.Count > 0)
                {
                    var message = warnings.Count == 0
                        ? $"{app.Title} stops until you start it again." + (app.Source == AppSource.Git ? " New commits aren't deployed while it's stopped." : "")
                        : string.Join(" ", warnings);
                    var verb = Verb(action);
                    if (await dialogs.ShowMessageBoxAsync($"{verb} {app.Title}?", message, yesText: verb, cancelText: "Cancel") != true) return false;
                }
            }
            var error = action switch
            {
                ContainerAction.Start => await actions.StartAsync(app.Key),
                ContainerAction.Stop => await actions.StopAsync(app.Key),
                _ => await actions.RestartAsync(app.Key),
            };
            var done = action switch { ContainerAction.Start => "Started", ContainerAction.Stop => "Stopped", _ => "Restarted" };
            snackbar.Add(error ?? $"{done} {app.Title}.", error is null ? Severity.Success : Severity.Error);
            return error is null;
        }
        catch (Exception ex)
        {
            snackbar.Add(ex.Message, Severity.Error);
            return false;
        }
    }

    /// <summary>
    /// Check for updates, from any app's menu: says it's looking, then what it found (<see cref="UpdateLooks"/>), each with
    /// the app's name on a page that lists more than one.
    /// </summary>
    public static async Task CheckForUpdatesAsync(AppSummary app, UpdateLooks looks, ISnackbar snackbar, bool named = true)
    {
        var about = named ? app.Title + ": " : "";
        var looking = snackbar.Add($"Checking {app.Title} for updates…", Severity.Normal, c => c.RequireInteraction = true);
        try
        {
            var look = await looks.LookAsync(app);
            // Longer than "Restarted web." stays: it's a sentence or two to read.
            var severity = look.Problem ? Severity.Warning : look.Available ? Severity.Info : look.UpToDate ? Severity.Success : Severity.Normal;
            snackbar.Add(about + look.Text, severity, c => c.VisibleStateDuration = 10_000);
        }
        catch (Exception ex)
        {
            snackbar.Add(about + ex.Message, Severity.Error);
        }
        finally
        {
            if (looking is not null) snackbar.Remove(looking);
        }
    }

    // Another engine's container: with the confirmation a container of this host's gets (a stop always asks; nothing else
    // here can say what a start or a restart would affect), then through its own engine, never this host's Docker.
    private static async Task<bool> RunOnEngineAsync(AppSummary app, ContainerAction action, EngineContainerActions? engine, IDialogService dialogs, ISnackbar snackbar)
    {
        if (engine is null || action is not (ContainerAction.Start or ContainerAction.Stop or ContainerAction.Restart))
        {
            snackbar.Add($"{app.Title} runs on {app.Engine?.Name}: Gitberth only starts, stops and restarts it from its page.", Severity.Warning);
            return false;
        }
        try
        {
            if (action == ContainerAction.Stop
                && await dialogs.ShowMessageBoxAsync($"Stop {app.Title}?", $"{app.Title} stops until you start it again.", yesText: "Stop", cancelText: "Cancel") != true)
                return false;
            var error = await engine.RunAsync(app, action);
            var done = action switch { ContainerAction.Start => "Started", ContainerAction.Stop => "Stopped", _ => "Restarted" };
            snackbar.Add(error ?? $"{done} {app.Title}.", error is null ? Severity.Success : Severity.Error);
            return error is null;
        }
        catch (Exception ex)
        {
            snackbar.Add(ex.Message, Severity.Error);
            return false;
        }
    }
}
