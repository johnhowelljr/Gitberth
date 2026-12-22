using System.ComponentModel;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Images;
using Gitberth.Notifications;
using Gitberth.Services;
using Gitberth.Uptime;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>
/// Gitberth's own settings a person may change from Settings, through the same services: which notifications are sent,
/// updates, uptime checks, the status page, and a Postgres server for apps' databases. Never tokens, people, passwords, or
/// the audit log's recording of changes made outside Gitberth: those stay with a signed-in person. Admin access.
/// </summary>
[McpServerToolType]
public sealed class SettingsAdminTools(NotificationSettings notifications, SettingsService settings, AuditLog audit, UptimeSettings uptimeSettings, AgentContext ctx,
    DatabaseServers servers, SharedVariables.SharedVariableService? shared = null, MySqlServers? mysqlServers = null, MongoServers? mongoServers = null)
{
    // ---- [B6] Settings › Shared variables ----

    private SharedVariables.SharedVariableService Shared => shared ?? throw new ToolError("Shared variables aren't available here.");

    [McpServerTool(Name = "list_shared_variables", Title = "List shared variables", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Settings › Shared variables: each variable many apps use (its name, scope, value unless it's secret, whether it's for every app or the " +
        "apps that picked it), and every app a change of them isn't live in yet, with what changed and how applying makes it live. Secret values are never returned.")]
    public async Task<object> ListSharedVariables(CancellationToken ct = default)
    {
        var (variables, notLive) = await SharedListAsync(ct);
        return new { shared_variables = variables, not_live = notLive };
    }

    [McpServerTool(Name = "set_shared_variable", Title = "Set a shared variable", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Adds or changes a shared variable (Settings › Shared variables), found by its name and scope, or removes it with remove. Only what's given " +
        "changes; a new one needs a value. apps makes it the picked apps' only (exactly those). Nothing restarts unless apply is true: then every app it isn't " +
        "live in yet gets it (a deploy for Git, upload and Compose apps, a recreate for any other). An app's own variable of the same name always wins.")]
    public async Task<object> SetSharedVariable(
        [Description("The variable's name, like TZ or SMTP_HOST.")] string name,
        [Description("Its value; leave out to keep the saved one.")] string? value = null,
        [Description("Which deploys get it: all (the default), production or previews.")] string? scope = null,
        [Description("Masked everywhere and kept out of logs (always for a name or value that looks secret).")] bool? secret = null,
        [Description("Also passed to builds of Git, upload and Compose apps.")] bool? build_time = null,
        [Description("Every app gets it; false: only the apps that pick it.")] bool? every_app = null,
        [Description("The apps that pick it (keys, names or numbers), exactly these: it's then for these apps only.")] IReadOnlyList<string>? apps = null,
        [Description("Remove it instead: no app gets it any more once that's applied.")] bool remove = false,
        [Description("Make the change live in every app it isn't live in yet.")] bool apply = false,
        CancellationToken ct = default)
    {
        var wanted = scope?.Trim().ToLowerInvariant() switch
        {
            null or "" or "all" or "all_deploys" => EnvScope.All,
            "production" => EnvScope.Production,
            "preview" or "previews" => EnvScope.Preview,
            _ => throw new ToolError("scope is all, production or previews."),
        };
        var key = name.Trim();
        var current = (await Shared.ListAsync(ct)).FirstOrDefault(v => v.Key == key && v.Scope == wanted);
        if (remove)
        {
            if (current is null) throw ToolError.NotFound($"There's no shared {EnvScopes.Named(key, wanted)}.");
            await Shared.RemoveAsync(current.Id, ct);
        }
        else
        {
            if (apps is not null && every_app == true) throw new ToolError("apps picks the apps that get it, so it isn't every app's: leave every_app out, or false.");
            var everyApp = apps is not null ? false : every_app ?? current?.EveryApp ?? true;
            var saved = await Shared.SaveAsync(new SharedVariables.SharedEdit(current?.Id, key, value, secret ?? current?.IsSecret ?? false,
                build_time ?? current?.BuildTime ?? false, wanted, everyApp), ct);
            if (apps is not null)
            {
                var keys = new List<string>();
                foreach (var a in apps)
                {
                    var view = await ctx.AppAsync(a, ct);
                    keys.Add(view.Summary.Key);
                }
                foreach (var appKey in keys.Distinct(StringComparer.Ordinal)) await Shared.PickAsync(appKey, saved.Id, true, ct);
                // Exactly these: the ones it had that aren't named any more let it go.
                var named = new HashSet<int>();
                foreach (var appKey in keys) if ((await ctx.AppAsync(appKey, ct)).Summary.AppId is int id) named.Add(id);
                var had = current is not null && saved.Id == current.Id ? current.Apps.Select(p => p.AppId).ToList() : [];
                foreach (var gone in had.Where(id => !named.Contains(id)))
                    await Shared.PickAsync((await ctx.AppAsync(gone.ToString(System.Globalization.CultureInfo.InvariantCulture), ct)).Summary.Key, saved.Id, false, ct);
            }
        }
        var applied = new List<object>();
        if (apply)
            foreach (var (app, done) in await Shared.ApplyAllAsync(ct))
                applied.Add(new { app = app.Key, name = app.Name, ok = done.Ok, message = done.Message, deployment_id = done.DeploymentId });
        var (sharedVariables, notLive) = await SharedListAsync(ct);
        return new { shared_variables = sharedVariables, not_live = notLive, applied = apply ? applied : null };
    }

    // What list_shared_variables says: never a secret's value.
    private async Task<(object shared_variables, object not_live)> SharedListAsync(CancellationToken ct)
    {
        var rows = await Shared.ListAsync(ct);
        var states = await Shared.StatesAsync(ct);
        return (rows.Select(v => new
        {
            id = v.Id,
            name = v.Key,
            scope = SharedVariables.SharedText.Scope(v.Scope),
            value = v.IsSecret || Security.Masking.IsSecret(v.Key, Shared.ValueOf(v)) ? null : Shared.ValueOf(v),
            secret = v.IsSecret || Security.Masking.IsSecret(v.Key, Shared.ValueOf(v)),
            build_time = v.BuildTime,
            every_app = v.EveryApp,
            app_ids = v.EveryApp ? null : v.Apps.Select(a => a.AppId).Order().ToList(),
        }).ToList(), states.Select(s => new
        {
            app = s.Key,
            name = s.Name,
            changes = s.CantTake is null ? s.Diff.Text : null,
            apply_by = s.CantTake is null ? s.How : null,
            cant_take = s.CantTake,
        }).ToList());
    }


    // ---- [B6] end ----

    [McpServerTool(Name = "set_notifications", Title = "Choose notifications", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Chooses what Settings › Notifications sends to its destinations (where they go is set by a person, with their addresses and tokens). " +
        "Only what's given changes.")]
    public async Task<object> SetNotifications(
        [Description("When a deploy fails.")] bool? deploy_failed = null,
        [Description("When a deploy succeeds.")] bool? deploy_succeeded = null,
        [Description("When an app crashes.")] bool? crashed = null,
        [Description("When a health check fails (and passes again).")] bool? unhealthy = null,
        [Description("When an uptime check finds an app down (and back up).")] bool? down = null,
        [Description("When Gitberth brings back an app that stopped by itself (and when it stops trying).")] bool? brought_back = null,
        [Description("When a domain's certificate is about to expire.")] bool? certificate_expiring = null,
        [Description("When a token Gitberth uses is about to expire or is refused.")] bool? token_expiring = null,
        [Description("When Docker's disk gets full (and has room again).")] bool? disk_low = null,
        [Description("When an automatic backup fails (and works again).")] bool? backup_failed = null,
        [Description("When a new version of Gitberth, or a newer image of an app set to Tell me, is out (and how Gitberth's own update went).")] bool? update_available = null,
        [Description("When an app's CPU or memory stays above its health alert's line (and is back under it).")] bool? high_usage = null,
        [Description("When Gitberth restarts an app Docker says is unhealthy (and when it stops trying).")] bool? unhealthy_restarted = null,
        // [builder B, B2]
        [Description("When a scheduled command fails (and passes again).")] bool? job_failed = null,
        // [builder B, logs that last]
        [Description("When sending logs to a destination of Settings › Logs fails for 10 minutes (and works again).")] bool? logs_failed = null,
        [Description("When the share of server errors (5xx) on an app's domains jumps in the 10 minutes after a deploy.")] bool? errors_after_deploy = null,
        [Description("About previews' deploys too.")] bool? previews = null,
        CancellationToken ct = default)
    {
        var wanted = new (NotifyEvent Event, bool? On)[]
        {
            (NotifyEvent.DeployFailed, deploy_failed), (NotifyEvent.DeploySucceeded, deploy_succeeded), (NotifyEvent.Crashed, crashed),
            (NotifyEvent.Unhealthy, unhealthy), (NotifyEvent.Down, down), (NotifyEvent.BroughtBack, brought_back),
            (NotifyEvent.CertificateExpiring, certificate_expiring), (NotifyEvent.TokenExpiring, token_expiring), (NotifyEvent.DiskLow, disk_low),
            (NotifyEvent.BackupFailed, backup_failed), (NotifyEvent.UpdateAvailable, update_available),
            (NotifyEvent.HighCpu, high_usage), (NotifyEvent.UnhealthyRestarted, unhealthy_restarted),
            // [builder B, B2]
            (NotifyEvent.JobFailed, job_failed),
            // [builder B, logs that last]
            (NotifyEvent.LogDrainFailed, logs_failed),
            (NotifyEvent.ErrorsAfterDeploy, errors_after_deploy),
        };
        if (wanted.All(w => w.On is null) && previews is null) throw new ToolError("Say what to turn on or off: get_settings shows what's sent now.");
        foreach (var (e, on) in wanted)
            if (on is bool value) await notifications.SetEventAsync(e, value, ct);
        if (previews is bool p) await notifications.SetPreviewsAsync(p, ct);
        return new
        {
            events = NotificationSettings.Choosable.ToDictionary(e => e.ToString(), notifications.IsOn),
            previews = notifications.Previews,
            destinations = notifications.Destinations.Count,
        };
    }

    [McpServerTool(Name = "set_update_settings", Title = "Change update settings", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Changes Settings › Updates: how often apps' images are checked for updates, when automatic updates run (in Gitberth's time zone), " +
        "the policy new image apps start with, and the base image updates new Git and uploaded apps start with. Only what's given changes.")]
    public async Task<object> SetUpdateSettings(
        [Description("Check every this many hours (1 to 168).")] int? check_every_hours = null,
        [Description("Automatic updates run between these times, like 03:00-05:00.")] string? automatic_window = null,
        [Description("New apps from an image: off (when I ask), notify (tell me) or auto.")] string? default_policy = null,
        [Description("New Git and uploaded apps: what a new build of a base image their image was built from does: rebuild, notify (tell me) or off.")] string? default_base_images = null,
        CancellationToken ct = default)
    {
        var hours = check_every_hours ?? await settings.GetIntAsync(UpdateWatcher.CheckHoursKey, 6, ct);
        var window = automatic_window ?? await settings.GetAsync(UpdateWatcher.AutoWindowKey, ct) ?? UpdateSettingsSave.DefaultWindow;
        if (window.Split('-') is not [var from, var to]) throw new ToolError("automatic_window is two times, like 03:00-05:00.");
        var policy = default_policy is null ? await UpdateWatcher.DefaultPolicyAsync(settings, ct) : default_policy.Trim().ToLowerInvariant() switch
        {
            "off" or "when_i_ask" => UpdatePolicy.Off,
            "notify" or "tell_me" => UpdatePolicy.Notify,
            "auto" or "automatic" or "automatically" => UpdatePolicy.Auto,
            _ => throw new ToolError("default_policy is off, notify or auto."),
        };
        var basePolicy = default_base_images is null ? await UpdateWatcher.DefaultBasePolicyAsync(settings, ct) : default_base_images.Trim().ToLowerInvariant() switch
        {
            "rebuild" or "auto" => UpdatePolicy.Auto,
            "notify" or "tell_me" => UpdatePolicy.Notify,
            "off" => UpdatePolicy.Off,
            _ => throw new ToolError("default_base_images is rebuild, notify or off."),
        };
        if (await UpdateSettingsSave.SaveAsync(settings, audit, hours, from, to, policy, ct, basePolicy) is { } problem) throw new ToolError(problem);
        return new
        {
            check_every_hours = hours, automatic_window = $"{from.Trim()}-{to.Trim()}", time_zone = UpdateWatcher.ZoneName(), default_policy = UpdateSettingsSave.PolicyName(policy),
            default_base_images = BaseImageWords.Policy(basePolicy),
        };
    }

    [McpServerTool(Name = "set_uptime_settings", Title = "Change uptime checks", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Changes how often every app is checked from outside (Settings › Uptime and status page). An app's own check is turned on or off with update_app_settings.")]
    public async Task<object> SetUptimeSettings(
        [Description("Check every this many seconds (30 to 900).")] int interval_seconds,
        CancellationToken ct = default)
    {
        if (await uptimeSettings.SetIntervalAsync(interval_seconds, ct) is { } problem) throw new ToolError(problem);
        return new { interval_seconds = await uptimeSettings.IntervalAsync(ct) };
    }

    [McpServerTool(Name = "set_status_page", Title = "Change the status page", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Changes the public status page (Settings › Uptime and status page): on or off, its title and description, which apps it lists, " +
        "whether it shows response times, and the host name it's served on through the tunnel. Only what's given changes.")]
    public async Task<object> SetStatusPage(
        [Description("Serve the status page (on the LAN at /status, and on its host name).")] bool? enabled = null,
        [Description("Its title.")] string? title = null,
        [Description("A short description under the title; empty for none.")] string? description = null,
        [Description("The apps it lists (keys, names or numbers); an empty list for every app with uptime checks.")] IReadOnlyList<string>? apps = null,
        [Description("Show each app's response time.")] bool? response_times = null,
        [Description("The host name it's served on through the tunnel, like status.example.com; empty for none.")] string? host = null,
        CancellationToken ct = default)
    {
        var current = await uptimeSettings.StatusAsync(ct);
        IReadOnlyList<int>? ids = current.Apps;
        if (apps is not null)
        {
            if (apps.Count == 0) ids = null;
            else
            {
                var list = new List<int>();
                foreach (var a in apps)
                {
                    var view = await ctx.AppAsync(a, ct);
                    list.Add(view.Summary.AppId ?? throw ToolError.Conflict($"{view.Summary.Title} isn't checked, so the status page can't list it."));
                }
                ids = list;
            }
        }
        var next = current with
        {
            Enabled = enabled ?? current.Enabled,
            Title = title ?? current.Title,
            Description = description is null ? current.Description : description.Trim().Length == 0 ? null : description.Trim(),
            Apps = ids,
            ResponseTimes = response_times ?? current.ResponseTimes,
            Host = host is null ? current.Host : host.Trim().Length == 0 ? null : host.Trim(),
        };
        if (await uptimeSettings.SaveStatusAsync(next, ct) is { } problem) throw new ToolError(problem);
        var saved = await uptimeSettings.StatusAsync(ct);
        return new { enabled = saved.Enabled, title = saved.Title, description = saved.Description, apps = saved.Apps, response_times = saved.ResponseTimes, host = saved.Host };
    }

    [McpServerTool(Name = "create_mysql_server", Title = "Set up a MySQL or MariaDB server", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Sets up a MySQL or MariaDB server for apps' databases, as Settings › Databases' Create a MySQL server and Create a MariaDB server do: an app " +
        "called mysql or mariadb (or a free variant) running " + MySqlServers.MySqlImage + " or " + MySqlServers.MariaDbImage + " (pinned by digest), on Gitberth's network " +
        "with no published port, its root password a secret variable. New databases of its kind go on it when no other server was chosen; list_databases says whether there is one.")]
    public async Task<object> CreateMySqlServer(
        [Description("mysql or mariadb.")] string kind,
        [Description("Wait for it to be set up (pulled, created and checked), up to 10 minutes.")] bool wait = false,
        CancellationToken ct = default)
    {
        if (mysqlServers is null) throw new ToolError("Gitberth can't set up a MySQL server from here.");
        var k = kind?.Trim().ToLowerInvariant() switch
        {
            "mysql" => DatabaseKind.MySql,
            "mariadb" or "maria" => DatabaseKind.MariaDb,
            _ => throw new ToolError("kind is mysql or mariadb."),
        };
        var word = MySqlSql.Word(k);
        var list = await mysqlServers.ListAsync(k, ct);
        if (await mysqlServers.DefaultAsync(k, list, ct) is { } current)
            return new { server = current.Container, created = false, message = $"New {word} databases already go on {current.Container}: there's no need for another server." };
        if (list.Count(s => s.Usable) > 1)
            throw ToolError.Conflict($"Gitberth can use {string.Join(", ", list.Where(s => s.Usable).Select(s => s.Container))}, and none is chosen for new {word} databases. " +
                "A person chooses one in Settings › Databases.");
        var creation = mysqlServers.Create(k);
        if (!wait)
            return new { started = true, phase = creation.Phase, message = $"Setting up a {word} server: list_databases shows it once it's made, or call again with wait." };
        if (await AgentContext.WaitAsync(creation.Completion, ct) is not { } result)
            return new { started = true, phase = creation.Phase, still_running = true, message = "It's still being set up: list_databases shows it once it's made." };
        if (!result.Ok) throw ToolError.Conflict(result.Message);
        return new { server = result.Key, id = result.AppId, created = true, message = result.Message };
    }

    [McpServerTool(Name = "create_mongodb_server", Title = "Set up a MongoDB server", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Sets up a MongoDB server for apps' databases, as Settings › Databases' Create a MongoDB server does: an app called MongoDB (container mongodb, " +
        "or a free variant) running " + MongoServers.Image + " (pinned by digest), on Gitberth's network with no published port, authentication on with an admin " +
        "of Gitberth's (root) whose password is a secret variable. New MongoDB databases go on it when no other server was chosen; list_databases says whether there is one.")]
    public async Task<object> CreateMongoServer(
        [Description("Wait for it to be set up (pulled, created and checked), up to 10 minutes.")] bool wait = false,
        CancellationToken ct = default)
    {
        if (mongoServers is null) throw new ToolError("Gitberth can't set up a MongoDB server from here.");
        var list = await mongoServers.ListAsync(ct);
        if (await mongoServers.DefaultAsync(list, ct) is { } current)
            return new { server = current.Container, created = false, message = $"New MongoDB databases already go on {current.Container}: there's no need for another server." };
        if (list.Count(s => s.Usable) > 1)
            throw ToolError.Conflict($"Gitberth can use {string.Join(", ", list.Where(s => s.Usable).Select(s => s.Container))}, and none is chosen for new MongoDB databases. " +
                "A person chooses one in Settings › Databases.");
        var creation = mongoServers.Create();
        if (!wait)
            return new { started = true, phase = creation.Phase, message = "Setting up a MongoDB server: list_databases shows it once it's made, or call again with wait." };
        if (await AgentContext.WaitAsync(creation.Completion, ct) is not { } result)
            return new { started = true, phase = creation.Phase, still_running = true, message = "It's still being set up: list_databases shows it once it's made." };
        if (!result.Ok) throw ToolError.Conflict(result.Message);
        return new { server = result.Key, id = result.AppId, created = true, message = result.Message };
    }

    [McpServerTool(Name = "create_postgres_server", Title = "Set up a Postgres server", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin), ToolAct(Security.Act.Settings)]
    [Description("Sets up a Postgres server for apps' databases, as Settings › Databases' Create a Postgres server does: an app called postgres (or a free " +
        "variant) running " + DatabaseServers.ServerImage + ", on Gitberth's network with no published port, its password a secret variable. New databases go on it " +
        "when no other server was chosen. Templates that need Postgres need one, and so does add_database's Postgres; list_databases says whether there is one.")]
    public async Task<object> CreatePostgresServer(
        [Description("Wait for it to be set up (pulled, created and checked), up to 10 minutes.")] bool wait = false,
        CancellationToken ct = default)
    {
        var list = await servers.ListAsync(ct);
        if (await servers.DefaultAsync(list, ct) is { } current)
            return new { server = current.Container, created = false, message = $"New databases already go on {current.Container}: there's no need for another server." };
        if (list.Count(s => s.Usable) > 1)
            throw ToolError.Conflict($"Gitberth can use {string.Join(", ", list.Where(s => s.Usable).Select(s => s.Container))}, and none is chosen for new databases. " +
                "A person chooses one in Settings › Databases.");
        var creation = servers.Create();
        if (!wait)
            return new { started = true, phase = creation.Phase, message = "Setting up a Postgres server: list_databases shows it once it's made, or call again with wait." };
        if (await AgentContext.WaitAsync(creation.Completion, ct) is not { } result)
            return new { started = true, phase = creation.Phase, still_running = true, message = "It's still being set up: list_databases shows it once it's made." };
        if (!result.Ok) throw ToolError.Conflict(result.Message);
        return new { server = result.Key, id = result.AppId, created = true, message = result.Message };
    }
}
