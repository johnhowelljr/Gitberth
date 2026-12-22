using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Domains;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Apps;

/// <summary>
/// Loads, plans and applies any app's settings, by the dispatch of section 2.2: Gitberth's own data at once (adopting
/// the container first when that needs a row); a Git app's settings saved, its limits applied live and the rest by a
/// deploy without a build; any other app's through the change engine (a docker update, or a recreate with its checks and
/// rollback); a container Compose manages as the YAML for its file; and an app without a container in its snapshot. The
/// change engine and the host's facts are this host's: an app on a server is planned as its deploy carries it, and
/// another engine's container has no settings here.
/// </summary>
public sealed class AppSettingsService
{
    private readonly IAppSettingsHost _host;
    private readonly PortChanger _changer;
    private readonly ContainerUpdater _updater;
    private readonly IContainerEngine _engine;
    private readonly GitberthOptions _options;
    private readonly ILogger<AppSettingsService> _logger;
    private readonly Audit.AuditLog? _audit;
    private readonly HostGuard? _guard;

    public AppSettingsService(AppCatalog catalog, AppService apps, Lazy<AppActions> actions, PortChanger changer, ContainerUpdater updater,
        Engines.HomeEngine home, AppLocks appLocks, DomainService domains, HealthSettings health, RestartSchedules restarts, SecretProtector protector,
        IDbContextFactory<GitberthDb> dbFactory, GitberthOptions options, ActivityLog activity, ILogger<AppSettingsService> logger,
        Notifications.NotificationSettings? notify = null, Audit.AuditLog? audit = null, ServerApps? servers = null, HostGuard? hostGuard = null)
        : this(new AppSettingsHost(catalog, apps, actions, appLocks, domains, health, restarts, protector, dbFactory, options, activity, notify, servers), changer, updater,
            home.Recreate, options, logger, audit, hostGuard)
    {
    }

    /// <summary>The service over its seam: what it asks of the catalog, the Git apps' records, deploys, domains and Activity.</summary>
    /// <param name="audit">Where each applied change is recorded (SettingsAudit); none in older tests.</param>
    /// <param name="hostGuard">
    /// What the app's containers have of the host now, and which volumes reach it (Docker's answer); without it, only what
    /// the settings themselves say is read (older tests).
    /// </param>
    internal AppSettingsService(IAppSettingsHost host, PortChanger changer, ContainerUpdater updater, IContainerEngine engine, GitberthOptions options,
        ILogger<AppSettingsService> logger, Audit.AuditLog? audit = null, HostGuard? hostGuard = null)
    {
        _host = host;
        _changer = changer;
        _updater = updater;
        _engine = engine;
        _options = options;
        _logger = logger;
        _audit = audit;
        _guard = hostGuard;
    }

    /// <summary>
    /// The app's record when Gitberth deploys it (a Git app, an uploaded one, an inline Compose app, or any app on a server),
    /// as its page has the app; null otherwise.
    /// </summary>
    private static AppDefinition? DeployedRow(AppView view) =>
        view.Summary.Source is AppSource.Git or AppSource.Compose or AppSource.Upload || view.Row is { OnServer: true } ? view.Row : null;

    /// <summary>Null when there's no such app. Without a container, the settings are the snapshot's (ApplyKind.Snapshot).</summary>
    public async Task<SettingsView?> LoadAsync(string key, CancellationToken ct = default)
    {
        if (await _host.ViewAsync(key, ct) is not { } view) return null;
        var loaded = await LoadCoreAsync(view, key, ct);
        // What it reaches of the host now: the tab says so, and keeps what runs in it to an Owner or Admin.
        return _guard is null ? loaded : loaded with { HostReach = await _guard.OfAppAsync(view, ct) };
    }

    private async Task<SettingsView> LoadCoreAsync(AppView view, string key, CancellationToken ct)
    {
        var app = view.Summary;
        // A Git app, or an inline Compose app: its record is the truth for its settings, and a deploy applies them. An app
        // on a server is one too, whatever its source; its container's volumes there are read for the Volumes section.
        if (DeployedRow(view) is { } gitRow)
        {
            var server = gitRow.OnServer ? await _host.ServerAsync(gitRow, ct) : null;
            return new SettingsView(app, app.ContainerId, _host.GitContainer(gitRow), _host.GitAppOptions(gitRow), _host.GitOptions(gitRow),
                new EditAccess(null, null, null, ViaDeploy: true, null, GitAppSettings.ReadOnlyFor(gitRow)), null)
            {
                Server = server?.Name,
                ServerVolumes = server?.Volumes,
            };
        }
        var options = await _host.OptionsAsync(key, ct);
        if (view.Inspect is { } inspect)
        {
            var image = await ImageAsync(inspect, ct);
            return new SettingsView(app, ContainerPorts.Str(inspect, "Id"), ContainerSettingsJson.Read(inspect, image), options, null,
                await AccessAsync(app.Container, inspect, ct), image is null ? null : ContainerSettingsJson.Facts(image));
        }
        var snapshot = view.Row is { } row ? await _host.SnapshotAsync(row.Id, ct) : null;
        return new SettingsView(app, null, snapshot?.Settings ?? new ContainerSettings(), options, null,
            new EditAccess(null, null, $"There's no container yet: {app.Container} joins its networks when it's created.", false, null, new HashSet<SettingField>()), null);
    }

    /// <summary>
    /// The variables a plan's lines mask: those marked secret before the change and after it (the options' secret names, and
    /// any variable marked secret itself), so a line never shows a value that was secret, even when the change un-marks it.
    /// </summary>
    internal static IReadOnlyList<string> MaskedKeys(SettingsEdit edit) =>
        edit.LoadedOptions.SecretKeys.Concat(edit.WantedOptions.SecretKeys)
            .Concat(edit.Loaded.Env.Where(e => e.Secret).Select(e => e.Key))
            .Concat(edit.Wanted.Env.Where(e => e.Secret).Select(e => e.Key))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>What applying the edit would do, with every line, problem and consequence. It changes nothing.</summary>
    public async Task<SettingsPlan> PlanAsync(string key, SettingsEdit edit, CancellationToken ct = default)
    {
        if (await _host.ViewAsync(key, ct) is not { } view) return new SettingsPlan { Key = key, Edit = edit, Blocked = $"There's no app called {key}." };
        var app = view.Summary;
        // A swap limit set before, and not changed with it, follows a new memory limit, so Docker takes the change.
        edit = edit with { Wanted = ContainerUpdater.FollowSwap(edit.Loaded, edit.Wanted) };
        var fields = SettingsDiff.Changed(edit.Loaded, edit.Wanted);
        // What the lines (and the engine's) mask: every variable that's secret before the change or after it, so un-marking
        // one never shows the value it had. A Compose snippet holds only the wanted values, masked as they'll be.
        var secrets = MaskedKeys(edit);
        var own = OptionLines(edit.LoadedOptions, edit.WantedOptions).Concat(GitLines(edit.LoadedGit, edit.WantedGit)).ToList();
        // Gitberth's own fields are checked whatever else changed, so Apply never meets them as an error halfway; and so is the
        // host, an Owner's and an Admin's (Act.Host), whatever way the change takes.
        var ownProblems = OptionProblems(edit.LoadedOptions, edit.WantedOptions)
            .Concat(GitProblems(edit.LoadedGit, edit.WantedGit, plainGit: view.Row is { } gitRow && Git.RepoRef.Of(gitRow.Owner, gitRow.Repo) is Git.PlainGitRepoRef)).ToList();
        if (await HostProblemAsync(view, edit, fields, ct) is { } host) ownProblems.Add(host);
        // A Git setting (how it's built, its Dockerfile, its filters) is the next deploy's build: it says so before the save, as the save does.
        var consequence = own.Count == 0 ? null
            : own.Any(l => l.How == ApplyKind.Rebuild) ? "Saved at once: nothing restarts. The next deploy builds it with the change."
            : "Saved at once: nothing restarts.";
        var plan = new SettingsPlan { Key = key, Edit = edit, Lines = own, Problems = ownProblems, Consequence = consequence };
        if (fields.Count == 0) return plan;
        // An app on a server: saved, and made live by a deploy (nothing changes live there); what a server can't run yet,
        // and a volume change that would leave its data behind, are said before it's saved.
        if (DeployedRow(view) is { OnServer: true } onServer)
            return await PlanOnServerAsync(view, onServer, edit, fields, secrets, own, ownProblems, plan, ct);
        var deployed = DeployedRow(view) is not null;
        var context = await ContextAsync(deployed, ct);
        var problems = SettingsRules.Check(edit.Wanted, context).Where(p => p.Field is not { } f || fields.Contains(f)).Concat(LabelProblems(edit, fields))
            .Concat(ownProblems).ToList();

        // A Git app (or an inline Compose app): saved, its limits applied live, the rest by a deploy without a build.
        if (deployed)
        {
            problems.AddRange(fields.Where(GitAppSettings.ReadOnly.Contains).Select(f => new SettingProblem(f,
                f == SettingField.Image ? "A Git app's image is built from its repo." : "A Git app always runs on the shared network.")));
            var lines = SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, f => SettingFields.Live.Contains(f) ? ApplyKind.Live : ApplyKind.Deploy);
            // Variables changed only for previews: production's container stays as it is.
            var previewsOnly = fields.Contains(SettingField.Env) && SameForProduction(edit.Loaded.Env, edit.Wanted.Env);
            var recreate = fields.Any(f => !SettingFields.Live.Contains(f) && !(f == SettingField.Env && previewsOnly));
            return plan with
            {
                Lines = [.. lines, .. own],
                Problems = problems,
                Consequence = !recreate ? (previewsOnly ? "Production doesn't restart: previews take it with their next deploy." : "No restart.")
                    : !app.Running ? "Saved. It applies with the next deploy."
                    : view.Row is { } busy && await _host.DeployActiveAsync(busy.Id, ct) ? UnderWay
                    : view.Row is { } row && await _host.UnnoticedAsync(row, app.Running, ct) ? "Applies with a deploy without a build: no downtime for its domains."
                    : "Applies with a deploy without a build: a few seconds offline.",
            };
        }

        // No container: the snapshot changes, and applies when it's created.
        if (view.Inspect is not { } inspect)
        {
            if (view.Row is null) return plan with { Blocked = $"There's no container called {app.Container}." };
            return plan with
            {
                Lines = [.. SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, _ => ApplyKind.Snapshot), .. own],
                Problems = problems,
                Consequence = $"Saved. It applies when {app.Title} is created.",
            };
        }

        var verdict = RecreateRules.Classify(app.Container, inspect, await RecreateContextAsync(app.Container, ct), ChangeScope.Settings);
        var compose = verdict.Compose ?? (verdict.Kind == RecreateKind.Compose ? ComposeService.Of(inspect) : null);
        var live = fields.All(SettingFields.Live.Contains)
            && ContainerUpdater.CanApplyLive(ContainerSettingsJson.Read(inspect, null), SettingsDiff.Merge(ContainerSettingsJson.Read(inspect, null), edit.Wanted, fields),
                fields, inspect["HostConfig"] as JsonObject);

        // Gitberth itself: its title and stats only; anything else is a change to its Compose file.
        if (verdict.Kind == RecreateKind.Self)
            return plan with
            {
                Lines = [.. SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, _ => ApplyKind.Compose), .. own],
                ComposeSnippet = compose is null ? null : ComposeSnippet.For(compose, edit.Wanted, fields, edit.WantedOptions.SecretKeys),
                ComposeCommand = compose?.Command,
                Blocked = compose is null ? verdict.Reason : null,
                Consequence = $"Gitberth's own container: change it in {compose?.File ?? "its Compose file"}, then run the command.",
            };
        // Swarm, Kubernetes, Gitberth's helpers and a deploy's temporaries: nothing of theirs changes here.
        if (verdict.Kind is RecreateKind.Swarm or RecreateKind.Kubernetes or RecreateKind.Helper or RecreateKind.DeployTemporary)
            return plan with { Lines = [.. SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, _ => ApplyKind.Recreate), .. own], Blocked = verdict.Reason };
        // Compose: limits live (Compose sets them again when it recreates the container); anything else is YAML.
        if (verdict.Kind == RecreateKind.Compose && !live && compose is not null)
            return plan with
            {
                Lines = [.. SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, _ => ApplyKind.Compose), .. own],
                Problems = problems,
                ComposeSnippet = ComposeSnippet.For(compose, edit.Wanted, fields, edit.WantedOptions.SecretKeys),
                ComposeCommand = compose.Command,
                Consequence = $"Change it in Compose: put this in {compose.File}, then run the command.",
            };

        // Any other app: the engine's plan, a docker update or a recreate.
        var change = await _changer.PlanAsync(app.Container, new ContainerEditRequest
        {
            ContainerId = edit.ContainerId ?? "",
            Loaded = edit.Loaded,
            Wanted = edit.Wanted,
            // The Network tab's port change is journaled as one.
            Kind = fields.Count == 1 && fields.Contains(SettingField.Ports) ? ChangeKind.Ports : ChangeKind.Settings,
            HealthPath = edit.WantedOptions.HealthCheckPath,
            WebPort = edit.WantedOptions.WebPort,
            SecretKeys = secrets,
            // The dialog's lines name it as the page does (Adminer), not by its container (gb-adminer).
            Title = app.Title,
        }, ct);
        var engineLines = change.Changes.Select(c => new SettingLine(SettingField.Ports, c.Port, c.Before, c.After, ApplyKind.Recreate)).Concat(change.Settings);
        return plan with
        {
            Lines = [.. engineLines, .. own],
            Change = change,
            Problems = problems,
            Blocked = problems.Count > 0 ? null : change.Blocked,
            Consequence = change.LiveOnly ? "No restart."
                : change.Running ? change.Impact.FirstOrDefault() ?? "It restarts once."
                : $"{app.Title} is stopped: it's recreated stopped, so nothing goes offline.",
        };
    }

    /// <summary>
    /// Does it: Gitberth fields saved; Git apps saved (and deployed with Now); a recreate or live change started through
    /// PortChanger.Start (the job is returned, and once it's Done or WaitsForStart the row is synced and the domains too).
    /// </summary>
    public async Task<SettingsOutcome> ApplyAsync(SettingsPlan plan, ApplyTiming timing = ApplyTiming.Now, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        // Asked again of the app as it is now, whatever the plan says: a plan made before a role changed, or for another container.
        if (!Rights.Permits(Act.Host) && await _host.ViewAsync(plan.Key, ct) is { } current
            && await HostProblemAsync(current, plan.Edit, SettingsDiff.Changed(plan.Edit.Loaded, plan.Edit.Wanted), ct) is { } refused)
            throw new RightsException(refused.Message);
        SettingsOutcome outcome;
        try
        {
            outcome = await ApplyCoreAsync(plan, timing, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await AuditAsync(plan, ex.Message);
            throw;
        }
        // A change the engine carries out is recorded when it ends (FollowAsync), with how it ended.
        if (outcome.Job is null && plan.Lines.Count > 0 && (outcome.Ok || plan.Problems.Count == 0)) await AuditAsync(plan, outcome.Ok ? null : outcome.Message);
        return outcome;
    }

    // The change in the audit log (SettingsAudit), as the app is now (it may have been adopted, or renamed, by it).
    private async Task AuditAsync(SettingsPlan plan, string? error)
    {
        if (_audit is null) return;
        try
        {
            if (await _host.ViewAsync(plan.Key, CancellationToken.None) is not { } view) return;
            var summary = view.Summary with { Title = plan.Edit.LoadedOptions.Name is { Length: > 0 } loaded ? loaded : view.Summary.Title };
            foreach (var entry in SettingsAudit.For(summary, view.Row?.Id, plan, error)) _audit.Record(entry);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation(ex, "Couldn't record {Key}'s settings change", plan.Key);
        }
    }

    private async Task<SettingsOutcome> ApplyCoreAsync(SettingsPlan plan, ApplyTiming timing, CancellationToken ct)
    {
        if (plan.Problems.Count > 0) return new SettingsOutcome(false, plan.Problems[0].Message, Problems: plan.Problems);
        if (plan.Blocked is { } blocked) return new SettingsOutcome(false, blocked);
        if (plan.ComposeSnippet is not null) return new SettingsOutcome(false, "Compose manages this container: change it in its file, then run the command.");
        if (plan.Lines.Count == 0) return new SettingsOutcome(false, "There's nothing to apply.");
        if (await _host.ViewAsync(plan.Key, ct) is not { } view) return new SettingsOutcome(false, $"There's no app called {plan.Key}.");
        var app = view.Summary;
        var edit = plan.Edit;
        var fields = SettingsDiff.Changed(edit.Loaded, edit.Wanted);

        // Gitberth's own data first: it adopts the container when it needs a row.
        var optionsChanged = OptionLines(edit.LoadedOptions, edit.WantedOptions).Any();
        if (optionsChanged) await _host.SaveOptionsAsync(plan.Key, edit.WantedOptions, ct);

        if (DeployedRow(view) is { } gitRow) return await ApplyGitAsync(app, gitRow, edit, fields, timing, ct);
        if (fields.Count == 0) return new SettingsOutcome(true, "Saved.");

        if (view.Inspect is null)
        {
            if (view.Row is not { } row) return new SettingsOutcome(false, $"There's no container called {app.Container}.");
            var snapshot = await _host.SnapshotAsync(row.Id, ct);
            var settings = SettingsDiff.Merge(snapshot?.Settings ?? edit.Loaded, edit.Wanted, fields);
            await _host.SaveSnapshotAsync(row.Id, new AppSnapshot(settings, snapshot?.Networks ?? []), ct);
            await ActivityAsync(app.Container, row.Id, ActivityKind.Settings, $"{Capital(SettingsDiff.Summary(edit.Loaded, edit.Wanted, fields))}; it applies when it's created.",
                ActivityTone.Neutral);
            return new SettingsOutcome(true, $"Saved. It applies when {app.Title} is created.");
        }

        if (plan.Change is not { } change) return new SettingsOutcome(false, "There's no change to make.");
        // A settings change of any kind adopts the container first, so its row keeps the tag before a recreate pins a digest.
        var appId = view.Row?.Id ?? (await _host.AdoptAsync(app.Container, ct)).Id;
        var job = _changer.Start(change);
        _ = FollowAsync(job, app.Container, appId, plan);
        return new SettingsOutcome(true, change.LiveOnly ? "Updating its limits." : $"Recreating {app.Title}.", job);
    }

    /// <summary>The Network tab's ports, for any app: PlanAsync with only Ports changed, the web marker kept as Gitberth data.</summary>
    public async Task<SettingsPlan> PlanPortsAsync(string key, string? containerId, IReadOnlyList<PortRow> rows, string? loaded, CancellationToken ct = default)
    {
        var view = await _host.ViewAsync(key, ct);
        var settings = view?.Inspect is { } inspect ? ContainerSettingsJson.Read(inspect, null)
            : view?.Row is { } row ? (await _host.SnapshotAsync(row.Id, ct))?.Settings ?? new ContainerSettings()
            : new ContainerSettings();
        var rules = rows.Where(r => r.ContainerPort is not null)
            .Select(r => new PortRule(r.ContainerPort!.Value, PortRules.ProtocolOf(r.Protocol), r.Access, r.Access == PortAccess.Internal ? null : r.HostPort, r.HostIp))
            .ToList();
        var web = rows.FirstOrDefault(r => r.IsWeb && r.ContainerPort is not null && PortRules.ProtocolOf(r.Protocol) == "tcp")?.ContainerPort;
        var options = view is null ? new AppOptions() : await _host.OptionsAsync(key, ct);
        var edit = new SettingsEdit(containerId, settings, settings with { Ports = rules }, options, options with { WebPort = web });
        if (loaded is not null && view?.Row is { } saved && AppSettingsModel.PortsKey(saved.Ports) != loaded)
            return new SettingsPlan { Key = key, Edit = edit, Blocked = $"{view.Summary.Container}'s ports changed since you started editing." };
        return await PlanAsync(key, edit, ct);
    }

    // A Git app's change that needs a new container, saved while one of its deploys is queued or running: that deploy read
    // the app before the save, so the change stays pending until the next one.
    private const string UnderWay = "Saved for the next deploy: a deploy is already under way.";

    /// <summary>
    /// An app on a server's change: every field it carries is saved and made live by a deploy (a server changes nothing of a
    /// running container yet, its memory and CPUs included); an image app's new image by a deploy that pulls it. What the
    /// server can't run yet is refused before it's saved, and so is a volume change its next deploy would refuse
    /// (<see cref="ServerRules.VolumesChange"/>). Its limits are checked against nothing of this host's.
    /// </summary>
    private async Task<SettingsPlan> PlanOnServerAsync(AppView view, AppDefinition row, SettingsEdit edit, IReadOnlySet<SettingField> fields, IReadOnlyList<string> secrets,
        List<SettingLine> own, List<SettingProblem> ownProblems, SettingsPlan plan, CancellationToken ct)
    {
        var app = view.Summary;
        var readOnly = GitAppSettings.ReadOnlyFor(row);
        var problems = SettingsRules.Check(edit.Wanted, new SettingsContext(0, 0, new HashSet<string>(), GitApp: true))
            .Where(p => p.Field is not { } f || fields.Contains(f)).Concat(LabelProblems(edit, fields)).Concat(ownProblems).ToList();
        problems.AddRange(fields.Where(readOnly.Contains).Select(f => new SettingProblem(f,
            f == SettingField.Image ? "Its image is built from its source." : "An app on a server has no network mode of its own.")));
        var server = await _host.ServerAsync(row, ct);
        var name = server?.Name ?? "its server";
        // What the change brings that a server can't run (what was there already is the page's warning, not this change's).
        var before = ServerRules.NotCarried(edit.Loaded).Select(n => n.What).ToHashSet(StringComparer.Ordinal);
        if (ServerRules.NotCarried(edit.Wanted).Where(n => !before.Contains(n.What)).ToList() is { Count: > 0 } added)
            problems.Add(new SettingProblem(added[0].Field, $"{name} can't run {ServerRules.Join(added.Select(n => n.What).ToList())} yet: take {(added.Count == 1 ? "it" : "them")} out, or its next deploy is refused."));
        if (fields.Contains(SettingField.Mounts) && server?.Volumes is { } volumes && ServerRules.VolumesChange(name, volumes, edit.Wanted.Mounts) is { } volumeProblem)
            problems.Add(new SettingProblem(SettingField.Mounts, volumeProblem));
        // A variable its deploys there get (every deploy's and production's) that its server can't keep as it is: the ones this
        // change brings or changes, named and never said (one there already is the page's warning, not this change's).
        if (fields.Contains(SettingField.Env))
        {
            var had = edit.Loaded.Env.Select(e => (e.Key, e.Value, e.Scope)).ToHashSet();
            foreach (var v in EnvScopes.ForDeploy(edit.Wanted.Env, preview: false).Where(v => !had.Contains((v.Key, v.Value, v.Scope))))
                if (_host.VariableProblem(row, v.Key, v.Value) is { } variable)
                    problems.Add(new SettingProblem(SettingField.Env, variable));
        }
        var pulls = fields.Contains(SettingField.Image) && GitAppSettings.PullsOnServer(row);
        var lines = SettingsDiff.Lines(edit.Loaded, edit.Wanted, fields, secrets, f => f == SettingField.Image ? ApplyKind.Rebuild : ApplyKind.Deploy);
        var previewsOnly = fields.Count == 1 && fields.Contains(SettingField.Env) && SameForProduction(edit.Loaded.Env, edit.Wanted.Env);
        return plan with
        {
            Lines = [.. lines, .. own],
            Problems = problems,
            Consequence = previewsOnly ? "No restart."
                : !app.Running ? "Saved. It applies with the next deploy."
                : await _host.DeployActiveAsync(row.Id, ct) ? UnderWay
                : pulls ? $"Applies with a deploy that pulls the new image: a few seconds offline while its container on {name} is replaced."
                : $"Applies with a deploy without a build: a few seconds offline while its container on {name} is replaced.",
        };
    }

    // A Git app: the database first (its deploys use it), then its limits live when it runs and no deploy is under way.
    // An app on a server takes nothing live: what changed waits for a deploy, started now when it runs.
    private async Task<SettingsOutcome> ApplyGitAsync(AppSummary app, AppDefinition row, SettingsEdit edit, IReadOnlySet<SettingField> fields, ApplyTiming timing,
        CancellationToken ct)
    {
        var saved = await _host.SaveGitAsync(row.Id, edit, ct);
        if (saved.Problems.Count > 0) return new SettingsOutcome(false, saved.Problems[0].Message, Problems: saved.Problems);
        if (row.OnServer) return await ApplyOnServerAsync(app, row, edit, fields, saved, timing, ct);
        var messages = new List<string>();
        LiveResult? live = null;
        if (saved.LiveChanged.Count > 0)
        {
            if (app.Running && !await _host.DeployActiveAsync(row.Id, ct))
                using (await _host.LockAppAsync(row.Id, ct))
                    live = await _updater.ApplyToAsync(app.Container, edit.Wanted, saved.LiveChanged, ct);
            if (live is { Ok: true }) messages.Add(live.Message);
            else
            {
                // A deploy recreates it with the same values in any case: until then the change waits, marked pending.
                await _host.MarkPendingAsync(row.Id, ct);
                messages.Add(live is null ? "Saved. It applies with the next deploy." : $"Saved. {live.Message} It applies with the next deploy.");
            }
        }
        int? deployment = null;
        if (saved.RecreateNeeded)
        {
            // A deploy already under way read the app before this save: it stays pending (the deploy says so when it ends),
            // and the next deploy applies it.
            if (timing == ApplyTiming.Now && await _host.DeployActiveAsync(row.Id, ct))
                messages.Add(UnderWay);
            else if (timing == ApplyTiming.Now && (deployment = await _host.ApplyIfRunningAsync(row.Id, ct)) is not null)
                messages.Add("Saved. A deploy without a build applies it.");
            else messages.Add("Saved. It applies with the next deploy.");
        }
        if (saved.RebuildNeeded) messages.Add("Saved. The next deploy builds it with the change.");
        if (messages.Count == 0) messages.Add("Saved.");
        // What a deploy will apply is this save's record; what was changed live is ContainerUpdater's, written once.
        var queued = fields.Where(f => live is not { Ok: true } || !saved.LiveChanged.Contains(f)).ToHashSet();
        if (queued.Count > 0)
            await ActivityAsync(app.Container, row.Id, ActivityKind.Settings,
                $"{Capital(SettingsDiff.Summary(edit.Loaded, edit.Wanted, queued))}: saved for {(deployment is not null ? "a deploy without a build" : "the next deploy")}.",
                ActivityTone.Neutral);
        return new SettingsOutcome(true, string.Join(' ', messages.Distinct()), DeploymentId: deployment);
    }

    // An app on a server's saved change: a new image is pulled by a deploy, anything else of its container's by a deploy
    // without a build, started now when it runs (and no deploy is under way), else left for its next deploy with the
    // pending banner up. Its memory and CPUs too: a server's container takes them when it's made.
    private async Task<SettingsOutcome> ApplyOnServerAsync(AppSummary app, AppDefinition row, SettingsEdit edit, IReadOnlySet<SettingField> fields, GitSaved saved,
        ApplyTiming timing, CancellationToken ct)
    {
        var pulls = saved.RebuildNeeded && GitAppSettings.PullsOnServer(row);
        var recreate = saved.RecreateNeeded || saved.LiveChanged.Count > 0;
        if (saved.LiveChanged.Count > 0 && !saved.RecreateNeeded) await _host.MarkPendingAsync(row.Id, ct);
        string message;
        int? deployment = null;
        if (!recreate && !saved.RebuildNeeded) message = "Saved.";
        else if (timing == ApplyTiming.Now && await _host.DeployActiveAsync(row.Id, ct)) message = UnderWay;
        else if (timing == ApplyTiming.Now && pulls && (deployment = await _host.PullIfRunningAsync(row.Id, ct)) is not null) message = "Saved. A deploy pulls the new image and applies it.";
        else if (timing == ApplyTiming.Now && !saved.RebuildNeeded && (deployment = await _host.ApplyIfRunningAsync(row.Id, ct)) is not null) message = "Saved. A deploy without a build applies it.";
        else message = saved.RebuildNeeded && !pulls ? "Saved. The next deploy builds it with the change." : "Saved. It applies with the next deploy.";
        if (fields.Count > 0)
            await ActivityAsync(app.Container, row.Id, ActivityKind.Settings,
                $"{Capital(SettingsDiff.Summary(edit.Loaded, edit.Wanted, fields))}: saved for {(deployment is not null ? pulls ? "a deploy that pulls it" : "a deploy without a build" : "the next deploy")}.",
                ActivityTone.Neutral);
        return new SettingsOutcome(true, message, DeploymentId: deployment);
    }

    // Once the change is over, however it ended: the row follows the container that holds the name (the new one, or the
    // original put back), and after one that worked, the domains its new ports. Its record in Activity is the engine's (the
    // journal row of a recreate, ContainerUpdater's entry for a live change), so none is written here.
    private async Task FollowAsync(PortChangeJob job, string container, int appId, SettingsPlan? settings = null)
    {
        try
        {
            var result = await job.Completion;
            var plan = job.Plan;
            await _host.SyncAsync(appId, CancellationToken.None);
            if (settings is not null) await AuditAsync(settings, result.Ok ? null : result.Message);
            if (result.Ok && !plan.LiveOnly) await _host.SyncDomainsAsync(appId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Bringing {Container}'s record in line after its change failed", container);
        }
    }

    // What the form may change, and why not: the change engine's rules, read without the rest of the host.
    private async Task<EditAccess> AccessAsync(string name, JsonObject inspect, CancellationToken ct)
    {
        var context = await RecreateContextAsync(name, ct);
        var verdict = RecreateRules.Classify(name, inspect, context, ChangeScope.Settings);
        var live = RecreateRules.LiveRefusal(name, inspect, context);
        var mode = ContainerPorts.Str(inspect["HostConfig"], "NetworkMode");
        var readOnly = new HashSet<SettingField>();
        if (ContainerSettingsJson.IsOwnMode(mode)) readOnly.Add(SettingField.Ports);
        if (verdict.Kind == RecreateKind.Self) readOnly.UnionWith(Enum.GetValues<SettingField>());
        var networks = verdict.Kind is RecreateKind.Swarm or RecreateKind.Kubernetes or RecreateKind.Helper or RecreateKind.DeployTemporary ? verdict.Reason
            : ContainerSettingsJson.IsOwnMode(mode) ? $"It uses network mode {mode}: it has no networks of its own." : null;
        return new EditAccess(verdict.Allowed || verdict.Kind == RecreateKind.Compose ? null : verdict.Reason, live, networks, false,
            verdict.Kind == RecreateKind.Compose ? verdict.Compose : null, readOnly);
    }

    private async Task<RecreateContext> RecreateContextAsync(string name, CancellationToken ct) =>
        new(await _engine.VersionAsync(ct), _options.OwnContainer, [], await _engine.ListNetworksAsync(ct), "",
            await _changer.WhyNotChangeAsync(name, ct));

    private async Task<SettingsContext> ContextAsync(bool gitApp, CancellationToken ct)
    {
        var host = await Try<EngineHost>(() => _engine.HostAsync(ct));
        var networks = await Try<JsonArray>(async () => await _engine.ListNetworksAsync(ct));
        return new SettingsContext(host?.Cpus ?? 0, host?.MemoryBytes ?? 0, networks is null ? new HashSet<string>() : CloneSpec.NetworkNames(networks), gitApp);
    }

    private async Task<T?> Try<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Couldn't read the host's facts for a settings plan");
            return null;
        }
    }

    private async Task<JsonObject?> ImageAsync(JsonObject inspect, CancellationToken ct)
    {
        var id = ContainerPorts.Str(inspect, "Image");
        return id.Length == 0 ? null : await Try<JsonObject>(() => _engine.InspectImageAsync(id, ct));
    }

    // gitberth.* and com.docker.compose.* are Gitberth's and Compose's: shown, never changed here.
    private static IEnumerable<SettingProblem> LabelProblems(SettingsEdit edit, IReadOnlySet<SettingField> fields)
    {
        if (!fields.Contains(SettingField.Labels)) yield break;
        static IEnumerable<KeyValuePair<string, string>> Reserved(IReadOnlyDictionary<string, string> labels) =>
            labels.Where(l => l.Key.StartsWith("gitberth.", StringComparison.Ordinal) || l.Key.StartsWith("com.docker.compose.", StringComparison.Ordinal))
                .OrderBy(l => l.Key, StringComparer.Ordinal);
        if (!Reserved(edit.Loaded.Labels).SequenceEqual(Reserved(edit.Wanted.Labels)))
            yield return new SettingProblem(SettingField.Labels, "The gitberth.* and com.docker.compose.* labels are Gitberth's and Compose's: they can't be changed here.");
    }

    /// <summary>
    /// What's wrong with the edit's own Gitberth fields, as saving them would refuse it (a name that can't be used, a
    /// restart sooner than every 5 minutes), said before Apply: only what changed is checked.
    /// </summary>
    internal static List<SettingProblem> OptionProblems(AppOptions before, AppOptions after)
    {
        var problems = new List<SettingProblem>();
        var name = after.Name.Trim();
        if (name != before.Name && (AppService.NameProblem(name) ?? ContainerTitles.Problem(name)) is { } nameProblem) problems.Add(new(null, nameProblem));
        if (after.ScheduledRestart is { } every && every != before.ScheduledRestart && RestartInterval.Problem(every.Amount, every.Unit) is { } restartProblem)
            problems.Add(new(null, "Scheduled restart: " + restartProblem));
        return problems;
    }

    // ---- The host (Act.Host: an Owner's and an Admin's) ----

    /// <summary>
    /// Why the person acting may not make this change: it gives the app more of the host than it has now (a host folder, a
    /// volume a container with the host uses, privileged mode, a device…: <see cref="HostReach"/>), or it changes what runs in
    /// an app that has some (anything but its limits, restart policy, ports, logging, how it's stopped, and Gitberth's own
    /// options but the image updates follow and its registry sign-in; for a Git app, how it's built). Null when they may (an
    /// Owner, an Admin, Gitberth's own jobs), or it reaches nothing of the host. What the app has is read from it as it is
    /// now, not from the form alone.
    /// </summary>
    internal async Task<SettingProblem?> HostProblemAsync(AppView view, SettingsEdit edit, IReadOnlySet<SettingField> fields, CancellationToken ct)
    {
        if (Rights.Permits(Act.Host)) return null;
        var title = view.Summary.Title;
        var context = _guard is null ? HostReachContext.None : await _guard.ContextAsync(view.Row?.Slug, ct);
        // What it has now: as its record or its container has it, as the form loaded it, and what Docker says of its containers.
        var actual = DeployedRow(view) is { } deployed ? _host.GitContainer(deployed)
            : view.Inspect is { } inspect ? ContainerSettingsJson.Read(inspect, null)
            : view.Row is { } row ? (await _host.SnapshotAsync(row.Id, ct))?.Settings ?? edit.Loaded
            : edit.Loaded;
        var has = HostReach.Of(actual, context).Concat(HostReach.Of(edit.Loaded, context)).ToList();
        if (_guard is not null) has.AddRange(await _guard.OfAppAsync(view, ct));
        has = has.Distinct(StringComparer.Ordinal).ToList();

        // What the change gives it beyond that: a volume it didn't have is asked whether a container with the host uses it.
        var mounted = actual.Mounts.Concat(edit.Loaded.Mounts).Where(m => m.Kind == MountKind.Volume).Select(m => m.Source).ToHashSet(StringComparer.Ordinal);
        var added = edit.Wanted.Mounts.Where(m => m.Kind == MountKind.Volume && !mounted.Contains(m.Source)).Select(m => m.Source).ToList();
        var guarded = _guard is null || added.Count == 0 ? null : await _guard.GuardedVolumesAsync(added, view.Summary.Container, ct);
        var more = HostReach.More(has, HostReach.Of(edit.Wanted, context with { GuardedVolumes = guarded }));
        if (more.Count > 0)
            return new SettingProblem(HostReach.Fields.Where(fields.Contains).Select(f => (SettingField?)f).FirstOrDefault(),
                $"{Rights.Refusal(Rights.Acting, Act.Host)} This gives {title} {HostReach.Say(more)}.");
        if (has.Count == 0) return null;
        var runs = fields.Where(f => !HostReach.Harmless.Contains(f)).Select(f => (SettingField?)f).ToList();
        var options = OptionLines(edit.LoadedOptions, edit.WantedOptions).Any(l => l.Label is "Tracked image" or "Registry sign-in");
        var build = GitLines(edit.LoadedGit, edit.WantedGit).Any(l => l.How == ApplyKind.Rebuild);
        if (runs.Count == 0 && !options && !build) return null;
        return new SettingProblem(runs.FirstOrDefault(), $"{HostGuard.Refusal(title, has, "change what runs in it")} Its limits, restart policy and ports are still yours to change.");
    }

    // The CHANGE lines of Gitberth's own data, applied at once.
    internal static IEnumerable<SettingLine> OptionLines(AppOptions before, AppOptions after)
    {
        SettingLine Line(string label, string from, string to) => new(null, label, from, to, ApplyKind.Gitberth);
        if (before.Name != after.Name) yield return Line("Name", before.Name, after.Name);
        if (before.WebPort != after.WebPort) yield return Line("Web port", before.WebPort?.ToString() ?? "none", after.WebPort?.ToString() ?? "none");
        if (before.HealthCheckPath != after.HealthCheckPath) yield return Line("Health URL", before.HealthCheckPath ?? "none", after.HealthCheckPath ?? "none");
        if (before.GatherStats != after.GatherStats) yield return Line("Gather stats", before.GatherStats ? "on" : "off", after.GatherStats ? "on" : "off");
        if (before.Notify != after.Notify) yield return Line("Notifications", before.Notify ? "on" : "off", after.Notify ? "on" : "off");
        if (before.ScheduledRestart != after.ScheduledRestart)
            yield return Line("Scheduled restart", before.ScheduledRestart?.ToString() ?? "never", after.ScheduledRestart?.ToString() ?? "never");
        if (before.Updates != after.Updates) yield return Line("Updates", PolicyWords(before.Updates), PolicyWords(after.Updates));
        if (before.TrackedImage != after.TrackedImage) yield return Line("Tracked image", before.TrackedImage ?? "its image", after.TrackedImage ?? "its image");
        if (before.RegistryId != after.RegistryId) yield return Line("Registry sign-in", before.RegistryId is null ? "none" : "set", after.RegistryId is null ? "none" : "set");
        if (!before.SecretKeys.Order(StringComparer.Ordinal).SequenceEqual(after.SecretKeys.Order(StringComparer.Ordinal)))
            yield return Line("Secret variables", Names(before.SecretKeys), Names(after.SecretKeys));
        if (before.Pinned != after.Pinned) yield return Line("Pinned", before.Pinned ? "yes" : "no", after.Pinned ? "yes" : "no");
    }

    /// <summary>Whether two sets of a Git app's variables give production the same ones (only values for previews differ).</summary>
    internal static bool SameForProduction(IReadOnlyList<EnvSetting> before, IReadOnlyList<EnvSetting> after)
    {
        static IEnumerable<string> Key(IEnumerable<EnvSetting> env) => EnvScopes.ForDeploy(env.Where(e => !e.FromImage), preview: false)
            .OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}|{e.Secret}|{e.BuildTime}");
        return Key(before).SequenceEqual(Key(after), StringComparer.Ordinal);
    }

    internal static IEnumerable<SettingLine> GitLines(GitOptions? before, GitOptions? after)
    {
        if (before is null || after is null || before == after) yield break;
        SettingLine Line(string label, string from, string to) => new(null, label, from, to, ApplyKind.Rebuild);
        if (before.Branch != after.Branch) yield return Line("Branch", before.Branch, after.Branch);
        if (before.Subdirectory != after.Subdirectory) yield return Line("Subfolder", before.Subdirectory ?? "the repo's root", after.Subdirectory ?? "the repo's root");
        // Each named as the Settings tab's field is.
        if (before.DockerfileMode != after.DockerfileMode) yield return Line("Build", BuildWords(before.DockerfileMode), BuildWords(after.DockerfileMode));
        if (before.CustomDockerfile != after.CustomDockerfile) yield return Line("Dockerfile", before.CustomDockerfile is null ? "none" : "set", after.CustomDockerfile is null ? "none" : "changed");
        if (before.ProjectHint != after.ProjectHint) yield return Line("Project to run", before.ProjectHint ?? "detected", after.ProjectHint ?? "detected");
        if (before.AutoDeploy != after.AutoDeploy) yield return new SettingLine(null, "Deploy on push", before.AutoDeploy ? "on" : "off", after.AutoDeploy ? "on" : "off", ApplyKind.Gitberth);
        if (before.VercelVariables != after.VercelVariables) yield return Line("Vercel's variables", before.VercelVariables ? "on" : "off", after.VercelVariables ? "on" : "off");
        // The Build and start card: each field the next build takes. Null settings (options loaded without them) stay as they are.
        if (after.Build is not null)
            foreach (var (label, from, to) in BuildSettingsRules.Changes(before.Build, after.Build)) yield return Line(label, from, to);
        // Build filters only decide whether a new commit deploys by itself: nothing restarts, and nothing is built again.
        if (Deploy.BuildFilters.Normalize(before.WatchPaths) != Deploy.BuildFilters.Normalize(after.WatchPaths))
            yield return new SettingLine(null, "Watch paths", FilterWords(before.WatchPaths, "any file"), FilterWords(after.WatchPaths, "any file"), ApplyKind.Gitberth);
        if (Deploy.BuildFilters.Normalize(before.IgnoredPaths) != Deploy.BuildFilters.Normalize(after.IgnoredPaths))
            yield return new SettingLine(null, "Ignored paths", FilterWords(before.IgnoredPaths, "none"), FilterWords(after.IgnoredPaths, "none"), ApplyKind.Gitberth);
        // The Ignored build step too: kept with the build settings, but only the next commits are asked it.
        if (after.Build is not null && BuildSettingsRules.IgnoreChange(before.Build, after.Build) is { } ignore)
            yield return new SettingLine(null, ignore.Label, ignore.Before, ignore.After, ApplyKind.Gitberth);
        // Base image updates: only what the next new build of a base image does.
        if (before.BaseImages != after.BaseImages)
            yield return new SettingLine(null, "Base image updates", Images.BaseImageWords.Policy(before.BaseImages), Images.BaseImageWords.Policy(after.BaseImages), ApplyKind.Gitberth);
        // Wait for checks: only whether the next new commits wait for their CI before they go live. Null leaves them as they are.
        if (after.Checks is not null && (before.Checks ?? Deploy.ChecksGate.Off).Normalized() is var was && was != after.Checks.Normalized())
            yield return new SettingLine(null, "Wait for checks", was.Words(), after.Checks.Normalized().Words(), ApplyKind.Gitberth);
        // Rolling releases: only how the next deploys go live. Null leaves them as they are.
        if (after.Rolling is not null && (before.Rolling ?? Deploy.RollingRelease.Off) is var rolledBefore && rolledBefore != after.Rolling)
            yield return new SettingLine(null, "Rolling releases", rolledBefore.Words(), after.Rolling.Words(), ApplyKind.Gitberth);
    }

    /// <summary>What's wrong with a Git app's build filters and its Wait for checks, when they changed: each field's first problem.</summary>
    /// <param name="plainGit">The app's repo is on a plain Git server, which has no checks to wait for.</param>
    internal static List<SettingProblem> GitProblems(GitOptions? before, GitOptions? after, bool plainGit = false)
    {
        var problems = new List<SettingProblem>();
        if (after is null) return problems;
        if (after.Checks is { } checks && checks != (before?.Checks ?? Deploy.ChecksGate.Off))
        {
            if (plainGit && checks.Mode != Deploy.ChecksMode.Off)
                problems.Add(new(null, "Wait for checks: a plain Git server has no API Gitberth can read a commit's checks from, so its apps can't wait for them."));
            else if (Deploy.ChecksGate.Problem(checks) is { } checksProblem)
                problems.Add(new(null, checksProblem));
        }
        if (after.Rolling is { } rolling && rolling != (before?.Rolling ?? Deploy.RollingRelease.Off) && Deploy.RollingRelease.Problem(rolling) is { } rollingProblem)
            problems.Add(new(null, rollingProblem));
        if (Deploy.BuildFilters.Normalize(after.WatchPaths) != Deploy.BuildFilters.Normalize(before?.WatchPaths)
            && Deploy.BuildFilters.Problem(after.WatchPaths, "Watch paths") is { } watch)
            problems.Add(new(null, watch));
        if (Deploy.BuildFilters.Normalize(after.IgnoredPaths) != Deploy.BuildFilters.Normalize(before?.IgnoredPaths)
            && Deploy.BuildFilters.Problem(after.IgnoredPaths, "Ignored paths") is { } ignored)
            problems.Add(new(null, ignored));
        if (after.Build is { } build && build.Normalized() != (before?.Build?.Normalized() ?? new BuildSettings()))
            problems.AddRange(BuildSettingsRules.Problems(build.Normalized()).Select(p => new SettingProblem(null, p)));
        return problems;
    }

    // A filter field in a change's line: its first few patterns.
    private static string FilterWords(string? text, string empty)
    {
        var patterns = Deploy.BuildFilters.Patterns(text);
        return patterns.Count == 0 ? empty : string.Join(", ", patterns.Take(3)) + (patterns.Count > 3 ? $" and {patterns.Count - 3} more" : "");
    }

    private static string BuildWords(DockerfileMode mode) => mode switch
    {
        DockerfileMode.Custom => "Custom Dockerfile",
        DockerfileMode.Railpack => "Railpack",
        _ => "Detect automatically",
    };

    // An update policy in the words the app's Settings tab gives it.
    private static string PolicyWords(UpdatePolicy policy) => policy switch
    {
        UpdatePolicy.Notify => "Tell me",
        UpdatePolicy.Auto => "Automatically",
        _ => "When I ask",
    };

    private static string Names(IReadOnlyList<string> keys) => keys.Count == 0 ? "Gitberth's guess" : RecreateRules.Join(keys.Order(StringComparer.Ordinal).ToList());

    private async Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone)
    {
        try
        {
            await _host.ActivityAsync(container, appId, kind, text, tone, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation(ex, "Couldn't write {Container}'s Activity entry", container);
        }
    }

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}

/// <summary>What <see cref="AppSettingsService"/> asks of the rest of Gitberth: one seam, so its dispatch can be tested on its own.</summary>
internal interface IAppSettingsHost
{
    Task<AppView?> ViewAsync(string key, CancellationToken ct);
    Task<AppDefinition> AdoptAsync(string container, CancellationToken ct);
    Task SyncAsync(int appId, CancellationToken ct);
    Task<AppSnapshot?> SnapshotAsync(int appId, CancellationToken ct);
    Task SaveSnapshotAsync(int appId, AppSnapshot snapshot, CancellationToken ct);
    Task<AppOptions> OptionsAsync(string key, CancellationToken ct);
    Task<AppOptions> SaveOptionsAsync(string key, AppOptions options, CancellationToken ct);
    ContainerSettings GitContainer(AppDefinition app);
    GitOptions GitOptions(AppDefinition app);
    AppOptions GitAppOptions(AppDefinition app);
    Task<GitSaved> SaveGitAsync(int appId, SettingsEdit edit, CancellationToken ct);
    Task MarkPendingAsync(int appId, CancellationToken ct);
    /// <summary>A deploy without a build when the app runs; the deploy's ID, or null when none started.</summary>
    Task<int?> ApplyIfRunningAsync(int appId, CancellationToken ct);
    /// <summary>A deploy of the app is queued or running.</summary>
    Task<bool> DeployActiveAsync(int appId, CancellationToken ct);
    Task<IDisposable> LockAppAsync(int appId, CancellationToken ct);
    /// <summary>A deploy can swap the app's container without its domains' visitors noticing (BridgeRules).</summary>
    Task<bool> UnnoticedAsync(AppDefinition app, bool running, CancellationToken ct);
    /// <summary>The tunnel brought in line, when the app has domains and they're on; null when there was nothing to do.</summary>
    Task<SyncReport?> SyncDomainsAsync(int appId, CancellationToken ct);
    Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone, CancellationToken ct);

    /// <summary>
    /// An app on a server: its server's name, and the volumes its container there has now (null when it has none there yet,
    /// or the server can't be read now). Null for an app on this host.
    /// </summary>
    Task<(string Name, IReadOnlyList<Engines.ServerVolume>? Volumes)?> ServerAsync(AppDefinition app, CancellationToken ct) =>
        Task.FromResult<(string, IReadOnlyList<Engines.ServerVolume>?)?>(null);

    /// <summary>
    /// An app on a server: why a variable can't go to its server as it is, by its name and never its value, as a change
    /// that would make its next deploy refuse it says it; null when it can.
    /// </summary>
    string? VariableProblem(AppDefinition app, string name, string value) => null;

    /// <summary>A deploy that pulls an image app's new image when it runs (AppActions.PullIfRunningAsync); null when none started.</summary>
    Task<int?> PullIfRunningAsync(int appId, CancellationToken ct) => Task.FromResult<int?>(null);
}

/// <summary>The seam over Gitberth's services: the catalog (A), the Git apps' records and deploys, domains and Activity.</summary>
internal sealed class AppSettingsHost(AppCatalog catalog, AppService apps, Lazy<AppActions> actions, AppLocks appLocks, DomainService domains, HealthSettings health,
    RestartSchedules restarts, SecretProtector protector, IDbContextFactory<GitberthDb> dbFactory, GitberthOptions options, ActivityLog activity,
    Notifications.NotificationSettings? notify = null, ServerApps? servers = null) : IAppSettingsHost
{
    public async Task<(string Name, IReadOnlyList<Engines.ServerVolume>? Volumes)?> ServerAsync(AppDefinition app, CancellationToken ct)
    {
        if (!app.OnServer) return null;
        var name = apps.ServerName(app.EngineId!);
        if (servers is null) return (name, null);
        try
        {
            return (name, (await servers.CurrentAsync(app, ct))?.Volumes);
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException)
        {
            return (name, null);
        }
    }

    public Task<int?> PullIfRunningAsync(int appId, CancellationToken ct) => actions.Value.PullIfRunningAsync(appId, ct);

    public string? VariableProblem(AppDefinition app, string name, string value) =>
        app.EngineId is { } on ? apps.VariableProblem(on, name, value, fix: "Change it, or its next deploy is refused.") : null;

    public Task<AppView?> ViewAsync(string key, CancellationToken ct) => catalog.GetAsync(key, options.PublicHost ?? "", ct);

    public Task<AppDefinition> AdoptAsync(string container, CancellationToken ct) => catalog.AdoptAsync(container, ct);

    public Task SyncAsync(int appId, CancellationToken ct) => catalog.SyncAsync(appId, ct);

    public Task<AppSnapshot?> SnapshotAsync(int appId, CancellationToken ct) => catalog.SnapshotAsync(appId, ct);

    public Task SaveSnapshotAsync(int appId, AppSnapshot snapshot, CancellationToken ct) => catalog.SaveSnapshotAsync(appId, snapshot, ct);

    public Task<AppOptions> OptionsAsync(string key, CancellationToken ct) => catalog.OptionsAsync(key, ct);

    public Task<AppOptions> SaveOptionsAsync(string key, AppOptions saved, CancellationToken ct) => catalog.SaveOptionsAsync(key, saved, ct);

    public ContainerSettings GitContainer(AppDefinition app) => GitAppSettings.ToContainer(app, protector);

    public GitOptions GitOptions(AppDefinition app) => GitAppSettings.ToGit(app);

    public AppOptions GitAppOptions(AppDefinition app) => GitAppSettings.ToOptions(app, health, restarts) with { Notify = notify?.IsMuted(app.ContainerName) != true };

    public Task<GitSaved> SaveGitAsync(int appId, SettingsEdit edit, CancellationToken ct) => apps.SaveSettingsAsync(appId, edit, ct);

    public Task MarkPendingAsync(int appId, CancellationToken ct) => apps.MarkPendingAsync(appId, ct);

    public Task<int?> ApplyIfRunningAsync(int appId, CancellationToken ct) => actions.Value.ApplyIfRunningAsync(appId, ct);

    public async Task<bool> DeployActiveAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Deployments.AsNoTracking().AnyAsync(d => d.AppId == appId
            && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct);
    }

    public Task<IDisposable> LockAppAsync(int appId, CancellationToken ct) => appLocks.AcquireAsync(appId, ct);

    public async Task<bool> UnnoticedAsync(AppDefinition app, bool running, CancellationToken ct)
    {
        var on = await domains.EnabledAsync(ct) && await domains.TokenSavedAsync(ct);
        var web = PortRules.WebOf(app.Ports);
        var tunnelOnHost = on && (await domains.FindTunnelAsync(ct)).Tunnel?.HostNetwork == true;
        return BridgeRules.WhyNot(new BridgeFacts(on, app.Domains.Count > 0, running, app.Volumes.Count > 0, web is not null, tunnelOnHost,
            web?.Access == PortAccess.Internal)) is null;
    }

    public async Task<SyncReport?> SyncDomainsAsync(int appId, CancellationToken ct)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            if (!await db.Domains.AsNoTracking().AnyAsync(d => d.AppId == appId, ct)) return null;
        return await domains.EnabledAsync(ct) ? await domains.SyncAsync(ct) : null;
    }

    public Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone, CancellationToken ct) =>
        activity.AddAsync(container, appId, kind, text, tone, ct);
}
