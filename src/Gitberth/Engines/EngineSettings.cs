using System.Globalization;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Engines;

/// <summary>A server as Settings › Engines lists it; never its token's secret.</summary>
/// <param name="Address">host:port.</param>
public sealed record EngineInfo(string Id, EngineKind Kind, string Name, string Address, string TokenId, string Fingerprint, string Node,
    string TemplateStorage, string DiskStorage, string Bridge, int VmidFrom, int VmidTo, DateTime CreatedAt)
{
    /// <summary>Its token's secret can't be read any more (Gitberth's keys changed): it needs to be given again.</summary>
    public bool NeedsToken { get; init; }
}

/// <summary>The first step of adding a server: the certificate its address shows, for its owner to confirm.</summary>
/// <param name="Address">The address as it's kept (host:port); null when it isn't one.</param>
public sealed record EngineCertificate(bool Ok, string Message, string? Address, ProxmoxCertificate? Certificate);

/// <summary>The second step: the token checked, with the server's version and what each node offers to pick from.</summary>
public sealed record EngineCheck(bool Ok, string Message, string? Version, IReadOnlyList<EngineNodeChoice> Nodes);

/// <summary>A node to pick, with its storages for templates and for disks, and its bridges.</summary>
public sealed record EngineNodeChoice(string Name, bool Online, int Cpus, long MemoryBytes, IReadOnlyList<string> TemplateStorages,
    IReadOnlyList<string> DiskStorages, IReadOnlyList<string> Bridges);

/// <summary>
/// A server as the owner gives it, to check or save: a new one without an <paramref name="Id"/>. An empty
/// <paramref name="TokenSecret"/> keeps a saved server's.
/// </summary>
public sealed record EngineInput(string? Id, string Name, string Address, string TokenId, string TokenSecret, string Fingerprint, string Node = "",
    string TemplateStorage = "", string DiskStorage = "", string Bridge = "", int VmidFrom = 9000, int VmidTo = 9099);

/// <summary>What saving a server did; its ID once it's saved.</summary>
public sealed record EngineSaved(bool Ok, string Message, string? Id);

/// <summary>What testing a saved server found: its version and how many containers it has, or why it couldn't.</summary>
public sealed record EngineTested(bool Ok, string Message, string? Version, int? Containers);

/// <summary>
/// Settings › Engines' Proxmox servers: added in two steps (the certificate's fingerprint read for the owner to confirm,
/// then the API token checked against the pinned certificate, with the nodes, storages and bridges to pick from), saved,
/// tested and removed. Every save checks the server first, and stores the token's secret encrypted (SecretProtector); the
/// engines are read again after each change. Each change goes in the audit log, and the secret never does.
/// </summary>
public sealed class EngineSettings(IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector, EngineRegistry registry, AuditLog? audit = null)
{
    /// <summary>The lowest container number Proxmox takes.</summary>
    public const int LowestVmid = 100;

    /// <summary>The highest container number Proxmox takes.</summary>
    public const int HighestVmid = 999_999_999;

    /// <summary>How the checks reach a server with that pinned fingerprint: a stand-in in tests; none (null) for one that trusts it alone.</summary>
    internal Func<string, HttpMessageHandler?> Handler { get; init; } = _ => null;

    /// <summary>How a server's certificate is read: over TLS, without trusting it; a stand-in in tests.</summary>
    internal Func<string, CancellationToken, Task<ProxmoxCertificate>> ReadCertificate { get; init; } =
        (address, ct) => ProxmoxApi.ReadCertificateAsync(address, ct: ct);

    /// <summary>Every server, by name.</summary>
    public async Task<IReadOnlyList<EngineInfo>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Engines.AsNoTracking().ToListAsync(ct);
        return [.. rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r =>
            new EngineInfo(r.Id, r.Kind, r.Name, r.Address, r.TokenId, r.Fingerprint, r.Node, r.TemplateStorage, r.DiskStorage, r.Bridge, r.VmidFrom, r.VmidTo, r.CreatedAt)
            {
                NeedsToken = protector.TryUnprotect(r.ProtectedTokenSecret).Length == 0,
            })];
    }

    /// <summary>
    /// Adding a server, step one: the certificate <paramref name="address"/> shows (its SHA-256 fingerprint, subject, issuer
    /// and expiry), read without trusting it, for the owner to compare with Proxmox's own (Certificates, on the node).
    /// </summary>
    public async Task<EngineCertificate> ReadCertificateAsync(string address, CancellationToken ct = default)
    {
        if (ProxmoxApi.NormalizeAddress(address) is not { } normal)
            return new EngineCertificate(false, "Give the server's address, such as proxmox.lan or proxmox.lan:8443.", null, null);
        try
        {
            var certificate = await ReadCertificate(normal, ct);
            return new EngineCertificate(true, $"{normal} shows a certificate with this fingerprint. Check it's the one Proxmox shows under the node's Certificates before going on.",
                normal, certificate);
        }
        catch (EngineException ex)
        {
            return new EngineCertificate(false, ex.Message, normal, null);
        }
    }

    /// <summary>
    /// Adding (or changing) a server, step two: its API token checked against the pinned certificate, with the server's
    /// version and, for each node, the storages that hold templates and disks and the bridges, to pick from. Nothing is
    /// saved. A saved server's own token is used when the input gives no secret.
    /// </summary>
    public async Task<EngineCheck> CheckAsync(EngineInput input, CancellationToken ct = default)
    {
        var (problem, address, fingerprint, secret) = await SignInAsync(input, ct);
        if (problem is not null) return new EngineCheck(false, problem, null, []);
        try
        {
            using var api = new ProxmoxApi(address!, input.TokenId.Trim(), secret!, fingerprint!, Handler(fingerprint!));
            var version = await api.VersionAsync(ct);
            var nodes = new List<EngineNodeChoice>();
            foreach (var node in (await api.NodesAsync(ct)).OrderBy(n => n.Name, StringComparer.Ordinal))
            {
                if (!node.Online)
                {
                    nodes.Add(new EngineNodeChoice(node.Name, false, node.Cpus, node.MemoryBytes, [], [], []));
                    continue;
                }
                var storages = (await api.StoragesAsync(node.Name, ct)).Where(s => s.Enabled && s.Active).ToList();
                var bridges = await api.BridgesAsync(node.Name, ct);
                nodes.Add(new EngineNodeChoice(node.Name, true, node.Cpus, node.MemoryBytes,
                    [.. storages.Where(s => s.Templates).Select(s => s.Name).Order(StringComparer.Ordinal)],
                    [.. storages.Where(s => s.Disks).Select(s => s.Name).Order(StringComparer.Ordinal)],
                    [.. bridges.Select(b => b.Name).Order(StringComparer.Ordinal)]));
            }
            return new EngineCheck(true, $"Signed in to Proxmox VE {version.Version} at {address}.", version.Version, nodes);
        }
        catch (EngineException ex)
        {
            return new EngineCheck(false, ex.Message, null, []);
        }
    }

    /// <summary>
    /// Saves a server: checked first (signed in, and the node, storages and bridge it names offered there), then stored, its
    /// token's secret encrypted, and the engines read again. Nothing is saved when the check fails.
    /// </summary>
    public async Task<EngineSaved> SaveAsync(EngineInput input, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        EngineDefinition? row = null;
        if (input.Id is { } id && (row = await db.Engines.FirstOrDefaultAsync(e => e.Id == id, ct)) is null)
            return new EngineSaved(false, "That server was removed meanwhile. Add it again.", null);
        var name = input.Name.Trim();
        var vmids = $"{input.VmidFrom.ToString(CultureInfo.InvariantCulture)}-{input.VmidTo.ToString(CultureInfo.InvariantCulture)}";
        if (input.VmidFrom < LowestVmid || input.VmidTo > HighestVmid || input.VmidFrom > input.VmidTo)
            return new EngineSaved(false, $"Give the container numbers Gitberth's own containers take as a range from {LowestVmid} to {HighestVmid}, such as 9000-9099 (not {vmids}).", null);
        if (new[] { input.Node, input.TemplateStorage, input.DiskStorage, input.Bridge }.Any(s => s.Trim().Length == 0))
            return new EngineSaved(false, "Pick the node, the storages for templates and disks, and the bridge.", null);

        var (problem, address, fingerprint, secret) = await SignInAsync(input, ct);
        if (problem is not null) return new EngineSaved(false, problem, null);
        if (await db.Engines.AnyAsync(e => e.Address == address && e.Id != (row == null ? "" : row.Id), ct))
            return new EngineSaved(false, $"There's a server at {address} already: change that one.", null);
        if (name.Length == 0) name = $"Proxmox {address![..address!.LastIndexOf(':')].Trim('[', ']')}";

        var check = await CheckAsync(input with { TokenSecret = secret! }, ct);
        var node = check.Nodes.FirstOrDefault(n => n.Name == input.Node.Trim());
        var refused = !check.Ok ? check.Message
            : node is null ? $"There's no node {input.Node.Trim()} on the server."
            : !node.Online ? $"The node {node.Name} isn't online."
            : !node.TemplateStorages.Contains(input.TemplateStorage.Trim()) ? $"{input.TemplateStorage.Trim()} on {node.Name} can't hold container templates."
            : !node.DiskStorages.Contains(input.DiskStorage.Trim()) ? $"{input.DiskStorage.Trim()} on {node.Name} can't hold container disks."
            : !node.Bridges.Contains(input.Bridge.Trim()) ? $"There's no bridge {input.Bridge.Trim()} on {node.Name}."
            : row is null ? null
            : await KeepsAppsAsync(db, row, input, address!, fingerprint!, ct);
        if (refused is not null)
        {
            audit?.Record(new AuditEntry(row is null ? "settings.engine.added" : "settings.engine.changed",
                $"Didn't save the Proxmox server {name} ({address}): {refused.TrimEnd('.')}.") { Outcome = AuditOutcome.Failed, Target = name });
            return new EngineSaved(false, $"Nothing was saved: {refused}", null);
        }

        var before = row is null ? null : Snapshot(row);
        var newSecret = row is null || input.TokenSecret.Length > 0;
        if (row is null)
        {
            var taken = await db.Engines.Select(e => e.Id).ToListAsync(ct);
            row = new EngineDefinition { Id = NextId(taken), Kind = EngineKind.ProxmoxLxc };
            db.Engines.Add(row);
        }
        row.Name = name;
        row.Address = address!;
        row.TokenId = input.TokenId.Trim();
        if (newSecret) row.ProtectedTokenSecret = protector.Protect(secret!);
        row.Fingerprint = fingerprint!;
        row.Node = node!.Name;
        row.TemplateStorage = input.TemplateStorage.Trim();
        row.DiskStorage = input.DiskStorage.Trim();
        row.Bridge = input.Bridge.Trim();
        row.VmidFrom = input.VmidFrom;
        row.VmidTo = input.VmidTo;
        await db.SaveChangesAsync(ct);

        var after = Snapshot(row);
        // What changed, by name; the token's secret is only ever said to be new.
        var changes = after.Where(p => before is null || before[p.Key] != p.Value)
            .Select(p => new AuditChange(p.Key, before?[p.Key], p.Value)).ToList();
        audit?.Record(new AuditEntry(before is null ? "settings.engine.added" : "settings.engine.changed",
            before is null
                ? $"Added the Proxmox server {name} ({address}, node {row.Node}), signed in with the token {row.TokenId}."
                : $"Changed the Proxmox server {name} ({address}){(newSecret ? ", with a new token secret" : "")}.")
        {
            Target = name, Changes = changes,
        });
        await registry.LoadAsync(ct);
        return new EngineSaved(true, before is null ? $"Added {name}." : $"Saved {name}.", row.Id);
    }

    /// <summary>Tests a saved server: signed in with its token and pinned certificate, its version and how many containers it has.</summary>
    public async Task<EngineTested> TestAsync(string id, CancellationToken ct = default)
    {
        EngineDefinition? row;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            row = await db.Engines.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
        if (row is null) return new EngineTested(false, "That server was removed meanwhile.", null, null);
        EngineTested tested;
        try
        {
            using var api = new ProxmoxApi(row.Address, row.TokenId, protector.TryUnprotect(row.ProtectedTokenSecret), row.Fingerprint, Handler(row.Fingerprint));
            var version = await api.VersionAsync(ct);
            var node = (await api.NodesAsync(ct)).FirstOrDefault(n => n.Name == row.Node);
            var containers = (await api.GuestsAsync(ct)).Count(g => g.Container);
            tested = node is { Online: true }
                ? new EngineTested(true, $"{row.Name} answers: Proxmox VE {version.Version}, with {Count(containers)}.", version.Version, containers)
                : new EngineTested(false, $"{row.Name} answers (Proxmox VE {version.Version}), but its node {row.Node} {(node is null ? "isn't there any more" : "isn't online")}.",
                    version.Version, containers);
        }
        catch (EngineException ex)
        {
            tested = new EngineTested(false, $"{row.Name} didn't answer as it should: {ex.Message}", null, null);
        }
        audit?.Record(new AuditEntry("settings.engine.tested", tested.Message)
        {
            Outcome = tested.Ok ? AuditOutcome.Succeeded : AuditOutcome.Failed, Target = row.Name,
        });
        return tested;
    }

    /// <summary>
    /// Why the server can't be removed now, in the sentence its Remove would be refused with: Gitberth's own apps run on it
    /// (named, the first few, and how many more). Null when it can, and when it isn't there. Settings › Engines says it up
    /// front, in place of a Remove that would be refused.
    /// </summary>
    public async Task<string?> WhyNotRemoveAsync(string id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Engines.AsNoTracking().Where(e => e.Id == id).Select(e => e.Name).FirstOrDefaultAsync(ct) is not { } name) return null;
        return AppsThere(name, await db.Apps.AsNoTracking().Where(a => a.EngineId == id).Select(a => a.Name).ToListAsync(ct));
    }

    // Gitberth's apps on a server, said as what keeps it: the first three by name, then how many more; null for none.
    internal static string? AppsThere(string server, IReadOnlyList<string> apps)
    {
        if (apps.Count == 0) return null;
        var names = apps.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = names.Count <= 4 ? names : [.. names.Take(3), $"{(names.Count - 3).ToString(System.Globalization.CultureInfo.InvariantCulture)} more"];
        var list = shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " and " + shown[^1];
        var one = names.Count == 1;
        return $"{list} {(one ? "runs" : "run")} on {server}: delete {(one ? "it" : "them")} first, or Gitberth couldn't reach {(one ? "it" : "them")} any more.";
    }

    /// <summary>
    /// Removes a server: its containers stay as they are on it, and leave Gitberth's lists. False when it was gone already.
    /// One that Gitberth's own apps run on isn't removed (an <see cref="InvalidOperationException"/> says which): they'd be
    /// out of its reach, containers and data and all.
    /// </summary>
    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        EngineDefinition? row;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            row = await db.Engines.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (row is null) return false;
            // Gitberth's own apps there would be out of its reach: they go first, with their containers.
            var apps = await db.Apps.AsNoTracking().Where(a => a.EngineId == id).Select(a => a.Name).ToListAsync(ct);
            if (AppsThere(row.Name, apps) is { } keeps) throw new InvalidOperationException(keeps);
            db.Engines.Remove(row);
            await db.SaveChangesAsync(ct);
        }
        audit?.Record(new AuditEntry("settings.engine.removed",
            $"Removed the Proxmox server {row.Name} ({row.Address}): its containers stay on it, and Gitberth no longer shows them.") { Target = row.Name });
        await registry.LoadAsync(ct);
        return true;
    }

    /// <summary>
    /// Why a change of a server Gitberth's apps run on isn't saved, in a sentence; null when it keeps them. Their containers
    /// are found on the node it names, by numbers in its range, and their templates on its template storage: a change of
    /// the node or the template storage, a range that leaves one of their containers out, or an address that shows another
    /// server's certificate would put them out of Gitberth's reach (and the keep-running check would make them again, with
    /// the same network card address and empty volumes, beside the ones that run).
    /// </summary>
    private async Task<string?> KeepsAppsAsync(GitberthDb db, EngineDefinition row, EngineInput input, string address, string fingerprint, CancellationToken ct)
    {
        var apps = await db.Apps.AsNoTracking().Where(a => a.EngineId == row.Id).Select(a => new { a.Id, a.Name, a.Slug }).ToListAsync(ct);
        if (apps.Count == 0) return null;
        var names = apps.Select(a => a.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var one = names.Count == 1;
        var who = one ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        var on = $"{who} {(one ? "runs" : "run")} on {row.Name}";
        var tail = $"or delete {(one ? names[0] : "them")} first.";
        if (input.Node.Trim() != row.Node)
            return $"{on}, so its node can't change: Gitberth would lose {(one ? "its" : "their")} containers there. Keep {row.Node}, {tail}";
        if (input.TemplateStorage.Trim() != row.TemplateStorage)
            return $"{on}, so its storage for templates can't change: Gitberth would lose {(one ? "its" : "their")} templates there. Keep {row.TemplateStorage}, {tail}";
        if (address != row.Address && fingerprint != row.Fingerprint)
            return $"{on}, so its address can only change to the same server's (the certificate it was added with): another server hasn't got {(one ? "its" : "their")} containers. Keep {row.Address}, {tail}";
        if (input.VmidFrom <= row.VmidFrom && input.VmidTo >= row.VmidTo) return null;
        // A narrower range: it has to keep every container of theirs, as the server's engine finds them now.
        List<int> numbers;
        try
        {
            var install = await db.Settings.AsNoTracking().Where(s => s.Key == Services.SettingKeys.InstallId).Select(s => s.Value).FirstOrDefaultAsync(ct);
            if (!Guid.TryParse(install, out var id) || registry.Get(row.Id)?.Deploys is not { } deploys) return null;
            numbers = [];
            foreach (var app in apps)
                numbers.AddRange((await deploys.ContainersAsync(new ServerAppRef(app.Id, app.Slug, id.ToString("D")), ct)).Select(c => c.Vmid));
        }
        catch (EngineException ex)
        {
            return $"{on}, and which container numbers {(one ? "it has" : "they have")} there can't be read now ({ex.Message.TrimEnd('.')}), so its range stays as it is.";
        }
        var left = numbers.Where(n => n < input.VmidFrom || n > input.VmidTo).Distinct().Order().Select(n => n.ToString(CultureInfo.InvariantCulture)).ToList();
        if (left.Count == 0) return null;
        var them = left.Count == 1 ? $"container {left[0]}" : $"containers {string.Join(", ", left.Take(left.Count - 1))} and {left[^1]}";
        return $"{on} in {them}, which {input.VmidFrom.ToString(CultureInfo.InvariantCulture)}-{input.VmidTo.ToString(CultureInfo.InvariantCulture)} leaves out: keep {(left.Count == 1 ? "it" : "them")} in its container numbers, {tail}";
    }

    // The address, fingerprint and secret to sign in with, or what's wrong with them. A saved server's secret stands in
    // for an empty one.
    private async Task<(string? Problem, string? Address, string? Fingerprint, string? Secret)> SignInAsync(EngineInput input, CancellationToken ct)
    {
        if (ProxmoxApi.NormalizeAddress(input.Address) is not { } address)
            return ("Give the server's address, such as proxmox.lan or proxmox.lan:8443.", null, null, null);
        // user@realm!name, each part there.
        var tokenId = input.TokenId.Trim();
        var at = tokenId.IndexOf('@');
        var bang = tokenId.IndexOf('!');
        if (at <= 0 || bang < at + 2 || bang == tokenId.Length - 1)
            return ("Give the API token's ID as Proxmox shows it: user@realm!name, such as gitberth@pve!engine.", null, null, null);
        if (ProxmoxApi.NormalizeFingerprint(input.Fingerprint) is not { } fingerprint)
            return ("Give the certificate's SHA-256 fingerprint (32 pairs of hex digits, AB:CD:…).", null, null, null);
        var secret = input.TokenSecret.Trim();
        if (secret.Length == 0 && input.Id is { } id)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (await db.Engines.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct) is { } saved)
            {
                // The saved secret only ever goes to the address it was saved for: one changed to another machine would
                // otherwise be handed a secret Gitberth never shows again.
                if (saved.Address != address) return ("Give the API token's secret again: a saved one is only ever sent to the address it was saved for.", null, null, null);
                secret = protector.TryUnprotect(saved.ProtectedTokenSecret);
            }
            if (secret.Length == 0) return ("Give the API token's secret again: the saved one can't be read any more.", null, null, null);
        }
        if (secret.Length == 0) return ("Give the API token's secret.", null, null, null);
        return (null, address, fingerprint, secret);
    }

    // What the audit log names of a server, by name: never its token's secret.
    private static Dictionary<string, string> Snapshot(EngineDefinition row) => new(StringComparer.Ordinal)
    {
        ["Name"] = row.Name,
        ["Address"] = row.Address,
        ["Token ID"] = row.TokenId,
        ["Fingerprint"] = row.Fingerprint,
        ["Node"] = row.Node,
        ["Template storage"] = row.TemplateStorage,
        ["Disk storage"] = row.DiskStorage,
        ["Bridge"] = row.Bridge,
        ["Container numbers"] = $"{row.VmidFrom.ToString(CultureInfo.InvariantCulture)}-{row.VmidTo.ToString(CultureInfo.InvariantCulture)}",
    };

    /// <summary>The next server's ID: pve-1, then one past the highest taken.</summary>
    internal static string NextId(IEnumerable<string> taken) =>
        "pve-" + (taken.Select(t => t.StartsWith("pve-", StringComparison.Ordinal) && int.TryParse(t[4..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0).Max() + 1).ToString(CultureInfo.InvariantCulture);

    private static string Count(int containers) => containers == 1 ? "1 container" : $"{containers.ToString(CultureInfo.InvariantCulture)} containers";
}
