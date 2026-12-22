using System.Text.Json;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Domains;

/// <summary>How an app's firewall is doing in one zone at Cloudflare, for its card and Settings › Domains › Firewall.</summary>
/// <param name="InPlace">Gitberth's rules there are what every app's firewall in the zone asks for (as far as the plan allows).</param>
public sealed record FirewallZoneState(string Zone, bool InPlace, string Summary, bool Problem = false);

/// <summary>An app's firewall, as its Network tab's Firewall card shows it.</summary>
/// <param name="Hosts">The names it applies to: the app's domains, and the other names of their www redirects.</param>
/// <param name="Off">Why its rules can't go to Cloudflare now; null when they can.</param>
/// <param name="Zones">How it's doing in each zone of its domains, read from Cloudflare now.</param>
/// <param name="Notes">What of its rules Cloudflare can't take there now, and why (the plan's limits, room, length).</param>
public sealed record FirewallView(int AppId, string Name, FirewallRules Rules, IReadOnlyList<string> Hosts, string? Off,
    IReadOnlyList<FirewallZoneState> Zones, IReadOnlyList<string> Notes);

/// <summary>Whether Gitberth's token may use the zones' rules, as Settings › Domains › Firewall shows it.</summary>
/// <param name="Ready">The token reads the custom, rate limiting and configuration rules of every zone apps' domains are in.</param>
/// <param name="Problem">Why it isn't ready; null when it is.</param>
public sealed record FirewallStatus(bool Ready, string? Problem, IReadOnlyList<FirewallZoneState> Zones);

/// <summary>
/// Apps' firewalls through the owner's Cloudflare (<see cref="FirewallPlan"/>): each app's rules go to the zones of its
/// domains as Gitberth's own rules there (custom rules, rate limiting rules, a configuration rule), packed with every other
/// app's in the same zone. Saving an app's firewall puts it there at once; a sync puts it back whenever the apps' rules or
/// domains changed since the last time (a domain added or removed, an app deleted), or after Gitberth starts. Rules
/// Gitberth didn't make are never changed.
/// </summary>
public sealed partial class DomainService
{
    // The firewall as last put at Cloudflare in full (every app's rules and names); null until a sync did since Gitberth started.
    private string? _firewallApplied;
    // The last firewall sync couldn't finish because Cloudflare failed for a moment: the retry every 15 minutes tries again.
    private volatile bool _firewallBehind;
    // The last firewall sync left something undone for a lasting reason (a permission the token lacks, say): Check the
    // firewall in Settings has the retry try again once it finds every zone readable.
    private volatile bool _firewallFailed;

    /// <summary>The names an app's firewall applies to: its domains, and the other names of their www redirects.</summary>
    internal static List<string> FirewallHosts(AppDefinition app) =>
        app.Domains.Select(d => d.Hostname)
            .Concat(app.Domains.Where(d => d.RedirectTwin).Select(d => TwinOf(d.Hostname)))
            .Select(h => h.ToLowerInvariant())
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    // Every app whose firewall makes a rule, with its names; previews have none of their own.
    private async Task<List<FirewallApp>> FirewallAppsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Apps.AsNoTracking().Include(a => a.Domains).Where(a => a.Firewall != null && a.ParentAppId == null).ToListAsync(ct);
        // As written: the plan checks them, and says what it leaves out.
        return rows.Select(a => new FirewallApp(a.Id, a.Name, FirewallHosts(a), FirewallRules.Read(a.Firewall) ?? FirewallRules.None))
            .Where(a => a.Rules.Any && a.Hosts.Count > 0)
            .OrderBy(a => a.Id)
            .ToList();
    }

    // What the firewall is, to tell whether it changed since it was last put at Cloudflare.
    private static string Fingerprint(IEnumerable<FirewallApp> apps) =>
        string.Join('\n', apps.Select(a => $"{a.Id}|{string.Join(',', a.Hosts)}|{FirewallRules.ToJson(a.Rules)}"));

    // The zones where Gitberth's firewall rules are or may be, by ID.
    private async Task<Dictionary<string, string>> FirewallZonesAsync(CancellationToken ct)
    {
        try
        {
            if (await settings.GetAsync(SettingKeys.FirewallZones, ct) is { } saved && JsonSerializer.Deserialize<Dictionary<string, string>>(saved) is { } zones)
                return zones;
        }
        catch (JsonException)
        {
            // Unreadable: only the zones of apps' domains are looked at.
        }
        return [];
    }

    // This Gitberth's marker for its rules (its install ID), and the zones where plain "Gitberth: " rules may still be its own:
    // the zones it remembered when it first named its rules with its ID (kept from then on, each going once replaced).
    private async Task<(string InstallId, HashSet<string> Plain)> FirewallMarkersAsync(CancellationToken ct)
    {
        var installId = await Deploy.InstallIds.GetAsync(dbFactory, ct);
        HashSet<string>? plain = null;
        try
        {
            if (await settings.GetAsync(SettingKeys.FirewallPlain, ct) is { } saved) plain = JsonSerializer.Deserialize<HashSet<string>>(saved);
        }
        catch (JsonException)
        {
            // Unreadable: none, rather than someone else's.
            plain = [];
        }
        if (plain is null)
        {
            plain = (await FirewallZonesAsync(ct)).Keys.ToHashSet(StringComparer.Ordinal);
            await SaveFirewallPlainAsync(plain, ct);
        }
        return (installId, plain);
    }

    private async Task SaveFirewallPlainAsync(HashSet<string> plain, CancellationToken ct) =>
        await settings.SetAsync(SettingKeys.FirewallPlain, JsonSerializer.Serialize(plain.Order(StringComparer.Ordinal).ToList()), ct);

    private async Task SaveFirewallZonesAsync(Dictionary<string, string> zones, CancellationToken ct) =>
        await settings.SetAsync(SettingKeys.FirewallZones, zones.Count == 0 ? null
            : JsonSerializer.Serialize(zones.OrderBy(z => z.Key, StringComparer.Ordinal).ToDictionary(z => z.Key, z => z.Value)), ct);

    // Why nothing can go to Cloudflare now (domains off, no token, no tunnel); else the token and the tunnel.
    private async Task<(string? Off, string? Token, TunnelInfo? Tunnel)> FirewallReadyAsync(CancellationToken ct)
    {
        if (!await EnabledAsync(ct)) return ("Domains are turned off in Settings, so Gitberth leaves Cloudflare alone. The rules are saved, and go to Cloudflare once domains are on.", null, null);
        if (await settings.GetSecretAsync(SettingKeys.CloudflareToken, ct) is not { } token)
            return ("Gitberth has no Cloudflare token yet: add one in Settings › Domains. The rules are saved, and go to Cloudflare once there is one.", null, null);
        var (tunnel, problem) = await ResolveTunnelAsync(connect: false, ct);
        return tunnel is null ? ($"Gitberth can't use Cloudflare now: {problem}", null, null) : (null, token, tunnel);
    }

    // A zone's rules in each of the firewall's phases.
    private async Task<Dictionary<string, ZoneRules>> PhasesAsync(string token, CloudflareZone zone, CancellationToken ct)
    {
        var phases = new Dictionary<string, ZoneRules>(StringComparer.Ordinal);
        foreach (var phase in FirewallPhases.All) phases[phase] = await cloudflare.GetPhaseRulesAsync(token, zone, phase, ct);
        return phases;
    }

    // Each app's names, by the zone they're in; the names in no zone the token can see are said (and left out).
    private async Task<Dictionary<string, (CloudflareZone Zone, List<FirewallApp> Apps)>> ByZoneAsync(string token, TunnelInfo tunnel, IEnumerable<FirewallApp> apps,
        List<CloudflareZone> zones, List<FirewallNote> notes, CancellationToken ct)
    {
        var byZone = new Dictionary<string, (CloudflareZone Zone, List<FirewallApp> Apps)>(StringComparer.Ordinal);
        foreach (var app in apps)
        {
            var hosts = new Dictionary<string, (CloudflareZone Zone, List<string> Hosts)>(StringComparer.Ordinal);
            foreach (var host in app.Hosts)
            {
                if (await ZoneAsync(token, tunnel, host, zones, ct) is not { } zone)
                {
                    notes.Add(new FirewallNote("", $"{app.Name}'s firewall doesn't reach {host}: Gitberth's token can't see a Cloudflare zone for it in the tunnel's account.", true, [app.Id]));
                    continue;
                }
                if (!hosts.TryGetValue(zone.Id, out var those)) hosts[zone.Id] = those = (zone, []);
                those.Hosts.Add(host);
            }
            foreach (var (id, (zone, names)) in hosts)
            {
                if (!byZone.TryGetValue(id, out var entry)) byZone[id] = entry = (zone, []);
                entry.Apps.Add(app with { Hosts = names });
            }
        }
        return byZone;
    }

    /// <summary>
    /// An app's firewall for its card: its rules, why they can't go to Cloudflare now (if so), and how they're doing in each
    /// zone of its domains, read from Cloudflare now. Null when the app doesn't exist.
    /// </summary>
    public async Task<FirewallView?> GetFirewallAsync(int appId, CancellationToken ct = default)
    {
        using var whileOn = CancellationTokenSource.CreateLinkedTokenSource(ct, _whileOn.Token);
        AppDefinition? app;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            app = await db.Apps.AsNoTracking().Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return null;
        var rules = FirewallRules.FromJson(app.Firewall);
        var hosts = FirewallHosts(app);
        FirewallView View(string? off, IReadOnlyList<FirewallZoneState>? zones = null, IReadOnlyList<string>? notes = null) =>
            new(app.Id, app.Name, rules, hosts, off, zones ?? [], notes ?? []);
        if (app.IsPreview) return View("A preview has no firewall of its own: its app's covers the app's own domains only.");
        try
        {
            var (off, token, tunnel) = await FirewallReadyAsync(whileOn.Token);
            if (off is not null) return View(off);
            if (hosts.Count == 0) return View($"Give {app.Name} a domain first: its firewall works on its domains, at Cloudflare.");
            var notes = new List<FirewallNote>();
            var zones = new List<CloudflareZone>();
            var all = await FirewallAppsAsync(whileOn.Token);
            var mine = new FirewallApp(app.Id, app.Name, hosts, rules);
            var (installId, plain) = await FirewallMarkersAsync(whileOn.Token);
            var others = await ByZoneAsync(token!, tunnel!, all.Where(a => a.Id != app.Id), zones, [], whileOn.Token);
            var states = new List<FirewallZoneState>();
            foreach (var (_, (zone, here)) in (await ByZoneAsync(token!, tunnel!, [mine], zones, notes, whileOn.Token)).OrderBy(z => z.Value.Zone.Name, StringComparer.Ordinal))
            {
                try
                {
                    var current = await PhasesAsync(token!, zone, whileOn.Token);
                    var inZone = others.TryGetValue(zone.Id, out var those) ? those.Apps : [];
                    var marker = FirewallMarker.For(installId, plain.Contains(zone.Id));
                    var (wanted, planNotes) = FirewallPlan.Plan(zone.Name, zone.Plan, [.. inZone, .. here.Where(a => a.Rules.Any)], current, marker);
                    notes.AddRange(planNotes.Where(n => n.Apps.Contains(app.Id)));
                    var ops = FirewallPlan.Diff(current, wanted, marker);
                    states.Add(ops.Count == 0
                        ? new FirewallZoneState(zone.Name, true, rules.Any ? $"In place in {zone.Name}'s rules at Cloudflare." : $"Nothing of {app.Name}'s in {zone.Name}'s rules at Cloudflare.")
                        : new FirewallZoneState(zone.Name, false, $"Not in place in {zone.Name}'s rules yet: {OpsWords(ops)}. Save firewall puts it there."));
                }
                catch (CloudflareApiException ex)
                {
                    states.Add(new FirewallZoneState(zone.Name, false, ex.Message, Problem: true));
                }
            }
            return View(null, states, notes.Select(n => n.Text).Distinct().ToList());
        }
        catch (CloudflareApiException ex)
        {
            return View(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return View(TurnedOff);
        }
    }

    // What's still to do in a zone, in words: "1 rule to add, 1 to remove".
    private static string OpsWords(List<FirewallOp> ops)
    {
        var parts = new List<string>();
        foreach (var (kind, word) in new[] { (FirewallOpKind.Add, "to add"), (FirewallOpKind.Update, "to change"), (FirewallOpKind.Remove, "to remove") })
        {
            var n = ops.Count(o => o.Kind == kind);
            if (n > 0) parts.Add(parts.Count == 0 ? $"{n} {(n == 1 ? "rule" : "rules")} {word}" : $"{n} {word}");
        }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Saves an app's firewall, records it in the audit log, and puts it at Cloudflare at once: the report says what changed
    /// there and what couldn't. With domains off, no token or no tunnel, it's saved and goes to Cloudflare with the next sync
    /// that can (the report says so). Returns why it wasn't saved, or null.
    /// </summary>
    public async Task<(string? Error, SyncReport Report)> SaveFirewallAsync(int appId, FirewallRules rules, CancellationToken ct = default)
    {
        rules = rules.Normalized();
        if (FirewallRules.Problem(rules) is { } problem) return (problem, SyncReport.Nothing);
        await _gate.WaitAsync(ct);
        try
        {
            FirewallRules before;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == appId, ct);
                if (app is null) return ("This app doesn't exist any more.", SyncReport.Nothing);
                if (app.IsPreview) return ("A preview has no firewall of its own: its app's covers the app's own domains only.", SyncReport.Nothing);
                before = FirewallRules.FromJson(app.Firewall);
                app.Firewall = FirewallRules.ToJson(rules);
                await db.SaveChangesAsync(ct);
            }
            if (!before.SameAs(rules))
                await AuditAppAsync(appId, "app.domain.firewall", "firewall", name => $"Changed {name}'s firewall: {rules.Summary()}.", changes: FirewallChanges(before, rules));
            var (off, token, tunnel) = await FirewallReadyAsync(ct);
            if (off is not null) return (null, new SyncReport([new DomainNote(null, off, Problem: true)]));
            return (null, new SyncReport(await SyncFirewallCoreAsync(token!, tunnel!, [], force: true, ct, about: appId)));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The changes between two firewalls, for the audit log.</summary>
    internal static List<AuditChange> FirewallChanges(FirewallRules before, FirewallRules after)
    {
        var changes = new List<AuditChange>();
        static string List(IReadOnlyList<string> items) => items.Count == 0 ? "none" : string.Join(", ", items);
        if (!before.BlockCountries.SequenceEqual(after.BlockCountries)) changes.Add(new("Blocked countries", List(before.BlockCountries), List(after.BlockCountries)));
        if (!before.BlockAddresses.SequenceEqual(after.BlockAddresses)) changes.Add(new("Blocked addresses", List(before.BlockAddresses), List(after.BlockAddresses)));
        if (!before.AllowAddresses.SequenceEqual(after.AllowAddresses)) changes.Add(new("Allowed addresses", List(before.AllowAddresses), List(after.AllowAddresses)));
        if (before.RateLimit != after.RateLimit)
            changes.Add(new("Rate limit", before.RateLimit is { } b ? FirewallRules.Words(b) : "off", after.RateLimit is { } a ? FirewallRules.Words(a) : "off"));
        if (before.UnderAttack != after.UnderAttack) changes.Add(new("Under attack", before.UnderAttack ? "on" : "off", after.UnderAttack ? "on" : "off"));
        return changes;
    }

    /// <summary>
    /// Whether Gitberth's token may use the rules of every zone apps' domains are in, for Settings › Domains › Firewall:
    /// it reads each zone's custom, rate limiting and configuration rules. Changing them needs the Edit permissions; a token
    /// that may only read them is told when a firewall is saved. When it finds every zone readable while an app has a
    /// firewall, the retry puts the firewalls at Cloudflare within 15 minutes (the token may have its permissions now).
    /// </summary>
    public async Task<FirewallStatus> FirewallStatusAsync(CancellationToken ct = default)
    {
        using var whileOn = CancellationTokenSource.CreateLinkedTokenSource(ct, _whileOn.Token);
        try
        {
            var (off, token, tunnel) = await FirewallReadyAsync(whileOn.Token);
            if (off is not null) return new FirewallStatus(false, off, []);
            List<AppDefinition> apps;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                apps = await db.Apps.AsNoTracking().Include(a => a.Domains).Where(a => a.ParentAppId == null && a.Domains.Any()).ToListAsync(ct);
            var zones = new List<CloudflareZone>();
            foreach (var host in apps.SelectMany(FirewallHosts).Distinct().Order(StringComparer.Ordinal)) await ZoneAsync(token!, tunnel!, host, zones, whileOn.Token);
            if (zones.Count == 0) return new FirewallStatus(false, "No app has a domain in a zone Gitberth's token can see yet, so there's nothing to check.", []);
            var states = new List<FirewallZoneState>();
            foreach (var zone in zones.DistinctBy(z => z.Id).OrderBy(z => z.Name, StringComparer.Ordinal))
            {
                try
                {
                    await PhasesAsync(token!, zone, whileOn.Token);
                    states.Add(new FirewallZoneState(zone.Name, true, $"Gitberth's token can read {zone.Name}'s rules."));
                }
                catch (CloudflareApiException ex)
                {
                    states.Add(new FirewallZoneState(zone.Name, false, ex.Message, Problem: true));
                }
            }
            var ready = states.All(s => s.InPlace);
            // The token may have its permissions now: the retry puts what the last sync couldn't at Cloudflare.
            if (ready && _firewallFailed) _firewallBehind = true;
            return new FirewallStatus(ready, ready ? null : states.First(s => !s.InPlace).Summary, states);
        }
        catch (CloudflareApiException ex)
        {
            return new FirewallStatus(false, ex.Message, []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FirewallStatus(false, TurnedOff, []);
        }
    }

    /// <summary>
    /// With the lock held: puts every app's firewall at Cloudflare, zone by zone (the zones of apps' domains, and the ones
    /// Gitberth's rules were in), changing only Gitberth's own rules. Without <paramref name="force"/>, only when the apps'
    /// rules or names changed since it last did (or it never did since Gitberth started, or Cloudflare failed for a moment
    /// then). Returns what it did and what it couldn't; with <paramref name="about"/>, only what concerns that app.
    /// </summary>
    private async Task<List<DomainNote>> SyncFirewallCoreAsync(string token, TunnelInfo tunnel, List<CloudflareZone> zones, bool force, CancellationToken ct, int? about = null)
    {
        var apps = await FirewallAppsAsync(ct);
        var fingerprint = Fingerprint(apps);
        if (!force && fingerprint == _firewallApplied && !_firewallBehind) return [];
        var remembered = await FirewallZonesAsync(ct);
        if (apps.Count == 0 && remembered.Count == 0)
        {
            (_firewallApplied, _firewallBehind) = (fingerprint, false);
            return [];
        }
        var notes = new List<FirewallNote>();
        var transient = false;
        Dictionary<string, (CloudflareZone Zone, List<FirewallApp> Apps)> byZone;
        try
        {
            byZone = await ByZoneAsync(token, tunnel, apps, zones, notes, ct);
        }
        catch (CloudflareApiException ex)
        {
            (_firewallBehind, _firewallFailed) = (ex.Transient, !ex.Transient);
            return [new DomainNote(null, $"Apps' firewalls weren't put at Cloudflare: {ex.Message}", Problem: true)];
        }
        foreach (var (id, name) in remembered)
            if (!byZone.ContainsKey(id)) byZone[id] = (new CloudflareZone(id, name), []);

        var stillOurs = new Dictionary<string, string>(StringComparer.Ordinal);
        var lasting = false;
        var (installId, plain) = await FirewallMarkersAsync(ct);
        var plainBefore = plain.Count;
        foreach (var (id, (zone, here)) in byZone.OrderBy(z => z.Value.Zone.Name, StringComparer.Ordinal))
        {
            Dictionary<string, ZoneRules> current;
            try
            {
                current = await PhasesAsync(token, zone, ct);
            }
            catch (CloudflareApiException ex)
            {
                transient |= ex.Transient;
                lasting |= !ex.Transient;
                notes.Add(new FirewallNote(zone.Name, $"{zone.Name}'s firewall rules weren't changed: {ex.Message}", true, here.Select(a => a.Id).ToList()));
                // Gitberth's rules may still be there.
                if (here.Count > 0 || remembered.ContainsKey(id)) stillOurs[id] = zone.Name;
                continue;
            }
            // Only this Gitberth's own rules are changed: its ID in their descriptions (and, once, its plain ones from before).
            var marker = FirewallMarker.For(installId, plain.Contains(id));
            var (wanted, planNotes) = FirewallPlan.Plan(zone.Name, zone.Plan, here, current, marker);
            notes.AddRange(planNotes);
            var ops = FirewallPlan.Diff(current, wanted, marker);
            var failed = false;
            foreach (var op in ops)
            {
                var rules = current[op.Phase];
                var where = $"{zone.Name}'s {FirewallPhases.Name(op.Phase)}";
                try
                {
                    switch (op.Kind)
                    {
                        case FirewallOpKind.Add:
                            current[op.Phase] = await cloudflare.AddRuleAsync(token, zone, rules, op.Body!, ct);
                            notes.Add(new FirewallNote(zone.Name, $"Added \"{op.Description}\" to {where}", false, []));
                            break;
                        case FirewallOpKind.Update:
                            var before = rules.Rules.FirstOrDefault(r => r.Id == op.RuleId)?.Body["expression"]?.GetValue<string>();
                            await cloudflare.UpdateRuleAsync(token, zone, rules, op.RuleId!, op.Body!, before, ct);
                            notes.Add(new FirewallNote(zone.Name, $"Changed \"{op.Description}\" in {where}", false, []));
                            break;
                        default:
                            await cloudflare.DeleteRuleAsync(token, zone, rules, op.RuleId!, op.Description, ct);
                            current[op.Phase] = rules with { Rules = rules.Rules.Where(r => r.Id != op.RuleId).ToList() };
                            notes.Add(new FirewallNote(zone.Name, $"Removed \"{op.Description}\" from {where}", false, []));
                            break;
                    }
                }
                catch (CloudflareApiException ex)
                {
                    failed = true;
                    transient |= ex.Transient;
                    lasting |= !ex.Transient;
                    notes.Add(new FirewallNote(zone.Name, $"{ex.Message}{(ex.Transient ? $" Gitberth tries again every {RemovalRetry.Every.TotalMinutes:0} minutes." : "")}", true,
                        op.Kind == FirewallOpKind.Remove ? [] : here.Select(a => a.Id).ToList()));
                }
            }
            if (ops.Count == 0 && force && here.Count > 0 && !planNotes.Any())
                notes.Add(new FirewallNote(zone.Name, $"{zone.Name}'s rules at Cloudflare already match: nothing to change", false, []));
            if (wanted.Count > 0 || failed) stillOurs[id] = zone.Name;
            // Its plain rules there are replaced now: a plain one there later is somebody else's.
            if (!failed) plain.Remove(id);
        }
        await SaveFirewallZonesAsync(stillOurs, ct);
        if (plain.Count != plainBefore) await SaveFirewallPlainAsync(plain, ct);
        (_firewallBehind, _firewallFailed) = (transient, lasting);
        if (!transient) _firewallApplied = fingerprint;

        // Only what concerns the app asked about: its own notes, and what was done in the zones of its domains.
        HashSet<string>? mine = null;
        if (about is int appId)
        {
            mine = byZone.Values.Where(z => z.Apps.Any(a => a.Id == appId)).Select(z => z.Zone.Name).ToHashSet(StringComparer.Ordinal);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (await db.Apps.AsNoTracking().Include(a => a.Domains).FirstOrDefaultAsync(a => a.Id == appId, ct) is { } app)
            {
                foreach (var host in FirewallHosts(app))
                {
                    try
                    {
                        if (await ZoneAsync(token, tunnel, host, zones, ct) is { } zone) mine.Add(zone.Name);
                    }
                    catch (CloudflareApiException)
                    {
                        // Its notes still say what happened there.
                    }
                }
            }
        }
        return notes
            .Where(n => mine is null || n.Apps.Contains(about!.Value) || (n.Apps.Count == 0 && mine.Contains(n.Zone)))
            .Select(n => new DomainNote(null, n.Text, n.Problem))
            .DistinctBy(n => n.Text)
            .ToList();
    }
}
