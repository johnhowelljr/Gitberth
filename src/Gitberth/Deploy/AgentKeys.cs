using Gitberth.Data;
using Gitberth.Engines;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// The keys of Gitberth's agents in its apps' containers on servers (<see cref="IAgentKeys"/>), from the database: an app's
/// own key (its ProtectedAgentKey, decrypted) for a container whose labels carry this install's ID and the app's ID, while
/// the app runs on that very server. Each app's is kept for <see cref="Keep"/> once read, and read again sooner when an
/// agent refused it; this install's ID is kept once it's there. The database's failure is no key, never an error: the
/// container then has nothing of its agent's for now.
/// </summary>
public sealed class AgentKeys(IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector, TimeProvider? clock = null) : IAgentKeys
{
    /// <summary>How long what's read of an app (its server and its key) is used before it's read again.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromMinutes(5);

    /// <summary>How long "no install ID yet" stands before it's looked for again: the first deploy to a server makes one.</summary>
    internal static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    // This install's ID once read; until there's one, when it was last looked for.
    private string? _install;
    private DateTime _lookedAt;
    // Each app's server and key as last read, and when.
    private readonly Dictionary<int, (string? EngineId, string? Key, DateTime ReadAt)> _apps = [];

    // The apps on their way to a server (a move), by app: the server's ID.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _moving = new();

    public IDisposable Moving(int appId, string engineId)
    {
        _moving[appId] = engineId;
        lock (_gate) _apps.Remove(appId);
        return new Done(() =>
        {
            _moving.TryRemove(new KeyValuePair<int, string>(appId, engineId));
            lock (_gate) _apps.Remove(appId);
        });
    }

    private sealed class Done(Action done) : IDisposable
    {
        public void Dispose() => done();
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async Task<string?> InstallIdAsync(CancellationToken ct = default)
    {
        lock (_gate)
            if (_install is not null || (_lookedAt != default && Now - _lookedAt < LookAgain)) return _install;
        string? value;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            value = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKeys.InstallId).Select(s => s.Value).FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        var install = Guid.TryParse(value, out var id) ? id.ToString("D") : null;
        lock (_gate)
        {
            _install ??= install;
            _lookedAt = Now;
            return _install;
        }
    }

    public async Task<string?> KeyAsync(string engineId, IReadOnlyDictionary<string, string> labels, bool fresh = false, CancellationToken ct = default)
    {
        if (ServerNames.AppOf(labels, await InstallIdAsync(ct)) is not int appId) return null;
        (string? EngineId, string? Key, DateTime ReadAt) kept;
        lock (_gate) kept = _apps.GetValueOrDefault(appId);
        // An app on its way there: its key is made by the move's deploy, so it's read each time until the move ends.
        var moving = _moving.TryGetValue(appId, out var movingTo) && movingTo == engineId;
        if (fresh || moving || kept.ReadAt == default || Now - kept.ReadAt > Keep)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var row = await db.Apps.AsNoTracking().Where(a => a.Id == appId).Select(a => new { a.EngineId, a.ProtectedAgentKey }).FirstOrDefaultAsync(ct);
                kept = (row?.EngineId, row?.ProtectedAgentKey is { Length: > 0 } sealedKey ? protector.TryUnprotect(sealedKey) : null, Now);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
            lock (_gate) _apps[appId] = kept;
        }
        return (kept.EngineId == engineId || moving) && kept.Key is { Length: > 0 } key ? key : null;
    }
}
