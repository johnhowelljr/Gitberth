using System.Collections.Concurrent;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.SharedVariables;

/// <summary>What Settings › Shared variables saves: a new one (no Id) or an edit, whose value stays as saved when it's null.</summary>
public sealed record SharedEdit(int? Id, string Key, string? Value, bool Secret, bool BuildTime, EnvScope Scope, bool EveryApp);

/// <summary>How one shared variable reaches an app.</summary>
public enum SharedUse
{
    /// <summary>The app gets it.</summary>
    Used,
    /// <summary>The app sets a value of its own with that name, which wins.</summary>
    OwnWins,
    /// <summary>One of the app's databases sets that name (Settings › Databases), which wins.</summary>
    DatabaseWins,
    /// <summary>A shared value of the same name for production wins over this one there; previews get this one.</summary>
    ScopedWins,
    /// <summary>Only previews get it.</summary>
    PreviewsOnly,
}

/// <summary>One shared variable on an app's Environment tab.</summary>
/// <param name="Picked">The app picked it (false for every app's).</param>
public sealed record SharedAppRow(SharedVariable Variable, string Value, bool Secret, bool Picked, SharedUse Use);

/// <summary>An app's shared variables, as its Environment tab shows them.</summary>
/// <param name="AppId">Its row; null for a container Gitberth keeps nothing for yet (picking or applying makes one).</param>
/// <param name="Rows">The ones that reach it: every app's and the ones it picked.</param>
/// <param name="Pickable">The ones it could pick.</param>
/// <param name="Pending">What isn't live in it yet.</param>
/// <param name="CantTake">Why Gitberth can't set them in its container (Compose made it, say); null when it can.</param>
/// <param name="FirstDeploy">A deployed app that hasn't run yet: its first deploy gets them.</param>
/// <param name="InContainer">Any other app's: the names in its container whose value Gitberth put there from a shared variable.</param>
public sealed record SharedForApp(int? AppId, bool Deployed, IReadOnlyList<SharedAppRow> Rows, IReadOnlyList<SharedVariable> Pickable, SharedDiff Pending,
    string? CantTake, bool FirstDeploy, bool Preview)
{
    public static readonly SharedForApp Empty = new(null, false, [], [], SharedDiff.None, null, false, false);

    public IReadOnlySet<string> InContainer { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>A name the app's own value takes from a shared variable that reaches it.</summary>
    public bool OwnWins(string key) => Rows.Any(r => r.Variable.Key == key && r.Use == SharedUse.OwnWins);
}

/// <summary>An app whose shared variables aren't all live, as Settings › Shared variables lists it.</summary>
/// <param name="How">How Apply makes them live: "a deploy without a build", "a new build", "its container is recreated".</param>
/// <param name="CantTake">Why it can't take them; Apply skips it.</param>
public sealed record SharedAppState(int AppId, string Key, string Name, AppSource Source, SharedDiff Diff, string How, string? CantTake);

/// <summary>What applying did: a deploy queued, a recreate started, nothing to do, or why not.</summary>
public sealed record SharedApplied(bool Ok, string Message, int? DeploymentId = null, PortChangeJob? Job = null);

/// <summary>
/// Settings › Shared variables: one name and value many apps use, for every app or the apps that pick it on their
/// Environment tab, by scope as an app's own variables are. Saving one marks the deployed apps it changes as not live yet
/// (the app's page offers Apply now or a new build) and lists every app it changes; Apply makes it live there: a deploy
/// (without a build, unless a build-time value changed) for a Git, upload or Compose app, the change engine's recreate for
/// any other, with its checks and rollback. An app's own variable of the same name wins. Values are encrypted and never
/// written to the audit log.
/// </summary>
/// <param name="actions">A deployed app's deploys.</param>
/// <param name="settings">Any other app's environment, through its settings (the change engine).</param>
/// <param name="catalog">Adopts a container Gitberth keeps nothing for yet, so its picks and what it applied have a row.</param>
/// <param name="changer">A recreate of the container under way is waited for, as a database's change waits.</param>
public sealed class SharedVariableService(
    IDbContextFactory<GitberthDb> dbFactory,
    SecretProtector protector,
    SharedStore store,
    ILogger<SharedVariableService> logger,
    Lazy<AppActions>? actions = null,
    Lazy<AppSettingsService>? settings = null,
    AppCatalog? catalog = null,
    Lazy<PortChanger>? changer = null,
    ContainerLocks? locks = null,
    Audit.AuditLog? audit = null)
{
    /// <summary>At most this many shared variables.</summary>
    public const int MaxVariables = 500;

    /// <summary>How long applying waits for the change engine's change of the container under way.</summary>
    internal TimeSpan ChangeWait { get; init; } = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>The store's own: every shared variable, by name.</summary>
    public Task<List<SharedVariable>> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);

    /// <summary>A shared variable's value (for Show and Copy).</summary>
    public string ValueOf(SharedVariable v) => protector.TryUnprotect(v.ProtectedValue);

    // ---- Saving ----

    /// <summary>
    /// Adds a shared variable, or changes one (its value stays as saved when the edit's is null). Throws with why when it
    /// can't be saved. Deployed apps it changes are marked not live yet. Returns the saved row.
    /// </summary>
    public async Task<SharedVariable> SaveAsync(SharedEdit edit, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        var key = edit.Key.Trim();
        if (SharedEnv.Problem(key, edit.Value, edit.Secret, isNew: edit.Id is null) is { } problem) throw new ArgumentException(problem);
        SharedVariable row;
        List<Audit.AuditChange> changes;
        bool isNew;
        await _saveGate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            isNew = edit.Id is null;
            if (edit.Id is int id)
                row = await db.SharedVariables.FirstOrDefaultAsync(v => v.Id == id, ct) ?? throw new InvalidOperationException("That shared variable isn't there any more.");
            else
            {
                if (await db.SharedVariables.CountAsync(ct) >= MaxVariables) throw new ArgumentException($"Gitberth keeps at most {MaxVariables} shared variables.");
                row = new SharedVariable();
                db.SharedVariables.Add(row);
            }
            var id0 = row.Id;
            if (await db.SharedVariables.AnyAsync(v => v.Key == key && v.Scope == edit.Scope && v.Id != id0, ct))
                throw new ArgumentException($"There's a shared {EnvScopes.Named(key, edit.Scope)} already: edit that one.");
            var value = edit.Value ?? protector.TryUnprotect(row.ProtectedValue);
            var railpack = EnvRules.IsRailpackKey(key);
            var secret = !railpack && (edit.Secret || Masking.IsSecret(key, value));
            changes = isNew
                ? [new("Name", null, key), new("Scope", null, SharedText.Scope(edit.Scope)), new("Used by", null, edit.EveryApp ? "every app" : "the apps that pick it"),
                   .. secret ? new[] { new Audit.AuditChange("Secret", null, "yes") } : [], .. edit.BuildTime || railpack ? new[] { new Audit.AuditChange("Build time", null, "yes") } : []]
                : Changes(row, key, edit, secret, railpack, edit.Value is { } v && v != protector.TryUnprotect(row.ProtectedValue));
            row.Key = key;
            row.Scope = edit.Scope;
            row.IsSecret = secret;
            row.BuildTime = edit.BuildTime || railpack;
            row.EveryApp = edit.EveryApp;
            if (edit.Value is { } newValue) row.ProtectedValue = protector.Protect(newValue);
            row.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _saveGate.Release();
        }
        // Its name and how it's used only: a value is never written to the audit log, a secret one or not.
        if (isNew || changes.Count > 0)
            audit?.Record(new Audit.AuditEntry(isNew ? "settings.shared-variables.added" : "settings.shared-variables.changed",
                isNew ? $"Added the shared variable {EnvScopes.Named(row.Key, row.Scope)}." : $"Changed the shared variable {EnvScopes.Named(row.Key, row.Scope)}.")
            {
                Target = row.Key,
                Changes = changes,
            });
        await MarkPendingAsync(null, CancellationToken.None);
        store.RaiseChanged();
        return row;
    }

    // What an edit changed, for the audit log: the value only as "changed", never itself.
    private static List<Audit.AuditChange> Changes(SharedVariable row, string key, SharedEdit edit, bool secret, bool railpack, bool valueChanged)
    {
        var list = new List<Audit.AuditChange>();
        if (row.Key != key) list.Add(new("Name", row.Key, key));
        if (row.Scope != edit.Scope) list.Add(new("Scope", SharedText.Scope(row.Scope), SharedText.Scope(edit.Scope)));
        if (valueChanged) list.Add(new("Value", null, "changed"));
        if (row.IsSecret != secret) list.Add(new("Secret", row.IsSecret ? "yes" : "no", secret ? "yes" : "no"));
        var build = edit.BuildTime || railpack;
        if (row.BuildTime != build) list.Add(new("Build time", row.BuildTime ? "yes" : "no", build ? "yes" : "no"));
        if (row.EveryApp != edit.EveryApp) list.Add(new("Used by", row.EveryApp ? "every app" : "the apps that pick it", edit.EveryApp ? "every app" : "the apps that pick it"));
        return list;
    }

    /// <summary>Takes a shared variable away: no app gets it from its next deploy (or Apply) on. False when it was gone already.</summary>
    public async Task<bool> RemoveAsync(int id, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        SharedVariable? gone;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            gone = await db.SharedVariables.Include(v => v.Apps).FirstOrDefaultAsync(v => v.Id == id, ct);
            if (gone is null) return false;
            db.SharedVariables.Remove(gone);
            await db.SaveChangesAsync(ct);
        }
        audit?.Record(new Audit.AuditEntry("settings.shared-variables.removed", $"Removed the shared variable {EnvScopes.Named(gone.Key, gone.Scope)}.")
        {
            Target = gone.Key,
            Changes = [new("Used by", gone.EveryApp ? "every app" : $"{gone.Apps.Count} app{(gone.Apps.Count == 1 ? "" : "s")}", null)],
        });
        await MarkPendingAsync(null, CancellationToken.None);
        store.RaiseChanged();
        return true;
    }

    /// <summary>
    /// The app picks a shared variable on its Environment tab, or lets it go (a container Gitberth keeps nothing for gets a
    /// row first). A deployed app is marked not live yet; any other app's Apply puts it in its container.
    /// </summary>
    public async Task PickAsync(string key, int variableId, bool pick, CancellationToken ct = default)
    {
        var app = await RowAsync(key, ct);
        if (app is null && catalog is not null) app = await catalog.AdoptAsync(key, ct);
        if (app is null) throw new InvalidOperationException($"There's no app called {key}.");
        if (app.IsPreview) throw new InvalidOperationException("A preview gets its parent's shared variables: pick them on the parent's Environment tab.");
        SharedVariable variable;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            variable = await db.SharedVariables.Include(v => v.Apps).FirstOrDefaultAsync(v => v.Id == variableId, ct)
                ?? throw new InvalidOperationException("That shared variable isn't there any more.");
            if (variable.EveryApp) throw new InvalidOperationException($"Every app gets {variable.Key} already.");
            var has = variable.Apps.Any(a => a.AppId == app.Id);
            if (has == pick) return;
            if (pick) db.SharedVariableApps.Add(new SharedVariableApp { SharedVariableId = variable.Id, AppId = app.Id });
            else db.SharedVariableApps.RemoveRange(variable.Apps.Where(a => a.AppId == app.Id));
            await db.SaveChangesAsync(ct);
        }
        audit?.Record(new Audit.AuditEntry(pick ? "app.shared-variables.picked" : "app.shared-variables.unpicked",
            pick ? $"{app.Name} uses the shared variable {EnvScopes.Named(variable.Key, variable.Scope)} now." : $"{app.Name} doesn't use the shared variable {EnvScopes.Named(variable.Key, variable.Scope)} any more.")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName, Target = variable.Key,
            Changes = [new("Shared variable", pick ? null : variable.Key, pick ? variable.Key : null)],
        });
        await MarkPendingAsync(app.Id, CancellationToken.None);
        store.RaiseChanged();
    }

    /// <summary>
    /// Deployed apps (with a version running) whose shared variables changed are marked as not live yet, as a saved change
    /// of their own variables is; a change of a build-time one needs a new build. Never cleared here: a deploy does that.
    /// </summary>
    private async Task MarkPendingAsync(int? onlyApp, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var rows = await db.SharedVariables.AsNoTracking().Include(v => v.Apps).ToListAsync(ct);
            var apps = await db.Apps.AsNoTracking().Include(a => a.EnvVars)
                .Where(a => a.ParentAppId == null && a.CurrentImage != null && (onlyApp == null || a.Id == onlyApp)).ToListAsync(ct);
            foreach (var app in apps.Where(a => a.Deployed))
            {
                var diff = SharedEnv.Diff(SharedEnv.Map(SharedEnv.Wanted(rows, app.Id, preview: false, await store.TakenAsync(db, app, ct), protector), builds: true), store.Applied(app));
                if (!diff.Any) continue;
                await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.ConfigChangePending, a => a.ConfigChangePending || diff.Runtime)
                    .SetProperty(a => a.RebuildPending, a => a.RebuildPending || diff.NeedsBuild)
                    .SetProperty(a => a.UpdatedAt, DateTime.UtcNow), ct).InPlainWords();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't mark the apps whose shared variables changed");
        }
    }

    // ---- Reading, for an app and for Settings ----

    /// <summary>
    /// An app's shared variables, as its Environment tab shows them: the ones that reach it (and how), the ones it could
    /// pick, and what isn't live yet. A deployed app is read from its row; any other from its container's environment
    /// (<paramref name="container"/>, as its settings loaded it), where a value Gitberth didn't put there is the app's own.
    /// </summary>
    /// <param name="access">What Gitberth may change of any other app's container: whether it can take them at all.</param>
    public async Task<SharedForApp> ForAppAsync(AppSummary app, AppDefinition? row, IReadOnlyList<EnvSetting>? container, EditAccess? access, CancellationToken ct = default)
    {
        var rows = await store.ListAsync(ct);
        if (row is { IsPreview: true })
            return SharedForApp.Empty with { AppId = row.Id, Deployed = true, Preview = true, Rows = Describe(rows, row.ParentAppId, new HashSet<string>(), new HashSet<string>(), protector) };
        var appId = row?.Id;
        var dbNames = appId is int id ? await DatabaseNamesAsync(id, ct) : new HashSet<string>(StringComparer.Ordinal);
        var pickable = rows.Where(v => !v.EveryApp && !(appId is int a && v.Apps.Any(p => p.AppId == a))).ToList();
        if (row is { Deployed: true })
        {
            var own = store.OwnNames(row);
            var taken = new HashSet<string>(own.Concat(dbNames), StringComparer.Ordinal);
            var wanted = SharedEnv.Map(SharedEnv.Wanted(rows, row.Id, preview: false, taken, protector), builds: true);
            var pending = row.CurrentImage is null ? SharedDiff.None : SharedEnv.Diff(wanted, store.Applied(row));
            return new SharedForApp(row.Id, true, Describe(rows, row.Id, own, dbNames, protector), pickable, pending, null, row.CurrentImage is null, false);
        }
        var containerOwn = OwnOf(container);
        var applied = row is null ? new Dictionary<string, string>(StringComparer.Ordinal) : store.Applied(row);
        var ownThere = SharedEnv.OwnInContainer(SharedEnv.InScope(rows, appId, preview: false), containerOwn, applied, protector);
        var takenThere = new HashSet<string>(ownThere.Concat(dbNames), StringComparer.Ordinal);
        var wantedThere = SharedEnv.Map(SharedEnv.Wanted(rows, appId, preview: false, takenThere, protector), builds: false);
        var cant = CantTake(app, access);
        var there = SharedEnv.InContainer(wantedThere, applied, containerOwn);
        var diff = cant is not null || container is null ? SharedDiff.None : SharedEnv.Diff(wantedThere, there);
        return new SharedForApp(appId, false, Describe(rows, appId, ownThere, dbNames, protector), pickable, diff, cant, false, false)
        {
            InContainer = there.Keys.ToHashSet(StringComparer.Ordinal),
        };
    }

    // The shared variables that reach the app, each with how it does.
    private static List<SharedAppRow> Describe(List<SharedVariable> rows, int? appId, IReadOnlySet<string> own, IReadOnlySet<string> databases, SecretProtector protector)
    {
        var reaching = rows.Where(v => SharedEnv.Reaches(v, appId)).ToList();
        return reaching.Select(v =>
        {
            var value = protector.TryUnprotect(v.ProtectedValue);
            var use = v.Scope == EnvScope.Preview ? SharedUse.PreviewsOnly
                : own.Contains(v.Key) ? SharedUse.OwnWins
                : databases.Contains(v.Key) ? SharedUse.DatabaseWins
                : v.Scope == EnvScope.All && reaching.Any(o => o.Key == v.Key && o.Scope == EnvScope.Production) ? SharedUse.ScopedWins
                : SharedUse.Used;
            return new SharedAppRow(v, value, v.IsSecret || Masking.IsSecret(v.Key, value), !v.EveryApp, use);
        }).ToList();
    }

    // A container's own variables (not its image's untouched ones), by name.
    private static Dictionary<string, string> OwnOf(IReadOnlyList<EnvSetting>? env)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in env ?? []) if (!e.FromImage) map[e.Key] = e.Value;
        return map;
    }

    /// <summary>
    /// Why Gitberth can't ever put shared variables in an app's container, or null when it can. A refusal that passes (a
    /// change of the container under way) isn't one: Apply says it when it happens.
    /// </summary>
    internal static string? CantTake(AppSummary app, EditAccess? access)
    {
        if (app.Role is ContainerRole.Self) return "It's Gitberth itself: its environment is its Compose file's.";
        if (app.Role is ContainerRole.Tunnel or ContainerRole.Helper) return "Gitberth runs it for itself: it takes no shared variables.";
        if (access is null) return null;
        if (access.Compose is { } compose) return $"Compose made its container (project {compose.Project}), and would undo a change Gitberth made: put them in its Compose file instead.";
        if (access.ReadOnly.Contains(SettingField.Env)) return access.Recreate ?? "Gitberth doesn't change its environment.";
        return null;
    }

    private async Task<HashSet<string>> DatabaseNamesAsync(int appId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == appId).Select(d => d.Variable).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Every app (previews left out: they follow their parent) whose shared variables aren't all live, with what changed
    /// and how Apply makes it live; and each that can't take them, with why. A deployed app that never ran isn't listed:
    /// its first deploy gets them.
    /// </summary>
    public async Task<IReadOnlyList<SharedAppState>> StatesAsync(CancellationToken ct = default)
    {
        var rows = await store.ListAsync(ct);
        List<AppDefinition> apps;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            apps = await db.Apps.AsNoTracking().Include(a => a.EnvVars).Where(a => a.ParentAppId == null).ToListAsync(ct);
        var states = new List<SharedAppState>();
        foreach (var app in apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Nothing reaches it and Gitberth put nothing there: nothing to say.
            if (!rows.Any(v => SharedEnv.Reaches(v, app.Id)) && app.SharedApplied is null) continue;
            if (app.Deployed)
            {
                if (app.CurrentImage is null) continue;
                var shared = await ForAppAsync(Summary(app), app, null, null, ct);
                if (shared.Pending.Any)
                    states.Add(new SharedAppState(app.Id, app.ContainerName, app.Name, app.Source, shared.Pending,
                        shared.Pending.NeedsBuild ? "a new build" : "a deploy without a build", null));
                continue;
            }
            if (settings is null) continue;
            SettingsView? view;
            try
            {
                view = await settings.Value.LoadAsync(app.ContainerName, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Couldn't read {Container}'s environment for its shared variables", app.ContainerName);
                continue;
            }
            // Gitberth itself, the tunnel and Gitberth's helpers are never apps that take them: not listed at all.
            if (view is null || view.ContainerId is null || view.App.Role is ContainerRole.Self or ContainerRole.Tunnel or ContainerRole.Helper) continue;
            var forApp = await ForAppAsync(view.App, app, view.Container.Env, view.Access, ct);
            if (forApp.CantTake is { } why && forApp.Rows.Any(r => r.Use == SharedUse.Used))
                states.Add(new SharedAppState(app.Id, app.ContainerName, app.Name, app.Source, SharedDiff.None, "", why));
            else if (forApp.Pending.Any)
                states.Add(new SharedAppState(app.Id, app.ContainerName, app.Name, app.Source, forApp.Pending, "its container is recreated", null));
        }
        return states;
    }

    // A deployed app's summary as ForAppAsync needs it: only its role and title count there.
    private static AppSummary Summary(AppDefinition app) => new(app.ContainerName, app.Id, app.Name, app.ContainerName, app.Source, ContainerRole.App,
        ImageOrigin.Built, app.CurrentImage ?? "", null, AppState.Running, "", null, [], null, null, null, false, false, null);

    // ---- Applying ----

    /// <summary>
    /// Makes the app's shared variables live: a deploy without a build (a new build when a build-time value changed) for a
    /// Git, upload or Compose app that runs; a recreate through the change engine for any other app, with its checks. What
    /// happened, in a sentence.
    /// </summary>
    public async Task<SharedApplied> ApplyAsync(string key, CancellationToken ct = default)
    {
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var row = await RowAsync(key, ct);
            if (row is { IsPreview: true }) return new SharedApplied(false, "A preview takes its parent's shared variables with its next deploy.");
            if (row is { Deployed: true }) return await ApplyDeployedAsync(row, ct);
            return await ApplyContainerAsync(key, row, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't apply the shared variables to {Key}", key);
            return new SharedApplied(false, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Applies them to every app Settings lists as not live yet (each that can take them), one after the other.</summary>
    public async Task<IReadOnlyList<(SharedAppState App, SharedApplied Done)>> ApplyAllAsync(CancellationToken ct = default)
    {
        var done = new List<(SharedAppState, SharedApplied)>();
        foreach (var state in (await StatesAsync(ct)).Where(s => s.CantTake is null && s.Diff.Any))
            done.Add((state, await ApplyAsync(state.Key, ct)));
        return done;
    }

    private async Task<SharedApplied> ApplyDeployedAsync(AppDefinition row, CancellationToken ct)
    {
        if (row.CurrentImage is null) return new SharedApplied(true, $"{row.Name} hasn't run yet: its first deploy gets them.");
        if (actions is null) return new SharedApplied(false, $"Gitberth can't deploy {row.Name} from here.");
        AppDefinition app;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).FirstAsync(a => a.Id == row.Id, ct);
        var diff = SharedEnv.Diff(await store.WantedMapAsync(app.Id, ct), store.Applied(app));
        if (!diff.Any) return new SharedApplied(true, $"{app.Name} has them already.");
        Audited(app, diff);
        if (diff.NeedsBuild)
        {
            var built = await actions.Value.DeployAsync(app.Id, Data.DeployTrigger.Manual, ct);
            return new SharedApplied(true, $"{app.Name} is built and deployed again (deploy #{built.ToString(System.Globalization.CultureInfo.InvariantCulture)}): its build gets the build-time ones.", built);
        }
        var deployment = await actions.Value.ApplyIfRunningAsync(app.Id, ct);
        if (deployment is int id) return new SharedApplied(true, $"A deploy without a build (#{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}) gives {app.Name} the new values.", id);
        // Not running: its next start makes its container again, with them.
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ConfigChangePending, true), CancellationToken.None).InPlainWords();
        return new SharedApplied(true, $"{app.Name} isn't running: it gets them when it starts again.");
    }

    private async Task<SharedApplied> ApplyContainerAsync(string key, AppDefinition? row, CancellationToken ct)
    {
        if (settings is null) return new SharedApplied(false, $"Gitberth can't change {key}'s environment from here.");
        await WaitForChangeAsync(row?.ContainerName ?? key, ct);
        var view = await settings.Value.LoadAsync(key, ct);
        if (view is null) return new SharedApplied(false, $"There's no app called {key}.");
        if (view.ContainerId is null) return new SharedApplied(false, $"{view.App.Title} has no container yet: Gitberth sets them when it's created again from its page.");
        var shared = await ForAppAsync(view.App, row, view.Container.Env, view.Access, ct);
        if (shared.CantTake is { } why) return new SharedApplied(false, why);
        if (!shared.Pending.Any) return new SharedApplied(true, $"{view.App.Title} has them already.");
        if (BeforeSecondRead is { } between) await between();
        // The new values, what's taken out (the image's own value of that name comes back), the rest as it is.
        var rows = await store.ListAsync(ct);
        var applied = row is null ? new Dictionary<string, string>(StringComparer.Ordinal) : store.Applied(row);
        var containerOwn = OwnOf(view.Container.Env);
        var own = SharedEnv.OwnInContainer(SharedEnv.InScope(rows, row?.Id, preview: false), containerOwn, applied, protector);
        var databases = row is null ? new HashSet<string>(StringComparer.Ordinal) : await DatabaseNamesAsync(row.Id, ct);
        var values = SharedEnv.Wanted(rows, row?.Id, preview: false, new HashSet<string>(own.Concat(databases), StringComparer.Ordinal), protector);
        var env = view.Container.Env.ToList();
        foreach (var name in shared.Pending.Added.Concat(shared.Pending.Changed))
        {
            if (values.FirstOrDefault(v => v.Key == name) is not { } value) continue;
            env.RemoveAll(e => e.Key == name);
            env.Add(new EnvSetting(name, value.Value, FromImage: false, Secret: value.IsSecret));
        }
        foreach (var name in shared.Pending.Removed)
        {
            var image = view.Container.Env.FirstOrDefault(e => e.Key == name && e.FromImage);
            env.RemoveAll(e => e.Key == name);
            if (image is not null) env.Add(image);
        }
        var secretKeys = view.Options.SecretKeys.Concat(values.Where(v => v.IsSecret).Select(v => v.Key)).Distinct(StringComparer.Ordinal).ToList();
        var edit = new SettingsEdit(view.ContainerId, view.Container, view.Container with { Env = env }, view.Options, view.Options with { SecretKeys = secretKeys });
        var plan = await settings.Value.PlanAsync(key, edit, ct);
        var wanted = SharedEnv.Map(values, builds: false);
        if (plan.Blocked is { } blocked) return new SharedApplied(false, blocked);
        if (plan.Problems.Count > 0) return new SharedApplied(false, plan.Problems[0].Message);
        if (plan.ComposeSnippet is not null) return new SharedApplied(false, "Compose manages its container: put them in its Compose file instead.");
        var appId = row?.Id;
        if (plan.Lines.Count == 0)
        {
            appId ??= catalog is null ? null : (await catalog.AdoptAsync(key, ct)).Id;
            if (appId is int quiet) await store.SaveAppliedAsync(quiet, wanted, ct);
            return new SharedApplied(true, $"{view.App.Title} has them already.");
        }
        Audited(row, view.App, shared.Pending);
        var outcome = await settings.Value.ApplyAsync(plan, ApplyTiming.Now, ct);
        if (!outcome.Ok) return new SharedApplied(false, outcome.Message);
        // Applying adopted a container that had no row: what it applied is kept on that row.
        appId ??= catalog is null ? null : (await catalog.AdoptAsync(key, CancellationToken.None)).Id;
        if (appId is not int kept) return new SharedApplied(true, outcome.Message, Job: outcome.Job);
        if (outcome.Job is { } job)
        {
            _ = KeepWhenDoneAsync(job, kept, wanted);
            return new SharedApplied(true, $"{view.App.Title} is recreated with the new values.", Job: job);
        }
        await store.SaveAppliedAsync(kept, wanted, CancellationToken.None);
        return new SharedApplied(true, outcome.Message);
    }

    // What a recreate applied is kept once it worked; one that was rolled back leaves what was applied before.
    internal async Task KeepWhenDoneAsync(PortChangeJob job, int appId, IReadOnlyDictionary<string, string> wanted)
    {
        try
        {
            var result = await job.Completion;
            if (result.Ok) await store.SaveAppliedAsync(appId, wanted, CancellationToken.None);
            else logger.LogInformation("Applying shared variables to app {AppId} didn't finish: {Message}", appId, result.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't keep what was applied to app {AppId}", appId);
        }
    }

    private void Audited(AppDefinition app, SharedDiff diff) =>
        audit?.Record(new Audit.AuditEntry("app.shared-variables.applied", $"Applied the shared variables to {app.Name}: {SharedText.Changes(diff)}.")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName, Target = "shared variables",
            Changes = ChangesOf(diff),
        });

    private void Audited(AppDefinition? row, AppSummary app, SharedDiff diff) =>
        audit?.Record(new Audit.AuditEntry("app.shared-variables.applied", $"Applied the shared variables to {app.Title}: {SharedText.Changes(diff)}.")
        {
            AppId = row?.Id ?? app.AppId, AppName = app.Title, Container = app.Container, Target = "shared variables",
            Changes = ChangesOf(diff),
        });

    // Names only, never values.
    private static List<Audit.AuditChange> ChangesOf(SharedDiff diff) =>
    [
        .. diff.Added.Select(n => new Audit.AuditChange(n, null, "set")),
        .. diff.Changed.Select(n => new Audit.AuditChange(n, "old value", "new value")),
        .. diff.Removed.Select(n => new Audit.AuditChange(n, "set", null)),
    ];

    /// <summary>A change the engine is making to the container now ends first (<see cref="ChangeWait"/> at most).</summary>
    private async Task WaitForChangeAsync(string container, CancellationToken ct)
    {
        var until = DateTime.UtcNow + ChangeWait;
        while (DateTime.UtcNow < until)
        {
            if (changer?.Value.JobFor(container) is { Completion.IsCompleted: false } job)
            {
                try
                {
                    await job.Completion.WaitAsync(until - DateTime.UtcNow, ct);
                }
                catch (TimeoutException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // However it ended, it's over.
                }
                continue;
            }
            if (locks?.IsHeld(container) != true) return;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    // The app's row by its key (its container's name), as the app's page has it.
    private async Task<AppDefinition?> RowAsync(string key, CancellationToken ct)
    {
        var slug = key.StartsWith("gb-", StringComparison.Ordinal) ? key["gb-".Length..] : null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Apps.AsNoTracking().Include(a => a.EnvVars)
            .FirstOrDefaultAsync(a => a.Container == key || (a.Container == null && slug != null && a.Slug == slug), ct);
    }

    /// <summary>
    /// Run between Apply's two reads of the shared variables (what's pending, then the values it sets), in tests: a change
    /// someone saves in between, which leaves the second read with nothing to change in the container.
    /// </summary>
    internal Func<Task>? BeforeSecondRead { get; init; }
}
