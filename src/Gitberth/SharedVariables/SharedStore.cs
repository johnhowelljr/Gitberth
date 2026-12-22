using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.SharedVariables;

/// <summary>What a deploy takes from shared variables: their values, and the names the app's own values took from them.</summary>
/// <param name="LeftToOwn">Shared variables in scope the app sets itself (its own value wins), by name.</param>
public sealed record SharedForDeploy(IReadOnlyList<SharedValue> Values, IReadOnlyList<string> LeftToOwn)
{
    public static readonly SharedForDeploy None = new([], []);
}

/// <summary>
/// Settings › Shared variables as the database has them, and what an app's deploy gets from them (<see cref="SharedEnv"/>).
/// Reads only, besides what a deploy applied (<see cref="AppDefinition.SharedApplied"/>): the changes are
/// <see cref="SharedVariableService"/>'s.
/// </summary>
public sealed class SharedStore(IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector)
{
    /// <summary>Raised after a shared variable, a pick or what an app has applied changes, for open pages.</summary>
    public event Action? Changed;

    internal void RaiseChanged() => Changed?.Invoke();

    // (Its values are encrypted, and read, with the protector it was made with.)

    /// <summary>Every shared variable with the apps that picked it, by name.</summary>
    public async Task<List<SharedVariable>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await db.SharedVariables.AsNoTracking().Include(v => v.Apps).ToListAsync(ct))
            .OrderBy(v => v.Key, StringComparer.Ordinal).ThenBy(v => v.Scope).ToList();
    }

    /// <summary>
    /// What a deploy gets: for production (the app's own id) or for its previews (the parent's id, with
    /// <paramref name="preview"/>), less the names the deploy's own values set (<paramref name="own"/>), which win.
    /// </summary>
    public Task<SharedForDeploy> ForDeployAsync(int appId, bool preview, IReadOnlySet<string> own, CancellationToken ct = default) =>
        ForDeployAsync(appId, Apps.EnvTarget.Of(preview), own, ct);

    /// <summary>What a deploy of <paramref name="target"/> gets: production's, a preview's or an environment's (by the parent's id).</summary>
    public async Task<SharedForDeploy> ForDeployAsync(int appId, Apps.EnvTarget target, IReadOnlySet<string> own, CancellationToken ct = default)
    {
        var rows = await ListAsync(ct);
        if (rows.Count == 0) return SharedForDeploy.None;
        var inScope = SharedEnv.InScope(rows, appId, target);
        var leftToOwn = inScope.Where(v => own.Contains(v.Key)).Select(v => v.Key).Distinct(StringComparer.Ordinal).ToList();
        return new SharedForDeploy(SharedEnv.Wanted(rows, appId, target, own, protector), leftToOwn);
    }

    /// <summary>
    /// What a deployed app's production should get now: the shared variables that reach it, less its own values (for every
    /// deploy or production, not empty) and its databases' variables. As a map (<see cref="SharedEnv.Map"/>), with builds'.
    /// </summary>
    public async Task<Dictionary<string, string>> WantedMapAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = (await db.SharedVariables.AsNoTracking().Include(v => v.Apps).ToListAsync(ct));
        var taken = await TakenAsync(db, app, ct);
        return SharedEnv.Map(SharedEnv.Wanted(rows, app.ParentAppId ?? app.Id, preview: false, taken, protector), builds: true);
    }

    /// <summary>The names a deployed app sets itself for production (not empty), and the ones its databases set.</summary>
    internal async Task<HashSet<string>> TakenAsync(GitberthDb db, AppDefinition app, CancellationToken ct)
    {
        var taken = OwnNames(app);
        foreach (var name in await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == app.Id).Select(d => d.Variable).ToListAsync(ct)) taken.Add(name);
        return taken;
    }

    /// <summary>The names a deployed app's own variables set for production, as its deploy takes them (empty ones aren't set).</summary>
    internal HashSet<string> OwnNames(AppDefinition app) =>
        EnvScopes.ForDeploy(app.EnvVars, preview: false).Where(v => protector.TryUnprotect(v.ProtectedValue).Length > 0).Select(v => v.Key)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>What Gitberth last applied to the app's container, as its row keeps it.</summary>
    public Dictionary<string, string> Applied(AppDefinition app) => SharedEnv.Read(app.SharedApplied, protector);

    /// <summary>Keeps what Gitberth applied to the app's container now.</summary>
    public async Task SaveAppliedAsync(int appId, IReadOnlyDictionary<string, string> applied, CancellationToken ct = default)
    {
        var value = SharedEnv.Write(applied, protector);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Apps.Where(a => a.Id == appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.SharedApplied, value), ct).InPlainWords();
        Changed?.Invoke();
    }

    /// <summary>
    /// A shared value as a deploy's variable row: never saved (its value travels beside it), last in the deploy's order,
    /// marked as the shared variable is.
    /// </summary>
    internal static EnvVar AsEnvVar(SharedValue value) =>
        new() { Id = int.MaxValue - value.Id, Key = value.Key, IsSecret = value.IsSecret, BuildTime = value.BuildTime, Scope = value.Scope, Environment = value.Environment };
}
