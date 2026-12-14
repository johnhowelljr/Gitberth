using Gitberth.Data;
using Gitberth.Engines.Proxmox;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Engines;

/// <summary>
/// The engines Gitberth knows (<see cref="IEngines"/>): the home engine, and one for each row of the Engines table (the
/// Proxmox servers added in Settings › Engines), read at start (<see cref="LoadAsync"/>) and again whenever Settings changes
/// them. An engine whose row didn't change is kept as it is, with what it keeps of its containers; one whose row changed or
/// went is let go. An app is on the server its row names (AppDefinition.EngineId), else on the home engine.
/// </summary>
/// <param name="db">Where the rows are; none in tests of the home engine alone.</param>
/// <param name="protector">What decrypts each server's token.</param>
/// <param name="keys">The keys of Gitberth's agents, which each server's engine reaches its apps' containers with.</param>
public sealed class EngineRegistry(HomeEngine home, IDbContextFactory<GitberthDb>? db = null, SecretProtector? protector = null,
    ILogger<EngineRegistry>? logger = null, IAgentKeys? keys = null) : IEngines, IDisposable
{
    private readonly SemaphoreSlim _loading = new(1, 1);
    private IReadOnlyList<IEngine> _all = [home];
    // Each server's engine, by its ID, with what its row said when it was made.
    private Dictionary<string, (EngineDefinition Row, ProxmoxEngine Engine)> _servers = new(StringComparer.Ordinal);

    /// <summary>How each server's engine reaches it: a stand-in in tests; none (null) for one that trusts its pinned certificate.</summary>
    internal Func<EngineDefinition, HttpMessageHandler?> Handler { get; init; } = _ => null;

    /// <summary>How each server's engine reaches its containers' agents: the tests' own; none (null) for the agents themselves.</summary>
    internal Func<EngineDefinition, Func<string, string, Docker.DockerApi>?> Agents { get; init; } = _ => null;

    public HomeEngine Home => home;

    public IReadOnlyList<IEngine> All => Volatile.Read(ref _all);

    public IEngine? Get(string id) => All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    // An app on a server is never taken for one of this host's, even once the server is gone from Settings.
    public IEngine For(AppDefinition app) =>
        app.EngineId is not { } id ? home
        : Get(id) is { } engine && !ReferenceEquals(engine, home) ? engine
        : throw new EngineMissingException(app);

    public event Action? Changed;

    /// <summary>
    /// Reads the Engines rows and makes an engine for each: the home engine first, then the servers by name. A server whose
    /// token can't be decrypted any more (Gitberth's keys changed) still gets its engine, whose calls say it needs its token
    /// again. One load at a time.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (db is null) return;
        await _loading.WaitAsync(ct);
        try
        {
            List<EngineDefinition> rows;
            await using (var context = await db.CreateDbContextAsync(ct))
                rows = await context.Engines.AsNoTracking().Where(e => e.Kind == EngineKind.ProxmoxLxc).ToListAsync(ct);
            var next = new Dictionary<string, (EngineDefinition Row, ProxmoxEngine Engine)>(StringComparer.Ordinal);
            foreach (var row in rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id, StringComparer.Ordinal))
            {
                if (_servers.TryGetValue(row.Id, out var kept) && Same(kept.Row, row))
                {
                    next[row.Id] = (row, kept.Engine);
                    continue;
                }
                var secret = protector?.TryUnprotect(row.ProtectedTokenSecret) ?? "";
                if (secret.Length == 0)
                    logger?.LogWarning("The API token of {Engine} ({Address}) can't be read any more: give it again in Settings › Engines", row.Name, row.Address);
                next[row.Id] = (row, ProxmoxEngine.Of(row, secret, Handler(row), keys, Agents(row)));
            }
            var gone = _servers.Values.Select(s => s.Engine).Where(e => !next.Values.Any(n => ReferenceEquals(n.Engine, e))).ToList();
            var changed = gone.Count > 0 || next.Count != _servers.Count || next.Keys.Any(id => !_servers.ContainsKey(id));
            _servers = next;
            Volatile.Write(ref _all, [home, .. next.Values.Select(n => (IEngine)n.Engine)]);
            foreach (var engine in gone) engine.Dispose();
            if (changed && Changed is { } handlers)
                foreach (var handler in handlers.GetInvocationList().Cast<Action>())
                {
                    try
                    {
                        handler();
                    }
                    catch (Exception ex)
                    {
                        // The others are still told, and the engines stay read.
                        logger?.LogWarning(ex, "A handler of the engines' changes failed");
                    }
                }
        }
        finally
        {
            _loading.Release();
        }
    }

    // A row that says all the same as the one an engine was made from: the engine stays.
    private static bool Same(EngineDefinition a, EngineDefinition b) =>
        (a.Kind, a.Name, a.Address, a.TokenId, a.ProtectedTokenSecret, a.Fingerprint, a.Node, a.TemplateStorage, a.DiskStorage, a.Bridge, a.VmidFrom, a.VmidTo)
        == (b.Kind, b.Name, b.Address, b.TokenId, b.ProtectedTokenSecret, b.Fingerprint, b.Node, b.TemplateStorage, b.DiskStorage, b.Bridge, b.VmidFrom, b.VmidTo);

    public void Dispose()
    {
        foreach (var (_, engine) in _servers.Values) engine.Dispose();
        _loading.Dispose();
    }
}
